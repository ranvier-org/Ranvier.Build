namespace Ranvier.Build

open System
open System.Collections.Generic
open System.CommandLine
open System.Runtime.InteropServices
open System.Threading
open System.Threading.Tasks
open Ranvier.Dag.EngineAndSessionExtensions

/// Identifies which cache layer satisfied a cached stage or producer hit.
type CacheHitSource =
    /// Validated in-memory hit inside <c>BuildHost.DagEngine</c>.
    | MemoryCache
    /// Restored persistent stamp hit from <c>Ranvier.Persistence.FileStateStore</c>.
    | DiskCache

/// Terminal execution outcome recorded for a stage or build invocation.
type StageOutcome =
    /// Stage executed and completed without propagating failures.
    | Succeeded
    /// Stage execution was bypassed via a validated memory or disk cache hit.
    | Cached of source: CacheHitSource
    /// Stage was bypassed because a guard condition evaluated to <c>false</c>.
    | Skipped of reason: string voption
    /// Stage failed after exhausting any configured retries.
    | Failed
    /// Stage was aborted by external or invocation cancellation.
    | Cancelled

/// Structured hierarchical execution report for one stage scope and its nested child scopes.
type ScopeReport =
    {
        /// Display name of the executed stage scope.
        Name: string
        /// Terminal outcome of this stage scope.
        Outcome: StageOutcome
        /// <c>true</c> when a <c>Failed</c> outcome propagates to fail the enclosing stage or command; <c>false</c> under <c>continueOnFailure</c>.
        Propagates: bool
        /// Wall-clock duration measured via <c>BuildHost.TimeProvider</c>.
        Elapsed: TimeSpan
        /// Structured failures recorded during the final attempt of this stage scope.
        Failures: FailureKind list
        /// Reports of nested child stages in declaration order.
        Nested: ScopeReport list
    }

/// Flattened timing table entry for one stage and its nesting depth.
type StageTiming =
    {
        /// Display name of the stage.
        Name: string
        /// Zero-based nesting depth within the command's stage tree.
        Depth: int
        /// Wall-clock duration measured via <c>BuildHost.TimeProvider</c>.
        Elapsed: TimeSpan
        /// Terminal outcome recorded for this stage.
        Outcome: StageOutcome
    }

/// Diagnostic context passed to <c>onFailure</c> handlers after all stage retries exhaust.
[<Sealed; NoEquality; NoComparison>]
type FailureContext internal (stageName: string, primary: FailureKind, secondary: FailureKind list, sessionOpt: Ranvier.Dag.Session voption) =

    /// Name of the failed stage.
    member _.StageName: string = stageName

    /// First failure recorded for the failed stage attempt.
    member _.Primary: FailureKind = primary

    /// Additional failures recorded across parallel siblings or teardown steps.
    member _.Secondary: FailureKind list = secondary

    /// Synchronously reads an already-computed or warm <c>Produce&lt;'T&gt;</c> value from the active session without running any producer rule body.
    member _.TryGetProduce(producer: Produce<'T>) : 'T voption =
        if isNull (box producer) then
            raise (ArgumentNullException (nameof producer))

        match sessionOpt with
        | ValueNone -> ValueNone
        | ValueSome session ->
            match session.ValidateSync (producer.Rule, ()) with
            | Some nr -> ValueSome nr.Value
            | None -> ValueNone

/// Controls how a <c>Stage</c> streams or buffers subprocess and step output.
type StageOutputMode =
    /// Inherits the enclosing stage or command output mode (defaulting to <c>VerboseOutput</c> at the root).
    | InheritedOutput
    /// Streams subprocess and step output live to the active renderer and observer.
    | VerboseOutput
    /// Buffers step output silently unless the stage fails, dumping captured lines on failure.
    | CaptureOutput
    /// Suppresses live subprocess output and stage status banners while keeping structured annotations active.
    | QuietOutput
    /// Suppresses all stage status banners, live subprocess output, and <c>WriteLine</c> messages while keeping structured annotations active.
    | SilentOutput

[<NoEquality; NoComparison>]
type internal StageConditionSpec =
    | PureCondition of passed: bool * reason: string voption
    | EnvCondition of variable: string
    | PlatformCondition of platform: OSPlatform

[<NoEquality; NoComparison>]
type internal PreProducerGuard = { Symbols: RegisteredSymbol list; Evaluate: ParseResult -> Redactor -> struct (bool * string voption) }

type internal IDiskStageCache =
    abstract Key: string
    abstract Spec: FileStampSpec
    abstract WithExtraSymbols: RegisteredSymbol list -> IDiskStageCache

    abstract TryCheckHitAsync: InvocationRuntime * string * RegisteredSymbol list * IProduceInfo list * CancellationToken -> Task<bool>

    abstract RecordSuccessAsync: InvocationRuntime * string * RegisteredSymbol list * IProduceInfo list * CancellationToken -> Task<unit>

    abstract InspectWarmDiskWithoutRunningAsync:
        producerBaseWorkDir: string *
        stageEffectiveWorkDir: string *
        cacheDir: string option *
        bypassDiskCache: bool *
        Ranvier.Dag.Snapshot *
        Ranvier.Dag.Session *
        RegisteredSymbol list *
        IProduceInfo list ->
            Task<bool>

/// Runtime modifier directive yielded inside a <c>stage</c> computation expression before or after <c>let!</c>.
[<NoEquality; NoComparison>]
type StageDirective =
    internal
    | ConditionDirective of StageConditionSpec
    | WorkDirDirective of path: string
    | EnvDirective of key: string * valueOpt: string option
    | TimeoutDirective of budget: TimeSpan
    | StepTimeoutDirective of budget: TimeSpan
    | RetryDirective of maxRetries: int
    | ParallelDirective of maxConcurrency: int
    | OutputModeDirective of mode: StageOutputMode
    | AcceptExitDirective of codes: int list
    | ContinueOnFailureDirective
    | FailIfSkippedDirective
    | OnFailureDirective of handler: (FailureContext -> Proc<unit>)
    | FinallyDirective of teardown: PlainStage

and internal ILeafProcBind =
    abstract StaticCommands: unit -> Cmd list * bool
    abstract ExecuteStep: StepRuntime * (LeafNode -> Task<Result<unit, FailureKind>>) -> Task<Result<unit, FailureKind>>

and [<NoEquality; NoComparison>] internal LeafNode =
    | LeafNoop
    | LeafDirective of StageDirective
    | LeafStep of Proc<unit>
    | LeafPlainStage of PlainStage
    | LeafPlainStages of PlainStage list
    | LeafSeq of LeafNode * LeafNode
    | LeafDelay of (unit -> LeafNode)
    | LeafBindProc of ILeafProcBind
    | LeafWhile of guard: (unit -> bool) * body: LeafNode
    | LeafTryFinally of body: LeafNode * compensation: (unit -> unit)

and [<NoEquality; NoComparison>] internal UnboundNode =
    | UnboundLeaf of LeafNode
    | UnboundStageItem of Stage
    | UnboundStageList of Stage list
    | UnboundSeq of UnboundNode * UnboundNode
    | UnboundDelay of (unit -> UnboundNode)

and [<NoEquality; NoComparison>] internal StagePlan =
    | PlainPlan of root: LeafNode
    | CompositePlan of items: UnboundNode
    | InputBoundPlan of prefix: LeafNode * expand: (ParseResult -> Redactor -> (unit -> LeafNode))
    | DepBoundPlan of
        prefix: LeafNode *
        tryExpandWarm: (Ranvier.Dag.Session -> ParseResult -> Redactor -> LeafNode voption) *
        tryExpandWithoutRunningAsync:
            (string * string option * bool * Ranvier.Dag.Snapshot * Ranvier.Dag.Session * ParseResult * Redactor -> Task<LeafNode voption>) *
        demandAndExpand: (InvocationRuntime -> CancellationToken -> Task<unit -> LeafNode>)
    | BranchPlan of condition: Input<bool> * whenTrue: Stage * whenFalse: Stage

/// Build pipeline stage carrying statically discoverable CLI symbols, <c>Produce</c> dependencies, and disk-cache metadata.
and [<NoEquality; NoComparison>] Stage
    internal
    (
        name: string,
        description: string voption,
        symbols: RegisteredSymbol list,
        producers: IProduceInfo list,
        hasDiskCache: bool,
        preGuards: PreProducerGuard list,
        diskCache: IDiskStageCache voption,
        plan: StagePlan
    ) =

    /// Display name of this stage.
    member _.Name: string = name

    /// Optional human-readable description for <c>--schema</c> and <c>--explain</c>.
    member _.Description: string voption = description

    /// Deduplicated CLI symbols transitively required by this stage, its pre-guards, its producers, and its static children.
    member _.Symbols: RegisteredSymbol list = symbols

    /// Deduplicated <c>Produce</c> rules transitively required by this stage and its static children.
    member _.Producers: IProduceInfo list = producers

    /// <c>true</c> when this stage or any descendant stage/producer uses persistent disk caching.
    member _.HasDiskCache: bool = hasDiskCache

    member internal _.PreGuards: PreProducerGuard list = preGuards
    member internal _.DiskCache: IDiskStageCache voption = diskCache
    member internal _.Plan: StagePlan = plan

    /// Creates a conditional skip directive with an optional human-readable skip reason.
    static member when'(condition: bool, ?reason: string) : StageDirective =
        let normalizedReason =
            match reason with
            | None -> ValueNone
            | Some r ->
                if isNull r then
                    raise (ArgumentNullException (nameof reason))

                if String.IsNullOrWhiteSpace r then
                    ValueNone
                else
                    ValueSome r

        ConditionDirective (PureCondition (condition, normalizedReason))

/// Subtype of <c>Stage</c> guaranteed to carry zero hidden CLI <c>Opt</c>/<c>Arg</c> symbols, <c>Produce</c> rules, or disk caches, making it safe to yield inside <c>let!</c> continuations.
and [<Sealed; NoEquality; NoComparison>] PlainStage internal (name: string, description: string voption, root: LeafNode) =
    inherit Stage(name, description, [], [], false, [], ValueNone, PlainPlan root)

    member internal _.RootNode: LeafNode = root

[<Sealed>]
type private LeafProcBindNode<'A>(source: Proc<'A>, binder: 'A -> LeafNode) =
    interface ILeafProcBind with
        member _.StaticCommands() =
            let cmds, _ = Proc.staticCommands source
            cmds, true

        member _.ExecuteStep(runtime, evalNext) =
            task {
                let! res = Proc.execute runtime source

                match res with
                | Error fk -> return Error fk
                | Ok value ->
                    let mutable nextNode = LeafNoop
                    let mutable bindFailure: FailureKind voption = ValueNone

                    try
                        nextNode <- binder value
                    with
                    | :? ThreadInterruptedException as tie -> System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw tie
                    | :? Ranvier.Dag.CycleDetected as cd -> System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw cd
                    | :? OperationCanceledException when runtime.CancellationToken.IsCancellationRequested ->
                        raise (OperationCanceledException (runtime.CancellationToken))
                    | ex -> bindFailure <- ValueSome (FailureKind.ExceptionRaised ex)

                    match bindFailure with
                    | ValueSome fk -> return Error fk
                    | ValueNone -> return! evalNext nextNode
            }

module internal StagePlanHelpers =
    let requireValidStageName (name: string) : unit =
        if isNull name then
            raise (ArgumentNullException (nameof name))

        if String.IsNullOrWhiteSpace name then
            raise (ArgumentException ("Stage name must not be empty or whitespace.", nameof name))

    let normalizeReason (paramName: string) (reason: string) : string voption =
        if isNull reason then
            raise (ArgumentNullException (paramName))

        if String.IsNullOrWhiteSpace reason then
            ValueNone
        else
            ValueSome reason

    /// Evaluates top-level <c>UnboundSeq</c> and <c>UnboundDelay</c> spines eagerly at construction time to harvest child <c>Stage</c> metadata.
    let materializeUnboundMetadata (root: UnboundNode) : UnboundNode * RegisteredSymbol list * IProduceInfo list * bool =
        let symGroups = ResizeArray<RegisteredSymbol list>()
        let prodGroups = ResizeArray<IProduceInfo list>()
        let mutable anyDiskCache = false

        let rec materialize (node: UnboundNode) : UnboundNode =
            match node with
            | UnboundLeaf _ -> node
            | UnboundStageItem stg ->
                if isNull (box stg) then
                    raise (ArgumentNullException ("stage", "Yielded Stage cannot be null."))

                if not (List.isEmpty stg.Symbols) then
                    symGroups.Add (stg.Symbols)

                if not (List.isEmpty stg.Producers) then
                    prodGroups.Add (stg.Producers)

                if stg.HasDiskCache then
                    anyDiskCache <- true

                UnboundStageItem stg
            | UnboundStageList stgs ->
                if isNull (box stgs) then
                    raise (ArgumentNullException ("stages", "Yielded Stage list cannot be null."))

                for stg in stgs do
                    if isNull (box stg) then
                        raise (ArgumentNullException ("stages", "Yielded Stage list cannot contain null elements."))

                    if not (List.isEmpty stg.Symbols) then
                        symGroups.Add (stg.Symbols)

                    if not (List.isEmpty stg.Producers) then
                        prodGroups.Add (stg.Producers)

                    if stg.HasDiskCache then
                        anyDiskCache <- true

                UnboundStageList stgs
            | UnboundSeq (left, right) ->
                let l = materialize left
                let r = materialize right
                UnboundSeq (l, r)
            | UnboundDelay thunk -> materialize (thunk ())

        let materialized = materialize root
        let symbols = Input.unionSymbols symGroups
        let producers = ProduceGraphHelpers.unionProducers prodGroups
        materialized, symbols, producers, anyDiskCache

    let stepBranchOne (pr: ParseResult) (redactor: Redactor) (stage: Stage) : Stage voption =
        match stage.Plan with
        | BranchPlan (cond, whenTrue, whenFalse) ->
            let baseChosen = if cond.Read (pr, redactor) then whenTrue else whenFalse

            let chosen =
                match stage.DiskCache, baseChosen.DiskCache with
                | ValueSome branchCache, ValueNone ->
                    let forwardedCache = branchCache.WithExtraSymbols (cond.Symbols)

                    Stage (
                        baseChosen.Name,
                        baseChosen.Description,
                        Input.unionSymbols [ cond.Symbols; baseChosen.Symbols ],
                        baseChosen.Producers,
                        true,
                        baseChosen.PreGuards,
                        ValueSome forwardedCache,
                        baseChosen.Plan
                    )
                | _ -> baseChosen

            ValueSome chosen
        | _ -> ValueNone

    let rec resolveInspectTarget (pr: ParseResult) (redactor: Redactor) (stage: Stage) : Stage voption =
        let mutable prePassed = true
        let mutable rest = stage.PreGuards

        while prePassed && not rest.IsEmpty do
            let g = rest.Head
            rest <- rest.Tail
            let struct (ok, _) = g.Evaluate pr redactor

            if not ok then
                prePassed <- false

        if not prePassed then
            ValueNone
        else
            match stepBranchOne pr redactor stage with
            | ValueSome chosen -> resolveInspectTarget pr redactor chosen
            | ValueNone -> ValueSome stage

    let private scanLeadingLeafWorkDir (startWorkDir: string) (root: LeafNode) : struct (string * bool) =
        let stack = Stack<LeafNode>()
        stack.Push (root)
        let mutable curWorkDir = startWorkDir
        let mutable seenExecutable = false

        while stack.Count > 0 && not seenExecutable do
            match stack.Pop () with
            | LeafNoop -> ()
            | LeafDirective (WorkDirDirective path) -> curWorkDir <- StepRuntime.resolveWorkDir curWorkDir (ValueSome path)
            | LeafDirective _ -> ()
            | LeafSeq (left, right) ->
                stack.Push (right)
                stack.Push (left)
            | LeafDelay thunk -> stack.Push (thunk ())
            | LeafStep _
            | LeafPlainStage _
            | LeafPlainStages _
            | LeafBindProc _
            | LeafWhile _
            | LeafTryFinally _ -> seenExecutable <- true

        struct (curWorkDir, seenExecutable)

    let private scanLeadingUnboundWorkDir (startWorkDir: string) (root: UnboundNode) : struct (string * bool) =
        let stack = Stack<UnboundNode>()
        stack.Push (root)
        let mutable curWorkDir = startWorkDir
        let mutable seenExecutable = false

        while stack.Count > 0 && not seenExecutable do
            match stack.Pop () with
            | UnboundLeaf lf ->
                let struct (nextDir, seen) = scanLeadingLeafWorkDir curWorkDir lf
                curWorkDir <- nextDir
                seenExecutable <- seen
            | UnboundSeq (left, right) ->
                stack.Push (right)
                stack.Push (left)
            | UnboundDelay thunk -> stack.Push (thunk ())
            | UnboundStageItem _
            | UnboundStageList _ -> seenExecutable <- true

        struct (curWorkDir, seenExecutable)

    let resolveLeadingWorkDirAsync
        (invocationBaseWorkDir: string)
        (cacheDir: string option)
        (bypassDiskCache: bool)
        (snapshot: Ranvier.Dag.Snapshot)
        (session: Ranvier.Dag.Session)
        (pr: ParseResult)
        (redactor: Redactor)
        (selectedStage: Stage)
        : Task<string> =
        task {
            match selectedStage.Plan with
            | PlainPlan root ->
                let struct (wd, _) = scanLeadingLeafWorkDir invocationBaseWorkDir root
                return wd
            | CompositePlan unboundRoot ->
                let struct (wd, _) = scanLeadingUnboundWorkDir invocationBaseWorkDir unboundRoot
                return wd
            | InputBoundPlan (prefix, expand) ->
                let struct (prefixWd, seenInPrefix) = scanLeadingLeafWorkDir invocationBaseWorkDir prefix

                if seenInPrefix then
                    return prefixWd
                else
                    try
                        let bodyFactory = expand pr redactor
                        let struct (fullWd, _) = scanLeadingLeafWorkDir prefixWd (bodyFactory ())
                        return fullWd
                    with _ ->
                        return prefixWd
            | DepBoundPlan (prefix, _tryWarm, tryExpandNoRun, _demand) ->
                let struct (prefixWd, seenInPrefix) = scanLeadingLeafWorkDir invocationBaseWorkDir prefix

                if seenInPrefix then
                    return prefixWd
                else
                    let! bodyOpt = tryExpandNoRun (invocationBaseWorkDir, cacheDir, bypassDiskCache, snapshot, session, pr, redactor)

                    match bodyOpt with
                    | ValueSome bodyNode ->
                        let struct (fullWd, _) = scanLeadingLeafWorkDir prefixWd bodyNode
                        return fullWd
                    | ValueNone -> return prefixWd
            | BranchPlan _ -> return invocationBaseWorkDir
        }

/// Auto-opened runtime stage directives valid both before and after <c>let!</c> inside <c>stage "name" { ... }</c>.
[<AutoOpen>]
module StageDirectives =
    /// Skips the enclosing stage when <c>condition</c> is <c>false</c>.
    let when' (condition: bool) : StageDirective =
        ConditionDirective (PureCondition (condition, ValueNone))

    /// Skips the enclosing stage with an explicit <c>reason</c> when <c>condition</c> is <c>false</c>.
    let whenReason (condition: bool) (reason: string) : StageDirective =
        ConditionDirective (PureCondition (condition, StagePlanHelpers.normalizeReason (nameof reason) reason))

    /// Runs the enclosing stage only when every condition in <c>conditions</c> is <c>true</c>.
    let whenAll (conditions: seq<bool>) : StageDirective =
        if isNull (box conditions) then
            raise (ArgumentNullException (nameof conditions))

        ConditionDirective (PureCondition (Seq.forall id conditions, ValueNone))

    /// Runs the enclosing stage when at least one condition in <c>conditions</c> is <c>true</c>.
    let whenAny (conditions: seq<bool>) : StageDirective =
        if isNull (box conditions) then
            raise (ArgumentNullException (nameof conditions))

        ConditionDirective (PureCondition (Seq.exists id conditions, ValueNone))

    /// Runs the enclosing stage only when environment variable <c>variable</c> is set and non-whitespace in the effective stage environment.
    let whenEnv (variable: string) : StageDirective =
        if isNull variable then
            raise (ArgumentNullException (nameof variable))

        if String.IsNullOrWhiteSpace variable then
            raise (ArgumentException ("Environment variable name must not be empty or whitespace.", nameof variable))

        ConditionDirective (EnvCondition variable)

    /// Runs the enclosing stage only when executing on the specified <c>OSPlatform</c>.
    let whenPlatform (platform: OSPlatform) : StageDirective =
        ConditionDirective (PlatformCondition platform)

    /// Runs the enclosing stage only on Windows.
    let whenWindows: StageDirective = whenPlatform OSPlatform.Windows

    /// Runs the enclosing stage only on Linux.
    let whenLinux: StageDirective = whenPlatform OSPlatform.Linux

    /// Runs the enclosing stage only on macOS.
    let whenMacOS: StageDirective = whenPlatform OSPlatform.OSX

    /// Yields the <c>PlainStage</c> built from <c>Some x</c>, or yields nothing when <c>None</c>.
    let whenSome (value: 'T option) (build: 'T -> PlainStage) : PlainStage list =
        if isNull (box build) then
            raise (ArgumentNullException (nameof build))

        match value with
        | Some x -> [ build x ]
        | None -> []

    /// Yields the <c>PlainStage</c> built from <c>Ok x</c>, or yields nothing when <c>Error _</c>.
    let whenOk (result: Result<'T, 'E>) (build: 'T -> PlainStage) : PlainStage list =
        if isNull (box build) then
            raise (ArgumentNullException (nameof build))

        match result with
        | Ok x -> [ build x ]
        | Error _ -> []

    /// Overrides the working directory inherited by steps and child stages of this stage (relative paths resolve against the parent scope's <c>WorkDir</c>).
    let workdir (path: string) : StageDirective =
        if isNull path then
            raise (ArgumentNullException (nameof path))

        if String.IsNullOrWhiteSpace path then
            raise (ArgumentException ("Working directory must not be empty or whitespace.", nameof path))

        WorkDirDirective path

    /// Sets an environment variable inherited by steps and child stages of this stage.
    let env (key: string) (value: string) : StageDirective =
        if isNull key then
            raise (ArgumentNullException (nameof key))

        if
            String.IsNullOrWhiteSpace key
            || key.Contains ('=')
            || key.Contains ('\000')
        then
            raise (ArgumentException ("Environment variable name must be non-whitespace and contain no '=' or NUL characters.", nameof key))

        if isNull value then
            raise (ArgumentNullException (nameof value))

        EnvDirective (key, Some value)

    /// Unsets an environment variable for steps and child stages of this stage.
    let unsetEnv (key: string) : StageDirective =
        if isNull key then
            raise (ArgumentNullException (nameof key))

        if
            String.IsNullOrWhiteSpace key
            || key.Contains ('=')
            || key.Contains ('\000')
        then
            raise (ArgumentException ("Environment variable name must be non-whitespace and contain no '=' or NUL characters.", nameof key))

        EnvDirective (key, None)

    /// Sets a total execution time budget spanning all retry attempts of this stage.
    let timeout (budget: TimeSpan) : StageDirective =
        if budget <= TimeSpan.Zero then
            raise (ArgumentOutOfRangeException (nameof budget, "Stage timeout must be greater than zero."))

        TimeoutDirective budget

    /// Sets a per-step execution time budget inherited by steps inside this stage.
    let stepTimeout (budget: TimeSpan) : StageDirective =
        if budget <= TimeSpan.Zero then
            raise (ArgumentOutOfRangeException (nameof budget, "Step timeout must be greater than zero."))

        StepTimeoutDirective budget

    /// Retries this stage up to <c>maxRetries</c> additional attempts when an attempt fails.
    let retry (maxRetries: int) : StageDirective =
        if maxRetries < 0 then
            raise (ArgumentOutOfRangeException (nameof maxRetries, "Retry count must be non-negative."))

        RetryDirective maxRetries

    /// Executes child items of this stage concurrently up to <c>maxConcurrency</c> (<c>0</c> = <c>Environment.ProcessorCount</c>).
    let parallel' (maxConcurrency: int) : StageDirective =
        if maxConcurrency < 0 then
            raise (ArgumentOutOfRangeException (nameof maxConcurrency, "Parallel maxConcurrency must be >= 0 (0 = processor count)."))

        ParallelDirective maxConcurrency

    /// Buffers step output silently unless the stage fails, dumping captured output on failure.
    let captureOutput: StageDirective = OutputModeDirective CaptureOutput

    /// Suppresses live stdout/stderr echoing while keeping structured annotations active.
    let quiet: StageDirective = OutputModeDirective QuietOutput

    /// Suppresses both live stdout/stderr echoing and stage status banners while keeping structured annotations active.
    let silent: StageDirective = OutputModeDirective SilentOutput

    /// Restores live output streaming inside an enclosing quiet or captured stage.
    let verbose: StageDirective = OutputModeDirective VerboseOutput

    /// Configures the exit codes treated as successful for steps inside this stage.
    let acceptExit (codes: seq<int>) : StageDirective =
        if isNull (box codes) then
            raise (ArgumentNullException (nameof codes))

        let list = List.ofSeq codes

        if List.isEmpty list then
            raise (ArgumentException ("Accepted exit code list must contain at least one exit code.", nameof codes))

        AcceptExitDirective list

    /// Records stage failures on this stage's <c>ScopeReport</c> with <c>Propagates = false</c> without failing the parent stage or command.
    let continueOnFailure: StageDirective = ContinueOnFailureDirective

    /// Treats a skipped stage condition as a stage failure (<c>FailureKind.Reported</c>) instead of <c>StageOutcome.Skipped</c>.
    let failIfSkipped: StageDirective = FailIfSkippedDirective

    /// Registers a failure handler executed once after all retry attempts of this stage exhaust (skipped on external cancellation).
    let onFailure (handler: FailureContext -> Proc<unit>) : StageDirective =
        if isNull (box handler) then
            raise (ArgumentNullException (nameof handler))

        OnFailureDirective handler

    /// Registers a teardown <c>PlainStage</c> that executes after the stage completes, fails, or cancels (under a 5-second grace budget).
    let finally' (teardown: PlainStage) : StageDirective =
        if isNull (box teardown) then
            raise (ArgumentNullException (nameof teardown))

        FinallyDirective teardown

/// Step carrier for plain unbound stages and post-<c>let!</c> stage continuations.
[<Struct; NoEquality; NoComparison>]
type LeafStageBody = internal { Node: LeafNode }

/// Step carrier for unbound composite stages that yield child <c>Stage</c> values.
[<Struct; NoEquality; NoComparison>]
type UnboundStageBody = internal { Node: UnboundNode }

/// Step carrier for stages that bind CLI <c>Input</c> values without demanding <c>Produce</c> rules.
[<Struct; NoEquality; NoComparison>]
type InputStageBody = internal { Symbols: RegisteredSymbol list; Prefix: LeafNode; Expand: ParseResult -> Redactor -> (unit -> LeafNode) }

/// Step carrier for stages that bind one or more incremental <c>Produce</c> rules (alone or paired with CLI <c>Input</c>s).
[<Struct; NoEquality; NoComparison>]
type DepStageBody =
    internal
        { Symbols: RegisteredSymbol list
          Producers: IProduceInfo list
          HasDiskCache: bool
          Prefix: LeafNode
          TryExpandWarm: Ranvier.Dag.Session -> ParseResult -> Redactor -> LeafNode voption
          TryExpandWithoutRunningAsync:
              string * string option * bool * Ranvier.Dag.Snapshot * Ranvier.Dag.Session * ParseResult * Redactor -> Task<LeafNode voption>
          DemandAndExpand: InvocationRuntime -> CancellationToken -> Task<unit -> LeafNode> }

module private StageBodyBindHelpers =
    let bindInput (input: Input<'A>) (cont: 'A -> LeafStageBody) : InputStageBody =
        if isNull (box input) then
            raise (ArgumentNullException (nameof input))

        if isNull (box cont) then
            raise (ArgumentNullException (nameof cont))

        { Symbols = input.Symbols
          Prefix = LeafNoop
          Expand =
            fun pr redactor ->
                let value = input.Read (pr, redactor)
                fun () -> (cont value).Node }

    let bindDep (dep: StageDep<'A>) (cont: 'A -> LeafStageBody) : DepStageBody =
        if isNull (box dep) then
            raise (ArgumentNullException (nameof dep))

        if isNull (box cont) then
            raise (ArgumentNullException (nameof cont))

        { Symbols = dep.Symbols
          Producers = dep.Producers
          HasDiskCache = dep.HasDiskCache
          Prefix = LeafNoop
          TryExpandWarm =
            fun session pr redactor ->
                match dep.TryEvalWarmSync (session, pr, redactor) with
                | ValueSome value -> ValueSome (cont value).Node
                | ValueNone -> ValueNone
          TryExpandWithoutRunningAsync =
            fun (baseWorkDir, cacheDir, bypass, snapshot, session, pr, redactor) ->
                task {
                    let! valOpt = dep.TryEvalWithoutRunningAsync (baseWorkDir, cacheDir, bypass, snapshot, session, pr, redactor)

                    match valOpt with
                    | ValueSome value ->
                        try
                            return ValueSome (cont value).Node
                        with _ ->
                            return ValueNone
                    | ValueNone -> return ValueNone
                }
          DemandAndExpand =
            fun inv stageToken ->
                task {
                    let prev = InvocationRuntimeRegistry.ambient.Value
                    InvocationRuntimeRegistry.ambient.Value <- ValueSome inv

                    try
                        let demandTask = inv.Session.Run (dep.EvalComputed inv)
                        inv.TrackTask (demandTask :> Task)

                        let! value =
                            if stageToken.CanBeCanceled then
                                demandTask.WaitAsync (stageToken)
                            else
                                demandTask

                        return fun () -> (cont value).Node
                    finally
                        InvocationRuntimeRegistry.ambient.Value <- prev
                } }

/// Computation expression builder for <c>stage "name" { ... }</c> returning <c>PlainStage</c> when unbound and plain, or <c>Stage</c> otherwise.
[<Sealed>]
type StageBuilder(name: string) =
    do StagePlanHelpers.requireValidStageName name

    /// Returns an empty no-op stage step.
    member _.Zero() : LeafStageBody =
        { Node = LeafNoop }

    /// Completes a <c>unit</c> return inside a stage body.
    member _.Return(_: unit) : LeafStageBody =
        { Node = LeafNoop }

    /// Yields a <c>Cmd</c> for streamed execution inside the stage.
    member _.Yield(c: Cmd) : LeafStageBody =
        { Node = LeafStep (Proc.run c) }

    /// Yields a <c>Proc&lt;unit&gt;</c> step inside the stage.
    member _.Yield(step: Proc<unit>) : LeafStageBody =
        { Node = LeafStep step }

    /// Yields a runtime <c>StageDirective</c> modifier inside the stage.
    member _.Yield(directive: StageDirective) : LeafStageBody =
        { Node = LeafDirective directive }

    /// Yields a nested <c>PlainStage</c> (allowed both before and inside <c>let!</c>).
    member _.Yield(child: PlainStage) : LeafStageBody =
        if isNull (box child) then
            raise (ArgumentNullException (nameof child))

        { Node = LeafPlainStage child }

    /// Yields a list of nested <c>PlainStage</c>s (for example from <c>whenSome</c> or <c>whenOk</c>).
    member _.Yield(children: PlainStage list) : LeafStageBody =
        if isNull (box children) then
            raise (ArgumentNullException (nameof children))

        for c in children do
            if isNull (box c) then
                raise (ArgumentNullException (nameof children, "PlainStage list cannot contain null elements."))

        { Node = LeafPlainStages children }

    /// Yields a child <c>Stage</c> in an unbound composite stage, harvesting its symbols, producers, and cache flags statically.
    member _.Yield(child: Stage) : UnboundStageBody =
        if isNull (box child) then
            raise (ArgumentNullException (nameof child))

        { Node = UnboundStageItem child }

    /// Yields a list of child <c>Stage</c>s in an unbound composite stage.
    member _.Yield(children: Stage list) : UnboundStageBody =
        if isNull (box children) then
            raise (ArgumentNullException (nameof children))

        { Node = UnboundStageList children }

    /// Sequences two plain leaf stage fragments.
    member _.Combine(first: LeafStageBody, second: LeafStageBody) : LeafStageBody =
        { Node = LeafSeq (first.Node, second.Node) }

    /// Sequences a plain leaf fragment before an unbound composite stage fragment.
    member _.Combine(first: LeafStageBody, second: UnboundStageBody) : UnboundStageBody =
        { Node = UnboundSeq (UnboundLeaf first.Node, second.Node) }

    /// Sequences an unbound composite stage fragment before a plain leaf fragment.
    member _.Combine(first: UnboundStageBody, second: LeafStageBody) : UnboundStageBody =
        { Node = UnboundSeq (first.Node, UnboundLeaf second.Node) }

    /// Sequences two unbound composite stage fragments.
    member _.Combine(first: UnboundStageBody, second: UnboundStageBody) : UnboundStageBody =
        { Node = UnboundSeq (first.Node, second.Node) }

    /// Prepends leading directives/plain items before an <c>Input</c>-bound stage body.
    member _.Combine(prefix: LeafStageBody, body: InputStageBody) : InputStageBody =
        { body with Prefix = LeafSeq (prefix.Node, body.Prefix) }

    /// Prepends leading directives/plain items before a <c>Produce</c>-bound stage body.
    member _.Combine(prefix: LeafStageBody, body: DepStageBody) : DepStageBody =
        { body with Prefix = LeafSeq (prefix.Node, body.Prefix) }

    /// Delays construction of a plain leaf stage fragment.
    member _.Delay(thunk: unit -> LeafStageBody) : LeafStageBody =
        if isNull (box thunk) then
            raise (ArgumentNullException (nameof thunk))

        { Node = LeafDelay (fun () -> (thunk ()).Node) }

    /// Delays construction of an unbound composite stage fragment.
    member _.Delay(thunk: unit -> UnboundStageBody) : UnboundStageBody =
        if isNull (box thunk) then
            raise (ArgumentNullException (nameof thunk))

        { Node = UnboundDelay (fun () -> (thunk ()).Node) }

    /// Delays construction of an <c>Input</c>-bound stage body.
    member _.Delay(thunk: unit -> InputStageBody) : InputStageBody =
        if isNull (box thunk) then
            raise (ArgumentNullException (nameof thunk))

        thunk ()

    /// Delays construction of a <c>Produce</c>-bound stage body.
    member _.Delay(thunk: unit -> DepStageBody) : DepStageBody =
        if isNull (box thunk) then
            raise (ArgumentNullException (nameof thunk))

        thunk ()

    /// Binds a runtime <c>Proc&lt;'A&gt;</c> step into the remaining plain leaf stage body (rejecting any subsequent <c>Opt</c>/<c>Produce</c> binding at compile time).
    member _.Bind(step: Proc<'A>, cont: 'A -> LeafStageBody) : LeafStageBody =
        if isNull (box cont) then
            raise (ArgumentNullException (nameof cont))

        let node = LeafProcBindNode<'A>(step, fun a -> (cont a).Node) :> ILeafProcBind
        { Node = LeafBindProc node }

    /// Binds a CLI <c>Input&lt;'A&gt;</c> (including <c>Opt&lt;'A&gt;</c> and <c>Arg&lt;'A&gt;</c>) into a plain leaf stage body.
    member _.Bind(input: Input<'A>, cont: 'A -> LeafStageBody) : InputStageBody =
        StageBodyBindHelpers.bindInput input cont

    /// Binds an incremental <c>Produce&lt;'A&gt;</c> rule into a plain leaf stage body.
    member _.Bind(producer: Produce<'A>, cont: 'A -> LeafStageBody) : DepStageBody =
        StageBodyBindHelpers.bindDep (StageDep.ofProduce producer) cont

    /// Binds a composite <c>StageDep&lt;'A&gt;</c> bundle into a plain leaf stage body.
    member _.Bind(dep: StageDep<'A>, cont: 'A -> LeafStageBody) : DepStageBody =
        StageBodyBindHelpers.bindDep dep cont

    /// Merges two CLI <c>Input</c> sources bound via <c>let! ... and! ...</c>, keeping the stage expandable during cold <c>--explain</c>.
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

    /// Executes a <c>while</c> loop lazily inside a plain leaf stage body.
    member _.While(guard: unit -> bool, body: LeafStageBody) : LeafStageBody =
        if isNull (box guard) then
            raise (ArgumentNullException (nameof guard))

        { Node = LeafWhile (guard, body.Node) }

    /// Ensures a synchronous cleanup callback executes when the wrapped plain leaf stage fragment exits.
    member _.TryFinally(body: LeafStageBody, compensation: unit -> unit) : LeafStageBody =
        if isNull (box compensation) then
            raise (ArgumentNullException (nameof compensation))

        { Node = LeafTryFinally (body.Node, compensation) }

    /// Deterministically disposes an <c>IDisposable</c> resource when the inner stage fragment exits.
    member _.Using<'D when 'D :> IDisposable>(resource: 'D, body: 'D -> LeafStageBody) : LeafStageBody =
        if isNull (box body) then
            raise (ArgumentNullException (nameof body))

        { Node =
            LeafTryFinally (
                LeafDelay (fun () -> (body resource).Node),
                fun () ->
                    if not (isNull (box resource)) then
                        resource.Dispose ()
            ) }

    /// Iterates over a sequence inside a plain leaf stage body, expanding each element's stage items so <c>parallel'</c> and <c>--explain</c> see all yielded children.
    member _.For(items: seq<'A>, body: 'A -> LeafStageBody) : LeafStageBody =
        if isNull (box items) then
            raise (ArgumentNullException (nameof items))

        if isNull (box body) then
            raise (ArgumentNullException (nameof body))

        { Node =
            LeafDelay (fun () ->
                use e = items.GetEnumerator ()
                let mutable acc = LeafNoop

                while e.MoveNext () do
                    let next = (body e.Current).Node
                    acc <- LeafSeq (acc, next)

                acc) }

    /// Iterates over a static sequence of unbound composite stage items at construction time, harvesting all child metadata.
    member _.For(items: seq<'A>, body: 'A -> UnboundStageBody) : UnboundStageBody =
        if isNull (box items) then
            raise (ArgumentNullException (nameof items))

        if isNull (box body) then
            raise (ArgumentNullException (nameof body))

        let mutable acc = UnboundLeaf LeafNoop

        for item in items do
            let next = (body item).Node
            acc <- UnboundSeq (acc, next)

        { Node = acc }

    /// Finalizes an unbound plain stage body into a <c>PlainStage</c>.
    member _.Run(body: LeafStageBody) : PlainStage =
        PlainStage (name, ValueNone, body.Node)

    /// Finalizes an unbound composite stage body into a <c>Stage</c> with harvested child metadata.
    member _.Run(body: UnboundStageBody) : Stage =
        let materialized, symbols, producers, hasDiskCache = StagePlanHelpers.materializeUnboundMetadata body.Node

        Stage (name, ValueNone, symbols, producers, hasDiskCache, [], ValueNone, CompositePlan materialized)

    /// Finalizes an <c>Input</c>-bound stage body into a <c>Stage</c>.
    member _.Run(body: InputStageBody) : Stage =
        Stage (name, ValueNone, body.Symbols, [], false, [], ValueNone, InputBoundPlan (body.Prefix, body.Expand))

    /// Finalizes a <c>Produce</c>-bound stage body into a <c>Stage</c>.
    member _.Run(body: DepStageBody) : Stage =
        Stage (
            name,
            ValueNone,
            body.Symbols,
            body.Producers,
            body.HasDiskCache,
            [],
            ValueNone,
            DepBoundPlan (body.Prefix, body.TryExpandWarm, body.TryExpandWithoutRunningAsync, body.DemandAndExpand)
        )

[<Sealed>]
type private DiskStageCacheImpl(key: string, spec: FileStampSpec, extraSymbols: RegisteredSymbol list) =
    let storeKey = DiskCacheStore.StageStoreKey key

    let mergeSymbols (symbols: RegisteredSymbol list) : RegisteredSymbol list =
        if List.isEmpty extraSymbols then
            symbols
        else
            Input.unionSymbols [ extraSymbols; symbols ]

    let collectUpstreamStableHashesAsync
        (inv: InvocationRuntime)
        (producers: IProduceInfo list)
        (stageToken: CancellationToken)
        : Task<struct (string * Ranvier.Dag.Hash)[]> =
        task {
            if List.isEmpty producers then
                return Array.empty
            else
                let arr = List.toArray producers
                let out = Array.zeroCreate<struct (string * Ranvier.Dag.Hash)> arr.Length

                for i = 0 to arr.Length - 1 do
                    let p = arr[i]

                    let! h =
                        match box p with
                        | :? IProduceInternal as pi -> pi.DemandStableHashAsync (inv, stageToken)
                        | _ -> Task.FromResult Ranvier.Dag.Hash.zero

                    out[i] <- struct (p.Name, h)

                return out
        }

    interface IDiskStageCache with
        member _.Key = key
        member _.Spec = spec

        member _.WithExtraSymbols(moreSymbols: RegisteredSymbol list) =
            DiskStageCacheImpl (key, spec, Input.unionSymbols [ extraSymbols; moreSymbols ]) :> IDiskStageCache

        member _.TryCheckHitAsync(inv, effectiveWorkDir, symbols, producers, stageToken) =
            task {
                match inv.CacheStore with
                | None -> return false
                | Some _ when inv.BypassDiskCache -> return false
                | Some store ->
                    let! entryOpt = store.TryLoadEntryAsync (storeKey)

                    match entryOpt with
                    | ValueNone -> return false
                    | ValueSome stored ->
                        let! upstream = collectUpstreamStableHashesAsync inv producers stageToken
                        let files = FileStamp.computeFilesDigest effectiveWorkDir spec

                        let leafSyms = FileStamp.collectLeafSymbolDigests inv.Snapshot (mergeSymbols symbols)

                        let stampHex = FileStamp.computeStampHex FileStamp.KindStage key files leafSyms upstream

                        return String.Equals (stored.Stamp, stampHex, StringComparison.Ordinal)
            }

        member _.RecordSuccessAsync(inv, effectiveWorkDir, symbols, producers, stageToken) =
            task {
                match inv.CacheStore with
                | None -> ()
                | Some store ->
                    let! upstream = collectUpstreamStableHashesAsync inv producers stageToken
                    let files = FileStamp.computeFilesDigest effectiveWorkDir spec

                    let leafSyms = FileStamp.collectLeafSymbolDigests inv.Snapshot (mergeSymbols symbols)

                    let stampHex = FileStamp.computeStampHex FileStamp.KindStage key files leafSyms upstream

                    let saveTask = store.SaveEntryAsync (storeKey, stampHex, DiskCacheStore.UnitPayload)

                    inv.TrackTask saveTask
                    do! saveTask
            }

        member _.InspectWarmDiskWithoutRunningAsync
            (producerBaseWorkDir, stageEffectiveWorkDir, cacheDir, bypassDiskCache, snapshot, session, symbols, producers)
            =
            task {
                match cacheDir with
                | None -> return false
                | Some _ when bypassDiskCache -> return false
                | Some dir ->
                    let store = DiskCacheStore.GetOrCreateShared dir
                    let! entryOpt = store.TryLoadEntryAsync (storeKey)

                    match entryOpt with
                    | ValueNone -> return false
                    | ValueSome stored ->
                        let prodArr = List.toArray producers
                        let upstream = Array.zeroCreate<struct (string * Ranvier.Dag.Hash)> prodArr.Length
                        let mutable idx = 0
                        let mutable allKnown = true

                        while idx < prodArr.Length && allKnown do
                            let p = prodArr[idx]

                            match box p with
                            | :? IProduceInternal as pi ->
                                let! struct (upHashOpt, _, _) =
                                    pi.TryInspectWithoutRunningAsync (producerBaseWorkDir, cacheDir, bypassDiskCache, snapshot, session)

                                match upHashOpt with
                                | ValueSome upHash ->
                                    upstream[idx] <- struct (p.Name, upHash)
                                    idx <- idx + 1
                                | ValueNone -> allKnown <- false
                            | _ -> allKnown <- false

                        if not allKnown then
                            return false
                        else
                            let files = FileStamp.computeFilesDigest stageEffectiveWorkDir spec
                            let leafSyms = FileStamp.collectLeafSymbolDigests snapshot (mergeSymbols symbols)

                            let stampHex = FileStamp.computeStampHex FileStamp.KindStage key files leafSyms upstream

                            return String.Equals (stored.Stamp, stampHex, StringComparison.Ordinal)
            }

/// Static metadata, persistent caching, pre-producer skip guards, and branching combinators over <c>Stage</c>.
[<RequireQualifiedAccess; CompilationRepresentation(CompilationRepresentationFlags.ModuleSuffix)>]
module Stage =
    /// Attaches a human-readable description to a <c>Stage</c> for <c>--schema</c> and <c>--explain</c>.
    let description (text: string) (stage: #Stage) : Stage =
        if isNull text then
            raise (ArgumentNullException (nameof text))

        if isNull (box stage) then
            raise (ArgumentNullException (nameof stage))

        let s = stage :> Stage

        let resolved =
            if String.IsNullOrWhiteSpace text then
                ValueNone
            else
                ValueSome text

        Stage (s.Name, resolved, s.Symbols, s.Producers, s.HasDiskCache, s.PreGuards, s.DiskCache, s.Plan)

    /// Attaches persistent cross-process disk caching to a <c>Stage</c>, hashing matched files, bound CLI symbols, and upstream producer digests via <c>XxHash128</c> and persisting stamps via <c>Ranvier.Persistence.FileStateStore</c>.
    let cacheByFiles (key: string) (spec: FileStampSpec) (stage: #Stage) : Stage =
        FileStamp.validateKey (nameof key) key
        FileStamp.validateSpec (nameof spec) spec

        if isNull (box stage) then
            raise (ArgumentNullException (nameof stage))

        let s = stage :> Stage
        let cacheImpl = DiskStageCacheImpl (key, spec, []) :> IDiskStageCache

        Stage (s.Name, s.Description, s.Symbols, s.Producers, true, s.PreGuards, ValueSome cacheImpl, s.Plan)

    /// Attaches a pre-producer skip guard that runs <c>stage</c> only when <c>condition</c> evaluates to <c>true</c>, skipping with <c>reason</c> before demanding any <c>Produce</c> rules when <c>false</c>.
    let whenInput (condition: #Input<bool>) (reason: string) (stage: #Stage) : Stage =
        if isNull (box condition) then
            raise (ArgumentNullException (nameof condition))

        let reasonOpt = StagePlanHelpers.normalizeReason (nameof reason) reason

        if isNull (box stage) then
            raise (ArgumentNullException (nameof stage))

        let s = stage :> Stage
        let inp = condition :> Input<bool>

        let guard: PreProducerGuard =
            { Symbols = inp.Symbols
              Evaluate =
                fun pr redactor ->
                    let ok = inp.Read (pr, redactor)
                    struct (ok, reasonOpt) }

        let mergedSymbols = Input.unionSymbols [ s.Symbols; inp.Symbols ]

        Stage (s.Name, s.Description, mergedSymbols, s.Producers, s.HasDiskCache, s.PreGuards @ [ guard ], s.DiskCache, s.Plan)

    /// Attaches a pre-producer skip guard that skips <c>stage</c> with <c>reason</c> before demanding any <c>Produce</c> rules when <c>condition</c> evaluates to <c>true</c>.
    let whenNot (condition: #Input<bool>) (reason: string) (stage: #Stage) : Stage =
        if isNull (box condition) then
            raise (ArgumentNullException (nameof condition))

        let reasonOpt = StagePlanHelpers.normalizeReason (nameof reason) reason

        if isNull (box stage) then
            raise (ArgumentNullException (nameof stage))

        let s = stage :> Stage
        let inp = condition :> Input<bool>

        let guard: PreProducerGuard =
            { Symbols = inp.Symbols
              Evaluate =
                fun pr redactor ->
                    let skipped = inp.Read (pr, redactor)
                    struct (not skipped, reasonOpt) }

        let mergedSymbols = Input.unionSymbols [ s.Symbols; inp.Symbols ]

        Stage (s.Name, s.Description, mergedSymbols, s.Producers, s.HasDiskCache, s.PreGuards @ [ guard ], s.DiskCache, s.Plan)

    /// Selects between <c>whenTrue</c> and <c>whenFalse</c> based on <c>condition</c> while harvesting CLI symbols, producers, and cache flags from both branches statically.
    let branch (condition: #Input<bool>) (whenTrue: #Stage) (whenFalse: #Stage) : Stage =
        if isNull (box condition) then
            raise (ArgumentNullException (nameof condition))

        if isNull (box whenTrue) then
            raise (ArgumentNullException (nameof whenTrue))

        if isNull (box whenFalse) then
            raise (ArgumentNullException (nameof whenFalse))

        let tStage = whenTrue :> Stage
        let fStage = whenFalse :> Stage
        let inp = condition :> Input<bool>

        let mergedSymbols = Input.unionSymbols [ inp.Symbols; tStage.Symbols; fStage.Symbols ]

        let mergedProducers = ProduceGraphHelpers.unionProducers [ tStage.Producers; fStage.Producers ]

        let anyDiskCache = tStage.HasDiskCache || fStage.HasDiskCache
        let branchName = $"{tStage.Name}|{fStage.Name}"

        Stage (branchName, ValueNone, mergedSymbols, mergedProducers, anyDiskCache, [], ValueNone, BranchPlan (inp, tStage, fStage))

/// Auto-opened <c>stage "name" { ... }</c> computation expression syntax.
[<AutoOpen>]
module StageBuilderSyntax =
    /// Builds a named <c>PlainStage</c> or <c>Stage</c> workflow.
    let stage (name: string) : StageBuilder =
        StageBuilder (name)
