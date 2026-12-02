module Ranvier.Build.Tests.CommandAndExplainTests

open System
open System.Collections.Concurrent
open System.Diagnostics
open System.IO
open System.Text
open System.Text.RegularExpressions
open System.Threading
open System.Threading.Tasks
open Expecto
open Ranvier.Build
open Ranvier.Build.Wire
open Ranvier.Dag
open Ranvier.Terminal

let private probeCmd (mode: string) (extraArgs: string list) : Cmd =
    let apphost = ChildProbePath.apphost ()

    if File.Exists apphost then
        Cmd.exec apphost (mode :: extraArgs)
    else
        Cmd.exec "dotnet" (ChildProbePath.resolve () :: mode :: extraArgs)

let private withTempDir (prefix: string) (action: string -> unit) : unit =
    let dir = Path.Combine (Path.GetTempPath (), $"ranvier-cli-{prefix}-{Guid.NewGuid ():N}")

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
    let dict = System.Collections.Generic.Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)

    for k, v in pairs do
        dict[k] <- v

    fun key ->
        let mutable found = ""
        if dict.TryGetValue (key, &found) then Some found else None

let private ansiRegex = Regex (@"\x1b\[[0-9;?]*[A-Za-z]", RegexOptions.Compiled)

let private stripAnsi (text: string) : string =
    ansiRegex.Replace (text, "")

let private isProcessAlive (pid: int) : bool =
    try
        use p = Process.GetProcessById (pid)
        not p.HasExited
    with
    | :? ArgumentException
    | :? InvalidOperationException -> false

let private aiEnvironmentTests =
    testList
        "ai-environment"
        [ test "AiEnvironment.detectWith evaluates lazily per invocation and honours RANVIER_BUILD_DISABLE_AI" {
              let mutable reads = 0

              let reader key =
                  reads <- reads + 1

                  if String.Equals (key, "CLAUDECODE", StringComparison.OrdinalIgnoreCase) then
                      Some "1"
                  else
                      None

              let detected = AiEnvironment.detectWith reader
              Expect.equal reads 0 "Expected detectWith to stay lazy before .Value is evaluated"
              Expect.isTrue detected.Value "Expected CLAUDECODE=1 to detect AI environment"
              Expect.isGreaterThan reads 0 "Expected .Value to consult envReader"

              for marker in [ "AGENT"; "AI_AGENT"; "CLAUDECODE"; "CODEX_SANDBOX"; "GEMINI_CLI"; "CURSOR_TRACE_ID"; "ANTIGRAVITY_AGENT" ] do
                  Expect.isTrue
                      (AiEnvironment.detectWith (mapEnv [ marker, "active-token" ])).Value
                      $"Expected marker {marker} to enable AI detection"

                  Expect.isFalse (AiEnvironment.detectWith (mapEnv [ marker, "0" ])).Value $"Expected {marker}=0 to stay false"

                  Expect.isFalse (AiEnvironment.detectWith (mapEnv [ marker, " false " ])).Value $"Expected {marker}=false to stay false"

              Expect.isFalse
                  (AiEnvironment.detectWith (mapEnv [ "AGENT", "1"; "RANVIER_BUILD_DISABLE_AI", "1" ])).Value
                  "Expected RANVIER_BUILD_DISABLE_AI=1 to suppress AI detection"

              Expect.isFalse
                  (AiEnvironment.detectWith (mapEnv [ "AGENT", "1"; "RANVIER_BUILD_DISABLE_AI", "true" ])).Value
                  "Expected RANVIER_BUILD_DISABLE_AI=true to suppress AI detection"

              Expect.isTrue
                  (AiEnvironment.detectWith (mapEnv [ "AGENT", "1"; "RANVIER_BUILD_DISABLE_AI", "0" ])).Value
                  "Expected RANVIER_BUILD_DISABLE_AI=0 to keep AI detection enabled"

              Expect.isTrue
                  (AiEnvironment.detectWith (mapEnv [ "AGENT", "1"; "RANVIER_BUILD_DISABLE_AI", " off " ])).Value
                  "Expected RANVIER_BUILD_DISABLE_AI=off to keep AI detection enabled"
          } ]

let private argsTests =
    testList
        "script-args"
        [ test "Args.scriptArgs and Args.scriptName handle fsi argv with and without -- separator" {
              let argvDirect = [| "fsi.dll"; "build.fsx"; "test"; "--quick" |]

              Expect.equal (Args.scriptArgs argvDirect) [| "test"; "--quick" |] "Expected direct fsi args after script"

              Expect.equal (Args.scriptName argvDirect) (ValueSome "build.fsx") "Expected scriptName ValueSome build.fsx"

              let argvDashDash = [| "fsi.dll"; "build.fsx"; "--"; "test"; "--quick" |]

              Expect.equal (Args.scriptArgs argvDashDash) [| "test"; "--quick" |] "Expected -- separator stripped once"

              Expect.equal (Args.scriptName argvDashDash) (ValueSome "build.fsx") "Expected scriptName ValueSome build.fsx"

              let argvExecWithTrailingDash =
                  [| "/usr/share/dotnet/sdk/10.0.100/FSharp/fsi.dll"
                     "--exec"
                     "/repo/scripts/ci-build.fsx"
                     "--"
                     "test"
                     "--"
                     "--filter"
                     "smoke" |]

              Expect.equal
                  (Args.scriptArgs argvExecWithTrailingDash)
                  [| "test"; "--"; "--filter"; "smoke" |]
                  "Expected only the fsi separator '--' removed while preserving downstream '--'"

              Expect.equal (Args.scriptName argvExecWithTrailingDash) (ValueSome "ci-build.fsx") "Expected basename of .fsx path"

              Expect.equal (Args.scriptName [| "MyCompiledTool.dll"; "build" |]) ValueNone "Expected ValueNone when no .fsx"
          } ]

let private actionCommandTests =
    testList
        "action-command"
        [ test
              "ActionCommand writes directly to output with zero stage chrome or unsolicited JSON trailer even under AGENT=1, omits --report and --no-cache from --schema, and returns custom exit code" {
              let whoArg =
                  Arg.string "who"
                  |> Arg.description "Recipient name"

              let loudOpt =
                  Opt.flag "--loud"
                  |> Opt.alias "-l"
                  |> Opt.description "Shout greeting"

              let greetCmd =
                  command "greet" {
                      description "Print a friendly greeting"
                      let! who = whoArg
                      and! loud = loudOpt
                      let! ctx = Command.context

                      let text =
                          if loud then
                              $"HELLO, {who.ToUpperInvariant ()}!"
                          else
                              $"Hello, {who}!"

                      ctx.Out.WriteLine (text)
                      return 42
                  }

              let app =
                  cli {
                      description "Sample utility CLI"
                      greetCmd
                  }

              use outWriter = new StringWriter (NewLine = "\n")
              use errWriter = new StringWriter (NewLine = "\n")

              let res =
                  app.Invoke ([ "greet"; "Ranvier"; "--loud" ], output = outWriter, error = errWriter, envReader = mapEnv [ "AGENT", "1" ])

              Expect.equal res.ExitCode 42 "Expected custom exit code 42 from ActionCommand"
              Expect.isEmpty res.Reports "Expected zero ScopeReports on ActionCommand"
              Expect.isEmpty res.Timings "Expected zero StageTimings on ActionCommand"

              Expect.equal (outWriter.ToString ()) "HELLO, RANVIER!\n" "Expected clean direct output with zero banners, table, or JSON trailer"

              Expect.equal (errWriter.ToString ()) "" "Expected empty stderr"

              // Inspect --schema on greet even without supplying required positional 'who'
              use schemaOut = new StringWriter (NewLine = "\n")
              use schemaErr = new StringWriter (NewLine = "\n")

              let schemaRes = app.Invoke ([ "greet"; "--schema" ], output = schemaOut, error = schemaErr)

              Expect.equal schemaRes.ExitCode 0 $"Expected exit 0 for greet --schema, stderr: {schemaErr}"

              match SchemaDoc.codec.Decode (schemaOut.ToString ()) with
              | Error err -> failtest $"Failed to decode greet --schema JSON: {err}\nRaw:\n{schemaOut}"
              | Ok doc ->
                  Expect.equal doc.FormatVersion 1 "Expected SchemaDoc FormatVersion = 1"
                  Expect.equal doc.Command.Name "greet" "Expected command name 'greet'"
                  Expect.equal doc.Command.Kind CommandKind.Action "Expected CommandKind.Action"
                  Expect.isEmpty doc.Command.Stages "Expected empty Stages on ActionCommand"
                  Expect.isFalse doc.Command.HasDiskCache "Expected HasDiskCache = false"
                  let optNames = doc.Command.Options |> List.map _.Name
                  Expect.contains optNames "--loud" "Expected user option --loud in schema"
                  Expect.contains optNames "--schema" "Expected built-in --schema in schema"
                  Expect.contains optNames "--explain" "Expected built-in --explain in schema"
                  Expect.isFalse (List.contains "--report" optNames) "ActionCommand must NOT register --report"
                  Expect.isFalse (List.contains "--no-cache" optNames) "ActionCommand must NOT register --no-cache"
          }

          test
              "ActionCommand supports Result<unit, string>, async Task handlers, Cmd steps, and lets consumer --json option win over built-in reserve" {
              let userJsonOpt = Opt.string "--json" |> Opt.def "custom-payload"

              let resultCmd =
                  command "check" {
                      let! failMsg = Opt.stringOption "--fail"

                      fun (ctx: CommandContext) ->
                          task {
                              match failMsg with
                              | Some msg -> return Error msg
                              | None ->
                                  do! ctx.Out.WriteLineAsync ("all good")
                                  return Ok ()
                          }
                  }

              let conflictCmd =
                  command "emit" {
                      let! j = userJsonOpt
                      let! ctx = Command.context
                      ctx.Out.WriteLine ($"user-json={j}")
                  }

              let app =
                  cli {
                      resultCmd
                      conflictCmd
                  }

              use okOut = new StringWriter (NewLine = "\n")
              let okRes = app.Invoke ([ "check" ], output = okOut)
              Expect.equal okRes.ExitCode 0 "Expected Ok() handler to exit 0"
              Expect.equal (okOut.ToString ()) "all good\n" "Expected handler stdout"

              use failOut = new StringWriter (NewLine = "\n")
              use failErr = new StringWriter (NewLine = "\n")

              let failRes = app.Invoke ([ "check"; "--fail"; "lint failed" ], output = failOut, error = failErr)

              Expect.equal failRes.ExitCode 1 "Expected Error msg handler to exit 1"

              Expect.stringContains (failErr.ToString ()) "lint failed" "Expected failure message written to error writer"

              use conflictOut = new StringWriter (NewLine = "\n")

              let conflictRes = app.Invoke ([ "emit"; "--json"; "my-value" ], output = conflictOut)

              Expect.equal conflictRes.ExitCode 0 "Expected consumer --json option to win cleanly"

              Expect.equal (conflictOut.ToString ()) "user-json=my-value\n" "Expected consumer --json string value bound"

              let directCode = runCli [ "ping" ] { command "ping" { return 7 } }

              Expect.equal directCode 7 "Expected runCli to return ActionCommand exit code directly"
          } ]

let private stageAndGroupCommandTests =
    testList
        "stage-and-group-commands"
        [ test
              "StageCommand registers --report, registers --no-cache iff HasDiskCache is true, honours AGENT=1 / --json false / RANVIER_BUILD_DISABLE_AI, and writes indented --report" {
              withTempDir "stage-cmd" (fun dir ->
                  let srcFile = Path.Combine (dir, "File.txt")
                  File.WriteAllText (srcFile, "v1\n")

                  let restoreRan = ref 0
                  let buildRan = ref 0

                  let restoreStage = stage "restore" { do! Proc.ofTask (fun _ -> task { Interlocked.Increment (restoreRan) |> ignore }) }

                  let buildStage = stage "build" { do! Proc.ofTask (fun _ -> task { Interlocked.Increment (buildRan) |> ignore }) }

                  let cachedStage =
                      stage "compile-cached" { do! Proc.ofTask (fun _ -> task { Interlocked.Increment (buildRan) |> ignore }) }
                      |> Stage.cacheByFiles "compile-cached" { Root = dir; Include = [ "*.txt" ]; Exclude = [] }

                  let uncachedCi =
                      command "ci" {
                          description "Uncached pipeline"
                          restoreStage
                          buildStage
                      }

                  let cachedCi =
                      command "ci-cached" {
                          description "Cached pipeline"
                          restoreStage
                          cachedStage
                      }

                  let app =
                      cli {
                          uncachedCi
                          cachedCi
                      }

                  // 1. Check --schema on uncached vs cached StageCommand
                  use schemaUncachedOut = new StringWriter (NewLine = "\n")
                  let sRes1 = app.Invoke ([ "ci"; "--schema" ], output = schemaUncachedOut)
                  Expect.equal sRes1.ExitCode 0 "Expected ci --schema exit 0"

                  match SchemaDoc.codec.Decode (schemaUncachedOut.ToString ()) with
                  | Error e -> failtest $"Decode ci --schema failed: {e}"
                  | Ok doc ->
                      let opts = doc.Command.Options |> List.map _.Name
                      Expect.equal doc.Command.Kind CommandKind.Stages "Expected CommandKind.Stages"
                      Expect.equal doc.Command.Stages [ "restore"; "build" ] "Expected declared stage names"
                      Expect.isFalse doc.Command.HasDiskCache "Expected HasDiskCache = false on uncached ci"
                      Expect.contains opts "--report" "Expected --report on StageCommand"

                      Expect.isFalse (List.contains "--no-cache" opts) "Expected --no-cache OMITTED when HasDiskCache = false"

                  use schemaCachedOut = new StringWriter (NewLine = "\n")
                  let sRes2 = app.Invoke ([ "ci-cached"; "--schema" ], output = schemaCachedOut)
                  Expect.equal sRes2.ExitCode 0 "Expected ci-cached --schema exit 0"

                  match SchemaDoc.codec.Decode (schemaCachedOut.ToString ()) with
                  | Error e -> failtest $"Decode ci-cached --schema failed: {e}"
                  | Ok doc ->
                      let opts = doc.Command.Options |> List.map _.Name
                      Expect.isTrue doc.Command.HasDiskCache "Expected HasDiskCache = true on cached ci"
                      Expect.contains opts "--report" "Expected --report on cached StageCommand"
                      Expect.contains opts "--no-cache" "Expected --no-cache REGISTERED when HasDiskCache = true"

                  // 2. Under AGENT=1, emits compact RunReportDoc JSON decodable via RunReportDoc.codec.Decode
                  use agentOut = new StringWriter (NewLine = "\n")

                  let agentRes = app.Invoke ([ "ci" ], output = agentOut, envReader = mapEnv [ "AGENT", "1" ])

                  Expect.equal agentRes.ExitCode 0 "Expected ci under AGENT=1 to exit 0"
                  let agentStdout = agentOut.ToString().Trim()

                  Expect.isFalse (agentStdout.Contains '\n') $"Expected compact single-line JSON under AGENT=1, got:\n{agentStdout}"

                  match RunReportDoc.codec.Decode (agentStdout) with
                  | Error e -> failtest $"Failed to decode compact RunReportDoc under AGENT=1: {e}\nRaw:\n{agentStdout}"
                  | Ok reportDoc ->
                      Expect.equal reportDoc.ExitCode 0 "Expected ExitCode = 0 in RunReportDoc"
                      Expect.equal reportDoc.Outcome Succeeded "Expected Succeeded in RunReportDoc"

                      Expect.equal (reportDoc.Stages |> List.map _.Name) [ "restore"; "build" ] "Expected stage reports"

                  // 3. Under AGENT=1 with --json false, omits JSON and renders human text
                  use humanOverrideOut = new StringWriter (NewLine = "\n")

                  let humanOverrideRes =
                      app.Invoke ([ "ci"; "--json"; "false" ], output = humanOverrideOut, envReader = mapEnv [ "AGENT", "1" ])

                  Expect.equal humanOverrideRes.ExitCode 0 "Expected exit 0"

                  Expect.isError (RunReportDoc.codec.Decode (humanOverrideOut.ToString().Trim())) "Expected human text, not JSON, when --json false"

                  Expect.stringContains (humanOverrideOut.ToString ()) "restore" "Expected stage summary in human text"

                  // 4. Under AGENT=1 + RANVIER_BUILD_DISABLE_AI=1, omits JSON by default, while explicit --json re-enables it, and --report writes indented JSON
                  let reportPath = Path.Combine (dir, "reports", "ci-report.json")
                  use disabledAiOut = new StringWriter (NewLine = "\n")

                  let disabledAiRes =
                      app.Invoke (
                          [ "ci"; "--report"; reportPath ],
                          output = disabledAiOut,
                          envReader = mapEnv [ "AGENT", "1"; "RANVIER_BUILD_DISABLE_AI", "1" ]
                      )

                  Expect.equal disabledAiRes.ExitCode 0 "Expected exit 0"

                  Expect.isError
                      (RunReportDoc.codec.Decode (disabledAiOut.ToString().Trim()))
                      "Expected RANVIER_BUILD_DISABLE_AI=1 to suppress auto-JSON"

                  Expect.isTrue (File.Exists reportPath) "Expected --report file written"
                  let reportContent = File.ReadAllText (reportPath)

                  Expect.isTrue (reportContent.Contains ("\n  \"")) "Expected 2-space LF-indented JSON in --report file"

                  Expect.isFalse (reportContent.Contains ("\r\n")) "Expected LF line endings in --report file"

                  match RunReportDoc.codec.Decode (reportContent) with
                  | Error e -> failtest $"Failed to decode --report file: {e}"
                  | Ok fileDoc ->
                      Expect.equal fileDoc.ExitCode 0 "Expected ExitCode = 0 in --report file"

                      Expect.equal (fileDoc.Stages |> List.map _.Name) [ "restore"; "build" ] "Expected stages in --report file"

                  use explicitJsonOut = new StringWriter (NewLine = "\n")

                  let explicitJsonRes =
                      app.Invoke ([ "ci"; "--json" ], output = explicitJsonOut, envReader = mapEnv [ "AGENT", "1"; "RANVIER_BUILD_DISABLE_AI", "1" ])

                  Expect.equal explicitJsonRes.ExitCode 0 "Expected explicit --json exit 0"

                  Expect.isOk
                      (RunReportDoc.codec.Decode (explicitJsonOut.ToString().Trim()))
                      "Expected explicit --json to emit RunReportDoc even with RANVIER_BUILD_DISABLE_AI=1")
          }

          test
              "GroupCommand mounts #load-style Command values, exits 2 when invoked without subcommand, and lists subcommands with exit 0 on --explain" {
              // Simulate #load-ed external Command bindings
              let loadedSetupCmd: Command =
                  command "setup" {
                      description "Restore local SDK tools"
                      let! ctx = Command.context
                      ctx.Out.WriteLine ("setup-ok")
                  }

              let loadedLocalCmd: Command =
                  command "local" {
                      description "Point Local.Build.props at sibling checkouts"
                      let! ctx = Command.context
                      ctx.Out.WriteLine ("local-ok")
                  }

              let devGroup: Command =
                  command "dev" {
                      description "Developer workspace commands"
                      loadedSetupCmd
                      loadedLocalCmd
                  }

              let app =
                  cli {
                      description "Repo build CLI"
                      devGroup
                  }

              // Missing subcommand on root GroupCommand -> exit 2
              use rootOut = new StringWriter (NewLine = "\n")
              use rootErr = new StringWriter (NewLine = "\n")
              let missingRoot = app.Invoke ([], output = rootOut, error = rootErr)
              Expect.equal missingRoot.ExitCode 2 "Expected exit 2 when root GroupCommand invoked without subcommand"

              // Missing subcommand on nested 'dev' GroupCommand -> exit 2
              use devOut = new StringWriter (NewLine = "\n")
              use devErr = new StringWriter (NewLine = "\n")
              let missingDev = app.Invoke ([ "dev" ], output = devOut, error = devErr)
              Expect.equal missingDev.ExitCode 2 "Expected exit 2 when nested GroupCommand invoked without subcommand"

              // --explain on 'dev' GroupCommand -> lists subcommands and exits 0
              use explainOut = new StringWriter (NewLine = "\n")
              use explainErr = new StringWriter (NewLine = "\n")

              let explainRes = app.Invoke ([ "dev"; "--explain" ], output = explainOut, error = explainErr, envReader = mapEnv [])

              Expect.equal explainRes.ExitCode 0 "Expected exit 0 for dev --explain"
              let explainText = explainOut.ToString ()
              Expect.stringContains explainText "setup" "Expected subcommand 'setup' in dev --explain"
              Expect.stringContains explainText "local" "Expected subcommand 'local' in dev --explain"

              Expect.stringContains explainText "Restore local SDK tools" "Expected subcommand description in dev --explain"

              // --explain --json on 'dev' GroupCommand -> ExplainDoc with Subcommands
              use explainJsonOut = new StringWriter (NewLine = "\n")

              let explainJsonRes = app.Invoke ([ "dev"; "--explain"; "--json" ], output = explainJsonOut)

              Expect.equal explainJsonRes.ExitCode 0 "Expected exit 0 for dev --explain --json"

              match ExplainDoc.codec.Decode (explainJsonOut.ToString ()) with
              | Error e -> failtest $"Failed to decode dev --explain --json: {e}"
              | Ok doc ->
                  Expect.equal doc.CommandKind CommandKind.Group "Expected CommandKind.Group"
                  Expect.equal doc.Subcommands [ "setup"; "local" ] "Expected mounted subcommands in ExplainDoc"
          } ]

let private explainTests =
    testList
        "explain"
        [ test
              "--explain and --explain --json expand Input-bound stages with skip reasons and masked secrets, report cold Produce without running it, and expand once BuildHost cache is warm" {
              let mutable producerBodyRuns = 0
              let mutable subprocessExecutions = 0

              let apiKeyOpt =
                  Opt.string "--api-key"
                  |> Opt.sensitive
                  |> Opt.def "super-secret-nuget-key-999"

              let skipDocsOpt = Opt.flag "--skip-docs"

              let versionProducer =
                  produceFirewall "git-version" Ranvier.Dag.Hasher.string {
                      let! tagPrefix = Opt.string "--prefix" |> Opt.def "v"
                      producerBodyRuns <- producerBodyRuns + 1
                      return $"{tagPrefix}1.2.3"
                  }

              let inputBoundStage =
                  stage "publish-prep" {
                      let! apiKey = apiKeyOpt
                      and! skipDocs = skipDocsOpt

                      stage "docs" {
                          whenReason (not skipDocs) "--skip-docs was requested"
                          cmd $"dotnet nacara --token {Cmd.secret apiKey}"
                      }

                      stage "push" {
                          cmd $"dotnet nuget push bin/*.nupkg --api-key {Cmd.secret apiKey}"

                          do! Proc.ofTask (fun _ -> task { subprocessExecutions <- subprocessExecutions + 1 })
                      }
                  }

              let depBoundStage =
                  stage "pack-versioned" {
                      let! ver = versionProducer
                      and! apiKey = apiKeyOpt
                      cmd $"dotnet pack -p:PackageVersion={ver} -p:Token={Cmd.secret apiKey}"
                  }

              let releaseCmd =
                  command "release" {
                      description "Pack and publish release"
                      inputBoundStage
                      depBoundStage
                  }

              let app = cli { releaseCmd }
              use host = new BuildHost ()

              // 1. Cold --explain (text): Input-bound stage expands with skip reason + masked cmd;
              //    Dep-bound stage reports [depends on: git-version (not yet computed)] with 0 producer runs!
              use coldTextOut = new StringWriter (NewLine = "\n")

              let coldTextRes =
                  app.Invoke ([ "release"; "--skip-docs"; "--explain"; "--json"; "false" ], host = host, output = coldTextOut)

              Expect.equal coldTextRes.ExitCode 0 "Expected cold --explain exit 0"
              Expect.equal producerBodyRuns 0 "Cold --explain MUST NOT execute Produce body"

              Expect.equal (host.DagEngine.RunsOf versionProducer.Rule) 0 "Expected 0 DagEngine runs on cold --explain"

              Expect.equal subprocessExecutions 0 "Cold --explain MUST NOT execute any step"

              let coldText = coldTextOut.ToString ()

              Expect.stringContains coldText "--skip-docs was requested" "Expected evaluated skip reason on Input-bound sub-stage"

              Expect.stringContains coldText "dotnet nuget push" "Expected expanded static cmd in Input-bound stage"
              Expect.stringContains coldText "***" "Expected masked secret in --explain output"

              Expect.isFalse (coldText.Contains ("super-secret-nuget-key-999", StringComparison.Ordinal)) "Secret MUST NOT leak in --explain text"

              Expect.stringContains coldText "[depends on: git-version (not yet computed)]" "Expected cold Produce placeholder in --explain text"

              // 2. Cold --explain --json: check structured ExplainDoc
              use coldJsonOut = new StringWriter (NewLine = "\n")

              let coldJsonRes = app.Invoke ([ "release"; "--skip-docs"; "--explain"; "--json" ], host = host, output = coldJsonOut)

              Expect.equal coldJsonRes.ExitCode 0 "Expected cold --explain --json exit 0"

              Expect.equal (host.DagEngine.RunsOf versionProducer.Rule) 0 "Cold --explain --json MUST NOT execute Produce body"

              Expect.isFalse
                  (coldJsonOut.ToString().Contains("super-secret-nuget-key-999", StringComparison.Ordinal))
                  "Secret MUST NOT leak in --explain --json"

              match ExplainDoc.codec.Decode (coldJsonOut.ToString ()) with
              | Error e -> failtest $"Failed to decode cold ExplainDoc: {e}"
              | Ok doc ->
                  Expect.equal doc.Producers.Length 1 "Expected 1 producer in ExplainDoc"
                  Expect.equal doc.Producers[0].Name "git-version" "Expected git-version producer"

                  Expect.equal doc.Producers[0].CacheState CacheState.ComputeRequired "Expected ComputeRequired when cold"

                  let prepDoc =
                      doc.Stages
                      |> List.find (fun s -> s.Name = "publish-prep")

                  let docsSub =
                      prepDoc.Nested
                      |> List.find (fun s -> s.Name = "docs")

                  Expect.equal docsSub.SkippedReason (Some "--skip-docs was requested") "Expected skip reason in JSON"

                  let packDoc =
                      doc.Stages
                      |> List.find (fun s -> s.Name = "pack-versioned")

                  Expect.equal packDoc.UnexpandedProducers [ "git-version" ] "Expected git-version in UnexpandedProducers when cold"

                  Expect.isEmpty packDoc.Commands "Expected cold DepBoundPlan commands unexpanded"

              // 3. Warm up versionProducer on the same BuildHost via a warm-up stage command
              let warmupApp =
                  cli {
                      command "warmup" {
                          stage "compute-ver" {
                              let! _ = versionProducer
                              ()
                          }
                      }
                  }

              use warmRunOut = new StringWriter (NewLine = "\n")

              let warmRunRes = warmupApp.Invoke ([ "warmup"; "--json"; "false" ], host = host, output = warmRunOut)

              Expect.equal warmRunRes.ExitCode 0 "Expected warmup run exit 0"

              Expect.equal (host.DagEngine.RunsOf versionProducer.Rule) 1 "Expected exactly 1 producer run after warmup"

              Expect.equal producerBodyRuns 1 "Expected producerBodyRuns = 1"

              // 4. Warm --explain and --explain --json on 'release' with matching CLI inputs (--prefix default "v"):
              //    ValidateSync hits WarmMemory, expands pack-versioned commands with v1.2.3, and executes 0 new runs!
              use warmTextOut = new StringWriter (NewLine = "\n")

              let warmTextRes =
                  app.Invoke ([ "release"; "--skip-docs"; "--explain"; "--json"; "false" ], host = host, output = warmTextOut)

              Expect.equal warmTextRes.ExitCode 0 "Expected warm --explain exit 0"

              Expect.equal (host.DagEngine.RunsOf versionProducer.Rule) 1 "Warm --explain MUST NOT trigger a second producer run"

              Expect.equal producerBodyRuns 1 "Expected 0 additional producer executions"

              let warmText = warmTextOut.ToString ()

              Expect.isFalse (warmText.Contains ("not yet computed", StringComparison.Ordinal)) "Expected warm producer to expand stage body"

              Expect.stringContains warmText "-p:PackageVersion=v1.2.3" "Expected concrete warm producer value in expanded command"

              Expect.isFalse
                  (warmText.Contains ("super-secret-nuget-key-999", StringComparison.Ordinal))
                  "Secret MUST stay masked after warm expansion"

              use warmJsonOut = new StringWriter (NewLine = "\n")

              let warmJsonRes = app.Invoke ([ "release"; "--skip-docs"; "--explain"; "--json" ], host = host, output = warmJsonOut)

              Expect.equal warmJsonRes.ExitCode 0 "Expected warm --explain --json exit 0"
              Expect.equal (host.DagEngine.RunsOf versionProducer.Rule) 1 "Still 0 additional producer runs"

              match ExplainDoc.codec.Decode (warmJsonOut.ToString ()) with
              | Error e -> failtest $"Failed to decode warm ExplainDoc: {e}"
              | Ok doc ->
                  Expect.equal doc.Producers[0].CacheState CacheState.WarmMemory "Expected WarmMemory on warm BuildHost"

                  let packDoc =
                      doc.Stages
                      |> List.find (fun s -> s.Name = "pack-versioned")

                  Expect.isEmpty packDoc.UnexpandedProducers "Expected UnexpandedProducers empty when warm"
                  Expect.isNonEmpty packDoc.Commands "Expected expanded Commands on warm DepBoundPlan"

                  Expect.stringContains packDoc.Commands[0] "-p:PackageVersion=v1.2.3" "Expected concrete version in JSON commands"

                  Expect.stringContains packDoc.Commands[0] "-p:Token=***" "Expected masked secret in JSON commands"
          } ]

let private rendererTests =
    testList
        "renderers"
        [ test
              "GitHubActionsRenderer emits paired ::group::/::endgroup::, escapes workflow annotations, appends GITHUB_STEP_SUMMARY, and warns on stderr without failing when exceeding 1 MiB" {
              withTempDir "gha" (fun dir ->
                  let summaryFile = Path.Combine (dir, "step_summary.md")

                  let activeStage =
                      stage "build-lib" {
                          do!
                              Proc.annotate (
                                  Annotation.error "Line 1: 100% bad\r\nLine 2: details"
                                  |> Annotation.withFile "src/My,File:Name.fs"
                                  |> Annotation.withLine 42
                                  |> Annotation.withColumn 7
                                  |> Annotation.withTitle "Compiler: error, 50%"
                              )
                      }

                  let quietStage =
                      stage "quiet-housekeeping" {
                          quiet
                          do! Proc.notice "housekeeping note"
                      }

                  let app =
                      cli {
                          command "ci" {
                              activeStage
                              quietStage
                          }
                      }

                  let ghaEnv = mapEnv [ "GITHUB_ACTIONS", "true"; "GITHUB_STEP_SUMMARY", summaryFile ]

                  use out1 = new StringWriter (NewLine = "\n")
                  use err1 = new StringWriter (NewLine = "\n")

                  let res1 = app.Invoke ([ "ci"; "--json"; "false" ], output = out1, error = err1, envReader = ghaEnv)

                  Expect.equal res1.ExitCode 0 "Expected GHA run exit 0"

                  let stdout1 = out1.ToString ()

                  Expect.stringContains stdout1 "::group::build-lib\n" "Expected ::group:: for active top-level stage"

                  Expect.stringContains stdout1 "::endgroup::\n" "Expected ::endgroup:: for active top-level stage"

                  Expect.isFalse (stdout1.Contains ("::group::quiet-housekeeping", StringComparison.Ordinal)) "Quiet stage must omit ::group::"

                  Expect.stringContains
                      stdout1
                      "::error file=src/My%2CFile%3AName.fs,line=42,col=7,title=Compiler%3A error%2C 50%25::Line 1: 100%25 bad%0D%0ALine 2: details"
                      "Expected escaped GitHub Actions ::error workflow command"

                  Expect.isTrue (File.Exists summaryFile) "Expected GITHUB_STEP_SUMMARY created"
                  let summaryMd = File.ReadAllText (summaryFile)
                  Expect.stringContains summaryMd "build-lib" "Expected stage name in Markdown step summary"

                  Expect.stringContains summaryMd "quiet-housekeeping" "Expected second stage in Markdown step summary"

                  // Pre-fill step summary to 1,048,560 bytes so appending exceeds 1,048,576 bytes (1 MiB)
                  let oversizedFile = Path.Combine (dir, "oversized_summary.md")
                  let filler = System.String ('x', 1_048_560)
                  File.WriteAllText (oversizedFile, filler, UTF8Encoding (false))
                  let initialLength = FileInfo(oversizedFile).Length

                  use out2 = new StringWriter (NewLine = "\n")
                  use err2 = new StringWriter (NewLine = "\n")

                  let res2 =
                      app.Invoke (
                          [ "ci"; "--json"; "false" ],
                          output = out2,
                          error = err2,
                          envReader = mapEnv [ "GITHUB_ACTIONS", "true"; "GITHUB_STEP_SUMMARY", oversizedFile ]
                      )

                  Expect.equal res2.ExitCode 0 "Exceeding 1 MiB step summary must NOT fail exit 0"

                  Expect.equal (FileInfo(oversizedFile).Length) initialLength "Oversized GITHUB_STEP_SUMMARY must not be modified past 1 MiB"

                  Expect.isNonEmpty (err2.ToString().Trim()) "Expected non-fatal warning on stderr when GITHUB_STEP_SUMMARY exceeds 1 MiB")
          }

          test
              "TerminalRenderer renders offscreen Ranvier.Terminal.View.Table without alternate screen (\\x1b[?1049h absent), keeps 80-column rows single-line, and dumps failed captureOutput" {
              use host = new BuildHost ()
              use outWriter = new StringWriter (NewLine = "\n")
              use errWriter = new StringWriter (NewLine = "\n")

              let longStageName =
                  "very-long-stage-name-"
                  + String.replicate 8 "segment-alpha-"

              let longSkipReason =
                  "skipped because "
                  + String.replicate 6 "condition-was-false-in-ci-"

              let okStage = stage longStageName { do! Proc.ofTask (fun _ -> Task.FromResult (())) }

              let skippedStage =
                  stage "conditional-deploy-stage" {
                      whenReason false longSkipReason
                      do! Proc.ofTask (fun _ -> Task.FromResult (()))
                  }

              let failingCapturedStage =
                  stage "captured-failure" {
                      captureOutput
                      continueOnFailure
                      probeCmd "streams" [ "captured-stdout-evidence"; "captured-stderr-evidence"; "3" ]
                  }

              let app =
                  cli {
                      command "ci" {
                          okStage
                          skippedStage
                          failingCapturedStage
                      }
                  }

              let res =
                  app.Invoke (
                      [ "ci"; "--json"; "false" ],
                      host = host,
                      output = outWriter,
                      error = errWriter,
                      envReader = mapEnv [ "RANVIER_BUILD_RENDERER", "terminal" ]
                  )

              Expect.equal res.ExitCode 0 "Expected exit 0 because failing stage has continueOnFailure"
              let rawOut = outWriter.ToString ()
              let rawCombined = rawOut + "\n" + errWriter.ToString ()

              Expect.isFalse
                  (rawCombined.Contains ("\u001b[?1049h", StringComparison.Ordinal))
                  "TerminalRenderer must NEVER emit alternate-screen sequence \\x1b[?1049h"

              Expect.stringContains rawCombined "captured-stdout-evidence" "Expected failed captureOutput stage to flush retained stdout"

              Expect.stringContains rawCombined "captured-stderr-evidence" "Expected failed captureOutput stage to flush retained stderr"

              // Verify offscreen Table output contains ANSI styling and every table line fits in <= 80 columns
              Expect.isTrue (rawOut.Contains ("\u001b[", StringComparison.Ordinal)) "Expected ANSI SGR styling from offscreen TerminalRenderer"

              let plainLines =
                  rawOut.Replace("\r\n", "\n").Split('\n', StringSplitOptions.RemoveEmptyEntries)
                  |> Array.map stripAnsi

              Expect.exists
                  plainLines
                  (fun l ->
                      l.Contains ("Stage", StringComparison.Ordinal)
                      && l.Contains ("Outcome", StringComparison.Ordinal))
                  "Expected Table header row with Stage and Outcome columns"

              for line in plainLines do
                  let cols = (TextRun.prepare line).Width

                  Expect.isLessThanOrEqual cols 80 $"Expected every rendered 80-col line <= 80 cells, got {cols} cols: '{line}'"
          } ]

let private interruptTests =
    testSequenced (
        testList
            "interrupt-and-cancellation"
            [ test
                  "Review Focus #4: Thread.Interrupt on caller blocked in cli.Invoke kills ChildProbe tree, runs finally' teardown within 5s, and rethrows ThreadInterruptedException" {
                  let grandchildPidTcs = TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously)

                  let mutable finallyCompleted = 0

                  let teardown =
                      stage "cleanup-after-interrupt" {
                          do!
                              Proc.ofTask (fun _ ->
                                  task {
                                      Interlocked.Exchange (&finallyCompleted, 1)
                                      |> ignore
                                  })
                      }

                  let sleepStage =
                      stage "run-long-probe" {
                          finally' teardown

                          probeCmd "sleep-with-child" [ "30000" ]
                          |> Cmd.tapLines (fun stream line ->
                              if stream = Out then
                                  let mutable parsedPid = 0

                                  if
                                      Int32.TryParse (line.Trim (), &parsedPid)
                                      && parsedPid > 0
                                  then
                                      grandchildPidTcs.TrySetResult (parsedPid)
                                      |> ignore)
                      }

                  let app = cli { command "hang" { sleepStage } }

                  use host = new BuildHost ()
                  use outWriter = new StringWriter (NewLine = "\n")
                  use errWriter = new StringWriter (NewLine = "\n")
                  let mutable caughtInterrupt: exn voption = ValueNone

                  let callerThread =
                      Thread (
                          ThreadStart (fun () ->
                              try
                                  app.Invoke ([ "hang"; "--json"; "false" ], host = host, output = outWriter, error = errWriter)
                                  |> ignore
                              with ex ->
                                  caughtInterrupt <- ValueSome ex),
                          IsBackground = true,
                          Name = "CallerInterruptProbe"
                      )

                  callerThread.Start ()

                  let startedInTime = grandchildPidTcs.Task.Wait (TimeSpan.FromSeconds 15.0)

                  Expect.isTrue startedInTime "Expected ChildProbe sleep-with-child to start and report grandchild PID"

                  let grandchildPid = grandchildPidTcs.Task.Result

                  let sw = Stopwatch.StartNew ()
                  callerThread.Interrupt ()
                  let joined = callerThread.Join (TimeSpan.FromSeconds 5.0)
                  sw.Stop ()

                  Expect.isTrue joined $"Expected callerThread to finish teardown and exit within 5s, elapsed={sw.Elapsed}"

                  Expect.equal
                      (Volatile.Read (&finallyCompleted))
                      1
                      "Expected finally' teardown stage to complete before rethrowing ThreadInterruptedException"

                  match caughtInterrupt with
                  | ValueSome (:? ThreadInterruptedException) -> ()
                  | ValueSome other -> failtest $"Expected ThreadInterruptedException, got {other.GetType().FullName}: {other.Message}"
                  | ValueNone -> failtest "Expected cli.Invoke to rethrow ThreadInterruptedException"

                  // Allow brief OS handle reap window on Windows, then confirm 0 orphan grandchild process
                  let reapSw = Stopwatch.StartNew ()

                  while isProcessAlive grandchildPid
                        && reapSw.ElapsedMilliseconds < 1500L do
                      Thread.Sleep (25)

                  Expect.isFalse (isProcessAlive grandchildPid) $"Grandchild PID {grandchildPid} must be terminated (0 orphans)"
              }

              test
                  "CancellationToken cancellation and command-level timeout return ExitCode 130 (Cancelled), while CLI parse error returns ExitCode 2" {
                  let slowStage = stage "slow" { do! Proc.ofTask (fun ct -> task { do! Task.Delay (TimeSpan.FromSeconds 30.0, ct) }) }

                  let app =
                      cli {
                          command "slow-cancel" { slowStage }

                          command "slow-timeout" {
                              timeout (TimeSpan.FromMilliseconds 120.0)
                              slowStage
                          }
                      }

                  use cts = new CancellationTokenSource (TimeSpan.FromMilliseconds 120.0)
                  use out1 = new StringWriter (NewLine = "\n")

                  let cancelRes = app.Invoke ([ "slow-cancel"; "--json"; "false" ], output = out1, cancellationToken = cts.Token)

                  Expect.equal cancelRes.ExitCode 130 "Expected ExitCode = 130 on external CancellationToken"

                  Expect.equal cancelRes.Outcome Cancelled "Expected Outcome = Cancelled on external CancellationToken"

                  use out2 = new StringWriter (NewLine = "\n")
                  let timeoutRes = app.Invoke ([ "slow-timeout"; "--json"; "false" ], output = out2)
                  Expect.equal timeoutRes.ExitCode 130 "Expected ExitCode = 130 on command-level timeout"
                  Expect.equal timeoutRes.Outcome Cancelled "Expected Outcome = Cancelled on command-level timeout"

                  use out3 = new StringWriter (NewLine = "\n")
                  use err3 = new StringWriter (NewLine = "\n")

                  let parseErrRes = app.Invoke ([ "--unrecognized-option" ], output = out3, error = err3)

                  Expect.equal parseErrRes.ExitCode 2 "Expected ExitCode = 2 on CLI usage/parse error"
              } ]
    )

let private fixRound1RegressionTests =
    testList
        "fix-round-1"
        [ test
              "Finding 1: quiet directive on StageCommand, ActionCommand, and GroupCommand/cli is preserved across subsequent items and overridable by verbose" {
              let noisyStage = stage "noisy-stage" { probeCmd "streams" [ "stage-stdout-line"; ""; "0" ] }

              let quietStagesCmd =
                  command "quiet-stages" {
                      quiet
                      description "Stages should run quietly"
                      noisyStage
                  }

              let quietUnboundActionCmd =
                  command "quiet-action-unbound" {
                      quiet
                      description "Unbound action should suppress subprocess stream"
                      probeCmd "streams" [ "unbound-action-stdout"; ""; "0" ]
                  }

              let quietBoundActionCmd =
                  command "quiet-action-bound" {
                      quiet
                      let! _ = Opt.flag "--noop"
                      probeCmd "streams" [ "bound-action-stdout"; ""; "0" ]
                  }

              let groupWithInheritedQuiet =
                  command "grp" {
                      quiet

                      command "inherited-quiet" { noisyStage }

                      command "override-verbose" {
                          verbose
                          noisyStage
                      }
                  }

              let app =
                  cli {
                      quietStagesCmd
                      quietUnboundActionCmd
                      quietBoundActionCmd
                      groupWithInheritedQuiet
                  }

              let env = mapEnv []

              use out1 = new StringWriter (NewLine = "\n")
              let r1 = app.Invoke ([ "quiet-stages" ], output = out1, envReader = env)
              Expect.equal r1.ExitCode 0 "Expected quiet-stages exit 0"
              Expect.equal (out1.ToString ()) "" $"Expected empty stdout on quiet StageCommand, got:\n{out1}"

              use out2 = new StringWriter (NewLine = "\n")
              let r2 = app.Invoke ([ "quiet-action-unbound" ], output = out2, envReader = env)
              Expect.equal r2.ExitCode 0 "Expected quiet-action-unbound exit 0"
              Expect.equal (out2.ToString ()) "" $"Expected empty stdout on quiet unbound ActionCommand, got:\n{out2}"

              use out3 = new StringWriter (NewLine = "\n")
              let r3 = app.Invoke ([ "quiet-action-bound" ], output = out3, envReader = env)
              Expect.equal r3.ExitCode 0 "Expected quiet-action-bound exit 0"

              Expect.equal (out3.ToString ()) "" $"Expected empty stdout on quiet input-bound ActionCommand, got:\n{out3}"

              use out4 = new StringWriter (NewLine = "\n")
              let r4 = app.Invoke ([ "grp"; "inherited-quiet" ], output = out4, envReader = env)
              Expect.equal r4.ExitCode 0 "Expected grp inherited-quiet exit 0"
              Expect.equal (out4.ToString ()) "" $"Expected inherited quiet from GroupCommand, got:\n{out4}"

              use out5 = new StringWriter (NewLine = "\n")
              let r5 = app.Invoke ([ "grp"; "override-verbose" ], output = out5, envReader = env)
              Expect.equal r5.ExitCode 0 "Expected grp override-verbose exit 0"

              Expect.stringContains (out5.ToString ()) "stage-stdout-line" "Expected verbose child command to override parent quiet"
          }

          test
              "Finding 2: relative workdir in ActionCommand applies once (before and after let!) and mid-body workdir scopes forward-only without hoisting backward" {
              withTempDir "action-wd" (fun rootDir ->
                  let subDir = Path.Combine (rootDir, "sub")
                  let innerDir = Path.Combine (subDir, "inner")
                  let step2Dir = Path.Combine (rootDir, "step2-dir")
                  Directory.CreateDirectory (subDir) |> ignore
                  Directory.CreateDirectory (innerDir) |> ignore
                  Directory.CreateDirectory (step2Dir) |> ignore

                  let observed = ResizeArray<string * string>()

                  let pwdCmd =
                      if OperatingSystem.IsWindows () then
                          Cmd.exec "cmd.exe" [ "/d"; "/c"; "cd" ]
                      else
                          Cmd.exec "/bin/pwd" []

                  let unboundRelCmd =
                      command "unbound-rel" {
                          workdir "sub"
                          let! ctx = Command.context
                          let! childCwd = Proc.text pwdCmd
                          observed.Add ("unbound", Path.GetFullPath ctx.WorkDir)
                          observed.Add ("unbound-child", Path.GetFullPath (childCwd.Trim ()))
                      }

                  let boundAfterLetCmd =
                      command "bound-after" {
                          let! tag = Opt.string "--tag" |> Opt.def "t1"
                          workdir "sub"
                          let! ctx = Command.context
                          let! childCwd = Proc.text pwdCmd
                          observed.Add ($"bound-after:{tag}", Path.GetFullPath ctx.WorkDir)
                          observed.Add ($"bound-after-child:{tag}", Path.GetFullPath (childCwd.Trim ()))
                      }

                  let boundBeforeAndAfterCmd =
                      command "bound-both" {
                          workdir "sub"
                          let! tag = Opt.string "--tag" |> Opt.def "t2"
                          workdir "inner"
                          let! ctx = Command.context
                          observed.Add ($"bound-both:{tag}", Path.GetFullPath ctx.WorkDir)
                      }

                  let midBodyCmd =
                      command "mid-body" {
                          let! ctx1 = Command.context
                          observed.Add ("step1", Path.GetFullPath ctx1.WorkDir)
                          workdir "step2-dir"
                          let! ctx2 = Command.context
                          observed.Add ("step2", Path.GetFullPath ctx2.WorkDir)
                      }

                  let midBodyYieldedStepsCmd =
                      command "mid-body-steps" {
                          fun (ctx: CommandContext) -> observed.Add ("yield-step1", Path.GetFullPath ctx.WorkDir)
                          workdir "step2-dir"
                          pwdCmd
                          fun (ctx: CommandContext) -> observed.Add ("yield-step2", Path.GetFullPath ctx.WorkDir)
                      }

                  let app =
                      cli {
                          workdir rootDir
                          unboundRelCmd
                          boundAfterLetCmd
                          boundBeforeAndAfterCmd
                          midBodyCmd
                          midBodyYieldedStepsCmd
                      }

                  use step2Out = new StringWriter (NewLine = "\n")

                  for cmdName in [ "unbound-rel"; "bound-after"; "bound-both"; "mid-body" ] do
                      use outW = new StringWriter (NewLine = "\n")
                      let res = app.Invoke ([ cmdName ], output = outW, envReader = mapEnv [])
                      Expect.equal res.ExitCode 0 $"Expected {cmdName} to exit 0"

                  let yieldRes = app.Invoke ([ "mid-body-steps" ], output = step2Out, envReader = mapEnv [])

                  Expect.equal yieldRes.ExitCode 0 "Expected mid-body-steps to exit 0"

                  let expected =
                      [ "unbound", Path.GetFullPath subDir
                        "unbound-child", Path.GetFullPath subDir
                        "bound-after:t1", Path.GetFullPath subDir
                        "bound-after-child:t1", Path.GetFullPath subDir
                        "bound-both:t2", Path.GetFullPath innerDir
                        "step1", Path.GetFullPath rootDir
                        "step2", Path.GetFullPath step2Dir
                        "yield-step1", Path.GetFullPath rootDir
                        "yield-step2", Path.GetFullPath step2Dir ]

                  Expect.equal (List.ofSeq observed) expected "Expected single relative workdir resolution and forward-only mid-body scoping"

                  Expect.equal
                      (Path.GetFullPath (step2Out.ToString().Trim()))
                      (Path.GetFullPath step2Dir)
                      "Expected yielded mid-body child process cwd to match step2-dir")
          }

          test
              "Finding 3: RedactingTextWriter masks secrets written via char[], ReadOnlySpan<char>, StringBuilder, ReadOnlyMemory<char>, and char-by-char writes" {
              let secretValue = "ultra-secret-credential-98765"

              let secretOpt =
                  Opt.string "--secret"
                  |> Opt.sensitive
                  |> Opt.def secretValue

              let leakProbeCmd =
                  command "probe-writers" {
                      let! secret = secretOpt

                      fun (ctx: CommandContext) ->
                          task {
                              let chars = $"arr:{secret}".ToCharArray()
                              ctx.Out.Write (chars, 0, chars.Length)
                              ctx.Out.WriteLine ()

                              ctx.Out.Write ($"span:{secret}".AsSpan())
                              ctx.Out.WriteLine ()

                              ctx.Out.WriteLine ($"spanline:{secret}".AsSpan())

                              let sb = StringBuilder ($"sb:{secret}")
                              ctx.Out.Write (sb)
                              ctx.Out.WriteLine ()

                              do! ctx.Out.WriteAsync ($"mem:{secret}".AsMemory(), ctx.CancellationToken)
                              do! ctx.Out.WriteLineAsync (" end".AsMemory(), ctx.CancellationToken)

                              for ch in $"chars:{secret}" do
                                  ctx.Err.Write (ch)

                              return 0
                          }
                  }

              let app = cli { leakProbeCmd }
              use outW = new StringWriter (NewLine = "\n")
              use errW = new StringWriter (NewLine = "\n")

              let res = app.Invoke ([ "probe-writers" ], output = outW, error = errW, envReader = mapEnv [])

              Expect.equal res.ExitCode 0 "Expected probe-writers exit 0"

              let stdoutText = outW.ToString ()
              let stderrText = errW.ToString ()

              Expect.isFalse
                  (stdoutText.Contains (secretValue, StringComparison.Ordinal))
                  $"Secret MUST NOT leak via char[]/Span/StringBuilder/Memory on stdout:\n{stdoutText}"

              Expect.isFalse
                  (stderrText.Contains (secretValue, StringComparison.Ordinal))
                  $"Secret MUST NOT leak via char-by-char writes on stderr:\n{stderrText}"

              Expect.equal
                  stdoutText
                  "arr:***\nspan:***\nspanline:***\nsb:***\nmem:*** end\n"
                  "Expected masked output across all TextWriter overloads"

              Expect.equal stderrText "chars:***" "Expected trailing partial char-by-char write masked on flush"
          }

          test "Finding 4: command-level DOTNET_CLI_HOME delegates to StepRuntime.buildContextEnv and injects DOTNET_ADD_GLOBAL_TOOLS_TO_PATH=0" {
              withTempDir "cmd-cli-home" (fun scratchHome ->
                  let observed = ConcurrentDictionary<string, string>()

                  let checkEnvStage =
                      stage "check-env" {
                          let! ctx = Proc.context

                          do!
                              Proc.ofTask (fun _ ->
                                  task {
                                      observed["DOTNET_CLI_HOME"] <- ctx.Env["DOTNET_CLI_HOME"]

                                      observed["DOTNET_ADD_GLOBAL_TOOLS_TO_PATH"] <- ctx.Env["DOTNET_ADD_GLOBAL_TOOLS_TO_PATH"]
                                  })
                      }

                  let app =
                      cli {
                          command "env-check" {
                              env "DOTNET_CLI_HOME" scratchHome
                              checkEnvStage
                          }
                      }

                  use outW = new StringWriter (NewLine = "\n")
                  let res = app.Invoke ([ "env-check" ], output = outW, envReader = mapEnv [])
                  Expect.equal res.ExitCode 0 "Expected env-check exit 0"
                  Expect.equal observed["DOTNET_CLI_HOME"] scratchHome "Expected inherited DOTNET_CLI_HOME"

                  Expect.equal observed["DOTNET_ADD_GLOBAL_TOOLS_TO_PATH"] "0" "Expected DOTNET_ADD_GLOBAL_TOOLS_TO_PATH=0 injected")
          } ]

let private fixRound2RegressionTests =
    testList
        "fix-round-2"
        [ test
              "Trailing and mid-body command-scoped directives after an executable step take effect on unbound ActionCommand and root cli without hoisting workdir backward" {
              withTempDir "round2-meta" (fun rootDir ->
                  let subDir = Path.Combine (rootDir, "sub")
                  Directory.CreateDirectory (subDir) |> ignore

                  let extraFlag = Opt.flag "--extra-flag"
                  let stepDirs = ResizeArray<string * string>()

                  let midAndTrailingCmd =
                      command "deploy" {
                          fun (ctx: CommandContext) -> stepDirs.Add ("step1", Path.GetFullPath ctx.WorkDir)
                          description "Deploy artifacts"
                          alias "d"
                          aliases [ "dep"; "ship" ]
                          reserve extraFlag
                          workdir "sub"

                          fun (ctx: CommandContext) ->
                              task {
                                  stepDirs.Add ("step2", Path.GetFullPath ctx.WorkDir)

                                  if ctx.Out <> TextWriter.Null then
                                      ()

                                  return 0
                              }
                      }

                  let slowTimeoutTrailingCmd =
                      command "slow-trailing-timeout" {
                          fun (ctx: CommandContext) ->
                              task {
                                  do! Task.Delay (5000, ctx.CancellationToken)
                                  return 0
                              }

                          hidden
                          timeout (TimeSpan.FromMilliseconds 120.0)
                      }

                  let app =
                      cli {
                          workdir rootDir
                          midAndTrailingCmd
                          slowTimeoutTrailingCmd
                      }

                  Expect.equal midAndTrailingCmd.Description (Some "Deploy artifacts") "Expected mid-body description preserved"

                  Expect.equal midAndTrailingCmd.Aliases [ "d"; "dep"; "ship" ] "Expected mid-body alias and aliases preserved"

                  Expect.isTrue slowTimeoutTrailingCmd.Hidden "Expected trailing hidden directive preserved"

                  // Invoke via mid-body alias "dep" AND reserved --extra-flag
                  use outW = new StringWriter (NewLine = "\n")

                  let okRes = app.Invoke ([ "dep"; "--extra-flag" ], output = outW, envReader = mapEnv [])

                  Expect.equal okRes.ExitCode 0 "Expected alias 'dep' and reserved '--extra-flag' to parse and exit 0"

                  Expect.equal
                      (List.ofSeq stepDirs)
                      [ "step1", Path.GetFullPath rootDir; "step2", Path.GetFullPath subDir ]
                      "Expected mid-body workdir to remain forward-only without hoisting onto step1"

                  // Verify trailing timeout cancels command with exit code 130
                  use slowOut = new StringWriter (NewLine = "\n")
                  use slowErr = new StringWriter (NewLine = "\n")

                  let slowRes = app.Invoke ([ "slow-trailing-timeout" ], output = slowOut, error = slowErr, envReader = mapEnv [])

                  Expect.equal slowRes.ExitCode 130 "Expected trailing command timeout to cancel execution with 130"
                  Expect.equal slowRes.Outcome Cancelled "Expected Cancelled outcome on trailing command timeout"

                  // Verify root cli action trailing cliName + cacheDir + description
                  let rootActionCli =
                      cli {
                          fun (_: CommandContext) -> ()
                          cliName "custom-root-tool"
                          cacheDir ".custom-cache"
                          description "Root action description"
                      }

                  use schemaOut = new StringWriter (NewLine = "\n")

                  let schemaRes = rootActionCli.Invoke ([ "--schema" ], output = schemaOut, envReader = mapEnv [])

                  Expect.equal schemaRes.ExitCode 0 "Expected root --schema exit 0"

                  match SchemaDoc.codec.Decode (schemaOut.ToString ()) with
                  | Error err -> failtest $"Failed to decode root SchemaDoc: {err}"
                  | Ok doc ->
                      Expect.equal doc.Command.Name "custom-root-tool" "Expected trailing cliName on root action"

                      Expect.equal doc.Command.Description (Some "Root action description") "Expected trailing description on root action")
          } ]

let private finalReviewFixRegressionTests =
    testSequenced (
        testList
            "final-review-fix-wave"
            [ test
                  "Important #1: explicit BuildHost(CacheDir = None) honours default .ranvier-build/cache and command cacheDir directives across runs and side-effect-free --explain" {
                  withTempDir "explicit-host-cache" (fun rootDir ->
                      let srcDir = Path.Combine (rootDir, "src")
                      Directory.CreateDirectory (srcDir) |> ignore
                      File.WriteAllText (Path.Combine (srcDir, "Lib.fs"), "module Lib\nlet v = 1\n")

                      let spec: FileStampSpec = { Root = rootDir; Include = [ "src/**/*.fs" ]; Exclude = [] }

                      let mutable prodRuns = 0
                      let mutable stageRuns = 0

                      let makeStage (tag: string) =
                          let cachedProd =
                              produce $"meta-{tag}" {
                                  Interlocked.Increment (&prodRuns) |> ignore
                                  return $"stamp-{tag}"
                              }
                              |> Produce.cacheByFiles $"meta-{tag}" (Ranvier.Wire.WireCodec.ofCodec Ranvier.Wire.Thoth.Json.Core.Codec.string) spec

                          stage $"compile-{tag}" {
                              let! _ = cachedProd
                              do! Proc.ofTask (fun _ -> task { Interlocked.Increment (&stageRuns) |> ignore })
                          }
                          |> Stage.cacheByFiles $"compile-{tag}" spec

                      // Part A: Default .ranvier-build/cache when BuildHost() has CacheDir = None
                      let defaultCachePath = Path.Combine (rootDir, ".ranvier-build", "cache")
                      let appDefault =
                          cli {
                              workdir rootDir

                              command "build" { makeStage "def" }
                          }

                      do
                          use coldExplainHost = new BuildHost ()
                          use explainOut = new StringWriter (NewLine = "\n")

                          let coldExplainRes =
                              appDefault.Invoke (
                                  [ "build"; "--explain"; "--json" ],
                                  host = coldExplainHost,
                                  output = explainOut,
                                  envReader = mapEnv []
                              )

                          Expect.equal coldExplainRes.ExitCode 0 "Expected cold --explain exit 0"

                          Expect.isFalse
                              (Directory.Exists (Path.Combine (rootDir, ".ranvier-build")))
                              "Cold --explain MUST NOT create .ranvier-build directory on disk"

                      do
                          use host1 = new BuildHost ()
                          use out1 = new StringWriter (NewLine = "\n")

                          let res1 = appDefault.Invoke ([ "build"; "--json"; "false" ], host = host1, output = out1, envReader = mapEnv [])

                          Expect.equal res1.ExitCode 0 "Expected build on host1 exit 0"
                          Expect.equal res1.Outcome Succeeded "Expected cold build on host1 to report Succeeded"
                          Expect.equal prodRuns 1 "Expected 1 producer execution on host1"
                          Expect.equal stageRuns 1 "Expected 1 stage execution on host1"
                          Expect.isTrue (Directory.Exists defaultCachePath) "Expected default .ranvier-build/cache created on real run"

                      do
                          use explainHost = new BuildHost ()
                          use explainOut = new StringWriter (NewLine = "\n")

                          let warmExplainRes =
                              appDefault.Invoke ([ "build"; "--explain"; "--json" ], host = explainHost, output = explainOut, envReader = mapEnv [])

                          Expect.equal warmExplainRes.ExitCode 0 "Expected warm --explain exit 0"

                          match ExplainDoc.codec.Decode (explainOut.ToString ()) with
                          | Error err -> failtest $"Failed to decode warm ExplainDoc: {err}"
                          | Ok doc ->
                              Expect.equal doc.Producers[0].CacheState CacheState.WarmDisk "Expected WarmDisk producer on fresh BuildHost()"
                              Expect.equal doc.Stages[0].CacheState CacheState.WarmDisk "Expected WarmDisk stage on fresh BuildHost()"

                      do
                          use host2 = new BuildHost ()
                          use out2 = new StringWriter (NewLine = "\n")

                          let res2 = appDefault.Invoke ([ "build"; "--json"; "false" ], host = host2, output = out2, envReader = mapEnv [])

                          Expect.equal res2.ExitCode 0 "Expected build on host2 exit 0"
                          Expect.equal res2.Outcome (Cached DiskCache) "Expected Cached DiskCache on fresh BuildHost()"
                          Expect.equal prodRuns 1 "Expected 0 extra producer runs on host2"
                          Expect.equal stageRuns 1 "Expected 0 extra stage runs on host2"

                      // Part B: Command-level cacheDir directive takes precedence over BuildHost.CacheDir
                      prodRuns <- 0
                      stageRuns <- 0
                      let customRelDir = "my-custom-cache"
                      let customCacheFull = Path.Combine (rootDir, customRelDir)
                      let fallbackHostDir = Path.Combine (rootDir, "host-fallback-cache")

                      let appCustom =
                          cli {
                              workdir rootDir

                              command "build" {
                                  cacheDir customRelDir
                                  makeStage "custom"
                              }
                          }

                      do
                          use coldCustomHost = new BuildHost ()
                          use explainOut = new StringWriter (NewLine = "\n")

                          let coldRes =
                              appCustom.Invoke (
                                  [ "build"; "--explain"; "--json" ],
                                  host = coldCustomHost,
                                  output = explainOut,
                                  envReader = mapEnv []
                              )

                          Expect.equal coldRes.ExitCode 0 "Expected cold custom --explain exit 0"
                          Expect.isFalse (Directory.Exists customCacheFull) "Cold --explain MUST NOT create custom cacheDir on disk"

                      do
                          use hostWithFallback = new BuildHost ({ BuildHostOptions.Default with CacheDir = Some fallbackHostDir })
                          use out1 = new StringWriter (NewLine = "\n")

                          let res1 = appCustom.Invoke ([ "build"; "--json"; "false" ], host = hostWithFallback, output = out1, envReader = mapEnv [])

                          Expect.equal res1.Outcome Succeeded "Expected custom cacheDir cold run to succeed"
                          Expect.isTrue (Directory.Exists customCacheFull) "Expected command cacheDir used over host.CacheDir"
                          Expect.isFalse (Directory.Exists fallbackHostDir) "Expected host.CacheDir ignored when command cacheDir is set"

                      do
                          use hostExplain = new BuildHost ()
                          use explainOut = new StringWriter (NewLine = "\n")

                          let _ =
                              appCustom.Invoke ([ "build"; "--explain"; "--json" ], host = hostExplain, output = explainOut, envReader = mapEnv [])

                          match ExplainDoc.codec.Decode (explainOut.ToString ()) with
                          | Error err -> failtest $"Failed to decode custom ExplainDoc: {err}"
                          | Ok doc ->
                              Expect.equal
                                  doc.Stages[0].CacheState
                                  CacheState.WarmDisk
                                  "Expected WarmDisk with command cacheDir on fresh BuildHost()"

                      do
                          use host2 = new BuildHost ()
                          use out2 = new StringWriter (NewLine = "\n")

                          let res2 = appCustom.Invoke ([ "build"; "--json"; "false" ], host = host2, output = out2, envReader = mapEnv [])

                          Expect.equal res2.Outcome (Cached DiskCache) "Expected Cached DiskCache with command cacheDir on fresh BuildHost()"
                          Expect.equal stageRuns 1 "Expected 0 extra stage runs on custom cacheDir hit")
              }

              test
                  "Important #2: parallel' 2 stages without captureOutput never attach PTYs, emit non-interleaved stage-attributed lines across renderers, handle duplicate stage names, and mask secrets" {
                  let secretVal = "par-secret-token-777"

                  let secretOpt =
                      Opt.string "--secret"
                      |> Opt.sensitive
                      |> Opt.def secretVal

                  let dupWorkerA: PlainStage = stage "dup-worker" { probeCmd "streams" [ $"alpha-1:{secretVal}\nalpha-2"; ""; "0" ] }

                  let dupWorkerB: PlainStage = stage "dup-worker" { probeCmd "streams" [ "beta-1\nbeta-2"; $"beta-err:{secretVal}"; "0" ] }

                  let thirdWorker: PlainStage =
                      stage "worker-c" {
                          verbose
                          probeCmd "streams" [ "gamma-1\ngamma-2"; ""; "0" ]
                      }

                  let parStage =
                      stage "parallel-suite" {
                          let! _ = secretOpt
                          parallel' 2
                          dupWorkerA
                          dupWorkerB
                          thirdWorker
                      }

                  // 1. Direct TerminalRenderer with allowPty = true (simulating interactive TTY):
                  //    verify 0 TerminalOutput (PTY) chunks, no duplicate-name slot crash/leak, stage attribution, and redaction.
                  do
                      use host = new BuildHost ()
                      use termOut = new StringWriter (NewLine = "\n")
                      use termErr = new StringWriter (NewLine = "\n")
                      let redactor = Redactor ()
                      redactor.Register secretVal
                      let mutable ptyChunkCount = 0

                      use termRenderer =
                          new TerminalRenderer (host, termOut, termErr, redactor, 80, true, { Colors = TrueColor; SynchronizedOutput = false }, false)
                          :> IRunRenderer

                      Expect.equal (fst termRenderer.AllowPty) true "Expected TerminalRenderer.AllowPty enabled at root"

                      let req: StageRunRequest =
                          { StageExecution.defaultRequest [ parStage ] with
                              AllowPty = termRenderer.AllowPty
                              OnStageStart = ValueSome termRenderer.OnStageStart
                              OnStageComplete = ValueSome termRenderer.OnStageComplete
                              OnStageBypassed = ValueSome termRenderer.OnStageBypassed
                              OnStreamChunk =
                                  ValueSome (fun stg kind bytes ->
                                      if kind = TerminalOutput then
                                          Interlocked.Increment (&ptyChunkCount) |> ignore

                                      termRenderer.OnStreamChunk stg kind bytes)
                              OnStageStreamLine = ValueSome termRenderer.OnStageStreamLine
                              OnCapturedFailureLine = ValueSome termRenderer.OnCapturedFailureLine
                              OnWriteLine = ValueSome termRenderer.OnWriteLine
                              OnAnnotation = ValueSome termRenderer.OnAnnotation }

                      let summary = (StageExecution.run host req).GetAwaiter().GetResult()
                      termRenderer.RenderSummary summary

                      Expect.equal summary.Outcome Succeeded "Expected parallel-suite under TerminalRenderer to succeed"
                      Expect.equal ptyChunkCount 0 "parallel' child stages MUST attach 0 PTYs even when AllowPty = true"

                      let outText = stripAnsi (termOut.ToString ())
                      let errText = stripAnsi (termErr.ToString ())
                      let combined = outText + "\n" + errText

                      Expect.isFalse
                          (combined.Contains (secretVal, StringComparison.Ordinal))
                          "Secret must be redacted in parallel TerminalRenderer output"
                      Expect.stringContains outText "[dup-worker] alpha-1:***" "Expected [dup-worker] attribution and secret masking on stdout"
                      Expect.stringContains outText "[dup-worker] alpha-2" "Expected [dup-worker] attribution on second line"
                      Expect.stringContains outText "[worker-c] gamma-1" "Expected [worker-c] attribution even with verbose directive"
                      Expect.stringContains errText "[dup-worker] beta-err:***" "Expected [dup-worker] attribution and secret masking on stderr"

                      // Verify alpha-1 and alpha-2 are contiguous (non-interleaved)
                      let outLines =
                          outText.Split ('\n', StringSplitOptions.RemoveEmptyEntries)
                          |> Array.toList

                      let idxA1 =
                          outLines
                          |> List.findIndex (fun l -> l.Contains ("alpha-1:***", StringComparison.Ordinal))
                      let idxA2 =
                          outLines
                          |> List.findIndex (fun l -> l.Contains ("alpha-2", StringComparison.Ordinal))
                      Expect.equal (idxA2 - idxA1) 1 $"Expected alpha-1 and alpha-2 contiguous without interleaving, got:\n{outText}"

                  // 2. PlainRenderer via CliApp.Invoke: verify stage attribution, contiguity, and redaction
                  do
                      let app = cli { command "ci" { parStage } }
                      use plainOut = new StringWriter (NewLine = "\n")
                      use plainErr = new StringWriter (NewLine = "\n")

                      let res = app.Invoke ([ "ci"; "--json"; "false" ], output = plainOut, error = plainErr, envReader = mapEnv [])
                      Expect.equal res.ExitCode 0 "Expected PlainRenderer parallel ci exit 0"

                      let pOut = plainOut.ToString ()
                      let pErr = plainErr.ToString ()
                      Expect.isFalse ((pOut + pErr).Contains(secretVal, StringComparison.Ordinal)) "Secret must be redacted in PlainRenderer"
                      Expect.stringContains pOut "[dup-worker] alpha-1:***" "Expected [dup-worker] attribution in PlainRenderer stdout"
                      Expect.stringContains pOut "[worker-c] gamma-1" "Expected [worker-c] attribution in PlainRenderer stdout"
                      Expect.stringContains pErr "[dup-worker] beta-err:***" "Expected [dup-worker] attribution in PlainRenderer stderr"
              }

              test
                  "Important #3: Thread.Interrupt teardown waits for 5s finally' grace without premature cutoff or ObjectDisposedException on workerTask" {
                  let unobservedDisposed = ConcurrentQueue<exn>()

                  let handler =
                      EventHandler<UnobservedTaskExceptionEventArgs>(fun _ args ->
                          for inner in args.Exception.Flatten().InnerExceptions do
                              if inner :? ObjectDisposedException then
                                  unobservedDisposed.Enqueue (inner)
                                  args.SetObserved ())

                  TaskScheduler.UnobservedTaskException.AddHandler (handler)

                  try
                      let enteredTcs = TaskCompletionSource (TaskCreationOptions.RunContinuationsAsynchronously)
                      let mutable finallyFinished = 0

                      let teardown: PlainStage =
                          stage "boundary-finally" {
                              do!
                                  Proc.ofTask (fun graceCt ->
                                      task {
                                          do! Task.Delay (4850, graceCt)
                                          Interlocked.Exchange (&finallyFinished, 1)
                                          |> ignore
                                      })
                          }

                      let mainStage: PlainStage =
                          stage "interruptible-main" {
                              finally' teardown

                              do!
                                  Proc.ofTask (fun ct ->
                                      task {
                                          enteredTcs.TrySetResult () |> ignore

                                          try
                                              do! Task.Delay (30_000, ct)
                                          finally
                                              Thread.Sleep (250)
                                      })
                          }

                      let app = cli { command "run" { mainStage } }
                      use outW = new StringWriter (NewLine = "\n")
                      use errW = new StringWriter (NewLine = "\n")
                      let mutable caught: exn voption = ValueNone

                      let callerThread =
                          Thread (
                              ThreadStart (fun () ->
                                  try
                                      app.Invoke ([ "run"; "--json"; "false" ], output = outW, error = errW, envReader = mapEnv [])
                                      |> ignore
                                  with ex ->
                                      caught <- ValueSome ex),
                              IsBackground = true,
                              Name = "BoundaryInterruptCaller"
                          )

                      callerThread.Start ()
                      Expect.isTrue (enteredTcs.Task.Wait (TimeSpan.FromSeconds 5.0)) "Expected stage to enter"

                      callerThread.Interrupt ()
                      let joined = callerThread.Join (TimeSpan.FromSeconds 8.0)
                      Expect.isTrue joined "Expected callerThread to join within 8s"

                      Expect.equal
                          (Volatile.Read (&finallyFinished))
                          1
                          "Expected 4.85s finally' after 0.25s step cleanup (~5.1s total) to complete before Invoke exits"

                      match caught with
                      | ValueSome (:? ThreadInterruptedException) -> ()
                      | other -> failtest $"Expected ThreadInterruptedException, got {other}"

                      Thread.Sleep (300)
                      GC.Collect ()
                      GC.WaitForPendingFinalizers ()
                      GC.Collect ()
                      Thread.Sleep (50)

                      Expect.isEmpty (unobservedDisposed.ToArray ()) "workerTask must NEVER fault with ObjectDisposedException on teardown"
                  finally
                      TaskScheduler.UnobservedTaskException.RemoveHandler (handler)
              }

              test "Polish: --schema rejects unexpected boolean argument (--schema false / --schema=false) and CycleDetected exits 2" {
                  let cycProd: Produce<string> =
                      produce "cyclic-node" {
                          do! Proc.ofTask (fun _ -> Task.FromException<unit>(Ranvier.Dag.CycleDetected [ "a"; "b"; "a" ]))
                          return "unreachable"
                      }

                  let cycStage =
                      stage "use-cycle" {
                          let! _ = cycProd
                          do! Proc.ret ()
                      }

                  let app = cli { command "ci" { cycStage } }

                  use sOut1 = new StringWriter (NewLine = "\n")
                  use sErr1 = new StringWriter (NewLine = "\n")
                  let rSchemaFalse = app.Invoke ([ "ci"; "--schema"; "false" ], output = sOut1, error = sErr1, envReader = mapEnv [])
                  Expect.equal rSchemaFalse.ExitCode 2 "Expected 'ci --schema false' to fail with exit code 2"
                  Expect.equal (sOut1.ToString ()) "" "Expected 'ci --schema false' not to emit SchemaDoc"

                  use sOut2 = new StringWriter (NewLine = "\n")
                  use sErr2 = new StringWriter (NewLine = "\n")
                  let rSchemaEqFalse = app.Invoke ([ "ci"; "--schema=false" ], output = sOut2, error = sErr2, envReader = mapEnv [])
                  Expect.equal rSchemaEqFalse.ExitCode 2 "Expected 'ci --schema=false' to fail with exit code 2"

                  use cOut = new StringWriter (NewLine = "\n")
                  use cErr = new StringWriter (NewLine = "\n")
                  let rCycle = app.Invoke ([ "ci"; "--json"; "false" ], output = cOut, error = cErr, envReader = mapEnv [])
                  Expect.equal rCycle.ExitCode 2 "Expected CycleDetected to return exit code 2 per Spec §5.7"
                  Expect.equal rCycle.Outcome Failed "Expected CycleDetected outcome Failed"
                  Expect.isNonEmpty (cErr.ToString().Trim()) "Expected CycleDetected error message on stderr"
              } ]
    )

let tests =
    testList
        "command-and-explain"
        [ aiEnvironmentTests
          argsTests
          actionCommandTests
          stageAndGroupCommandTests
          explainTests
          rendererTests
          interruptTests
          fixRound1RegressionTests
          fixRound2RegressionTests
          finalReviewFixRegressionTests ]
