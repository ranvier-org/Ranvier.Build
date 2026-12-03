namespace Ranvier.Build

open System
open System.Collections.Generic
open System.CommandLine
open System.CommandLine.Invocation
open System.Diagnostics
open System.IO
open System.Runtime.CompilerServices
open System.Runtime.ExceptionServices
open System.Text
open System.Threading
open System.Threading.Tasks
open Ranvier.Build.Wire
open Ranvier.Terminal

/// Execution context passed to <c>ActionCommand</c> handlers.
[<NoEquality; NoComparison>]
type CommandContext =
    {
        /// Target standard output writer for this command invocation (never mutating <c>Console.Out</c>).
        Out: TextWriter
        /// Target standard error writer for this command invocation.
        Err: TextWriter
        /// Effective absolute working directory inherited by this command.
        WorkDir: string
        /// Effective read-only environment dictionary inherited by this command.
        Env: IReadOnlyDictionary<string, string>
        /// Cancellation token linked to caller cancellation, host disposal, and any command-level timeout.
        CancellationToken: CancellationToken
    }

/// Completed execution result returned by <c>CliApp.Invoke</c>.
[<NoEquality; NoComparison>]
type RunResult =
    {
        /// Process exit status code (<c>0</c> = success, <c>1</c> = failure, <c>2</c> = usage error, <c>130</c> = cancelled, or custom action code).
        ExitCode: int
        /// Overall invocation outcome.
        Outcome: StageOutcome
        /// Total wall-clock elapsed time measured via <c>BuildHost.TimeProvider</c>.
        Elapsed: TimeSpan
        /// Hierarchical per-stage reports when executing a <c>StageCommand</c>, or <c>[]</c> otherwise.
        Reports: ScopeReport list
        /// Flattened stage timing entries when executing a <c>StageCommand</c>, or <c>[]</c> otherwise.
        Timings: StageTiming list
    }

/// Marker token bound with <c>let! ctx = Command.context</c> inside an <c>ActionCommand</c> body.
[<Sealed>]
type CommandContextReader internal () =
    static let instance = CommandContextReader ()
    static member internal Instance = instance

type internal ICliAppBackend =
    abstract RootCommand: RootCommand
    abstract EffectiveWorkDir: string
    abstract EffectiveCacheDir: string option
    abstract EffectiveEnv: IReadOnlyDictionary<string, string>
    abstract BuildSchema: (string -> string option) option -> SchemaDoc
    abstract Explain: string seq * BuildHost option * (string -> string option) option -> Result<ExplainDoc, int * string>
    abstract Invoke:
        string seq *
        BuildHost option *
        TextWriter option *
        TextWriter option *
        (string -> string option) option *
        CancellationToken option *
        IRunObserver option *
        bool option ->
            RunResult

/// Ambient invocation details passed to <see cref="M:Ranvier.Build.ICliExtension.TryIntercept"/> before local command execution.
[<NoEquality; NoComparison>]
type CliInvocationRequest =
    {
        /// Target <see cref="T:Ranvier.Build.CliApp"/> receiving the invocation.
        App: CliApp
        /// Matched subcommand path segments below the root CLI (for example <c>[ "dev"; "local" ]</c>, or <c>[]</c> at the root).
        MatchedCommandPath: string list
        /// Raw CLI argument tokens passed to <c>CliApp.Invoke</c>.
        Args: string[]
        /// Effective absolute working directory resolved for the matched command.
        EffectiveWorkDir: string
        /// Effective persistent cache directory resolved for the matched command, if configured or enabled.
        EffectiveCacheDir: string option
        /// Optional per-invocation environment variable reader supplied to <c>CliApp.Invoke</c>.
        EnvReader: (string -> string option) option
        /// Optional standard output writer override supplied to <c>CliApp.Invoke</c>.
        Output: TextWriter option
        /// Optional standard error writer override supplied to <c>CliApp.Invoke</c>.
        Error: TextWriter option
        /// Outer cancellation token supplied to <c>CliApp.Invoke</c>.
        CancellationToken: CancellationToken
    }

/// Pluggable root CLI extension mounting subcommands and optionally intercepting external command invocations.
and ICliExtension =
    /// Stable identifier used to deduplicate multiple registrations of the same extension (last registration wins).
    abstract Id: string
    /// Materializes extension-owned subcommands during <see cref="T:Ranvier.Build.CliApp"/> construction, receiving a thunk to access the initialized <see cref="T:Ranvier.Build.CliApp"/>.
    abstract CreateCommands: getApp: (unit -> CliApp) -> Command list
    /// Inspects a normal CLI invocation and returns <c>ValueSome result</c> to short-circuit local execution, or <c>ValueNone</c> to continue locally.
    abstract TryIntercept: request: CliInvocationRequest -> RunResult voption

/// Compiled CLI application wrapping a <c>System.CommandLine.RootCommand</c> and side-effect-isolated <c>Invoke</c> runner.
and [<Sealed; NoEquality; NoComparison>] CliApp internal (initBackend: CliApp -> (ICliAppBackend -> unit) -> unit) as this =
    let mutable backend: ICliAppBackend = Unchecked.defaultof<_>
    do initBackend this (fun b -> backend <- b)

    /// Underlying <c>System.CommandLine.RootCommand</c> tree with all consumer, extension, and built-in options registered.
    member _.RootCommand: RootCommand = backend.RootCommand

    /// Effective absolute working directory configured on this CLI (defaulting to the current directory at construction time).
    member _.EffectiveWorkDir: string = backend.EffectiveWorkDir

    /// Effective persistent cache directory configured or implied on this CLI, if any.
    member _.EffectiveCacheDir: string option = backend.EffectiveCacheDir

    /// Effective read-only environment dictionary inherited at the root of this CLI.
    member _.EffectiveEnv: IReadOnlyDictionary<string, string> = backend.EffectiveEnv

    /// Builds the root <see cref="T:Ranvier.Build.Wire.SchemaDoc"/> for this CLI without round-tripping through JSON text.
    member _.BuildSchema(?envReader: string -> string option) : SchemaDoc =
        backend.BuildSchema envReader

    /// Evaluates the side-effect-free <see cref="T:Ranvier.Build.Wire.ExplainDoc"/> for the given arguments without spawning child processes, returning <c>Error (2, message)</c> on CLI parse or cycle errors.
    member _.Explain(args: string seq, ?host: BuildHost, ?envReader: string -> string option) : Result<ExplainDoc, int * string> =
        backend.Explain (args, host, envReader)

    /// Parses the CLI arguments and executes the matched command without mutating <c>Console.Out</c>, <c>Environment.CurrentDirectory</c>, or process environment variables.
    member _.Invoke
        (
            args: string seq,
            ?host: BuildHost,
            ?output: TextWriter,
            ?error: TextWriter,
            ?envReader: string -> string option,
            ?cancellationToken: CancellationToken,
            ?observer: IRunObserver,
            ?bypassExtensions: bool
        ) : RunResult =
        backend.Invoke (args, host, output, error, envReader, cancellationToken, observer, bypassExtensions)

/// Configuration directive yielded inside <c>command "name" { ... }</c> or <c>cli { ... }</c>.
and [<NoEquality; NoComparison>] CommandDirective =
    internal
    | DescriptionDirective of text: string
    | AliasDirective of alias: string
    | AliasesDirective of aliases: string list
    | HiddenDirective
    | CliNameDirective of name: string
    | CacheDirDirective of path: string
    | ReserveSymbolsDirective of symbols: RegisteredSymbol list
    | ExtensionDirective of ext: ICliExtension

and [<NoEquality; NoComparison>] internal CommandMeta =
    { CliName: string voption
      Description: string option
      Aliases: string list
      Hidden: bool
      CacheDir: string voption
      WorkDir: string voption
      Env: Map<string, string option>
      Timeout: TimeSpan voption
      StepTimeout: TimeSpan voption
      AcceptExitCodes: int list voption
      Quiet: bool voption
      ReservedSymbols: RegisteredSymbol list
      Extensions: ICliExtension list }

    static member Empty: CommandMeta =
        { CliName = ValueNone
          Description = None
          Aliases = []
          Hidden = false
          CacheDir = ValueNone
          WorkDir = ValueNone
          Env = Map.empty
          Timeout = ValueNone
          StepTimeout = ValueNone
          AcceptExitCodes = ValueNone
          Quiet = ValueNone
          ReservedSymbols = []
          Extensions = [] }

and [<NoEquality; NoComparison>] internal ActionStreamSinks = { Output: TextWriter; Error: TextWriter; Redactor: Redactor }

and [<NoEquality; NoComparison>] internal ActionPlan =
    { Symbols: RegisteredSymbol list
      StaticCommands: ParseResult -> Redactor -> Cmd list * bool
      Execute: ParseResult -> Redactor -> ActionStreamSinks -> CommandContext -> StepRuntime -> Task<Result<int, FailureKind>> }

and [<NoEquality; NoComparison>] internal CommandPayload =
    | GroupPayload of subcommands: Command list
    | ActionPayload of plan: ActionPlan
    | StagesPayload of stages: Stage list

/// Immutable CLI command specification classified statically as <c>Group</c>, <c>Action</c>, or <c>Stages</c>.
and [<Sealed; NoEquality; NoComparison>] Command internal (name: string, meta: CommandMeta, payload: CommandPayload) =
    do
        if isNull name then
            raise (ArgumentNullException (nameof name))

        if String.IsNullOrWhiteSpace name then
            raise (ArgumentException ("Command name must not be empty or whitespace.", nameof name))

    let kind =
        match payload with
        | GroupPayload _ -> CommandKind.Group
        | ActionPayload _ -> CommandKind.Action
        | StagesPayload _ -> CommandKind.Stages

    let hasDiskCache =
        match payload with
        | GroupPayload subs -> subs |> List.exists _.HasDiskCache
        | ActionPayload _ -> false
        | StagesPayload stages -> stages |> List.exists _.HasDiskCache

    let consumerSymbols =
        match payload with
        | GroupPayload _ -> meta.ReservedSymbols
        | ActionPayload plan -> Input.unionSymbols [ meta.ReservedSymbols; plan.Symbols ]
        | StagesPayload stages ->
            Input.unionSymbols (
                meta.ReservedSymbols
                :: (stages |> List.map _.Symbols)
            )

    /// Primary command name.
    member _.Name: string = name

    /// Optional human-readable command description.
    member _.Description: string option = meta.Description

    /// Additional aliases registered for this command.
    member _.Aliases: string list = meta.Aliases

    /// Static execution classification (<c>Group</c>, <c>Action</c>, or <c>Stages</c>).
    member _.Kind: CommandKind = kind

    /// <c>true</c> when hidden from standard <c>--help</c> output.
    member _.Hidden: bool = meta.Hidden

    /// <c>true</c> when any stage or producer in this command subtree uses persistent disk caching.
    member _.HasDiskCache: bool = hasDiskCache

    /// Direct child subcommands when <c>Kind</c> is <c>Group</c>, or <c>[]</c> otherwise.
    member _.Subcommands: Command list =
        match payload with
        | GroupPayload subs -> subs
        | _ -> []

    /// Declared top-level stages when <c>Kind</c> is <c>Stages</c>, or <c>[]</c> otherwise.
    member _.Stages: Stage list =
        match payload with
        | StagesPayload stgs -> stgs
        | _ -> []

    member internal _.Meta: CommandMeta = meta
    member internal _.Payload: CommandPayload = payload
    member internal _.ConsumerSymbols: RegisteredSymbol list = consumerSymbols

/// Auto-opened command and CLI configuration directives.
[<AutoOpen>]
module CommandDirectives =
    /// Sets the human-readable help and schema description of the enclosing command or CLI.
    let description (text: string) : CommandDirective =
        if isNull text then
            raise (ArgumentNullException (nameof text))

        DescriptionDirective text

    /// Attaches a command alias (for example <c>"tests"</c>) to the enclosing command.
    let alias (name: string) : CommandDirective =
        if isNull name then
            raise (ArgumentNullException (nameof name))

        if String.IsNullOrWhiteSpace name then
            raise (ArgumentException ("Command alias must not be empty or whitespace.", nameof name))

        AliasDirective name

    /// Attaches multiple command aliases to the enclosing command.
    let aliases (names: seq<string>) : CommandDirective =
        if isNull (box names) then
            raise (ArgumentNullException (nameof names))

        let acc = ResizeArray<string>()

        for n in names do
            if isNull n || String.IsNullOrWhiteSpace n then
                raise (ArgumentException ("Command aliases cannot contain null or whitespace entries.", nameof names))

            acc.Add (n)

        AliasesDirective (List.ofSeq acc)

    /// Marks the enclosing command hidden from standard <c>--help</c> listings.
    let hidden: CommandDirective = HiddenDirective

    /// Overrides the root CLI display name in <c>--schema</c> and <c>--explain</c>.
    let cliName (name: string) : CommandDirective =
        if isNull name then
            raise (ArgumentNullException (nameof name))

        if String.IsNullOrWhiteSpace name then
            raise (ArgumentException ("CLI name must not be empty or whitespace.", nameof name))

        CliNameDirective name

    /// Configures the default persistent disk-cache directory for ephemeral <c>BuildHost</c> runs.
    let cacheDir (path: string) : CommandDirective =
        if isNull path then
            raise (ArgumentNullException (nameof path))

        if String.IsNullOrWhiteSpace path then
            raise (ArgumentException ("Cache directory path must not be empty or whitespace.", nameof path))

        CacheDirDirective path

    /// Explicitly registers all leaf CLI symbols of <c>input</c> on the enclosing command.
    let reserve (input: #Input<'T>) : CommandDirective =
        if isNull (box input) then
            raise (ArgumentNullException (nameof input))

        ReserveSymbolsDirective ((input :> Input<'T>).Symbols)

    /// Registers a pluggable <see cref="T:Ranvier.Build.ICliExtension"/> on the root CLI, deduplicating duplicate <c>Id</c>s with last-wins semantics.
    let extension (ext: ICliExtension) : CommandDirective =
        if isNull (box ext) then
            raise (ArgumentNullException (nameof ext))

        if isNull ext.Id || String.IsNullOrWhiteSpace ext.Id then
            raise (ArgumentException ("CLI extension Id must not be null or whitespace.", nameof ext))

        ExtensionDirective ext

module internal CommandMeta =
    let mergeExtensions (left: ICliExtension list) (right: ICliExtension list) : ICliExtension list =
        if left.IsEmpty && right.IsEmpty then
            []
        else
            let combined = left @ right
            let arr = List.toArray combined
            let seen = HashSet<string>(StringComparer.Ordinal)
            let rev = ResizeArray<ICliExtension>(arr.Length)

            for i = arr.Length - 1 downto 0 do
                let ext = arr[i]

                if seen.Add (ext.Id) then
                    rev.Add (ext)

            rev.Reverse ()
            List.ofSeq rev

    let applyCommandDirective (meta: CommandMeta) (d: CommandDirective) : CommandMeta =
        match d with
        | DescriptionDirective text ->
            let normalized = if String.IsNullOrWhiteSpace text then None else Some text
            { meta with Description = normalized }
        | AliasDirective a ->
            if List.contains a meta.Aliases then
                meta
            else
                { meta with Aliases = meta.Aliases @ [ a ] }
        | AliasesDirective xs ->
            let merged = ResizeArray<string>(meta.Aliases)

            for x in xs do
                if not (merged.Contains x) then
                    merged.Add (x)

            { meta with Aliases = List.ofSeq merged }
        | HiddenDirective -> { meta with Hidden = true }
        | CliNameDirective n -> { meta with CliName = ValueSome n }
        | CacheDirDirective p -> { meta with CacheDir = ValueSome p }
        | ReserveSymbolsDirective syms -> { meta with ReservedSymbols = Input.unionSymbols [ meta.ReservedSymbols; syms ] }
        | ExtensionDirective ext -> { meta with Extensions = mergeExtensions meta.Extensions [ ext ] }

    let applyStageDirective (meta: CommandMeta) (d: StageDirective) : CommandMeta =
        match d with
        | WorkDirDirective path ->
            let nextWd =
                match meta.WorkDir with
                | ValueNone -> ValueSome path
                | ValueSome prev ->
                    if Path.IsPathRooted path then
                        ValueSome path
                    else
                        ValueSome (Path.Combine (prev, path))

            { meta with WorkDir = nextWd }
        | EnvDirective (k, vOpt) -> { meta with Env = Map.add k vOpt meta.Env }
        | TimeoutDirective budget -> { meta with Timeout = ValueSome budget }
        | StepTimeoutDirective budget -> { meta with StepTimeout = ValueSome budget }
        | AcceptExitDirective codes -> { meta with AcceptExitCodes = ValueSome codes }
        | OutputModeDirective QuietOutput
        | OutputModeDirective SilentOutput -> { meta with Quiet = ValueSome true }
        | OutputModeDirective VerboseOutput -> { meta with Quiet = ValueSome false }
        | _ -> meta

    let merge (left: CommandMeta) (right: CommandMeta) : CommandMeta =
        let mergedAliases = ResizeArray<string>(left.Aliases)

        for a in right.Aliases do
            if not (mergedAliases.Contains a) then
                mergedAliases.Add (a)

        let mergedEnv =
            right.Env
            |> Map.fold (fun acc k v -> Map.add k v acc) left.Env

        let mergedWorkDir =
            match left.WorkDir, right.WorkDir with
            | _, ValueNone -> left.WorkDir
            | ValueNone, ValueSome r -> ValueSome r
            | ValueSome l, ValueSome r ->
                if Path.IsPathRooted r then
                    ValueSome r
                else
                    ValueSome (Path.Combine (l, r))

        { CliName = if right.CliName.IsSome then right.CliName else left.CliName
          Description =
            if right.Description.IsSome then
                right.Description
            else
                left.Description
          Aliases = List.ofSeq mergedAliases
          Hidden = left.Hidden || right.Hidden
          CacheDir =
            if right.CacheDir.IsSome then
                right.CacheDir
            else
                left.CacheDir
          WorkDir = mergedWorkDir
          Env = mergedEnv
          Timeout = if right.Timeout.IsSome then right.Timeout else left.Timeout
          StepTimeout =
            if right.StepTimeout.IsSome then
                right.StepTimeout
            else
                left.StepTimeout
          AcceptExitCodes =
            if right.AcceptExitCodes.IsSome then
                right.AcceptExitCodes
            else
                left.AcceptExitCodes
          Quiet = if right.Quiet.IsSome then right.Quiet else left.Quiet
          ReservedSymbols = Input.unionSymbols [ left.ReservedSymbols; right.ReservedSymbols ]
          Extensions = mergeExtensions left.Extensions right.Extensions }

    let mergeCommandScopedOnly (left: CommandMeta) (right: CommandMeta) : CommandMeta =
        let mergedAliases = ResizeArray<string>(left.Aliases)

        for a in right.Aliases do
            if not (mergedAliases.Contains a) then
                mergedAliases.Add (a)

        { left with
            CliName = if right.CliName.IsSome then right.CliName else left.CliName
            Description =
                if right.Description.IsSome then
                    right.Description
                else
                    left.Description
            Aliases = List.ofSeq mergedAliases
            Hidden = left.Hidden || right.Hidden
            CacheDir =
                if right.CacheDir.IsSome then
                    right.CacheDir
                else
                    left.CacheDir
            Timeout = if right.Timeout.IsSome then right.Timeout else left.Timeout
            ReservedSymbols = Input.unionSymbols [ left.ReservedSymbols; right.ReservedSymbols ]
            Extensions = mergeExtensions left.Extensions right.Extensions }

[<Struct; NoEquality; NoComparison>]
type internal StepScopeDelta =
    { WorkDir: string voption
      Env: Map<string, string option>
      StepTimeout: TimeSpan voption
      AcceptExitCodes: int list voption
      Quiet: bool voption }

    static member Empty: StepScopeDelta =
        { WorkDir = ValueNone; Env = Map.empty; StepTimeout = ValueNone; AcceptExitCodes = ValueNone; Quiet = ValueNone }

module internal StepScopeDelta =
    let isEmpty (d: StepScopeDelta) : bool =
        d.WorkDir.IsNone
        && Map.isEmpty d.Env
        && d.StepTimeout.IsNone
        && d.AcceptExitCodes.IsNone
        && d.Quiet.IsNone

    let ofMeta (meta: CommandMeta) : StepScopeDelta =
        { WorkDir = meta.WorkDir
          Env = meta.Env
          StepTimeout = meta.StepTimeout
          AcceptExitCodes = meta.AcceptExitCodes
          Quiet = meta.Quiet }

    let merge (left: StepScopeDelta) (right: StepScopeDelta) : StepScopeDelta =
        let mergedEnv =
            right.Env
            |> Map.fold (fun acc k v -> Map.add k v acc) left.Env

        let mergedWorkDir =
            match left.WorkDir, right.WorkDir with
            | _, ValueNone -> left.WorkDir
            | ValueNone, ValueSome r -> ValueSome r
            | ValueSome l, ValueSome r ->
                if Path.IsPathRooted r then
                    ValueSome r
                else
                    ValueSome (Path.Combine (l, r))

        { WorkDir = mergedWorkDir
          Env = mergedEnv
          StepTimeout =
            if right.StepTimeout.IsSome then
                right.StepTimeout
            else
                left.StepTimeout
          AcceptExitCodes =
            if right.AcceptExitCodes.IsSome then
                right.AcceptExitCodes
            else
                left.AcceptExitCodes
          Quiet = if right.Quiet.IsSome then right.Quiet else left.Quiet }

/// Header-only step carrier for <c>command</c> and <c>cli</c> computation expressions.
[<Struct; NoEquality; NoComparison>]
type CommandHeader = internal { Meta: CommandMeta }

/// Group-command step carrier mounting child <c>Command</c> subcommands.
[<Struct; NoEquality; NoComparison>]
type GroupCommandBody = internal { Meta: CommandMeta; BuildSubs: unit -> Command list }

/// Build-pipeline step carrier mounting <c>Stage</c> workflows.
[<Struct; NoEquality; NoComparison>]
type StageCommandBody = internal { Meta: CommandMeta; BuildStages: unit -> Stage list }

/// Unbound runtime action step carrier inside an <c>ActionCommand</c>.
[<Struct; NoEquality; NoComparison>]
type ActionStep =
    internal
        { LeadingMeta: CommandMeta
          PostExecDelta: StepScopeDelta
          HasExecutable: bool
          StaticCommands: unit -> Cmd list * bool
          RunAfterLeading: ActionStreamSinks -> CommandContext -> StepRuntime -> Task<Result<int, FailureKind>> }

/// CLI-input-bound step carrier for an <c>ActionCommand</c>.
[<Struct; NoEquality; NoComparison>]
type ActionCommandBody = internal { Meta: CommandMeta; Symbols: RegisteredSymbol list; Expand: ParseResult -> Redactor -> ActionStep }

module private ActionStepHelpers =
    let applyDelta (sinks: ActionStreamSinks) (delta: StepScopeDelta) (ctx: CommandContext) (rt: StepRuntime) : CommandContext * StepRuntime =
        if StepScopeDelta.isEmpty delta then
            ctx, rt
        else
            let wd =
                match delta.WorkDir with
                | ValueNone -> rt.WorkDir
                | ValueSome p -> StepRuntime.resolveWorkDir rt.WorkDir (ValueSome p)

            let env =
                delta.Env
                |> Map.fold (fun acc k v -> Map.add k v acc) rt.InheritedEnv

            let stepTo =
                if delta.StepTimeout.IsSome then
                    delta.StepTimeout
                else
                    rt.StepTimeout

            let codes =
                match delta.AcceptExitCodes with
                | ValueSome cs -> cs
                | ValueNone -> rt.AcceptExitCodes

            let onStreamLine, writeLine =
                match delta.Quiet with
                | ValueNone -> rt.OnStreamLine, rt.WriteLine
                | ValueSome true -> ValueNone, ignore
                | ValueSome false ->
                    ValueSome (fun stream line ->
                        match stream with
                        | Out -> sinks.Output.WriteLine (sinks.Redactor.Mask line)
                        | Err -> sinks.Error.WriteLine (sinks.Redactor.Mask line)),
                    (fun line -> sinks.Output.WriteLine (sinks.Redactor.Mask line))

            let nextRt =
                { rt with
                    WorkDir = wd
                    InheritedEnv = env
                    StepTimeout = stepTo
                    AcceptExitCodes = codes
                    OnStreamLine = onStreamLine
                    WriteLine = writeLine }

            let nextEnv =
                if Map.isEmpty delta.Env then
                    ctx.Env
                else
                    StepRuntime.buildContextEnv nextRt

            let nextCtx = { ctx with WorkDir = nextRt.WorkDir; Env = nextEnv }

            nextCtx, nextRt

    let runFull (sinks: ActionStreamSinks) (step: ActionStep) (ctx: CommandContext) (rt: StepRuntime) : Task<Result<int, FailureKind>> =
        let nextCtx, nextRt = applyDelta sinks (StepScopeDelta.ofMeta step.LeadingMeta) ctx rt

        step.RunAfterLeading sinks nextCtx nextRt

    let zeroStep () : ActionStep =
        { LeadingMeta = CommandMeta.Empty
          PostExecDelta = StepScopeDelta.Empty
          HasExecutable = false
          StaticCommands = fun () -> [], false
          RunAfterLeading = fun _ _ _ -> Task.FromResult (Ok 0) }

    let pureCode (code: int) : ActionStep =
        { LeadingMeta = CommandMeta.Empty
          PostExecDelta = StepScopeDelta.Empty
          HasExecutable = true
          StaticCommands = fun () -> [], false
          RunAfterLeading = fun _ _ _ -> Task.FromResult (Ok code) }

    let pureResult (res: Result<unit, string>) : ActionStep =
        { LeadingMeta = CommandMeta.Empty
          PostExecDelta = StepScopeDelta.Empty
          HasExecutable = true
          StaticCommands = fun () -> [], false
          RunAfterLeading =
            fun _ _ _ ->
                match res with
                | Ok () -> Task.FromResult (Ok 0)
                | Error msg -> Task.FromResult (Error (FailureKind.Reported (if isNull msg then "" else msg))) }

    let ofProc (step: Proc<'A>) (projectOk: 'A -> Result<int, FailureKind>) : ActionStep =
        { LeadingMeta = CommandMeta.Empty
          PostExecDelta = StepScopeDelta.Empty
          HasExecutable = true
          StaticCommands = fun () -> Proc.staticCommands step
          RunAfterLeading =
            fun _ _ rt ->
                task {
                    let! res = Proc.execute rt step

                    match res with
                    | Ok v -> return projectOk v
                    | Error fk -> return Error fk
                } }

    let ofSyncHandler (run: CommandContext -> Result<int, FailureKind>) : ActionStep =
        { LeadingMeta = CommandMeta.Empty
          PostExecDelta = StepScopeDelta.Empty
          HasExecutable = true
          StaticCommands = fun () -> [], true
          RunAfterLeading =
            fun _ ctx _ ->
                try
                    ctx.CancellationToken.ThrowIfCancellationRequested ()
                    Task.FromResult (run ctx)
                with
                | :? ThreadInterruptedException as tie ->
                    ExceptionDispatchInfo.Throw tie
                    Task.FromResult (Ok 130)
                | :? OperationCanceledException when ctx.CancellationToken.IsCancellationRequested ->
                    Task.FromCanceled<Result<int, FailureKind>>(ctx.CancellationToken)
                | ex -> Task.FromResult (Error (FailureKind.ExceptionRaised ex)) }

    let ofTaskHandler (run: CommandContext -> Task<Result<int, FailureKind>>) : ActionStep =
        { LeadingMeta = CommandMeta.Empty
          PostExecDelta = StepScopeDelta.Empty
          HasExecutable = true
          StaticCommands = fun () -> [], true
          RunAfterLeading =
            fun _ ctx _ ->
                task {
                    ctx.CancellationToken.ThrowIfCancellationRequested ()

                    try
                        return! run ctx
                    with
                    | :? ThreadInterruptedException as tie ->
                        ExceptionDispatchInfo.Throw tie
                        return Unchecked.defaultof<_>
                    | :? OperationCanceledException when ctx.CancellationToken.IsCancellationRequested ->
                        return raise (OperationCanceledException (ctx.CancellationToken))
                    | ex -> return Error (FailureKind.ExceptionRaised ex)
                } }

    let prependMeta (meta: CommandMeta) (step: ActionStep) : ActionStep =
        { step with LeadingMeta = CommandMeta.merge meta step.LeadingMeta }

    let appendMeta (step: ActionStep) (meta: CommandMeta) : ActionStep =
        if not step.HasExecutable then
            { step with LeadingMeta = CommandMeta.merge step.LeadingMeta meta }
        else
            { step with
                LeadingMeta = CommandMeta.mergeCommandScopedOnly step.LeadingMeta meta
                PostExecDelta = StepScopeDelta.merge step.PostExecDelta (StepScopeDelta.ofMeta meta) }

    let combineSteps (first: ActionStep) (second: ActionStep) : ActionStep =
        let combinedStatic () =
            let c1, t1 = first.StaticCommands ()

            if t1 then
                c1, true
            else
                let c2, t2 = second.StaticCommands ()
                c1 @ c2, t2

        if not first.HasExecutable then
            { LeadingMeta = CommandMeta.merge first.LeadingMeta second.LeadingMeta
              PostExecDelta = second.PostExecDelta
              HasExecutable = second.HasExecutable
              StaticCommands = combinedStatic
              RunAfterLeading = second.RunAfterLeading }
        else
            let midDelta = StepScopeDelta.merge first.PostExecDelta (StepScopeDelta.ofMeta second.LeadingMeta)

            let totalPostDelta = StepScopeDelta.merge midDelta second.PostExecDelta

            { LeadingMeta = CommandMeta.mergeCommandScopedOnly first.LeadingMeta second.LeadingMeta
              PostExecDelta = totalPostDelta
              HasExecutable = true
              StaticCommands = combinedStatic
              RunAfterLeading =
                fun sinks ctx rt ->
                    task {
                        let! r1 = first.RunAfterLeading sinks ctx rt

                        match r1 with
                        | Error fk -> return Error fk
                        | Ok code when code <> 0 -> return Ok code
                        | Ok _ ->
                            let nextCtx, nextRt = applyDelta sinks midDelta ctx rt
                            return! second.RunAfterLeading sinks nextCtx nextRt
                    } }

    let toActionPlan (step: ActionStep) : ActionPlan =
        { Symbols = []
          StaticCommands = fun _ _ -> step.StaticCommands ()
          Execute = fun _ _ sinks ctx rt -> step.RunAfterLeading sinks ctx rt }

    let boundToActionPlan (body: ActionCommandBody) : ActionPlan =
        { Symbols = body.Symbols
          StaticCommands =
            fun pr red ->
                let expanded = body.Expand pr red
                expanded.StaticCommands ()
          Execute =
            fun pr red sinks ctx rt ->
                let expanded = body.Expand pr red
                runFull sinks expanded ctx rt }

/// Disjoint computation expression builder for <c>command "name" { ... }</c>.
[<Sealed>]
type CommandBuilder(name: string) =
    do
        if isNull name then
            raise (ArgumentNullException (nameof name))

        if String.IsNullOrWhiteSpace name then
            raise (ArgumentException ("Command name must not be empty or whitespace.", nameof name))

    /// Returns an empty no-op action step returning exit code <c>0</c>.
    member _.Zero() : ActionStep =
        ActionStepHelpers.zeroStep ()

    /// Completes an <c>ActionCommand</c> returning exit code <c>0</c>.
    member _.Return(_: unit) : ActionStep =
        ActionStepHelpers.pureCode 0

    /// Completes an <c>ActionCommand</c> returning an explicit exit status code.
    member _.Return(exitCode: int) : ActionStep =
        ActionStepHelpers.pureCode exitCode

    /// Completes an <c>ActionCommand</c> returning <c>0</c> on <c>Ok ()</c> or failing with exit code <c>1</c> on <c>Error message</c>.
    member _.Return(result: Result<unit, string>) : ActionStep =
        ActionStepHelpers.pureResult result

    /// Returns an existing <c>ActionStep</c> directly.
    member _.ReturnFrom(step: ActionStep) : ActionStep = step

    /// Runs a <c>Proc&lt;unit&gt;</c> computation as the body of an <c>ActionCommand</c>.
    member _.ReturnFrom(step: Proc<unit>) : ActionStep =
        ActionStepHelpers.ofProc step (fun () -> Ok 0)

    /// Runs a <c>Proc&lt;int&gt;</c> computation returning its exit status code as an <c>ActionCommand</c>.
    member _.ReturnFrom(step: Proc<int>) : ActionStep =
        ActionStepHelpers.ofProc step Ok

    /// Runs a <c>Proc&lt;Result&lt;unit, string&gt;&gt;</c> computation as an <c>ActionCommand</c>.
    member _.ReturnFrom(step: Proc<Result<unit, string>>) : ActionStep =
        ActionStepHelpers.ofProc step (function
            | Ok () -> Ok 0
            | Error msg -> Error (FailureKind.Reported (if isNull msg then "" else msg)))

    /// Yields a <c>CommandDirective</c> configuring metadata on the enclosing command.
    member _.Yield(directive: CommandDirective) : CommandHeader =
        { Meta = CommandMeta.applyCommandDirective CommandMeta.Empty directive }

    /// Yields a <c>StageDirective</c> (<c>workdir</c>, <c>env</c>, <c>timeout</c>, <c>stepTimeout</c>, <c>quiet</c>, <c>verbose</c>, <c>acceptExit</c>) on the enclosing command.
    member _.Yield(directive: StageDirective) : CommandHeader =
        { Meta = CommandMeta.applyStageDirective CommandMeta.Empty directive }

    /// Mounts a child subcommand, classifying the enclosing command as a <c>GroupCommand</c>.
    member _.Yield(subcommand: Command) : GroupCommandBody =
        if isNull (box subcommand) then
            raise (ArgumentNullException (nameof subcommand))

        { Meta = CommandMeta.Empty; BuildSubs = fun () -> [ subcommand ] }

    /// Mounts a list of child subcommands on a <c>GroupCommand</c>.
    member _.Yield(subcommands: Command list) : GroupCommandBody =
        if isNull (box subcommands) then
            raise (ArgumentNullException (nameof subcommands))

        for s in subcommands do
            if isNull (box s) then
                raise (ArgumentNullException (nameof subcommands, "Subcommand list cannot contain null elements."))

        { Meta = CommandMeta.Empty; BuildSubs = fun () -> subcommands }

    /// Mounts a sequence of child subcommands on a <c>GroupCommand</c>.
    member _.YieldFrom(subcommands: seq<Command>) : GroupCommandBody =
        if isNull (box subcommands) then
            raise (ArgumentNullException (nameof subcommands))

        let list = List.ofSeq subcommands

        for s in list do
            if isNull (box s) then
                raise (ArgumentNullException (nameof subcommands, "Subcommand sequence cannot contain null elements."))

        { Meta = CommandMeta.Empty; BuildSubs = fun () -> list }

    /// Mounts a build <c>Stage</c> (including <c>PlainStage</c>), classifying the enclosing command as a <c>StageCommand</c>.
    member _.Yield(stage: Stage) : StageCommandBody =
        if isNull (box stage) then
            raise (ArgumentNullException (nameof stage))

        { Meta = CommandMeta.Empty; BuildStages = fun () -> [ stage ] }

    /// Mounts a list of build <c>Stage</c>s on a <c>StageCommand</c>.
    member _.Yield(stages: Stage list) : StageCommandBody =
        if isNull (box stages) then
            raise (ArgumentNullException (nameof stages))

        for s in stages do
            if isNull (box s) then
                raise (ArgumentNullException (nameof stages, "Stage list cannot contain null elements."))

        { Meta = CommandMeta.Empty; BuildStages = fun () -> stages }

    /// Mounts a list of <c>PlainStage</c>s on a <c>StageCommand</c>.
    member _.Yield(stages: PlainStage list) : StageCommandBody =
        if isNull (box stages) then
            raise (ArgumentNullException (nameof stages))

        let upcasted =
            [ for s in stages do
                  if isNull (box s) then
                      raise (ArgumentNullException (nameof stages, "PlainStage list cannot contain null elements."))

                  s :> Stage ]

        { Meta = CommandMeta.Empty; BuildStages = fun () -> upcasted }

    /// Mounts a sequence of build <c>Stage</c>s on a <c>StageCommand</c>.
    member _.YieldFrom(stages: seq<Stage>) : StageCommandBody =
        if isNull (box stages) then
            raise (ArgumentNullException (nameof stages))

        let list = List.ofSeq stages

        for s in list do
            if isNull (box s) then
                raise (ArgumentNullException (nameof stages, "Stage sequence cannot contain null elements."))

        { Meta = CommandMeta.Empty; BuildStages = fun () -> list }

    /// Yields a <c>Cmd</c> step inside an <c>ActionCommand</c>.
    member _.Yield(c: Cmd) : ActionStep =
        ActionStepHelpers.ofProc (Proc.run c) (fun () -> Ok 0)

    /// Yields a <c>Proc&lt;unit&gt;</c> step inside an <c>ActionCommand</c>.
    member _.Yield(step: Proc<unit>) : ActionStep =
        ActionStepHelpers.ofProc step (fun () -> Ok 0)

    /// Yields a synchronous <c>CommandContext -&gt; unit</c> handler inside an <c>ActionCommand</c>.
    member _.Yield(handler: CommandContext -> unit) : ActionStep =
        if isNull (box handler) then
            raise (ArgumentNullException (nameof handler))

        ActionStepHelpers.ofSyncHandler (fun ctx ->
            handler ctx
            Ok 0)

    /// Yields a synchronous <c>CommandContext -&gt; int</c> exit-code handler inside an <c>ActionCommand</c>.
    member _.Yield(handler: CommandContext -> int) : ActionStep =
        if isNull (box handler) then
            raise (ArgumentNullException (nameof handler))

        ActionStepHelpers.ofSyncHandler (fun ctx -> Ok (handler ctx))

    /// Yields a synchronous <c>CommandContext -&gt; Result&lt;unit, string&gt;</c> handler inside an <c>ActionCommand</c>.
    member _.Yield(handler: CommandContext -> Result<unit, string>) : ActionStep =
        if isNull (box handler) then
            raise (ArgumentNullException (nameof handler))

        ActionStepHelpers.ofSyncHandler (fun ctx ->
            match handler ctx with
            | Ok () -> Ok 0
            | Error msg -> Error (FailureKind.Reported (if isNull msg then "" else msg)))

    /// Yields an asynchronous <c>CommandContext -&gt; Task&lt;unit&gt;</c> handler inside an <c>ActionCommand</c>.
    member _.Yield(handler: CommandContext -> Task<unit>) : ActionStep =
        if isNull (box handler) then
            raise (ArgumentNullException (nameof handler))

        ActionStepHelpers.ofTaskHandler (fun ctx ->
            task {
                do! handler ctx
                return Ok 0
            })

    /// Yields an asynchronous <c>CommandContext -&gt; Task&lt;int&gt;</c> exit-code handler inside an <c>ActionCommand</c>.
    member _.Yield(handler: CommandContext -> Task<int>) : ActionStep =
        if isNull (box handler) then
            raise (ArgumentNullException (nameof handler))

        ActionStepHelpers.ofTaskHandler (fun ctx ->
            task {
                let! code = handler ctx
                return Ok code
            })

    /// Yields an asynchronous <c>CommandContext -&gt; Task&lt;Result&lt;unit, string&gt;&gt;</c> handler inside an <c>ActionCommand</c>.
    member _.Yield(handler: CommandContext -> Task<Result<unit, string>>) : ActionStep =
        if isNull (box handler) then
            raise (ArgumentNullException (nameof handler))

        ActionStepHelpers.ofTaskHandler (fun ctx ->
            task {
                let! res = handler ctx

                return
                    match res with
                    | Ok () -> Ok 0
                    | Error msg -> Error (FailureKind.Reported (if isNull msg then "" else msg))
            })

    /// Yields an F# <c>Async&lt;unit&gt;</c> handler inside an <c>ActionCommand</c>.
    member _.Yield(handler: CommandContext -> Async<unit>) : ActionStep =
        if isNull (box handler) then
            raise (ArgumentNullException (nameof handler))

        ActionStepHelpers.ofTaskHandler (fun ctx ->
            task {
                do! Async.StartAsTask (handler ctx, cancellationToken = ctx.CancellationToken)
                return Ok 0
            })

    /// Yields an F# <c>Async&lt;int&gt;</c> exit-code handler inside an <c>ActionCommand</c>.
    member _.Yield(handler: CommandContext -> Async<int>) : ActionStep =
        if isNull (box handler) then
            raise (ArgumentNullException (nameof handler))

        ActionStepHelpers.ofTaskHandler (fun ctx ->
            task {
                let! code = Async.StartAsTask (handler ctx, cancellationToken = ctx.CancellationToken)

                return Ok code
            })

    /// Yields an F# <c>Async&lt;Result&lt;unit, string&gt;&gt;</c> handler inside an <c>ActionCommand</c>.
    member _.Yield(handler: CommandContext -> Async<Result<unit, string>>) : ActionStep =
        if isNull (box handler) then
            raise (ArgumentNullException (nameof handler))

        ActionStepHelpers.ofTaskHandler (fun ctx ->
            task {
                let! res = Async.StartAsTask (handler ctx, cancellationToken = ctx.CancellationToken)

                return
                    match res with
                    | Ok () -> Ok 0
                    | Error msg -> Error (FailureKind.Reported (if isNull msg then "" else msg))
            })

    /// Binds a CLI <c>Input&lt;'A&gt;</c> (including <c>Opt&lt;'A&gt;</c> and <c>Arg&lt;'A&gt;</c>) at the top of an <c>ActionCommand</c>.
    member _.Bind(input: Input<'A>, cont: 'A -> ActionStep) : ActionCommandBody =
        if isNull (box input) then
            raise (ArgumentNullException (nameof input))

        if isNull (box cont) then
            raise (ArgumentNullException (nameof cont))

        { Meta = CommandMeta.Empty
          Symbols = input.Symbols
          Expand =
            fun pr red ->
                let value = input.Read (pr, red)
                cont value }

    /// Binds <c>Command.context</c> inside an <c>ActionCommand</c>.
    member _.Bind(_: CommandContextReader, cont: CommandContext -> ActionStep) : ActionStep =
        if isNull (box cont) then
            raise (ArgumentNullException (nameof cont))

        { LeadingMeta = CommandMeta.Empty
          PostExecDelta = StepScopeDelta.Empty
          HasExecutable = true
          StaticCommands = fun () -> [], true
          RunAfterLeading =
            fun sinks ctx rt ->
                let nextStep = cont ctx
                ActionStepHelpers.runFull sinks nextStep ctx rt }

    /// Binds a runtime <c>Proc&lt;'A&gt;</c> step inside an <c>ActionCommand</c>.
    member _.Bind(step: Proc<'A>, cont: 'A -> ActionStep) : ActionStep =
        if isNull (box cont) then
            raise (ArgumentNullException (nameof cont))

        { LeadingMeta = CommandMeta.Empty
          PostExecDelta = StepScopeDelta.Empty
          HasExecutable = true
          StaticCommands =
            fun () ->
                let cmds, _ = Proc.staticCommands step
                cmds, true
          RunAfterLeading =
            fun sinks ctx rt ->
                task {
                    let! res = Proc.execute rt step

                    match res with
                    | Error fk -> return Error fk
                    | Ok value ->
                        let nextStep = cont value
                        return! ActionStepHelpers.runFull sinks nextStep ctx rt
                } }

    /// Merges two CLI <c>Input</c> sources bound via <c>let! ... and! ...</c>.
    member _.MergeSources(left: Input<'A>, right: Input<'B>) : Input<'A * 'B> =
        Input.zip left right

    /// Sequences two command header fragments.
    member _.Combine(left: CommandHeader, right: CommandHeader) : CommandHeader =
        { Meta = CommandMeta.merge left.Meta right.Meta }

    /// Prepends command header metadata onto a <c>GroupCommandBody</c>.
    member _.Combine(header: CommandHeader, body: GroupCommandBody) : GroupCommandBody =
        { body with Meta = CommandMeta.merge header.Meta body.Meta }

    /// Appends command header metadata onto a <c>GroupCommandBody</c>.
    member _.Combine(body: GroupCommandBody, header: CommandHeader) : GroupCommandBody =
        { body with Meta = CommandMeta.merge body.Meta header.Meta }

    /// Sequences two <c>GroupCommandBody</c> subcommand fragments.
    member _.Combine(left: GroupCommandBody, right: GroupCommandBody) : GroupCommandBody =
        { Meta = CommandMeta.merge left.Meta right.Meta; BuildSubs = fun () -> left.BuildSubs () @ right.BuildSubs () }

    /// Prepends command header metadata onto a <c>StageCommandBody</c>.
    member _.Combine(header: CommandHeader, body: StageCommandBody) : StageCommandBody =
        { body with Meta = CommandMeta.merge header.Meta body.Meta }

    /// Appends command header metadata onto a <c>StageCommandBody</c>.
    member _.Combine(body: StageCommandBody, header: CommandHeader) : StageCommandBody =
        { body with Meta = CommandMeta.merge body.Meta header.Meta }

    /// Sequences two <c>StageCommandBody</c> stage fragments.
    member _.Combine(left: StageCommandBody, right: StageCommandBody) : StageCommandBody =
        { Meta = CommandMeta.merge left.Meta right.Meta; BuildStages = fun () -> left.BuildStages () @ right.BuildStages () }

    /// Prepends command header metadata onto an <c>ActionStep</c>.
    member _.Combine(header: CommandHeader, step: ActionStep) : ActionStep =
        ActionStepHelpers.prependMeta header.Meta step

    /// Appends command header metadata onto an <c>ActionStep</c>.
    member _.Combine(step: ActionStep, header: CommandHeader) : ActionStep =
        ActionStepHelpers.appendMeta step header.Meta

    /// Sequences two <c>ActionStep</c> fragments inside an <c>ActionCommand</c>.
    member _.Combine(first: ActionStep, second: ActionStep) : ActionStep =
        ActionStepHelpers.combineSteps first second

    /// Prepends command header metadata onto an <c>ActionCommandBody</c>.
    member _.Combine(header: CommandHeader, body: ActionCommandBody) : ActionCommandBody =
        { body with Meta = CommandMeta.merge header.Meta body.Meta }

    /// Iterates over a sequence of child subcommands inside a <c>GroupCommand</c>.
    member _.For(items: seq<'A>, body: 'A -> GroupCommandBody) : GroupCommandBody =
        if isNull (box items) then
            raise (ArgumentNullException (nameof items))

        if isNull (box body) then
            raise (ArgumentNullException (nameof body))

        let mutable mergedMeta = CommandMeta.Empty
        let subs = ResizeArray<Command>()

        for item in items do
            let next = body item
            mergedMeta <- CommandMeta.merge mergedMeta next.Meta
            subs.AddRange (next.BuildSubs ())

        let materialized = List.ofSeq subs

        { Meta = mergedMeta; BuildSubs = fun () -> materialized }

    /// Iterates over a sequence of <c>Stage</c>s inside a <c>StageCommand</c>.
    member _.For(items: seq<'A>, body: 'A -> StageCommandBody) : StageCommandBody =
        if isNull (box items) then
            raise (ArgumentNullException (nameof items))

        if isNull (box body) then
            raise (ArgumentNullException (nameof body))

        let mutable mergedMeta = CommandMeta.Empty
        let stgs = ResizeArray<Stage>()

        for item in items do
            let next = body item
            mergedMeta <- CommandMeta.merge mergedMeta next.Meta
            stgs.AddRange (next.BuildStages ())

        let materialized = List.ofSeq stgs

        { Meta = mergedMeta; BuildStages = fun () -> materialized }

    /// Iterates sequentially over items inside an <c>ActionStep</c>.
    member _.For(items: seq<'A>, body: 'A -> ActionStep) : ActionStep =
        if isNull (box items) then
            raise (ArgumentNullException (nameof items))

        if isNull (box body) then
            raise (ArgumentNullException (nameof body))

        { LeadingMeta = CommandMeta.Empty
          PostExecDelta = StepScopeDelta.Empty
          HasExecutable = true
          StaticCommands = fun () -> [], true
          RunAfterLeading =
            fun sinks ctx rt ->
                task {
                    use e = items.GetEnumerator ()
                    let mutable keepGoing = true
                    let mutable finalRes = Ok 0

                    while keepGoing && e.MoveNext () do
                        let step = body e.Current
                        let! r = ActionStepHelpers.runFull sinks step ctx rt

                        match r with
                        | Error fk ->
                            finalRes <- Error fk
                            keepGoing <- false
                        | Ok code when code <> 0 ->
                            finalRes <- Ok code
                            keepGoing <- false
                        | Ok _ -> ()

                    return finalRes
                } }

    /// Ensures a synchronous cleanup callback executes when an <c>ActionStep</c> exits.
    member _.TryFinally(body: ActionStep, compensation: unit -> unit) : ActionStep =
        if isNull (box compensation) then
            raise (ArgumentNullException (nameof compensation))

        { LeadingMeta = body.LeadingMeta
          PostExecDelta = body.PostExecDelta
          HasExecutable = body.HasExecutable
          StaticCommands = body.StaticCommands
          RunAfterLeading =
            fun sinks ctx rt ->
                task {
                    try
                        return! body.RunAfterLeading sinks ctx rt
                    finally
                        compensation ()
                } }

    /// Deterministically disposes an <c>IDisposable</c> resource when an <c>ActionStep</c> scope exits.
    member this.Using<'D when 'D :> IDisposable>(resource: 'D, body: 'D -> ActionStep) : ActionStep =
        if isNull (box body) then
            raise (ArgumentNullException (nameof body))

        let lazyStep: ActionStep =
            { LeadingMeta = CommandMeta.Empty
              PostExecDelta = StepScopeDelta.Empty
              HasExecutable = true
              StaticCommands = fun () -> [], true
              RunAfterLeading =
                fun sinks ctx rt ->
                    let s = body resource
                    ActionStepHelpers.runFull sinks s ctx rt }

        this.TryFinally (
            lazyStep,
            fun () ->
                if not (isNull (box resource)) then
                    resource.Dispose ()
        )

    /// Delays construction of a <c>CommandHeader</c>.
    member _.Delay(thunk: unit -> CommandHeader) : CommandHeader = thunk ()

    /// Delays construction of a <c>GroupCommandBody</c>.
    member _.Delay(thunk: unit -> GroupCommandBody) : GroupCommandBody = thunk ()

    /// Delays construction of a <c>StageCommandBody</c>.
    member _.Delay(thunk: unit -> StageCommandBody) : StageCommandBody = thunk ()

    /// Delays construction of an <c>ActionStep</c>, harvesting its header metadata eagerly.
    member _.Delay(thunk: unit -> ActionStep) : ActionStep = thunk ()

    /// Delays construction of an <c>ActionCommandBody</c>.
    member _.Delay(thunk: unit -> ActionCommandBody) : ActionCommandBody = thunk ()

    /// Finalizes a header-only command as a no-op <c>ActionCommand</c>.
    member _.Run(header: CommandHeader) : Command =
        Command (name, header.Meta, ActionPayload (ActionStepHelpers.toActionPlan (ActionStepHelpers.pureCode 0)))

    /// Finalizes a <c>GroupCommand</c>.
    member _.Run(body: GroupCommandBody) : Command =
        Command (name, body.Meta, GroupPayload (body.BuildSubs ()))

    /// Finalizes a <c>StageCommand</c>.
    member _.Run(body: StageCommandBody) : Command =
        Command (name, body.Meta, StagesPayload (body.BuildStages ()))

    /// Finalizes an unbound <c>ActionCommand</c>.
    member _.Run(step: ActionStep) : Command =
        Command (name, step.LeadingMeta, ActionPayload (ActionStepHelpers.toActionPlan step))

    /// Finalizes an input-bound <c>ActionCommand</c>.
    member _.Run(body: ActionCommandBody) : Command =
        Command (name, body.Meta, ActionPayload (ActionStepHelpers.boundToActionPlan body))

/// Pipe combinators and context readers for <c>Command</c>.
[<RequireQualifiedAccess>]
module Command =
    /// Ambient <c>CommandContext</c> reader bound with <c>let! ctx = Command.context</c> inside <c>ActionCommand</c>s.
    let context: CommandContextReader = CommandContextReader.Instance

    /// Overrides the help and schema description of a <c>Command</c>.
    let description (text: string) (cmd: Command) : Command =
        if isNull (box cmd) then
            raise (ArgumentNullException (nameof cmd))

        Command (cmd.Name, CommandMeta.applyCommandDirective cmd.Meta (description text), cmd.Payload)

    /// Adds an alias to a <c>Command</c>.
    let alias (name: string) (cmd: Command) : Command =
        if isNull (box cmd) then
            raise (ArgumentNullException (nameof cmd))

        Command (cmd.Name, CommandMeta.applyCommandDirective cmd.Meta (alias name), cmd.Payload)

    /// Adds multiple aliases to a <c>Command</c>.
    let aliases (names: seq<string>) (cmd: Command) : Command =
        if isNull (box cmd) then
            raise (ArgumentNullException (nameof cmd))

        Command (cmd.Name, CommandMeta.applyCommandDirective cmd.Meta (aliases names), cmd.Payload)

    /// Marks a <c>Command</c> hidden from standard <c>--help</c> output.
    let hidden (cmd: Command) : Command =
        if isNull (box cmd) then
            raise (ArgumentNullException (nameof cmd))

        Command (cmd.Name, { cmd.Meta with Hidden = true }, cmd.Payload)

    /// Overrides the working directory inherited by a <c>Command</c> and its children.
    let workdir (path: string) (cmd: Command) : Command =
        if isNull (box cmd) then
            raise (ArgumentNullException (nameof cmd))

        Command (cmd.Name, CommandMeta.applyStageDirective cmd.Meta (StageDirectives.workdir path), cmd.Payload)

/// F# script argument helpers stripping <c>fsi</c> runner prefixes while preserving downstream arguments.
module Args =
    let private isFsxToken (token: string) : bool =
        not (String.IsNullOrWhiteSpace token)
        && token.EndsWith (".fsx", StringComparison.OrdinalIgnoreCase)

    let private tryFindScriptIndex (argv: string[]) : int voption =
        let mutable i = 0
        let mutable found = ValueNone
        let mutable hitDoubleDash = false

        while i < argv.Length
              && found.IsNone
              && not hitDoubleDash do
            let tok = argv[i]

            if String.Equals (tok, "--", StringComparison.Ordinal) then
                hitDoubleDash <- true
            elif isFsxToken tok then
                found <- ValueSome i

            i <- i + 1

        found

    /// Extracts the <c>.fsx</c> script file name (for example <c>ValueSome "build.fsx"</c>) from an argument vector when present.
    let scriptName (argv: string[]) : string voption =
        if isNull argv then
            raise (ArgumentNullException (nameof argv))

        match tryFindScriptIndex argv with
        | ValueNone -> ValueNone
        | ValueSome idx ->
            let fileName = Path.GetFileName (argv[idx])

            if String.IsNullOrWhiteSpace fileName then
                ValueNone
            else
                ValueSome fileName

    /// Extracts the script arguments following the <c>.fsx</c> path (and a single optional <c>--</c> separator) from an <c>fsi</c> argument vector.
    let scriptArgs (argv: string[]) : string[] =
        if isNull argv then
            raise (ArgumentNullException (nameof argv))

        if argv.Length = 0 then
            Array.empty
        else
            match tryFindScriptIndex argv with
            | ValueSome idx ->
                let nextIdx =
                    if
                        idx + 1 < argv.Length
                        && String.Equals (argv[idx + 1], "--", StringComparison.Ordinal)
                    then
                        idx + 2
                    else
                        idx + 1

                if nextIdx >= argv.Length then
                    Array.empty
                else
                    argv[nextIdx..]
            | ValueNone ->
                let first = if isNull argv[0] then "" else argv[0]

                let looksLikeHostBinary =
                    first.EndsWith (".dll", StringComparison.OrdinalIgnoreCase)
                    || first.EndsWith (".exe", StringComparison.OrdinalIgnoreCase)

                if looksLikeHostBinary then
                    let nextIdx =
                        if
                            argv.Length > 1
                            && String.Equals (argv[1], "--", StringComparison.Ordinal)
                        then
                            2
                        else
                            1

                    if nextIdx >= argv.Length then
                        Array.empty
                    else
                        argv[nextIdx..]
                else
                    Array.copy argv

[<Sealed>]
type private RedactingTextWriter(inner: TextWriter, redactor: Redactor) =
    inherit TextWriter()
    let syncRoot = obj ()
    let buf = StringBuilder ()

    let drainCompleteLinesLocked () : string voption =
        let mutable lastNewline = -1

        for i = buf.Length - 1 downto 0 do
            if lastNewline < 0 && buf[i] = '\n' then
                lastNewline <- i

        if lastNewline < 0 then
            ValueNone
        else
            let len = lastNewline + 1
            let chunk = buf.ToString (0, len)
            buf.Remove (0, len) |> ignore
            ValueSome (redactor.Mask chunk)

    let drainAllLocked () : string voption =
        if buf.Length = 0 then
            ValueNone
        else
            let chunk = buf.ToString ()
            buf.Clear () |> ignore
            ValueSome (redactor.Mask chunk)

    let appendSpanAndDrainLines (span: ReadOnlySpan<char>) : string voption =
        Monitor.Enter syncRoot

        try
            if not span.IsEmpty then
                buf.Append (span) |> ignore

            drainCompleteLinesLocked ()
        finally
            Monitor.Exit syncRoot

    let appendLineAndDrainAll (span: ReadOnlySpan<char>) : string =
        Monitor.Enter syncRoot

        try
            if not span.IsEmpty then
                buf.Append (span) |> ignore

            buf.Append (inner.NewLine) |> ignore

            match drainAllLocked () with
            | ValueSome masked -> masked
            | ValueNone -> ""
        finally
            Monitor.Exit syncRoot

    let appendStringBuilderLocked (sb: StringBuilder) =
        for chunk in sb.GetChunks () do
            if not chunk.IsEmpty then
                buf.Append (chunk.Span) |> ignore

    let validateCharRange (buffer: char[]) (index: int) (count: int) =
        if isNull buffer then
            raise (ArgumentNullException (nameof buffer))

        if index < 0 then
            raise (ArgumentOutOfRangeException (nameof index))

        if count < 0 then
            raise (ArgumentOutOfRangeException (nameof count))

        if buffer.Length - index < count then
            raise (ArgumentException ("Offset and length were out of bounds for the array."))

    override _.Encoding = inner.Encoding
    override _.FormatProvider = inner.FormatProvider

    override _.NewLine
        with get () = inner.NewLine
        and set v = inner.NewLine <- v

    override _.Write(value: char) =
        let toWrite =
            lock syncRoot (fun () ->
                buf.Append (value) |> ignore

                if value = '\n' then
                    drainCompleteLinesLocked ()
                else
                    ValueNone)

        match toWrite with
        | ValueSome masked -> inner.Write (masked)
        | ValueNone -> ()

    override _.Write(buffer: char[] | null) =
        if not (isNull buffer) && buffer.Length > 0 then
            match appendSpanAndDrainLines (ReadOnlySpan<char>(buffer)) with
            | ValueSome masked -> inner.Write (masked)
            | ValueNone -> ()

    override _.Write(buffer: char[], index: int, count: int) =
        validateCharRange buffer index count

        if count > 0 then
            match appendSpanAndDrainLines (ReadOnlySpan<char>(buffer, index, count)) with
            | ValueSome masked -> inner.Write (masked)
            | ValueNone -> ()

    override _.Write(buffer: ReadOnlySpan<char>) =
        if not buffer.IsEmpty then
            match appendSpanAndDrainLines buffer with
            | ValueSome masked -> inner.Write (masked)
            | ValueNone -> ()

    override _.Write(value: string | null) =
        if not (String.IsNullOrEmpty value) then
            match appendSpanAndDrainLines (value.AsSpan ()) with
            | ValueSome masked -> inner.Write (masked)
            | ValueNone -> ()

    override _.Write(value: StringBuilder | null) =
        if not (isNull value) && value.Length > 0 then
            let toWrite =
                lock syncRoot (fun () ->
                    appendStringBuilderLocked value
                    drainCompleteLinesLocked ())

            match toWrite with
            | ValueSome masked -> inner.Write (masked)
            | ValueNone -> ()

    override _.WriteLine() =
        let masked = appendLineAndDrainAll ReadOnlySpan<char>.Empty

        if masked.Length > 0 then
            inner.Write (masked)

    override _.WriteLine(value: char) =
        let masked =
            lock syncRoot (fun () ->
                buf.Append (value) |> ignore
                buf.Append (inner.NewLine) |> ignore

                match drainAllLocked () with
                | ValueSome m -> m
                | ValueNone -> "")

        if masked.Length > 0 then
            inner.Write (masked)

    override _.WriteLine(buffer: char[] | null) =
        if isNull buffer then
            let masked = appendLineAndDrainAll ReadOnlySpan<char>.Empty

            if masked.Length > 0 then
                inner.Write (masked)
        else
            let masked = appendLineAndDrainAll (ReadOnlySpan<char>(buffer))

            if masked.Length > 0 then
                inner.Write (masked)

    override _.WriteLine(buffer: char[], index: int, count: int) =
        validateCharRange buffer index count
        let masked = appendLineAndDrainAll (ReadOnlySpan<char>(buffer, index, count))

        if masked.Length > 0 then
            inner.Write (masked)

    override _.WriteLine(buffer: ReadOnlySpan<char>) =
        let masked = appendLineAndDrainAll buffer

        if masked.Length > 0 then
            inner.Write (masked)

    override _.WriteLine(value: string | null) =
        let span =
            if isNull value then
                ReadOnlySpan<char>.Empty
            else
                value.AsSpan ()

        let masked = appendLineAndDrainAll span

        if masked.Length > 0 then
            inner.Write (masked)

    override _.WriteLine(value: StringBuilder | null) =
        let masked =
            lock syncRoot (fun () ->
                if not (isNull value) then
                    appendStringBuilderLocked value

                buf.Append (inner.NewLine) |> ignore

                match drainAllLocked () with
                | ValueSome m -> m
                | ValueNone -> "")

        if masked.Length > 0 then
            inner.Write (masked)

    override _.WriteAsync(value: char) : Task =
        let toWrite =
            lock syncRoot (fun () ->
                buf.Append (value) |> ignore

                if value = '\n' then
                    drainCompleteLinesLocked ()
                else
                    ValueNone)

        match toWrite with
        | ValueSome masked -> inner.WriteAsync (masked)
        | ValueNone -> Task.CompletedTask

    override _.WriteAsync(value: string | null) : Task =
        if String.IsNullOrEmpty value then
            Task.CompletedTask
        else
            match appendSpanAndDrainLines (value.AsSpan ()) with
            | ValueSome masked -> inner.WriteAsync (masked)
            | ValueNone -> Task.CompletedTask

    override _.WriteAsync(buffer: char[], index: int, count: int) : Task =
        validateCharRange buffer index count

        if count = 0 then
            Task.CompletedTask
        else
            match appendSpanAndDrainLines (ReadOnlySpan<char>(buffer, index, count)) with
            | ValueSome masked -> inner.WriteAsync (masked)
            | ValueNone -> Task.CompletedTask

    override _.WriteAsync(buffer: ReadOnlyMemory<char>, cancellationToken: CancellationToken) : Task =
        if cancellationToken.IsCancellationRequested then
            Task.FromCanceled (cancellationToken)
        elif buffer.IsEmpty then
            Task.CompletedTask
        else
            match appendSpanAndDrainLines buffer.Span with
            | ValueSome masked -> inner.WriteAsync (masked.AsMemory (), cancellationToken)
            | ValueNone -> Task.CompletedTask

    override _.WriteAsync(value: StringBuilder | null, cancellationToken: CancellationToken) : Task =
        if cancellationToken.IsCancellationRequested then
            Task.FromCanceled (cancellationToken)
        elif isNull value || value.Length = 0 then
            Task.CompletedTask
        else
            let toWrite =
                lock syncRoot (fun () ->
                    appendStringBuilderLocked value
                    drainCompleteLinesLocked ())

            match toWrite with
            | ValueSome masked -> inner.WriteAsync (masked.AsMemory (), cancellationToken)
            | ValueNone -> Task.CompletedTask

    override _.WriteLineAsync() : Task =
        let masked = appendLineAndDrainAll ReadOnlySpan<char>.Empty

        if masked.Length > 0 then
            inner.WriteAsync (masked)
        else
            Task.CompletedTask

    override _.WriteLineAsync(value: char) : Task =
        let masked =
            lock syncRoot (fun () ->
                buf.Append (value) |> ignore
                buf.Append (inner.NewLine) |> ignore

                match drainAllLocked () with
                | ValueSome m -> m
                | ValueNone -> "")

        if masked.Length > 0 then
            inner.WriteAsync (masked)
        else
            Task.CompletedTask

    override _.WriteLineAsync(value: string | null) : Task =
        let span =
            if isNull value then
                ReadOnlySpan<char>.Empty
            else
                value.AsSpan ()

        let masked = appendLineAndDrainAll span

        if masked.Length > 0 then
            inner.WriteAsync (masked)
        else
            Task.CompletedTask

    override _.WriteLineAsync(buffer: char[], index: int, count: int) : Task =
        validateCharRange buffer index count
        let masked = appendLineAndDrainAll (ReadOnlySpan<char>(buffer, index, count))

        if masked.Length > 0 then
            inner.WriteAsync (masked)
        else
            Task.CompletedTask

    override _.WriteLineAsync(buffer: ReadOnlyMemory<char>, cancellationToken: CancellationToken) : Task =
        if cancellationToken.IsCancellationRequested then
            Task.FromCanceled (cancellationToken)
        else
            let masked = appendLineAndDrainAll buffer.Span

            if masked.Length > 0 then
                inner.WriteAsync (masked.AsMemory (), cancellationToken)
            else
                Task.CompletedTask

    override _.WriteLineAsync(value: StringBuilder | null, cancellationToken: CancellationToken) : Task =
        if cancellationToken.IsCancellationRequested then
            Task.FromCanceled (cancellationToken)
        else
            let masked =
                lock syncRoot (fun () ->
                    if not (isNull value) then
                        appendStringBuilderLocked value

                    buf.Append (inner.NewLine) |> ignore

                    match drainAllLocked () with
                    | ValueSome m -> m
                    | ValueNone -> "")

            if masked.Length > 0 then
                inner.WriteAsync (masked.AsMemory (), cancellationToken)
            else
                Task.CompletedTask

    override _.Flush() =
        let remaining = lock syncRoot drainAllLocked

        match remaining with
        | ValueSome masked -> inner.Write (masked)
        | ValueNone -> ()

        inner.Flush ()

    override _.FlushAsync() : Task =
        task {
            let remaining = lock syncRoot drainAllLocked

            match remaining with
            | ValueSome masked -> do! inner.WriteAsync (masked)
            | ValueNone -> ()

            do! inner.FlushAsync ()
        }

    override _.FlushAsync(cancellationToken: CancellationToken) : Task =
        if cancellationToken.IsCancellationRequested then
            Task.FromCanceled (cancellationToken)
        else
            task {
                let remaining = lock syncRoot drainAllLocked

                match remaining with
                | ValueSome masked -> do! inner.WriteAsync (masked.AsMemory (), cancellationToken)
                | ValueNone -> ()

                do! inner.FlushAsync (cancellationToken)
            }

    override _.Dispose(disposing: bool) =
        if disposing then
            let remaining = lock syncRoot drainAllLocked

            match remaining with
            | ValueSome masked -> inner.Write (masked)
            | ValueNone -> ()

        base.Dispose (disposing)

module private CliCompilation =
    [<Literal>]
    let InterruptTeardownGraceMs = 6000

    [<NoEquality; NoComparison>]
    type InvocationSlot =
        { HostOpt: BuildHost option
          Output: TextWriter
          OutputWasOverridden: bool
          Error: TextWriter
          EnvReader: string -> string option
          OuterToken: CancellationToken
          ObserverOpt: IRunObserver option
          mutable Result: RunResult voption }

    [<NoEquality; NoComparison>]
    type BuiltInOptions =
        { SchemaOpt: Option<bool> voption
          ExplainOpt: Option<bool> voption
          JsonOpt: Option<bool> voption
          ReportOpt: Option<string> voption
          NoCacheOpt: Option<bool> voption
          BuiltInSymbols: RegisteredSymbol list }

    [<NoEquality; NoComparison>]
    type CompiledNode =
        { Spec: Command
          EffectiveMeta: CommandMeta
          DisplayName: string
          CommandPath: string list
          IsExtensionOwned: bool
          SclCommand: System.CommandLine.Command
          BuiltIns: BuiltInOptions
          AllSymbols: RegisteredSymbol list
          CompiledSubs: CompiledNode list }

    let private collectClaimedFlags (symbols: seq<RegisteredSymbol>) (inheritedFlags: HashSet<string>) : HashSet<string> =
        let claimed = HashSet<string>(inheritedFlags, StringComparer.Ordinal)

        for sym in symbols do
            match sym.Symbol with
            | :? Option as opt ->
                if not (String.IsNullOrEmpty opt.Name) then
                    claimed.Add (opt.Name) |> ignore

                for a in opt.Aliases do
                    if not (String.IsNullOrEmpty a) then
                        claimed.Add (a) |> ignore
            | _ -> ()

        claimed

    let private collectRecursiveFlags (symbols: seq<RegisteredSymbol>) (parentRecursive: HashSet<string>) : HashSet<string> =
        let recSet = HashSet<string>(parentRecursive, StringComparer.Ordinal)

        for sym in symbols do
            match sym.Symbol with
            | :? Option as opt when opt.Recursive ->
                if not (String.IsNullOrEmpty opt.Name) then
                    recSet.Add (opt.Name) |> ignore

                for a in opt.Aliases do
                    if not (String.IsNullOrEmpty a) then
                        recSet.Add (a) |> ignore
            | _ -> ()

        recSet

    let private makeBuiltInFlagOptionWithArity (arity: ArgumentArity) (flagName: string) (desc: string) : Option<bool> * RegisteredSymbol =
        let opt = Option<bool>(flagName)
        opt.Description <- desc
        opt.Arity <- arity
        opt.DefaultValueFactory <- Func<Parsing.ArgumentResult, bool>(fun _ -> false)

        let reg: RegisteredSymbol =
            { Symbol = opt :> Symbol
              Kind = InputValueKind.Boolean
              IsArgument = false
              IsSensitive = false
              DefaultPreview = fun () -> ValueSome "false"
              Choices = Array.empty
              PopulateSnapshot = fun _ _ _ -> () }

        opt, reg

    let private makeBuiltInFlagOption (flagName: string) (desc: string) : Option<bool> * RegisteredSymbol =
        makeBuiltInFlagOptionWithArity ArgumentArity.ZeroOrOne flagName desc

    let private makeBuiltInReportOption () : Option<string> * RegisteredSymbol =
        let opt = Option<string>("--report")
        opt.Description <- "Write structured RunReportDoc JSON to the specified file path"
        opt.HelpName <- "path"
        opt.Arity <- ArgumentArity.ExactlyOne

        let reg: RegisteredSymbol =
            { Symbol = opt :> Symbol
              Kind = InputValueKind.File
              IsArgument = false
              IsSensitive = false
              DefaultPreview = fun () -> ValueNone
              Choices = Array.empty
              PopulateSnapshot = fun _ _ _ -> () }

        opt, reg

    let rec buildCommandSchema (node: CompiledNode) : CommandSchema =
        let optSchemas = ResizeArray<OptionSchema>()
        let argSchemas = ResizeArray<ArgumentSchema>()

        for sym in node.AllSymbols do
            if sym.IsArgument then
                match ArgumentSchema.ofRegisteredSymbol sym with
                | Some a -> argSchemas.Add (a)
                | None -> ()
            else
                match OptionSchema.ofRegisteredSymbol sym with
                | Some o -> optSchemas.Add (o)
                | None -> ()

        let stageNames =
            match node.Spec.Payload with
            | StagesPayload stgs -> stgs |> List.map _.Name
            | _ -> []

        let subSchemas = node.CompiledSubs |> List.map buildCommandSchema

        { Name = node.DisplayName
          Description = node.EffectiveMeta.Description
          Aliases = node.Spec.Aliases
          Kind = node.Spec.Kind
          Options = List.ofSeq optSchemas
          Arguments = List.ofSeq argSchemas
          Stages = stageNames
          HasDiskCache = node.Spec.HasDiskCache
          Subcommands = subSchemas }

    [<Sealed>]
    type private SchemaOptionAction
        (slots: ConditionalWeakTable<ParseResult, InvocationSlot>, lookupNode: System.CommandLine.Command -> CompiledNode voption) =
        inherit SynchronousCommandLineAction()
        override _.Terminating = true
        override _.ClearsParseErrors = true

        override _.Invoke(parseResult: ParseResult) : int =
            let mutable slot = Unchecked.defaultof<InvocationSlot>
            let hasSlot = slots.TryGetValue (parseResult, &slot)

            let outWriter =
                if hasSlot then
                    slot.Output
                else
                    parseResult.InvocationConfiguration.Output

            let errWriter =
                if hasSlot then
                    slot.Error
                else
                    parseResult.InvocationConfiguration.Error

            let targetCmd = parseResult.CommandResult.Command

            match lookupNode targetCmd with
            | ValueNone -> 2
            | ValueSome node ->
                let schemaTokenErr =
                    match node.BuiltIns.SchemaOpt with
                    | ValueSome sOpt ->
                        let sr = parseResult.GetResult (sOpt :> Option)

                        if not (isNull sr) && sr.Tokens.Count > 0 then
                            ValueSome (
                                "Option '--schema' expects no arguments, but received '"
                                + sr.Tokens[0].Value
                                + "'."
                            )
                        else
                            ValueNone
                    | ValueNone -> ValueNone

                let unmatchedErr =
                    if parseResult.UnmatchedTokens.Count > 0 then
                        ValueSome (
                            "Unrecognized command or argument '"
                            + parseResult.UnmatchedTokens[0]
                            + "'."
                        )
                    else
                        ValueNone

                let nonMissingErr =
                    match schemaTokenErr with
                    | ValueSome e -> ValueSome e
                    | ValueNone -> unmatchedErr

                match nonMissingErr with
                | ValueSome errMsg ->
                    errWriter.WriteLine (errMsg)
                    errWriter.Flush ()

                    if hasSlot then
                        slot.Result <- ValueSome { ExitCode = 2; Outcome = Failed; Elapsed = TimeSpan.Zero; Reports = []; Timings = [] }

                    2
                | ValueNone ->
                    let doc = SchemaDoc.create (buildCommandSchema node)
                    let formatted = WireJson.encodeIndented SchemaDoc.codec doc
                    outWriter.WriteLine (formatted)
                    outWriter.Flush ()

                    if hasSlot then
                        slot.Result <- ValueSome { ExitCode = 0; Outcome = Succeeded; Elapsed = TimeSpan.Zero; Reports = []; Timings = [] }

                    0

    [<Sealed>]
    type private BoundNodeMarkerAction(node: CompiledNode) =
        inherit SynchronousCommandLineAction()
        member _.Node = node
        override _.Invoke(_: ParseResult) : int = 0

    let private isJsonActive (node: CompiledNode) (pr: ParseResult) (envReader: string -> string option) : bool =
        match node.BuiltIns.JsonOpt with
        | ValueNone -> false
        | ValueSome jsonOpt ->
            let sr = pr.GetResult (jsonOpt :> Option)

            if not (isNull sr) && not sr.Implicit then
                pr.GetValue (jsonOpt)
            else
                match node.Spec.Kind with
                | CommandKind.Action -> false
                | CommandKind.Group
                | CommandKind.Stages -> (AiEnvironment.detectWith envReader).Value

    let private isExplainActive (node: CompiledNode) (pr: ParseResult) : bool =
        match node.BuiltIns.ExplainOpt with
        | ValueNone -> false
        | ValueSome explainOpt ->
            let sr = pr.GetResult (explainOpt :> Option)

            not (isNull sr)
            && not sr.Implicit
            && pr.GetValue (explainOpt)

    let private isNoCacheActive (node: CompiledNode) (pr: ParseResult) : bool =
        match node.BuiltIns.NoCacheOpt with
        | ValueNone -> false
        | ValueSome ncOpt ->
            let sr = pr.GetResult (ncOpt :> Option)

            not (isNull sr)
            && not sr.Implicit
            && pr.GetValue (ncOpt)

    let private tryGetReportPath (node: CompiledNode) (pr: ParseResult) : string voption =
        match node.BuiltIns.ReportOpt with
        | ValueNone -> ValueNone
        | ValueSome repOpt ->
            let sr = pr.GetResult (repOpt :> Option)

            if
                not (isNull sr)
                && not sr.Implicit
                && sr.Tokens.Count > 0
            then
                let p = pr.GetValue (repOpt)

                if String.IsNullOrWhiteSpace p then
                    ValueNone
                else
                    ValueSome p
            else
                ValueNone

    let private buildEnvOverlay (inheritedEnv: Map<string, string option>) : IReadOnlyDictionary<string, string> voption =
        if Map.isEmpty inheritedEnv then
            ValueNone
        else
            ValueSome (StepRuntime.buildContextEnv { StepRuntime.createDefault () with InheritedEnv = inheritedEnv })

    let private resolveWorkDir (meta: CommandMeta) : string =
        match meta.WorkDir with
        | ValueSome wd when not (String.IsNullOrWhiteSpace wd) -> Path.GetFullPath wd
        | _ -> Directory.GetCurrentDirectory ()

    let private resolveEffectiveCacheDir
        (effectiveWorkDir: string)
        (meta: CommandMeta)
        (hostCacheDir: string option)
        (hasDiskCache: bool)
        : string option =
        match meta.CacheDir with
        | ValueSome dir ->
            if Path.IsPathRooted dir then
                Some (Path.GetFullPath dir)
            else
                Some (Path.GetFullPath (Path.Combine (effectiveWorkDir, dir)))
        | ValueNone ->
            match hostCacheDir with
            | Some hostDir -> Some hostDir
            | None ->
                if hasDiskCache then
                    Some (Path.GetFullPath (Path.Combine (effectiveWorkDir, ".ranvier-build", "cache")))
                else
                    None

    let private writeReportFile
        (reportPath: string)
        (effectiveWorkDir: string)
        (doc: RunReportDoc)
        (errWriter: TextWriter)
        (redactor: Redactor)
        : unit =
        let resolvedPath =
            if Path.IsPathRooted reportPath then
                Path.GetFullPath reportPath
            else
                Path.GetFullPath (Path.Combine (effectiveWorkDir, reportPath))

        try
            let dir = Path.GetDirectoryName (resolvedPath)

            if
                not (String.IsNullOrEmpty dir)
                && not (Directory.Exists dir)
            then
                Directory.CreateDirectory (dir) |> ignore

            let jsonText =
                WireJson.encodeIndented RunReportDoc.codec doc
                + "\n"

            File.WriteAllText (resolvedPath, jsonText, UTF8Encoding (false))
        with ex ->
            errWriter.WriteLine ($"Warning: Failed to write report to '{redactor.Mask resolvedPath}': {redactor.Mask ex.Message}")

    let private selectStageRenderer
        (host: BuildHost)
        (slot: InvocationSlot)
        (redactor: Redactor)
        (useJson: bool)
        (quietCommand: bool)
        : IRunRenderer =
        let baseRenderer: IRunRenderer =
            if useJson then
                new SilentJsonRenderer (slot.Error, redactor, quietCommand) :> IRunRenderer
            else
                let isGha =
                    match slot.EnvReader "GITHUB_ACTIONS" with
                    | Some v -> String.Equals (v.Trim (), "true", StringComparison.OrdinalIgnoreCase)
                    | None -> false

                if isGha then
                    let summaryPath = slot.EnvReader "GITHUB_STEP_SUMMARY"
                    new GitHubActionsRenderer (slot.Output, slot.Error, redactor, summaryPath, quietCommand) :> IRunRenderer
                else
                    let forceTerminal =
                        match slot.EnvReader "RANVIER_BUILD_RENDERER" with
                        | Some v -> String.Equals (v.Trim (), "terminal", StringComparison.OrdinalIgnoreCase)
                        | None -> false

                    let isInteractiveTerminal =
                        forceTerminal
                        || (not slot.OutputWasOverridden
                            && not Console.IsOutputRedirected)

                    let width =
                        if
                            not slot.OutputWasOverridden
                            && not Console.IsOutputRedirected
                        then
                            try
                                let w = Console.WindowWidth
                                if w >= 40 then min 120 w else 80
                            with _ ->
                                80
                        else
                            80

                    if isInteractiveTerminal then
                        let allowPty =
                            not slot.OutputWasOverridden
                            && not Console.IsOutputRedirected

                        let colorMode =
                            match slot.EnvReader "NO_COLOR" with
                            | Some v when not (String.IsNullOrEmpty v) -> Monochrome
                            | _ -> TrueColor

                        let caps = { Colors = colorMode; SynchronizedOutput = false }

                        new TerminalRenderer (host, slot.Output, slot.Error, redactor, width, allowPty, caps, quietCommand) :> IRunRenderer
                    else
                        new PlainRenderer (slot.Output, slot.Error, redactor, width, quietCommand) :> IRunRenderer

        match slot.ObserverOpt with
        | Some obs -> new ObservingRunRenderer (baseRenderer, obs, redactor) :> IRunRenderer
        | None -> baseRenderer

    let private formatCycleMessage (redactor: Redactor) (ex: Ranvier.Dag.CycleDetected) : string =
        let rawMsg =
            match ex :> exn with
            | Ranvier.Dag.CycleDetected path when not path.IsEmpty ->
                "Dependency cycle detected: "
                + String.Join (" -> ", path)
                + " ("
                + ex.Message
                + ")"
            | _ -> ex.Message

        redactor.Mask rawMsg

    let private executeBoundNodeAsync
        (node: CompiledNode)
        (pr: ParseResult)
        (slot: InvocationSlot)
        (activeHost: BuildHost)
        (execCancelToken: CancellationToken)
        (cmdTimeoutCts: CancellationTokenSource | null)
        : Task<RunResult> =
        task {
            let startTs = activeHost.TimeProvider.GetTimestamp ()
            let effectiveWorkDir = resolveWorkDir node.EffectiveMeta

            let effectiveCacheDir =
                resolveEffectiveCacheDir effectiveWorkDir node.EffectiveMeta activeHost.CacheDir node.Spec.HasDiskCache

            let bypassDiskCache = isNoCacheActive node pr
            let useJson = isJsonActive node pr slot.EnvReader

            try
                if isExplainActive node pr then
                    let redactor = Redactor ()

                    let subInfos =
                        node.CompiledSubs
                        |> List.filter (fun s -> not s.Spec.Hidden)
                        |> List.map (fun s -> { Name = s.DisplayName; Description = s.EffectiveMeta.Description })

                    let actionStaticOpt =
                        match node.Spec.Payload with
                        | ActionPayload plan -> ValueSome plan.StaticCommands
                        | _ -> ValueNone

                    let explainSpec: ExplainCommandSpec =
                        { Name = node.DisplayName
                          Description = node.EffectiveMeta.Description
                          Kind = node.Spec.Kind
                          WorkDir = effectiveWorkDir
                          EffectiveCacheDir = effectiveCacheDir
                          BaseEnv = buildEnvOverlay node.EffectiveMeta.Env
                          InheritedEnv = node.EffectiveMeta.Env
                          BypassDiskCache = bypassDiskCache
                          ConsumerSymbols = node.Spec.ConsumerSymbols
                          AllSymbols = node.Spec.ConsumerSymbols
                          Subcommands = subInfos
                          ActionStaticCommands = actionStaticOpt
                          Stages = node.Spec.Stages }

                    let explainDoc, actionCmdsOpt = Explain.buildExplain activeHost pr redactor explainSpec

                    if useJson then
                        let encoded = WireJson.encodeIndented ExplainDoc.codec explainDoc
                        slot.Output.WriteLine (encoded)
                    else
                        let text = Explain.formatText redactor explainDoc subInfos actionCmdsOpt
                        slot.Output.Write (text)

                    slot.Output.Flush ()
                    let elapsed = activeHost.TimeProvider.GetElapsedTime (startTs)

                    return { ExitCode = 0; Outcome = Succeeded; Elapsed = elapsed; Reports = []; Timings = [] }
                else
                    match node.Spec.Payload with
                    | GroupPayload _ ->
                        slot.Error.WriteLine ($"Error: Command '{node.DisplayName}' requires a subcommand.")

                        let visibleSubs =
                            node.CompiledSubs
                            |> List.filter (fun s -> not s.Spec.Hidden)

                        if not visibleSubs.IsEmpty then
                            slot.Error.WriteLine ("Subcommands:")

                            for sub in visibleSubs do
                                match sub.EffectiveMeta.Description with
                                | Some d when not (String.IsNullOrWhiteSpace d) -> slot.Error.WriteLine ($"  {sub.DisplayName} - {d}")
                                | _ -> slot.Error.WriteLine ($"  {sub.DisplayName}")

                        slot.Error.Flush ()
                        let elapsed = activeHost.TimeProvider.GetElapsedTime (startTs)

                        return { ExitCode = 2; Outcome = Failed; Elapsed = elapsed; Reports = []; Timings = [] }

                    | ActionPayload plan ->
                        let redactor = Redactor ()
                        let dummyBuilder = Ranvier.Dag.SnapshotBuilder ()

                        for sym in node.Spec.ConsumerSymbols do
                            sym.PopulateSnapshot pr redactor dummyBuilder

                        let isGha =
                            match slot.EnvReader "GITHUB_ACTIONS" with
                            | Some v -> String.Equals (v.Trim (), "true", StringComparison.OrdinalIgnoreCase)
                            | None -> false

                        let isQuiet =
                            node.EffectiveMeta.Quiet
                            |> ValueOption.defaultValue false

                        let sinks: ActionStreamSinks = { Output = slot.Output; Error = slot.Error; Redactor = redactor }

                        let stepRt: StepRuntime =
                            { WorkDir = effectiveWorkDir
                              BaseEnv = ValueNone
                              InheritedEnv = node.EffectiveMeta.Env
                              AcceptExitCodes =
                                node.EffectiveMeta.AcceptExitCodes
                                |> ValueOption.defaultValue [ 0 ]
                              StepTimeout = node.EffectiveMeta.StepTimeout
                              TimeProvider = activeHost.TimeProvider
                              AllowPty =
                                (not slot.OutputWasOverridden
                                 && not Console.IsOutputRedirected
                                 && not isGha),
                                ValueSome (80, 24)
                              OnStreamChunk = ValueNone
                              OnStreamLine =
                                if isQuiet then
                                    ValueNone
                                else
                                    ValueSome (fun stream line ->
                                        match stream with
                                        | Out -> slot.Output.WriteLine (redactor.Mask line)
                                        | Err -> slot.Error.WriteLine (redactor.Mask line))
                              WriteLine =
                                if isQuiet then
                                    ignore
                                else
                                    fun line -> slot.Output.WriteLine (redactor.Mask line)
                              Annotate =
                                fun ann ->
                                    if isGha then
                                        slot.Output.WriteLine (RenderFormatting.formatGhaAnnotation redactor ann)
                                    else
                                        let formatted = RenderFormatting.formatPlainAnnotation redactor ann

                                        match ann.Severity with
                                        | AnnotationSeverity.Notice -> slot.Output.WriteLine (formatted)
                                        | AnnotationSeverity.Warning
                                        | AnnotationSeverity.Error -> slot.Error.WriteLine (formatted)

                                    match slot.ObserverOpt with
                                    | Some obs -> obs.OnAnnotation ([], StepRuntime.maskAnnotation redactor ann)
                                    | None -> ()
                              Redactor = redactor
                              CancellationToken = execCancelToken }

                        let envSnapshot = StepRuntime.buildContextEnv stepRt
                        use safeOut = new RedactingTextWriter (slot.Output, redactor)
                        use safeErr = new RedactingTextWriter (slot.Error, redactor)

                        let cmdCtx: CommandContext =
                            { Out = safeOut; Err = safeErr; WorkDir = effectiveWorkDir; Env = envSnapshot; CancellationToken = execCancelToken }

                        let mutable exitCode = 0
                        let mutable outcome = Succeeded

                        try
                            try
                                let! actionRes = plan.Execute pr redactor sinks cmdCtx stepRt

                                match actionRes with
                                | Ok 0 ->
                                    exitCode <- 0
                                    outcome <- Succeeded
                                | Ok customCode ->
                                    exitCode <- customCode
                                    outcome <- Failed
                                | Error fk ->
                                    slot.Error.WriteLine (RenderFormatting.formatFailureSummary redactor fk)
                                    exitCode <- 1
                                    outcome <- Failed
                            with
                            | :? ThreadInterruptedException as tie -> ExceptionDispatchInfo.Throw tie
                            | :? Ranvier.Dag.CycleDetected as cd -> ExceptionDispatchInfo.Throw cd
                            | :? OperationCanceledException when
                                execCancelToken.IsCancellationRequested
                                || (not (isNull cmdTimeoutCts)
                                    && cmdTimeoutCts.IsCancellationRequested)
                                ->
                                exitCode <- 130
                                outcome <- Cancelled
                            | ex ->
                                slot.Error.WriteLine (redactor.Mask ex.Message)
                                exitCode <- 1
                                outcome <- Failed
                        finally
                            safeOut.Flush ()
                            safeErr.Flush ()

                        slot.Output.Flush ()
                        slot.Error.Flush ()
                        let elapsed = activeHost.TimeProvider.GetElapsedTime (startTs)

                        return { ExitCode = exitCode; Outcome = outcome; Elapsed = elapsed; Reports = []; Timings = [] }

                    | StagesPayload stages ->
                        let redactor = Redactor ()

                        let isQuiet =
                            node.EffectiveMeta.Quiet
                            |> ValueOption.defaultValue false

                        use renderer = selectStageRenderer activeHost slot redactor useJson isQuiet
                        let baseEnvOverlay = buildEnvOverlay node.EffectiveMeta.Env

                        let stageReq: StageRunRequest =
                            { Stages = stages
                              Args = Seq.empty
                              WorkDir = ValueSome effectiveWorkDir
                              EffectiveCacheDir = effectiveCacheDir
                              BaseEnv = baseEnvOverlay
                              CancellationToken = execCancelToken
                              BypassDiskCache = bypassDiskCache
                              AllowPty = renderer.AllowPty
                              InParallel = false
                              OnStageStart = ValueSome renderer.OnStageStart
                              OnStageComplete = ValueSome renderer.OnStageComplete
                              OnStageBypassed = ValueSome renderer.OnStageBypassed
                              OnStreamChunk = ValueSome renderer.OnStreamChunk
                              OnStreamLine = ValueNone
                              OnStageStreamLine = ValueSome renderer.OnStageStreamLine
                              OnCapturedFailureLine = ValueSome renderer.OnCapturedFailureLine
                              OnWriteLine = ValueSome renderer.OnWriteLine
                              OnAnnotation = ValueSome renderer.OnAnnotation }

                        let! summary = StageExecution.runWithParseResult activeHost stageReq node.Spec.ConsumerSymbols pr redactor

                        let timedOutAtCommandLevel =
                            not (isNull cmdTimeoutCts)
                            && cmdTimeoutCts.IsCancellationRequested

                        let finalOutcome =
                            if
                                timedOutAtCommandLevel
                                || execCancelToken.IsCancellationRequested
                            then
                                Cancelled
                            else
                                summary.Outcome

                        let exitCode =
                            match finalOutcome with
                            | Succeeded
                            | Cached _
                            | Skipped _ -> 0
                            | Failed -> 1
                            | Cancelled -> 130

                        let reportDoc = RunReportDoc.fromExecution exitCode finalOutcome summary.Elapsed summary.Reports summary.Redactor

                        match tryGetReportPath node pr with
                        | ValueSome reportPath -> writeReportFile reportPath effectiveWorkDir reportDoc slot.Error summary.Redactor
                        | ValueNone -> ()

                        if useJson then
                            slot.Output.WriteLine (RunReportDoc.codec.Encode reportDoc)
                        else
                            renderer.RenderSummary (summary)

                        slot.Output.Flush ()
                        slot.Error.Flush ()

                        return
                            { ExitCode = exitCode
                              Outcome = finalOutcome
                              Elapsed = summary.Elapsed
                              Reports = summary.Reports
                              Timings = summary.Timings }
            with :? Ranvier.Dag.CycleDetected as cycleEx ->
                let redactor = Redactor ()
                let dummyBuilder = Ranvier.Dag.SnapshotBuilder ()

                for sym in node.Spec.ConsumerSymbols do
                    sym.PopulateSnapshot pr redactor dummyBuilder

                slot.Error.WriteLine (formatCycleMessage redactor cycleEx)
                slot.Error.Flush ()
                let elapsed = activeHost.TimeProvider.GetElapsedTime (startTs)

                return { ExitCode = 2; Outcome = Failed; Elapsed = elapsed; Reports = []; Timings = [] }
        }

    let compileTree
        (rootSpec: Command)
        (extraRootSubs: Command list)
        (extensionOwnedSet: HashSet<Command>)
        (defaultRootNameOpt: string voption)
        (slots: ConditionalWeakTable<ParseResult, InvocationSlot>)
        : RootCommand * CompiledNode * (System.CommandLine.Command -> CompiledNode voption) =
        let nodeByScl = Dictionary<System.CommandLine.Command, CompiledNode>(HashIdentity.Reference)

        let lookupNode (cmd: System.CommandLine.Command) : CompiledNode voption =
            let mutable hit = Unchecked.defaultof<CompiledNode>

            if nodeByScl.TryGetValue (cmd, &hit) then
                ValueSome hit
            else
                ValueNone

        let schemaAction = SchemaOptionAction (slots, lookupNode)

        let inheritFromParent (parent: CommandMeta) (child: CommandMeta) : CommandMeta =
            let mergedEnv =
                child.Env
                |> Map.fold (fun acc k v -> Map.add k v acc) parent.Env

            let mergedWorkDir =
                match parent.WorkDir, child.WorkDir with
                | _, ValueNone -> parent.WorkDir
                | ValueNone, ValueSome r -> ValueSome r
                | ValueSome l, ValueSome r ->
                    if Path.IsPathRooted r then
                        ValueSome r
                    else
                        ValueSome (Path.Combine (l, r))

            { CliName = child.CliName
              Description = child.Description
              Aliases = child.Aliases
              Hidden = child.Hidden
              CacheDir =
                if child.CacheDir.IsSome then
                    child.CacheDir
                else
                    parent.CacheDir
              WorkDir = mergedWorkDir
              Env = mergedEnv
              Timeout =
                if child.Timeout.IsSome then
                    child.Timeout
                else
                    parent.Timeout
              StepTimeout =
                if child.StepTimeout.IsSome then
                    child.StepTimeout
                else
                    parent.StepTimeout
              AcceptExitCodes =
                if child.AcceptExitCodes.IsSome then
                    child.AcceptExitCodes
                else
                    parent.AcceptExitCodes
              Quiet = if child.Quiet.IsSome then child.Quiet else parent.Quiet
              ReservedSymbols = child.ReservedSymbols
              Extensions = child.Extensions }

        let rec buildNode
            (isRoot: bool)
            (parentPath: string list)
            (parentExtensionOwned: bool)
            (inheritedMeta: CommandMeta)
            (inheritedRecursiveFlags: HashSet<string>)
            (inheritedRecursiveSymbols: HashSet<Symbol>)
            (spec: Command)
            : CompiledNode =
            let effectiveMeta =
                if isRoot then
                    spec.Meta
                else
                    inheritFromParent inheritedMeta spec.Meta

            let isExtOwned =
                parentExtensionOwned
                || extensionOwnedSet.Contains (spec)
            let currentPath = if isRoot then [] else parentPath @ [ spec.Name ]

            let sclCmd: System.CommandLine.Command =
                if isRoot then
                    let rc = RootCommand (defaultArg effectiveMeta.Description "")

                    for a in spec.Aliases do
                        if not (rc.Aliases.Contains a) then
                            rc.Aliases.Add (a)

                    rc :> System.CommandLine.Command
                else
                    let sub = System.CommandLine.Command (spec.Name, defaultArg effectiveMeta.Description "")

                    sub.Hidden <- effectiveMeta.Hidden

                    for a in spec.Aliases do
                        if
                            not (String.Equals (a, spec.Name, StringComparison.Ordinal))
                            && not (sub.Aliases.Contains a)
                        then
                            sub.Aliases.Add (a)

                    sub

            let nextRecursiveSymbols = HashSet<Symbol>(inheritedRecursiveSymbols, HashIdentity.Reference)

            for sym in spec.ConsumerSymbols do
                match sym.Symbol with
                | :? Option as opt ->
                    if not (inheritedRecursiveSymbols.Contains sym.Symbol) then
                        sclCmd.Options.Add (opt)

                    if opt.Recursive then
                        nextRecursiveSymbols.Add (sym.Symbol) |> ignore
                | :? Argument as arg -> sclCmd.Arguments.Add (arg)
                | _ -> ()

            let claimedFlags = collectClaimedFlags spec.ConsumerSymbols inheritedRecursiveFlags

            let nextRecursiveFlags = collectRecursiveFlags spec.ConsumerSymbols inheritedRecursiveFlags

            let builtInSymbols = ResizeArray<RegisteredSymbol>()

            let schemaOpt =
                if claimedFlags.Contains ("--schema") then
                    ValueNone
                else
                    let opt, reg = makeBuiltInFlagOptionWithArity ArgumentArity.Zero "--schema" "Print JSON command schema and exit 0"

                    opt.Action <- schemaAction
                    sclCmd.Options.Add (opt)
                    builtInSymbols.Add (reg)
                    ValueSome opt

            let explainOpt =
                if claimedFlags.Contains ("--explain") then
                    ValueNone
                else
                    let opt, reg = makeBuiltInFlagOption "--explain" "Print side-effect-free execution plan and exit 0"

                    sclCmd.Options.Add (opt)
                    builtInSymbols.Add (reg)
                    ValueSome opt

            let jsonOpt =
                if claimedFlags.Contains ("--json") then
                    ValueNone
                else
                    let opt, reg = makeBuiltInFlagOption "--json" "Emit machine-readable JSON output"
                    sclCmd.Options.Add (opt)
                    builtInSymbols.Add (reg)
                    ValueSome opt

            let reportOpt =
                if
                    spec.Kind <> CommandKind.Stages
                    || claimedFlags.Contains ("--report")
                then
                    ValueNone
                else
                    let opt, reg = makeBuiltInReportOption ()
                    sclCmd.Options.Add (opt)
                    builtInSymbols.Add (reg)
                    ValueSome opt

            let noCacheOpt =
                if
                    spec.Kind <> CommandKind.Stages
                    || not spec.HasDiskCache
                    || claimedFlags.Contains ("--no-cache")
                then
                    ValueNone
                else
                    let opt, reg = makeBuiltInFlagOption "--no-cache" "Bypass reading persistent disk cache entries and refresh stamps"

                    sclCmd.Options.Add (opt)
                    builtInSymbols.Add (reg)
                    ValueSome opt

            let childSpecs =
                match spec.Payload with
                | GroupPayload subs -> subs
                | _ -> if isRoot then extraRootSubs else []

            let childNodes =
                childSpecs
                |> List.map (fun childSpec ->
                    let compiledChild = buildNode false currentPath isExtOwned effectiveMeta nextRecursiveFlags nextRecursiveSymbols childSpec

                    sclCmd.Subcommands.Add (compiledChild.SclCommand)
                    compiledChild)

            let displayName =
                if isRoot then
                    match effectiveMeta.CliName with
                    | ValueSome custom -> custom
                    | ValueNone ->
                        match defaultRootNameOpt with
                        | ValueSome scriptFile -> scriptFile
                        | ValueNone ->
                            if String.IsNullOrWhiteSpace sclCmd.Name then
                                spec.Name
                            else
                                sclCmd.Name
                else
                    spec.Name

            let builtIns =
                { SchemaOpt = schemaOpt
                  ExplainOpt = explainOpt
                  JsonOpt = jsonOpt
                  ReportOpt = reportOpt
                  NoCacheOpt = noCacheOpt
                  BuiltInSymbols = List.ofSeq builtInSymbols }

            let allSyms = Input.unionSymbols [ spec.ConsumerSymbols; builtIns.BuiltInSymbols ]

            let compiled =
                { Spec = spec
                  EffectiveMeta = effectiveMeta
                  DisplayName = displayName
                  CommandPath = currentPath
                  IsExtensionOwned = isExtOwned
                  SclCommand = sclCmd
                  BuiltIns = builtIns
                  AllSymbols = allSyms
                  CompiledSubs = childNodes }

            sclCmd.Action <- BoundNodeMarkerAction (compiled)
            nodeByScl[sclCmd] <- compiled
            compiled

        let rootCompiled =
            buildNode true [] false CommandMeta.Empty (HashSet<string>(StringComparer.Ordinal)) (HashSet<Symbol>(HashIdentity.Reference)) rootSpec

        (rootCompiled.SclCommand :?> RootCommand), rootCompiled, lookupNode

    let private validateArgSequence (args: seq<string>) : string[] =
        if isNull (box args) then
            raise (ArgumentNullException (nameof args))

        let argArray = Seq.toArray args

        for a in argArray do
            if isNull a then
                raise (ArgumentNullException (nameof args, "CLI argument sequence cannot contain null elements."))

        argArray

    let explainCompiled
        (rootCommand: RootCommand)
        (lookupNode: System.CommandLine.Command -> CompiledNode voption)
        (args: seq<string>)
        (hostOpt: BuildHost option)
        (envReaderOpt: (string -> string option) option)
        : Result<ExplainDoc, int * string> =
        let argArray = validateArgSequence args

        AmbientEnvReader.withReader envReaderOpt (fun () ->
            let pr = rootCommand.Parse (argArray)

            if
                pr.Errors.Count > 0
                || (pr.Action :? ParseErrorAction)
            then
                use outSw = new StringWriter (NewLine = "\n")
                use errSw = new StringWriter (NewLine = "\n")
                let invCfg = InvocationConfiguration ()
                invCfg.EnableDefaultExceptionHandler <- false
                invCfg.ProcessTerminationTimeout <- Nullable ()
                invCfg.Output <- outSw
                invCfg.Error <- errSw
                pr.Invoke (invCfg) |> ignore
                errSw.Flush ()
                let renderedErr = errSw.ToString().Trim()

                let fallbackMsg =
                    if not (String.IsNullOrEmpty renderedErr) then
                        renderedErr
                    else
                        String.Join ("; ", [ for e in pr.Errors -> e.Message ])

                Error (2, fallbackMsg)
            else
                let nodeOpt =
                    match pr.Action with
                    | :? BoundNodeMarkerAction as marker -> ValueSome marker.Node
                    | _ -> lookupNode pr.CommandResult.Command

                match nodeOpt with
                | ValueNone -> Error (2, "Unable to resolve command for explain.")
                | ValueSome node ->
                    let effectiveWorkDir = resolveWorkDir node.EffectiveMeta

                    let ephemeralHostOpt =
                        match hostOpt with
                        | Some _ -> None
                        | None ->
                            let cacheDirOpt = resolveEffectiveCacheDir effectiveWorkDir node.EffectiveMeta None node.Spec.HasDiskCache

                            Some (new BuildHost ({ BuildHostOptions.Default with CacheDir = cacheDirOpt }))

                    let activeHost =
                        match hostOpt with
                        | Some h -> h
                        | None -> ephemeralHostOpt.Value

                    try
                        let effectiveCacheDir =
                            resolveEffectiveCacheDir effectiveWorkDir node.EffectiveMeta activeHost.CacheDir node.Spec.HasDiskCache

                        let bypassDiskCache = isNoCacheActive node pr
                        let redactor = Redactor ()

                        let subInfos =
                            node.CompiledSubs
                            |> List.filter (fun s -> not s.Spec.Hidden)
                            |> List.map (fun s -> { Name = s.DisplayName; Description = s.EffectiveMeta.Description })

                        let actionStaticOpt =
                            match node.Spec.Payload with
                            | ActionPayload plan -> ValueSome plan.StaticCommands
                            | _ -> ValueNone

                        let explainSpec: ExplainCommandSpec =
                            { Name = node.DisplayName
                              Description = node.EffectiveMeta.Description
                              Kind = node.Spec.Kind
                              WorkDir = effectiveWorkDir
                              EffectiveCacheDir = effectiveCacheDir
                              BaseEnv = buildEnvOverlay node.EffectiveMeta.Env
                              InheritedEnv = node.EffectiveMeta.Env
                              BypassDiskCache = bypassDiskCache
                              ConsumerSymbols = node.Spec.ConsumerSymbols
                              AllSymbols = node.Spec.ConsumerSymbols
                              Subcommands = subInfos
                              ActionStaticCommands = actionStaticOpt
                              Stages = node.Spec.Stages }

                        try
                            let explainDoc, _ = Explain.buildExplain activeHost pr redactor explainSpec
                            Ok explainDoc
                        with :? Ranvier.Dag.CycleDetected as cycleEx ->
                            let dummyBuilder = Ranvier.Dag.SnapshotBuilder ()

                            for sym in node.Spec.ConsumerSymbols do
                                sym.PopulateSnapshot pr redactor dummyBuilder

                            Error (2, formatCycleMessage redactor cycleEx)
                    finally
                        match ephemeralHostOpt with
                        | Some epHost -> epHost.Dispose ()
                        | None -> ())

    let invokeCompiled
        (selfApp: CliApp)
        (extensions: ICliExtension list)
        (rootCommand: RootCommand)
        (slots: ConditionalWeakTable<ParseResult, InvocationSlot>)
        (args: seq<string>)
        (hostOpt: BuildHost option)
        (outputOpt: TextWriter option)
        (errorOpt: TextWriter option)
        (envReaderOpt: (string -> string option) option)
        (cancellationTokenOpt: CancellationToken option)
        (observerOpt: IRunObserver option)
        (bypassExtensionsOpt: bool option)
        : RunResult =
        let argArray = validateArgSequence args

        AmbientEnvReader.withReader envReaderOpt (fun () ->
            let resolvedOutput = defaultArg outputOpt Console.Out
            let resolvedError = defaultArg errorOpt Console.Error

            let resolvedEnvReader =
                defaultArg envReaderOpt (fun key ->
                    Environment.GetEnvironmentVariable key
                    |> Option.ofObj)

            let outerCt = defaultArg cancellationTokenOpt CancellationToken.None
            let bypassExt = defaultArg bypassExtensionsOpt false

            let slot: InvocationSlot =
                { HostOpt = hostOpt
                  Output = resolvedOutput
                  OutputWasOverridden = outputOpt.IsSome
                  Error = resolvedError
                  EnvReader = resolvedEnvReader
                  OuterToken = outerCt
                  ObserverOpt = observerOpt
                  Result = ValueNone }

            let invCfg = InvocationConfiguration ()
            invCfg.EnableDefaultExceptionHandler <- false
            invCfg.ProcessTerminationTimeout <- Nullable ()
            invCfg.Output <- resolvedOutput
            invCfg.Error <- resolvedError

            let pr = rootCommand.Parse (argArray)
            slots.AddOrUpdate (pr, slot)

            // 1. Check terminating options (--schema, --help, --version) before error handling
            match pr.Action with
            | :? SchemaOptionAction as schemaAct ->
                let code = schemaAct.Invoke (pr)
                resolvedOutput.Flush ()

                match slot.Result with
                | ValueSome r -> r
                | ValueNone ->
                    { ExitCode = code
                      Outcome = if code = 0 then Succeeded else Failed
                      Elapsed = TimeSpan.Zero
                      Reports = []
                      Timings = [] }

            | :? ParseErrorAction ->
                pr.Invoke (invCfg) |> ignore
                resolvedError.Flush ()

                { ExitCode = 2; Outcome = Failed; Elapsed = TimeSpan.Zero; Reports = []; Timings = [] }

            | _ when pr.Errors.Count > 0 ->
                pr.Invoke (invCfg) |> ignore
                resolvedError.Flush ()

                { ExitCode = 2; Outcome = Failed; Elapsed = TimeSpan.Zero; Reports = []; Timings = [] }

            | :? BoundNodeMarkerAction as marker ->
                let node = marker.Node

                let interceptedOpt =
                    if
                        bypassExt
                        || extensions.IsEmpty
                        || node.IsExtensionOwned
                        || node.Spec.Kind = CommandKind.Group
                        || isExplainActive node pr
                    then
                        ValueNone
                    else
                        let effectiveWorkDir = resolveWorkDir node.EffectiveMeta

                        let hostCacheDir =
                            match hostOpt with
                            | Some h -> h.CacheDir
                            | None -> None

                        let effectiveCacheDir = resolveEffectiveCacheDir effectiveWorkDir node.EffectiveMeta hostCacheDir node.Spec.HasDiskCache

                        let req: CliInvocationRequest =
                            { App = selfApp
                              MatchedCommandPath = node.CommandPath
                              Args = argArray
                              EffectiveWorkDir = effectiveWorkDir
                              EffectiveCacheDir = effectiveCacheDir
                              EnvReader = envReaderOpt
                              Output = outputOpt
                              Error = errorOpt
                              CancellationToken = outerCt }

                        let mutable rest = extensions
                        let mutable intercepted = ValueNone

                        while intercepted.IsNone && not rest.IsEmpty do
                            let ext = rest.Head
                            rest <- rest.Tail
                            intercepted <- ext.TryIntercept req

                        intercepted

                match interceptedOpt with
                | ValueSome interceptedResult ->
                    resolvedOutput.Flush ()
                    resolvedError.Flush ()
                    interceptedResult
                | ValueNone ->
                    // Run on dedicated LongRunning wait path so Thread.Interrupt on caller cancels invCts,
                    // awaits child process tree kill + finally' teardown up to InterruptTeardownGraceMs, and rethrows ThreadInterruptedException!
                    // invCts is disposed inside workerTask's own finally block so it never races against caller exit.
                    let invCts = CancellationTokenSource.CreateLinkedTokenSource (outerCt)

                    let workerTask =
                        Task.Factory
                            .StartNew(
                                (fun () ->
                                    task {
                                        try
                                            let effectiveWorkDir = resolveWorkDir node.EffectiveMeta

                                            let ephemeralHostOpt =
                                                match hostOpt with
                                                | Some _ -> None
                                                | None ->
                                                    let cacheDirOpt =
                                                        resolveEffectiveCacheDir effectiveWorkDir node.EffectiveMeta None node.Spec.HasDiskCache

                                                    Some (new BuildHost ({ BuildHostOptions.Default with CacheDir = cacheDirOpt }))

                                            let activeHost =
                                                match hostOpt with
                                                | Some h -> h
                                                | None -> ephemeralHostOpt.Value

                                            let cmdTimeoutCts =
                                                match node.EffectiveMeta.Timeout with
                                                | ValueSome budget when not (isExplainActive node pr) ->
                                                    new CancellationTokenSource (budget, activeHost.TimeProvider)
                                                | _ -> null

                                            let execLinkedCts =
                                                if isNull cmdTimeoutCts then
                                                    null
                                                else
                                                    CancellationTokenSource.CreateLinkedTokenSource (invCts.Token, cmdTimeoutCts.Token)

                                            let execToken =
                                                if isNull execLinkedCts then
                                                    invCts.Token
                                                else
                                                    execLinkedCts.Token

                                            try
                                                return! executeBoundNodeAsync node pr slot activeHost execToken cmdTimeoutCts
                                            finally
                                                if not (isNull execLinkedCts) then
                                                    execLinkedCts.Dispose ()

                                                if not (isNull cmdTimeoutCts) then
                                                    cmdTimeoutCts.Dispose ()

                                                match ephemeralHostOpt with
                                                | Some epHost -> epHost.Dispose ()
                                                | None -> ()
                                        finally
                                            invCts.Dispose ()
                                    }),
                                CancellationToken.None,
                                TaskCreationOptions.LongRunning,
                                TaskScheduler.Default
                            )
                            .Unwrap()

                    try
                        try
                            (workerTask :> Task).Wait()
                        with :? AggregateException ->
                            ()

                        workerTask.GetAwaiter().GetResult()
                    with :? ThreadInterruptedException as tie ->
                        try
                            invCts.Cancel ()
                        with :? ObjectDisposedException ->
                            ()

                        let sw = Stopwatch.StartNew ()

                        while not workerTask.IsCompleted
                              && sw.ElapsedMilliseconds < int64 InterruptTeardownGraceMs do
                            let remaining =
                                max
                                    1
                                    (InterruptTeardownGraceMs
                                     - int sw.ElapsedMilliseconds)

                            try
                                (workerTask :> Task).Wait(remaining) |> ignore
                            with
                            | :? ThreadInterruptedException
                            | :? AggregateException -> ()

                        ExceptionDispatchInfo.Throw tie
                        Unchecked.defaultof<RunResult>

            | _ ->
                // Built-in System.CommandLine actions such as HelpAction (--help) and VersionOption (--version)
                let code = pr.Invoke (invCfg)
                resolvedOutput.Flush ()
                resolvedError.Flush ()

                { ExitCode = if code = 0 then 0 else 1
                  Outcome = if code = 0 then Succeeded else Failed
                  Elapsed = TimeSpan.Zero
                  Reports = []
                  Timings = [] })

    let rec private markExtensionSubtree (target: HashSet<Command>) (cmd: Command) : unit =
        if target.Add (cmd) then
            for sub in cmd.Subcommands do
                markExtensionSubtree target sub

    let private registerClaimedCommandNames (claimed: HashSet<string>) (cmd: Command) (checkCollision: bool) : unit =
        if checkCollision then
            if not (claimed.Add (cmd.Name)) then
                raise (
                    ArgumentException (
                        "CLI extension command '"
                        + cmd.Name
                        + "' collides with an existing subcommand or alias."
                    )
                )

            for a in cmd.Aliases do
                if
                    not (String.Equals (a, cmd.Name, StringComparison.Ordinal))
                    && not (claimed.Add (a))
                then
                    raise (
                        ArgumentException (
                            "CLI extension alias '"
                            + a
                            + "' on '"
                            + cmd.Name
                            + "' collides with an existing subcommand or alias."
                        )
                    )
        else
            claimed.Add (cmd.Name) |> ignore

            for a in cmd.Aliases do
                claimed.Add (a) |> ignore

    let createApp (rootSpec: Command) (defaultRootNameOpt: string voption) : CliApp =
        let extensions = rootSpec.Meta.Extensions
        let slots = ConditionalWeakTable<ParseResult, InvocationSlot>()
        let rootEffectiveWorkDir = resolveWorkDir rootSpec.Meta

        let rootEffectiveEnv =
            StepRuntime.buildContextEnv { StepRuntime.createDefault () with WorkDir = rootEffectiveWorkDir; InheritedEnv = rootSpec.Meta.Env }

        CliApp (fun selfApp setBackend ->
            let mutable initialized = false
            let mutable compiledRootCmd: RootCommand = Unchecked.defaultof<_>
            let mutable compiledRootNode: CompiledNode = Unchecked.defaultof<_>
            let mutable compiledLookup: System.CommandLine.Command -> CompiledNode voption = fun _ -> ValueNone
            let mutable resolvedRootCacheDir: string option =
                resolveEffectiveCacheDir rootEffectiveWorkDir rootSpec.Meta None rootSpec.HasDiskCache

            let ensureInitialized () =
                if not initialized then
                    raise (InvalidOperationException ("CliApp members cannot be accessed before CLI initialization completes."))

            let backend =
                { new ICliAppBackend with
                    member _.RootCommand =
                        ensureInitialized ()
                        compiledRootCmd

                    member _.EffectiveWorkDir = rootEffectiveWorkDir

                    member _.EffectiveCacheDir =
                        ensureInitialized ()
                        resolvedRootCacheDir

                    member _.EffectiveEnv = rootEffectiveEnv

                    member _.BuildSchema(envReaderOpt) =
                        ensureInitialized ()
                        AmbientEnvReader.withReader envReaderOpt (fun () -> SchemaDoc.create (buildCommandSchema compiledRootNode))

                    member _.Explain(args, hostOpt, envReaderOpt) =
                        ensureInitialized ()
                        explainCompiled compiledRootCmd compiledLookup args hostOpt envReaderOpt

                    member _.Invoke(args, hostOpt, outputOpt, errorOpt, envReaderOpt, ctOpt, observerOpt, bypassOpt) =
                        ensureInitialized ()
                        invokeCompiled
                            selfApp
                            extensions
                            compiledRootCmd
                            slots
                            args
                            hostOpt
                            outputOpt
                            errorOpt
                            envReaderOpt
                            ctOpt
                            observerOpt
                            bypassOpt }

            setBackend backend

            let extensionOwnedSet = HashSet<Command>(HashIdentity.Reference)

            let extCommands =
                if extensions.IsEmpty then
                    []
                else
                    let getApp () = selfApp
                    let acc = ResizeArray<Command>()

                    for ext in extensions do
                        let created = ext.CreateCommands getApp

                        if isNull (box created) then
                            raise (ArgumentNullException ("CreateCommands", "CLI extension CreateCommands must not return null."))

                        for cmd in created do
                            if isNull (box cmd) then
                                raise (ArgumentNullException ("CreateCommands", "CLI extension CreateCommands cannot contain null Command entries."))

                            markExtensionSubtree extensionOwnedSet cmd
                            acc.Add (cmd)

                    List.ofSeq acc

            let effectiveRootSpec, extraRootSubs =
                if extCommands.IsEmpty then
                    rootSpec, []
                else
                    match rootSpec.Payload with
                    | GroupPayload existingSubs ->
                        let claimed = HashSet<string>(StringComparer.Ordinal)

                        for existing in existingSubs do
                            registerClaimedCommandNames claimed existing false

                        for extCmd in extCommands do
                            registerClaimedCommandNames claimed extCmd true

                        Command (rootSpec.Name, rootSpec.Meta, GroupPayload (existingSubs @ extCommands)), []
                    | ActionPayload _
                    | StagesPayload _ ->
                        let defaultMeta =
                            { CommandMeta.Empty with Description = rootSpec.Meta.Description; ReservedSymbols = rootSpec.Meta.ReservedSymbols }

                        let defaultCmd = Command ("default", defaultMeta, rootSpec.Payload)
                        let claimed = HashSet<string>(StringComparer.Ordinal)
                        registerClaimedCommandNames claimed defaultCmd false

                        for extCmd in extCommands do
                            registerClaimedCommandNames claimed extCmd true

                        rootSpec, (defaultCmd :: extCommands)

            let anyDiskCache =
                effectiveRootSpec.HasDiskCache
                || (extraRootSubs |> List.exists _.HasDiskCache)

            resolvedRootCacheDir <- resolveEffectiveCacheDir rootEffectiveWorkDir effectiveRootSpec.Meta None anyDiskCache

            let rc, rn, lookup = compileTree effectiveRootSpec extraRootSubs extensionOwnedSet defaultRootNameOpt slots
            compiledRootCmd <- rc
            compiledRootNode <- rn
            compiledLookup <- lookup
            initialized <- true)

/// Computation expression builder constructing a <c>CliApp</c> (<c>cli { ... }</c>).
[<Sealed>]
type CliAppBuilder internal (defaultNameResolver: unit -> string voption) =
    let inner = CommandBuilder ("cli")

    /// Returns an empty no-op action step.
    member _.Zero() : ActionStep =
        inner.Zero ()

    /// Completes a root <c>ActionCommand</c> returning exit code <c>0</c>.
    member _.Return(u: unit) : ActionStep =
        inner.Return (u)

    /// Completes a root <c>ActionCommand</c> returning an explicit exit status code.
    member _.Return(exitCode: int) : ActionStep =
        inner.Return (exitCode)

    /// Completes a root <c>ActionCommand</c> from a <c>Result&lt;unit, string&gt;</c>.
    member _.Return(result: Result<unit, string>) : ActionStep =
        inner.Return (result)

    /// Returns an existing <c>ActionStep</c> directly.
    member _.ReturnFrom(step: ActionStep) : ActionStep =
        inner.ReturnFrom (step)

    /// Runs a <c>Proc&lt;unit&gt;</c> computation as the root <c>ActionCommand</c>.
    member _.ReturnFrom(step: Proc<unit>) : ActionStep =
        inner.ReturnFrom (step)

    /// Runs a <c>Proc&lt;int&gt;</c> computation as the root <c>ActionCommand</c>.
    member _.ReturnFrom(step: Proc<int>) : ActionStep =
        inner.ReturnFrom (step)

    /// Runs a <c>Proc&lt;Result&lt;unit, string&gt;&gt;</c> computation as the root <c>ActionCommand</c>.
    member _.ReturnFrom(step: Proc<Result<unit, string>>) : ActionStep =
        inner.ReturnFrom (step)

    /// Yields a <c>CommandDirective</c> on the root CLI.
    member _.Yield(directive: CommandDirective) : CommandHeader =
        inner.Yield (directive)

    /// Yields a <c>StageDirective</c> on the root CLI.
    member _.Yield(directive: StageDirective) : CommandHeader =
        inner.Yield (directive)

    /// Mounts a child subcommand on the root CLI.
    member _.Yield(subcommand: Command) : GroupCommandBody =
        inner.Yield (subcommand)

    /// Mounts a list of child subcommands on the root CLI.
    member _.Yield(subcommands: Command list) : GroupCommandBody =
        inner.Yield (subcommands)

    /// Mounts a sequence of child subcommands on the root CLI.
    member _.YieldFrom(subcommands: seq<Command>) : GroupCommandBody =
        inner.YieldFrom (subcommands)

    /// Mounts a build <c>Stage</c> on the root CLI.
    member _.Yield(stage: Stage) : StageCommandBody =
        inner.Yield (stage)

    /// Mounts a list of build <c>Stage</c>s on the root CLI.
    member _.Yield(stages: Stage list) : StageCommandBody =
        inner.Yield (stages)

    /// Mounts a list of <c>PlainStage</c>s on the root CLI.
    member _.Yield(stages: PlainStage list) : StageCommandBody =
        inner.Yield (stages)

    /// Mounts a sequence of build <c>Stage</c>s on the root CLI.
    member _.YieldFrom(stages: seq<Stage>) : StageCommandBody =
        inner.YieldFrom (stages)

    /// Yields a <c>Cmd</c> step on the root CLI.
    member _.Yield(c: Cmd) : ActionStep =
        inner.Yield (c)

    /// Yields a <c>Proc&lt;unit&gt;</c> step on the root CLI.
    member _.Yield(step: Proc<unit>) : ActionStep =
        inner.Yield (step)

    /// Yields a synchronous <c>CommandContext -&gt; unit</c> handler on the root CLI.
    member _.Yield(handler: CommandContext -> unit) : ActionStep =
        inner.Yield (handler)

    /// Yields a synchronous <c>CommandContext -&gt; int</c> handler on the root CLI.
    member _.Yield(handler: CommandContext -> int) : ActionStep =
        inner.Yield (handler)

    /// Yields a synchronous <c>CommandContext -&gt; Result&lt;unit, string&gt;</c> handler on the root CLI.
    member _.Yield(handler: CommandContext -> Result<unit, string>) : ActionStep =
        inner.Yield (handler)

    /// Yields an asynchronous <c>CommandContext -&gt; Task&lt;unit&gt;</c> handler on the root CLI.
    member _.Yield(handler: CommandContext -> Task<unit>) : ActionStep =
        inner.Yield (handler)

    /// Yields an asynchronous <c>CommandContext -&gt; Task&lt;int&gt;</c> handler on the root CLI.
    member _.Yield(handler: CommandContext -> Task<int>) : ActionStep =
        inner.Yield (handler)

    /// Yields an asynchronous <c>CommandContext -&gt; Task&lt;Result&lt;unit, string&gt;&gt;</c> handler on the root CLI.
    member _.Yield(handler: CommandContext -> Task<Result<unit, string>>) : ActionStep =
        inner.Yield (handler)

    /// Yields an F# <c>Async&lt;unit&gt;</c> handler on the root CLI.
    member _.Yield(handler: CommandContext -> Async<unit>) : ActionStep =
        inner.Yield (handler)

    /// Yields an F# <c>Async&lt;int&gt;</c> handler on the root CLI.
    member _.Yield(handler: CommandContext -> Async<int>) : ActionStep =
        inner.Yield (handler)

    /// Yields an F# <c>Async&lt;Result&lt;unit, string&gt;&gt;</c> handler on the root CLI.
    member _.Yield(handler: CommandContext -> Async<Result<unit, string>>) : ActionStep =
        inner.Yield (handler)

    /// Binds a CLI <c>Input&lt;'A&gt;</c> on the root CLI.
    member _.Bind(input: Input<'A>, cont: 'A -> ActionStep) : ActionCommandBody =
        inner.Bind (input, cont)

    /// Binds <c>Command.context</c> on the root CLI.
    member _.Bind(reader: CommandContextReader, cont: CommandContext -> ActionStep) : ActionStep =
        inner.Bind (reader, cont)

    /// Binds a runtime <c>Proc&lt;'A&gt;</c> step on the root CLI.
    member _.Bind(step: Proc<'A>, cont: 'A -> ActionStep) : ActionStep =
        inner.Bind (step, cont)

    /// Merges two CLI <c>Input</c> sources via <c>let! ... and! ...</c>.
    member _.MergeSources(left: Input<'A>, right: Input<'B>) : Input<'A * 'B> =
        inner.MergeSources (left, right)

    /// Sequences two header fragments.
    member _.Combine(l: CommandHeader, r: CommandHeader) : CommandHeader =
        inner.Combine (l, r)

    /// Prepends header metadata onto a <c>GroupCommandBody</c>.
    member _.Combine(h: CommandHeader, b: GroupCommandBody) : GroupCommandBody =
        inner.Combine (h, b)

    /// Appends header metadata onto a <c>GroupCommandBody</c>.
    member _.Combine(b: GroupCommandBody, h: CommandHeader) : GroupCommandBody =
        inner.Combine (b, h)

    /// Sequences two <c>GroupCommandBody</c> fragments.
    member _.Combine(l: GroupCommandBody, r: GroupCommandBody) : GroupCommandBody =
        inner.Combine (l, r)

    /// Prepends header metadata onto a <c>StageCommandBody</c>.
    member _.Combine(h: CommandHeader, b: StageCommandBody) : StageCommandBody =
        inner.Combine (h, b)

    /// Appends header metadata onto a <c>StageCommandBody</c>.
    member _.Combine(b: StageCommandBody, h: CommandHeader) : StageCommandBody =
        inner.Combine (b, h)

    /// Sequences two <c>StageCommandBody</c> fragments.
    member _.Combine(l: StageCommandBody, r: StageCommandBody) : StageCommandBody =
        inner.Combine (l, r)

    /// Prepends header metadata onto an <c>ActionStep</c>.
    member _.Combine(h: CommandHeader, s: ActionStep) : ActionStep =
        inner.Combine (h, s)

    /// Appends header metadata onto an <c>ActionStep</c>.
    member _.Combine(s: ActionStep, h: CommandHeader) : ActionStep =
        inner.Combine (s, h)

    /// Sequences two <c>ActionStep</c> fragments.
    member _.Combine(l: ActionStep, r: ActionStep) : ActionStep =
        inner.Combine (l, r)

    /// Prepends header metadata onto an <c>ActionCommandBody</c>.
    member _.Combine(h: CommandHeader, b: ActionCommandBody) : ActionCommandBody =
        inner.Combine (h, b)

    /// Iterates over subcommand items on the root CLI.
    member _.For(items: seq<'A>, body: 'A -> GroupCommandBody) : GroupCommandBody =
        inner.For (items, body)

    /// Iterates over stage items on the root CLI.
    member _.For(items: seq<'A>, body: 'A -> StageCommandBody) : StageCommandBody =
        inner.For (items, body)

    /// Iterates sequentially inside a root <c>ActionStep</c>.
    member _.For(items: seq<'A>, body: 'A -> ActionStep) : ActionStep =
        inner.For (items, body)

    /// Ensures cleanup executes when a root <c>ActionStep</c> exits.
    member _.TryFinally(body: ActionStep, compensation: unit -> unit) : ActionStep =
        inner.TryFinally (body, compensation)

    /// Disposes an <c>IDisposable</c> resource when a root <c>ActionStep</c> exits.
    member _.Using<'D when 'D :> IDisposable>(r: 'D, body: 'D -> ActionStep) : ActionStep =
        inner.Using (r, body)

    /// Delays a <c>CommandHeader</c>.
    member _.Delay(t: unit -> CommandHeader) : CommandHeader =
        inner.Delay (t)

    /// Delays a <c>GroupCommandBody</c>.
    member _.Delay(t: unit -> GroupCommandBody) : GroupCommandBody =
        inner.Delay (t)

    /// Delays a <c>StageCommandBody</c>.
    member _.Delay(t: unit -> StageCommandBody) : StageCommandBody =
        inner.Delay (t)

    /// Delays an <c>ActionStep</c>.
    member _.Delay(t: unit -> ActionStep) : ActionStep =
        inner.Delay (t)

    /// Delays an <c>ActionCommandBody</c>.
    member _.Delay(t: unit -> ActionCommandBody) : ActionCommandBody =
        inner.Delay (t)

    /// Finalizes a header-only root CLI into a <c>CliApp</c>.
    member _.Run(h: CommandHeader) : CliApp =
        CliCompilation.createApp (inner.Run (h)) (defaultNameResolver ())

    /// Finalizes a group root CLI into a <c>CliApp</c>.
    member _.Run(b: GroupCommandBody) : CliApp =
        CliCompilation.createApp (inner.Run (b)) (defaultNameResolver ())

    /// Finalizes a stage-pipeline root CLI into a <c>CliApp</c>.
    member _.Run(b: StageCommandBody) : CliApp =
        CliCompilation.createApp (inner.Run (b)) (defaultNameResolver ())

    /// Finalizes an unbound root action CLI into a <c>CliApp</c>.
    member _.Run(s: ActionStep) : CliApp =
        CliCompilation.createApp (inner.Run (s)) (defaultNameResolver ())

    /// Finalizes an input-bound root action CLI into a <c>CliApp</c>.
    member _.Run(b: ActionCommandBody) : CliApp =
        CliCompilation.createApp (inner.Run (b)) (defaultNameResolver ())

/// Computation expression builder constructing and immediately invoking a CLI returning its <c>int</c> exit code.
[<Sealed>]
type RunCliBuilder internal (resolveArgsAndName: unit -> string[] * string voption) =
    let cliBuilder = CliAppBuilder (fun () -> snd (resolveArgsAndName ()))

    /// Returns an empty no-op action step.
    member _.Zero() : ActionStep =
        cliBuilder.Zero ()

    /// Completes a root <c>ActionCommand</c> returning exit code <c>0</c>.
    member _.Return(u: unit) : ActionStep =
        cliBuilder.Return (u)

    /// Completes a root <c>ActionCommand</c> returning an explicit exit status code.
    member _.Return(exitCode: int) : ActionStep =
        cliBuilder.Return (exitCode)

    /// Completes a root <c>ActionCommand</c> from a <c>Result&lt;unit, string&gt;</c>.
    member _.Return(result: Result<unit, string>) : ActionStep =
        cliBuilder.Return (result)

    /// Returns an existing <c>ActionStep</c> directly.
    member _.ReturnFrom(step: ActionStep) : ActionStep =
        cliBuilder.ReturnFrom (step)

    /// Runs a <c>Proc&lt;unit&gt;</c> computation as the root <c>ActionCommand</c>.
    member _.ReturnFrom(step: Proc<unit>) : ActionStep =
        cliBuilder.ReturnFrom (step)

    /// Runs a <c>Proc&lt;int&gt;</c> computation as the root <c>ActionCommand</c>.
    member _.ReturnFrom(step: Proc<int>) : ActionStep =
        cliBuilder.ReturnFrom (step)

    /// Runs a <c>Proc&lt;Result&lt;unit, string&gt;&gt;</c> computation as the root <c>ActionCommand</c>.
    member _.ReturnFrom(step: Proc<Result<unit, string>>) : ActionStep =
        cliBuilder.ReturnFrom (step)

    /// Yields a <c>CommandDirective</c> on the root CLI.
    member _.Yield(directive: CommandDirective) : CommandHeader =
        cliBuilder.Yield (directive)

    /// Yields a <c>StageDirective</c> on the root CLI.
    member _.Yield(directive: StageDirective) : CommandHeader =
        cliBuilder.Yield (directive)

    /// Mounts a child subcommand on the root CLI.
    member _.Yield(subcommand: Command) : GroupCommandBody =
        cliBuilder.Yield (subcommand)

    /// Mounts a list of child subcommands on the root CLI.
    member _.Yield(subcommands: Command list) : GroupCommandBody =
        cliBuilder.Yield (subcommands)

    /// Mounts a sequence of child subcommands on the root CLI.
    member _.YieldFrom(subcommands: seq<Command>) : GroupCommandBody =
        cliBuilder.YieldFrom (subcommands)

    /// Mounts a build <c>Stage</c> on the root CLI.
    member _.Yield(stage: Stage) : StageCommandBody =
        cliBuilder.Yield (stage)

    /// Mounts a list of build <c>Stage</c>s on the root CLI.
    member _.Yield(stages: Stage list) : StageCommandBody =
        cliBuilder.Yield (stages)

    /// Mounts a list of <c>PlainStage</c>s on the root CLI.
    member _.Yield(stages: PlainStage list) : StageCommandBody =
        cliBuilder.Yield (stages)

    /// Mounts a sequence of build <c>Stage</c>s on the root CLI.
    member _.YieldFrom(stages: seq<Stage>) : StageCommandBody =
        cliBuilder.YieldFrom (stages)

    /// Yields a <c>Cmd</c> step on the root CLI.
    member _.Yield(c: Cmd) : ActionStep =
        cliBuilder.Yield (c)

    /// Yields a <c>Proc&lt;unit&gt;</c> step on the root CLI.
    member _.Yield(step: Proc<unit>) : ActionStep =
        cliBuilder.Yield (step)

    /// Yields a synchronous <c>CommandContext -&gt; unit</c> handler on the root CLI.
    member _.Yield(handler: CommandContext -> unit) : ActionStep =
        cliBuilder.Yield (handler)

    /// Yields a synchronous <c>CommandContext -&gt; int</c> handler on the root CLI.
    member _.Yield(handler: CommandContext -> int) : ActionStep =
        cliBuilder.Yield (handler)

    /// Yields a synchronous <c>CommandContext -&gt; Result&lt;unit, string&gt;</c> handler on the root CLI.
    member _.Yield(handler: CommandContext -> Result<unit, string>) : ActionStep =
        cliBuilder.Yield (handler)

    /// Yields an asynchronous <c>CommandContext -&gt; Task&lt;unit&gt;</c> handler on the root CLI.
    member _.Yield(handler: CommandContext -> Task<unit>) : ActionStep =
        cliBuilder.Yield (handler)

    /// Yields an asynchronous <c>CommandContext -&gt; Task&lt;int&gt;</c> handler on the root CLI.
    member _.Yield(handler: CommandContext -> Task<int>) : ActionStep =
        cliBuilder.Yield (handler)

    /// Yields an asynchronous <c>CommandContext -&gt; Task&lt;Result&lt;unit, string&gt;&gt;</c> handler on the root CLI.
    member _.Yield(handler: CommandContext -> Task<Result<unit, string>>) : ActionStep =
        cliBuilder.Yield (handler)

    /// Yields an F# <c>Async&lt;unit&gt;</c> handler on the root CLI.
    member _.Yield(handler: CommandContext -> Async<unit>) : ActionStep =
        cliBuilder.Yield (handler)

    /// Yields an F# <c>Async&lt;int&gt;</c> handler on the root CLI.
    member _.Yield(handler: CommandContext -> Async<int>) : ActionStep =
        cliBuilder.Yield (handler)

    /// Yields an F# <c>Async&lt;Result&lt;unit, string&gt;&gt;</c> handler on the root CLI.
    member _.Yield(handler: CommandContext -> Async<Result<unit, string>>) : ActionStep =
        cliBuilder.Yield (handler)

    /// Binds a CLI <c>Input&lt;'A&gt;</c> on the root CLI.
    member _.Bind(input: Input<'A>, cont: 'A -> ActionStep) : ActionCommandBody =
        cliBuilder.Bind (input, cont)

    /// Binds <c>Command.context</c> on the root CLI.
    member _.Bind(reader: CommandContextReader, cont: CommandContext -> ActionStep) : ActionStep =
        cliBuilder.Bind (reader, cont)

    /// Binds a runtime <c>Proc&lt;'A&gt;</c> step on the root CLI.
    member _.Bind(step: Proc<'A>, cont: 'A -> ActionStep) : ActionStep =
        cliBuilder.Bind (step, cont)

    /// Merges two CLI <c>Input</c> sources via <c>let! ... and! ...</c>.
    member _.MergeSources(left: Input<'A>, right: Input<'B>) : Input<'A * 'B> =
        cliBuilder.MergeSources (left, right)

    /// Sequences two header fragments.
    member _.Combine(l: CommandHeader, r: CommandHeader) : CommandHeader =
        cliBuilder.Combine (l, r)

    /// Prepends header metadata onto a <c>GroupCommandBody</c>.
    member _.Combine(h: CommandHeader, b: GroupCommandBody) : GroupCommandBody =
        cliBuilder.Combine (h, b)

    /// Appends header metadata onto a <c>GroupCommandBody</c>.
    member _.Combine(b: GroupCommandBody, h: CommandHeader) : GroupCommandBody =
        cliBuilder.Combine (b, h)

    /// Sequences two <c>GroupCommandBody</c> fragments.
    member _.Combine(l: GroupCommandBody, r: GroupCommandBody) : GroupCommandBody =
        cliBuilder.Combine (l, r)

    /// Prepends header metadata onto a <c>StageCommandBody</c>.
    member _.Combine(h: CommandHeader, b: StageCommandBody) : StageCommandBody =
        cliBuilder.Combine (h, b)

    /// Appends header metadata onto a <c>StageCommandBody</c>.
    member _.Combine(b: StageCommandBody, h: CommandHeader) : StageCommandBody =
        cliBuilder.Combine (b, h)

    /// Sequences two <c>StageCommandBody</c> fragments.
    member _.Combine(l: StageCommandBody, r: StageCommandBody) : StageCommandBody =
        cliBuilder.Combine (l, r)

    /// Prepends header metadata onto an <c>ActionStep</c>.
    member _.Combine(h: CommandHeader, s: ActionStep) : ActionStep =
        cliBuilder.Combine (h, s)

    /// Appends header metadata onto an <c>ActionStep</c>.
    member _.Combine(s: ActionStep, h: CommandHeader) : ActionStep =
        cliBuilder.Combine (s, h)

    /// Sequences two <c>ActionStep</c> fragments.
    member _.Combine(l: ActionStep, r: ActionStep) : ActionStep =
        cliBuilder.Combine (l, r)

    /// Prepends header metadata onto an <c>ActionCommandBody</c>.
    member _.Combine(h: CommandHeader, b: ActionCommandBody) : ActionCommandBody =
        cliBuilder.Combine (h, b)

    /// Iterates over subcommand items on the root CLI.
    member _.For(items: seq<'A>, body: 'A -> GroupCommandBody) : GroupCommandBody =
        cliBuilder.For (items, body)

    /// Iterates over stage items on the root CLI.
    member _.For(items: seq<'A>, body: 'A -> StageCommandBody) : StageCommandBody =
        cliBuilder.For (items, body)

    /// Iterates sequentially inside a root <c>ActionStep</c>.
    member _.For(items: seq<'A>, body: 'A -> ActionStep) : ActionStep =
        cliBuilder.For (items, body)

    /// Ensures cleanup executes when a root <c>ActionStep</c> exits.
    member _.TryFinally(body: ActionStep, compensation: unit -> unit) : ActionStep =
        cliBuilder.TryFinally (body, compensation)

    /// Disposes an <c>IDisposable</c> resource when a root <c>ActionStep</c> exits.
    member _.Using<'D when 'D :> IDisposable>(r: 'D, body: 'D -> ActionStep) : ActionStep =
        cliBuilder.Using (r, body)

    /// Delays a <c>CommandHeader</c>.
    member _.Delay(t: unit -> CommandHeader) : CommandHeader =
        cliBuilder.Delay (t)

    /// Delays a <c>GroupCommandBody</c>.
    member _.Delay(t: unit -> GroupCommandBody) : GroupCommandBody =
        cliBuilder.Delay (t)

    /// Delays a <c>StageCommandBody</c>.
    member _.Delay(t: unit -> StageCommandBody) : StageCommandBody =
        cliBuilder.Delay (t)

    /// Delays an <c>ActionStep</c>.
    member _.Delay(t: unit -> ActionStep) : ActionStep =
        cliBuilder.Delay (t)

    /// Delays an <c>ActionCommandBody</c>.
    member _.Delay(t: unit -> ActionCommandBody) : ActionCommandBody =
        cliBuilder.Delay (t)

    /// Builds and executes a header-only root CLI returning its exit code.
    member _.Run(h: CommandHeader) : int =
        let argv, nameOpt = resolveArgsAndName ()
        (CliCompilation.createApp (CommandBuilder("cli").Run(h)) nameOpt).Invoke(argv).ExitCode

    /// Builds and executes a group root CLI returning its exit code.
    member _.Run(b: GroupCommandBody) : int =
        let argv, nameOpt = resolveArgsAndName ()
        (CliCompilation.createApp (CommandBuilder("cli").Run(b)) nameOpt).Invoke(argv).ExitCode

    /// Builds and executes a stage-pipeline root CLI returning its exit code.
    member _.Run(b: StageCommandBody) : int =
        let argv, nameOpt = resolveArgsAndName ()
        (CliCompilation.createApp (CommandBuilder("cli").Run(b)) nameOpt).Invoke(argv).ExitCode

    /// Builds and executes an unbound root action CLI returning its exit code.
    member _.Run(s: ActionStep) : int =
        let argv, nameOpt = resolveArgsAndName ()
        (CliCompilation.createApp (CommandBuilder("cli").Run(s)) nameOpt).Invoke(argv).ExitCode

    /// Builds and executes an input-bound root action CLI returning its exit code.
    member _.Run(b: ActionCommandBody) : int =
        let argv, nameOpt = resolveArgsAndName ()
        (CliCompilation.createApp (CommandBuilder("cli").Run(b)) nameOpt).Invoke(argv).ExitCode

/// Auto-opened computation expression builders for <c>command</c>, <c>cli</c>, <c>runCli</c>, and <c>runScriptCli</c>.
[<AutoOpen>]
module CliSyntax =
    /// Builds a named CLI <c>Command</c> (<c>Group</c>, <c>Action</c>, or <c>Stages</c>).
    let command (name: string) : CommandBuilder =
        CommandBuilder (name)

    /// Builds a reusable <c>CliApp</c> without immediately invoking it.
    let cli: CliAppBuilder = CliAppBuilder (fun () -> Args.scriptName (Environment.GetCommandLineArgs ()))

    /// Builds and immediately invokes a <c>CliApp</c> against <c>argv</c>, returning its integer exit code.
    let runCli (argv: string seq) : RunCliBuilder =
        if isNull (box argv) then
            raise (ArgumentNullException (nameof argv))

        RunCliBuilder (fun () -> Seq.toArray argv, Args.scriptName (Environment.GetCommandLineArgs ()))

    /// Builds and immediately invokes a <c>CliApp</c> against <c>Environment.GetCommandLineArgs()</c> using <c>Args.scriptArgs</c> and defaulting the root command name via <c>Args.scriptName</c>.
    let runScriptCli: RunCliBuilder =
        RunCliBuilder (fun () ->
            let raw = Environment.GetCommandLineArgs ()
            Args.scriptArgs raw, Args.scriptName raw)
