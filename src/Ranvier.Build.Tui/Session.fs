namespace Ranvier.Build.Tui

open System
open System.Collections.Concurrent
open System.Collections.Generic
open System.Diagnostics
open System.Globalization
open System.IO
open System.Reflection
open System.Text
open System.Threading
open System.Threading.Tasks
open Ranvier
open Ranvier.Build
open Ranvier.Build.Wire
open Ranvier.Keyboard
open Ranvier.Terminal
open Ranvier.Terminal.View

/// Configuration options customizing the interactive <see cref="T:Ranvier.Build.Tui.TuiSession"/> and <c>tui</c> CLI subcommand.
type TuiOptions =
    {
        /// Subcommand name mounted onto the root CLI (<c>"tui"</c> by default).
        CommandName: string
        /// Human-readable description shown in <c>--help</c> and <c>--schema</c>.
        Description: string
        /// Policy governing when external CLI invocations attach to a running TUI socket server (<see cref="F:Ranvier.Build.Tui.TuiBridgePolicy.AiOnly"/> by default).
        BridgePolicy: TuiBridgePolicy
        /// Initial <see cref="T:Ranvier.Build.Tui.TuiTheme"/> used when no saved preference exists (<see cref="P:Ranvier.Build.Tui.TuiTheme.inherited"/> by default).
        DefaultTheme: TuiTheme
        /// Additional custom <see cref="T:Ranvier.Build.Tui.TuiTheme"/> entries appended to <see cref="P:Ranvier.Build.Tui.TuiTheme.builtIn"/>.
        AdditionalThemes: TuiTheme list
        /// Optional explicit <c>(executable, arguments)</c> override for the <c>4 Terminal</c> shell process.
        ShellOverride: (string * string list) option
        /// Optional explicit Unix domain socket file path override for testing or custom isolation.
        SocketPathOverride: string option
        /// Optional explicit entry fingerprint override compared during AI socket handshakes.
        EntryFingerprintOverride: string option
        /// Optional explicit version string displayed in the status bar (defaulting to the entry assembly version).
        VersionLabel: string option
    }

    /// Default TUI options (<c>CommandName = "tui"</c>, <c>BridgePolicy = AiOnly</c>, <c>DefaultTheme = TuiTheme.inherited</c>).
    static member Default: TuiOptions =
        { CommandName = "tui"
          Description = "Launch interactive terminal UI"
          BridgePolicy = TuiBridgePolicy.AiOnly
          DefaultTheme = TuiTheme.inherited
          AdditionalThemes = []
          ShellOverride = None
          SocketPathOverride = None
          EntryFingerprintOverride = None
          VersionLabel = None }

[<Sealed>]
type private QueuedTuiGraphDispatcher(queue: ConcurrentQueue<unit -> unit>, wake: unit -> unit) =
    interface IGraphDispatcher with
        member _.Post(drain: Action) =
            queue.Enqueue (fun () -> drain.Invoke ())
            wake ()

[<NoEquality; NoComparison>]
type private SessionSignals =
    { Viewport: Signal<struct (int * int)>
      ActiveTab: Signal<TuiTab>
      ActiveTheme: Signal<TuiTheme>
      SelectedCommand: Signal<string option>
      FilterQuery: Signal<string>
      ExpandedKeys: Signal<Set<string>>
      PreviewRev: Signal<int>
      StructureRev: Signal<int>
      SettledRunRev: Signal<int>
      Runs: Signal<TuiRunSummary array>
      SelectedRunId: Signal<int64 option>
      SelectedStageFilter: Signal<string option>
      SelectedRunOutput: Signal<OutputSnapshot>
      SelectedRunOffset: Signal<int>
      SpinnerTick: Signal<int>
      Telemetry: Signal<SystemTelemetry>
      StatusNotice: Signal<string>
      ThemePopupOpen: Signal<bool>
      ThemePopupCursor: Signal<int>
      SysPopupOpen: Signal<bool>
      ConfirmQuit: Signal<bool>
      CompactCmdDrawer: Signal<bool>
      CompactRunsDrawer: Signal<bool>
      ShellSnapshot: Signal<OutputSnapshot>
      ShellOffset: Signal<int>
      ShellExited: Signal<int voption> }

[<NoEquality; NoComparison>]
type private MutableRunRecord =
    { RunId: int64
      Origin: RemoteRunOrigin
      CommandSummary: string
      Buffer: OutputBuffer
      StageBuffers: Dictionary<string, OutputBuffer>
      StartedStageKeys: HashSet<string>
      mutable BufferWidth: int
      mutable BufferHeight: int
      mutable OutputDirty: bool
      Stages: ResizeArray<TuiStageProgressItem>
      StartTimestamp: int64
      mutable ElapsedSeconds: float
      mutable LastPublishedTenths: int64
      mutable IsRunning: bool
      mutable ExitCode: int voption
      mutable Outcome: StageOutcome voption }

module private SessionHelpers =
    let isValidStageCommandInvocation (app: CliApp) (rootSchema: CommandSchema) (rawArgs: string[]) : bool =
        let safeArgs = if isNull rawArgs then Array.empty else rawArgs
        let pr = app.RootCommand.Parse (safeArgs)

        if pr.Errors.Count > 0 || isNull pr.CommandResult then
            false
        else
            let targetCmd = pr.CommandResult.Command
            let stack = Stack<System.CommandLine.Command * CommandSchema>()
            stack.Push ((app.RootCommand :> System.CommandLine.Command, rootSchema))
            let mutable matchedKind: CommandKind voption = ValueNone

            while stack.Count > 0 && matchedKind.IsNone do
                let sclCmd, schema = stack.Pop ()

                if obj.ReferenceEquals (sclCmd, targetCmd) then
                    if
                        obj.ReferenceEquals (sclCmd, app.RootCommand)
                        && schema.Kind = CommandKind.Group
                    then
                        match
                            schema.Subcommands
                            |> List.tryFind (fun s -> String.Equals (s.Name, "default", StringComparison.Ordinal))
                        with
                        | Some defSub -> matchedKind <- ValueSome defSub.Kind
                        | None -> matchedKind <- ValueSome schema.Kind
                    else
                        matchedKind <- ValueSome schema.Kind
                else
                    for subSchema in schema.Subcommands do
                        for sclSub in sclCmd.Subcommands do
                            if String.Equals (sclSub.Name, subSchema.Name, StringComparison.Ordinal) then
                                stack.Push ((sclSub, subSchema))

            matchedKind = ValueSome CommandKind.Stages

    let formatStageBypassedLine (redactor: Redactor) (stageName: string) (outcome: StageOutcome) : string =
        let maskedName = redactor.Mask stageName

        match outcome with
        | StageOutcome.Cached MemoryCache -> "◆ " + maskedName + " — cached (memory)\n"
        | StageOutcome.Cached DiskCache -> "◆ " + maskedName + " — cached (disk)\n"
        | StageOutcome.Skipped ValueNone -> "↷ " + maskedName + " — skipped\n"
        | StageOutcome.Skipped (ValueSome reason) ->
            "↷ "
            + maskedName
            + " — skipped ("
            + redactor.Mask reason
            + ")\n"
        | StageOutcome.Cancelled -> "– " + maskedName + " — cancelled\n"
        | StageOutcome.Failed -> "✗ " + maskedName + " — failed\n"
        | StageOutcome.Succeeded -> "✓ " + maskedName + "\n"

    let formatFailureDiagnostic (redactor: Redactor) (fk: FailureKind) : string =
        BridgeHelpers.formatFailureDiagnostic redactor fk
    let resolveVersionLabel (explicitOpt: string option) : string =
        match explicitOpt with
        | Some v when not (String.IsNullOrWhiteSpace v) -> v.Trim ()
        | _ ->
            let asm =
                match Assembly.GetEntryAssembly () |> Option.ofObj with
                | Some a -> a
                | None -> typeof<TuiOptions>.Assembly

            let infoAttr = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()

            if
                not (isNull infoAttr)
                && not (String.IsNullOrWhiteSpace infoAttr.InformationalVersion)
            then
                let raw = infoAttr.InformationalVersion.Trim ()
                let plusIdx = raw.IndexOf ('+')
                if plusIdx > 0 then raw.Substring (0, plusIdx) else raw
            else
                match asm.GetName().Version |> Option.ofObj with
                | Some ver -> ver.ToString ()
                | None -> "0.1.0"

    let buildThemeCatalog (defaultTheme: TuiTheme) (additional: TuiTheme list) : TuiTheme array =
        let seen = HashSet<string>(StringComparer.OrdinalIgnoreCase)
        let acc = ResizeArray<TuiTheme>()

        for t in TuiTheme.builtIn do
            if
                not (isNull (box t))
                && not (String.IsNullOrWhiteSpace t.Id)
                && seen.Add (t.Id)
            then
                acc.Add (t)

        for t in additional do
            if
                not (isNull (box t))
                && not (String.IsNullOrWhiteSpace t.Id)
                && seen.Add (t.Id)
            then
                acc.Add (t)

        if
            not (isNull (box defaultTheme))
            && not (String.IsNullOrWhiteSpace defaultTheme.Id)
            && seen.Add (defaultTheme.Id)
        then
            acc.Add (defaultTheme)

        acc.ToArray ()

    let tryLoadSavedTheme (cacheDirOpt: string option) (catalog: TuiTheme array) : TuiTheme option =
        match cacheDirOpt with
        | None -> None
        | Some cacheDir ->
            try
                let prefsPath = Path.Combine (cacheDir, "tui-prefs.json")

                if File.Exists prefsPath then
                    let json = File.ReadAllText (prefsPath, BridgeHelpers.utf8NoBom)

                    match TuiPrefsDoc.codec.Decode json with
                    | Ok doc -> TuiTheme.tryFindById doc.ThemeId (Array.toList catalog)
                    | Error _ -> None
                else
                    None
            with _ ->
                None

    let trySaveThemePref (cacheDirOpt: string option) (themeId: string) : unit =
        match cacheDirOpt with
        | None -> ()
        | Some cacheDir ->
            try
                if not (Directory.Exists cacheDir) then
                    Directory.CreateDirectory (cacheDir) |> ignore

                let prefsPath = Path.Combine (cacheDir, "tui-prefs.json")
                let doc = TuiPrefsDoc.create themeId
                let encoded = TuiPrefsDoc.codec.Encode doc
                File.WriteAllText (prefsPath, encoded + "\n", BridgeHelpers.utf8NoBom)
            with _ ->
                ()

    let private tryFindExecutableOnPath (exeName: string) : string option =
        let pathEnv = Environment.GetEnvironmentVariable ("PATH")

        if String.IsNullOrWhiteSpace pathEnv then
            None
        else
            let dirs = pathEnv.Split (Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            let mutable i = 0
            let mutable found = None

            while i < dirs.Length && found.IsNone do
                try
                    let candidate = Path.Combine (dirs[i].Trim(), exeName)

                    if File.Exists candidate then
                        found <- Some candidate
                with _ ->
                    ()

                i <- i + 1

            found

    let resolveDefaultShell (overrideOpt: (string * string list) option) : string * string list =
        match overrideOpt with
        | Some (exe, args) when not (String.IsNullOrWhiteSpace exe) -> exe, args
        | _ ->
            if OperatingSystem.IsWindows () then
                match tryFindExecutableOnPath "pwsh.exe" with
                | Some pwsh -> pwsh, [ "-NoLogo" ]
                | None ->
                    match tryFindExecutableOnPath "powershell.exe" with
                    | Some ps -> ps, [ "-NoLogo" ]
                    | None ->
                        let comspec = Environment.GetEnvironmentVariable ("ComSpec")

                        if
                            not (String.IsNullOrWhiteSpace comspec)
                            && File.Exists comspec
                        then
                            comspec, []
                        else
                            "cmd.exe", []
            else
                let shEnv = Environment.GetEnvironmentVariable ("SHELL")

                if
                    not (String.IsNullOrWhiteSpace shEnv)
                    && File.Exists shEnv
                then
                    shEnv, []
                elif File.Exists "/bin/bash" then
                    "/bin/bash", []
                else
                    "/bin/sh", []

    let collectAllGroupKeys (items: TreeItem array) : Set<string> =
        let acc = ResizeArray<string>()
        let stack = Stack<TreeItem>()

        for i = items.Length - 1 downto 0 do
            stack.Push (items[i])

        while stack.Count > 0 do
            let cur = stack.Pop ()

            if cur.Children.Length > 0 then
                acc.Add (cur.Key)

                for j = cur.Children.Length - 1 downto 0 do
                    stack.Push (cur.Children[j])

        Set.ofSeq acc

    let envPairsToReader (pairs: (string * string)[]) : string -> string option =
        let dict = Dictionary<string, string>(BridgeHelpers.envKeyComparer)

        if not (isNull pairs) then
            for i = 0 to pairs.Length - 1 do
                let k, v = pairs[i]

                if not (isNull k) then
                    dict[k] <- if isNull v then "" else v

        fun key ->
            let mutable found = ""
            if dict.TryGetValue (key, &found) then Some found else None

    let toSummary (recItem: MutableRunRecord) : TuiRunSummary =
        { RunId = recItem.RunId
          Origin = recItem.Origin
          CommandSummary = recItem.CommandSummary
          IsRunning = recItem.IsRunning
          ExitCode = recItem.ExitCode
          Outcome = recItem.Outcome
          ElapsedSeconds = recItem.ElapsedSeconds
          Stages = recItem.Stages.ToArray () }

/// Interactive and headless terminal workspace hosting schema-driven forms, <c>--explain</c> previews, concurrent build runs, an interactive PTY shell, live themes, and the AI socket bridge.
[<Sealed>]
type TuiSession private (app: CliApp, options: TuiOptions, host: BuildHost, ownsHost: bool, initialWidth: int, initialHeight: int) =
    let uiGate = obj ()
    let uiQueue = ConcurrentQueue<unit -> unit>()
    let mutable wakeCallback: unit -> unit = ignore
    let notifyWake () =
        let cb = Volatile.Read (&wakeCallback)
        try
            cb ()
        with _ ->
            ()

    let enqueueUi (work: unit -> unit) : unit =
        uiQueue.Enqueue (work)
        notifyWake ()

    let sessionStopCts = new CancellationTokenSource ()
    let mutable disposed = 0
    let mutable shouldExit = false

    let clampedInitW = max 1 initialWidth
    let clampedInitH = max 1 initialHeight
    let mutable currentViewportW = clampedInitW
    let mutable currentViewportH = clampedInitH

    let effectiveCacheDir =
        app.EffectiveCacheDir
        |> Option.orElse host.CacheDir
    let versionLabel = SessionHelpers.resolveVersionLabel options.VersionLabel
    let telemetrySampler = SystemTelemetrySampler (app.EffectiveWorkDir, versionLabel, host.TimeProvider)

    let themeCatalog = SessionHelpers.buildThemeCatalog options.DefaultTheme options.AdditionalThemes
    let initialTheme =
        match SessionHelpers.tryLoadSavedTheme effectiveCacheDir themeCatalog with
        | Some saved -> saved
        | None -> options.DefaultTheme

    let schemaDoc = app.BuildSchema ()
    let excludedCmds =
        if String.IsNullOrWhiteSpace options.CommandName then
            Set.ofList [ "tui" ]
        else
            Set.ofList [ options.CommandName.Trim (); "tui" ]

    let formStore = CommandFormStore (schemaDoc.Command, excludedCmds)
    let initialExpandedKeys = SessionHelpers.collectAllGroupKeys (formStore.VisibleTree "")

    let resolvedSocketPath =
        match options.SocketPathOverride with
        | Some custom when not (String.IsNullOrWhiteSpace custom) -> Path.GetFullPath custom
        | _ -> TuiBridgePaths.resolveSocketPath None app.EffectiveWorkDir app.RootCommand.Name

    let socketDisplay =
        match options.BridgePolicy with
        | TuiBridgePolicy.Disabled -> "(disabled)"
        | _ -> resolvedSocketPath

    let entryFingerprint =
        match options.EntryFingerprintOverride with
        | Some fp when not (String.IsNullOrWhiteSpace fp) -> fp
        | _ -> TuiBridgePaths.computeEntryFingerprint None

    // Run tracking state (synchronized via uiGate for records; atomic counters for lock-free bridge allocations)
    let mutable nextRunId = 0L
    let inflightRunCts = ConcurrentDictionary<int64, CancellationTokenSource>()
    let inflightRunTasks = ConcurrentDictionary<int64, Task>()
    let runRecords = ResizeArray<MutableRunRecord>()
    let runById = Dictionary<int64, MutableRunRecord>()
    let emptyRunBuffer = OutputBuffer.create 80 20 10

    // Interactive 4 Terminal shell state
    let shellBuffer = OutputBuffer.create 80 20 1000
    let mutable shellWidth = 80
    let mutable shellHeight = 20
    let mutable shellDirty = true
    let shellStdoutDecoder = Encoding.UTF8.GetDecoder ()
    let shellStderrDecoder = Encoding.UTF8.GetDecoder ()
    let mutable shellSessionOpt: SubprocessSession option = None
    let mutable shellMode = SubprocessMode.Redirected
    let mutable shellWaitCts: CancellationTokenSource option = None
    let shellWriteGate = obj ()
    let mutable pendingShellWrite: Task = Task.CompletedTask
    let mutable pendingFocusTerminal = false

    let graphDispatcher = QueuedTuiGraphDispatcher (uiQueue, notifyWake) :> IGraphDispatcher
    let graph = new Graph (GraphOptions.Default.WithDispatcher (graphDispatcher))

    // Signals created on graph
    let sigs =
        graph.Run (fun () ->
            { Viewport = createSignal (struct (clampedInitW, clampedInitH))
              ActiveTab = createSignal TuiTab.ConfigureTab
              ActiveTheme = createSignal initialTheme
              SelectedCommand = createSignal formStore.DefaultSelectionKey
              FilterQuery = createSignal ""
              ExpandedKeys = createSignal initialExpandedKeys
              PreviewRev = createSignal 0
              StructureRev = createSignal 0
              SettledRunRev = createSignal 0
              Runs = createSignal ([||]: TuiRunSummary array)
              SelectedRunId = createSignal (None: int64 option)
              SelectedStageFilter = createSignal (None: string option)
              SelectedRunOutput = createSignal (OutputBuffer.snapshot 0 emptyRunBuffer)
              SelectedRunOffset = createSignal 0
              SpinnerTick = createSignal 0
              Telemetry = createSignal (telemetrySampler.Sample ())
              StatusNotice = createSignal ""
              ThemePopupOpen = createSignal false
              ThemePopupCursor = createSignal 0
              SysPopupOpen = createSignal false
              ConfirmQuit = createSignal false
              CompactCmdDrawer = createSignal false
              CompactRunsDrawer = createSignal false
              ShellSnapshot = createSignal (OutputBuffer.snapshot 0 shellBuffer)
              ShellOffset = createSignal 0
              ShellExited = createSignal (ValueNone: int voption) })

    let viewportSig = sigs.Viewport
    let activeTabSig = sigs.ActiveTab
    let activeThemeSig = sigs.ActiveTheme
    let selectedCommandSig = sigs.SelectedCommand
    let filterQuerySig = sigs.FilterQuery
    let expandedKeysSig = sigs.ExpandedKeys
    let previewRevSig = sigs.PreviewRev
    let structureRevSig = sigs.StructureRev
    let settledRunRevSig = sigs.SettledRunRev
    let runsSig = sigs.Runs
    let selectedRunIdSig = sigs.SelectedRunId
    let selectedStageFilterSig = sigs.SelectedStageFilter
    let selectedRunOutputSig = sigs.SelectedRunOutput
    let selectedRunOffsetSig = sigs.SelectedRunOffset
    let spinnerTickSig = sigs.SpinnerTick
    let telemetrySig = sigs.Telemetry
    let statusNoticeSig = sigs.StatusNotice
    let themePopupOpenSig = sigs.ThemePopupOpen
    let themePopupCursorSig = sigs.ThemePopupCursor
    let sysPopupOpenSig = sigs.SysPopupOpen
    let confirmQuitSig = sigs.ConfirmQuit
    let compactCmdDrawerSig = sigs.CompactCmdDrawer
    let compactRunsDrawerSig = sigs.CompactRunsDrawer
    let shellSnapshotSig = sigs.ShellSnapshot
    let shellOffsetSig = sigs.ShellOffset
    let shellExitedSig = sigs.ShellExited

    let mutable lastPersistedThemeId = initialTheme.Id
    let mutable lastTickStopwatch = Stopwatch.StartNew ()
    let mutable spinnerAccumMs = 0.0
    let mutable lastDisplayedRunId: int64 option = None
    let mutable lastDisplayedStageFilter: string option = None

    let publishRunsSnapshotOnGraph () =
        let arr = Array.init runRecords.Count (fun i -> SessionHelpers.toSummary runRecords[i])
        runsSig.Value <- arr

    let selectThemeOnGraph (theme: TuiTheme) =
        activeThemeSig.Value <- theme

        if not (String.Equals (theme.Id, lastPersistedThemeId, StringComparison.OrdinalIgnoreCase)) then
            lastPersistedThemeId <- theme.Id
            SessionHelpers.trySaveThemePref effectiveCacheDir theme.Id

    let sendBytesToShell (bytes: byte[]) : bool =
        if isNull bytes || bytes.Length = 0 then
            false
        else
            match shellSessionOpt with
            | Some sess when not sess.Exit.IsCompleted ->
                let copy = Array.copy bytes

                lock shellWriteGate (fun () ->
                    let prev = pendingShellWrite

                    pendingShellWrite <-
                        task {
                            try
                                do! prev
                            with _ ->
                                ()

                            try
                                do! sess.Write copy sessionStopCts.Token
                            with _ ->
                                ()
                        })

                true
            | _ -> false

    let armShellWait (sess: SubprocessSession) =
        shellWaitCts
        |> Option.iter (fun old ->
            try
                old.Cancel ()
                old.Dispose ()
            with _ ->
                ())

        let cts = CancellationTokenSource.CreateLinkedTokenSource (sessionStopCts.Token)
        shellWaitCts <- Some cts

        let rec loop () =
            if not cts.IsCancellationRequested then
                let waitTask = sess.WaitToRead cts.Token

                waitTask.ContinueWith (
                    (fun (t: Task<bool>) ->
                        notifyWake ()

                        if
                            not cts.IsCancellationRequested
                            && t.Status = TaskStatus.RanToCompletion
                            && t.Result
                        then
                            // Slight yield before re-arming if UI hasn't drained yet; Drain on UI will clear queue
                            ()),
                    cts.Token,
                    TaskContinuationOptions.None,
                    TaskScheduler.Default
                )
                |> ignore

        loop ()

    let startShellOnGraph () =
        match shellSessionOpt with
        | Some existing when not existing.Exit.IsCompleted -> ()
        | _ ->
            shellSessionOpt <- None
            shellExitedSig.Value <- ValueNone
            shellStdoutDecoder.Reset ()
            shellStderrDecoder.Reset ()
            OutputBuffer.clear shellBuffer
            shellOffsetSig.Value <- 0
            shellDirty <- true

            let exe, args = SessionHelpers.resolveDefaultShell options.ShellOverride
            let envList = [ for KeyValue (k, v) in app.EffectiveEnv -> (k, Some v) ]
            let cols = max 20 shellWidth
            let rows = max 5 shellHeight

            let baseOpts =
                { Subprocess.command exe args with
                    WorkingDirectory = Some app.EffectiveWorkDir
                    Environment = envList
                    OutputCapacity = 262144 }

            let startedOpt =
                match Subprocess.tryPseudoTerminal cols rows with
                | Some ptyMode ->
                    try
                        let s = Subprocess.start { baseOpts with Mode = ptyMode } CancellationToken.None
                        shellMode <- ptyMode
                        Some s
                    with _ ->
                        try
                            let s = Subprocess.start { baseOpts with Mode = SubprocessMode.Redirected } CancellationToken.None
                            shellMode <- SubprocessMode.Redirected
                            Some s
                        with ex ->
                            OutputBuffer.feedText ("Failed to start shell: " + ex.Message + "\n") shellBuffer
                            shellDirty <- true
                            None
                | None ->
                    try
                        let s = Subprocess.start { baseOpts with Mode = SubprocessMode.Redirected } CancellationToken.None
                        shellMode <- SubprocessMode.Redirected
                        Some s
                    with ex ->
                        OutputBuffer.feedText ("Failed to start shell: " + ex.Message + "\n") shellBuffer
                        shellDirty <- true
                        None

            match startedOpt with
            | None -> ()
            | Some sess ->
                shellSessionOpt <- Some sess
                armShellWait sess

                sess.Exit.ContinueWith (
                    (fun (_: Task<int>) -> notifyWake ()),
                    CancellationToken.None,
                    TaskContinuationOptions.None,
                    TaskScheduler.Default
                )
                |> ignore

    let drainShellOutputOnGraph () =
        match shellSessionOpt with
        | None -> ()
        | Some sess ->
            let feedDecoded (decoder: Decoder) (bytes: byte[]) (flush: bool) =
                let maxChars = Encoding.UTF8.GetMaxCharCount (bytes.Length) + 4
                let chars = Array.zeroCreate<char> maxChars
                let count = decoder.GetChars (bytes, 0, bytes.Length, chars, 0, flush)

                if count > 0 then
                    OutputBuffer.feedText (System.String (chars, 0, count)) shellBuffer
                    shellDirty <- true

            let mutable keepDraining = true
            let mutable drainedAny = false

            while keepDraining do
                let chunks = sess.Drain 65536

                if chunks.Length = 0 then
                    keepDraining <- false
                else
                    drainedAny <- true

                    for i = 0 to chunks.Length - 1 do
                        let ch = chunks[i]

                        match ch.Kind with
                        | SubprocessOutputKind.TerminalOutput ->
                            OutputBuffer.feedUtf8 ch.Bytes 0 ch.Bytes.Length shellBuffer
                            shellDirty <- true
                        | SubprocessOutputKind.StandardOutput -> feedDecoded shellStdoutDecoder ch.Bytes false
                        | SubprocessOutputKind.StandardError -> feedDecoded shellStderrDecoder ch.Bytes false

            let responses = OutputBuffer.drainResponses shellBuffer

            if responses.Length > 0 then
                sendBytesToShell responses |> ignore

            if sess.Exit.IsCompleted then
                // Drain once more after observing completion to guarantee zero lost trailing bytes
                let tailChunks = sess.Drain 65536

                for i = 0 to tailChunks.Length - 1 do
                    let ch = tailChunks[i]

                    match ch.Kind with
                    | SubprocessOutputKind.TerminalOutput -> OutputBuffer.feedUtf8 ch.Bytes 0 ch.Bytes.Length shellBuffer
                    | SubprocessOutputKind.StandardOutput -> feedDecoded shellStdoutDecoder ch.Bytes false
                    | SubprocessOutputKind.StandardError -> feedDecoded shellStderrDecoder ch.Bytes false

                feedDecoded shellStdoutDecoder [||] true
                feedDecoded shellStderrDecoder [||] true
                OutputBuffer.finish shellBuffer
                shellDirty <- true

                let exitCode =
                    if sess.Exit.IsFaulted || sess.Exit.IsCanceled then
                        1
                    else
                        sess.Exit.GetAwaiter().GetResult()

                shellExitedSig.Value <- ValueSome exitCode
                shellSessionOpt <- None
            elif drainedAny then
                // Re-arm async readiness notification for subsequent output
                match shellWaitCts with
                | Some cts when not cts.IsCancellationRequested ->
                    let wt = sess.WaitToRead cts.Token

                    wt.ContinueWith ((fun (_: Task<bool>) -> notifyWake ()), cts.Token, TaskContinuationOptions.None, TaskScheduler.Default)
                    |> ignore
                | _ -> ()

    let getOrCreateStageBufferOnGraph (recItem: MutableRunRecord) (stageKey: string) : OutputBuffer =
        let mutable existing = Unchecked.defaultof<OutputBuffer>

        if recItem.StageBuffers.TryGetValue (stageKey, &existing) then
            existing
        else
            let created = OutputBuffer.create (max 1 recItem.BufferWidth) (max 1 recItem.BufferHeight) 1000
            recItem.StageBuffers[stageKey] <- created
            created

    let feedStageChainBuffersOnGraph (recItem: MutableRunRecord) (stagePath: string list) (text: string) =
        if not stagePath.IsEmpty then
            let mutable prefix = ""

            for seg in stagePath do
                prefix <-
                    if String.IsNullOrEmpty prefix then
                        seg
                    else
                        prefix + "/" + seg
                let sb = getOrCreateStageBufferOnGraph recItem prefix
                OutputBuffer.feedText text sb

    let registerRunRecordOnGraph (runId: int64) (origin: RemoteRunOrigin) (summary: string) =
        if not (runById.ContainsKey runId) then
            let buf = OutputBuffer.create 100 24 2000

            let recItem =
                { RunId = runId
                  Origin = origin
                  CommandSummary = summary
                  Buffer = buf
                  StageBuffers = Dictionary<string, OutputBuffer>(StringComparer.Ordinal)
                  StartedStageKeys = HashSet<string>(StringComparer.Ordinal)
                  BufferWidth = 100
                  BufferHeight = 24
                  OutputDirty = true
                  Stages = ResizeArray<TuiStageProgressItem>()
                  StartTimestamp = Stopwatch.GetTimestamp ()
                  ElapsedSeconds = 0.0
                  LastPublishedTenths = 0L
                  IsRunning = true
                  ExitCode = ValueNone
                  Outcome = ValueNone }

            runRecords.Add (recItem)
            runById[runId] <- recItem
            selectedRunIdSig.Value <- Some runId
            selectedStageFilterSig.Value <- None
            selectedRunOffsetSig.Value <- 0
            publishRunsSnapshotOnGraph ()

    let appendRunOutputOnGraph (runId: int64) (stagePathOpt: string list option) (text: string) =
        let mutable recItem = Unchecked.defaultof<MutableRunRecord>

        if
            not (String.IsNullOrEmpty text)
            && runById.TryGetValue (runId, &recItem)
        then
            OutputBuffer.feedText text recItem.Buffer

            match stagePathOpt with
            | Some path when not path.IsEmpty -> feedStageChainBuffersOnGraph recItem path text
            | _ -> ()

            recItem.OutputDirty <- true

    let recordStageStartOnGraph (runId: int64) (stagePath: string list) (showHeader: bool) =
        let mutable recItem = Unchecked.defaultof<MutableRunRecord>

        if runById.TryGetValue (runId, &recItem) then
            let stageName =
                match List.tryLast stagePath with
                | Some leaf -> leaf
                | None -> "stage"

            let stageKey =
                if stagePath.IsEmpty then
                    stageName
                else
                    String.Join ("/", stagePath)

            recItem.StartedStageKeys.Add (stageKey) |> ignore
            let depth = max 0 (stagePath.Length - 1)
            let existingIdx = recItem.Stages.FindIndex (fun s -> String.Equals (s.Key, stageKey, StringComparison.Ordinal))

            let item = { Key = stageKey; Name = stageName; Depth = depth; IsRunning = true; Outcome = ValueNone; ElapsedMs = 0.0 }

            if existingIdx >= 0 then
                recItem.Stages[existingIdx] <- item
            else
                recItem.Stages.Add (item)

            if showHeader then
                let hdr = "==> " + stageKey + "\n"
                OutputBuffer.feedText hdr recItem.Buffer
                feedStageChainBuffersOnGraph recItem (if stagePath.IsEmpty then [ stageKey ] else stagePath) hdr
                recItem.OutputDirty <- true

            publishRunsSnapshotOnGraph ()

    let recordStageCompleteOnGraph
        (runId: int64)
        (stagePath: string list)
        (outcome: StageOutcome)
        (elapsedMs: float)
        (failureLines: string list)
        (bypassedLineOpt: string option)
        =
        let mutable recItem = Unchecked.defaultof<MutableRunRecord>

        if runById.TryGetValue (runId, &recItem) then
            let stageName =
                match List.tryLast stagePath with
                | Some leaf -> leaf
                | None -> "stage"

            let stageKey =
                if stagePath.IsEmpty then
                    stageName
                else
                    String.Join ("/", stagePath)

            let depth = max 0 (stagePath.Length - 1)
            let mutable idx = recItem.Stages.Count - 1
            let mutable matched = -1

            while idx >= 0 && matched < 0 do
                let cur = recItem.Stages[idx]

                if
                    cur.IsRunning
                    && String.Equals (cur.Key, stageKey, StringComparison.Ordinal)
                then
                    matched <- idx

                idx <- idx - 1

            let resolvedKey, keySegments =
                if matched >= 0 then
                    let cur = recItem.Stages[matched]
                    recItem.Stages[matched] <- { cur with IsRunning = false; Outcome = ValueSome outcome; ElapsedMs = max 0.0 elapsedMs }
                    let segs = if stagePath.IsEmpty then [ cur.Key ] else stagePath
                    cur.Key, segs
                else
                    let parentSegs =
                        if stagePath.Length > 1 then
                            stagePath |> List.take (stagePath.Length - 1)
                        else
                            []

                    let alreadyUsed = recItem.Stages.Exists (fun s -> String.Equals (s.Key, stageKey, StringComparison.Ordinal))

                    let leafSegment =
                        if alreadyUsed then
                            stageName
                            + "#"
                            + (recItem.Stages.Count + 1).ToString(CultureInfo.InvariantCulture)
                        else
                            stageName

                    let segs = parentSegs @ [ leafSegment ]
                    let uniqueKey = String.Join ("/", segs)

                    recItem.Stages.Add (
                        { Key = uniqueKey
                          Name = stageName
                          Depth = depth
                          IsRunning = false
                          Outcome = ValueSome outcome
                          ElapsedMs = max 0.0 elapsedMs }
                    )

                    uniqueKey, segs

            if
                matched < 0
                && not (recItem.StartedStageKeys.Contains resolvedKey)
            then
                match bypassedLineOpt with
                | Some bLine when not (String.IsNullOrEmpty bLine) ->
                    OutputBuffer.feedText bLine recItem.Buffer
                    feedStageChainBuffersOnGraph recItem keySegments bLine
                    recItem.OutputDirty <- true
                | _ -> ()

            for errLine in failureLines do
                if not (String.IsNullOrEmpty errLine) then
                    OutputBuffer.feedText errLine recItem.Buffer
                    feedStageChainBuffersOnGraph recItem keySegments errLine
                    recItem.OutputDirty <- true

            publishRunsSnapshotOnGraph ()

    let completeRunOnGraph (runId: int64) (exitCode: int) (outcome: StageOutcome) (elapsedSec: float) =
        let mutable recItem = Unchecked.defaultof<MutableRunRecord>

        if runById.TryGetValue (runId, &recItem) then
            recItem.IsRunning <- false
            recItem.ExitCode <- ValueSome exitCode
            recItem.Outcome <- ValueSome outcome
            recItem.ElapsedSeconds <- max 0.0 elapsedSec
            OutputBuffer.finish recItem.Buffer

            for KeyValue (_, sb) in recItem.StageBuffers do
                OutputBuffer.finish sb

            recItem.OutputDirty <- true
            settledRunRevSig.Value <- settledRunRevSig.Peek + 1
            publishRunsSnapshotOnGraph ()

    let cancelRunById (runId: int64) =
        let mutable cts = Unchecked.defaultof<CancellationTokenSource>

        if inflightRunCts.TryGetValue (runId, &cts) then
            try
                cts.Cancel ()
            with _ ->
                ()

    let cancelAllActiveRuns () =
        for KeyValue (_, cts) in inflightRunCts do
            try
                cts.Cancel ()
            with _ ->
                ()

    let launchInProcessRun
        (origin: RemoteRunOrigin)
        (args: string[])
        (commandSummary: string)
        (runRedactorOpt: Redactor option)
        (envReaderOpt: (string -> string option) option)
        (externalStreamWriterOpt: (StdStream -> string -> unit) option)
        (externalCt: CancellationToken)
        : int64 * Task<RunResult> =
        let runId = Interlocked.Increment (&nextRunId)
        let linkedCts = CancellationTokenSource.CreateLinkedTokenSource (externalCt, sessionStopCts.Token)
        inflightRunCts[runId] <- linkedCts
        let runRedactor = defaultArg runRedactorOpt (Redactor ())
        let isStageCmd = SessionHelpers.isValidStageCommandInvocation app schemaDoc.Command args

        enqueueUi (fun () -> registerRunRecordOnGraph runId origin commandSummary)

        let stageTrackGate = obj ()
        let openStagePaths = HashSet<string>(StringComparer.Ordinal)

        let observer =
            { new IRunObserver with
                member _.OnStageStarted(stagePath, mode) =
                    let showHdr =
                        match mode with
                        | QuietOutput
                        | SilentOutput -> false
                        | _ -> true

                    let maskedPath = [ for seg in stagePath -> runRedactor.Mask seg ]
                    let maskedKey = String.Join ("/", maskedPath)
                    lock stageTrackGate (fun () -> openStagePaths.Add (maskedKey) |> ignore)
                    enqueueUi (fun () -> recordStageStartOnGraph runId maskedPath showHdr)

                member _.OnStageOutput(stagePath, _, text) =
                    if not (String.IsNullOrEmpty text) then
                        let maskedPath = [ for seg in stagePath -> runRedactor.Mask seg ]
                        let maskedText = runRedactor.Mask text
                        enqueueUi (fun () -> appendRunOutputOnGraph runId (Some maskedPath) maskedText)

                member _.OnStageCompleted(stagePath, report) =
                    let maskedPath =
                        if stagePath.IsEmpty then
                            [ runRedactor.Mask report.Name ]
                        else
                            [ for seg in stagePath -> runRedactor.Mask seg ]

                    let maskedStageName =
                        match List.tryLast maskedPath with
                        | Some leaf -> leaf
                        | None -> runRedactor.Mask report.Name

                    let maskedStageKey = String.Join ("/", maskedPath)
                    lock stageTrackGate (fun () -> openStagePaths.Remove (maskedStageKey) |> ignore)

                    let bypassedLine = SessionHelpers.formatStageBypassedLine runRedactor maskedStageKey report.Outcome

                    let failureLines =
                        [ for fk in report.Failures do
                              "✗ ["
                              + maskedStageName
                              + "] "
                              + SessionHelpers.formatFailureDiagnostic runRedactor fk
                              + "\n" ]

                    enqueueUi (fun () ->
                        recordStageCompleteOnGraph runId maskedPath report.Outcome report.Elapsed.TotalMilliseconds failureLines (Some bypassedLine))

                member _.OnAnnotation(stagePath, ann) =
                    let maskedPath = [ for seg in stagePath -> runRedactor.Mask seg ]
                    let maskedMsg = runRedactor.Mask ann.Message
                    enqueueUi (fun () -> appendRunOutputOnGraph runId (Some maskedPath) ("[" + maskedMsg + "]\n")) }

        let emitChunk (stream: StdStream) (chunk: string) =
            match externalStreamWriterOpt with
            | Some sw -> sw stream chunk
            | None -> ()

            if not isStageCmd then
                let maskedChunk = runRedactor.Mask chunk
                enqueueUi (fun () -> appendRunOutputOnGraph runId None maskedChunk)
            elif
                stream = StdStream.Err
                && ((lock stageTrackGate (fun () -> openStagePaths.Count = 0))
                    || chunk.StartsWith ("Dependency cycle detected", StringComparison.Ordinal))
            then
                let maskedChunk = runRedactor.Mask chunk
                enqueueUi (fun () -> appendRunOutputOnGraph runId None maskedChunk)

        let runTask =
            Task.Run<RunResult>(
                Func<Task<RunResult>>(fun () ->
                    task {
                        let startTs = Stopwatch.GetTimestamp ()
                        use outW = new BridgeTextWriter (StdStream.Out, emitChunk)
                        use errW = new BridgeTextWriter (StdStream.Err, emitChunk)

                        try
                            let res =
                                app.Invoke (
                                    args,
                                    host = host,
                                    output = outW,
                                    error = errW,
                                    ?envReader = envReaderOpt,
                                    cancellationToken = linkedCts.Token,
                                    observer = observer,
                                    bypassExtensions = true
                                )

                            enqueueUi (fun () -> completeRunOnGraph runId res.ExitCode res.Outcome res.Elapsed.TotalSeconds)
                            return res
                        with
                        | :? OperationCanceledException when linkedCts.IsCancellationRequested ->
                            let elapsed = Stopwatch.GetElapsedTime (startTs)
                            enqueueUi (fun () -> completeRunOnGraph runId 130 StageOutcome.Cancelled elapsed.TotalSeconds)
                            return { ExitCode = 130; Outcome = StageOutcome.Cancelled; Elapsed = elapsed; Reports = []; Timings = [] }
                        | ex ->
                            let elapsed = Stopwatch.GetElapsedTime (startTs)
                            let msg = if isNull ex.Message then "Unhandled error" else ex.Message
                            emitChunk StdStream.Err (msg + "\n")
                            if isStageCmd then
                                let maskedErr = runRedactor.Mask msg
                                enqueueUi (fun () -> appendRunOutputOnGraph runId None ("✗ " + maskedErr + "\n"))
                            enqueueUi (fun () -> completeRunOnGraph runId 1 StageOutcome.Failed elapsed.TotalSeconds)
                            return { ExitCode = 1; Outcome = StageOutcome.Failed; Elapsed = elapsed; Reports = []; Timings = [] }
                    })
            )

        let trackedTask =
            (runTask :> Task)
                .ContinueWith(
                    (fun (_: Task) ->
                        let mutable removedCts = Unchecked.defaultof<CancellationTokenSource>

                        if inflightRunCts.TryRemove (runId, &removedCts) then
                            try
                                removedCts.Dispose ()
                            with _ ->
                                ()

                        let mutable removedTask = Unchecked.defaultof<Task>
                        inflightRunTasks.TryRemove (runId, &removedTask)
                        |> ignore),
                    CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default
                )

        inflightRunTasks[runId] <- trackedTask
        runId, runTask

    let bridgeHandler =
        { new ITuiBridgeHandler with
            member _.EntryFingerprint = entryFingerprint

            member _.BeginBridgedExecution(origin, commandPath, args, _cwd, env, streamWriter, ct) =
                let envReader = SessionHelpers.envPairsToReader env
                let runRedactor, redactedArgsSummary = BridgeHelpers.buildRedactedInvocationSummary app commandPath args envReader ValueNone
                let _, runTask =
                    launchInProcessRun origin args redactedArgsSummary (Some runRedactor) (Some envReader) (Some streamWriter) ct
                runTask

            member _.BeginTelemetryRun(origin, commandSummary) =
                let runId = Interlocked.Increment (&nextRunId)
                enqueueUi (fun () -> registerRunRecordOnGraph runId origin commandSummary)
                runId

            member _.OnTelemetryStageStarted(runId, stagePath) =
                enqueueUi (fun () -> recordStageStartOnGraph runId stagePath true)

            member _.OnTelemetryOutput(runId, stagePath, _stream, text) =
                let pathOpt = if stagePath.IsEmpty then None else Some stagePath
                enqueueUi (fun () -> appendRunOutputOnGraph runId pathOpt text)

            member _.OnTelemetryStageCompleted(runId, stagePath, outcome, elapsedMs, failures) =
                let cleanPath = if stagePath.IsEmpty then [ "stage" ] else stagePath

                let stageName =
                    match List.tryLast cleanPath with
                    | Some leaf -> leaf
                    | None -> "stage"

                let stageKey = String.Join ("/", cleanPath)
                let bypassedLine = SessionHelpers.formatStageBypassedLine (Redactor ()) stageKey outcome

                let failureLines =
                    [ for diag in failures do
                          if not (String.IsNullOrEmpty diag) then
                              "✗ [" + stageName + "] " + diag + "\n" ]

                enqueueUi (fun () -> recordStageCompleteOnGraph runId cleanPath outcome elapsedMs failureLines (Some bypassedLine))

            member _.OnTelemetryRunCompleted(runId, exitCode, outcome, elapsedMs) =
                enqueueUi (fun () -> completeRunOnGraph runId exitCode outcome (max 0.0 elapsedMs / 1000.0)) }

    let bridgeServerOpt =
        match options.BridgePolicy with
        | TuiBridgePolicy.Disabled -> None
        | TuiBridgePolicy.AiOnly
        | TuiBridgePolicy.AllExternal ->
            let srv = new TuiBridgeServer (resolvedSocketPath, bridgeHandler)

            if not srv.IsListening then
                enqueueUi (fun () -> statusNoticeSig.Value <- "Bridge socket already owned by another active TUI session.")

            Some srv

    let telemetryTimer =
        new Timer (
            TimerCallback (fun _ ->
                if Volatile.Read (&disposed) = 0 then
                    let snap = telemetrySampler.Sample ()
                    enqueueUi (fun () -> telemetrySig.Value <- snap)),
            null,
            TimeSpan.FromSeconds 1.0,
            TimeSpan.FromSeconds 1.0
        )

    // Mount reactive view tree
    let mounted, viewHandles =
        let switchTabOnGraph (nextTab: TuiTab) =
            activeTabSig.Value <- nextTab

            if nextTab = TuiTab.TerminalTab then
                startShellOnGraph ()
                pendingFocusTerminal <- true

        let startCurrentCommandOnGraph () =
            match selectedCommandSig.Peek with
            | None -> ()
            | Some cmdKey ->
                let synth = formStore.Synthesize schemaDoc.Command.Name cmdKey

                if not synth.ValidationErrors.IsEmpty then
                    let _, firstErr = synth.ValidationErrors.Head
                    statusNoticeSig.Value <- firstErr
                else
                    statusNoticeSig.Value <- ""
                    let runRedactor, _ =
                        BridgeHelpers.buildRedactedInvocationSummary
                            app
                            synth.CommandPath
                            synth.ExecutionArgs
                            (fun k ->
                                Environment.GetEnvironmentVariable k
                                |> Option.ofObj)
                            ValueNone
                    let maskedPreview = runRedactor.Mask synth.DisplayPreview
                    let runId, _ =
                        launchInProcessRun
                            RemoteRunOrigin.LocalTui
                            synth.ExecutionArgs
                            maskedPreview
                            (Some runRedactor)
                            None
                            None
                            CancellationToken.None
                    registerRunRecordOnGraph runId RemoteRunOrigin.LocalTui maskedPreview
                    activeTabSig.Value <- TuiTab.OutputTab

        let vm: TuiViewModel =
            { CliName = schemaDoc.Command.Name
              RootDescription = schemaDoc.Command.Description
              FormStore = formStore
              Themes = themeCatalog
              SocketPathDisplay = socketDisplay
              Viewport = viewportSig
              ActiveTab = activeTabSig
              ActiveTheme = activeThemeSig
              SelectedCommandKey = selectedCommandSig
              FilterQuery = filterQuerySig
              ExpandedTreeKeys = expandedKeysSig
              PreviewRevision = previewRevSig
              FormStructureRevision = structureRevSig
              SettledRunRevision = settledRunRevSig
              Runs = runsSig
              SelectedRunId = selectedRunIdSig
              SelectedStageFilter = selectedStageFilterSig
              SelectedRunOutput = selectedRunOutputSig
              SelectedRunHistoryOffset = selectedRunOffsetSig
              SpinnerTick = spinnerTickSig
              Telemetry = telemetrySig
              StatusNotice = statusNoticeSig
              ThemePopupOpen = themePopupOpenSig
              ThemePopupCursor = themePopupCursorSig
              SysPopupOpen = sysPopupOpenSig
              ConfirmQuitOpen = confirmQuitSig
              CompactCmdDrawerOpen = compactCmdDrawerSig
              CompactRunsDrawerOpen = compactRunsDrawerSig
              ShellSnapshot = shellSnapshotSig
              ShellHistoryOffset = shellOffsetSig
              ShellExited = shellExitedSig
              OnSelectTab = switchTabOnGraph
              OnSelectTheme =
                fun chosen ->
                    themePopupOpenSig.Value <- false
                    selectThemeOnGraph chosen
              OnToggleThemePopup =
                fun () ->
                    if themePopupOpenSig.Peek then
                        themePopupOpenSig.Value <- false
                    else
                        let curId = activeThemeSig.Peek.Id
                        let idx =
                            themeCatalog
                            |> Array.tryFindIndex (fun t -> String.Equals (t.Id, curId, StringComparison.OrdinalIgnoreCase))
                            |> Option.defaultValue 0
                        themePopupCursorSig.Value <- idx
                        themePopupOpenSig.Value <- true
              OnToggleSysPopup = fun () -> sysPopupOpenSig.Value <- not sysPopupOpenSig.Peek
              OnRunCurrentCommand = startCurrentCommandOnGraph
              OnResetCurrentCommand =
                fun () ->
                    match selectedCommandSig.Peek with
                    | Some cmdKey ->
                        formStore.ResetCommand cmdKey
                        structureRevSig.Value <- structureRevSig.Peek + 1
                        previewRevSig.Value <- previewRevSig.Peek + 1
                    | None -> ()
              OnClearField =
                fun cmdKey fieldKey ->
                    formStore.ClearField cmdKey fieldKey
                    structureRevSig.Value <- structureRevSig.Peek + 1
                    previewRevSig.Value <- previewRevSig.Peek + 1
              OnAddTokenItem =
                fun cmdKey fieldKey ->
                    formStore.UpdateField cmdKey fieldKey (function
                        | TokenList (items, defs) -> TokenList (items @ [ "" ], defs)
                        | other -> other)
                    structureRevSig.Value <- structureRevSig.Peek + 1
                    previewRevSig.Value <- previewRevSig.Peek + 1
              OnRemoveTokenItem =
                fun cmdKey fieldKey removeIdx ->
                    formStore.UpdateField cmdKey fieldKey (function
                        | TokenList (items, defs) ->
                            let next =
                                items
                                |> List.mapi (fun idx item -> idx, item)
                                |> List.choose (fun (idx, item) -> if idx = removeIdx then None else Some item)
                            TokenList (next, defs)
                        | other -> other)
                    structureRevSig.Value <- structureRevSig.Peek + 1
                    previewRevSig.Value <- previewRevSig.Peek + 1
              OnSelectRun =
                fun runId ->
                    selectedRunIdSig.Value <- Some runId
                    selectedStageFilterSig.Value <- None
                    selectedRunOffsetSig.Value <- 0
                    activeTabSig.Value <- TuiTab.OutputTab
              OnToggleStageFilter =
                fun stageKey ->
                    if selectedStageFilterSig.Peek = Some stageKey then
                        selectedStageFilterSig.Value <- None
                    else
                        selectedStageFilterSig.Value <- Some stageKey
                    selectedRunOffsetSig.Value <- 0
              OnClearStageFilter =
                fun () ->
                    selectedStageFilterSig.Value <- None
                    selectedRunOffsetSig.Value <- 0
              OnSelectRunStageFromSidebar =
                fun runId stageKey ->
                    selectedRunIdSig.Value <- Some runId
                    selectedStageFilterSig.Value <- Some stageKey
                    selectedRunOffsetSig.Value <- 0
                    activeTabSig.Value <- TuiTab.OutputTab
              OnCancelSelectedRun =
                fun () ->
                    match selectedRunIdSig.Peek with
                    | Some rid -> cancelRunById rid
                    | None ->
                        for i = runRecords.Count - 1 downto 0 do
                            if runRecords[i].IsRunning then
                                cancelRunById runRecords[i].RunId
              OnClearCompletedRuns =
                fun () ->
                    let mutable i = runRecords.Count - 1

                    while i >= 0 do
                        if not runRecords[i].IsRunning then
                            let removedId = runRecords[i].RunId
                            runById.Remove (removedId) |> ignore
                            runRecords.RemoveAt (i)

                        i <- i - 1

                    match selectedRunIdSig.Peek with
                    | Some selId when not (runById.ContainsKey selId) ->
                        selectedStageFilterSig.Value <- None
                        selectedRunIdSig.Value <-
                            if runRecords.Count > 0 then
                                Some runRecords[runRecords.Count - 1].RunId
                            else
                                None
                    | _ -> ()

                    publishRunsSnapshotOnGraph ()
              OnRestartShell =
                fun () ->
                    startShellOnGraph ()
                    pendingFocusTerminal <- true
              OnTerminalInput =
                fun ev ->
                    match shellSessionOpt with
                    | Some sess when not sess.Exit.IsCompleted ->
                        let bytes = TerminalKeys.encode shellSnapshotSig.Peek.BracketedPaste ev

                        if bytes.Length > 0 then
                            sendBytesToShell bytes |> ignore

                        match ev with
                        | Key _
                        | PasteBoundary _ -> true
                        | _ -> false
                    | _ ->
                        match ev with
                        | Key k when
                            not k.Released
                            && not k.Paste
                            && k.Key = Key.Enter
                            && shellExitedSig.Peek.IsSome
                            ->
                            startShellOnGraph ()
                            pendingFocusTerminal <- true
                            true
                        | _ -> false
              OnConfirmQuit =
                fun () ->
                    confirmQuitSig.Value <- false
                    cancelAllActiveRuns ()
                    shouldExit <- true
              OnCancelQuit = fun () -> confirmQuitSig.Value <- false
              OnRequestQuit =
                fun () ->
                    let mutable activeCnt = 0

                    for i = 0 to runRecords.Count - 1 do
                        if runRecords[i].IsRunning then
                            activeCnt <- activeCnt + 1

                    if activeCnt > 0 then
                        confirmQuitSig.Value <- true
                    else
                        shouldExit <- true
              EvaluateExplain = fun execArgs -> app.Explain (execArgs, host = host) }

        let m, h = View.mountWithState graph (fun () -> Views.buildWorkspace vm)

        // Watch direct ActiveTheme signal mutations (e.g. session.ActiveTheme.Value <- ...) so tui-prefs.json always stays synced
        graph.Run (fun () ->
            createEffect (fun () ->
                let th = activeThemeSig.Value

                if not (String.Equals (th.Id, lastPersistedThemeId, StringComparison.OrdinalIgnoreCase)) then
                    lastPersistedThemeId <- th.Id
                    SessionHelpers.trySaveThemePref effectiveCacheDir th.Id)

            createEffect (fun () ->
                if
                    activeTabSig.Value = TuiTab.TerminalTab
                    && shellSessionOpt.IsNone
                    && shellExitedSig.Peek.IsNone
                then
                    startShellOnGraph ()
                    pendingFocusTerminal <- true))

        graph.Pump () |> ignore
        m, h

    let countActiveRunsLocked () : int =
        let mutable cnt = 0

        for i = 0 to runRecords.Count - 1 do
            if runRecords[i].IsRunning then
                cnt <- cnt + 1

        cnt

    let reconcileDetachedFocusLocked () =
        match mounted.Focused with
        | Some focNode when not (Views.isNodeAttachedToRoot mounted.Root focNode) -> View.focus None mounted
        | _ -> ()

    let applyPendingTerminalFocusLocked () =
        reconcileDetachedFocusLocked ()

        if
            pendingFocusTerminal
            && activeTabSig.Peek = TuiTab.TerminalTab
        then
            match viewHandles.TerminalOutputNode with
            | Some termNode ->
                Layout.plan false mounted { X = 0; Y = 0; Width = currentViewportW; Height = currentViewportH }

                match OutputView.tryViewportSize termNode with
                | ValueSome (struct (vw, vh)) when vw > 0 && vh > 0 ->
                    if vw <> shellWidth || vh <> shellHeight then
                        shellWidth <- vw
                        shellHeight <- vh
                        OutputBuffer.resize vw vh shellBuffer
                        shellDirty <- true

                        match shellMode, shellSessionOpt with
                        | (WindowsPseudoConsole _ | PosixPseudoTerminal _), Some sess when not sess.Exit.IsCompleted ->
                            try
                                sess.Resize vw vh
                            with _ ->
                                ()
                        | _ -> ()
                | _ -> ()

                View.focus (Some termNode) mounted
                pendingFocusTerminal <- false
            | None -> pendingFocusTerminal <- false

    let drainPendingLocked () =
        if not mounted.Disposed then
            let mutable item = Unchecked.defaultof<unit -> unit>

            while uiQueue.TryDequeue (&item) do
                graph.Run item

            graph.Run (fun () -> drainShellOutputOnGraph ())
            graph.Pump () |> ignore
            applyPendingTerminalFocusLocked ()

    let syncViewportsAndSnapshotsOnGraph () =
        // 1. Advance live run timers & spinner when active runs exist
        let nowElapsed = lastTickStopwatch.Elapsed
        lastTickStopwatch.Restart ()
        let activeCnt = countActiveRunsLocked ()

        if activeCnt > 0 then
            spinnerAccumMs <- spinnerAccumMs + nowElapsed.TotalMilliseconds

            if spinnerAccumMs >= 80.0 then
                let steps = int (spinnerAccumMs / 80.0)
                spinnerAccumMs <- spinnerAccumMs - float (steps * 80)
                spinnerTickSig.Value <- (spinnerTickSig.Peek + max 1 steps) % Views.spinnerFrames.Length

            let mutable timerBucketChanged = false

            for i = 0 to runRecords.Count - 1 do
                let r = runRecords[i]

                if r.IsRunning then
                    let sec = Stopwatch.GetElapsedTime(r.StartTimestamp).TotalSeconds
                    r.ElapsedSeconds <- sec
                    let tenths = int64 (sec * 10.0)

                    if tenths <> r.LastPublishedTenths then
                        r.LastPublishedTenths <- tenths
                        timerBucketChanged <- true

            if timerBucketChanged then
                publishRunsSnapshotOnGraph ()

        // 2. Resize & publish selected run OutputBuffer
        match viewHandles.RunOutputNode with
        | Some outNode when activeTabSig.Peek = TuiTab.OutputTab ->
            match OutputView.tryViewportSize outNode with
            | ValueSome (struct (rw, rh)) when rw > 0 && rh > 0 ->
                let targetRecOpt =
                    match selectedRunIdSig.Peek with
                    | Some rid ->
                        let mutable hit = Unchecked.defaultof<MutableRunRecord>
                        if runById.TryGetValue (rid, &hit) then Some hit else None
                    | None ->
                        if runRecords.Count > 0 then
                            Some runRecords[runRecords.Count - 1]
                        else
                            None

                match targetRecOpt with
                | Some r ->
                    if rw <> r.BufferWidth || rh <> r.BufferHeight then
                        r.BufferWidth <- rw
                        r.BufferHeight <- rh
                        OutputBuffer.resize rw rh r.Buffer

                        for KeyValue (_, sb) in r.StageBuffers do
                            OutputBuffer.resize rw rh sb

                        r.OutputDirty <- true
                | None -> ()
            | _ -> ()
        | _ -> ()

        let activeRunOpt =
            match selectedRunIdSig.Peek with
            | Some rid ->
                let mutable hit = Unchecked.defaultof<MutableRunRecord>
                if runById.TryGetValue (rid, &hit) then Some hit else None
            | None ->
                if runRecords.Count > 0 then
                    Some runRecords[runRecords.Count - 1]
                else
                    None

        match activeRunOpt with
        | None ->
            if
                lastDisplayedRunId.IsSome
                || lastDisplayedStageFilter.IsSome
            then
                lastDisplayedRunId <- None
                lastDisplayedStageFilter <- None
                selectedRunOutputSig.Value <- OutputBuffer.snapshot 0 emptyRunBuffer
        | Some r ->
            let requestedOffset = selectedRunOffsetSig.Peek
            let reqFilter = selectedStageFilterSig.Peek
            let switchedRun = (lastDisplayedRunId <> Some r.RunId)
            let switchedFilter = (lastDisplayedStageFilter <> reqFilter)

            let targetBuf =
                match reqFilter with
                | Some stageKey ->
                    let mutable sb = Unchecked.defaultof<OutputBuffer>

                    if r.StageBuffers.TryGetValue (stageKey, &sb) then
                        sb
                    else
                        getOrCreateStageBufferOnGraph r stageKey
                | None -> r.Buffer

            if
                switchedRun
                || switchedFilter
                || r.OutputDirty
                || selectedRunOutputSig.Peek.ScrollOffset
                   <> requestedOffset
            then
                lastDisplayedRunId <- Some r.RunId
                lastDisplayedStageFilter <- reqFilter
                r.OutputDirty <- false
                selectedRunOutputSig.Value <- OutputBuffer.snapshot requestedOffset targetBuf

        // 3. Resize & publish 4 Terminal shell OutputBuffer
        match viewHandles.TerminalOutputNode with
        | Some termNode when activeTabSig.Peek = TuiTab.TerminalTab ->
            match OutputView.tryViewportSize termNode with
            | ValueSome (struct (tw, th)) when tw > 0 && th > 0 ->
                if tw <> shellWidth || th <> shellHeight then
                    shellWidth <- tw
                    shellHeight <- th
                    OutputBuffer.resize tw th shellBuffer
                    shellDirty <- true

                    match shellMode, shellSessionOpt with
                    | (WindowsPseudoConsole _ | PosixPseudoTerminal _), Some sess when not sess.Exit.IsCompleted ->
                        try
                            sess.Resize tw th
                        with _ ->
                            ()
                    | _ -> ()
            | _ -> ()
        | _ -> ()

        let shellReqOffset = shellOffsetSig.Peek

        if
            shellDirty
            || shellSnapshotSig.Peek.ScrollOffset
               <> shellReqOffset
        then
            shellDirty <- false
            shellSnapshotSig.Value <- OutputBuffer.snapshot shellReqOffset shellBuffer

    let isInteractiveTerminalFocusedLocked () : bool =
        activeTabSig.Peek = TuiTab.TerminalTab
        && (match shellSessionOpt with
            | Some sess when not sess.Exit.IsCompleted -> true
            | _ -> false)
        && (match viewHandles.TerminalOutputNode with
            | Some termNode -> termNode.Focused
            | None -> false)

    member internal _.SetWakeCallback(cb: unit -> unit) : unit =
        Volatile.Write (&wakeCallback, cb)

    /// Reactive <see cref="T:Ranvier.Graph"/> driving all view signals and effects for this session.
    member _.Graph: Graph = graph

    /// Warm <see cref="T:Ranvier.Build.BuildHost"/> shared across in-process TUI and bridged AI executions.
    member _.Host: BuildHost = host

    /// Reactive signal holding the currently displayed <see cref="T:Ranvier.Build.Tui.TuiTab"/>.
    member _.ActiveTab: Signal<TuiTab> = activeTabSig

    /// Reactive signal holding the active <see cref="T:Ranvier.Build.Tui.TuiTheme"/>.
    member _.ActiveTheme: Signal<TuiTheme> = activeThemeSig

    /// Reactive signal holding the currently selected command tree key, or <c>None</c> when no command exists.
    member _.SelectedCommandKey: Signal<string option> = selectedCommandSig

    /// Count of currently executing command runs across local TUI and bridged AI origins.
    member _.ActiveRunCount: int =
        if Volatile.Read (&disposed) <> 0 then
            0
        else
            lock uiGate (fun () ->
                drainPendingLocked ()
                countActiveRunsLocked ())

    /// Total count of active plus retained completed command runs currently listed in <c>RUNS</c>.
    member _.TotalRunCount: int =
        if Volatile.Read (&disposed) <> 0 then
            0
        else
            lock uiGate (fun () ->
                drainPendingLocked ()
                runRecords.Count)

    /// <c>true</c> once an explicit quit (<c>Ctrl+Q</c>) has been confirmed; never set by <c>Esc</c>.
    member _.ShouldExit: bool = lock uiGate (fun () -> shouldExit)

    /// <c>true</c> while the active-run quit confirmation modal is open.
    member _.ConfirmQuitVisible: bool = lock uiGate (fun () -> if mounted.Disposed then false else confirmQuitSig.Peek)

    /// Drains pending background updates, updates responsive viewport state, and renders tracked changes into <c>frame</c>.
    member _.RenderFrame(frame: Frame) : bool =
        if isNull (box frame) then
            raise (ArgumentNullException (nameof frame))

        if Volatile.Read (&disposed) <> 0 then
            raise (ObjectDisposedException (nameof TuiSession))

        lock uiGate (fun () ->
            if
                frame.Width <> currentViewportW
                || frame.Height <> currentViewportH
            then
                currentViewportW <- frame.Width
                currentViewportH <- frame.Height
                graph.Run (fun () -> viewportSig.Value <- struct (frame.Width, frame.Height))

            drainPendingLocked ()
            graph.Run syncViewportsAndSnapshotsOnGraph
            graph.Pump () |> ignore

            let firstChanged = Layout.renderReactive mounted frame
            // After layout arranges OutputView bounds on first frame or resize, sync PTY/OutputBuffer sizes once more if needed
            let prevShellW, prevShellH = shellWidth, shellHeight
            graph.Run syncViewportsAndSnapshotsOnGraph
            graph.Pump () |> ignore

            let secondChanged =
                if
                    shellWidth <> prevShellW
                    || shellHeight <> prevShellH
                    || mounted.Root.SubtreeDirty
                then
                    Layout.renderReactive mounted frame
                else
                    false

            applyPendingTerminalFocusLocked ()
            firstChanged || secondChanged)

    /// Dispatches a keyboard, mouse, focus, paste, or resize <see cref="T:Ranvier.Terminal.InputEvent"/> into the session.
    member this.Dispatch(event: InputEvent) : bool =
        if Volatile.Read (&disposed) <> 0 then
            raise (ObjectDisposedException (nameof TuiSession))

        lock uiGate (fun () ->
            drainPendingLocked ()

            match event with
            | Resize (struct (w, h)) ->
                let nw = max 1 w
                let nh = max 1 h
                currentViewportW <- nw
                currentViewportH <- nh
                graph.Run (fun () -> viewportSig.Value <- struct (nw, nh))
                graph.Pump () |> ignore
                View.dispatch (Resize (struct (nw, nh))) mounted
                |> ignore
                applyPendingTerminalFocusLocked ()
                true

            | Key key when not key.Released ->
                let hasCtrl =
                    (key.Modifiers &&& Modifiers.Control)
                    <> Modifiers.None
                let hasAlt =
                    (key.Modifiers &&& Modifiers.Alt)
                    <> Modifiers.None
                let noMods = key.Modifiers = Modifiers.None

                // 1. Focused 4 Terminal passthrough: ONLY Ctrl+Tab escapes to host TUI chrome; EVERY other key goes to child shell!
                if isInteractiveTerminalFocusedLocked () then
                    if not key.Paste && key.Key = Key.Tab && hasCtrl then
                        match viewHandles.EscapeFocusTarget with
                        | Some target -> View.focus (Some target) mounted
                        | None -> View.focus None mounted

                        graph.Pump () |> ignore
                        true
                    else
                        let handled = View.dispatch event mounted
                        graph.Pump () |> ignore
                        handled

                // 2. Active-run ConfirmQuitVisible modal
                elif confirmQuitSig.Peek then
                    if not key.Paste && key.Key = Key.Escape then
                        graph.Run (fun () -> confirmQuitSig.Value <- false)
                        graph.Pump () |> ignore
                        true
                    elif
                        not key.Paste
                        && (key.Key = Key.Enter
                            || (hasCtrl
                                && key.Key = Key.Character
                                && (key.Scalar = int 'q' || key.Scalar = int 'Q')))
                    then
                        graph.Run (fun () -> confirmQuitSig.Value <- false)
                        cancelAllActiveRuns ()
                        shouldExit <- true
                        graph.Pump () |> ignore
                        true
                    else
                        true

                // 3. Open Theme Changer popup keyboard navigation
                elif themePopupOpenSig.Peek && not key.Paste then
                    let count = themeCatalog.Length

                    if key.Key = Key.Escape then
                        graph.Run (fun () -> themePopupOpenSig.Value <- false)
                        graph.Pump () |> ignore
                        true
                    elif
                        hasCtrl
                        && key.Key = Key.Character
                        && (key.Scalar = int 't' || key.Scalar = int 'T')
                        && count > 0
                    then
                        let nextIdx = (themePopupCursorSig.Peek + 1) % count
                        graph.Run (fun () ->
                            themePopupCursorSig.Value <- nextIdx
                            selectThemeOnGraph themeCatalog[nextIdx])
                        graph.Pump () |> ignore
                        reconcileDetachedFocusLocked ()
                        true
                    elif noMods && key.Key = Key.Up && count > 0 then
                        let nextIdx = (themePopupCursorSig.Peek + count - 1) % count
                        graph.Run (fun () -> themePopupCursorSig.Value <- nextIdx)
                        graph.Pump () |> ignore
                        true
                    elif noMods && key.Key = Key.Down && count > 0 then
                        let nextIdx = (themePopupCursorSig.Peek + 1) % count
                        graph.Run (fun () -> themePopupCursorSig.Value <- nextIdx)
                        graph.Pump () |> ignore
                        true
                    elif noMods && key.Key = Key.Home && count > 0 then
                        graph.Run (fun () -> themePopupCursorSig.Value <- 0)
                        graph.Pump () |> ignore
                        true
                    elif noMods && key.Key = Key.End && count > 0 then
                        graph.Run (fun () -> themePopupCursorSig.Value <- count - 1)
                        graph.Pump () |> ignore
                        true
                    elif
                        noMods
                        && (key.Key = Key.Enter
                            || (key.Key = Key.Character && key.Scalar = 32))
                        && count > 0
                    then
                        let chosen = themeCatalog[Math.Clamp (themePopupCursorSig.Peek, 0, count - 1)]
                        graph.Run (fun () ->
                            themePopupOpenSig.Value <- false
                            selectThemeOnGraph chosen)
                        graph.Pump () |> ignore
                        reconcileDetachedFocusLocked ()
                        true
                    else
                        true

                // 4. Open [▴ Sys] popup Esc handling
                elif
                    sysPopupOpenSig.Peek
                    && not key.Paste
                    && key.Key = Key.Escape
                then
                    graph.Run (fun () -> sysPopupOpenSig.Value <- false)
                    graph.Pump () |> ignore
                    true

                // 5. Vim-safe Escape hierarchy: Select popup -> unfocus text input -> collapse compact drawer -> no-op (NEVER exits!)
                elif not key.Paste && key.Key = Key.Escape then
                    let widgetConsumed = View.dispatch event mounted

                    if widgetConsumed then
                        graph.Pump () |> ignore
                        true
                    elif viewHandles.HasFocusedTextEditor then
                        View.focus None mounted
                        graph.Pump () |> ignore
                        true
                    elif compactCmdDrawerSig.Peek then
                        graph.Run (fun () -> compactCmdDrawerSig.Value <- false)
                        graph.Pump () |> ignore
                        true
                    elif compactRunsDrawerSig.Peek then
                        graph.Run (fun () -> compactRunsDrawerSig.Value <- false)
                        graph.Pump () |> ignore
                        true
                    else
                        false

                // 6. Global Ctrl+Q explicit quit
                elif
                    not key.Paste
                    && hasCtrl
                    && not hasAlt
                    && key.Key = Key.Character
                    && (key.Scalar = int 'q' || key.Scalar = int 'Q')
                then
                    if countActiveRunsLocked () > 0 then
                        graph.Run (fun () -> confirmQuitSig.Value <- true)
                        graph.Pump () |> ignore
                    else
                        shouldExit <- true

                    true

                // 7. Global Ctrl+T theme switcher
                elif
                    not key.Paste
                    && hasCtrl
                    && not hasAlt
                    && key.Key = Key.Character
                    && (key.Scalar = int 't' || key.Scalar = int 'T')
                then
                    graph.Run (fun () ->
                        let curId = activeThemeSig.Peek.Id
                        let idx =
                            themeCatalog
                            |> Array.tryFindIndex (fun t -> String.Equals (t.Id, curId, StringComparison.OrdinalIgnoreCase))
                            |> Option.defaultValue 0
                        themePopupCursorSig.Value <- idx
                        themePopupOpenSig.Value <- true)
                    graph.Pump () |> ignore
                    true

                // 8. Global Ctrl+C outside 4 Terminal: cancel active run or show Ctrl+Q hint (never exits TUI!)
                elif
                    not key.Paste
                    && hasCtrl
                    && not hasAlt
                    && key.Key = Key.Character
                    && (key.Scalar = int 'c' || key.Scalar = int 'C')
                then
                    if countActiveRunsLocked () > 0 then
                        match selectedRunIdSig.Peek with
                        | Some rid -> cancelRunById rid
                        | None -> cancelAllActiveRuns ()
                    else
                        graph.Run (fun () -> statusNoticeSig.Value <- "Press Ctrl+Q to quit TUI")
                        graph.Pump () |> ignore

                    true

                // 9. Global Ctrl+R (Run), Ctrl+E (Explain), Ctrl+D (Reset Defaults)
                elif
                    not key.Paste
                    && hasCtrl
                    && not hasAlt
                    && key.Key = Key.Character
                    && (key.Scalar = int 'r' || key.Scalar = int 'R')
                then
                    match selectedCommandSig.Peek with
                    | Some cmdKey ->
                        let synth = formStore.Synthesize schemaDoc.Command.Name cmdKey

                        if synth.ValidationErrors.IsEmpty then
                            let runRedactor, _ =
                                BridgeHelpers.buildRedactedInvocationSummary
                                    app
                                    synth.CommandPath
                                    synth.ExecutionArgs
                                    (fun k ->
                                        Environment.GetEnvironmentVariable k
                                        |> Option.ofObj)
                                    ValueNone
                            let maskedPreview = runRedactor.Mask synth.DisplayPreview
                            let runId, _ =
                                launchInProcessRun
                                    RemoteRunOrigin.LocalTui
                                    synth.ExecutionArgs
                                    maskedPreview
                                    (Some runRedactor)
                                    None
                                    None
                                    CancellationToken.None
                            graph.Run (fun () ->
                                statusNoticeSig.Value <- ""
                                registerRunRecordOnGraph runId RemoteRunOrigin.LocalTui maskedPreview
                                activeTabSig.Value <- TuiTab.OutputTab)
                            graph.Pump () |> ignore
                            reconcileDetachedFocusLocked ()
                        else
                            let _, msg = synth.ValidationErrors.Head
                            graph.Run (fun () -> statusNoticeSig.Value <- msg)
                            graph.Pump () |> ignore
                    | None -> ()

                    true

                elif
                    not key.Paste
                    && hasCtrl
                    && not hasAlt
                    && key.Key = Key.Character
                    && (key.Scalar = int 'e' || key.Scalar = int 'E')
                then
                    graph.Run (fun () -> activeTabSig.Value <- TuiTab.ExplainTab)
                    graph.Pump () |> ignore
                    reconcileDetachedFocusLocked ()
                    true

                elif
                    not key.Paste
                    && hasCtrl
                    && not hasAlt
                    && key.Key = Key.Character
                    && (key.Scalar = int 'd' || key.Scalar = int 'D')
                then
                    match selectedCommandSig.Peek with
                    | Some cmdKey ->
                        formStore.ResetCommand cmdKey
                        graph.Run (fun () ->
                            structureRevSig.Value <- structureRevSig.Peek + 1
                            previewRevSig.Value <- previewRevSig.Peek + 1)
                        graph.Pump () |> ignore
                    | None -> ()

                    true

                // 10. Alt+K clears completed runs
                elif
                    not key.Paste
                    && hasAlt
                    && not hasCtrl
                    && key.Key = Key.Character
                    && (key.Scalar = int 'k' || key.Scalar = int 'K')
                then
                    this.ClearCompletedRuns ()
                    true

                // 11. Alt+1..4 tab shortcuts (and bare '1'..'4' when no text editor is focused)
                elif
                    not key.Paste
                    && key.Key = Key.Character
                    && (key.Scalar >= int '1' && key.Scalar <= int '4')
                    && ((hasAlt && not hasCtrl)
                        || (noMods && not viewHandles.HasFocusedTextEditor))
                then
                    let targetTab =
                        match char key.Scalar with
                        | '1' -> TuiTab.ConfigureTab
                        | '2' -> TuiTab.ExplainTab
                        | '3' -> TuiTab.OutputTab
                        | _ -> TuiTab.TerminalTab

                    graph.Run (fun () ->
                        activeTabSig.Value <- targetTab

                        if targetTab = TuiTab.TerminalTab then
                            startShellOnGraph ()
                            pendingFocusTerminal <- true)

                    graph.Pump () |> ignore
                    applyPendingTerminalFocusLocked ()
                    true

                else
                    let handled = View.dispatch event mounted
                    graph.Pump () |> ignore
                    applyPendingTerminalFocusLocked ()
                    handled

            | _ ->
                let handled = View.dispatch event mounted
                graph.Pump () |> ignore
                applyPendingTerminalFocusLocked ()
                handled)

    /// Synthesizes arguments for <c>commandKey</c> from its current form state and launches an asynchronous command run, returning <c>Some runId</c> when valid or <c>None</c> when unknown or invalid.
    member _.StartCommandRun(commandKey: string) : int64 option =
        if Volatile.Read (&disposed) <> 0 then
            raise (ObjectDisposedException (nameof TuiSession))

        if String.IsNullOrWhiteSpace commandKey then
            None
        else
            lock uiGate (fun () ->
                drainPendingLocked ()
                let synth = formStore.Synthesize schemaDoc.Command.Name commandKey

                if not synth.ValidationErrors.IsEmpty then
                    None
                else
                    let runRedactor, _ =
                        BridgeHelpers.buildRedactedInvocationSummary
                            app
                            synth.CommandPath
                            synth.ExecutionArgs
                            (fun k ->
                                Environment.GetEnvironmentVariable k
                                |> Option.ofObj)
                            ValueNone
                    let maskedPreview = runRedactor.Mask synth.DisplayPreview
                    let runId, _ =
                        launchInProcessRun
                            RemoteRunOrigin.LocalTui
                            synth.ExecutionArgs
                            maskedPreview
                            (Some runRedactor)
                            None
                            None
                            CancellationToken.None

                    graph.Run (fun () -> registerRunRecordOnGraph runId RemoteRunOrigin.LocalTui maskedPreview)
                    graph.Pump () |> ignore
                    Some runId)

    /// Removes all settled (<c>✓</c>, <c>✗</c>, <c>–</c>) entries from <c>RUNS</c> while retaining active runs.
    member _.ClearCompletedRuns() : unit =
        if Volatile.Read (&disposed) <> 0 then
            raise (ObjectDisposedException (nameof TuiSession))

        lock uiGate (fun () ->
            drainPendingLocked ()

            graph.Run (fun () ->
                let mutable i = runRecords.Count - 1

                while i >= 0 do
                    if not runRecords[i].IsRunning then
                        let removedId = runRecords[i].RunId
                        runById.Remove (removedId) |> ignore
                        runRecords.RemoveAt (i)

                    i <- i - 1

                match selectedRunIdSig.Peek with
                | Some selId when not (runById.ContainsKey selId) ->
                    selectedRunIdSig.Value <-
                        if runRecords.Count > 0 then
                            Some runRecords[runRecords.Count - 1].RunId
                        else
                            None
                | _ -> ()

                publishRunsSnapshotOnGraph ())

            graph.Pump () |> ignore)

    /// Deterministically stops the AI socket server, cancels in-flight runs and PTY shell sessions, disposes the reactive view and <see cref="T:Ranvier.Graph"/>, and disposes any session-owned <see cref="T:Ranvier.Build.BuildHost"/>.
    member _.Dispose() : unit =
        if Interlocked.CompareExchange (&disposed, 1, 0) = 0 then
            Volatile.Write (&wakeCallback, ignore)

            try
                telemetryTimer.Dispose ()
            with _ ->
                ()

            try
                sessionStopCts.Cancel ()
            with _ ->
                ()

            match bridgeServerOpt with
            | Some srv ->
                try
                    (srv :> IDisposable).Dispose()
                with _ ->
                    ()
            | None -> ()

            cancelAllActiveRuns ()

            let pendingTasks = [| for KeyValue (_, t) in inflightRunTasks -> t |]

            if pendingTasks.Length > 0 then
                try
                    Task.WaitAll (pendingTasks, 2000) |> ignore
                with _ ->
                    ()

            let shellToClose =
                lock uiGate (fun () ->
                    shellWaitCts
                    |> Option.iter (fun cts ->
                        try
                            cts.Cancel ()
                            cts.Dispose ()
                        with _ ->
                            ())
                    shellWaitCts <- None
                    let cur = shellSessionOpt
                    shellSessionOpt <- None
                    cur)

            match shellToClose with
            | Some sess ->
                try
                    let closeTask = sess.Close ()
                    closeTask.Wait (2000) |> ignore
                with _ ->
                    ()
            | None -> ()

            lock uiGate (fun () ->
                try
                    if not mounted.Disposed then
                        graph.Run (fun () -> View.dispose mounted)
                with _ ->
                    ()

                try
                    (graph :> IDisposable).Dispose()
                with _ ->
                    ())

            if ownsHost then
                try
                    host.Dispose ()
                with _ ->
                    ()

            try
                sessionStopCts.Dispose ()
            with _ ->
                ()

    interface IDisposable with
        member this.Dispose() =
            this.Dispose ()

    /// Creates a headless <see cref="T:Ranvier.Build.Tui.TuiSession"/> without opening or mutating the OS console, suitable for deterministic testing and embedded rendering.
    static member CreateHeadless(app: CliApp, ?options: TuiOptions, ?host: BuildHost, ?initialWidth: int, ?initialHeight: int) : TuiSession =
        if isNull (box app) then
            raise (ArgumentNullException (nameof app))

        let resolvedOpts = defaultArg options TuiOptions.Default
        let w = defaultArg initialWidth 120
        let h = defaultArg initialHeight 34

        let resolvedHost, ownsHost =
            match host with
            | Some callerHost ->
                if isNull (box callerHost) then
                    raise (ArgumentNullException (nameof host))

                callerHost, false
            | None -> new BuildHost ({ BuildHostOptions.Default with CacheDir = app.EffectiveCacheDir }), true

        try
            new TuiSession (app, resolvedOpts, resolvedHost, ownsHost, w, h)
        with _ ->
            if ownsHost then
                try
                    resolvedHost.Dispose ()
                with _ ->
                    ()

            reraise ()

    /// Opens an interactive alternate-screen terminal session, runs the <see cref="T:Ranvier.Build.Tui.TuiSession"/> event loop until <c>Ctrl+Q</c> or cancellation, and restores terminal modes on exit.
    static member RunInteractive(app: CliApp, ?options: TuiOptions, ?host: BuildHost, ?cancellationToken: CancellationToken) : int =
        if isNull (box app) then
            raise (ArgumentNullException (nameof app))

        let ct = defaultArg cancellationToken CancellationToken.None
        let termOpts = Terminal.defaults
        let termSession = Terminal.openSession termOpts

        try
            let mutable width = max 1 Console.WindowWidth
            let mutable height = max 1 Console.WindowHeight

            use tui = TuiSession.CreateHeadless (app, ?options = options, ?host = host, initialWidth = width, initialHeight = height)

            use wakeEvent = new AutoResetEvent (false)
            tui.SetWakeCallback (fun () ->
                try
                    wakeEvent.Set () |> ignore
                with _ ->
                    ())

            use _cancelReg =
                if ct.CanBeCanceled then
                    ct.Register (fun () ->
                        try
                            wakeEvent.Set () |> ignore
                        with _ ->
                            ())
                else
                    Unchecked.defaultof<CancellationTokenRegistration>

            let calcCapacity (w: int) (h: int) : int =
                int (
                    min
                        (int64 Int32.MaxValue)
                        (int64 w
                         * int64 h
                         * int64 termOpts.OutputCapacityPerCell
                         + 64L)
                )

            let renderer = Renderer.create width height (calcCapacity width height) termOpts.Capabilities

            let refreshSize () =
                let nw = max 1 Console.WindowWidth
                let nh = max 1 Console.WindowHeight

                if nw <> width || nh <> height then
                    width <- nw
                    height <- nh
                    Renderer.resize width height renderer
                    Renderer.reserve (calcCapacity width height) renderer
                    tui.Dispatch (InputEvent.Resize (struct (width, height)))
                    |> ignore

            let receiveEvent (ev: InputEvent) =
                match ev with
                | InputEvent.Resize _ -> refreshSize ()
                | InputEvent.Mouse _ when not termOpts.Mouse -> ()
                | _ -> tui.Dispatch (ev) |> ignore

            while not tui.ShouldExit
                  && not ct.IsCancellationRequested do
                termSession.Input.Poll receiveEvent
                refreshSize ()
                let changed = tui.RenderFrame (renderer.Back)

                if changed || not renderer.Valid then
                    Renderer.present termSession.Output renderer

                if
                    not tui.ShouldExit
                    && not ct.IsCancellationRequested
                then
                    wakeEvent.WaitOne (16) |> ignore

            if ct.IsCancellationRequested && not tui.ShouldExit then
                130
            else
                0
        finally
            termSession.Close ()
