namespace Ranvier.Build

open System
open System.Collections.Generic
open System.CommandLine
open System.IO
open System.Runtime.ExceptionServices
open System.Runtime.InteropServices
open System.Threading
open System.Threading.Tasks
open Ranvier.Terminal

[<NoEquality; NoComparison>]
type internal StageRunRequest =
    { Stages: Stage list
      Args: string seq
      WorkDir: string voption
      EffectiveCacheDir: string option
      BaseEnv: IReadOnlyDictionary<string, string> voption
      CancellationToken: CancellationToken
      BypassDiskCache: bool
      AllowPty: bool * (int * int) voption
      InParallel: bool
      OnStageStart: (string -> int -> StageOutputMode -> unit) voption
      OnStageComplete: (ScopeReport -> int -> StageOutputMode -> unit) voption
      OnStageBypassed: (ScopeReport -> int -> StageOutputMode -> unit) voption
      OnStreamChunk: (string -> SubprocessOutputKind -> byte[] -> unit) voption
      OnStreamLine: (StdStream -> string -> unit) voption
      OnStageStreamLine: (string -> StdStream -> bool -> string -> unit) voption
      OnCapturedFailureLine: (string -> StdStream -> string -> unit) voption
      OnWriteLine: (string -> unit) voption
      OnAnnotation: (Annotation -> unit) voption }

[<NoEquality; NoComparison>]
type internal StageRunSummary =
    { Outcome: StageOutcome
      Elapsed: TimeSpan
      Reports: ScopeReport list
      Timings: StageTiming list
      Annotations: Annotation list
      Redactor: Redactor }

module internal StageExecution =
    [<Literal>]
    let private TeardownGraceSeconds = 5.0

    let private createTimedCts (timeProvider: TimeProvider) (budget: TimeSpan) : CancellationTokenSource =
        if budget <= TimeSpan.Zero then
            let expired = new CancellationTokenSource ()
            expired.Cancel ()
            expired
        else
            new CancellationTokenSource (budget, timeProvider)

    let private mergeStageTimeoutFailures (stageName: string) (budget: TimeSpan) (existing: FailureKind list) : FailureKind list =
        let nonDuplicates =
            existing
            |> List.filter (fun fk ->
                match fk with
                | FailureKind.TimedOut (lbl, _) when String.Equals (lbl, stageName, StringComparison.Ordinal) -> false
                | _ -> true)

        FailureKind.TimedOut (stageName, budget)
        :: nonDuplicates

    [<NoEquality; NoComparison>]
    type private ExecItem =
        | ExecDirective of StageDirective
        | ExecStep of Proc<unit>
        | ExecChildStage of Stage
        | ExecProcBind of ILeafProcBind
        | ExecWhile of guard: (unit -> bool) * body: LeafNode
        | ExecTryFinally of body: LeafNode * compensation: (unit -> unit)

    let private flattenLeafItems (root: LeafNode) (into: ResizeArray<ExecItem>) : unit =
        let stack = Stack<LeafNode>()
        stack.Push (root)

        while stack.Count > 0 do
            match stack.Pop () with
            | LeafNoop -> ()
            | LeafDirective d -> into.Add (ExecDirective d)
            | LeafStep p -> into.Add (ExecStep p)
            | LeafPlainStage ps -> into.Add (ExecChildStage (ps :> Stage))
            | LeafPlainStages pss ->
                for ps in pss do
                    into.Add (ExecChildStage (ps :> Stage))
            | LeafSeq (left, right) ->
                stack.Push (right)
                stack.Push (left)
            | LeafDelay thunk -> stack.Push (thunk ())
            | LeafBindProc bindNode -> into.Add (ExecProcBind bindNode)
            | LeafWhile (guard, body) -> into.Add (ExecWhile (guard, body))
            | LeafTryFinally (body, comp) -> into.Add (ExecTryFinally (body, comp))

    let private flattenUnboundItems (root: UnboundNode) (into: ResizeArray<ExecItem>) : unit =
        let stack = Stack<UnboundNode>()
        stack.Push (root)

        while stack.Count > 0 do
            match stack.Pop () with
            | UnboundLeaf lf -> flattenLeafItems lf into
            | UnboundStageItem stg -> into.Add (ExecChildStage stg)
            | UnboundStageList stgs ->
                for stg in stgs do
                    into.Add (ExecChildStage stg)
            | UnboundSeq (left, right) ->
                stack.Push (right)
                stack.Push (left)
            | UnboundDelay thunk -> stack.Push (thunk ())

    [<NoEquality; NoComparison>]
    type private StageDirectiveSummary =
        { Conditions: struct (StageConditionSpec * StepRuntime) list
          Timeout: TimeSpan voption
          RetryCount: int
          Parallelism: int voption
          OutputMode: StageOutputMode
          ContinueOnFailure: bool
          FailIfSkipped: bool
          OnFailureHandlers: (FailureContext -> Proc<unit>) list
          FinallyStages: PlainStage list
          InitialStepRuntime: StepRuntime
          RunItems: ExecItem[] }

    let private applyScopedDirective (runtime: StepRuntime) (directive: StageDirective) : StepRuntime voption =
        match directive with
        | WorkDirDirective path -> ValueSome { runtime with WorkDir = StepRuntime.resolveWorkDir runtime.WorkDir (ValueSome path) }
        | EnvDirective (key, valOpt) -> ValueSome { runtime with InheritedEnv = Map.add key valOpt runtime.InheritedEnv }
        | StepTimeoutDirective budget -> ValueSome { runtime with StepTimeout = ValueSome budget }
        | AcceptExitDirective codes -> ValueSome { runtime with AcceptExitCodes = codes }
        | _ -> ValueNone

    let private summarizeItems
        (inheritedRuntime: StepRuntime)
        (inheritedOutputMode: StageOutputMode)
        (rawItems: ResizeArray<ExecItem>)
        : StageDirectiveSummary =
        let conditions = ResizeArray<struct (StageConditionSpec * StepRuntime)>()
        let mutable timeoutOpt: TimeSpan voption = ValueNone
        let mutable retryCount = 0
        let mutable parallelismOpt: int voption = ValueNone

        let mutable outputMode =
            match inheritedOutputMode with
            | InheritedOutput -> VerboseOutput
            | explicitMode -> explicitMode

        let mutable continueOnFail = false
        let mutable failOnSkip = false
        let onFailureList = ResizeArray<FailureContext -> Proc<unit>>()
        let finallyList = ResizeArray<PlainStage>()
        let runItems = ResizeArray<ExecItem>()

        let mutable curRuntime = inheritedRuntime
        let mutable seenExecutable = false
        let mutable leadingRuntime = inheritedRuntime

        for item in rawItems do
            match item with
            | ExecDirective d ->
                match applyScopedDirective curRuntime d with
                | ValueSome updated ->
                    curRuntime <- updated

                    if not seenExecutable then
                        leadingRuntime <- updated
                    else
                        runItems.Add (ExecDirective d)
                | ValueNone ->
                    if not seenExecutable then
                        match d with
                        | ConditionDirective cond -> conditions.Add (struct (cond, curRuntime))
                        | TimeoutDirective b -> timeoutOpt <- ValueSome b
                        | RetryDirective r -> retryCount <- r
                        | ParallelDirective p -> parallelismOpt <- ValueSome p
                        | OutputModeDirective m ->
                            outputMode <-
                                match m with
                                | InheritedOutput -> outputMode
                                | other -> other
                        | ContinueOnFailureDirective -> continueOnFail <- true
                        | FailIfSkippedDirective -> failOnSkip <- true
                        | OnFailureDirective h -> onFailureList.Add (h)
                        | FinallyDirective td -> finallyList.Add (td)
                        | WorkDirDirective _
                        | EnvDirective _
                        | StepTimeoutDirective _
                        | AcceptExitDirective _ -> ()
                    else
                        // Keep stage directives appearing after executable items (or inside dynamic blocks)
                        // in RunItems so they take effect in declaration order at their exact program point!
                        match d with
                        | TimeoutDirective b -> timeoutOpt <- ValueSome b
                        | RetryDirective r -> retryCount <- r
                        | ParallelDirective p when parallelismOpt.IsNone -> parallelismOpt <- ValueSome p
                        | OnFailureDirective h -> onFailureList.Add (h)
                        | FinallyDirective td -> finallyList.Add (td)
                        | ContinueOnFailureDirective -> continueOnFail <- true
                        | FailIfSkippedDirective -> failOnSkip <- true
                        | _ -> runItems.Add (ExecDirective d)
            | exec ->
                seenExecutable <- true
                runItems.Add (exec)

        { Conditions = List.ofSeq conditions
          Timeout = timeoutOpt
          RetryCount = retryCount
          Parallelism = parallelismOpt
          OutputMode = outputMode
          ContinueOnFailure = continueOnFail
          FailIfSkipped = failOnSkip
          OnFailureHandlers = List.ofSeq onFailureList
          FinallyStages = List.ofSeq finallyList
          InitialStepRuntime = leadingRuntime
          RunItems = runItems.ToArray () }

    let private evaluateConditionSpec (spec: StageConditionSpec) (runtimeAtDirective: StepRuntime) : struct (bool * string voption) =
        match spec with
        | PureCondition (passed, reason) -> struct (passed, reason)
        | EnvCondition variable ->
            let envDict = StepRuntime.buildContextEnv runtimeAtDirective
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

    let private evaluateDirectiveConditions (conditions: struct (StageConditionSpec * StepRuntime) list) : struct (bool * string voption) =
        let mutable passed = true
        let mutable skipReason: string voption = ValueNone
        let mutable rest = conditions

        while passed && not rest.IsEmpty do
            let struct (spec, rt) = rest.Head
            rest <- rest.Tail
            let struct (ok, reason) = evaluateConditionSpec spec rt

            if not ok then
                passed <- false
                skipReason <- reason

        struct (passed, skipReason)

    let private formatFailIfSkippedMessage (stageName: string) (reasonOpt: string voption) : string =
        match reasonOpt with
        | ValueSome reason -> $"Stage '{stageName}' was skipped ({reason}) while failIfSkipped is active."
        | ValueNone -> $"Stage '{stageName}' was skipped while failIfSkipped is active."

    [<Sealed>]
    type private ActiveStageState
        (
            summary: StageDirectiveSummary,
            host: BuildHost,
            startTs: int64,
            outerCancelToken: CancellationToken,
            baseStageToken: CancellationToken,
            baseStageTimedOut: unit -> bool
        ) =
        let gate = obj ()
        let mutable outputMode = summary.OutputMode
        let mutable continueOnFail = summary.ContinueOnFailure
        let mutable failOnSkip = summary.FailIfSkipped
        let mutable retryCount = summary.RetryCount

        let onFailures = ResizeArray<FailureContext -> Proc<unit>>(summary.OnFailureHandlers)

        let finallyList = ResizeArray<PlainStage>(summary.FinallyStages)
        let mutable timeoutBudget = summary.Timeout
        let dynTimeouts = ResizeArray<struct (CancellationTokenSource * TimeSpan)>()
        let mutable dynLinkedCts: CancellationTokenSource | null = null
        let mutable executedAnyStep = false
        let disposables = ResizeArray<IDisposable>()

        member _.ExecutedAnyStep = lock gate (fun () -> executedAnyStep)

        member _.MarkStepExecuted() =
            lock gate (fun () -> executedAnyStep <- true)

        member _.OutputMode
            with get () = lock gate (fun () -> outputMode)
            and set mode =
                lock gate (fun () ->
                    match mode with
                    | InheritedOutput -> ()
                    | explicitMode -> outputMode <- explicitMode)

        member _.ContinueOnFailure
            with get () = lock gate (fun () -> continueOnFail)
            and set v = lock gate (fun () -> continueOnFail <- v)

        member _.FailIfSkipped
            with get () = lock gate (fun () -> failOnSkip)
            and set v = lock gate (fun () -> failOnSkip <- v)

        member _.RetryCount
            with get () = lock gate (fun () -> retryCount)
            and set v = lock gate (fun () -> retryCount <- v)

        member _.AddOnFailure(handler: FailureContext -> Proc<unit>) =
            lock gate (fun () -> onFailures.Add (handler))

        member _.AddFinally(teardown: PlainStage) =
            lock gate (fun () -> finallyList.Add (teardown))

        member _.SnapshotOnFailures() =
            lock gate (fun () -> List.ofSeq onFailures)

        member _.SnapshotFinallyStages() =
            lock gate (fun () -> List.ofSeq finallyList)

        member _.InstallTimeout(budget: TimeSpan) =
            lock gate (fun () ->
                let spent = host.TimeProvider.GetElapsedTime (startTs)
                let remaining = budget - spent
                let cts = createTimedCts host.TimeProvider remaining

                let currentBase =
                    if isNull dynLinkedCts then
                        baseStageToken
                    else
                        dynLinkedCts.Token

                let linked = CancellationTokenSource.CreateLinkedTokenSource (currentBase, cts.Token)

                disposables.Add (linked)
                disposables.Add (cts)
                dynTimeouts.Add (struct (cts, budget))
                dynLinkedCts <- linked
                timeoutBudget <- ValueSome budget)

        member _.EffectiveToken =
            lock gate (fun () ->
                if isNull dynLinkedCts then
                    baseStageToken
                else
                    dynLinkedCts.Token)

        member _.TimeoutBudget =
            if baseStageTimedOut () then
                summary.Timeout
            else
                lock gate (fun () ->
                    let mutable fired: TimeSpan voption = ValueNone
                    let mutable idx = 0

                    while idx < dynTimeouts.Count && fired.IsNone do
                        let struct (cts, b) = dynTimeouts[idx]

                        if cts.IsCancellationRequested then
                            fired <- ValueSome b

                        idx <- idx + 1

                    match fired with
                    | ValueSome _ -> fired
                    | ValueNone -> timeoutBudget)

        member _.IsStageTimedOut() =
            if outerCancelToken.IsCancellationRequested then
                false
            elif baseStageTimedOut () then
                true
            else
                lock gate (fun () ->
                    let mutable anyFired = false
                    let mutable idx = 0

                    while idx < dynTimeouts.Count && not anyFired do
                        let struct (cts, _) = dynTimeouts[idx]

                        if cts.IsCancellationRequested then
                            anyFired <- true

                        idx <- idx + 1

                    anyFired)

        interface IDisposable with
            member _.Dispose() =
                lock gate (fun () ->
                    for i = disposables.Count - 1 downto 0 do
                        try
                            disposables[i].Dispose()
                        with _ ->
                            ()

                    disposables.Clear ()
                    dynTimeouts.Clear ()
                    dynLinkedCts <- null)

    [<NoEquality; NoComparison>]
    type private AttemptOutcome =
        | AttemptSucceeded
        | AttemptSkipped of reason: string voption
        | AttemptFailed of failures: FailureKind list
        | AttemptCancelled

    [<NoEquality; NoComparison>]
    type private ItemResult = { NestedReports: ScopeReport list; Timings: StageTiming list; Outcome: AttemptOutcome }

    let private configureStageStepRuntime
        (req: StageRunRequest)
        (stageName: string)
        (outputMode: StageOutputMode)
        (capturedLines: ResizeArray<StdStream * string>)
        (capturedGate: obj)
        (baseRuntime: StepRuntime)
        (stepCancelToken: CancellationToken)
        : StepRuntime =
        let allowPtyForStage =
            if req.InParallel then
                false, ValueNone
            else
                match outputMode with
                | VerboseOutput -> req.AllowPty
                | InheritedOutput -> req.AllowPty
                | CaptureOutput
                | QuietOutput
                | SilentOutput -> false, ValueNone

        let onChunk =
            match req.OnStreamChunk with
            | ValueSome cb -> ValueSome (fun kind bytes -> cb stageName kind bytes)
            | ValueNone -> ValueNone

        let onLine =
            match outputMode with
            | CaptureOutput -> ValueSome (fun stream line -> lock capturedGate (fun () -> capturedLines.Add ((stream, line))))
            | QuietOutput
            | SilentOutput -> ValueNone
            | VerboseOutput
            | InheritedOutput ->
                let inPar = req.InParallel

                match req.OnStageStreamLine, req.OnStreamLine with
                | ValueSome stgCb, ValueSome globalCb ->
                    ValueSome (fun stream line ->
                        stgCb stageName stream inPar line
                        globalCb stream line)
                | ValueSome stgCb, ValueNone -> ValueSome (fun stream line -> stgCb stageName stream inPar line)
                | ValueNone, ValueSome globalCb -> ValueSome globalCb
                | ValueNone, ValueNone -> ValueNone

        let writeLineFn =
            match outputMode with
            | SilentOutput -> ignore
            | CaptureOutput -> fun line -> lock capturedGate (fun () -> capturedLines.Add ((Out, line)))
            | QuietOutput
            | VerboseOutput
            | InheritedOutput ->
                match req.OnWriteLine with
                | ValueSome wl -> wl
                | ValueNone -> ignore

        { baseRuntime with
            AllowPty = allowPtyForStage
            OnStreamChunk = onChunk
            OnStreamLine = onLine
            WriteLine = writeLineFn
            CancellationToken = stepCancelToken }

    [<NoEquality; NoComparison>]
    type private ParallelBufferedEvent =
        | ParStageStart of stageName: string * depth: int * mode: StageOutputMode
        | ParStageComplete of report: ScopeReport * depth: int * mode: StageOutputMode
        | ParStageBypassed of report: ScopeReport * depth: int * mode: StageOutputMode
        | ParStreamLine of stageName: string * stream: StdStream * inParallel: bool * line: string
        | ParCapturedFailureLine of stageName: string * stream: StdStream * line: string
        | ParWriteLine of line: string

    let defaultRequest (stages: Stage list) : StageRunRequest =
        { Stages = stages
          Args = Seq.empty
          WorkDir = ValueNone
          EffectiveCacheDir = None
          BaseEnv = ValueNone
          CancellationToken = CancellationToken.None
          BypassDiskCache = false
          AllowPty = false, ValueNone
          InParallel = false
          OnStageStart = ValueNone
          OnStageComplete = ValueNone
          OnStageBypassed = ValueNone
          OnStreamChunk = ValueNone
          OnStreamLine = ValueNone
          OnStageStreamLine = ValueNone
          OnCapturedFailureLine = ValueNone
          OnWriteLine = ValueNone
          OnAnnotation = ValueNone }

    let private notifyBypassed (req: StageRunRequest) (report: ScopeReport) (depth: int) (mode: StageOutputMode) : unit =
        match req.OnStageBypassed with
        | ValueSome cb -> cb report depth mode
        | ValueNone -> ()

    let rec private executeStageCore
        (host: BuildHost)
        (req: StageRunRequest)
        (inv: InvocationRuntime)
        (parentRuntime: StepRuntime)
        (parentOutputMode: StageOutputMode)
        (outerCancelToken: CancellationToken)
        (depth: int)
        (stage: Stage)
        : Task<ScopeReport * StageTiming list> =
        task {
            let startTs = host.TimeProvider.GetTimestamp ()

            // Evaluate pre-producer guards before branching or demanding any Produce
            let struct (prePassed, preSkipReason) = evaluatePreGuards stage.PreGuards inv.ParseResult inv.Redactor

            if not prePassed then
                let elapsed = host.TimeProvider.GetElapsedTime (startTs)
                let outcome = Skipped preSkipReason
                host.SetStageStatus (stage.Name, ValueSome outcome)

                let report: ScopeReport =
                    { Name = stage.Name; Outcome = outcome; Propagates = true; Elapsed = elapsed; Failures = []; Nested = [] }

                let timing: StageTiming = { Name = stage.Name; Depth = depth; Elapsed = elapsed; Outcome = outcome }

                notifyBypassed req report depth parentOutputMode
                return report, [ timing ]
            else
                match StagePlanHelpers.stepBranchOne inv.ParseResult inv.Redactor stage with
                | ValueSome chosen -> return! executeStageCore host req inv parentRuntime parentOutputMode outerCancelToken depth chosen
                | ValueNone ->
                    if outerCancelToken.IsCancellationRequested then
                        let elapsed = host.TimeProvider.GetElapsedTime (startTs)
                        host.SetStageStatus (stage.Name, ValueSome Cancelled)

                        let report: ScopeReport =
                            { Name = stage.Name; Outcome = Cancelled; Propagates = true; Elapsed = elapsed; Failures = []; Nested = [] }

                        let timing: StageTiming = { Name = stage.Name; Depth = depth; Elapsed = elapsed; Outcome = Cancelled }

                        notifyBypassed req report depth parentOutputMode
                        return report, [ timing ]
                    else
                        host.AdjustActiveStages (1)
                        host.SetStageStatus (stage.Name, ValueNone)

                        try
                            return! executeNonBranchStage host req inv parentRuntime parentOutputMode outerCancelToken depth startTs stage
                        finally
                            host.AdjustActiveStages (-1)
        }

    and private executeNonBranchStage
        (host: BuildHost)
        (req: StageRunRequest)
        (inv: InvocationRuntime)
        (parentRuntime: StepRuntime)
        (parentOutputMode: StageOutputMode)
        (outerCancelToken: CancellationToken)
        (depth: int)
        (startTs: int64)
        (stage: Stage)
        : Task<ScopeReport * StageTiming list> =
        task {
            let mutable stageStarted = false

            let notifyStart (mode: StageOutputMode) =
                if not stageStarted then
                    stageStarted <- true

                    match req.OnStageStart with
                    | ValueSome cb -> cb stage.Name depth mode
                    | ValueNone -> ()

            let notifyFinish (report: ScopeReport) (mode: StageOutputMode) =
                if stageStarted then
                    match req.OnStageComplete with
                    | ValueSome cb -> cb report depth mode
                    | ValueNone -> ()
                else
                    notifyBypassed req report depth mode

            let makeDiskHitResult (mode: StageOutputMode) (continueOnFail: bool) : ScopeReport * StageTiming list =
                let elapsed = host.TimeProvider.GetElapsedTime (startTs)
                let outcome = Cached DiskCache
                host.SetStageStatus (stage.Name, ValueSome outcome)

                let report: ScopeReport =
                    { Name = stage.Name; Outcome = outcome; Propagates = not continueOnFail; Elapsed = elapsed; Failures = []; Nested = [] }

                let timing: StageTiming = { Name = stage.Name; Depth = depth; Elapsed = elapsed; Outcome = outcome }

                notifyFinish report mode
                report, [ timing ]

            let mutable preDemandOutcome: (ScopeReport * StageTiming list) voption = ValueNone
            let mutable buildAttemptItems: (unit -> ResizeArray<ExecItem>) voption = ValueNone

            let mutable demandFailureSummary: (FailureKind * StageDirectiveSummary) voption = ValueNone

            let mutable demandCancelledSummary: StageDirectiveSummary voption = ValueNone

            match stage.Plan with
            | PlainPlan root ->
                buildAttemptItems <-
                    ValueSome (fun () ->
                        let items = ResizeArray<ExecItem>()
                        flattenLeafItems root items
                        items)
            | CompositePlan unboundRoot ->
                buildAttemptItems <-
                    ValueSome (fun () ->
                        let items = ResizeArray<ExecItem>()
                        flattenUnboundItems unboundRoot items
                        items)
            | InputBoundPlan (prefix, expand) ->
                let mutable expandFailed: FailureKind voption = ValueNone
                let mutable bodyFactory: unit -> LeafNode = fun () -> LeafNoop

                try
                    bodyFactory <- expand inv.ParseResult inv.Redactor
                with
                | :? ThreadInterruptedException as tie -> ExceptionDispatchInfo.Throw tie
                | :? Ranvier.Dag.CycleDetected as cd -> ExceptionDispatchInfo.Throw cd
                | ex -> expandFailed <- ValueSome (FailureKind.ExceptionRaised ex)

                match expandFailed with
                | ValueSome fk ->
                    let prefixItems = ResizeArray<ExecItem>()
                    flattenLeafItems prefix prefixItems
                    let prefixSummary = summarizeItems parentRuntime parentOutputMode prefixItems
                    notifyStart prefixSummary.OutputMode
                    demandFailureSummary <- ValueSome (fk, prefixSummary)
                | ValueNone ->
                    buildAttemptItems <-
                        ValueSome (fun () ->
                            let items = ResizeArray<ExecItem>()
                            flattenLeafItems prefix items
                            flattenLeafItems (bodyFactory ()) items
                            items)
            | DepBoundPlan (prefix, _tryWarm, _tryExpandNoRun, demandAndExpand) ->
                let prefixItems = ResizeArray<ExecItem>()
                flattenLeafItems prefix prefixItems
                let prefixSummary = summarizeItems parentRuntime parentOutputMode prefixItems

                let struct (prefixCondOk, prefixSkipReason) = evaluateDirectiveConditions prefixSummary.Conditions

                if not prefixCondOk then
                    if prefixSummary.FailIfSkipped then
                        notifyStart prefixSummary.OutputMode

                        let fk = FailureKind.Reported (formatFailIfSkippedMessage stage.Name prefixSkipReason)

                        demandFailureSummary <- ValueSome (fk, prefixSummary)
                    else
                        let elapsed = host.TimeProvider.GetElapsedTime (startTs)
                        let outcome = Skipped prefixSkipReason
                        host.SetStageStatus (stage.Name, ValueSome outcome)

                        let report: ScopeReport =
                            { Name = stage.Name
                              Outcome = outcome
                              Propagates = not prefixSummary.ContinueOnFailure
                              Elapsed = elapsed
                              Failures = []
                              Nested = [] }

                        let timing: StageTiming = { Name = stage.Name; Depth = depth; Elapsed = elapsed; Outcome = outcome }

                        notifyFinish report prefixSummary.OutputMode
                        preDemandOutcome <- ValueSome (report, [ timing ])
                else
                    let prefixTimeoutCts =
                        match prefixSummary.Timeout with
                        | ValueSome budget -> createTimedCts host.TimeProvider budget
                        | ValueNone -> null

                    let prefixLinkedCts =
                        if isNull prefixTimeoutCts then
                            null
                        else
                            CancellationTokenSource.CreateLinkedTokenSource (outerCancelToken, prefixTimeoutCts.Token)

                    let demandToken =
                        if isNull prefixLinkedCts then
                            outerCancelToken
                        else
                            prefixLinkedCts.Token

                    try
                        try
                            let! bodyFactory = demandAndExpand inv demandToken

                            buildAttemptItems <-
                                ValueSome (fun () ->
                                    let items = ResizeArray<ExecItem>()
                                    flattenLeafItems prefix items
                                    flattenLeafItems (bodyFactory ()) items
                                    items)
                        with
                        | :? ThreadInterruptedException as tie -> ExceptionDispatchInfo.Throw tie
                        | :? Ranvier.Dag.CycleDetected as cd -> ExceptionDispatchInfo.Throw cd
                        | ProduceFailedException (_, fk) ->
                            notifyStart prefixSummary.OutputMode
                            demandFailureSummary <- ValueSome (fk, prefixSummary)
                        | :? OperationCanceledException when outerCancelToken.IsCancellationRequested ->
                            demandCancelledSummary <- ValueSome prefixSummary
                        | :? OperationCanceledException when
                            not (isNull prefixTimeoutCts)
                            && prefixTimeoutCts.IsCancellationRequested
                            ->
                            notifyStart prefixSummary.OutputMode
                            let fk = FailureKind.TimedOut (stage.Name, prefixSummary.Timeout.Value)
                            demandFailureSummary <- ValueSome (fk, prefixSummary)
                        | ex ->
                            notifyStart prefixSummary.OutputMode
                            demandFailureSummary <- ValueSome (FailureKind.ExceptionRaised ex, prefixSummary)
                    finally
                        if not (isNull prefixLinkedCts) then
                            prefixLinkedCts.Dispose ()

                        if not (isNull prefixTimeoutCts) then
                            prefixTimeoutCts.Dispose ()
            | BranchPlan _ -> ()

            match preDemandOutcome with
            | ValueSome early -> return early
            | ValueNone ->
                match demandCancelledSummary with
                | ValueSome summary ->
                    return!
                        finalizeStageExecution
                            host
                            req
                            inv
                            notifyFinish
                            outerCancelToken
                            depth
                            startTs
                            stage
                            summary.OutputMode
                            summary.ContinueOnFailure
                            summary.OnFailureHandlers
                            summary.FinallyStages
                            stageStarted
                            summary.InitialStepRuntime
                            AttemptCancelled
                            []
                            []
                            (ResizeArray ())
                | ValueNone ->
                    if
                        outerCancelToken.IsCancellationRequested
                        && demandFailureSummary.IsNone
                    then
                        let elapsed = host.TimeProvider.GetElapsedTime (startTs)
                        host.SetStageStatus (stage.Name, ValueSome Cancelled)

                        let report: ScopeReport =
                            { Name = stage.Name; Outcome = Cancelled; Propagates = true; Elapsed = elapsed; Failures = []; Nested = [] }

                        let timing: StageTiming = { Name = stage.Name; Depth = depth; Elapsed = elapsed; Outcome = Cancelled }

                        notifyFinish report parentOutputMode
                        return report, [ timing ]
                    else
                        match demandFailureSummary with
                        | ValueSome (fk, summary) ->
                            notifyStart summary.OutputMode

                            return!
                                finalizeStageExecution
                                    host
                                    req
                                    inv
                                    notifyFinish
                                    outerCancelToken
                                    depth
                                    startTs
                                    stage
                                    summary.OutputMode
                                    summary.ContinueOnFailure
                                    summary.OnFailureHandlers
                                    summary.FinallyStages
                                    true
                                    summary.InitialStepRuntime
                                    (AttemptFailed [ fk ])
                                    []
                                    []
                                    (ResizeArray ())
                        | ValueNone ->
                            let itemFactory = buildAttemptItems.Value
                            let mutable firstFactoryErr: FailureKind voption = ValueNone
                            let mutable firstRawItems = ResizeArray<ExecItem>()

                            try
                                firstRawItems <- itemFactory ()
                            with
                            | :? ThreadInterruptedException as tie -> ExceptionDispatchInfo.Throw tie
                            | :? Ranvier.Dag.CycleDetected as cd -> ExceptionDispatchInfo.Throw cd
                            | ex -> firstFactoryErr <- ValueSome (FailureKind.ExceptionRaised ex)

                            match firstFactoryErr with
                            | ValueSome fk ->
                                let fallbackSummary = summarizeItems parentRuntime parentOutputMode (ResizeArray ())
                                notifyStart fallbackSummary.OutputMode

                                return!
                                    finalizeStageExecution
                                        host
                                        req
                                        inv
                                        notifyFinish
                                        outerCancelToken
                                        depth
                                        startTs
                                        stage
                                        fallbackSummary.OutputMode
                                        fallbackSummary.ContinueOnFailure
                                        fallbackSummary.OnFailureHandlers
                                        fallbackSummary.FinallyStages
                                        true
                                        fallbackSummary.InitialStepRuntime
                                        (AttemptFailed [ fk ])
                                        []
                                        []
                                        (ResizeArray ())
                            | ValueNone ->
                                let firstSummary = summarizeItems parentRuntime parentOutputMode firstRawItems

                                let struct (condPassed, skipReason) = evaluateDirectiveConditions firstSummary.Conditions

                                if not condPassed then
                                    if firstSummary.FailIfSkipped then
                                        notifyStart firstSummary.OutputMode
                                        let fk = FailureKind.Reported (formatFailIfSkippedMessage stage.Name skipReason)

                                        return!
                                            finalizeStageExecution
                                                host
                                                req
                                                inv
                                                notifyFinish
                                                outerCancelToken
                                                depth
                                                startTs
                                                stage
                                                firstSummary.OutputMode
                                                firstSummary.ContinueOnFailure
                                                firstSummary.OnFailureHandlers
                                                firstSummary.FinallyStages
                                                false
                                                firstSummary.InitialStepRuntime
                                                (AttemptFailed [ fk ])
                                                []
                                                []
                                                (ResizeArray ())
                                    else
                                        let elapsed = host.TimeProvider.GetElapsedTime (startTs)
                                        let outcome = Skipped skipReason
                                        host.SetStageStatus (stage.Name, ValueSome outcome)

                                        let report: ScopeReport =
                                            { Name = stage.Name
                                              Outcome = outcome
                                              Propagates = not firstSummary.ContinueOnFailure
                                              Elapsed = elapsed
                                              Failures = []
                                              Nested = [] }

                                        let timing: StageTiming = { Name = stage.Name; Depth = depth; Elapsed = elapsed; Outcome = outcome }

                                        notifyFinish report firstSummary.OutputMode
                                        return report, [ timing ]
                                else
                                    let mutable postCondDiskHit = false
                                    let mutable postCondCheckFailure: FailureKind voption = ValueNone
                                    let mutable postCondCancelled = false

                                    match stage.DiskCache with
                                    | ValueSome diskCache when not inv.BypassDiskCache ->
                                        try
                                            let! hit =
                                                diskCache.TryCheckHitAsync (
                                                    inv,
                                                    firstSummary.InitialStepRuntime.WorkDir,
                                                    stage.Symbols,
                                                    stage.Producers,
                                                    outerCancelToken
                                                )

                                            postCondDiskHit <- hit
                                        with
                                        | :? ThreadInterruptedException as tie -> ExceptionDispatchInfo.Throw tie
                                        | :? Ranvier.Dag.CycleDetected as cd -> ExceptionDispatchInfo.Throw cd
                                        | ProduceFailedException (_, fk) -> postCondCheckFailure <- ValueSome fk
                                        | :? OperationCanceledException when outerCancelToken.IsCancellationRequested -> postCondCancelled <- true
                                        | ex -> postCondCheckFailure <- ValueSome (FailureKind.ExceptionRaised ex)
                                    | _ -> ()

                                    if postCondCancelled then
                                        let elapsed = host.TimeProvider.GetElapsedTime (startTs)
                                        host.SetStageStatus (stage.Name, ValueSome Cancelled)

                                        let report: ScopeReport =
                                            { Name = stage.Name
                                              Outcome = Cancelled
                                              Propagates = not firstSummary.ContinueOnFailure
                                              Elapsed = elapsed
                                              Failures = []
                                              Nested = [] }

                                        let timing: StageTiming = { Name = stage.Name; Depth = depth; Elapsed = elapsed; Outcome = Cancelled }

                                        notifyFinish report firstSummary.OutputMode
                                        return report, [ timing ]
                                    elif postCondCheckFailure.IsSome then
                                        notifyStart firstSummary.OutputMode

                                        return!
                                            finalizeStageExecution
                                                host
                                                req
                                                inv
                                                notifyFinish
                                                outerCancelToken
                                                depth
                                                startTs
                                                stage
                                                firstSummary.OutputMode
                                                firstSummary.ContinueOnFailure
                                                firstSummary.OnFailureHandlers
                                                firstSummary.FinallyStages
                                                true
                                                firstSummary.InitialStepRuntime
                                                (AttemptFailed [ postCondCheckFailure.Value ])
                                                []
                                                []
                                                (ResizeArray ())
                                    elif postCondDiskHit then
                                        return makeDiskHitResult firstSummary.OutputMode firstSummary.ContinueOnFailure
                                    else
                                        notifyStart firstSummary.OutputMode

                                        let stageTimeoutCts =
                                            match firstSummary.Timeout with
                                            | ValueSome budget ->
                                                let spent = host.TimeProvider.GetElapsedTime (startTs)
                                                createTimedCts host.TimeProvider (budget - spent)
                                            | ValueNone -> null

                                        let stageLinkedCts =
                                            if isNull stageTimeoutCts then
                                                null
                                            else
                                                CancellationTokenSource.CreateLinkedTokenSource (outerCancelToken, stageTimeoutCts.Token)

                                        let baseStageToken =
                                            if isNull stageLinkedCts then
                                                outerCancelToken
                                            else
                                                stageLinkedCts.Token

                                        let baseIsTimedOut () =
                                            not (isNull stageTimeoutCts)
                                            && stageTimeoutCts.IsCancellationRequested
                                            && not outerCancelToken.IsCancellationRequested

                                        let mutable finalAttemptOutcome = AttemptSucceeded
                                        let mutable finalNested: ScopeReport list = []
                                        let mutable finalChildTimings: StageTiming list = []
                                        let mutable finalCaptured = ResizeArray<StdStream * string>()
                                        let mutable finalOutputMode = firstSummary.OutputMode
                                        let mutable finalContinueOnFail = firstSummary.ContinueOnFailure
                                        let mutable finalOnFailures = firstSummary.OnFailureHandlers
                                        let mutable finalFinallyStages = firstSummary.FinallyStages
                                        let mutable finalExecutedAnyStep = false

                                        try
                                            let mutable maxAttempts = 1 + firstSummary.RetryCount
                                            let mutable attempt = 0
                                            let mutable keepRetrying = true

                                            while attempt < maxAttempts && keepRetrying do
                                                let mutable retryFactoryErr: FailureKind voption = ValueNone
                                                let mutable summaryForAttempt = firstSummary

                                                if attempt > 0 then
                                                    try
                                                        summaryForAttempt <- summarizeItems parentRuntime parentOutputMode (itemFactory ())
                                                    with
                                                    | :? ThreadInterruptedException as tie -> ExceptionDispatchInfo.Throw tie
                                                    | :? Ranvier.Dag.CycleDetected as cd -> ExceptionDispatchInfo.Throw cd
                                                    | ex -> retryFactoryErr <- ValueSome (FailureKind.ExceptionRaised ex)

                                                match retryFactoryErr with
                                                | ValueSome fk ->
                                                    finalAttemptOutcome <- AttemptFailed [ fk ]
                                                    finalNested <- []
                                                    finalChildTimings <- []
                                                    finalCaptured <- ResizeArray<StdStream * string>()

                                                    if outerCancelToken.IsCancellationRequested then
                                                        finalAttemptOutcome <- AttemptCancelled
                                                        keepRetrying <- false
                                                    elif baseIsTimedOut () then
                                                        let budget =
                                                            firstSummary.Timeout
                                                            |> ValueOption.defaultValue TimeSpan.Zero

                                                        finalAttemptOutcome <- AttemptFailed (mergeStageTimeoutFailures stage.Name budget [ fk ])
                                                        keepRetrying <- false
                                                    else
                                                        attempt <- attempt + 1

                                                        if attempt >= maxAttempts then
                                                            keepRetrying <- false
                                                | ValueNone ->
                                                    use activeState =
                                                        new ActiveStageState (
                                                            summaryForAttempt,
                                                            host,
                                                            startTs,
                                                            outerCancelToken,
                                                            baseStageToken,
                                                            baseIsTimedOut
                                                        )

                                                    let capturedLines = ResizeArray<StdStream * string>()
                                                    let capturedGate = obj ()

                                                    let! itemRes =
                                                        executeSummaryItems
                                                            host
                                                            req
                                                            inv
                                                            stage.Name
                                                            summaryForAttempt
                                                            activeState
                                                            capturedLines
                                                            capturedGate
                                                            outerCancelToken
                                                            depth

                                                    finalAttemptOutcome <- itemRes.Outcome
                                                    finalNested <- itemRes.NestedReports
                                                    finalChildTimings <- itemRes.Timings
                                                    finalCaptured <- capturedLines
                                                    finalOutputMode <- activeState.OutputMode
                                                    finalContinueOnFail <- activeState.ContinueOnFailure
                                                    finalOnFailures <- activeState.SnapshotOnFailures ()
                                                    finalFinallyStages <- activeState.SnapshotFinallyStages ()
                                                    finalExecutedAnyStep <- activeState.ExecutedAnyStep
                                                    maxAttempts <- max maxAttempts (1 + activeState.RetryCount)

                                                    match itemRes.Outcome with
                                                    | AttemptSucceeded
                                                    | AttemptSkipped _
                                                    | AttemptCancelled -> keepRetrying <- false
                                                    | AttemptFailed fs ->
                                                        if outerCancelToken.IsCancellationRequested then
                                                            finalAttemptOutcome <- AttemptCancelled
                                                            keepRetrying <- false
                                                        elif activeState.IsStageTimedOut () then
                                                            let budget =
                                                                activeState.TimeoutBudget
                                                                |> ValueOption.defaultValue TimeSpan.Zero

                                                            finalAttemptOutcome <- AttemptFailed (mergeStageTimeoutFailures stage.Name budget fs)

                                                            keepRetrying <- false
                                                        else
                                                            attempt <- attempt + 1

                                                            if attempt >= maxAttempts then
                                                                keepRetrying <- false
                                        finally
                                            if not (isNull stageLinkedCts) then
                                                stageLinkedCts.Dispose ()

                                            if not (isNull stageTimeoutCts) then
                                                stageTimeoutCts.Dispose ()

                                        return!
                                            finalizeStageExecution
                                                host
                                                req
                                                inv
                                                notifyFinish
                                                outerCancelToken
                                                depth
                                                startTs
                                                stage
                                                finalOutputMode
                                                finalContinueOnFail
                                                finalOnFailures
                                                finalFinallyStages
                                                finalExecutedAnyStep
                                                firstSummary.InitialStepRuntime
                                                finalAttemptOutcome
                                                finalNested
                                                finalChildTimings
                                                finalCaptured
        }

    and private executeSummaryItems
        (host: BuildHost)
        (req: StageRunRequest)
        (inv: InvocationRuntime)
        (stageName: string)
        (summary: StageDirectiveSummary)
        (activeState: ActiveStageState)
        (capturedLines: ResizeArray<StdStream * string>)
        (capturedGate: obj)
        (outerCancelToken: CancellationToken)
        (depth: int)
        : Task<ItemResult> =
        match summary.Parallelism with
        | ValueNone ->
            executeItemsSequential
                host
                req
                inv
                stageName
                summary.InitialStepRuntime
                activeState
                summary.RunItems
                capturedLines
                capturedGate
                outerCancelToken
                depth
        | ValueSome maxConc ->
            executeItemsParallel
                host
                req
                inv
                stageName
                summary.InitialStepRuntime
                activeState
                maxConc
                summary.RunItems
                capturedLines
                capturedGate
                outerCancelToken
                depth

    and private executeSingleExecItem
        (host: BuildHost)
        (req: StageRunRequest)
        (inv: InvocationRuntime)
        (stageName: string)
        (curRuntime: StepRuntime)
        (activeState: ActiveStageState)
        (capturedLines: ResizeArray<StdStream * string>)
        (capturedGate: obj)
        (outerCancelToken: CancellationToken)
        (depth: int)
        (item: ExecItem)
        : Task<StepRuntime * ItemResult> =
        task {
            let mapStepError (res: Result<unit, FailureKind>) : AttemptOutcome =
                match res with
                | Ok () -> AttemptSucceeded
                | Error fk -> AttemptFailed [ fk ]

            let runLeafSubtree (startRuntime: StepRuntime) (subNode: LeafNode) : Task<ItemResult> =
                let subItems = ResizeArray<ExecItem>()
                flattenLeafItems subNode subItems

                executeItemsSequential
                    host
                    req
                    inv
                    stageName
                    startRuntime
                    activeState
                    (subItems.ToArray ())
                    capturedLines
                    capturedGate
                    outerCancelToken
                    depth

            let timeoutBudgetOrZero () =
                activeState.TimeoutBudget
                |> ValueOption.defaultValue TimeSpan.Zero

            match item with
            | ExecDirective d ->
                match applyScopedDirective curRuntime d with
                | ValueSome nextRt -> return nextRt, { NestedReports = []; Timings = []; Outcome = AttemptSucceeded }
                | ValueNone ->
                    let dirOutcome =
                        match d with
                        | ConditionDirective cond ->
                            let struct (ok, reason) = evaluateConditionSpec cond curRuntime

                            if ok then
                                AttemptSucceeded
                            elif activeState.FailIfSkipped then
                                AttemptFailed [ FailureKind.Reported (formatFailIfSkippedMessage stageName reason) ]
                            else
                                AttemptSkipped reason
                        | OutputModeDirective mode ->
                            activeState.OutputMode <- mode
                            AttemptSucceeded
                        | ContinueOnFailureDirective ->
                            activeState.ContinueOnFailure <- true
                            AttemptSucceeded
                        | FailIfSkippedDirective ->
                            activeState.FailIfSkipped <- true
                            AttemptSucceeded
                        | OnFailureDirective handler ->
                            activeState.AddOnFailure (handler)
                            AttemptSucceeded
                        | FinallyDirective teardown ->
                            activeState.AddFinally (teardown)
                            AttemptSucceeded
                        | RetryDirective retries ->
                            activeState.RetryCount <- retries
                            AttemptSucceeded
                        | TimeoutDirective budget ->
                            activeState.InstallTimeout (budget)
                            AttemptSucceeded
                        | ParallelDirective _
                        | WorkDirDirective _
                        | EnvDirective _
                        | StepTimeoutDirective _
                        | AcceptExitDirective _ -> AttemptSucceeded

                    return curRuntime, { NestedReports = []; Timings = []; Outcome = dirOutcome }
            | ExecStep procStep ->
                activeState.MarkStepExecuted ()
                let stageToken = activeState.EffectiveToken
                let currentMode = activeState.OutputMode

                let stepRt = configureStageStepRuntime req stageName currentMode capturedLines capturedGate curRuntime stageToken

                host.AdjustActiveSteps (1)

                try
                    try
                        let! res = Proc.execute stepRt procStep

                        return curRuntime, { NestedReports = []; Timings = []; Outcome = mapStepError res }
                    with
                    | :? ThreadInterruptedException as tie ->
                        ExceptionDispatchInfo.Throw tie
                        return Unchecked.defaultof<_>
                    | :? Ranvier.Dag.CycleDetected as cd ->
                        ExceptionDispatchInfo.Throw cd
                        return Unchecked.defaultof<_>
                    | :? OperationCanceledException when outerCancelToken.IsCancellationRequested ->
                        return curRuntime, { NestedReports = []; Timings = []; Outcome = AttemptCancelled }
                    | :? OperationCanceledException when activeState.IsStageTimedOut () ->
                        return
                            curRuntime,
                            { NestedReports = []
                              Timings = []
                              Outcome = AttemptFailed [ FailureKind.TimedOut (stageName, timeoutBudgetOrZero ()) ] }
                    | ex -> return curRuntime, { NestedReports = []; Timings = []; Outcome = AttemptFailed [ FailureKind.ExceptionRaised ex ] }
                finally
                    host.AdjustActiveSteps (-1)
            | ExecChildStage childStage ->
                activeState.MarkStepExecuted ()
                let stageToken = activeState.EffectiveToken
                let currentMode = activeState.OutputMode

                let! childReport, childTimings = executeStageCore host req inv curRuntime currentMode stageToken (depth + 1) childStage

                let childAttemptOutcome =
                    match childReport.Outcome with
                    | Cancelled when outerCancelToken.IsCancellationRequested -> AttemptCancelled
                    | Cancelled when activeState.IsStageTimedOut () -> AttemptFailed [ FailureKind.TimedOut (stageName, timeoutBudgetOrZero ()) ]
                    | Cancelled -> AttemptCancelled
                    | Failed when childReport.Propagates ->
                        let fs =
                            if List.isEmpty childReport.Failures then
                                [ FailureKind.Reported $"Child stage '{childStage.Name}' failed." ]
                            else
                                childReport.Failures

                        AttemptFailed fs
                    | _ -> AttemptSucceeded

                return curRuntime, { NestedReports = [ childReport ]; Timings = childTimings; Outcome = childAttemptOutcome }
            | ExecProcBind bindNode ->
                activeState.MarkStepExecuted ()
                let stageToken = activeState.EffectiveToken
                let currentMode = activeState.OutputMode

                let stepRt = configureStageStepRuntime req stageName currentMode capturedLines capturedGate curRuntime stageToken

                let nestedAcc = ResizeArray<ScopeReport>()
                let timingAcc = ResizeArray<StageTiming>()
                let mutable subFailure: AttemptOutcome voption = ValueNone

                host.AdjustActiveSteps (1)

                try
                    try
                        let! res =
                            bindNode.ExecuteStep (
                                stepRt,
                                fun nextLeaf ->
                                    task {
                                        let! subRes = runLeafSubtree curRuntime nextLeaf
                                        nestedAcc.AddRange (subRes.NestedReports)
                                        timingAcc.AddRange (subRes.Timings)

                                        match subRes.Outcome with
                                        | AttemptSucceeded -> return Ok ()
                                        | AttemptSkipped reason ->
                                            subFailure <- ValueSome (AttemptSkipped reason)
                                            return Ok ()
                                        | AttemptCancelled ->
                                            subFailure <- ValueSome AttemptCancelled
                                            return Ok ()
                                        | AttemptFailed fs ->
                                            subFailure <- ValueSome (AttemptFailed fs)
                                            return Error (List.head fs)
                                    }
                            )

                        let finalOutcome =
                            match subFailure with
                            | ValueSome o -> o
                            | ValueNone -> mapStepError res

                        return curRuntime, { NestedReports = List.ofSeq nestedAcc; Timings = List.ofSeq timingAcc; Outcome = finalOutcome }
                    with
                    | :? ThreadInterruptedException as tie ->
                        ExceptionDispatchInfo.Throw tie
                        return Unchecked.defaultof<_>
                    | :? Ranvier.Dag.CycleDetected as cd ->
                        ExceptionDispatchInfo.Throw cd
                        return Unchecked.defaultof<_>
                    | :? OperationCanceledException when outerCancelToken.IsCancellationRequested ->
                        return curRuntime, { NestedReports = List.ofSeq nestedAcc; Timings = List.ofSeq timingAcc; Outcome = AttemptCancelled }
                    | :? OperationCanceledException when activeState.IsStageTimedOut () ->
                        return
                            curRuntime,
                            { NestedReports = List.ofSeq nestedAcc
                              Timings = List.ofSeq timingAcc
                              Outcome = AttemptFailed [ FailureKind.TimedOut (stageName, timeoutBudgetOrZero ()) ] }
                    | ex ->
                        return
                            curRuntime,
                            { NestedReports = List.ofSeq nestedAcc
                              Timings = List.ofSeq timingAcc
                              Outcome = AttemptFailed [ FailureKind.ExceptionRaised ex ] }
                finally
                    host.AdjustActiveSteps (-1)
            | ExecWhile (guard, body) ->
                let nestedAcc = ResizeArray<ScopeReport>()
                let timingAcc = ResizeArray<StageTiming>()
                let mutable outcome = AttemptSucceeded
                let mutable keepLooping = true

                while keepLooping do
                    if outerCancelToken.IsCancellationRequested then
                        outcome <- AttemptCancelled
                        keepLooping <- false
                    elif activeState.IsStageTimedOut () then
                        outcome <- AttemptFailed [ FailureKind.TimedOut (stageName, timeoutBudgetOrZero ()) ]
                        keepLooping <- false
                    else
                        let mutable shouldContinue = false

                        try
                            shouldContinue <- guard ()
                        with
                        | :? ThreadInterruptedException as tie -> ExceptionDispatchInfo.Throw tie
                        | :? Ranvier.Dag.CycleDetected as cd -> ExceptionDispatchInfo.Throw cd
                        | ex ->
                            outcome <- AttemptFailed [ FailureKind.ExceptionRaised ex ]
                            keepLooping <- false

                        if keepLooping then
                            if not shouldContinue then
                                keepLooping <- false
                            else
                                let! iterRes = runLeafSubtree curRuntime body
                                nestedAcc.AddRange (iterRes.NestedReports)
                                timingAcc.AddRange (iterRes.Timings)

                                match iterRes.Outcome with
                                | AttemptSucceeded -> ()
                                | other ->
                                    outcome <- other
                                    keepLooping <- false

                return curRuntime, { NestedReports = List.ofSeq nestedAcc; Timings = List.ofSeq timingAcc; Outcome = outcome }
            | ExecTryFinally (body, compensation) ->
                let mutable bodyRes: ItemResult voption = ValueNone
                let mutable compEx: exn voption = ValueNone

                try
                    let! r = runLeafSubtree curRuntime body
                    bodyRes <- ValueSome r
                finally
                    try
                        compensation ()
                    with
                    | :? ThreadInterruptedException as tie -> ExceptionDispatchInfo.Throw tie
                    | :? Ranvier.Dag.CycleDetected as cd -> ExceptionDispatchInfo.Throw cd
                    | ex -> compEx <- ValueSome ex

                let resolved =
                    match bodyRes, compEx with
                    | ValueSome r, ValueNone -> r
                    | ValueSome r, ValueSome ex ->
                        let compFk = FailureKind.ExceptionRaised ex

                        let mergedOutcome =
                            match r.Outcome with
                            | AttemptSucceeded
                            | AttemptSkipped _ -> AttemptFailed [ compFk ]
                            | AttemptFailed fs -> AttemptFailed (fs @ [ compFk ])
                            | AttemptCancelled -> AttemptCancelled

                        { r with Outcome = mergedOutcome }
                    | ValueNone, ValueSome ex -> { NestedReports = []; Timings = []; Outcome = AttemptFailed [ FailureKind.ExceptionRaised ex ] }
                    | ValueNone, ValueNone -> { NestedReports = []; Timings = []; Outcome = AttemptCancelled }

                return curRuntime, resolved
        }

    and private executeItemsSequential
        (host: BuildHost)
        (req: StageRunRequest)
        (inv: InvocationRuntime)
        (stageName: string)
        (initialRuntime: StepRuntime)
        (activeState: ActiveStageState)
        (items: ExecItem[])
        (capturedLines: ResizeArray<StdStream * string>)
        (capturedGate: obj)
        (outerCancelToken: CancellationToken)
        (depth: int)
        : Task<ItemResult> =
        task {
            let nested = ResizeArray<ScopeReport>()
            let timings = ResizeArray<StageTiming>()
            let mutable curRuntime = initialRuntime
            let mutable outcome = AttemptSucceeded
            let mutable i = 0

            while i < items.Length
                  && (match outcome with
                      | AttemptSucceeded -> true
                      | _ -> false) do
                if outerCancelToken.IsCancellationRequested then
                    outcome <- AttemptCancelled
                elif activeState.IsStageTimedOut () then
                    let budget =
                        activeState.TimeoutBudget
                        |> ValueOption.defaultValue TimeSpan.Zero

                    outcome <- AttemptFailed [ FailureKind.TimedOut (stageName, budget) ]
                else
                    match items[i] with
                    | ExecDirective (ParallelDirective maxConc) ->
                        let remaining =
                            if i + 1 >= items.Length then
                                Array.empty
                            else
                                items[i + 1 ..]

                        let! parRes =
                            executeItemsParallel
                                host
                                req
                                inv
                                stageName
                                curRuntime
                                activeState
                                maxConc
                                remaining
                                capturedLines
                                capturedGate
                                outerCancelToken
                                depth

                        nested.AddRange (parRes.NestedReports)
                        timings.AddRange (parRes.Timings)
                        outcome <- parRes.Outcome
                        i <- items.Length
                    | currentItem ->
                        let! nextRuntime, itemRes =
                            executeSingleExecItem
                                host
                                req
                                inv
                                stageName
                                curRuntime
                                activeState
                                capturedLines
                                capturedGate
                                outerCancelToken
                                depth
                                currentItem

                        curRuntime <- nextRuntime
                        nested.AddRange (itemRes.NestedReports)
                        timings.AddRange (itemRes.Timings)
                        outcome <- itemRes.Outcome
                        i <- i + 1

            return { NestedReports = List.ofSeq nested; Timings = List.ofSeq timings; Outcome = outcome }
        }

    and private executeItemsParallel
        (host: BuildHost)
        (req: StageRunRequest)
        (inv: InvocationRuntime)
        (stageName: string)
        (initialRuntime: StepRuntime)
        (activeState: ActiveStageState)
        (maxConcurrency: int)
        (items: ExecItem[])
        (capturedLines: ResizeArray<StdStream * string>)
        (capturedGate: obj)
        (outerCancelToken: CancellationToken)
        (depth: int)
        : Task<ItemResult> =
        task {
            if items.Length = 0 then
                return { NestedReports = []; Timings = []; Outcome = AttemptSucceeded }
            else
                let effectiveConc =
                    if maxConcurrency = 0 then
                        max 1 Environment.ProcessorCount
                    else
                        maxConcurrency

                let slotRuntimes = Array.zeroCreate<StepRuntime> items.Length
                let mutable scanRt = initialRuntime
                let mutable preSkipOutcome: AttemptOutcome voption = ValueNone

                for i = 0 to items.Length - 1 do
                    if preSkipOutcome.IsNone then
                        match items[i] with
                        | ExecDirective d ->
                            match applyScopedDirective scanRt d with
                            | ValueSome updated -> scanRt <- updated
                            | ValueNone ->
                                match d with
                                | ConditionDirective cond ->
                                    let struct (ok, reason) = evaluateConditionSpec cond scanRt

                                    if not ok then
                                        if activeState.FailIfSkipped then
                                            preSkipOutcome <-
                                                ValueSome (AttemptFailed [ FailureKind.Reported (formatFailIfSkippedMessage stageName reason) ])
                                        else
                                            preSkipOutcome <- ValueSome (AttemptSkipped reason)
                                | OutputModeDirective mode -> activeState.OutputMode <- mode
                                | ContinueOnFailureDirective -> activeState.ContinueOnFailure <- true
                                | FailIfSkippedDirective -> activeState.FailIfSkipped <- true
                                | OnFailureDirective h -> activeState.AddOnFailure (h)
                                | FinallyDirective td -> activeState.AddFinally (td)
                                | RetryDirective r -> activeState.RetryCount <- r
                                | TimeoutDirective b -> activeState.InstallTimeout (b)
                                | ParallelDirective _
                                | WorkDirDirective _
                                | EnvDirective _
                                | StepTimeoutDirective _
                                | AcceptExitDirective _ -> ()
                        | _ -> ()

                    slotRuntimes[i] <- scanRt

                match preSkipOutcome with
                | ValueSome early -> return { NestedReports = []; Timings = []; Outcome = early }
                | ValueNone ->
                    let stageToken = activeState.EffectiveToken
                    use sem = new SemaphoreSlim (effectiveConc, effectiveConc)
                    let results = Array.zeroCreate<ItemResult> items.Length
                    let parallelFlushGate = obj ()

                    let flushBufferedEvents (buffered: ResizeArray<ParallelBufferedEvent>) : unit =
                        if buffered.Count > 0 then
                            lock parallelFlushGate (fun () ->
                                for ev in buffered do
                                    match ev with
                                    | ParStageStart (stg, d, m) ->
                                        match req.OnStageStart with
                                        | ValueSome cb -> cb stg d m
                                        | ValueNone -> ()
                                    | ParStageComplete (rpt, d, m) ->
                                        match req.OnStageComplete with
                                        | ValueSome cb -> cb rpt d m
                                        | ValueNone -> ()
                                    | ParStageBypassed (rpt, d, m) ->
                                        match req.OnStageBypassed with
                                        | ValueSome cb -> cb rpt d m
                                        | ValueNone -> ()
                                    | ParStreamLine (stg, s, inPar, l) ->
                                        match req.OnStageStreamLine with
                                        | ValueSome cb -> cb stg s inPar l
                                        | ValueNone -> ()
                                    | ParCapturedFailureLine (stg, s, l) ->
                                        match req.OnCapturedFailureLine with
                                        | ValueSome cb -> cb stg s l
                                        | ValueNone -> ()
                                    | ParWriteLine l ->
                                        match req.OnWriteLine with
                                        | ValueSome cb -> cb l
                                        | ValueNone -> ())

                    let tasks =
                        Array.init items.Length (fun idx ->
                            match items[idx] with
                            | ExecDirective _ ->
                                results[idx] <- { NestedReports = []; Timings = []; Outcome = AttemptSucceeded }

                                Task.CompletedTask
                            | execItem ->
                                Task.Run<unit>(fun () ->
                                    task {
                                        let mutable acquired = false
                                        let branchGate = obj ()
                                        let branchEvents = ResizeArray<ParallelBufferedEvent>()

                                        let branchReq: StageRunRequest =
                                            { req with
                                                AllowPty = false, ValueNone
                                                InParallel = true
                                                OnStageStart =
                                                    match req.OnStageStart with
                                                    | ValueSome _ ->
                                                        ValueSome (fun stg d m ->
                                                            lock branchGate (fun () -> branchEvents.Add (ParStageStart (stg, d, m))))
                                                    | ValueNone -> ValueNone
                                                OnStageComplete =
                                                    match req.OnStageComplete with
                                                    | ValueSome _ ->
                                                        ValueSome (fun rpt d m ->
                                                            lock branchGate (fun () -> branchEvents.Add (ParStageComplete (rpt, d, m))))
                                                    | ValueNone -> ValueNone
                                                OnStageBypassed =
                                                    match req.OnStageBypassed with
                                                    | ValueSome _ ->
                                                        ValueSome (fun rpt d m ->
                                                            lock branchGate (fun () -> branchEvents.Add (ParStageBypassed (rpt, d, m))))
                                                    | ValueNone -> ValueNone
                                                OnStageStreamLine =
                                                    match req.OnStageStreamLine with
                                                    | ValueSome _ ->
                                                        ValueSome (fun stg s inPar l ->
                                                            lock branchGate (fun () -> branchEvents.Add (ParStreamLine (stg, s, inPar, l))))
                                                    | ValueNone -> ValueNone
                                                OnCapturedFailureLine =
                                                    match req.OnCapturedFailureLine with
                                                    | ValueSome _ ->
                                                        ValueSome (fun stg s l ->
                                                            lock branchGate (fun () -> branchEvents.Add (ParCapturedFailureLine (stg, s, l))))
                                                    | ValueNone -> ValueNone
                                                OnWriteLine =
                                                    match req.OnWriteLine with
                                                    | ValueSome _ ->
                                                        ValueSome (fun l -> lock branchGate (fun () -> branchEvents.Add (ParWriteLine l)))
                                                    | ValueNone -> ValueNone }

                                        try
                                            try
                                                do! sem.WaitAsync (stageToken)
                                                acquired <- true

                                                let branchRt = { slotRuntimes[idx] with AllowPty = false, ValueNone }

                                                let! _, itemRes =
                                                    executeSingleExecItem
                                                        host
                                                        branchReq
                                                        inv
                                                        stageName
                                                        branchRt
                                                        activeState
                                                        capturedLines
                                                        capturedGate
                                                        outerCancelToken
                                                        depth
                                                        execItem

                                                results[idx] <- itemRes
                                            with
                                            | :? ThreadInterruptedException as tie -> ExceptionDispatchInfo.Throw tie
                                            | :? Ranvier.Dag.CycleDetected as cd -> ExceptionDispatchInfo.Throw cd
                                            | :? OperationCanceledException when outerCancelToken.IsCancellationRequested ->
                                                results[idx] <- { NestedReports = []; Timings = []; Outcome = AttemptCancelled }
                                            | :? OperationCanceledException when activeState.IsStageTimedOut () ->
                                                let budget =
                                                    activeState.TimeoutBudget
                                                    |> ValueOption.defaultValue TimeSpan.Zero

                                                results[idx] <-
                                                    { NestedReports = []
                                                      Timings = []
                                                      Outcome = AttemptFailed [ FailureKind.TimedOut (stageName, budget) ] }
                                            | ex ->
                                                results[idx] <-
                                                    { NestedReports = []; Timings = []; Outcome = AttemptFailed [ FailureKind.ExceptionRaised ex ] }
                                        finally
                                            flushBufferedEvents branchEvents

                                            if acquired then
                                                sem.Release () |> ignore
                                    }))

                    do! Task.WhenAll (tasks)

                    let nested = ResizeArray<ScopeReport>()
                    let timings = ResizeArray<StageTiming>()
                    let failures = ResizeArray<FailureKind>()
                    let mutable anyCancelled = outerCancelToken.IsCancellationRequested
                    let mutable skippedReason: string voption voption = ValueNone

                    for i = 0 to results.Length - 1 do
                        let r = results[i]
                        nested.AddRange (r.NestedReports)
                        timings.AddRange (r.Timings)

                        match r.Outcome with
                        | AttemptSucceeded -> ()
                        | AttemptSkipped reason ->
                            if skippedReason.IsNone then
                                skippedReason <- ValueSome reason
                        | AttemptCancelled -> anyCancelled <- true
                        | AttemptFailed fs -> failures.AddRange (fs)

                    let aggOutcome =
                        if
                            anyCancelled
                            && outerCancelToken.IsCancellationRequested
                        then
                            AttemptCancelled
                        elif activeState.IsStageTimedOut () then
                            let budget =
                                activeState.TimeoutBudget
                                |> ValueOption.defaultValue TimeSpan.Zero

                            AttemptFailed (mergeStageTimeoutFailures stageName budget (List.ofSeq failures))
                        elif failures.Count > 0 then
                            AttemptFailed (List.ofSeq failures)
                        elif anyCancelled then
                            AttemptCancelled
                        else
                            match skippedReason with
                            | ValueSome r -> AttemptSkipped r
                            | ValueNone -> AttemptSucceeded

                    return { NestedReports = List.ofSeq nested; Timings = List.ofSeq timings; Outcome = aggOutcome }
        }

    and private finalizeStageExecution
        (host: BuildHost)
        (req: StageRunRequest)
        (inv: InvocationRuntime)
        (notifyFinish: ScopeReport -> StageOutputMode -> unit)
        (outerCancelToken: CancellationToken)
        (depth: int)
        (startTs: int64)
        (stage: Stage)
        (outputMode: StageOutputMode)
        (continueOnFailureFlag: bool)
        (onFailureHandlers: (FailureContext -> Proc<unit>) list)
        (finallyStages: PlainStage list)
        (executedAnyStep: bool)
        (initialStepRuntime: StepRuntime)
        (attemptOutcome: AttemptOutcome)
        (nestedReports: ScopeReport list)
        (childTimings: StageTiming list)
        (capturedLines: ResizeArray<StdStream * string>)
        : Task<ScopeReport * StageTiming list> =
        task {
            // Stop stage stopwatch BEFORE running onFailure and finally' per Spec §5.4
            let stageElapsed = host.TimeProvider.GetElapsedTime (startTs)

            let mutable resolvedOutcome =
                match attemptOutcome with
                | AttemptSucceeded -> Succeeded
                | AttemptSkipped reason -> Skipped reason
                | AttemptFailed _ -> Failed
                | AttemptCancelled -> Cancelled

            let allFailures = ResizeArray<FailureKind>()

            match attemptOutcome with
            | AttemptFailed fs -> allFailures.AddRange (fs)
            | _ -> ()

            // Dump captured lines when a captureOutput stage fails
            if
                resolvedOutcome = Failed
                && outputMode = CaptureOutput
                && capturedLines.Count > 0
            then
                match req.OnCapturedFailureLine with
                | ValueSome dumpCb ->
                    for stream, line in capturedLines do
                        dumpCb stage.Name stream line
                | ValueNone -> ()

            // Execute onFailure handlers only when Failed (never on Cancelled or Skipped)
            if
                resolvedOutcome = Failed
                && not (List.isEmpty onFailureHandlers)
                && not outerCancelToken.IsCancellationRequested
            then
                let primary =
                    if allFailures.Count > 0 then
                        allFailures[0]
                    else
                        FailureKind.Reported $"Stage '{stage.Name}' failed."

                let secondary =
                    if allFailures.Count > 1 then
                        [ for i = 1 to allFailures.Count - 1 do
                              allFailures[i] ]
                    else
                        []

                let failCtx = FailureContext (stage.Name, primary, secondary, ValueSome inv.Session)

                use graceCts = createTimedCts host.TimeProvider (TimeSpan.FromSeconds TeardownGraceSeconds)

                use linkedCts = CancellationTokenSource.CreateLinkedTokenSource (outerCancelToken, graceCts.Token)

                let handlerRt =
                    configureStageStepRuntime req stage.Name outputMode capturedLines (obj ()) initialStepRuntime linkedCts.Token

                for handler in onFailureHandlers do
                    if not outerCancelToken.IsCancellationRequested then
                        try
                            let procHandler = handler failCtx
                            let! hRes = Proc.execute handlerRt procHandler

                            match hRes with
                            | Ok () -> ()
                            | Error hFk -> allFailures.Add (hFk)
                        with
                        | :? ThreadInterruptedException as tie -> ExceptionDispatchInfo.Throw tie
                        | :? Ranvier.Dag.CycleDetected as cd -> ExceptionDispatchInfo.Throw cd
                        | :? OperationCanceledException when outerCancelToken.IsCancellationRequested -> resolvedOutcome <- Cancelled
                        | ex -> allFailures.Add (FailureKind.ExceptionRaised ex)

            // Execute finally' teardown stages when stage was entered (skipping only if stage dynamically skipped with 0 work?
            // Note: if finally' was registered on an entered stage that succeeded, failed, or cancelled, run finally' under 5s grace)
            let isDynamicSkip =
                match resolvedOutcome with
                | Skipped _ -> true
                | _ -> false

            let extraNested = ResizeArray<ScopeReport>(nestedReports)
            let extraTimings = ResizeArray<StageTiming>(childTimings)

            if
                (not isDynamicSkip || executedAnyStep)
                && not (List.isEmpty finallyStages)
            then
                use graceCts = createTimedCts host.TimeProvider (TimeSpan.FromSeconds TeardownGraceSeconds)

                let linkedOpt =
                    if outerCancelToken.IsCancellationRequested then
                        null
                    else
                        CancellationTokenSource.CreateLinkedTokenSource (outerCancelToken, graceCts.Token)

                let teardownToken = if isNull linkedOpt then graceCts.Token else linkedOpt.Token

                try
                    for tdStage in finallyStages do
                        let! tdReport, tdTimings =
                            executeStageCore host req inv initialStepRuntime outputMode teardownToken (depth + 1) (tdStage :> Stage)

                        extraNested.Add (tdReport)
                        extraTimings.AddRange (tdTimings)

                        if tdReport.Outcome = Failed && tdReport.Propagates then
                            for fk in tdReport.Failures do
                                allFailures.Add (fk)

                            if resolvedOutcome = Succeeded then
                                resolvedOutcome <- Failed
                finally
                    if not (isNull linkedOpt) then
                        linkedOpt.Dispose ()

            // Persist disk-cache stamp on Succeeded
            if resolvedOutcome = Succeeded then
                match stage.DiskCache with
                | ValueSome diskCache when not outerCancelToken.IsCancellationRequested ->
                    do! diskCache.RecordSuccessAsync (inv, initialStepRuntime.WorkDir, stage.Symbols, stage.Producers, outerCancelToken)
                | _ -> ()

            host.SetStageStatus (stage.Name, ValueSome resolvedOutcome)

            let finalReport: ScopeReport =
                { Name = stage.Name
                  Outcome = resolvedOutcome
                  Propagates = not continueOnFailureFlag
                  Elapsed = stageElapsed
                  Failures =
                    if resolvedOutcome = Failed then
                        List.ofSeq allFailures
                    else
                        []
                  Nested = List.ofSeq extraNested }

            let selfTiming: StageTiming = { Name = stage.Name; Depth = depth; Elapsed = stageElapsed; Outcome = resolvedOutcome }

            notifyFinish finalReport outputMode
            return finalReport, selfTiming :: List.ofSeq extraTimings
        }

    let runWithParseResult
        (host: BuildHost)
        (req: StageRunRequest)
        (allSymbols: RegisteredSymbol list)
        (parseResult: ParseResult)
        (redactor: Redactor)
        : Task<StageRunSummary> =
        if isNull (box host) then
            raise (ArgumentNullException (nameof host))

        if isNull (box parseResult) then
            raise (ArgumentNullException (nameof parseResult))

        if isNull (box redactor) then
            raise (ArgumentNullException (nameof redactor))

        let invCts = CancellationTokenSource.CreateLinkedTokenSource (req.CancellationToken)

        let completionTcs = TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

        let hostRegistration = host.RegisterInvocation (invCts, completionTcs.Task)

        task {
            let totalStartTs = host.TimeProvider.GetTimestamp ()
            let annotations = ResizeArray<Annotation>()
            let annotationsGate = obj ()
            let mutable invOpt: InvocationRuntime voption = ValueNone
            let mutable summaryResult: StageRunSummary = Unchecked.defaultof<_>
            let mutable caughtEdi: ExceptionDispatchInfo voption = ValueNone

            try
                try
                    host.ResetStageStatuses ()

                    let rootWorkDir =
                        match req.WorkDir with
                        | ValueSome wd when not (String.IsNullOrWhiteSpace wd) -> Path.GetFullPath wd
                        | _ -> Directory.GetCurrentDirectory ()

                    let recordAnnotation (ann: Annotation) =
                        lock annotationsGate (fun () -> annotations.Add (ann))

                        match req.OnAnnotation with
                        | ValueSome cb -> cb ann
                        | ValueNone -> ()

                    let rootStepRuntime: StepRuntime =
                        { WorkDir = rootWorkDir
                          BaseEnv = req.BaseEnv
                          InheritedEnv = Map.empty
                          AcceptExitCodes = [ 0 ]
                          StepTimeout = ValueNone
                          TimeProvider = host.TimeProvider
                          AllowPty = req.AllowPty
                          OnStreamChunk = ValueNone
                          OnStreamLine = req.OnStreamLine
                          WriteLine =
                            match req.OnWriteLine with
                            | ValueSome wl -> wl
                            | ValueNone -> ignore
                          Annotate = recordAnnotation
                          Redactor = redactor
                          CancellationToken = invCts.Token }

                    let rootProducers = ProduceGraphHelpers.unionProducers (req.Stages |> List.map _.Producers)

                    let resolvedCacheDir =
                        match req.EffectiveCacheDir with
                        | Some dir when not (String.IsNullOrWhiteSpace dir) -> Some (Path.GetFullPath dir)
                        | _ -> host.CacheDir

                    let cacheStoreOpt =
                        resolvedCacheDir
                        |> Option.map host.GetOrCreateCacheStore

                    let _snapshot, _session, inv =
                        InvocationRuntimeRegistry.buildSession
                            host.DagEngine
                            allSymbols
                            rootProducers
                            parseResult
                            redactor
                            rootStepRuntime
                            resolvedCacheDir
                            cacheStoreOpt
                            req.BypassDiskCache
                            invCts.Token

                    invOpt <- ValueSome inv

                    let reports = ResizeArray<ScopeReport>()
                    let timings = ResizeArray<StageTiming>()
                    let mutable halted = false
                    let mutable overallCancelled = false
                    let mutable overallFailed = false
                    let stageArr = List.toArray req.Stages
                    let mutable idx = 0

                    while idx < stageArr.Length && not halted do
                        if invCts.Token.IsCancellationRequested then
                            overallCancelled <- true
                            halted <- true
                        else
                            let! rpt, stgTimings = executeStageCore host req inv rootStepRuntime InheritedOutput invCts.Token 0 stageArr[idx]

                            reports.Add (rpt)
                            timings.AddRange (stgTimings)

                            match rpt.Outcome with
                            | Cancelled ->
                                overallCancelled <- true
                                halted <- true
                            | Failed when rpt.Propagates ->
                                overallFailed <- true
                                halted <- true
                            | _ -> idx <- idx + 1

                    if invCts.Token.IsCancellationRequested then
                        overallCancelled <- true

                    let finalReports = List.ofSeq reports

                    let overallOutcome =
                        if overallCancelled then
                            Cancelled
                        elif overallFailed then
                            Failed
                        elif finalReports.IsEmpty then
                            Succeeded
                        elif
                            finalReports
                            |> List.forall (fun r ->
                                match r.Outcome with
                                | Skipped _ -> true
                                | _ -> false)
                        then
                            finalReports.Head.Outcome
                        else
                            let nonSkipped =
                                finalReports
                                |> List.filter (fun r ->
                                    match r.Outcome with
                                    | Skipped _ -> false
                                    | _ -> true)

                            let allCached =
                                not nonSkipped.IsEmpty
                                && (nonSkipped
                                    |> List.forall (fun r ->
                                        match r.Outcome with
                                        | Cached _ -> true
                                        | _ -> false))

                            if allCached then nonSkipped.Head.Outcome else Succeeded

                    let totalElapsed = host.TimeProvider.GetElapsedTime (totalStartTs)

                    summaryResult <-
                        { Outcome = overallOutcome
                          Elapsed = totalElapsed
                          Reports = finalReports
                          Timings = List.ofSeq timings
                          Annotations = lock annotationsGate (fun () -> List.ofSeq annotations)
                          Redactor = redactor }
                with ex ->
                    caughtEdi <- ValueSome (ExceptionDispatchInfo.Capture ex)

                // Cancel invocation token and await all in-flight Produce / Session.Run tasks
                // BEFORE completing completionTcs or disposing invCts!
                try
                    invCts.Cancel ()
                with :? ObjectDisposedException ->
                    ()

                match invOpt with
                | ValueSome activeInv -> do! activeInv.AwaitTrackedTasksAsync ()
                | ValueNone -> ()
            finally
                hostRegistration.Dispose ()
                completionTcs.TrySetResult (()) |> ignore
                invCts.Dispose ()

            match caughtEdi with
            | ValueSome edi ->
                edi.Throw ()
                return Unchecked.defaultof<_>
            | ValueNone -> return summaryResult
        }

    let parseStagesArgs (stages: Stage list) (args: seq<string>) : RegisteredSymbol list * ParseResult =
        let symbols = Input.unionSymbols (stages |> List.map _.Symbols)
        let rootCmd = RootCommand ("ranvier-stage-runner")

        for sym in symbols do
            match sym.Symbol with
            | :? Option as opt -> rootCmd.Options.Add (opt)
            | :? Argument as arg -> rootCmd.Arguments.Add (arg)
            | _ -> ()

        let argArray = Seq.toArray args
        let pr = rootCmd.Parse (argArray)

        if pr.Errors.Count > 0 then
            let msgs = [ for e in pr.Errors -> e.Message ]
            let joined = String.Join ("; ", msgs)
            raise (ArgumentException ($"CLI parse error: {joined}", nameof args))

        symbols, pr

    let run (host: BuildHost) (req: StageRunRequest) : Task<StageRunSummary> =
        if isNull (box host) then
            raise (ArgumentNullException (nameof host))

        let symbols, pr = parseStagesArgs req.Stages req.Args
        let redactor = Redactor ()
        runWithParseResult host req symbols pr redactor

    let runSync (host: BuildHost) (args: seq<string>) (stages: Stage list) : StageRunSummary =
        let req = { defaultRequest stages with Args = args }

        (run host req).GetAwaiter().GetResult()
