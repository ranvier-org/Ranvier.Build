namespace Ranvier.Build

open System
open System.Collections.Concurrent
open System.Collections.Generic
open System.IO
open System.Threading
open System.Threading.Tasks
open Ranvier

/// Configuration options for constructing a <c>BuildHost</c>.
[<NoEquality; NoComparison>]
type BuildHostOptions =
    {
        /// <c>Ranvier.Dag.EngineOptions</c> controlling worker permits, slice budget, and trace retention.
        EngineOptions: Ranvier.Dag.EngineOptions
        /// Optional runtime determinism verification policy applied to <c>DagEngine</c>.
        DeterminismCheck: Ranvier.Dag.DeterminismCheck
        /// Optional root directory for persistent cross-invocation disk cache entries (<c>.ranvier-build/cache</c> when enabled by CLI).
        CacheDir: string option
        /// Wall-clock and timestamp provider used for stage and invocation timing measurements.
        TimeProvider: TimeProvider
    }

    /// Default host options (<c>EngineOptions.Default</c>, <c>DeterminismCheck.Off</c>, <c>CacheDir = None</c>, <c>TimeProvider.System</c>).
    static member Default: BuildHostOptions =
        { EngineOptions = Ranvier.Dag.EngineOptions.Default
          DeterminismCheck = Ranvier.Dag.DeterminismCheck.Off
          CacheDir = None
          TimeProvider = TimeProvider.System }

[<Sealed>]
type private DedicatedHostGraphDispatcher(queue: BlockingCollection<unit -> unit>) =
    interface IGraphDispatcher with
        member _.Post(drain: Action) =
            try
                if not queue.IsAddingCompleted then
                    queue.Add (fun () -> drain.Invoke ())
            with
            | :? InvalidOperationException
            | :? ObjectDisposedException -> ()

[<NoEquality; NoComparison>]
type private ActiveInvocationEntry = { Cts: CancellationTokenSource; Completion: Task }

/// Stateful build host owning a <c>Ranvier.Dag.Engine</c>, a dedicated-thread reactive <c>Ranvier.Graph</c>, and optional persistent cache configuration.
[<Sealed; NoEquality; NoComparison>]
type BuildHost(?options: BuildHostOptions) =
    let opts = defaultArg options BuildHostOptions.Default

    do
        if isNull (box opts.TimeProvider) then
            raise (ArgumentNullException ("TimeProvider"))

    let normalizedCacheDir =
        match opts.CacheDir with
        | None -> None
        | Some dir ->
            if isNull dir then
                raise (ArgumentNullException ("CacheDir"))

            if String.IsNullOrWhiteSpace dir then
                raise (ArgumentException ("CacheDir must not be empty or whitespace.", "CacheDir"))

            Some (Path.GetFullPath dir)

    let dagEngine = new Ranvier.Dag.Engine (opts.EngineOptions)
    do dagEngine.DeterminismCheck <- opts.DeterminismCheck

    let workQueue = new BlockingCollection<unit -> unit> ()
    let dispatcher = DedicatedHostGraphDispatcher (workQueue) :> IGraphDispatcher

    let readyTcs =
        TaskCompletionSource<Graph * Signal<int> * Signal<int> * Signal<Map<string, StageOutcome voption>> * int>(
            TaskCreationOptions.RunContinuationsAsynchronously
        )

    let stoppedTcs = TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

    let dispatcherThread =
        let th =
            Thread (
                ThreadStart (fun () ->
                    SynchronizationContext.SetSynchronizationContext (null)
                    let mutable localGraph: Graph | null = null

                    try
                        let g = new Graph (GraphOptions.Default.WithDispatcher (dispatcher))
                        localGraph <- g

                        let stageCnt, stepCnt, statuses =
                            g.Run (fun () ->
                                let sc = createSignal 0
                                let stc = createSignal 0
                                let sts = createSignal Map.empty<string, StageOutcome voption>
                                sc, stc, sts)

                        readyTcs.TrySetResult ((g, stageCnt, stepCnt, statuses, Thread.CurrentThread.ManagedThreadId))
                        |> ignore

                        for item in workQueue.GetConsumingEnumerable () do
                            try
                                item ()
                            with _ ->
                                ()
                    with ex ->
                        readyTcs.TrySetException (ex) |> ignore

                    try
                        if not (isNull localGraph) then
                            localGraph.Run (fun () -> (localGraph :> IDisposable).Dispose())
                    with _ ->
                        ()

                    stoppedTcs.TrySetResult (()) |> ignore),
                IsBackground = true,
                Name = "Ranvier.Build.GraphDispatcher"
            )

        th.Start ()
        th

    let graph, activeStageCountSig, activeStepCountSig, stageStatusesSig, dispatcherThreadId =
        readyTcs.Task.GetAwaiter().GetResult()

    let lifecycleGate = obj ()
    let mutable disposed = 0
    let activeInvocations = Dictionary<int64, ActiveInvocationEntry>()
    let mutable nextInvId = 0L
    let flushHooks = ResizeArray<unit -> Task>()

    let cacheStores =
        let comparer =
            if OperatingSystem.IsWindows () then
                StringComparer.OrdinalIgnoreCase
            else
                StringComparer.Ordinal

        ConcurrentDictionary<string, DiskCacheStore>(comparer)

    let postToGraph (mutation: unit -> unit) : unit =
        if Volatile.Read (&disposed) = 0 then
            if Thread.CurrentThread.ManagedThreadId = dispatcherThreadId then
                graph.Run mutation
            else
                try
                    if not workQueue.IsAddingCompleted then
                        workQueue.Add (fun () -> graph.Run mutation)
                with
                | :? InvalidOperationException
                | :? ObjectDisposedException -> ()

    let runOnGraphCore (work: unit -> 'T) : 'T =
        if Volatile.Read (&disposed) <> 0 then
            raise (ObjectDisposedException (nameof BuildHost))

        if Thread.CurrentThread.ManagedThreadId = dispatcherThreadId then
            graph.Run work
        else
            let tcs = TaskCompletionSource<'T>(TaskCreationOptions.RunContinuationsAsynchronously)

            try
                workQueue.Add (fun () ->
                    try
                        let res = graph.Run work
                        tcs.TrySetResult (res) |> ignore
                    with ex ->
                        tcs.TrySetException (ex) |> ignore)
            with
            | :? InvalidOperationException
            | :? ObjectDisposedException -> raise (ObjectDisposedException (nameof BuildHost))

            tcs.Task.GetAwaiter().GetResult()

    /// Underlying incremental <c>Ranvier.Dag.Engine</c> retaining memoized <c>Produce</c> rules across invocations.
    member _.DagEngine: Ranvier.Dag.Engine = dagEngine

    /// Reactive <c>Ranvier.Graph</c> tracking live stage and step telemetry signals on the host's dedicated dispatcher thread.
    member _.Graph: Graph = graph

    /// Optional normalized directory path used for persistent disk cache storage.
    member _.CacheDir: string option = normalizedCacheDir

    /// <c>TimeProvider</c> used to measure stage and command durations and schedule timeouts.
    member _.TimeProvider: TimeProvider = opts.TimeProvider

    /// Reactive signal holding the number of currently executing stage scopes on this host.
    member _.ActiveStageCount: Signal<int> = activeStageCountSig

    /// Reactive signal holding the number of currently executing subprocess/async steps on this host.
    member _.ActiveStepCount: Signal<int> = activeStepCountSig

    /// Reactive signal mapping stage names to their live execution state (<c>ValueNone</c> while running, <c>ValueSome outcome</c> once settled).
    member _.StageStatuses: Signal<Map<string, StageOutcome voption>> = stageStatusesSig

    /// <c>true</c> after <c>Dispose()</c> has been called on this host.
    member _.IsDisposed: bool = Volatile.Read (&disposed) <> 0

    member internal _.GetOrCreateCacheStore(cacheDir: string) : DiskCacheStore =
        if isNull cacheDir then
            raise (ArgumentNullException (nameof cacheDir))

        if String.IsNullOrWhiteSpace cacheDir then
            raise (ArgumentException ("CacheDir must not be empty or whitespace.", nameof cacheDir))

        let normalized = Path.TrimEndingDirectorySeparator (Path.GetFullPath (cacheDir))
        cacheStores.GetOrAdd (normalized, fun dir -> DiskCacheStore.GetOrCreateShared (dir))

    member internal _.RunOnGraph(work: unit -> 'T) : 'T =
        runOnGraphCore work

    member internal _.PostToGraph(work: unit -> unit) : unit =
        postToGraph work

    member internal _.AdjustActiveStages(delta: int) : unit =
        postToGraph (fun () -> activeStageCountSig.Value <- max 0 (activeStageCountSig.Peek + delta))

    member internal _.AdjustActiveSteps(delta: int) : unit =
        postToGraph (fun () -> activeStepCountSig.Value <- max 0 (activeStepCountSig.Peek + delta))

    member internal _.SetStageStatus(stageName: string, status: StageOutcome voption) : unit =
        postToGraph (fun () -> stageStatusesSig.Value <- Map.add stageName status stageStatusesSig.Peek)

    member internal _.ResetStageStatuses() : unit =
        postToGraph (fun () -> stageStatusesSig.Value <- Map.empty)

    member internal _.RegisterFlushHook(flush: unit -> Task) : unit =
        lock lifecycleGate (fun () ->
            if Volatile.Read (&disposed) = 0 then
                flushHooks.Add (flush))

    member internal _.RegisterInvocation(cts: CancellationTokenSource, completion: Task) : IDisposable =
        let id =
            lock lifecycleGate (fun () ->
                if Volatile.Read (&disposed) <> 0 then
                    raise (ObjectDisposedException (nameof BuildHost))

                nextInvId <- nextInvId + 1L
                let assigned = nextInvId
                activeInvocations[assigned] <- { Cts = cts; Completion = completion }
                assigned)

        { new IDisposable with
            member _.Dispose() =
                lock lifecycleGate (fun () -> activeInvocations.Remove (id) |> ignore) }

    member private _.DisposeAsyncCore() : Task =
        task {
            if Interlocked.CompareExchange (&disposed, 1, 0) = 0 then
                let inflight, flushes =
                    lock lifecycleGate (fun () ->
                        let invs = Seq.toArray activeInvocations.Values
                        activeInvocations.Clear ()
                        let fs = flushHooks.ToArray ()
                        flushHooks.Clear ()
                        invs, fs)

                for entry in inflight do
                    try
                        entry.Cts.Cancel ()
                    with :? ObjectDisposedException ->
                        ()

                if inflight.Length > 0 then
                    let waitTasks = inflight |> Array.map _.Completion

                    try
                        do! Task.WhenAll (waitTasks)
                    with _ ->
                        ()

                for flush in flushes do
                    try
                        do! flush ()
                    with _ ->
                        ()

                try
                    workQueue.CompleteAdding ()
                with :? ObjectDisposedException ->
                    ()

                if
                    Thread.CurrentThread.ManagedThreadId
                    <> dispatcherThreadId
                then
                    try
                        do! stoppedTcs.Task
                    with _ ->
                        ()

                    dispatcherThread.Join ()

                try
                    workQueue.Dispose ()
                with _ ->
                    ()

                try
                    dagEngine.Dispose ()
                with _ ->
                    ()
        }

    /// Cancels in-flight invocations, awaits subprocess and teardown completion, flushes pending persistence hooks, drains and disposes <c>Graph</c> on its dispatcher thread, and disposes <c>DagEngine</c>.
    member this.Dispose() : unit =
        this.DisposeAsyncCore().GetAwaiter().GetResult()

    interface IDisposable with
        member this.Dispose() =
            this.Dispose ()

    interface IAsyncDisposable with
        member this.DisposeAsync() =
            ValueTask (this.DisposeAsyncCore ())
