module Ranvier.Build.Tests.TuiBridgeTests

open System
open System.Collections.Generic
open System.Diagnostics
open System.IO
open System.Net.Sockets
open System.Reflection.Metadata
open System.Reflection.PortableExecutable
open System.Text
open System.Threading
open System.Threading.Tasks
open Expecto
open Ranvier.Build
open Ranvier.Build.Recipes
open Ranvier.Build.Tui
open Ranvier.Build.Wire

let private utf8NoBom = UTF8Encoding (false)

let private probeCmd (mode: string) (extraArgs: string list) : Cmd =
    let apphost = ChildProbePath.apphost ()

    if File.Exists apphost then
        Cmd.exec apphost (mode :: extraArgs)
    else
        Cmd.exec "dotnet" (ChildProbePath.resolve () :: mode :: extraArgs)

let private newTempSocketPath () : string =
    Path.Combine (Path.GetTempPath (), "rb-tui-" + Guid.NewGuid().ToString("N") + ".sock")

let private withSocketPath (action: string -> unit) : unit =
    let sockPath = newTempSocketPath ()

    try
        action sockPath
    finally
        try
            if File.Exists sockPath then
                File.Delete sockPath
        with _ ->
            ()

let private withTempDir (prefix: string) (action: string -> unit) : unit =
    let dir =
        Path.Combine (
            Path.GetTempPath (),
            "rb-tui-"
            + prefix
            + "-"
            + Guid.NewGuid().ToString("N")
        )
    Directory.CreateDirectory (dir) |> ignore

    try
        action dir
    finally
        if Directory.Exists dir then
            try
                Directory.Delete (dir, true)
            with _ ->
                ()

let private mapEnv (pairs: (string * string) list) : string -> string option =
    let comparer =
        if OperatingSystem.IsWindows () then
            StringComparer.OrdinalIgnoreCase
        else
            StringComparer.Ordinal

    let dict = Dictionary<string, string>(comparer)

    for k, v in pairs do
        dict[k] <- v

    fun key ->
        let mutable found = ""
        if dict.TryGetValue (key, &found) then Some found else None

let private envArrayToReader (pairs: (string * string)[]) : string -> string option =
    let comparer =
        if OperatingSystem.IsWindows () then
            StringComparer.OrdinalIgnoreCase
        else
            StringComparer.Ordinal

    let dict = Dictionary<string, string>(comparer)

    for k, v in pairs do
        dict[k] <- v

    fun key ->
        let mutable found = ""
        if dict.TryGetValue (key, &found) then Some found else None

[<Sealed>]
type private ZeroElapsedTimeProvider() =
    inherit TimeProvider()
    override _.GetTimestamp() = 1000L
    override _.TimestampFrequency = Stopwatch.Frequency

[<Sealed>]
type private CallbackStreamWriter(stream: StdStream, emit: StdStream -> string -> unit) as this =
    inherit TextWriter()
    do this.NewLine <- "\n"

    override _.Encoding = utf8NoBom

    override _.Write(value: char) =
        emit stream (string value)

    override _.Write(value: string | null) =
        if not (String.IsNullOrEmpty value) then
            emit stream value

    override _.Write(buffer: char[], index: int, count: int) =
        if not (isNull buffer) && count > 0 then
            emit stream (System.String (buffer, index, count))

    override this.WriteLine(value: string | null) =
        let text = if isNull value then "" else value
        emit stream (text + "\n")

    override _.WriteLine() =
        emit stream "\n"

type private BridgedCallRecord = { Origin: RemoteRunOrigin; CommandPath: string list; Args: string[]; Cwd: string; Env: (string * string)[] }

type private TelemetryRunRecord = { RunId: int64; Origin: RemoteRunOrigin; CommandSummary: string }

[<Sealed>]
type private RecordingBridgeHandler
    (
        fingerprint: string,
        executeFn:
            RemoteRunOrigin
                -> string list
                -> string[]
                -> string
                -> (string * string)[]
                -> (StdStream -> string -> unit)
                -> CancellationToken
                -> Task<RunResult>
    ) =
    let gate = obj ()
    let mutable nextRunId = 100L
    let bridgedCalls = ResizeArray<BridgedCallRecord>()
    let telemetryRuns = ResizeArray<TelemetryRunRecord>()
    let telemetryStagesStarted = ResizeArray<int64 * string list>()
    let telemetryOutputs = ResizeArray<int64 * string list * StdStream * string>()
    let telemetryStagesCompleted = ResizeArray<int64 * string list * StageOutcome * float * string list>()
    let telemetryRunsCompleted = ResizeArray<int64 * int * StageOutcome * float>()

    member _.BridgedCalls = lock gate (fun () -> List.ofSeq bridgedCalls)
    member _.TelemetryRuns = lock gate (fun () -> List.ofSeq telemetryRuns)
    member _.TelemetryStagesStarted = lock gate (fun () -> List.ofSeq telemetryStagesStarted)
    member _.TelemetryOutputs = lock gate (fun () -> List.ofSeq telemetryOutputs)
    member _.TelemetryStagesCompleted = lock gate (fun () -> List.ofSeq telemetryStagesCompleted)
    member _.TelemetryRunsCompleted = lock gate (fun () -> List.ofSeq telemetryRunsCompleted)

    interface ITuiBridgeHandler with
        member _.EntryFingerprint = fingerprint

        member _.BeginBridgedExecution(origin, commandPath, args, cwd, env, streamWriter, ct) =
            lock gate (fun () ->
                bridgedCalls.Add ({ Origin = origin; CommandPath = commandPath; Args = Array.copy args; Cwd = cwd; Env = Array.copy env }))

            executeFn origin commandPath args cwd env streamWriter ct

        member _.BeginTelemetryRun(origin, commandSummary) =
            lock gate (fun () ->
                nextRunId <- nextRunId + 1L
                let assigned = nextRunId
                telemetryRuns.Add ({ RunId = assigned; Origin = origin; CommandSummary = commandSummary })
                assigned)

        member _.OnTelemetryStageStarted(runId, stagePath) =
            lock gate (fun () -> telemetryStagesStarted.Add ((runId, stagePath)))

        member _.OnTelemetryOutput(runId, stagePath, stream, text) =
            lock gate (fun () -> telemetryOutputs.Add ((runId, stagePath, stream, text)))

        member _.OnTelemetryStageCompleted(runId, stagePath, outcome, elapsedMs, failures) =
            lock gate (fun () -> telemetryStagesCompleted.Add ((runId, stagePath, outcome, elapsedMs, failures)))

        member _.OnTelemetryRunCompleted(runId, exitCode, outcome, elapsedMs) =
            lock gate (fun () -> telemetryRunsCompleted.Add ((runId, exitCode, outcome, elapsedMs)))

let private makeBridgeExtension (policy: TuiBridgePolicy) (sockPath: string) (fingerprint: string) : ICliExtension =
    { new ICliExtension with
        member _.Id = "tui-bridge-test"
        member _.CreateCommands(_) = []
        member _.TryIntercept(req) =
            TuiBridgeClient.tryForward policy (Some sockPath) (Some fingerprint) req }

let private makeRequest
    (app: CliApp)
    (cmdPath: string list)
    (args: string[])
    (envReaderOpt: (string -> string option) option)
    (outOpt: TextWriter option)
    (errOpt: TextWriter option)
    : CliInvocationRequest =
    { App = app
      MatchedCommandPath = cmdPath
      Args = args
      EffectiveWorkDir = app.EffectiveWorkDir
      EffectiveCacheDir = app.EffectiveCacheDir
      EnvReader = envReaderOpt
      Output = outOpt
      Error = errOpt
      CancellationToken = CancellationToken.None }

let private pathAndFingerprintTests =
    testList
        "paths-and-fingerprints"
        [ test "TuiBridgePaths.resolveSocketPath keeps default and overridden paths short (< 96 chars) with 16-hex stem and differentiates inputs" {
              let defaultPathA = TuiBridgePaths.resolveSocketPath None (Path.GetTempPath ()) "my-build"
              let defaultPathA2 = TuiBridgePaths.resolveSocketPath None (Path.GetTempPath ()) "my-build"
              let defaultPathB = TuiBridgePaths.resolveSocketPath None (Path.GetTempPath ()) "other-build"

              Expect.equal defaultPathA defaultPathA2 "Expected deterministic socket path for identical inputs"
              Expect.notEqual defaultPathA defaultPathB "Expected distinct socket path for distinct cliName"
              Expect.isLessThan defaultPathA.Length 96 $"Expected socket path < 96 chars, got {defaultPathA.Length}: {defaultPathA}"
              Expect.isTrue (defaultPathA.EndsWith (".sock", StringComparison.Ordinal)) $"Expected .sock suffix: {defaultPathA}"

              let stem = Path.GetFileNameWithoutExtension (defaultPathA)
              Expect.equal stem.Length 16 $"Expected 16-char hex stem, got '{stem}'"

              withTempDir "sockroot" (fun customRoot ->
                  let overridden = TuiBridgePaths.resolveSocketPath (Some customRoot) (Path.GetTempPath ()) "my-build"
                  Expect.equal (Path.GetDirectoryName overridden) (Path.GetFullPath customRoot) "Expected socketRootOverride directory")
          }

          test "TuiBridgePaths.computeEntryFingerprint hashes file content deterministically and detects script edits" {
              withTempDir "fp" (fun dir ->
                  let scriptFile = Path.Combine (dir, "build.fsx")
                  File.WriteAllText (scriptFile, "printfn \"v1\"\n", utf8NoBom)

                  let fp1a = TuiBridgePaths.computeEntryFingerprint (Some scriptFile)
                  let fp1b = TuiBridgePaths.computeEntryFingerprint (Some scriptFile)
                  Expect.isNonEmpty fp1a "Expected non-empty fingerprint"
                  Expect.equal fp1a fp1b "Expected deterministic fingerprint for unchanged file"

                  File.WriteAllText (scriptFile, "printfn \"v2-modified\"\n", utf8NoBom)
                  let fp2 = TuiBridgePaths.computeEntryFingerprint (Some scriptFile)
                  Expect.notEqual fp1a fp2 "Expected fingerprint to change immediately when file content changes"

                  let selfFp = TuiBridgePaths.computeEntryFingerprint None
                  Expect.isNonEmpty selfFp "Expected non-empty fingerprint for active process entry")
          } ]

let private missFastPathAndStaleCleanupTests =
    testList
        "fast-path-and-stale-cleanup"
        [ test "Miss fast-path: absent socket, Disabled policy, AiOnly without AI marker, and RANVIER_BUILD_NO_TUI_BRIDGE=1 all return ValueNone" {
              withSocketPath (fun sockPath ->
                  let app =
                      cli {
                          cliName "fast-cli"
                          command "check" { return 0 }
                      }

                  // 1. Absent socket file -> ValueNone immediately
                  let reqAbsent = makeRequest app [ "check" ] [| "check" |] (Some (mapEnv [ "AI_AGENT", "1" ])) None None
                  let resAbsent = TuiBridgeClient.tryForward TuiBridgePolicy.AiOnly (Some sockPath) (Some "fp-1") reqAbsent
                  Expect.isTrue resAbsent.IsNone "Absent socket file must return ValueNone"

                  // Start a live listening server
                  let handler =
                      RecordingBridgeHandler (
                          "fp-1",
                          fun _ _ _ _ _ _ _ ->
                              Task.FromResult (
                                  { ExitCode = 0; Outcome = StageOutcome.Succeeded; Elapsed = TimeSpan.Zero; Reports = []; Timings = [] }
                              )
                      )

                  use server = new TuiBridgeServer (sockPath, handler)
                  Expect.isTrue server.IsListening "Expected server to be listening"

                  // 2. Policy Disabled -> ValueNone even when AI_AGENT=1 and server is listening
                  let reqAi = makeRequest app [ "check" ] [| "check" |] (Some (mapEnv [ "AI_AGENT", "1" ])) None None
                  let resDisabled = TuiBridgeClient.tryForward TuiBridgePolicy.Disabled (Some sockPath) (Some "fp-1") reqAi
                  Expect.isTrue resDisabled.IsNone "Disabled policy must return ValueNone"

                  // 3. AiOnly with AI_AGENT unset -> ValueNone even when server is listening
                  let reqNoAi = makeRequest app [ "check" ] [| "check" |] (Some (mapEnv [])) None None
                  let resNoAi = TuiBridgeClient.tryForward TuiBridgePolicy.AiOnly (Some sockPath) (Some "fp-1") reqNoAi
                  Expect.isTrue resNoAi.IsNone "AiOnly without AI marker must return ValueNone"

                  // 4. RANVIER_BUILD_NO_TUI_BRIDGE=1 -> ValueNone even when AI_AGENT=1 and server is listening
                  let reqOptOut =
                      makeRequest app [ "check" ] [| "check" |] (Some (mapEnv [ "AI_AGENT", "1"; "RANVIER_BUILD_NO_TUI_BRIDGE", "1" ])) None None

                  let resOptOut = TuiBridgeClient.tryForward TuiBridgePolicy.AiOnly (Some sockPath) (Some "fp-1") reqOptOut
                  Expect.isTrue resOptOut.IsNone "RANVIER_BUILD_NO_TUI_BRIDGE=1 must return ValueNone"

                  let resOptOutAll = TuiBridgeClient.tryForward TuiBridgePolicy.AllExternal (Some sockPath) (Some "fp-1") reqOptOut
                  Expect.isTrue resOptOutAll.IsNone "RANVIER_BUILD_NO_TUI_BRIDGE=1 must override AllExternal as well"

                  Expect.equal handler.BridgedCalls.Length 0 "Server handler must receive 0 calls across all miss fast-paths")
          }

          test
              "Stale socket cleanup (Review Focus #1): bound-then-closed Unix socket file on disk catches SocketException, deletes stale .sock, and returns ValueNone" {
              withSocketPath (fun sockPath ->
                  // Create an OS-bound AF_UNIX socket inode and close its OS handle directly (simulating SIGKILL/crash)
                  // so .NET's Socket.Dispose auto-unlink does not remove the stale .sock file beforehand.
                  let rawListener = new Socket (AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified)
                  rawListener.Bind (UnixDomainSocketEndPoint (sockPath))
                  rawListener.Listen (1)
                  rawListener.SafeHandle.Close ()
                  GC.SuppressFinalize (rawListener)

                  Expect.isTrue (File.Exists sockPath) "Precondition: stale .sock file must exist on disk before tryForward"

                  let app =
                      cli {
                          cliName "stale-cli"
                          command "build" { return 0 }
                      }

                  let req = makeRequest app [ "build" ] [| "build" |] (Some (mapEnv [ "AI_AGENT", "1" ])) None None
                  let result = TuiBridgeClient.tryForward TuiBridgePolicy.AiOnly (Some sockPath) (Some "fp-stale") req

                  Expect.isTrue result.IsNone "Stale socket connection failure must return ValueNone"
                  Expect.isFalse (File.Exists sockPath) "Stale .sock file must be unlinked after SocketException")
          } ]

let private warmExecuteInTuiTests =
    testList
        "execute-in-tui"
        [ test
              "Warm ExecuteInTui round-trip matches direct CliApp.Invoke byte-for-byte on stdout/stderr/exitCode, propagates custom envReader, and reuses warm Produce rule with 0 extra runs" {
              withSocketPath (fun sockPath ->
                  let zeroClock = ZeroElapsedTimeProvider ()
                  use directHost = new BuildHost ({ BuildHostOptions.Default with TimeProvider = zeroClock })
                  use serverHost = new BuildHost ({ BuildHostOptions.Default with TimeProvider = zeroClock })

                  let apiKeyOpt =
                      Opt.stringOption "--api-key"
                      |> Opt.defFromEnv "CUSTOM_BRIDGED_KEY"
                      |> Opt.sensitive

                  let failFlag = Opt.flag "--fail"

                  let makePipelineCommand (producerRuns: int ref) =
                      let expensiveMeta =
                          produce "expensive-meta" {
                              Interlocked.Increment (producerRuns) |> ignore
                              return "warm-artifact-77"
                          }

                      command "build" {
                          stage "compile" {
                              let! meta = expensiveMeta
                              and! apiKey = apiKeyOpt
                              and! shouldFail = failFlag

                              proc {
                                  let! ctx = Proc.context
                                  let keyLabel = defaultArg apiKey "missing"
                                  ctx.WriteLine ($"meta={meta} key={keyLabel}")
                              }

                              probeCmd "streams" [ "child-out-line"; "child-err-line"; (if shouldFail then "4" else "0") ]
                          }
                      }

                  let serverCounter = ref 0
                  let directCounter = ref 0
                  let bridgedLocalCounter = ref 0

                  let directCmd = makePipelineCommand directCounter
                  let serverCmd = makePipelineCommand serverCounter
                  let bridgedCmd = makePipelineCommand bridgedLocalCounter

                  let directApp =
                      cli {
                          cliName "warm-cli"
                          directCmd
                      }

                  let serverApp =
                      cli {
                          cliName "warm-cli"
                          serverCmd
                      }

                  let bridgedApp =
                      cli {
                          cliName "warm-cli"
                          extension (makeBridgeExtension TuiBridgePolicy.AiOnly sockPath "fp-warm-1")
                          bridgedCmd
                      }

                  // Pre-warm both hosts so expensive-meta is already resident in memory cache (1 execution each)
                  do
                      use warmOut1 = new StringWriter (NewLine = "\n")
                      use warmErr1 = new StringWriter (NewLine = "\n")

                      let w1 =
                          directApp.Invoke (
                              [ "build" ],
                              host = directHost,
                              output = warmOut1,
                              error = warmErr1,
                              envReader = mapEnv [ "AI_AGENT", "1"; "CUSTOM_BRIDGED_KEY", "SECRET_TOKEN_XYZ" ]
                          )

                      Expect.equal w1.ExitCode 0 "Expected direct warm-up exit 0"
                      Expect.equal directCounter.Value 1 "Expected 1 producer execution during directHost warm-up"

                      use warmOut2 = new StringWriter (NewLine = "\n")
                      use warmErr2 = new StringWriter (NewLine = "\n")

                      let w2 =
                          serverApp.Invoke (
                              [ "build" ],
                              host = serverHost,
                              output = warmOut2,
                              error = warmErr2,
                              envReader = mapEnv [ "AI_AGENT", "1"; "CUSTOM_BRIDGED_KEY", "SECRET_TOKEN_XYZ" ]
                          )

                      Expect.equal w2.ExitCode 0 "Expected server warm-up exit 0"
                      Expect.equal serverCounter.Value 1 "Expected 1 producer execution during serverHost warm-up"

                  let handler =
                      RecordingBridgeHandler (
                          "fp-warm-1",
                          fun _ _ args _ env streamWriter ct ->
                              Task.Run<RunResult>(
                                  Func<RunResult>(fun () ->
                                      use outW = new CallbackStreamWriter (StdStream.Out, streamWriter)
                                      use errW = new CallbackStreamWriter (StdStream.Err, streamWriter)
                                      let envR = envArrayToReader env

                                      serverApp.Invoke (
                                          args,
                                          host = serverHost,
                                          output = outW,
                                          error = errW,
                                          envReader = envR,
                                          cancellationToken = ct,
                                          bypassExtensions = true
                                      ))
                              )
                      )

                  use server = new TuiBridgeServer (sockPath, handler)
                  Expect.isTrue server.IsListening "Expected TuiBridgeServer listening"

                  let aiEnv = mapEnv [ "AI_AGENT", "1"; "CUSTOM_BRIDGED_KEY", "SECRET_TOKEN_XYZ" ]

                  // Case A: Warm successful run (--json RunReportDoc)
                  do
                      use directOut = new StringWriter (NewLine = "\n")
                      use directErr = new StringWriter (NewLine = "\n")
                      use bridgedOut = new StringWriter (NewLine = "\n")
                      use bridgedErr = new StringWriter (NewLine = "\n")

                      let directRes =
                          directApp.Invoke ([ "build"; "--json" ], host = directHost, output = directOut, error = directErr, envReader = aiEnv)

                      let bridgedRes = bridgedApp.Invoke ([ "build"; "--json" ], output = bridgedOut, error = bridgedErr, envReader = aiEnv)

                      Expect.equal bridgedRes.ExitCode 0 "Expected bridged exit code 0"
                      Expect.equal bridgedRes.ExitCode directRes.ExitCode "Expected bridged exit code to match direct Invoke"
                      Expect.equal bridgedRes.Outcome directRes.Outcome "Expected bridged outcome to match direct Invoke"
                      Expect.equal
                          (bridgedOut.ToString ())
                          (directOut.ToString ())
                          "Expected bridged --json stdout to match direct Invoke byte-for-byte"
                      Expect.equal (bridgedErr.ToString ()) (directErr.ToString ()) "Expected bridged stderr to match direct Invoke byte-for-byte"
                      Expect.equal serverCounter.Value 1 "Expected warm Produce rule on serverHost to execute 0 additional times"
                      Expect.equal bridgedLocalCounter.Value 0 "Expected bridged caller to execute 0 local producer runs"

                      match RunReportDoc.codec.Decode (bridgedOut.ToString().Trim()) with
                      | Error err -> failtest $"Expected valid RunReportDoc JSON on bridged stdout, got error: {err.Message}"
                      | Ok doc ->
                          Expect.equal doc.ExitCode 0 "Expected RunReportDoc exitCode = 0"
                          Expect.equal doc.Stages.Length 1 "Expected 1 stage in RunReportDoc"

                      Expect.equal handler.BridgedCalls.Length 1 "Expected 1 BeginBridgedExecution call"
                      let call0 = handler.BridgedCalls[0]
                      Expect.equal call0.Origin RemoteRunOrigin.BridgedAi "Expected RemoteRunOrigin.BridgedAi"
                      Expect.equal call0.CommandPath [ "build" ] "Expected commandPath = [build]"
                      Expect.contains (List.ofArray call0.Env) ("AI_AGENT", "1") "Expected AI_AGENT=1 propagated in BridgeHello env"
                      Expect.contains
                          (List.ofArray call0.Env)
                          ("CUSTOM_BRIDGED_KEY", "SECRET_TOKEN_XYZ")
                          "Expected custom Opt.defFromEnv key propagated in BridgeHello env"

                  // Case B: Non-zero failure run (--fail) matches direct Invoke byte-for-byte on stdout, stderr, and ExitCode
                  do
                      use directOut = new StringWriter (NewLine = "\n")
                      use directErr = new StringWriter (NewLine = "\n")
                      use bridgedOut = new StringWriter (NewLine = "\n")
                      use bridgedErr = new StringWriter (NewLine = "\n")

                      let directFail =
                          directApp.Invoke (
                              [ "build"; "--fail" ],
                              host = directHost,
                              output = directOut,
                              error = directErr,
                              envReader = mapEnv [ "AI_AGENT", "1"; "CUSTOM_BRIDGED_KEY", "SECRET_TOKEN_XYZ" ]
                          )

                      let bridgedFail =
                          bridgedApp.Invoke (
                              [ "build"; "--fail" ],
                              output = bridgedOut,
                              error = bridgedErr,
                              envReader = mapEnv [ "AI_AGENT", "1"; "CUSTOM_BRIDGED_KEY", "SECRET_TOKEN_XYZ" ]
                          )

                      Expect.equal bridgedFail.ExitCode 1 "Expected non-zero exit code 1 on stage failure"
                      Expect.equal bridgedFail.ExitCode directFail.ExitCode "Expected failure exit code to match direct Invoke"
                      Expect.equal bridgedFail.Outcome StageOutcome.Failed "Expected StageOutcome.Failed"
                      Expect.equal
                          (bridgedOut.ToString ())
                          (directOut.ToString ())
                          "Expected failure stdout (RunReportDoc with FailureDoc) to match byte-for-byte"
                      Expect.equal (bridgedErr.ToString ()) (directErr.ToString ()) "Expected failure stderr to match byte-for-byte"
                      Expect.isFalse
                          (bridgedOut.ToString().Contains("SECRET_TOKEN_XYZ", StringComparison.Ordinal))
                          "Sensitive custom env value must remain masked in bridged output"
                      Expect.equal serverCounter.Value 1 "Warm Produce rule must still execute 0 additional times on failure run"

                  // Case C: Plain human output under AllExternal policy matches direct Invoke byte-for-byte with BridgedExternal origin
                  do
                      let externalApp =
                          cli {
                              cliName "warm-cli"
                              extension (makeBridgeExtension TuiBridgePolicy.AllExternal sockPath "fp-warm-1")
                              bridgedCmd
                          }

                      let nonAiEnv = mapEnv [ "RANVIER_BUILD_DISABLE_AI", "1"; "CUSTOM_BRIDGED_KEY", "SECRET_TOKEN_XYZ" ]
                      use directOut = new StringWriter (NewLine = "\n")
                      use directErr = new StringWriter (NewLine = "\n")
                      use bridgedOut = new StringWriter (NewLine = "\n")
                      use bridgedErr = new StringWriter (NewLine = "\n")

                      let directHuman =
                          directApp.Invoke ([ "build" ], host = directHost, output = directOut, error = directErr, envReader = nonAiEnv)

                      let bridgedHuman = externalApp.Invoke ([ "build" ], output = bridgedOut, error = bridgedErr, envReader = nonAiEnv)

                      Expect.equal bridgedHuman.ExitCode directHuman.ExitCode "Expected human exit code match"
                      Expect.equal (bridgedOut.ToString ()) (directOut.ToString ()) "Expected human PlainRenderer stdout to match byte-for-byte"
                      Expect.equal (bridgedErr.ToString ()) (directErr.ToString ()) "Expected human PlainRenderer stderr to match byte-for-byte"
                      Expect.equal
                          handler.BridgedCalls[2].Origin
                          RemoteRunOrigin.BridgedExternal
                          "Expected BridgedExternal origin when AI_AGENT is off")
          }

          test
              "Subcommand declaring workdir override discovers TuiSession default socket via root app.EffectiveWorkDir and executes inside subcommand workdir" {
              withTempDir "sub-wd" (fun rootDir ->
                  let subDocsDir = Path.Combine (rootDir, "docs")
                  Directory.CreateDirectory (subDocsDir) |> ignore
                  let uniqueCliName =
                      "wd-cli-"
                      + Guid.NewGuid().ToString("N").Substring(0, 8)
                  let observedStageWorkDir = ref ""
                  let observedActionWorkDir = ref ""

                  let makeApp (fp: string) (telMarker: int ref) =
                      cli {
                          cliName uniqueCliName
                          workdir rootDir

                          tuiWith (fun o ->
                              { o with SocketPathOverride = None; EntryFingerprintOverride = Some fp; BridgePolicy = TuiBridgePolicy.AiOnly })

                          command "docs" {
                              workdir "docs"

                              stage "render" {
                                  proc {
                                      let! ctx = Proc.context
                                      Interlocked.Increment (telMarker) |> ignore
                                      observedStageWorkDir.Value <- ctx.WorkDir
                                      ctx.WriteLine ("docs-cwd=" + ctx.WorkDir)
                                  }
                              }
                          }

                          command "docs-action" {
                              workdir "docs"

                              fun (ctx: CommandContext) ->
                                  observedActionWorkDir.Value <- ctx.WorkDir
                                  ctx.Out.WriteLine ("action-cwd=" + ctx.WorkDir)
                                  0
                          }
                      }

                  let hostMarker = ref 0
                  let callerMarker = ref 0
                  let editedMarker = ref 0

                  let tuiHostApp = makeApp "fp-wd-v1" hostMarker
                  let aiCallerApp = makeApp "fp-wd-v1" callerMarker
                  let aiEditedApp = makeApp "fp-wd-v2-edited" editedMarker

                  let expectedSockPath = TuiBridgePaths.resolveSocketPath None tuiHostApp.EffectiveWorkDir tuiHostApp.RootCommand.Name
                  let subcmdSockPath = TuiBridgePaths.resolveSocketPath None subDocsDir tuiHostApp.RootCommand.Name
                  Expect.notEqual expectedSockPath subcmdSockPath "Precondition: root and subcommand workdir socket paths must differ"

                  try
                      let opts =
                          { TuiOptions.Default with
                              SocketPathOverride = None
                              EntryFingerprintOverride = Some "fp-wd-v1"
                              BridgePolicy = TuiBridgePolicy.AiOnly }

                      use session = TuiSession.CreateHeadless (tuiHostApp, options = opts, initialWidth = 120, initialHeight = 34)
                      Expect.isTrue (File.Exists expectedSockPath) $"Expected TuiSession listening on root socket {expectedSockPath}"
                      Expect.isFalse (File.Exists subcmdSockPath) "Subcommand workdir socket path must not be created"

                      // 1. ExecuteInTui: AI caller invoking 'docs' (with subcommand workdir "docs") connects to root socket and runs inside subDocsDir
                      use out1 = new StringWriter (NewLine = "\n")
                      use err1 = new StringWriter (NewLine = "\n")
                      let res1 = aiCallerApp.Invoke ([ "docs" ], output = out1, error = err1, envReader = mapEnv [ "CLAUDECODE", "1" ])
                      Expect.equal res1.ExitCode 0 $"Expected bridged subcommand 'docs' exit 0, stderr: {err1}"
                      Expect.equal hostMarker.Value 1 "Expected 'docs' executed inside TuiSession host"
                      Expect.equal callerMarker.Value 0 "Expected AI caller not to execute locally when fingerprints match"
                      Expect.equal
                          (Path.GetFullPath observedStageWorkDir.Value)
                          (Path.GetFullPath subDocsDir)
                          "Expected StageCommand inside ExecuteInTui to run in subcommand workdir"
                      Expect.equal session.TotalRunCount 1 "Expected TuiSession to record bridged 'docs' run"

                      // 2. ExecuteInTui ActionCommand with subcommand workdir also connects and runs inside subDocsDir
                      use outAct = new StringWriter (NewLine = "\n")
                      let resAct = aiCallerApp.Invoke ([ "docs-action" ], output = outAct, envReader = mapEnv [ "CLAUDECODE", "1" ])
                      Expect.equal resAct.ExitCode 0 "Expected bridged 'docs-action' exit 0"
                      Expect.equal
                          (Path.GetFullPath observedActionWorkDir.Value)
                          (Path.GetFullPath subDocsDir)
                          "Expected ActionCommand inside ExecuteInTui to run in subcommand workdir"
                      Expect.equal session.TotalRunCount 2 "Expected TuiSession to record bridged 'docs-action' run"

                      // 3. TelemetryOnly: fingerprint-mismatched AI caller invoking 'docs' still discovers root socket and runs locally in subDocsDir
                      observedStageWorkDir.Value <- ""
                      use outTel = new StringWriter (NewLine = "\n")
                      let resTel = aiEditedApp.Invoke ([ "docs" ], output = outTel, envReader = mapEnv [ "CLAUDECODE", "1" ])
                      Expect.equal resTel.ExitCode 0 "Expected TelemetryOnly 'docs' exit 0"
                      Expect.equal editedMarker.Value 1 "Expected TelemetryOnly caller to execute locally"
                      Expect.equal
                          (Path.GetFullPath observedStageWorkDir.Value)
                          (Path.GetFullPath subDocsDir)
                          "Expected TelemetryOnly StageCommand to run in subcommand workdir"
                      Expect.equal session.TotalRunCount 3 "Expected TuiSession to record TelemetryOnly 'docs' run via root socket"
                  finally
                      if File.Exists expectedSockPath then
                          try
                              File.Delete expectedSockPath
                          with _ ->
                              ())
          } ]

let private disconnectCancellationTests =
    testList
        "disconnect-cancellation"
        [ test
              "Client disconnect cancellation (Review Focus #2): closing raw client Unix socket mid-run cancels BeginBridgedExecution within 2s and keeps server listening" {
              withSocketPath (fun sockPath ->
                  use enteredSlow = new ManualResetEventSlim (false)
                  use cancelledSlow = new ManualResetEventSlim (false)

                  let handler =
                      RecordingBridgeHandler (
                          "fp-cancel-1",
                          fun _ cmdPath _ _ _ streamWriter ct ->
                              if cmdPath = [ "slow" ] then
                                  task {
                                      enteredSlow.Set ()
                                      streamWriter StdStream.Out "slow-started\n"

                                      try
                                          do! Task.Delay (TimeSpan.FromSeconds 30.0, ct)

                                          return
                                              { ExitCode = 0; Outcome = StageOutcome.Succeeded; Elapsed = TimeSpan.Zero; Reports = []; Timings = [] }
                                      with :? OperationCanceledException when ct.IsCancellationRequested ->
                                          cancelledSlow.Set ()

                                          return
                                              { ExitCode = 130
                                                Outcome = StageOutcome.Cancelled
                                                Elapsed = TimeSpan.Zero
                                                Reports = []
                                                Timings = [] }
                                  }
                              else
                                  streamWriter StdStream.Out "pong\n"

                                  Task.FromResult (
                                      { ExitCode = 0
                                        Outcome = StageOutcome.Succeeded
                                        Elapsed = TimeSpan.FromMilliseconds 1.0
                                        Reports = []
                                        Timings = [] }
                                  )
                      )

                  use server = new TuiBridgeServer (sockPath, handler)
                  Expect.isTrue server.IsListening "Expected server listening before raw disconnect test"

                  do
                      let rawSocket = new Socket (AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified)
                      rawSocket.Connect (UnixDomainSocketEndPoint (sockPath))

                      let helloJson =
                          """{"formatVersion":1,"entryFingerprint":"fp-cancel-1","isAi":true,"commandPath":["slow"],"args":["slow"],"cwd":".","env":[["AI_AGENT","1"]]}"""
                          + "\n"

                      let helloBytes = utf8NoBom.GetBytes (helloJson)
                      rawSocket.Send (helloBytes) |> ignore

                      Expect.isTrue (enteredSlow.Wait (TimeSpan.FromSeconds 5.0)) "Expected server to enter slow BeginBridgedExecution"

                      // Send non-EOF, non-cancel lines first to verify disconnectMonitorTask keeps looping across benign lines
                      rawSocket.Send (utf8NoBom.GetBytes ("\nnoop\n"))
                      |> ignore
                      Thread.Sleep (40)
                      Expect.isFalse cancelledSlow.IsSet "Non-cancel lines must not cancel BeginBridgedExecution prematurely"

                      let sw = Stopwatch.StartNew ()
                      rawSocket.Close ()
                      rawSocket.Dispose ()

                      let cancelledInTime = cancelledSlow.Wait (TimeSpan.FromSeconds 2.0)
                      sw.Stop ()

                      Expect.isTrue
                          cancelledInTime
                          $"Expected BeginBridgedExecution CancellationToken to cancel within 2s on client socket close (elapsed {sw.ElapsedMilliseconds}ms)"

                  Expect.isTrue server.IsListening "Server must remain listening after abrupt client disconnect"

                  // Verify subsequent client succeeds cleanly against the same server
                  let pingApp =
                      cli {
                          cliName "cancel-cli"
                          extension (makeBridgeExtension TuiBridgePolicy.AiOnly sockPath "fp-cancel-1")
                          command "ping" { return 0 }
                      }

                  use pingOut = new StringWriter (NewLine = "\n")
                  let pingRes = pingApp.Invoke ([ "ping" ], output = pingOut, envReader = mapEnv [ "AI_AGENT", "1" ])
                  Expect.equal pingRes.ExitCode 0 "Expected subsequent bridged client to succeed"
                  Expect.equal (pingOut.ToString().Trim()) "pong" "Expected pong output from healthy server after disconnect")
          } ]

let private telemetryFallbackAndContentionTests =
    testList
        "telemetry-fallback-and-contention"
        [ test
              "Script-modified TelemetryOnly fallback (Review Focus #3): mismatched EntryFingerprint executes fresh CliApp locally and streams telemetry to server" {
              withSocketPath (fun sockPath ->
                  let handler =
                      RecordingBridgeHandler (
                          "fp-server-old",
                          fun _ _ _ _ _ _ _ -> failwith "BeginBridgedExecution must NOT run when EntryFingerprint differs"
                      )

                  use server = new TuiBridgeServer (sockPath, handler)
                  Expect.isTrue server.IsListening "Expected server listening"

                  let mutable localRuns = 0

                  let modifiedApp =
                      cli {
                          cliName "script-cli"
                          extension (makeBridgeExtension TuiBridgePolicy.AiOnly sockPath "fp-client-modified")

                          command "verify" {
                              stage "fresh-outer" {
                                  stage "fresh-inner" {
                                      proc {
                                          let! ctx = Proc.context
                                          Interlocked.Increment (&localRuns) |> ignore
                                          ctx.WriteLine ("fresh-local-line")
                                      }

                                      probeCmd "streams" [ "fresh-child-out"; "fresh-child-err"; "0" ]
                                  }
                              }
                          }
                      }

                  use outW = new StringWriter (NewLine = "\n")
                  use errW = new StringWriter (NewLine = "\n")
                  let res = modifiedApp.Invoke ([ "verify" ], output = outW, error = errW, envReader = mapEnv [ "AI_AGENT", "1" ])

                  Expect.equal res.ExitCode 0 "Expected local TelemetryOnly fallback run to exit 0"
                  Expect.equal localRuns 1 "Expected fresh local stage body to execute locally"
                  Expect.equal handler.BridgedCalls.Length 0 "Expected 0 BeginBridgedExecution calls on fingerprint mismatch"

                  match RunReportDoc.codec.Decode (outW.ToString().Trim()) with
                  | Error err -> failtest $"Expected valid RunReportDoc from local AI execution, got: {err.Message}"
                  | Ok doc ->
                      Expect.equal doc.ExitCode 0 "Expected RunReportDoc exitCode 0"
                      Expect.equal doc.Stages[0].Name "fresh-outer" "Expected fresh-outer stage in local report"

                  Expect.equal handler.TelemetryRuns.Length 1 "Expected 1 BeginTelemetryRun call on server"
                  let telRun = handler.TelemetryRuns[0]
                  Expect.equal telRun.Origin RemoteRunOrigin.BridgedAiTelemetryOnly "Expected BridgedAiTelemetryOnly origin"
                  Expect.stringContains telRun.CommandSummary "verify" "Expected commandSummary to describe invoked command"

                  let startedPaths = handler.TelemetryStagesStarted |> List.map snd
                  Expect.equal
                      startedPaths
                      [ [ "fresh-outer" ]; [ "fresh-outer"; "fresh-inner" ] ]
                      "Expected hierarchical stage starts streamed to TUI"

                  let outCombined =
                      handler.TelemetryOutputs
                      |> List.filter (fun (id, _, s, _) -> id = telRun.RunId && s = StdStream.Out)
                      |> List.map (fun (_, _, _, t) -> t)
                      |> String.concat ""

                  let errCombined =
                      handler.TelemetryOutputs
                      |> List.filter (fun (id, _, s, _) -> id = telRun.RunId && s = StdStream.Err)
                      |> List.map (fun (_, _, _, t) -> t)
                      |> String.concat ""

                  Expect.stringContains outCombined "fresh-local-line" "Expected Proc.context.WriteLine streamed to TUI"
                  Expect.stringContains outCombined "fresh-child-out" "Expected child stdout streamed to TUI"
                  Expect.stringContains errCombined "fresh-child-err" "Expected child stderr streamed to TUI"

                  let outputPaths =
                      handler.TelemetryOutputs
                      |> List.filter (fun (id, _, _, _) -> id = telRun.RunId)
                      |> List.map (fun (_, p, _, _) -> p)
                      |> List.distinct

                  Expect.contains outputPaths [ "fresh-outer"; "fresh-inner" ] "Expected stagePath preserved on OnTelemetryOutput"

                  let completedStagePaths =
                      handler.TelemetryStagesCompleted
                      |> List.map (fun (_, p, _, _, _) -> p)
                  Expect.equal
                      completedStagePaths
                      [ [ "fresh-outer"; "fresh-inner" ]; [ "fresh-outer" ] ]
                      "Expected hierarchical stage paths streamed on OnTelemetryStageCompleted"

                  Expect.equal handler.TelemetryRunsCompleted.Length 1 "Expected 1 OnTelemetryRunCompleted event"
                  let doneRunId, doneCode, doneOutcome, _ = handler.TelemetryRunsCompleted[0]
                  Expect.equal doneRunId telRun.RunId "Expected matching runId on completion"
                  Expect.equal doneCode 0 "Expected exitCode 0 on OnTelemetryRunCompleted"
                  Expect.equal doneOutcome StageOutcome.Succeeded "Expected StageOutcome.Succeeded on OnTelemetryRunCompleted")
          }

          test
              "TelemetryOnly masks Opt.sensitive, Arg.sensitive, env-default secrets, and Cmd.secret across CommandSummary, stage events, outputs, and Completed outcome" {
              withSocketPath (fun sockPath ->
                  let handler =
                      RecordingBridgeHandler (
                          "fp-server-v1",
                          fun _ _ _ _ _ _ _ -> failwith "BeginBridgedExecution must NOT run when EntryFingerprint differs"
                      )

                  use server = new TuiBridgeServer (sockPath, handler)
                  Expect.isTrue server.IsListening "Expected server listening"

                  let cliSecret = "CLI_SECRET_VALUE_901"
                  let posSecret = "POS_SECRET_VALUE_902"
                  let envSecret = "ENV_SECRET_VALUE_903"
                  let cmdSecret = "CMD_SECRET_VALUE_904"

                  let apiKeyOpt = Opt.string "--api-key" |> Opt.sensitive

                  let envKeyOpt =
                      Opt.stringOption "--env-token"
                      |> Opt.defFromEnv "TELEMETRY_SECRET_ENV"
                      |> Opt.sensitive

                  let posSecretArg = Arg.string "target-token" |> Arg.sensitive

                  let secretStampProd =
                      produce "secret-stamp" {
                          return!
                              probeCmd "echo-args" [ "ok" ]
                              |> Cmd.secretArg cmdSecret
                              |> Proc.text
                      }

                  let secretApp =
                      cli {
                          cliName "secret-telemetry-cli"
                          extension (makeBridgeExtension TuiBridgePolicy.AiOnly sockPath "fp-client-v2")

                          command "deploy" {
                              stage "active-stage" {
                                  let! _ = secretStampProd
                                  and! apiKey = apiKeyOpt
                                  and! envTok = envKeyOpt
                                  and! posTok = posSecretArg

                                  proc {
                                      let! ctx = Proc.context
                                      let envStr = defaultArg envTok ""
                                      ctx.WriteLine ($"deploying key={apiKey} pos={posTok} env={envStr} cmd={cmdSecret}")
                                  }

                                  probeCmd "streams" [ $"out-{apiKey}-{cmdSecret}"; $"err-{posTok}-{envSecret}"; "0" ]
                                  |> Cmd.secretArg cmdSecret

                                  stage "skipped-child" {
                                      Stage.when' (false, $"child-skip {apiKey} {posTok} {envSecret} {cmdSecret}")
                                      cmd $"dotnet --version"
                                  }
                              }
                          }

                          command "skip-all" {
                              stage "top-skipped" {
                                  let! _ = secretStampProd
                                  and! apiKey = apiKeyOpt
                                  and! envTok = envKeyOpt
                                  and! posTok = posSecretArg

                                  let envStr = defaultArg envTok ""
                                  Stage.when' (false, $"top-skip {apiKey} {posTok} {envStr} {cmdSecret}")
                                  cmd $"dotnet --version"
                              }
                          }
                      }

                  let runEnv = mapEnv [ "AI_AGENT", "1"; "TELEMETRY_SECRET_ENV", envSecret ]

                  use out1 = new StringWriter (NewLine = "\n")
                  use err1 = new StringWriter (NewLine = "\n")

                  let res1 =
                      secretApp.Invoke ([ "deploy"; "--api-key"; cliSecret; posSecret ], output = out1, error = err1, envReader = runEnv)

                  Expect.equal res1.ExitCode 0 $"Expected deploy exit 0, stderr: {err1}"

                  use out2 = new StringWriter (NewLine = "\n")
                  use err2 = new StringWriter (NewLine = "\n")

                  let res2 =
                      secretApp.Invoke ([ "skip-all"; $"--api-key={cliSecret}"; posSecret ], output = out2, error = err2, envReader = runEnv)

                  Expect.equal res2.ExitCode 0 $"Expected skip-all exit 0, stderr: {err2}"

                  Expect.equal handler.TelemetryRuns.Length 2 "Expected 2 telemetry runs recorded"
                  Expect.equal handler.TelemetryRunsCompleted.Length 2 "Expected 2 telemetry run completions recorded"

                  // Verify top-level skipped run completion carries masked StageOutcome.Skipped reason
                  let _, skipCode, skipOutcome, _ = handler.TelemetryRunsCompleted[1]
                  Expect.equal skipCode 0 "Expected skip-all exitCode = 0"
                  Expect.equal
                      skipOutcome
                      (StageOutcome.Skipped (ValueSome "top-skip *** *** *** ***"))
                      "Expected masked skip reason on OnTelemetryRunCompleted"

                  // Assert zero secret substrings across ALL telemetry records received by server handler
                  let allSecrets = [ cliSecret; posSecret; envSecret; cmdSecret ]

                  let assertNoSecretLeak (label: string) (text: string) =
                      for sec in allSecrets do
                          Expect.isFalse (text.Contains (sec, StringComparison.Ordinal)) $"Leaked secret '{sec}' in {label}: {text}"

                  for r in handler.TelemetryRuns do
                      assertNoSecretLeak "TelemetryRuns.CommandSummary" r.CommandSummary
                      Expect.stringContains r.CommandSummary "***" "Expected masked placeholder in CommandSummary"

                  for _, path in handler.TelemetryStagesStarted do
                      for seg in path do
                          assertNoSecretLeak "TelemetryStagesStarted" seg

                  for _, _, _, txt in handler.TelemetryOutputs do
                      assertNoSecretLeak "TelemetryOutputs" txt

                  for _, stgPath, stgOut, _, stgFailures in handler.TelemetryStagesCompleted do
                      for seg in stgPath do
                          assertNoSecretLeak "TelemetryStagesCompleted.stagePath" seg

                      for failDiag in stgFailures do
                          assertNoSecretLeak "TelemetryStagesCompleted.failures" failDiag

                      match stgOut with
                      | StageOutcome.Skipped (ValueSome r) -> assertNoSecretLeak "TelemetryStagesCompleted.outcome" r
                      | _ -> ()

                  for _, _, runOut, _ in handler.TelemetryRunsCompleted do
                      match runOut with
                      | StageOutcome.Skipped (ValueSome r) -> assertNoSecretLeak "TelemetryRunsCompleted.outcome" r
                      | _ -> ())
          }

          test
              "Second TUI contention safety: starting second TuiBridgeServer on live socket sets IsListening = false and disposing it leaves first server intact" {
              withSocketPath (fun sockPath ->
                  let handler1 =
                      RecordingBridgeHandler (
                          "fp-shared",
                          fun _ _ _ _ _ streamWriter _ ->
                              streamWriter StdStream.Out "from-server-1\n"

                              Task.FromResult (
                                  { ExitCode = 0
                                    Outcome = StageOutcome.Succeeded
                                    Elapsed = TimeSpan.FromMilliseconds 1.0
                                    Reports = []
                                    Timings = [] }
                              )
                      )

                  let handler2 =
                      RecordingBridgeHandler ("fp-shared", fun _ _ _ _ _ _ _ -> failwith "Second server must never receive client traffic")

                  use server1 = new TuiBridgeServer (sockPath, handler1)
                  Expect.isTrue server1.IsListening "Expected first server to be listening"
                  Expect.isTrue (File.Exists sockPath) "Expected socket file present on disk"

                  do
                      use server2 = new TuiBridgeServer (sockPath, handler2)
                      Expect.isFalse server2.IsListening "Second contending TuiBridgeServer must report IsListening = false"
                      Expect.isTrue server1.IsListening "First server must remain IsListening = true while second server exists"
                      Expect.isTrue (File.Exists sockPath) "Second server must not unlink first server's socket file"

                  // After server2.Dispose(), server1's socket file and accept loop must still be intact
                  Expect.isTrue (File.Exists sockPath) "Disposing second server must leave first server's socket file intact"
                  Expect.isTrue server1.IsListening "First server must remain IsListening = true after second server disposes"

                  let clientApp =
                      cli {
                          cliName "contend-cli"
                          extension (makeBridgeExtension TuiBridgePolicy.AiOnly sockPath "fp-shared")
                          command "run" { return 0 }
                      }

                  use outW = new StringWriter (NewLine = "\n")
                  let res = clientApp.Invoke ([ "run" ], output = outW, envReader = mapEnv [ "AI_AGENT", "1" ])
                  Expect.equal res.ExitCode 0 "Expected client routed to server1 to succeed"
                  Expect.equal (outW.ToString().Trim()) "from-server-1" "Expected response from server1"
                  Expect.equal handler1.BridgedCalls.Length 1 "Expected server1 to handle request"
                  Expect.equal handler2.BridgedCalls.Length 0 "Expected server2 to handle 0 requests")
          }

          test "Ranvier.Build, Ranvier.Build.Recipes, and Ranvier.Build.Tui carry zero Printf* metadata references for clean NativeAOT trimming" {
              let assemblies =
                  [ "Ranvier.Build.dll", typeof<CliApp>.Assembly.Location
                    "Ranvier.Build.Recipes.dll", typeof<Dotnet.FantomasConfig>.Assembly.Location
                    "Ranvier.Build.Tui.dll", typeof<TuiTheme>.Assembly.Location ]

              for label, asmPath in assemblies do
                  Expect.isTrue (File.Exists asmPath) $"Expected {label} on disk at {asmPath}"

                  use fs = File.OpenRead (asmPath)
                  use pe = new PEReader (fs)
                  let mr = pe.GetMetadataReader ()
                  let hits = ResizeArray<string>()

                  for handle in mr.TypeReferences do
                      let tr = mr.GetTypeReference (handle)
                      let name = mr.GetString (tr.Name)

                      if name.Contains ("Printf", StringComparison.OrdinalIgnoreCase) then
                          hits.Add ("TypeRef:" + name)

                  for handle in mr.MemberReferences do
                      let mem = mr.GetMemberReference (handle)
                      let name = mr.GetString (mem.Name)

                      if name.Contains ("Printf", StringComparison.OrdinalIgnoreCase) then
                          hits.Add ("MemberRef:" + name)

                  Expect.isEmpty (List.ofSeq hits) $"Expected zero Printf* metadata references in {label}, found: {String.Join (',', hits)}"
          } ]

let tests =
    testList
        "TuiBridge"
        [ pathAndFingerprintTests
          missFastPathAndStaleCleanupTests
          warmExecuteInTuiTests
          disconnectCancellationTests
          telemetryFallbackAndContentionTests ]
