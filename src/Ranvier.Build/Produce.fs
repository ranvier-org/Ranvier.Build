namespace Ranvier.Build

open System
open System.Collections.Generic
open System.CommandLine
open System.Threading
open System.Threading.Tasks
open Ranvier.Dag.EngineAndSessionExtensions

[<NoEquality; NoComparison>]
type internal InvocationRuntime =
    { ParseResult: ParseResult
      Redactor: Redactor
      Snapshot: Ranvier.Dag.Snapshot
      Session: Ranvier.Dag.Session
      StepRuntime: StepRuntime
      CacheDir: string option
      CacheStore: DiskCacheStore option
      BypassDiskCache: bool
      TrackTask: Task -> unit
      AwaitTrackedTasksAsync: unit -> Task }

[<Sealed>]
type internal InvocationRuntimeCell() =
    let mutable current: obj | null = null

    member _.Value
        with get (): InvocationRuntime voption =
            match Volatile.Read (&current) with
            | null -> ValueNone
            | boxed -> ValueSome (unbox<InvocationRuntime> boxed)
        and set (v: InvocationRuntime voption) =
            match v with
            | ValueSome inv -> Volatile.Write (&current, box inv)
            | ValueNone -> Volatile.Write (&current, null)

exception internal ProduceFailedException of producerName: string * failure: FailureKind

/// Non-generic metadata descriptor for a <c>Produce&lt;'T&gt;</c> incremental rule node.
type IProduceInfo =
    /// Human-readable display name of this producer rule.
    abstract Name: string
    /// Deduplicated CLI symbols transitively required by this producer and its upstream producers.
    abstract Symbols: RegisteredSymbol list
    /// Direct upstream producer rules demanded by this producer.
    abstract Requires: IProduceInfo list
    /// <c>true</c> when this producer hashes its computed payload to enable early cutoff (<c>produceFirewall</c>).
    abstract IsFirewall: bool
    /// <c>true</c> when persistent cross-process disk caching is enabled on this producer or an upstream producer.
    abstract HasDiskCache: bool

type internal IProduceInternal =
    abstract Info: IProduceInfo
    abstract RuleId: int
    abstract IsOwnDiskCached: bool
    abstract PopulateFileStampSnapshot: baseWorkDir: string * Ranvier.Dag.SnapshotBuilder -> unit
    abstract ValidateWarm: Ranvier.Dag.Session -> bool
    abstract DemandHashAsync: Ranvier.Dag.Session -> Task<Ranvier.Dag.Hash>
    abstract TryGetCachedHashSync: Ranvier.Dag.Session -> Ranvier.Dag.Hash voption
    abstract DemandStableHashComputed: InvocationRuntime -> Ranvier.Dag.Computed<Ranvier.Dag.Hash>
    abstract DemandStableHashAsync: InvocationRuntime * CancellationToken -> Task<Ranvier.Dag.Hash>

    abstract TryInspectWithoutRunningAsync:
        baseWorkDir: string * cacheDir: string option * bypassDiskCache: bool * Ranvier.Dag.Snapshot * Ranvier.Dag.Session ->
            Task<struct (Ranvier.Dag.Hash voption * bool * bool)>

module internal ProduceGraphHelpers =
    let mutable nextProducerId = 0

    let allocProducerId () : int =
        Interlocked.Increment (&nextProducerId)

    let unionProducers (groups: seq<IProduceInfo list>) : IProduceInfo list =
        let seenRuleIds = HashSet<int>()
        let seenRefs = HashSet<IProduceInfo>(HashIdentity.Reference)
        let acc = ResizeArray<IProduceInfo>()

        for group in groups do
            for item in group do
                let added =
                    match box item with
                    | :? IProduceInternal as pi -> seenRuleIds.Add (pi.RuleId)
                    | _ -> seenRefs.Add (item)

                if added then
                    acc.Add (item)

        List.ofSeq acc

    let collectTransitiveProducers (roots: seq<IProduceInfo>) : IProduceInfo list =
        let seenRuleIds = HashSet<int>()
        let seenRefs = HashSet<IProduceInfo>(HashIdentity.Reference)
        let acc = ResizeArray<IProduceInfo>()

        let rec visit (p: IProduceInfo) =
            let isNew =
                match box p with
                | :? IProduceInternal as pi -> seenRuleIds.Add (pi.RuleId)
                | _ -> seenRefs.Add (p)

            if isNew then
                for req in p.Requires do
                    visit req

                acc.Add (p)

        for r in roots do
            visit r

        List.ofSeq acc

    let demandLeafSymbols (symbols: RegisteredSymbol list) : Ranvier.Dag.Computed<unit> =
        let arr = List.toArray symbols

        if arr.Length = 0 then
            Ranvier.Dag.Computed.ret ()
        else
            let rec loop (idx: int) : Ranvier.Dag.Computed<unit> =
                if idx >= arr.Length then
                    Ranvier.Dag.Computed.ret ()
                else
                    arr[idx].DemandSnapshotHash()
                    |> Ranvier.Dag.Computed.bind (fun _ -> loop (idx + 1))

            loop 0

    let demandUpstreamStableHashesComputed
        (inv: InvocationRuntime)
        (requires: IProduceInfo list)
        : Ranvier.Dag.Computed<struct (string * Ranvier.Dag.Hash)[]> =
        let arr = List.toArray requires

        if arr.Length = 0 then
            Ranvier.Dag.Computed.ret Array.empty
        else
            let rec loop (idx: int) (acc: struct (string * Ranvier.Dag.Hash) list) : Ranvier.Dag.Computed<struct (string * Ranvier.Dag.Hash)[]> =
                if idx >= arr.Length then
                    Ranvier.Dag.Computed.ret (List.toArray (List.rev acc))
                else
                    let p = arr[idx]

                    let stepComp =
                        match box p with
                        | :? IProduceInternal as pi -> pi.DemandStableHashComputed inv
                        | _ -> Ranvier.Dag.Computed.ret Ranvier.Dag.Hash.zero

                    stepComp
                    |> Ranvier.Dag.Computed.bind (fun h -> loop (idx + 1) (struct (p.Name, h) :: acc))

            loop 0 []

module internal InvocationRuntimeRegistry =
    let ambient = AsyncLocal<InvocationRuntime voption>()
    let mutable private nextBypassNonce = 0L
    let mutable private nextFileStampId = 0L

    let allocFileStampInput (key: string) : Ranvier.Dag.SnapshotInput<Ranvier.Dag.Hash> =
        let id = Interlocked.Increment (&nextFileStampId)
        let keyName =
            "$ranvier.build.filestamp#"
            + id.ToString (System.Globalization.CultureInfo.InvariantCulture)
            + ":"
            + key
        Ranvier.Dag.Input.define keyName Ranvier.Dag.Hasher.hash

    let private constantZeroHasher: Ranvier.Dag.IHasher<InvocationRuntimeCell> =
        { new Ranvier.Dag.IHasher<InvocationRuntimeCell> with
            member _.Hash(_: InvocationRuntimeCell) =
                Ranvier.Dag.Hash.zero }

    let runtimeCellInput: Ranvier.Dag.SnapshotInput<InvocationRuntimeCell> =
        Ranvier.Dag.Input.defineWithDurability Ranvier.Dag.InputDurability.High "$ranvier.build.invocation-runtime" constantZeroHasher

    let bypassNonceInput: Ranvier.Dag.SnapshotInput<int64> =
        Ranvier.Dag.Input.defineWithDurability Ranvier.Dag.InputDurability.High "$ranvier.build.bypass-disk-cache-nonce" Ranvier.Dag.Hasher.int64

    let readInComputed () : Ranvier.Dag.Computed<InvocationRuntime> =
        Ranvier.Dag.Demand.inputValue runtimeCellInput.Key
        |> Ranvier.Dag.Computed.map (fun cell ->
            match cell.Value with
            | ValueSome inv -> inv
            | ValueNone ->
                match ambient.Value with
                | ValueSome inv -> inv
                | ValueNone -> raise (InvalidOperationException ("Produce rule demanded without an active InvocationRuntime.")))

    let buildSnapshotAndSessionOnly
        (engine: Ranvier.Dag.Engine)
        (symbols: RegisteredSymbol list)
        (producers: IProduceInfo list)
        (parseResult: ParseResult)
        (redactor: Redactor)
        (baseWorkDir: string)
        (bypassDiskCache: bool)
        (cancellationToken: CancellationToken)
        : InvocationRuntimeCell * Ranvier.Dag.Snapshot * Ranvier.Dag.Session =
        let builder = Ranvier.Dag.SnapshotBuilder ()
        let seen = HashSet<Symbol>(HashIdentity.Reference)

        for sym in symbols do
            if seen.Add (sym.Symbol) then
                sym.PopulateSnapshot parseResult redactor builder

        let allProducers = ProduceGraphHelpers.collectTransitiveProducers producers

        for p in allProducers do
            match box p with
            | :? IProduceInternal as pi -> pi.PopulateFileStampSnapshot (baseWorkDir, builder)
            | _ -> ()

        let cell = InvocationRuntimeCell ()
        builder.Set (runtimeCellInput, cell)

        let nonce =
            if bypassDiskCache then
                Interlocked.Increment (&nextBypassNonce)
            else
                0L

        builder.Set (bypassNonceInput, nonce)
        let snapshot = builder.ToSnapshot ()
        let session = engine.NewSession (snapshot, cancellation = cancellationToken)
        cell, snapshot, session

    let buildSession
        (engine: Ranvier.Dag.Engine)
        (symbols: RegisteredSymbol list)
        (producers: IProduceInfo list)
        (parseResult: ParseResult)
        (redactor: Redactor)
        (stepRuntime: StepRuntime)
        (cacheDir: string option)
        (cacheStoreOpt: DiskCacheStore option)
        (bypassDiskCache: bool)
        (cancellationToken: CancellationToken)
        : Ranvier.Dag.Snapshot * Ranvier.Dag.Session * InvocationRuntime =
        let cell, snapshot, session =
            buildSnapshotAndSessionOnly engine symbols producers parseResult redactor stepRuntime.WorkDir bypassDiskCache cancellationToken

        let trackedGate = obj ()
        let trackedTasks = ResizeArray<Task>()

        let trackTask (t: Task) : unit =
            if not (isNull t) && not t.IsCompleted then
                lock trackedGate (fun () -> trackedTasks.Add (t))

        let awaitTrackedTasksAsync () : Task =
            task {
                let mutable draining = true

                while draining do
                    let pending =
                        lock trackedGate (fun () ->
                            let arr =
                                [| for t in trackedTasks do
                                       if not t.IsCompleted then
                                           t |]

                            trackedTasks.Clear ()
                            arr)

                    if pending.Length = 0 then
                        draining <- false
                    else
                        try
                            do! Task.WhenAll (pending)
                        with _ ->
                            ()
            }

        let resolvedStore =
            match cacheStoreOpt with
            | Some _ -> cacheStoreOpt
            | None ->
                cacheDir
                |> Option.map DiskCacheStore.GetOrCreateShared

        let inv =
            { ParseResult = parseResult
              Redactor = redactor
              Snapshot = snapshot
              Session = session
              StepRuntime = stepRuntime
              CacheDir = cacheDir
              CacheStore = resolvedStore
              BypassDiskCache = bypassDiskCache
              TrackTask = trackTask
              AwaitTrackedTasksAsync = awaitTrackedTasksAsync }

        cell.Value <- ValueSome inv
        snapshot, session, inv

type internal OwnDiskCacheConfig<'T> =
    { Key: string
      Spec: FileStampSpec
      Codec: Ranvier.Wire.WireCodec<'T>
      PayloadHasher: Ranvier.Dag.IHasher<'T>
      FileStampInput: Ranvier.Dag.SnapshotInput<Ranvier.Dag.Hash> }

/// Memoized, single-flight incremental computation backed by a <c>Ranvier.Dag.Rule&lt;unit, 'T&gt;</c>.
[<Sealed; NoEquality; NoComparison>]
type Produce<'T>
    internal
    (
        name: string,
        rule: Ranvier.Dag.Rule<unit, 'T>,
        computeBody: unit -> Ranvier.Dag.Computed<'T>,
        explicitHasher: Ranvier.Dag.IHasher<'T> voption,
        ownDiskCache: OwnDiskCacheConfig<'T> voption,
        symbols: RegisteredSymbol list,
        requires: IProduceInfo list,
        isFirewall: bool,
        hasDiskCache: bool
    ) =
    let producerId = ProduceGraphHelpers.allocProducerId ()

    /// Human-readable name of this producer rule.
    member _.Name: string = name

    /// Underlying <c>Ranvier.Dag.Rule&lt;unit, 'T&gt;</c> executed on <c>BuildHost.DagEngine</c>.
    member _.Rule: Ranvier.Dag.Rule<unit, 'T> = rule

    /// Deduplicated CLI symbols transitively required by this producer and its upstream dependencies.
    member _.Symbols: RegisteredSymbol list = symbols

    /// Direct upstream <c>IProduceInfo</c> dependencies demanded by this producer.
    member _.Requires: IProduceInfo list = requires

    /// <c>true</c> when constructed via <c>produceFirewall</c> with an explicit payload <c>IHasher&lt;'T&gt;</c>.
    member _.IsFirewall: bool = isFirewall

    /// <c>true</c> when backed by persistent cross-invocation disk caching.
    member _.HasDiskCache: bool = hasDiskCache

    member internal _.ComputeBody: unit -> Ranvier.Dag.Computed<'T> = computeBody
    member internal _.ExplicitHasher: Ranvier.Dag.IHasher<'T> voption = explicitHasher
    member internal _.OwnDiskCache: OwnDiskCacheConfig<'T> voption = ownDiskCache

    member internal _.TryEvalWithoutRunningAsync
        (baseWorkDir: string, cacheDir: string option, bypassDiskCache: bool, snapshot: Ranvier.Dag.Snapshot, session: Ranvier.Dag.Session)
        : Task<'T voption> =
        task {
            match session.ValidateSync (rule, ()) with
            | Some nr -> return ValueSome nr.Value
            | None ->
                match ownDiskCache, cacheDir with
                | ValueSome cfg, Some dir when not bypassDiskCache ->
                    let reqArr = List.toArray requires
                    let upstream = Array.zeroCreate<struct (string * Ranvier.Dag.Hash)> reqArr.Length
                    let mutable idx = 0
                    let mutable allResolved = true

                    while idx < reqArr.Length && allResolved do
                        let reqItem = reqArr[idx]

                        match box reqItem with
                        | :? IProduceInternal as pi ->
                            let! struct (upHashOpt, _, _) =
                                pi.TryInspectWithoutRunningAsync (baseWorkDir, cacheDir, bypassDiskCache, snapshot, session)

                            match upHashOpt with
                            | ValueSome upHash ->
                                upstream[idx] <- struct (reqItem.Name, upHash)
                                idx <- idx + 1
                            | ValueNone -> allResolved <- false
                        | _ -> allResolved <- false

                    if not allResolved then
                        return ValueNone
                    else
                        let files = FileStamp.computeFilesDigest baseWorkDir cfg.Spec
                        let leafSyms = FileStamp.collectLeafSymbolDigests snapshot symbols

                        let stampHex = FileStamp.computeStampHex FileStamp.KindProduce cfg.Key files leafSyms upstream

                        let store = DiskCacheStore.GetOrCreateShared dir
                        let storeKey = DiskCacheStore.ProduceStoreKey cfg.Key
                        let! payloadOpt = store.TryLoadMatchingPayloadAsync (storeKey, stampHex)

                        match payloadOpt with
                        | ValueNone -> return ValueNone
                        | ValueSome payloadText ->
                            match cfg.Codec.Decode payloadText with
                            | Ok decodedVal -> return ValueSome decodedVal
                            | Error _ -> return ValueNone
                | _ -> return ValueNone
        }

    interface IProduceInfo with
        member _.Name = name
        member _.Symbols = symbols
        member _.Requires = requires
        member _.IsFirewall = isFirewall
        member _.HasDiskCache = hasDiskCache

    interface IProduceInternal with
        member this.Info = this :> IProduceInfo
        member _.RuleId = producerId
        member _.IsOwnDiskCached = ownDiskCache.IsSome

        member _.PopulateFileStampSnapshot(baseWorkDir: string, builder: Ranvier.Dag.SnapshotBuilder) =
            match ownDiskCache with
            | ValueSome cfg ->
                let files = FileStamp.computeFilesDigest baseWorkDir cfg.Spec
                let fileSetHash = FileStamp.computeFileSetHash files
                builder.Set (cfg.FileStampInput, fileSetHash)
            | ValueNone -> ()

        member _.ValidateWarm(session: Ranvier.Dag.Session) =
            (session.ValidateSync (rule, ())).IsSome

        member _.DemandHashAsync(session: Ranvier.Dag.Session) =
            task {
                let! nr = session.Demand (rule, ())
                return nr.Hash
            }

        member _.TryGetCachedHashSync(session: Ranvier.Dag.Session) =
            match session.ValidateSync (rule, ()) with
            | Some nr -> ValueSome nr.Hash
            | None -> ValueNone

        member _.DemandStableHashComputed(inv: InvocationRuntime) =
            if isFirewall || ownDiskCache.IsSome then
                Ranvier.Dag.Demand.demand rule ()
                |> Ranvier.Dag.Computed.map (fun nr -> nr.Hash)
            else
                ProduceGraphHelpers.demandLeafSymbols symbols
                |> Ranvier.Dag.Computed.bind (fun () ->
                    ProduceGraphHelpers.demandUpstreamStableHashesComputed inv requires
                    |> Ranvier.Dag.Computed.map (fun upstream ->
                        let leafSyms = FileStamp.collectLeafSymbolDigests inv.Snapshot symbols
                        FileStamp.computeDerivedProducerStableHash name leafSyms upstream))

        member this.DemandStableHashAsync(inv: InvocationRuntime, stageToken: CancellationToken) =
            task {
                let prev = InvocationRuntimeRegistry.ambient.Value
                InvocationRuntimeRegistry.ambient.Value <- ValueSome inv

                try
                    let comp = (this :> IProduceInternal).DemandStableHashComputed inv
                    let runTask = inv.Session.Run (comp)
                    inv.TrackTask (runTask :> Task)

                    if stageToken.CanBeCanceled then
                        return! runTask.WaitAsync (stageToken)
                    else
                        return! runTask
                finally
                    InvocationRuntimeRegistry.ambient.Value <- prev
            }

        member _.TryInspectWithoutRunningAsync
            (baseWorkDir: string, cacheDir: string option, bypassDiskCache: bool, snapshot: Ranvier.Dag.Snapshot, session: Ranvier.Dag.Session)
            =
            task {
                let collectUpstreamWithoutRunning () : Task<struct (string * Ranvier.Dag.Hash)[] voption> =
                    task {
                        let reqArr = List.toArray requires
                        let acc = Array.zeroCreate<struct (string * Ranvier.Dag.Hash)> reqArr.Length
                        let mutable idx = 0
                        let mutable allResolved = true

                        while idx < reqArr.Length && allResolved do
                            let reqItem = reqArr[idx]

                            match box reqItem with
                            | :? IProduceInternal as pi ->
                                let! struct (upHashOpt, _, _) =
                                    pi.TryInspectWithoutRunningAsync (baseWorkDir, cacheDir, bypassDiskCache, snapshot, session)

                                match upHashOpt with
                                | ValueSome upHash ->
                                    acc[idx] <- struct (reqItem.Name, upHash)
                                    idx <- idx + 1
                                | ValueNone -> allResolved <- false
                            | _ -> allResolved <- false

                        if allResolved then
                            return ValueSome acc
                        else
                            return ValueNone
                    }

                match session.ValidateSync (rule, ()) with
                | Some nr ->
                    if isFirewall || ownDiskCache.IsSome then
                        return struct (ValueSome nr.Hash, true, false)
                    else
                        let! upOpt = collectUpstreamWithoutRunning ()

                        match upOpt with
                        | ValueSome upstream ->
                            let leafSyms = FileStamp.collectLeafSymbolDigests snapshot symbols
                            let h = FileStamp.computeDerivedProducerStableHash name leafSyms upstream
                            return struct (ValueSome h, true, false)
                        | ValueNone -> return struct (ValueSome nr.Hash, true, false)
                | None ->
                    match ownDiskCache, cacheDir with
                    | ValueSome cfg, Some dir when not bypassDiskCache ->
                        let! upOpt = collectUpstreamWithoutRunning ()

                        match upOpt with
                        | ValueNone -> return struct (ValueNone, false, false)
                        | ValueSome upstream ->
                            let files = FileStamp.computeFilesDigest baseWorkDir cfg.Spec
                            let leafSyms = FileStamp.collectLeafSymbolDigests snapshot symbols

                            let stampHex = FileStamp.computeStampHex FileStamp.KindProduce cfg.Key files leafSyms upstream

                            let store = DiskCacheStore.GetOrCreateShared dir
                            let storeKey = DiskCacheStore.ProduceStoreKey cfg.Key
                            let! payloadOpt = store.TryLoadMatchingPayloadAsync (storeKey, stampHex)

                            match payloadOpt with
                            | ValueNone -> return struct (ValueNone, false, false)
                            | ValueSome payloadText ->
                                match cfg.Codec.Decode payloadText with
                                | Ok decodedVal ->
                                    let h = cfg.PayloadHasher.Hash decodedVal
                                    return struct (ValueSome h, false, true)
                                | Error _ -> return struct (ValueNone, false, false)
                    | _ ->
                        if not isFirewall && ownDiskCache.IsNone then
                            let! upOpt = collectUpstreamWithoutRunning ()

                            match upOpt with
                            | ValueSome upstream ->
                                let leafSyms = FileStamp.collectLeafSymbolDigests snapshot symbols
                                let h = FileStamp.computeDerivedProducerStableHash name leafSyms upstream
                                return struct (ValueSome h, false, false)
                            | ValueNone -> return struct (ValueNone, false, false)
                        else
                            return struct (ValueNone, false, false)
            }

/// Applicative dependency bundle combining CLI <c>Input&lt;'T&gt;</c> readers and incremental <c>Produce&lt;'T&gt;</c> rules.
[<Sealed; NoEquality; NoComparison>]
type StageDep<'T>
    internal
    (
        symbols: RegisteredSymbol list,
        producers: IProduceInfo list,
        hasDiskCache: bool,
        evalComputed: InvocationRuntime -> Ranvier.Dag.Computed<'T>,
        tryEvalWarmSync: Ranvier.Dag.Session * ParseResult * Redactor -> 'T voption,
        tryEvalWithoutRunningAsync:
            string * string option * bool * Ranvier.Dag.Snapshot * Ranvier.Dag.Session * ParseResult * Redactor -> Task<'T voption>
    ) =

    /// Deduplicated CLI symbols required by all bound inputs and transitive producers.
    member _.Symbols: RegisteredSymbol list = symbols

    /// Deduplicated direct <c>Produce</c> dependencies bound by this dependency bundle.
    member _.Producers: IProduceInfo list = producers

    member internal _.HasDiskCache: bool = hasDiskCache

    member internal _.EvalComputed: InvocationRuntime -> Ranvier.Dag.Computed<'T> = evalComputed

    member internal _.TryEvalWarmSync: Ranvier.Dag.Session * ParseResult * Redactor -> 'T voption = tryEvalWarmSync

    member internal _.TryEvalWithoutRunningAsync = tryEvalWithoutRunningAsync

/// Constructors and applicative combinators for <c>StageDep&lt;'T&gt;</c>.
[<RequireQualifiedAccess>]
module StageDep =
    /// Lifts a CLI <c>Input&lt;'T&gt;</c> (including <c>Opt&lt;'T&gt;</c> and <c>Arg&lt;'T&gt;</c>) into a <c>StageDep&lt;'T&gt;</c>, recording leaf snapshot edges when demanded inside <c>Produce</c>.
    let ofInput (source: #Input<'T>) : StageDep<'T> =
        if isNull (box source) then
            raise (ArgumentNullException (nameof source))

        let inp = source :> Input<'T>
        let directSymbols = inp.Symbols

        let evalComputed (inv: InvocationRuntime) : Ranvier.Dag.Computed<'T> =
            ProduceGraphHelpers.demandLeafSymbols directSymbols
            |> Ranvier.Dag.Computed.map (fun () -> inp.Read (inv.ParseResult, inv.Redactor))

        let tryWarm (_session: Ranvier.Dag.Session, pr: ParseResult, redactor: Redactor) : 'T voption =
            ValueSome (inp.Read (pr, redactor))

        let tryNoRun (_workDir, _cacheDir, _bypass, _snapshot, _session, pr: ParseResult, redactor: Redactor) =
            Task.FromResult (ValueSome (inp.Read (pr, redactor)))

        StageDep<'T>(directSymbols, [], false, evalComputed, tryWarm, tryNoRun)

    /// Lifts an incremental <c>Produce&lt;'T&gt;</c> rule into a <c>StageDep&lt;'T&gt;</c>.
    let ofProduce (producer: Produce<'T>) : StageDep<'T> =
        if isNull (box producer) then
            raise (ArgumentNullException (nameof producer))

        let info = producer :> IProduceInfo

        let evalComputed (_inv: InvocationRuntime) : Ranvier.Dag.Computed<'T> =
            Ranvier.Dag.Demand.demandValue producer.Rule ()

        let tryWarm (session: Ranvier.Dag.Session, _pr: ParseResult, _redactor: Redactor) : 'T voption =
            match session.ValidateSync (producer.Rule, ()) with
            | Some nr -> ValueSome nr.Value
            | None -> ValueNone

        let tryNoRun (workDir, cacheDir, bypass, snapshot, session, _pr, _redactor) =
            producer.TryEvalWithoutRunningAsync (workDir, cacheDir, bypass, snapshot, session)

        StageDep<'T>(producer.Symbols, [ info ], producer.HasDiskCache, evalComputed, tryWarm, tryNoRun)

    /// Pairs two <c>StageDep</c> dependencies concurrently across <c>Ranvier.Dag</c> fibers while deduplicating symbols and producer references.
    let zip (left: StageDep<'A>) (right: StageDep<'B>) : StageDep<'A * 'B> =
        if isNull (box left) then
            raise (ArgumentNullException (nameof left))

        if isNull (box right) then
            raise (ArgumentNullException (nameof right))

        let symbols = Input.unionSymbols [ left.Symbols; right.Symbols ]

        let producers = ProduceGraphHelpers.unionProducers [ left.Producers; right.Producers ]

        let hasDiskCache = left.HasDiskCache || right.HasDiskCache

        let evalComputed (inv: InvocationRuntime) : Ranvier.Dag.Computed<'A * 'B> =
            Ranvier.Dag.Computed.zipParallel (left.EvalComputed inv) (right.EvalComputed inv)

        let tryWarm (session: Ranvier.Dag.Session, pr: ParseResult, redactor: Redactor) : ('A * 'B) voption =
            match left.TryEvalWarmSync (session, pr, redactor), right.TryEvalWarmSync (session, pr, redactor) with
            | ValueSome a, ValueSome b -> ValueSome (a, b)
            | _ -> ValueNone

        let tryNoRun (workDir, cacheDir, bypass, snapshot, session, pr, redactor) =
            task {
                let! aOpt = left.TryEvalWithoutRunningAsync (workDir, cacheDir, bypass, snapshot, session, pr, redactor)

                match aOpt with
                | ValueNone -> return ValueNone
                | ValueSome a ->
                    let! bOpt = right.TryEvalWithoutRunningAsync (workDir, cacheDir, bypass, snapshot, session, pr, redactor)

                    match bOpt with
                    | ValueSome b -> return ValueSome (a, b)
                    | ValueNone -> return ValueNone
            }

        StageDep<'A * 'B>(symbols, producers, hasDiskCache, evalComputed, tryWarm, tryNoRun)

/// Internal step carrier for <c>produce</c> and <c>produceFirewall</c> bodies that bind CLI inputs or upstream producers.
[<Struct; NoEquality; NoComparison>]
type BoundProduceBody<'T> =
    internal
        { Symbols: RegisteredSymbol list
          Requires: IProduceInfo list
          HasDiskCache: bool
          BuildStep: InvocationRuntime -> Ranvier.Dag.Computed<Proc<'T>> }

module private ProduceRuleCompilation =
    let requireValidName (name: string) : unit =
        if isNull name then
            raise (ArgumentNullException (nameof name))

        if String.IsNullOrWhiteSpace name then
            raise (ArgumentException ("Producer name must not be empty or whitespace.", nameof name))

    let executeProcInComputed (producerName: string) (inv: InvocationRuntime) (step: Proc<'T>) : Ranvier.Dag.Computed<'T> =
        Ranvier.Dag.Computed.ofTask (fun sessionCt ->
            let runTask =
                task {
                    let prev = InvocationRuntimeRegistry.ambient.Value
                    InvocationRuntimeRegistry.ambient.Value <- ValueSome inv

                    try
                        let runtime = { inv.StepRuntime with CancellationToken = sessionCt }

                        let! res = Proc.execute runtime step

                        match res with
                        | Ok value -> return value
                        | Error fk -> return raise (ProduceFailedException (producerName, fk))
                    finally
                        InvocationRuntimeRegistry.ambient.Value <- prev
                }

            inv.TrackTask (runTask :> Task)
            runTask)

    let bindDep (dep: StageDep<'A>) (cont: 'A -> Proc<'T>) : BoundProduceBody<'T> =
        if isNull (box dep) then
            raise (ArgumentNullException (nameof dep))

        if isNull (box cont) then
            raise (ArgumentNullException (nameof cont))

        { Symbols = dep.Symbols
          Requires = dep.Producers
          HasDiskCache = dep.HasDiskCache
          BuildStep =
            fun inv ->
                dep.EvalComputed inv
                |> Ranvier.Dag.Computed.map (fun value ->
                    try
                        cont value
                    with
                    | :? ThreadInterruptedException as tie ->
                        System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw tie
                        Unchecked.defaultof<_>
                    | :? Ranvier.Dag.CycleDetected as cd ->
                        System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw cd
                        Unchecked.defaultof<_>
                    | ex -> { Instr = FromTask (fun _ -> Task.FromResult (Error (FailureKind.ExceptionRaised ex))) }) }

    let buildDerivedFromProc (name: string) (body: Proc<'T>) : Produce<'T> =
        requireValidName name

        let computeBody () =
            InvocationRuntimeRegistry.readInComputed ()
            |> Ranvier.Dag.Computed.bind (fun inv -> executeProcInComputed name inv body)

        let rule = Ranvier.Dag.Rule.derived name (Ranvier.Dag.Retention.Count 1) Ranvier.Dag.Hasher.unit computeBody

        Produce<'T>(name, rule, computeBody, ValueNone, ValueNone, [], [], false, false)

    let buildDerivedFromBound (name: string) (body: BoundProduceBody<'T>) : Produce<'T> =
        requireValidName name

        let computeBody () =
            InvocationRuntimeRegistry.readInComputed ()
            |> Ranvier.Dag.Computed.bind (fun inv ->
                body.BuildStep inv
                |> Ranvier.Dag.Computed.bind (fun step -> executeProcInComputed name inv step))

        let rule = Ranvier.Dag.Rule.derived name (Ranvier.Dag.Retention.Count 1) Ranvier.Dag.Hasher.unit computeBody

        Produce<'T>(name, rule, computeBody, ValueNone, ValueNone, body.Symbols, body.Requires, false, body.HasDiskCache)

    let buildFirewallFromProc (name: string) (hasher: Ranvier.Dag.IHasher<'T>) (body: Proc<'T>) : Produce<'T> =
        requireValidName name

        if isNull (box hasher) then
            raise (ArgumentNullException (nameof hasher))

        let computeBody () =
            InvocationRuntimeRegistry.readInComputed ()
            |> Ranvier.Dag.Computed.bind (fun inv -> executeProcInComputed name inv body)

        let rule = Ranvier.Dag.Rule.firewall name (Ranvier.Dag.Retention.Count 1) Ranvier.Dag.Hasher.unit hasher computeBody

        Produce<'T>(name, rule, computeBody, ValueSome hasher, ValueNone, [], [], true, false)

    let buildFirewallFromBound (name: string) (hasher: Ranvier.Dag.IHasher<'T>) (body: BoundProduceBody<'T>) : Produce<'T> =
        requireValidName name

        if isNull (box hasher) then
            raise (ArgumentNullException (nameof hasher))

        let computeBody () =
            InvocationRuntimeRegistry.readInComputed ()
            |> Ranvier.Dag.Computed.bind (fun inv ->
                body.BuildStep inv
                |> Ranvier.Dag.Computed.bind (fun step -> executeProcInComputed name inv step))

        let rule = Ranvier.Dag.Rule.firewall name (Ranvier.Dag.Retention.Count 1) Ranvier.Dag.Hasher.unit hasher computeBody

        Produce<'T>(name, rule, computeBody, ValueSome hasher, ValueNone, body.Symbols, body.Requires, true, body.HasDiskCache)

/// Computation expression builder for derived <c>Produce&lt;'T&gt;</c> rules (<c>produce "name" { ... }</c>).
[<Sealed>]
type ProduceBuilder(name: string) =
    do ProduceRuleCompilation.requireValidName name

    /// Yields a <c>Cmd</c> for streamed execution inside the producer body.
    member _.Yield(c: Cmd) : Proc<unit> =
        proc.Yield (c)

    /// Wraps a pure result value in <c>Proc&lt;'T&gt;</c>.
    member _.Return(value: 'T) : Proc<'T> =
        proc.Return (value)

    /// Returns a <c>Proc&lt;'T&gt;</c> computation directly.
    member _.ReturnFrom(source: Proc<'T>) : Proc<'T> =
        proc.ReturnFrom (source)

    /// Returns a no-op <c>Proc&lt;unit&gt;</c> step.
    member _.Zero() : Proc<unit> =
        proc.Zero ()

    /// Sequences a <c>Proc&lt;unit&gt;</c> step before a subsequent <c>Proc&lt;'T&gt;</c>.
    member _.Combine(first: Proc<unit>, second: Proc<'T>) : Proc<'T> =
        proc.Combine (first, second)

    /// Delays a pure <c>Proc&lt;'T&gt;</c> producer body.
    member _.Delay(thunk: unit -> Proc<'T>) : Proc<'T> =
        proc.Delay (thunk)

    /// Delays a dependency-bound producer body.
    member _.Delay(thunk: unit -> BoundProduceBody<'T>) : BoundProduceBody<'T> =
        if isNull (box thunk) then
            raise (ArgumentNullException (nameof thunk))

        thunk ()

    /// Binds a runtime <c>Proc&lt;'A&gt;</c> step into the remaining <c>Proc&lt;'T&gt;</c> body.
    member _.Bind(step: Proc<'A>, cont: 'A -> Proc<'T>) : Proc<'T> =
        proc.Bind (step, cont)

    /// Binds a CLI <c>Input&lt;'A&gt;</c> (including <c>Opt&lt;'A&gt;</c> and <c>Arg&lt;'A&gt;</c>) at the top of the producer body.
    member _.Bind(input: Input<'A>, cont: 'A -> Proc<'T>) : BoundProduceBody<'T> =
        ProduceRuleCompilation.bindDep (StageDep.ofInput input) cont

    /// Binds an upstream <c>Produce&lt;'A&gt;</c> rule at the top of the producer body.
    member _.Bind(producer: Produce<'A>, cont: 'A -> Proc<'T>) : BoundProduceBody<'T> =
        ProduceRuleCompilation.bindDep (StageDep.ofProduce producer) cont

    /// Binds a composite <c>StageDep&lt;'A&gt;</c> bundle at the top of the producer body.
    member _.Bind(dep: StageDep<'A>, cont: 'A -> Proc<'T>) : BoundProduceBody<'T> =
        ProduceRuleCompilation.bindDep dep cont

    /// Merges two CLI <c>Input</c> sources bound via <c>let! ... and! ...</c>.
    member _.MergeSources(left: Input<'A>, right: Input<'B>) : Input<'A * 'B> =
        Input.zip left right

    /// Merges two <c>Produce</c> rules bound via <c>let! ... and! ...</c>.
    member _.MergeSources(left: Produce<'A>, right: Produce<'B>) : StageDep<'A * 'B> =
        StageDep.zip (StageDep.ofProduce left) (StageDep.ofProduce right)

    /// Merges a CLI <c>Input</c> and a <c>Produce</c> rule bound via <c>let! ... and! ...</c>.
    member _.MergeSources(left: Input<'A>, right: Produce<'B>) : StageDep<'A * 'B> =
        StageDep.zip (StageDep.ofInput left) (StageDep.ofProduce right)

    /// Merges a <c>Produce</c> rule and a CLI <c>Input</c> bound via <c>let! ... and! ...</c>.
    member _.MergeSources(left: Produce<'A>, right: Input<'B>) : StageDep<'A * 'B> =
        StageDep.zip (StageDep.ofProduce left) (StageDep.ofInput right)

    /// Merges a <c>StageDep</c> bundle and a CLI <c>Input</c> bound via <c>let! ... and! ...</c>.
    member _.MergeSources(left: StageDep<'A>, right: Input<'B>) : StageDep<'A * 'B> =
        StageDep.zip left (StageDep.ofInput right)

    /// Merges a CLI <c>Input</c> and a <c>StageDep</c> bundle bound via <c>let! ... and! ...</c>.
    member _.MergeSources(left: Input<'A>, right: StageDep<'B>) : StageDep<'A * 'B> =
        StageDep.zip (StageDep.ofInput left) right

    /// Merges a <c>StageDep</c> bundle and a <c>Produce</c> rule bound via <c>let! ... and! ...</c>.
    member _.MergeSources(left: StageDep<'A>, right: Produce<'B>) : StageDep<'A * 'B> =
        StageDep.zip left (StageDep.ofProduce right)

    /// Merges a <c>Produce</c> rule and a <c>StageDep</c> bundle bound via <c>let! ... and! ...</c>.
    member _.MergeSources(left: Produce<'A>, right: StageDep<'B>) : StageDep<'A * 'B> =
        StageDep.zip (StageDep.ofProduce left) right

    /// Merges two <c>StageDep</c> bundles bound via <c>let! ... and! ...</c>.
    member _.MergeSources(left: StageDep<'A>, right: StageDep<'B>) : StageDep<'A * 'B> =
        StageDep.zip left right

    /// Executes a <c>while</c> loop inside the <c>Proc</c> body.
    member _.While(guard: unit -> bool, body: Proc<unit>) : Proc<unit> =
        proc.While (guard, body)

    /// Ensures a synchronous cleanup action executes when the <c>Proc</c> body exits.
    member _.TryFinally(body: Proc<'T>, compensation: unit -> unit) : Proc<'T> =
        proc.TryFinally (body, compensation)

    /// Deterministically disposes an <c>IDisposable</c> resource when the <c>Proc</c> scope exits.
    member _.Using<'D, 'T when 'D :> IDisposable>(resource: 'D, body: 'D -> Proc<'T>) : Proc<'T> =
        proc.Using (resource, body)

    /// Iterates sequentially over a sequence inside the <c>Proc</c> body.
    member _.For(items: seq<'A>, body: 'A -> Proc<unit>) : Proc<unit> =
        proc.For (items, body)

    /// Finalizes a pure <c>Proc&lt;'T&gt;</c> body into a derived <c>Produce&lt;'T&gt;</c> rule.
    member _.Run(body: Proc<'T>) : Produce<'T> =
        ProduceRuleCompilation.buildDerivedFromProc name body

    /// Finalizes a dependency-bound body into a derived <c>Produce&lt;'T&gt;</c> rule.
    member _.Run(body: BoundProduceBody<'T>) : Produce<'T> =
        ProduceRuleCompilation.buildDerivedFromBound name body

/// Computation expression builder for content-firewall <c>Produce&lt;'T&gt;</c> rules (<c>produceFirewall "name" hasher { ... }</c>).
[<Sealed>]
type ProduceFirewallBuilder<'T>(name: string, hasher: Ranvier.Dag.IHasher<'T>) =
    do
        ProduceRuleCompilation.requireValidName name

        if isNull (box hasher) then
            raise (ArgumentNullException (nameof hasher))

    /// Yields a <c>Cmd</c> for streamed execution inside the firewall producer body.
    member _.Yield(c: Cmd) : Proc<unit> =
        proc.Yield (c)

    /// Wraps a pure result value in <c>Proc&lt;'T&gt;</c>.
    member _.Return(value: 'T) : Proc<'T> =
        proc.Return (value)

    /// Returns a <c>Proc&lt;'T&gt;</c> computation directly.
    member _.ReturnFrom(source: Proc<'T>) : Proc<'T> =
        proc.ReturnFrom (source)

    /// Returns a no-op <c>Proc&lt;unit&gt;</c> step.
    member _.Zero() : Proc<unit> =
        proc.Zero ()

    /// Sequences a <c>Proc&lt;unit&gt;</c> step before a subsequent <c>Proc&lt;'U&gt;</c>.
    member _.Combine(first: Proc<unit>, second: Proc<'U>) : Proc<'U> =
        proc.Combine (first, second)

    /// Delays a <c>Proc&lt;'U&gt;</c> computation inside the firewall producer body.
    member _.Delay(thunk: unit -> Proc<'U>) : Proc<'U> =
        proc.Delay (thunk)

    /// Delays a dependency-bound firewall producer body.
    member _.Delay(thunk: unit -> BoundProduceBody<'T>) : BoundProduceBody<'T> =
        if isNull (box thunk) then
            raise (ArgumentNullException (nameof thunk))

        thunk ()

    /// Binds a runtime <c>Proc&lt;'A&gt;</c> step into the remaining <c>Proc&lt;'U&gt;</c> body.
    member _.Bind(step: Proc<'A>, cont: 'A -> Proc<'U>) : Proc<'U> =
        proc.Bind (step, cont)

    /// Binds a CLI <c>Input&lt;'A&gt;</c> (including <c>Opt&lt;'A&gt;</c> and <c>Arg&lt;'A&gt;</c>) at the top of the firewall producer body.
    member _.Bind(input: Input<'A>, cont: 'A -> Proc<'T>) : BoundProduceBody<'T> =
        ProduceRuleCompilation.bindDep (StageDep.ofInput input) cont

    /// Binds an upstream <c>Produce&lt;'A&gt;</c> rule at the top of the firewall producer body.
    member _.Bind(producer: Produce<'A>, cont: 'A -> Proc<'T>) : BoundProduceBody<'T> =
        ProduceRuleCompilation.bindDep (StageDep.ofProduce producer) cont

    /// Binds a composite <c>StageDep&lt;'A&gt;</c> bundle at the top of the firewall producer body.
    member _.Bind(dep: StageDep<'A>, cont: 'A -> Proc<'T>) : BoundProduceBody<'T> =
        ProduceRuleCompilation.bindDep dep cont

    /// Merges two CLI <c>Input</c> sources bound via <c>let! ... and! ...</c>.
    member _.MergeSources(left: Input<'A>, right: Input<'B>) : Input<'A * 'B> =
        Input.zip left right

    /// Merges two <c>Produce</c> rules bound via <c>let! ... and! ...</c>.
    member _.MergeSources(left: Produce<'A>, right: Produce<'B>) : StageDep<'A * 'B> =
        StageDep.zip (StageDep.ofProduce left) (StageDep.ofProduce right)

    /// Merges a CLI <c>Input</c> and a <c>Produce</c> rule bound via <c>let! ... and! ...</c>.
    member _.MergeSources(left: Input<'A>, right: Produce<'B>) : StageDep<'A * 'B> =
        StageDep.zip (StageDep.ofInput left) (StageDep.ofProduce right)

    /// Merges a <c>Produce</c> rule and a CLI <c>Input</c> bound via <c>let! ... and! ...</c>.
    member _.MergeSources(left: Produce<'A>, right: Input<'B>) : StageDep<'A * 'B> =
        StageDep.zip (StageDep.ofProduce left) (StageDep.ofInput right)

    /// Merges a <c>StageDep</c> bundle and a CLI <c>Input</c> bound via <c>let! ... and! ...</c>.
    member _.MergeSources(left: StageDep<'A>, right: Input<'B>) : StageDep<'A * 'B> =
        StageDep.zip left (StageDep.ofInput right)

    /// Merges a CLI <c>Input</c> and a <c>StageDep</c> bundle bound via <c>let! ... and! ...</c>.
    member _.MergeSources(left: Input<'A>, right: StageDep<'B>) : StageDep<'A * 'B> =
        StageDep.zip (StageDep.ofInput left) right

    /// Merges a <c>StageDep</c> bundle and a <c>Produce</c> rule bound via <c>let! ... and! ...</c>.
    member _.MergeSources(left: StageDep<'A>, right: Produce<'B>) : StageDep<'A * 'B> =
        StageDep.zip left (StageDep.ofProduce right)

    /// Merges a <c>Produce</c> rule and a <c>StageDep</c> bundle bound via <c>let! ... and! ...</c>.
    member _.MergeSources(left: Produce<'A>, right: StageDep<'B>) : StageDep<'A * 'B> =
        StageDep.zip (StageDep.ofProduce left) right

    /// Merges two <c>StageDep</c> bundles bound via <c>let! ... and! ...</c>.
    member _.MergeSources(left: StageDep<'A>, right: StageDep<'B>) : StageDep<'A * 'B> =
        StageDep.zip left right

    /// Executes a <c>while</c> loop inside the <c>Proc</c> body.
    member _.While(guard: unit -> bool, body: Proc<unit>) : Proc<unit> =
        proc.While (guard, body)

    /// Ensures a synchronous cleanup action executes when the <c>Proc</c> body exits.
    member _.TryFinally(body: Proc<'U>, compensation: unit -> unit) : Proc<'U> =
        proc.TryFinally (body, compensation)

    /// Deterministically disposes an <c>IDisposable</c> resource when the <c>Proc</c> scope exits.
    member _.Using<'D, 'U when 'D :> IDisposable>(resource: 'D, body: 'D -> Proc<'U>) : Proc<'U> =
        proc.Using (resource, body)

    /// Iterates sequentially over a sequence inside the <c>Proc</c> body.
    member _.For(items: seq<'A>, body: 'A -> Proc<unit>) : Proc<unit> =
        proc.For (items, body)

    /// Finalizes a pure <c>Proc&lt;'T&gt;</c> body into a content-firewall <c>Produce&lt;'T&gt;</c> rule.
    member _.Run(body: Proc<'T>) : Produce<'T> =
        ProduceRuleCompilation.buildFirewallFromProc name hasher body

    /// Finalizes a dependency-bound body into a content-firewall <c>Produce&lt;'T&gt;</c> rule.
    member _.Run(body: BoundProduceBody<'T>) : Produce<'T> =
        ProduceRuleCompilation.buildFirewallFromBound name hasher body

/// Combinators over incremental <c>Produce&lt;'T&gt;</c> rules.
[<RequireQualifiedAccess>]
module Produce =
    /// Returns a pure constant <c>Produce&lt;'T&gt;</c> rule with zero dependencies.
    let ret (name: string) (value: 'T) : Produce<'T> =
        ProduceRuleCompilation.buildDerivedFromProc name (Proc.ret value)

    /// Attaches persistent cross-process disk caching to a <c>Produce&lt;'T&gt;</c> rule, hashing matched files, bound CLI symbols, and upstream producer digests via <c>XxHash128</c> and persisting values via <c>Ranvier.Persistence.FileStateStore</c>.
    let cacheByFiles (key: string) (codec: Ranvier.Wire.WireCodec<'T>) (spec: FileStampSpec) (source: Produce<'T>) : Produce<'T> =
        FileStamp.validateKey (nameof key) key

        if isNull (box codec) then
            raise (ArgumentNullException (nameof codec))

        FileStamp.validateSpec (nameof spec) spec

        if isNull (box source) then
            raise (ArgumentNullException (nameof source))

        let payloadHasher =
            match source.ExplicitHasher with
            | ValueSome h -> h
            | ValueNone -> Ranvier.Dag.Hasher.ofFn (fun v -> Ranvier.Dag.Hash.ofString (codec.Encode v))

        let fileStampInput = InvocationRuntimeRegistry.allocFileStampInput key
        let storeKey = DiskCacheStore.ProduceStoreKey key
        let innerCompute = source.ComputeBody

        let cachedCompute () : Ranvier.Dag.Computed<'T> =
            InvocationRuntimeRegistry.readInComputed ()
            |> Ranvier.Dag.Computed.bind (fun inv ->
                Ranvier.Dag.Demand.inputValue InvocationRuntimeRegistry.bypassNonceInput.Key
                |> Ranvier.Dag.Computed.bind (fun _ ->
                    Ranvier.Dag.Demand.input fileStampInput.Key
                    |> Ranvier.Dag.Computed.bind (fun _ ->
                        ProduceGraphHelpers.demandLeafSymbols source.Symbols
                        |> Ranvier.Dag.Computed.bind (fun () ->
                            ProduceGraphHelpers.demandUpstreamStableHashesComputed inv source.Requires
                            |> Ranvier.Dag.Computed.bind (fun upstreamDigests ->
                                let tryRestoreComp =
                                    Ranvier.Dag.Computed.ofTask (fun _ct ->
                                        let checkTask =
                                            task {
                                                let files = FileStamp.computeFilesDigest inv.StepRuntime.WorkDir spec

                                                let leafSyms = FileStamp.collectLeafSymbolDigests inv.Snapshot source.Symbols

                                                let stampHex =
                                                    FileStamp.computeStampHex FileStamp.KindProduce key files leafSyms upstreamDigests

                                                match inv.CacheStore with
                                                | Some store when not inv.BypassDiskCache ->
                                                    let! payloadOpt = store.TryLoadMatchingPayloadAsync (storeKey, stampHex)

                                                    match payloadOpt with
                                                    | ValueSome payloadText ->
                                                        match codec.Decode payloadText with
                                                        | Ok restored -> return struct (stampHex, ValueSome restored)
                                                        | Error _ -> return struct (stampHex, ValueNone)
                                                    | ValueNone -> return struct (stampHex, ValueNone)
                                                | _ -> return struct (stampHex, ValueNone)
                                            }

                                        inv.TrackTask (checkTask :> Task)
                                        checkTask)

                                tryRestoreComp
                                |> Ranvier.Dag.Computed.bind (fun (struct (stampHex, hitOpt)) ->
                                    match hitOpt with
                                    | ValueSome restored -> Ranvier.Dag.Computed.ret restored
                                    | ValueNone ->
                                        innerCompute ()
                                        |> Ranvier.Dag.Computed.bind (fun computedVal ->
                                            match inv.CacheStore with
                                            | None -> Ranvier.Dag.Computed.ret computedVal
                                            | Some store ->
                                                Ranvier.Dag.Computed.ofTask (fun _ct ->
                                                    let payloadText = codec.Encode computedVal

                                                    let saveTask = store.SaveEntryAsync (storeKey, stampHex, payloadText)

                                                    inv.TrackTask saveTask

                                                    task {
                                                        do! saveTask
                                                        return computedVal
                                                    }))))))))

        let cachedRule =
            Ranvier.Dag.Rule.firewall source.Name (Ranvier.Dag.Retention.Count 1) Ranvier.Dag.Hasher.unit payloadHasher cachedCompute

        let cfg: OwnDiskCacheConfig<'T> =
            { Key = key; Spec = spec; Codec = codec; PayloadHasher = payloadHasher; FileStampInput = fileStampInput }

        Produce<'T>(
            source.Name,
            cachedRule,
            innerCompute,
            source.ExplicitHasher,
            ValueSome cfg,
            source.Symbols,
            source.Requires,
            source.IsFirewall,
            true
        )

/// Auto-opened computation expression builders for <c>produce</c> and <c>produceFirewall</c>.
[<AutoOpen>]
module ProduceBuilderSyntax =
    /// Defines a derived incremental <c>Produce&lt;'T&gt;</c> rule memoized by upstream dependency digests.
    let produce (name: string) : ProduceBuilder =
        ProduceBuilder (name)

    /// Defines a content-firewall <c>Produce&lt;'T&gt;</c> rule enabling early cutoff when <c>hasher</c> produces an equal 128-bit output digest.
    let produceFirewall (name: string) (hasher: Ranvier.Dag.IHasher<'T>) : ProduceFirewallBuilder<'T> =
        ProduceFirewallBuilder<'T>(name, hasher)
