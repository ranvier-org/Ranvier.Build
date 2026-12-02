namespace Ranvier.Build

open System
open System.Collections.Generic
open System.CommandLine
open System.IO
open System.Runtime.InteropServices
open System.Text
open System.Threading
open Ranvier.Build.Wire

[<NoEquality; NoComparison>]
type internal ExplainSubcommandInfo = { Name: string; Description: string option }

[<NoEquality; NoComparison>]
type internal ExplainCommandSpec =
    { Name: string
      Description: string option
      Kind: CommandKind
      WorkDir: string
      EffectiveCacheDir: string option
      BaseEnv: IReadOnlyDictionary<string, string> voption
      InheritedEnv: Map<string, string option>
      BypassDiskCache: bool
      ConsumerSymbols: RegisteredSymbol list
      AllSymbols: RegisteredSymbol list
      Subcommands: ExplainSubcommandInfo list
      ActionStaticCommands: (ParseResult -> Redactor -> Cmd list * bool) voption
      Stages: Stage list }

/// Side-effect-free <c>--explain</c> and <c>--explain --json</c> inspection over commands, producers, and stage trees.
module internal Explain =
    let private normalizeBaseWorkDir (workDir: string) : string =
        if String.IsNullOrWhiteSpace workDir then
            Directory.GetCurrentDirectory ()
        else
            Path.GetFullPath workDir

    let private evaluateConditionSpec (spec: StageConditionSpec) (runtime: StepRuntime) : struct (bool * string voption) =
        match spec with
        | PureCondition (passed, reason) -> struct (passed, reason)
        | EnvCondition variable ->
            let envDict = StepRuntime.buildContextEnv runtime
            let mutable v = ""

            if
                envDict.TryGetValue (variable, &v)
                && not (String.IsNullOrWhiteSpace v)
            then
                struct (true, ValueNone)
            else
                struct (false, ValueSome $"environment variable '{variable}' is not set")
        | PlatformCondition platform ->
            if RuntimeInformation.IsOSPlatform (platform) then
                struct (true, ValueNone)
            else
                struct (false, ValueSome ("requires platform " + platform.ToString ()))

    let private evaluatePreGuards (guards: PreProducerGuard list) (pr: ParseResult) (redactor: Redactor) : struct (bool * string voption) =
        let mutable passed = true
        let mutable skipReason: string voption = ValueNone
        let mutable rest = guards

        while passed && not rest.IsEmpty do
            let g = rest.Head
            rest <- rest.Tail
            let struct (ok, reason) = g.Evaluate pr redactor

            if not ok then
                passed <- false
                skipReason <- reason

        struct (passed, skipReason)

    let private isExplicitSymbolResult (sr: Parsing.SymbolResult | null) : bool =
        match sr with
        | null -> false
        | :? Parsing.OptionResult as orRes -> not orRes.Implicit
        | :? Parsing.ArgumentResult as arRes -> not arRes.Implicit
        | _ -> sr.Tokens.Count > 0

    let private resolveBoundInputs (parseResult: ParseResult) (redactor: Redactor) (symbols: RegisteredSymbol list) : BoundInputDoc list =
        let deduped = Input.unionSymbols [ symbols ]
        let acc = ResizeArray<BoundInputDoc>(deduped.Length)

        for sym in deduped do
            let sr = parseResult.GetResult (sym.Symbol)

            let valueOpt =
                if isExplicitSymbolResult sr then
                    if sr.Tokens.Count = 0 then
                        match sym.Kind with
                        | InputValueKind.Boolean -> Some "true"
                        | _ ->
                            match sym.DefaultPreview () with
                            | ValueSome d -> Some (if sym.IsSensitive then "***" else redactor.Mask d)
                            | ValueNone -> None
                    elif sym.IsSensitive then
                        let mutable anyNonBlank = false

                        for tok in sr.Tokens do
                            if not (String.IsNullOrWhiteSpace tok.Value) then
                                anyNonBlank <- true

                        if anyNonBlank then Some "***" else None
                    elif sr.Tokens.Count = 1 then
                        Some (redactor.Mask sr.Tokens[0].Value)
                    else
                        let joined = String.Join (", ", [ for tok in sr.Tokens -> tok.Value ])
                        Some (redactor.Mask joined)
                else
                    match sym.DefaultPreview () with
                    | ValueSome d -> Some (if sym.IsSensitive then d else redactor.Mask d)
                    | ValueNone -> None

            acc.Add ({ Name = sym.Symbol.Name; IsArgument = sym.IsArgument; IsSensitive = sym.IsSensitive; Value = valueOpt })

        List.ofSeq acc

    [<NoEquality; NoComparison>]
    type private StageWalkAcc =
        { mutable Runtime: StepRuntime
          mutable SkippedReason: string option
          mutable Parallelism: int option
          mutable ContinueOnFailure: bool
          mutable CommandsTruncated: bool
          Commands: ResizeArray<string>
          Nested: ResizeArray<StageExplainDoc> }

    let private applyWalkDirective (acc: StageWalkAcc) (redactor: Redactor) (directive: StageDirective) : unit =
        match directive with
        | WorkDirDirective path -> acc.Runtime <- { acc.Runtime with WorkDir = StepRuntime.resolveWorkDir acc.Runtime.WorkDir (ValueSome path) }
        | EnvDirective (key, valOpt) -> acc.Runtime <- { acc.Runtime with InheritedEnv = Map.add key valOpt acc.Runtime.InheritedEnv }
        | ConditionDirective condSpec ->
            if acc.SkippedReason.IsNone then
                let struct (passed, reasonOpt) = evaluateConditionSpec condSpec acc.Runtime

                if not passed then
                    let reason =
                        match reasonOpt with
                        | ValueSome r -> redactor.Mask r
                        | ValueNone -> "condition evaluated to false"

                    acc.SkippedReason <- Some reason
        | ParallelDirective maxConc -> acc.Parallelism <- Some maxConc
        | ContinueOnFailureDirective -> acc.ContinueOnFailure <- true
        | StepTimeoutDirective _
        | TimeoutDirective _
        | RetryDirective _
        | OutputModeDirective _
        | AcceptExitDirective _
        | FailIfSkippedDirective
        | OnFailureDirective _
        | FinallyDirective _ -> ()

    let private isProducerWarm (state: CacheState) : bool =
        match state with
        | CacheState.WarmMemory
        | CacheState.WarmDisk -> true
        | CacheState.Uncached
        | CacheState.ComputeRequired -> false

    let rec private explainStageNode
        (host: BuildHost)
        (effectiveCacheDir: string option)
        (invocationBaseWorkDir: string)
        (bypassDiskCache: bool)
        (parseResult: ParseResult)
        (redactor: Redactor)
        (snapshot: Ranvier.Dag.Snapshot)
        (session: Ranvier.Dag.Session)
        (producerStates: Dictionary<int, CacheState>)
        (inheritedRuntime: StepRuntime)
        (stage: Stage)
        : StageExplainDoc =
        let struct (prePassed, preSkipReason) = evaluatePreGuards stage.PreGuards parseResult redactor

        if not prePassed then
            let maskedReason =
                match preSkipReason with
                | ValueSome r -> redactor.Mask r
                | ValueNone -> "condition evaluated to false"

            { Name = redactor.Mask stage.Name
              Description =
                stage.Description
                |> ValueOption.toOption
                |> Option.map redactor.Mask
              CacheState = CacheState.Uncached
              SkippedReason = Some maskedReason
              DependsOnProducers =
                stage.Producers
                |> List.map (fun p -> redactor.Mask p.Name)
              UnexpandedProducers = []
              Commands = []
              CommandsTruncated = false
              Parallelism = None
              ContinueOnFailure = false
              Nested = [] }
        else
            match StagePlanHelpers.stepBranchOne parseResult redactor stage with
            | ValueSome chosen ->
                explainStageNode
                    host
                    effectiveCacheDir
                    invocationBaseWorkDir
                    bypassDiskCache
                    parseResult
                    redactor
                    snapshot
                    session
                    producerStates
                    inheritedRuntime
                    chosen
            | ValueNone ->
                let stageCacheState =
                    Cache.inspectStageWithCacheDir
                        host
                        effectiveCacheDir
                        invocationBaseWorkDir
                        bypassDiskCache
                        parseResult
                        redactor
                        snapshot
                        session
                        stage

                let walkAcc: StageWalkAcc =
                    { Runtime = inheritedRuntime
                      SkippedReason = None
                      Parallelism = None
                      ContinueOnFailure = false
                      CommandsTruncated = false
                      Commands = ResizeArray<string>()
                      Nested = ResizeArray<StageExplainDoc>() }

                let rec walkLeaf (root: LeafNode) : unit =
                    let stack = Stack<LeafNode>()
                    stack.Push (root)

                    while stack.Count > 0 && walkAcc.SkippedReason.IsNone do
                        match stack.Pop () with
                        | LeafNoop -> ()
                        | LeafDirective d -> applyWalkDirective walkAcc redactor d
                        | LeafStep p ->
                            let cmds, trunc = Proc.staticCommands p

                            for c in cmds do
                                walkAcc.Commands.Add (Cmd.toLogString redactor c)

                            if trunc then
                                walkAcc.CommandsTruncated <- true
                        | LeafBindProc bindNode ->
                            let cmds, trunc = bindNode.StaticCommands ()

                            for c in cmds do
                                walkAcc.Commands.Add (Cmd.toLogString redactor c)

                            if trunc then
                                walkAcc.CommandsTruncated <- true
                        | LeafPlainStage ps ->
                            let childDoc =
                                explainStageNode
                                    host
                                    effectiveCacheDir
                                    invocationBaseWorkDir
                                    bypassDiskCache
                                    parseResult
                                    redactor
                                    snapshot
                                    session
                                    producerStates
                                    walkAcc.Runtime
                                    (ps :> Stage)

                            walkAcc.Nested.Add (childDoc)
                        | LeafPlainStages pss ->
                            for ps in pss do
                                let childDoc =
                                    explainStageNode
                                        host
                                        effectiveCacheDir
                                        invocationBaseWorkDir
                                        bypassDiskCache
                                        parseResult
                                        redactor
                                        snapshot
                                        session
                                        producerStates
                                        walkAcc.Runtime
                                        (ps :> Stage)

                                walkAcc.Nested.Add (childDoc)
                        | LeafSeq (left, right) ->
                            stack.Push (right)
                            stack.Push (left)
                        | LeafDelay thunk -> stack.Push (thunk ())
                        | LeafTryFinally (body, _) -> stack.Push (body)
                        | LeafWhile _ -> walkAcc.CommandsTruncated <- true

                let walkUnbound (root: UnboundNode) : unit =
                    let stack = Stack<UnboundNode>()
                    stack.Push (root)

                    while stack.Count > 0 && walkAcc.SkippedReason.IsNone do
                        match stack.Pop () with
                        | UnboundLeaf lf -> walkLeaf lf
                        | UnboundStageItem stg ->
                            let childDoc =
                                explainStageNode
                                    host
                                    effectiveCacheDir
                                    invocationBaseWorkDir
                                    bypassDiskCache
                                    parseResult
                                    redactor
                                    snapshot
                                    session
                                    producerStates
                                    walkAcc.Runtime
                                    stg

                            walkAcc.Nested.Add (childDoc)
                        | UnboundStageList stgs ->
                            for stg in stgs do
                                let childDoc =
                                    explainStageNode
                                        host
                                        effectiveCacheDir
                                        invocationBaseWorkDir
                                        bypassDiskCache
                                        parseResult
                                        redactor
                                        snapshot
                                        session
                                        producerStates
                                        walkAcc.Runtime
                                        stg

                                walkAcc.Nested.Add (childDoc)
                        | UnboundSeq (left, right) ->
                            stack.Push (right)
                            stack.Push (left)
                        | UnboundDelay thunk -> stack.Push (thunk ())

                let mutable unexpandedProducers: string list = []

                match stage.Plan with
                | PlainPlan root -> walkLeaf root
                | CompositePlan unboundRoot -> walkUnbound unboundRoot
                | InputBoundPlan (prefix, expand) ->
                    walkLeaf prefix

                    if walkAcc.SkippedReason.IsNone then
                        let bodyFactory = expand parseResult redactor
                        walkLeaf (bodyFactory ())
                | DepBoundPlan (prefix, _tryWarm, tryExpandWithoutRunningAsync, _demand) ->
                    walkLeaf prefix

                    if walkAcc.SkippedReason.IsNone then
                        let expandedOpt =
                            (tryExpandWithoutRunningAsync (
                                invocationBaseWorkDir,
                                effectiveCacheDir,
                                bypassDiskCache,
                                snapshot,
                                session,
                                parseResult,
                                redactor
                            ))
                                .GetAwaiter()
                                .GetResult()

                        match expandedOpt with
                        | ValueSome bodyNode -> walkLeaf bodyNode
                        | ValueNone ->
                            let cold =
                                stage.Producers
                                |> List.filter (fun p ->
                                    match box p with
                                    | :? IProduceInternal as pi ->
                                        let mutable st = CacheState.ComputeRequired

                                        if producerStates.TryGetValue (pi.RuleId, &st) then
                                            not (isProducerWarm st)
                                        else
                                            true
                                    | _ -> true)
                                |> List.map (fun p -> redactor.Mask p.Name)

                            unexpandedProducers <-
                                if not cold.IsEmpty then
                                    cold
                                else
                                    stage.Producers
                                    |> List.map (fun p -> redactor.Mask p.Name)
                | BranchPlan _ -> ()

                { Name = redactor.Mask stage.Name
                  Description =
                    stage.Description
                    |> ValueOption.toOption
                    |> Option.map redactor.Mask
                  CacheState = stageCacheState
                  SkippedReason = walkAcc.SkippedReason
                  DependsOnProducers =
                    stage.Producers
                    |> List.map (fun p -> redactor.Mask p.Name)
                  UnexpandedProducers = unexpandedProducers
                  Commands = List.ofSeq walkAcc.Commands
                  CommandsTruncated = walkAcc.CommandsTruncated
                  Parallelism = walkAcc.Parallelism
                  ContinueOnFailure = walkAcc.ContinueOnFailure
                  Nested = List.ofSeq walkAcc.Nested }

    let buildExplain
        (host: BuildHost)
        (parseResult: ParseResult)
        (redactor: Redactor)
        (spec: ExplainCommandSpec)
        : ExplainDoc * (string list * bool) voption =
        let baseWorkDir = normalizeBaseWorkDir spec.WorkDir

        let effectiveCacheDir =
            match spec.EffectiveCacheDir with
            | Some dir when not (String.IsNullOrWhiteSpace dir) ->
                let store = host.GetOrCreateCacheStore (dir)
                Some store.CacheDir
            | _ -> host.CacheDir

        let rootProducers = ProduceGraphHelpers.unionProducers (spec.Stages |> List.map _.Producers)

        let _, snapshot, session =
            InvocationRuntimeRegistry.buildSnapshotAndSessionOnly
                host.DagEngine
                spec.AllSymbols
                rootProducers
                parseResult
                redactor
                baseWorkDir
                spec.BypassDiskCache
                CancellationToken.None

        let actionCmdsOpt =
            match spec.ActionStaticCommands with
            | ValueNone -> ValueNone
            | ValueSome getCmds ->
                let cmds, trunc = getCmds parseResult redactor
                let formatted = cmds |> List.map (Cmd.toLogString redactor)
                ValueSome (formatted, trunc)

        let boundInputs = resolveBoundInputs parseResult redactor spec.ConsumerSymbols

        match spec.Kind with
        | CommandKind.Group ->
            let subNames =
                spec.Subcommands
                |> List.map (fun s -> redactor.Mask s.Name)

            let doc =
                ExplainDoc.create
                    (redactor.Mask spec.Name)
                    (spec.Description |> Option.map redactor.Mask)
                    CommandKind.Group
                    subNames
                    boundInputs
                    []
                    []

            doc, ValueNone

        | CommandKind.Action ->
            let doc =
                ExplainDoc.create (redactor.Mask spec.Name) (spec.Description |> Option.map redactor.Mask) CommandKind.Action [] boundInputs [] []

            doc, actionCmdsOpt

        | CommandKind.Stages ->
            let topoProducers = ProduceGraphHelpers.collectTransitiveProducers rootProducers
            let producerStates = Dictionary<int, CacheState>()
            let producerDocs = ResizeArray<ProducerExplainDoc>(topoProducers.Length)

            for p in topoProducers do
                let cs = Cache.inspectProducerWithCacheDir host effectiveCacheDir baseWorkDir spec.BypassDiskCache snapshot session p

                match box p with
                | :? IProduceInternal as pi -> producerStates[pi.RuleId] <- cs
                | _ -> ()

                producerDocs.Add (
                    { Name = redactor.Mask p.Name
                      Requires =
                        p.Requires
                        |> List.map (fun r -> redactor.Mask r.Name)
                      IsFirewall = p.IsFirewall
                      HasDiskCache = p.HasDiskCache
                      CacheState = cs }
                )

            let initialRuntime: StepRuntime =
                { StepRuntime.createDefault () with
                    WorkDir = baseWorkDir
                    BaseEnv = spec.BaseEnv
                    InheritedEnv = spec.InheritedEnv
                    Redactor = redactor }

            let stageDocs =
                spec.Stages
                |> List.map (
                    explainStageNode
                        host
                        effectiveCacheDir
                        baseWorkDir
                        spec.BypassDiskCache
                        parseResult
                        redactor
                        snapshot
                        session
                        producerStates
                        initialRuntime
                )

            let doc =
                ExplainDoc.create
                    (redactor.Mask spec.Name)
                    (spec.Description |> Option.map redactor.Mask)
                    CommandKind.Stages
                    []
                    boundInputs
                    (List.ofSeq producerDocs)
                    stageDocs

            doc, ValueNone

    let private formatCacheStateLabel (state: CacheState) : string =
        match state with
        | CacheState.Uncached -> "uncached"
        | CacheState.WarmMemory -> "warm-memory"
        | CacheState.WarmDisk -> "warm-disk"
        | CacheState.ComputeRequired -> "compute-required"

    let private formatKindLabel (kind: CommandKind) : string =
        match kind with
        | CommandKind.Group -> "group"
        | CommandKind.Action -> "action"
        | CommandKind.Stages -> "stages"

    let formatText
        (redactor: Redactor)
        (doc: ExplainDoc)
        (subcommands: ExplainSubcommandInfo list)
        (actionCommandsOpt: (string list * bool) voption)
        : string =
        let sb = StringBuilder ()

        let appendLine (line: string) =
            sb.Append(line).Append('\n') |> ignore

        appendLine $"Command: {doc.CommandName} ({formatKindLabel doc.CommandKind})"

        match doc.Description with
        | Some d when not (String.IsNullOrWhiteSpace d) -> appendLine $"Description: {d}"
        | _ -> ()

        if doc.CommandKind = CommandKind.Group then
            appendLine "Subcommands:"

            if subcommands.IsEmpty then
                appendLine "  (none)"
            else
                for sub in subcommands do
                    let maskedName = redactor.Mask sub.Name

                    match sub.Description with
                    | Some d when not (String.IsNullOrWhiteSpace d) -> appendLine $"  {maskedName} - {redactor.Mask d}"
                    | _ -> appendLine $"  {maskedName}"

        if not doc.Inputs.IsEmpty then
            appendLine "Inputs:"

            for inp in doc.Inputs do
                let renderedVal = inp.Value |> Option.defaultValue "<none>"
                appendLine $"  {inp.Name} = {renderedVal}"

        match actionCommandsOpt with
        | ValueSome (cmds, trunc) when not cmds.IsEmpty || trunc ->
            appendLine "Commands:"

            for c in cmds do
                appendLine $"  $ {c}"

            if trunc then
                appendLine "  ... (further commands depend on runtime step output)"
        | _ -> ()

        if not doc.Producers.IsEmpty then
            appendLine "Producers:"

            for p in doc.Producers do
                let fwBadge = if p.IsFirewall then " [firewall]" else ""

                let reqSuffix =
                    if p.Requires.IsEmpty then
                        ""
                    else
                        let joined = String.Join (", ", p.Requires)
                        $" (requires: {joined})"

                appendLine $"  - {p.Name} [{formatCacheStateLabel p.CacheState}]{fwBadge}{reqSuffix}"

        if doc.CommandKind = CommandKind.Stages then
            appendLine "Stages:"

            let rec writeStage (depth: int) (stg: StageExplainDoc) =
                let indent = String (' ', depth * 2 + 2)

                let cacheBadge =
                    match stg.CacheState with
                    | CacheState.Uncached -> ""
                    | other -> $" [{formatCacheStateLabel other}]"

                let parBadge =
                    match stg.Parallelism with
                    | None -> ""
                    | Some 0 -> " [parallel: auto]"
                    | Some n ->
                        " [parallel: "
                        + n.ToString (System.Globalization.CultureInfo.InvariantCulture)
                        + "]"

                let cofBadge = if stg.ContinueOnFailure then " [continueOnFailure]" else ""

                let skipBadge =
                    match stg.SkippedReason with
                    | Some r -> $" [skipped: {r}]"
                    | None -> ""

                appendLine $"{indent}- {stg.Name}{cacheBadge}{parBadge}{cofBadge}{skipBadge}"

                if not stg.UnexpandedProducers.IsEmpty then
                    let joined = String.Join (", ", stg.UnexpandedProducers)
                    appendLine $"{indent}  [depends on: {joined} (not yet computed)]"

                for c in stg.Commands do
                    appendLine $"{indent}  $ {c}"

                if stg.CommandsTruncated then
                    appendLine $"{indent}  ... (further commands depend on runtime step output)"

                for child in stg.Nested do
                    writeStage (depth + 1) child

            for s in doc.Stages do
                writeStage 0 s

        sb.ToString ()
