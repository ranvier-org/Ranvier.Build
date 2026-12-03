module Ranvier.Build.Tests.ExtensionAndObserverTests

open System
open System.Collections.Generic
open System.IO
open System.Threading
open System.Threading.Tasks
open Expecto
open Ranvier.Build
open Ranvier.Build.Tui
open Ranvier.Build.Wire
open Ranvier.Terminal

let private probeCmd (mode: string) (extraArgs: string list) : Cmd =
    let apphost = ChildProbePath.apphost ()

    if File.Exists apphost then
        Cmd.exec apphost (mode :: extraArgs)
    else
        Cmd.exec "dotnet" (ChildProbePath.resolve () :: mode :: extraArgs)

let private withTempDir (prefix: string) (action: string -> unit) : unit =
    let dir = Path.Combine (Path.GetTempPath (), $"ranvier-ext-{prefix}-{Guid.NewGuid ():N}")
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
    let dict = Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)

    for k, v in pairs do
        dict[k] <- v

    fun key ->
        let mutable found = ""
        if dict.TryGetValue (key, &found) then Some found else None

[<Sealed>]
type private RecordingObserver() =
    let gate = obj ()
    let started = ResizeArray<string list * StageOutputMode>()
    let outputs = ResizeArray<string list * StdStream * string>()
    let completed = ResizeArray<ScopeReport>()
    let annotations = ResizeArray<string list * Annotation>()

    member _.Started = lock gate (fun () -> List.ofSeq started)
    member _.Outputs = lock gate (fun () -> List.ofSeq outputs)
    member _.Completed = lock gate (fun () -> List.ofSeq completed)
    member _.Annotations = lock gate (fun () -> List.ofSeq annotations)

    interface IRunObserver with
        member _.OnStageStarted(stagePath, mode) =
            lock gate (fun () -> started.Add ((stagePath, mode)))

        member _.OnStageOutput(stagePath, stream, text) =
            lock gate (fun () -> outputs.Add ((stagePath, stream, text)))

        member _.OnStageCompleted(report) =
            lock gate (fun () -> completed.Add (report))

        member _.OnAnnotation(stagePath, annotation) =
            lock gate (fun () -> annotations.Add ((stagePath, annotation)))

let private observerConcurrencyTests =
    testList
        "observer"
        [ test
              "Concurrent CliApp.Invoke calls on one BuildHost deliver disjoint, secret-redacted stage lifecycle, non-duplicated stream lines, bypassed stage reports, and annotations" {
              use host = new BuildHost ()
              use barrierA = new ManualResetEventSlim (false)
              use barrierB = new ManualResetEventSlim (false)
              use proceed = new ManualResetEventSlim (false)

              let secretOpt = Opt.string "--token" |> Opt.sensitive
              let labelOpt = Opt.string "--label"

              let app =
                  cli {
                      cliName "obs-cli"

                      command "pipeline" {
                          stage "outer" {
                              let! token = secretOpt
                              and! lbl = labelOpt

                              stage "inner" {
                                  proc {
                                      let! ctx = Proc.context
                                      ctx.WriteLine ($"begin-{lbl} secret={token} 日本語 🚀")

                                      if lbl = "runA" then barrierA.Set () else barrierB.Set ()

                                      if not (proceed.Wait (TimeSpan.FromSeconds 10.0)) then
                                          return! Proc.fail "Timed out waiting for concurrent barrier"

                                      do!
                                          Proc.annotate (
                                              Annotation.warning ($"warn-{lbl} {token}")
                                              |> Annotation.withTitle ($"title-{lbl} {token}")
                                          )
                                  }

                                  probeCmd "streams" [ $"out-{lbl} {token} café"; $"err-{lbl} {token}"; "0" ]
                              }

                              stage "skipped-child" {
                                  Stage.when' (false, $"skip-{lbl} {token}")
                                  cmd $"dotnet --version"
                              }
                          }
                      }
                  }

              let obsA = RecordingObserver ()
              let obsB = RecordingObserver ()
              use outA = new StringWriter (NewLine = "\n")
              use errA = new StringWriter (NewLine = "\n")
              use outB = new StringWriter (NewLine = "\n")
              use errB = new StringWriter (NewLine = "\n")

              let secretA = "SECRET_ALPHA_991"
              let secretB = "SECRET_BETA_882"

              let taskA =
                  Task.Run (fun () ->
                      app.Invoke (
                          [ "pipeline"; "--label"; "runA"; "--token"; secretA ],
                          host = host,
                          output = outA,
                          error = errA,
                          envReader = mapEnv [ "AGENT", "1" ],
                          observer = obsA
                      ))

              let taskB =
                  Task.Run (fun () ->
                      app.Invoke (
                          [ "pipeline"; "--label"; "runB"; "--token"; secretB ],
                          host = host,
                          output = outB,
                          error = errB,
                          envReader = mapEnv [ "RANVIER_BUILD_DISABLE_AI", "1" ],
                          observer = obsB
                      ))

              Expect.isTrue (barrierA.Wait (TimeSpan.FromSeconds 10.0)) "Expected runA to enter inner stage"
              Expect.isTrue (barrierB.Wait (TimeSpan.FromSeconds 10.0)) "Expected runB to enter inner stage concurrently"
              proceed.Set ()

              let resA = taskA.GetAwaiter().GetResult()
              let resB = taskB.GetAwaiter().GetResult()

              Expect.equal resA.ExitCode 0 $"Expected runA exit 0, stderr: {errA}"
              Expect.equal resB.ExitCode 0 $"Expected runB exit 0, stderr: {errB}"

              // Verify started paths on both observers
              Expect.equal
                  (obsA.Started |> List.map fst)
                  [ [ "outer" ]; [ "outer"; "inner" ] ]
                  "Expected hierarchical stage start paths on obsA (skipped-child bypassed without OnStageStarted)"

              Expect.equal (obsB.Started |> List.map fst) [ [ "outer" ]; [ "outer"; "inner" ] ] "Expected hierarchical stage start paths on obsB"

              // Verify disjoint outputs, zero secret leaks, UTF-8 preservation, and zero line duplication
              let checkObserverIsolation (obs: RecordingObserver) (ownLbl: string) (otherLbl: string) (ownSecret: string) (otherSecret: string) =
                  let allText =
                      obs.Outputs
                      |> List.map (fun (_, _, txt) -> txt)
                      |> String.concat ""

                  Expect.stringContains allText $"begin-{ownLbl} secret=*** 日本語 🚀" $"Expected WriteLine output in {ownLbl}"
                  Expect.stringContains allText $"out-{ownLbl} *** café" $"Expected child stdout in {ownLbl}"
                  Expect.stringContains allText $"err-{ownLbl} ***" $"Expected child stderr in {ownLbl}"
                  Expect.isFalse (allText.Contains (otherLbl, StringComparison.Ordinal)) $"Observer for {ownLbl} must not receive {otherLbl} events"
                  Expect.isFalse (allText.Contains (ownSecret, StringComparison.Ordinal)) $"Observer for {ownLbl} must mask {ownSecret}"
                  Expect.isFalse (allText.Contains (otherSecret, StringComparison.Ordinal)) $"Observer for {ownLbl} must not contain {otherSecret}"

                  let stdoutMatches =
                      obs.Outputs
                      |> List.filter (fun (path, stream, txt) ->
                          path = [ "outer"; "inner" ]
                          && stream = StdStream.Out
                          && txt.Contains ($"out-{ownLbl}", StringComparison.Ordinal))

                  Expect.equal stdoutMatches.Length 1 $"Expected child stdout line to be delivered exactly once (got {stdoutMatches.Length})"

                  let stderrMatches =
                      obs.Outputs
                      |> List.filter (fun (path, stream, txt) ->
                          path = [ "outer"; "inner" ]
                          && stream = StdStream.Err
                          && txt.Contains ($"err-{ownLbl}", StringComparison.Ordinal))

                  Expect.equal stderrMatches.Length 1 $"Expected child stderr line to be delivered exactly once (got {stderrMatches.Length})"

                  Expect.equal obs.Annotations.Length 1 $"Expected 1 annotation on {ownLbl}"
                  let annPath, ann = obs.Annotations[0]
                  Expect.equal annPath [ "outer"; "inner" ] "Expected annotation attributed to [outer; inner]"
                  Expect.equal ann.Message $"warn-{ownLbl} ***" "Expected redacted annotation message"
                  Expect.equal ann.Title (ValueSome $"title-{ownLbl} ***") "Expected redacted annotation title"

                  // Both inner, skipped-child (bypassed), and outer must report OnStageCompleted with masked reasons
                  let completedNames = obs.Completed |> List.map _.Name
                  Expect.equal completedNames [ "inner"; "skipped-child"; "outer" ] "Expected inner, bypassed skipped-child, and outer completions"

                  let skippedRpt =
                      obs.Completed
                      |> List.find (fun r -> r.Name = "skipped-child")
                  Expect.equal
                      skippedRpt.Outcome
                      (StageOutcome.Skipped (ValueSome $"skip-{ownLbl} ***"))
                      "Expected masked skip reason on bypassed stage report"

              checkObserverIsolation obsA "runA" "runB" secretA secretB
              checkObserverIsolation obsB "runB" "runA" secretB secretA
          } ]

let private extensionTests =
    testList
        "extensions"
        [ test
              "CommandDirectives.extension mounts subcommand reading BuildSchema via getApp, deduplicates by Id (last wins), and exposes EffectiveWorkDir/CacheDir/Env" {
              withTempDir "meta" (fun tmp ->
                  let cacheSub = Path.Combine (tmp, ".custom-cache")
                  let createdByFirst = ref 0

                  let extFirst =
                      { new ICliExtension with
                          member _.Id = "tui"

                          member _.CreateCommands(_) =
                              Interlocked.Increment (createdByFirst) |> ignore

                              [ command "first-tui" { fun (ctx: CommandContext) -> ctx.Out.WriteLine ("from-first") } ]

                          member _.TryIntercept(_) = ValueNone }

                  let extSecond =
                      { new ICliExtension with
                          member _.Id = "tui"

                          member _.CreateCommands(getApp) =
                              [ command "tui" {
                                    description "Launch interactive TUI"

                                    fun (ctx: CommandContext) ->
                                        let selfApp = getApp ()
                                        let schema = selfApp.BuildSchema (envReader = mapEnv [ "MY_SECRET_ENV", "top-secret-val" ])
                                        let subNames =
                                            schema.Command.Subcommands
                                            |> List.map _.Name
                                            |> String.concat ","
                                        ctx.Out.WriteLine ($"schema:{schema.Command.Name}:{subNames}")
                                } ]

                          member _.TryIntercept(_) = ValueNone }

                  let secOpt =
                      Opt.stringOption "--api-key"
                      |> Opt.defFromEnv "MY_SECRET_ENV"
                      |> Opt.sensitive

                  let app =
                      cli {
                          cliName "my-build"
                          workdir tmp
                          cacheDir cacheSub
                          env "CUSTOM_CLI_FLAG" "enabled"
                          extension extFirst
                          extension extSecond

                          command "pack" {
                              stage "nupkg" {
                                  let! _ = secOpt
                                  proc { return () }
                              }
                          }
                      }

                  Expect.equal createdByFirst.Value 0 "Duplicate extension Id overridden by later directive should not materialize commands"
                  Expect.equal app.EffectiveWorkDir (Path.GetFullPath tmp) "Expected EffectiveWorkDir to match root workdir"
                  Expect.equal app.EffectiveCacheDir (Some (Path.GetFullPath cacheSub)) "Expected EffectiveCacheDir to match root cacheDir"
                  Expect.equal app.EffectiveEnv["CUSTOM_CLI_FLAG"] "enabled" "Expected EffectiveEnv to contain root env directive"

                  let schemaWithEnv = app.BuildSchema (envReader = mapEnv [ "MY_SECRET_ENV", "top-secret-val" ])
                  let packSchema =
                      schemaWithEnv.Command.Subcommands
                      |> List.find (fun c -> c.Name = "pack")
                  let keySchema =
                      packSchema.Options
                      |> List.find (fun o -> o.Name = "--api-key")
                  Expect.equal keySchema.DefaultValue (Some "***") "Expected sensitive env default masked as *** in BuildSchema(envReader)"

                  let schemaWithoutEnv = app.BuildSchema (envReader = mapEnv [])
                  let packSchemaEmpty =
                      schemaWithoutEnv.Command.Subcommands
                      |> List.find (fun c -> c.Name = "pack")
                  let keySchemaEmpty =
                      packSchemaEmpty.Options
                      |> List.find (fun o -> o.Name = "--api-key")
                  Expect.equal keySchemaEmpty.DefaultValue None "Expected unset env default to report None in BuildSchema(envReader)"

                  use outW = new StringWriter (NewLine = "\n")
                  let res = app.Invoke ([ "tui" ], output = outW)
                  Expect.equal res.ExitCode 0 "Expected mounted extension command to succeed"
                  Expect.equal
                      (outW.ToString().Trim())
                      "schema:my-build:pack,tui"
                      "Expected extension command to read initialized CliApp schema via getApp ()")
          }

          test "CommandDirectives.extension raises ArgumentException when colliding with an existing user subcommand or alias" {
              let collidingExt cmdName =
                  { new ICliExtension with
                      member _.Id = "collision-ext"
                      member _.CreateCommands(_) =
                          [ command cmdName { return 0 } ]
                      member _.TryIntercept(_) = ValueNone }

              Expect.throwsT<ArgumentException>
                  (fun () ->
                      cli {
                          extension (collidingExt "tui")
                          command "tui" { return 0 }
                      }
                      |> ignore)
                  "Expected ArgumentException when extension command collides with user subcommand name"

              Expect.throwsT<ArgumentException>
                  (fun () ->
                      cli {
                          extension (collidingExt "tests")

                          command "test" {
                              alias "tests"
                              return 0
                          }
                      }
                      |> ignore)
                  "Expected ArgumentException when extension command collides with user subcommand alias"
          }

          test
              "Attaching extension to a single-stage root CLI preserves 'default' subcommand in schema alongside extension while keeping root invocation intact" {
              let mutable runs = 0
              let fastOpt = Opt.flag "--fast" |> Opt.description "Fast mode"

              let tuiExt =
                  { new ICliExtension with
                      member _.Id = "tui"

                      member _.CreateCommands(getApp) =
                          [ command "tui" {
                                fun (ctx: CommandContext) ->
                                    let subs =
                                        (getApp ()).BuildSchema().Command.Subcommands
                                        |> List.map _.Name
                                        |> String.concat ","

                                    ctx.Out.WriteLine ($"tui-subs:{subs}")
                            } ]

                      member _.TryIntercept(_) = ValueNone }

              let app =
                  cli {
                      cliName "single-root"
                      extension tuiExt

                      stage "build" {
                          let! fast = fastOpt

                          proc {
                              let! ctx = Proc.context
                              Interlocked.Increment (&runs) |> ignore
                              ctx.WriteLine ($"built-fast={fast}")
                          }
                      }
                  }

              // 1. Root invocation with flag (no subcommand) still works directly
              use rootOut = new StringWriter (NewLine = "\n")
              let rootRes = app.Invoke ([ "--fast" ], output = rootOut, envReader = mapEnv [ "RANVIER_BUILD_DISABLE_AI", "1" ])
              Expect.equal rootRes.ExitCode 0 "Expected direct root invocation with --fast to succeed"
              Expect.stringContains (rootOut.ToString ()) "built-fast=True" "Expected --fast bound on root invocation"
              Expect.equal runs 1 "Expected 1 stage execution"

              // 2. Synthetic 'default' subcommand invocation works for TUI / explicit callers
              use defOut = new StringWriter (NewLine = "\n")
              let defRes = app.Invoke ([ "default"; "--fast" ], output = defOut, envReader = mapEnv [ "RANVIER_BUILD_DISABLE_AI", "1" ])
              Expect.equal defRes.ExitCode 0 "Expected 'default' subcommand invocation to succeed"
              Expect.stringContains (defOut.ToString ()) "built-fast=True" "Expected --fast bound on 'default' subcommand"
              Expect.equal runs 2 "Expected 2nd stage execution"

              // 3. Extension 'tui' subcommand sees both 'default' and 'tui' in BuildSchema
              use tuiOut = new StringWriter (NewLine = "\n")
              let tuiRes = app.Invoke ([ "tui" ], output = tuiOut)
              Expect.equal tuiRes.ExitCode 0 "Expected 'tui' subcommand to succeed"
              Expect.equal (tuiOut.ToString().Trim()) "tui-subs:default,tui" "Expected 'default' alongside 'tui' in single-stage root schema"
          }

          test
              "ICliExtension.TryIntercept intercepts normal runs when bypassExtensions is false/omitted and skips bypassExtensions=true, own command, --help, --schema, and --explain" {
              let interceptedPaths = ResizeArray<string list * string[]>()
              let mutable localRuns = 0

              let interceptExt =
                  { new ICliExtension with
                      member _.Id = "bridge"

                      member _.CreateCommands(_) =
                          [ command "tui" {
                                fun (ctx: CommandContext) ->
                                    ctx.Out.WriteLine ("tui-ran-locally")
                                    0
                            } ]

                      member _.TryIntercept(req) =
                          interceptedPaths.Add ((req.MatchedCommandPath, req.Args))

                          match req.Output with
                          | Some w -> w.WriteLine ("intercepted-by-bridge")
                          | None -> ()

                          ValueSome
                              { ExitCode = 77; Outcome = StageOutcome.Succeeded; Elapsed = TimeSpan.FromMilliseconds 5.0; Reports = []; Timings = [] } }

              let app =
                  cli {
                      cliName "bridge-cli"
                      extension interceptExt

                      command "dev" {
                          command "check" {
                              let! ctx = Command.context
                              Interlocked.Increment (&localRuns) |> ignore
                              ctx.Out.WriteLine ("ran-locally")
                              return 0
                          }
                      }
                  }

              // 1. Normal invocation -> intercepted
              use out1 = new StringWriter (NewLine = "\n")
              let r1 = app.Invoke ([ "dev"; "check" ], output = out1)
              Expect.equal r1.ExitCode 77 "Expected intercepted exit code 77"
              Expect.equal (out1.ToString().Trim()) "intercepted-by-bridge" "Expected intercepted output"
              Expect.equal localRuns 0 "Local handler must not run when intercepted"
              Expect.equal interceptedPaths.Count 1 "Expected 1 interception"
              Expect.equal (fst interceptedPaths[0]) [ "dev"; "check" ] "Expected MatchedCommandPath = [dev; check]"

              // 2. bypassExtensions = true -> runs locally without calling TryIntercept
              use out2 = new StringWriter (NewLine = "\n")
              let r2 = app.Invoke ([ "dev"; "check" ], output = out2, bypassExtensions = true)
              Expect.equal r2.ExitCode 0 "Expected local exit code 0 when bypassExtensions = true"
              Expect.equal (out2.ToString().Trim()) "ran-locally" "Expected local output"
              Expect.equal localRuns 1 "Expected local handler to execute"
              Expect.equal interceptedPaths.Count 1 "TryIntercept must not be called when bypassExtensions = true"

              // 3. Extension's own command ('tui') -> never intercepted
              use outTui = new StringWriter (NewLine = "\n")
              let rTui = app.Invoke ([ "tui" ], output = outTui)
              Expect.equal rTui.ExitCode 0 "Expected extension command exit 0"
              Expect.equal (outTui.ToString().Trim()) "tui-ran-locally" "Expected extension command to run locally"
              Expect.equal interceptedPaths.Count 1 "TryIntercept must not be called on extension's own command"

              // 4. --help, --schema, and --explain -> never intercepted
              for inspectionArgs in [ [ "dev"; "check"; "--help" ]; [ "dev"; "check"; "--schema" ]; [ "dev"; "check"; "--explain" ] ] do
                  use inspOut = new StringWriter (NewLine = "\n")
                  use inspErr = new StringWriter (NewLine = "\n")
                  let inspRes = app.Invoke (inspectionArgs, output = inspOut, error = inspErr)
                  Expect.equal inspRes.ExitCode 0 $"Expected exit 0 for {String.Join (' ', inspectionArgs)}"
                  Expect.equal interceptedPaths.Count 1 $"TryIntercept must not run for {String.Join (' ', inspectionArgs)}"
          } ]

let private explainMethodTests =
    testList
        "cliapp-explain"
        [ test "CliApp.Explain returns Ok ExplainDoc with 0 processes started and Error (2, msg) on invalid CLI arguments" {
              let mutable producerExecutions = 0
              let mutable stageExecutions = 0

              let groupOpt =
                  Opt.choices "--group" [ "all", "all"; "dotnet", "dotnet"; "aot", "aot" ]
                  |> Opt.def "all"

              let metaProd =
                  produce "git-sha" {
                      Interlocked.Increment (&producerExecutions)
                      |> ignore
                      return! probeCmd "echo-args" [ "abc123" ] |> Proc.text
                  }

              let app =
                  cli {
                      cliName "build"

                      command "test" {
                          description "Run verification suite"

                          stage "checks" {
                              let! grp = groupOpt
                              and! _ = metaProd

                              stage "dotnet" {
                                  Stage.when' (grp = "all" || grp = "dotnet", "group excludes dotnet")

                                  proc {
                                      Interlocked.Increment (&stageExecutions) |> ignore
                                      return ()
                                  }

                                  cmd $"dotnet test"
                              }

                              stage "aot" {
                                  Stage.when' (grp = "all" || grp = "aot", "group excludes aot")
                                  cmd $"dotnet publish -r win-x64"
                              }
                          }
                      }
                  }

              match app.Explain ([ "test"; "--group"; "dotnet" ]) with
              | Error (code, msg) -> failtest $"Expected Ok ExplainDoc, got Error ({code}, {msg})"
              | Ok doc ->
                  Expect.equal doc.FormatVersion 1 "Expected FormatVersion = 1"
                  Expect.equal doc.CommandName "test" "Expected CommandName = test"
                  Expect.equal doc.CommandKind CommandKind.Stages "Expected CommandKind.Stages"
                  Expect.equal producerExecutions 0 "Explain must start 0 producer processes"
                  Expect.equal stageExecutions 0 "Explain must execute 0 stage bodies"
                  Expect.equal doc.Producers.Length 1 "Expected git-sha producer in ExplainDoc"
                  Expect.equal doc.Producers[0].Name "git-sha" "Expected git-sha producer"
                  Expect.equal doc.Stages.Length 1 "Expected top-level checks stage"

                  let groupInput =
                      doc.Inputs
                      |> List.find (fun i -> i.Name = "--group")
                  Expect.equal groupInput.Value (Some "dotnet") "Expected bound --group = dotnet"

              match app.Explain ([ "test"; "--group"; "not-a-valid-group" ]) with
              | Ok _ -> failtest "Expected Error (2, msg) for invalid choice value"
              | Error (code, msg) ->
                  Expect.equal code 2 "Expected exit status 2 on parse error"
                  Expect.isNonEmpty msg "Expected non-empty parse error message"
          } ]

let private themeAndPrefsTests =
    testList
        "tui-themes"
        [ test
              "TuiTheme.inherited uses Color.Default surfaces with UseReverseHighlight = true, builtIn lookup works, and TuiPrefsDoc.codec validates formatVersion" {
              let inh = TuiTheme.inherited
              Expect.equal inh.Id "inherited" "Expected Id = inherited"
              Expect.isTrue inh.UseReverseHighlight "Expected UseReverseHighlight = true on inherited theme"
              Expect.equal inh.CanvasBg Color.Default "Expected CanvasBg = Color.Default"
              Expect.equal inh.CanvasFg Color.Default "Expected CanvasFg = Color.Default"
              Expect.equal inh.SurfaceBg Color.Default "Expected SurfaceBg = Color.Default"

              Expect.equal (List.length TuiTheme.builtIn) 6 "Expected 6 built-in themes"
              Expect.equal
                  (TuiTheme.tryFindById "nord" TuiTheme.builtIn
                   |> Option.map _.Name)
                  (Some "Nord")
                  "Expected tryFindById 'nord' to resolve Nord"
              Expect.equal (TuiTheme.tryFindById "unknown-theme" TuiTheme.builtIn) None "Expected None for unknown theme id"

              let prefs = { FormatVersion = 1; ThemeId = "nord" }
              let encoded = TuiPrefsDoc.codec.Encode prefs

              match TuiPrefsDoc.codec.Decode encoded with
              | Error err -> failtest $"Expected round-trip decode success, got: {err.Message}"
              | Ok decoded -> Expect.equal decoded prefs "Expected exact TuiPrefsDoc round-trip"

              match TuiPrefsDoc.codec.Decode """{"formatVersion":99,"themeId":"nord"}""" with
              | Ok unexpected -> failtest $"Expected FormatVersion = 99 to be rejected, got {unexpected}"
              | Error err -> Expect.stringContains err.Message "99" "Expected rejected version number in decode error"
          } ]

let tests =
    testList "ExtensionAndObserver" [ observerConcurrencyTests; extensionTests; explainMethodTests; themeAndPrefsTests ]
