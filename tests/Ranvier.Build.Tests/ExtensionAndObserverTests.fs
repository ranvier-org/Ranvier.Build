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
    let completed = ResizeArray<string list * ScopeReport>()
    let annotations = ResizeArray<string list * Annotation>()

    member _.Started = lock gate (fun () -> List.ofSeq started)
    member _.Outputs = lock gate (fun () -> List.ofSeq outputs)
    member _.Completed = lock gate (fun () -> completed |> Seq.map snd |> Seq.toList)
    member _.CompletedWithPaths = lock gate (fun () -> List.ofSeq completed)
    member _.Annotations = lock gate (fun () -> List.ofSeq annotations)

    interface IRunObserver with
        member _.OnStageStarted(stagePath, mode) =
            lock gate (fun () -> started.Add ((stagePath, mode)))

        member _.OnStageOutput(stagePath, stream, text) =
            lock gate (fun () -> outputs.Add ((stagePath, stream, text)))

        member _.OnStageCompleted(stagePath, report) =
            lock gate (fun () -> completed.Add ((stagePath, report)))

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

                  // Both inner, skipped-child (bypassed), and outer must report OnStageCompleted with hierarchical paths and masked reasons
                  let completedPaths = obs.CompletedWithPaths |> List.map fst
                  Expect.equal
                      completedPaths
                      [ [ "outer"; "inner" ]; [ "outer"; "skipped-child" ]; [ "outer" ] ]
                      "Expected hierarchical stagePath on OnStageCompleted for executed and bypassed stages"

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
          }

          test
              "ObservingRunRenderer buffers PTY TerminalOutput across split multibyte UTF-8 and split secrets without duplicating lines or dropping subsequent Redirected stdout" {
              let utf8 = System.Text.UTF8Encoding (false)
              let secret = "SECRET_PTY_TOKEN_42"
              let redactor = Redactor ()
              redactor.Register secret

              use innerOut = new StringWriter (NewLine = "\n")
              use innerErr = new StringWriter (NewLine = "\n")
              let inner = new PlainRenderer (innerOut, innerErr, redactor, 80, false) :> IRunRenderer
              let obs = RecordingObserver ()
              use observing = new ObservingRunRenderer (inner, obs, redactor) :> IRunRenderer

              observing.OnStageStart "compile" 0 VerboseOutput

              // 1. Line 1: "progress 🚀 日 key=SECRET_PTY_TOKEN_42\r\n"
              // Split 4-byte emoji 🚀 (F0 9F | 9A 80), 3-byte CJK 日 (E6 | 97 A5), and secret ("SECRET_PTY_" | "TOKEN_42\r\n")
              let prefixBytes = utf8.GetBytes ("progress ")
              let rocketBytes = utf8.GetBytes ("🚀") // 4 bytes
              let spaceBytes = utf8.GetBytes (" ")
              let cjkBytes = utf8.GetBytes ("日") // 3 bytes
              let keyPrefixBytes = utf8.GetBytes (" key=SECRET_PTY_")
              let keySuffixBytes = utf8.GetBytes ("TOKEN_42\r\n")

              let chunk1 = Array.concat [ prefixBytes; rocketBytes[0..1] ]
              let chunk2 = Array.concat [ rocketBytes[2..3]; spaceBytes; cjkBytes[0..0] ]
              let chunk3 = Array.concat [ cjkBytes[1..2]; keyPrefixBytes ]
              let chunk4 = keySuffixBytes

              observing.OnStreamChunk "compile" SubprocessOutputKind.TerminalOutput chunk1
              observing.OnStreamChunk "compile" SubprocessOutputKind.TerminalOutput chunk2
              observing.OnStreamChunk "compile" SubprocessOutputKind.TerminalOutput chunk3
              observing.OnStreamChunk "compile" SubprocessOutputKind.TerminalOutput chunk4
              // Proc.fs also feeds TerminalOutput into stdoutAcc -> OnStageStreamLine; must NOT duplicate!
              observing.OnStageStreamLine "compile" StdStream.Out false "progress 🚀 日 key=***"

              // 2. Trailing partial PTY output (no \r or \n) with secret split across chunks before a redirected step
              observing.OnStreamChunk "compile" SubprocessOutputKind.TerminalOutput (utf8.GetBytes ("tail=SECRET_PTY"))
              observing.OnStreamChunk "compile" SubprocessOutputKind.TerminalOutput (utf8.GetBytes ("_TOKEN_42"))
              observing.OnStageStreamLine "compile" StdStream.Out false "tail=***"

              // 3. Subsequent Redirected step in the SAME stage ("compile"): Proc.fs emits StandardOutput chunk then OnStageStreamLine
              let redirLine = $"redirected-after-pty {secret}"
              observing.OnStreamChunk "compile" SubprocessOutputKind.StandardOutput (utf8.GetBytes (redirLine + "\n"))
              observing.OnStageStreamLine "compile" StdStream.Out false (redactor.Mask redirLine)

              // 4. Final PTY step with trailing partial secret flushed at OnStageComplete
              observing.OnStreamChunk "compile" SubprocessOutputKind.TerminalOutput (utf8.GetBytes ("final-tail SECRET_"))
              observing.OnStreamChunk "compile" SubprocessOutputKind.TerminalOutput (utf8.GetBytes ("PTY_TOKEN_42"))
              observing.OnStageStreamLine "compile" StdStream.Out false "final-tail ***"

              let report: ScopeReport =
                  { Name = "compile"
                    Outcome = StageOutcome.Succeeded
                    Propagates = true
                    Elapsed = TimeSpan.FromMilliseconds 12.0
                    Failures = []
                    Nested = [] }

              observing.OnStageComplete report 0 VerboseOutput

              let combined =
                  obs.Outputs
                  |> List.map (fun (_, _, txt) -> txt)
                  |> String.concat ""

              Expect.isFalse (combined.Contains ("\uFFFD", StringComparison.Ordinal)) $"Expected zero UTF-8 replacement chars, got: {combined}"
              Expect.isFalse (combined.Contains (secret, StringComparison.Ordinal)) $"Expected full secret redacted, got: {combined}"
              Expect.isFalse (combined.Contains ("SECRET_PTY", StringComparison.Ordinal)) $"Expected split secret prefix redacted, got: {combined}"
              Expect.isFalse (combined.Contains ("TOKEN_42", StringComparison.Ordinal)) $"Expected split secret suffix redacted, got: {combined}"

              let expectedPieces =
                  [ [ "compile" ], StdStream.Out, "progress 🚀 日 key=***\r\n"
                    [ "compile" ], StdStream.Out, "tail=***"
                    [ "compile" ], StdStream.Out, "redirected-after-pty ***\n"
                    [ "compile" ], StdStream.Out, "final-tail ***" ]

              Expect.equal obs.Outputs expectedPieces "Expected exact redacted PTY chunks + preserved redirected stdout without duplicates"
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

              // 5. Bare Group invocations ([] and ['dev']) -> fail locally with exit code 2 without invoking TryIntercept
              for groupArgs in [ ([]: string list); [ "dev" ] ] do
                  use grpOut = new StringWriter (NewLine = "\n")
                  use grpErr = new StringWriter (NewLine = "\n")
                  let grpRes = app.Invoke (groupArgs, output = grpOut, error = grpErr)
                  Expect.equal grpRes.ExitCode 2 $"Expected exit code 2 for bare Group args [{String.Join (' ', groupArgs)}]"
                  Expect.equal interceptedPaths.Count 1 $"TryIntercept must not run for bare Group args [{String.Join (' ', groupArgs)}]"
          }

          test "Prematurely accessing compiled CliApp members inside ICliExtension.CreateCommands throws InvalidOperationException" {
              let eagerExt (probe: CliApp -> unit) =
                  { new ICliExtension with
                      member _.Id = "eager"
                      member _.CreateCommands(getApp) =
                          probe (getApp ())
                          []
                      member _.TryIntercept(_) = ValueNone }

              for label, probe in
                  [ "RootCommand", (fun (a: CliApp) -> a.RootCommand |> ignore)
                    "EffectiveCacheDir", (fun (a: CliApp) -> a.EffectiveCacheDir |> ignore)
                    "BuildSchema", (fun (a: CliApp) -> a.BuildSchema () |> ignore)
                    "Explain", (fun (a: CliApp) -> a.Explain ([]) |> ignore)
                    "Invoke", (fun (a: CliApp) -> a.Invoke ([]) |> ignore) ] do
                  Expect.throwsT<InvalidOperationException>
                      (fun () ->
                          cli {
                              extension (eagerExt probe)
                              command "ok" { return 0 }
                          }
                          |> ignore)
                      $"Expected InvalidOperationException when accessing {label} eagerly inside CreateCommands"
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
