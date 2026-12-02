module Ranvier.Build.Tests.ProcTests

open System
open System.Collections.Generic
open System.Diagnostics
open System.Globalization
open System.IO
open System.Text
open System.Threading
open System.Threading.Tasks
open Expecto
open Ranvier.Build
open Ranvier.Wire
open Ranvier.Wire.Thoth.Json.Core

type JsonProbePayload = { Name: string; Count: int }

let private jsonProbeCodec: WireCodec<JsonProbePayload> =
    objectCodec {
        let! name = Codec.field "name" _.Name Codec.string
        and! count = Codec.field "count" _.Count Codec.int
        return { Name = name; Count = count }
    }
    |> WireCodec.ofCodec

let private probeCmd (mode: string) (extraArgs: string list) : Cmd =
    let apphost = ChildProbePath.apphost ()

    if File.Exists apphost then
        Cmd.exec apphost (mode :: extraArgs)
    else
        Cmd.exec "dotnet" (ChildProbePath.resolve () :: mode :: extraArgs)

let private runSync (runtime: StepRuntime) (p: Proc<'T>) : Result<'T, FailureKind> =
    (Proc.execute runtime p).GetAwaiter().GetResult()

let private runDefault (p: Proc<'T>) : Result<'T, FailureKind> =
    runSync (StepRuntime.createDefault ()) p

let captureAndFailureTests =
    testList
        "capture-and-failure"
        [ test "Proc.text, Proc.lines, and Proc.raw preserve spaces and Unicode without echoing to stream sink and retain capture on ExitCode failure" {
              let streamedLines = ResizeArray<StdStream * string>()
              let streamedChunks = ResizeArray<int>()

              let runtime =
                  { StepRuntime.createDefault () with
                      OnStreamLine = ValueSome (fun s l -> streamedLines.Add (s, l))
                      OnStreamChunk = ValueSome (fun _ b -> streamedChunks.Add (b.Length)) }

              let argWithSpaces = "hello   world"
              let unicodeArg = "日本語 🚀 café"
              let emptyArg = ""
              let echoCmd = probeCmd "echo-args" [ argWithSpaces; unicodeArg; emptyArg ]

              let textRes = runSync runtime (Proc.text echoCmd)

              Expect.equal textRes (Ok $"3\n{argWithSpaces}\n{unicodeArg}") "Expected Proc.text to trim trailing newline chars"

              // Verify Proc.lines keeps trailing empty argument line while dropping only the final newline
              let linesRes = runSync runtime (Proc.lines echoCmd)

              Expect.equal linesRes (Ok [| "3"; argWithSpaces; unicodeArg; "" |]) "Expected Proc.lines to preserve all argument lines"

              // Empty output yields empty array
              let emptyStreamsCmd = probeCmd "streams" [ ""; ""; "0" ]
              let emptyLinesRes = runSync runtime (Proc.lines emptyStreamsCmd)
              Expect.equal emptyLinesRes (Ok [||]) "Expected Proc.lines on empty stdout to return empty array"

              let rawRes = runSync runtime (Proc.raw (probeCmd "streams" [ "raw-out"; "raw-err"; "0" ]))

              Expect.equal rawRes (Ok { ExitCode = 0; Stdout = "raw-out\n"; Stderr = "raw-err\n" }) "Expected Proc.raw full capture"

              Expect.isEmpty streamedLines "Expected quiet capture commands not to echo to OnStreamLine"
              Expect.isEmpty streamedChunks "Expected quiet capture commands not to echo to OnStreamChunk"

              // Non-zero exit retains Stdout and Stderr in FailureKind.ExitCode and masks secrets in cmd label
              let secretVal = "super-secret-flag-99"
              let redactor = Redactor ()

              let failCmd =
                  probeCmd "streams" [ "out-body"; $"err-{secretVal}"; "3" ]
                  |> Cmd.secretArg secretVal

              let failRes = runSync { runtime with Redactor = redactor } (Proc.text failCmd)

              match failRes with
              | Error (FailureKind.ExitCode (cmdText, code, ValueSome cap)) ->
                  Expect.equal code 3 "Expected exit code 3"

                  Expect.isFalse (cmdText.Contains (secretVal, StringComparison.Ordinal)) "Expected secret masked in cmd label"

                  Expect.stringContains cmdText "***" "Expected masked placeholder in cmd label"
                  Expect.equal cap.ExitCode 3 "Expected capture ExitCode = 3"
                  Expect.equal cap.Stdout "out-body\n" "Expected captured stdout retained"
                  Expect.equal cap.Stderr "err-***\n" "Expected captured stderr retained and secret-masked"
              | other -> failtest $"Expected FailureKind.ExitCode(_, 3, ValueSome _), got {other}"

              // Accepted non-zero exit code succeeds
              let acceptedCmd =
                  probeCmd "streams" [ "ok-3"; ""; "3" ]
                  |> Cmd.acceptExit [ 0; 3 ]

              Expect.equal (runDefault (Proc.text acceptedCmd)) (Ok "ok-3") "Expected Cmd.acceptExit [0; 3] to accept exit 3"
          }

          test "Proc.attempt returns ProcCapture on non-zero exit and faults with StartFailed on missing executable" {
              let streamed = ResizeArray<StdStream * string>()

              let runtime = { StepRuntime.createDefault () with OnStreamLine = ValueSome (fun s l -> streamed.Add (s, l)) }

              let attemptRes = runSync runtime (Proc.attempt (probeCmd "streams" [ "out"; "err"; "7" ]))

              Expect.equal
                  attemptRes
                  (Ok { ExitCode = 7; Stdout = "out\n"; Stderr = "err\n" })
                  "Expected Proc.attempt to succeed with ExitCode 7 capture"

              Expect.isEmpty streamed "Expected Proc.attempt not to echo to stream sink"

              let secretToken = "missing-bin-secret-xyz"
              let missingCmd = cmd $"__missing_ranvier_bin__ --token {Cmd.secret secretToken}"

              let missingRes = runDefault (Proc.attempt missingCmd)

              match missingRes with
              | Error (FailureKind.StartFailed (cmdLabel, message)) ->
                  Expect.stringContains cmdLabel "__missing_ranvier_bin__" "Expected missing executable in StartFailed label"

                  Expect.isFalse (cmdLabel.Contains (secretToken, StringComparison.Ordinal)) "Expected secret masked in StartFailed label"

                  Expect.isNotEmpty message "Expected non-empty OS start failure message"
              | other -> failtest $"Expected FailureKind.StartFailed, got {other}"
          }

          test "Proc.json decodes valid stdout via WireCodec and classifies malformed JSON as DecodeError" {
              let validJson = """{"name":"ranvier","count":42}"""

              let okRes =
                  runDefault (
                      probeCmd "streams" [ validJson; ""; "0" ]
                      |> Proc.json jsonProbeCodec
                  )

              Expect.equal okRes (Ok { Name = "ranvier"; Count = 42 }) "Expected decoded JsonProbePayload"

              let secret = "json-tok-777"

              let badCmd =
                  probeCmd "streams" [ $"not-json-{secret}"; ""; "0" ]
                  |> Cmd.secretArg secret

              match runDefault (Proc.json jsonProbeCodec badCmd) with
              | Error (FailureKind.DecodeError (cmdLabel, msg, rawOut)) ->
                  Expect.isFalse (cmdLabel.Contains (secret, StringComparison.Ordinal)) "Expected secret masked in DecodeError cmd"

                  Expect.isNotEmpty msg "Expected WireError message"
                  Expect.equal rawOut "not-json-***\n" "Expected rawStdout masked in DecodeError"
              | other -> failtest $"Expected FailureKind.DecodeError, got {other}"
          } ]

let isolationStdinAndStreamingTests =
    testList
        "isolation-stdin-and-streaming"
        [ test "Cmd.env, Cmd.unsetEnv, and Cmd.workdir isolate child environment and working directory without mutating host state" {
              let hostCwdBefore = Environment.CurrentDirectory
              let envKey = $"RANVIER_PROC_TEST_{Guid.NewGuid ():N}"
              let inheritedKey = $"RANVIER_PROC_INHERITED_{Guid.NewGuid ():N}"
              Expect.isNull (Environment.GetEnvironmentVariable envKey) "Precondition: envKey unset in host"

              let tempDir = Path.Combine (Path.GetTempPath (), $"ranvier-proc-wd-{Guid.NewGuid ():N}")

              Directory.CreateDirectory (tempDir) |> ignore

              try
                  let runtime = { StepRuntime.createDefault () with InheritedEnv = Map.ofList [ inheritedKey, Some "from-stage" ] }

                  // Child sees Cmd.env and inherited stage env
                  let childVal =
                      probeCmd "env" [ envKey ]
                      |> Cmd.env envKey "isolated-val-123"
                      |> Cmd.workdir tempDir
                      |> Proc.text
                      |> runSync runtime

                  Expect.equal childVal (Ok "isolated-val-123") "Expected child to read per-command env var"
                  Expect.isNull (Environment.GetEnvironmentVariable envKey) "Expected host env var untouched"
                  Expect.equal Environment.CurrentDirectory hostCwdBefore "Expected host CurrentDirectory untouched"

                  let inheritedVal =
                      probeCmd "env" [ inheritedKey ]
                      |> Proc.text
                      |> runSync runtime

                  Expect.equal inheritedVal (Ok "from-stage") "Expected child to inherit stage env"

                  let unsetVal =
                      probeCmd "env" [ inheritedKey ]
                      |> Cmd.unsetEnv inheritedKey
                      |> Proc.text
                      |> runSync runtime

                  Expect.equal unsetVal (Ok "") "Expected Cmd.unsetEnv to remove inherited env var in child"

                  // Verify child OS working directory is actually tempDir
                  let pwdCmd =
                      if OperatingSystem.IsWindows () then
                          Cmd.exec "cmd.exe" [ "/d"; "/c"; "cd" ]
                          |> Cmd.workdir tempDir
                      else
                          Cmd.exec "/bin/pwd" [] |> Cmd.workdir tempDir

                  match runSync runtime (Proc.text pwdCmd) with
                  | Ok childCwd ->
                      Expect.equal
                          (Path.GetFullPath (childCwd.Trim ()))
                          (Path.GetFullPath tempDir)
                          "Expected child working directory to match tempDir"
                  | Error err -> failtest $"Expected pwd command to succeed, got {err}"

                  Expect.equal Environment.CurrentDirectory hostCwdBefore "Expected host CurrentDirectory still untouched"
              finally
                  try
                      Directory.Delete (tempDir, true)
                  with _ ->
                      ()
          }

          test "StepRuntime.BaseEnv applies to both Proc.context and spawned child processes and injects DOTNET_CLI_HOME guard" {
              let locatorNames = [| "PATH"; "SystemRoot"; "DOTNET_ROOT"; "DOTNET_ROOT(x86)"; "LD_LIBRARY_PATH"; "DYLD_LIBRARY_PATH" |]

              let isLocatorKey (key: string) =
                  locatorNames
                  |> Array.exists (fun name -> String.Equals (key, name, StringComparison.OrdinalIgnoreCase))

              let makeRuntimeSafeBase () =
                  let comparer =
                      if OperatingSystem.IsWindows () then
                          StringComparer.OrdinalIgnoreCase
                      else
                          StringComparer.Ordinal

                  let d = Dictionary<string, string>(comparer)

                  for entry in Environment.GetEnvironmentVariables () do
                      let de = unbox<System.Collections.DictionaryEntry> entry

                      if not (isNull de.Key) && not (isNull de.Value) then
                          let k = string de.Key

                          if isLocatorKey k then
                              d[k] <- string de.Value

                  d

              let isOsSynthesizedKey (key: string) =
                  String.Equals (key, "NUMBER_OF_PROCESSORS", StringComparison.OrdinalIgnoreCase)
                  || key.StartsWith ("PROCESSOR_", StringComparison.OrdinalIgnoreCase)
                  || String.Equals (key, "OS", StringComparison.OrdinalIgnoreCase)

              let preferredUserKeys = [| "USERPROFILE"; "HOME"; "TEMP"; "TMP"; "APPDATA"; "USER"; "USERNAME" |]

              let hostOnlyKeyOpt =
                  match
                      preferredUserKeys
                      |> Array.tryFind (fun k -> not (String.IsNullOrEmpty (Environment.GetEnvironmentVariable k)))
                  with
                  | Some k -> Some k
                  | None ->
                      Environment.GetEnvironmentVariables().Keys
                      |> Seq.cast<obj>
                      |> Seq.map string
                      |> Seq.tryFind (fun k ->
                          k.Length > 0
                          && not (k.Contains '=')
                          && not (isLocatorKey k)
                          && not (isOsSynthesizedKey k)
                          && not (String.Equals (k, "BASE_CUSTOM_KEY", StringComparison.OrdinalIgnoreCase))
                          && not (String.Equals (k, "DOTNET_CLI_HOME", StringComparison.OrdinalIgnoreCase))
                          && not (String.Equals (k, "DOTNET_ADD_GLOBAL_TOOLS_TO_PATH", StringComparison.OrdinalIgnoreCase))
                          && not (String.IsNullOrEmpty (Environment.GetEnvironmentVariable k)))

              let customBaseDict = makeRuntimeSafeBase ()
              customBaseDict["BASE_CUSTOM_KEY"] <- "base-val-42"
              customBaseDict["DOTNET_CLI_HOME"] <- Path.Combine (Path.GetTempPath (), "ranvier-cli-home")
              let customBase = customBaseDict :> IReadOnlyDictionary<string, string>

              let baseRuntime = { StepRuntime.createDefault () with BaseEnv = ValueSome customBase }

              let combinedCheck =
                  proc {
                      let! ctx = Proc.context

                      Expect.equal (ctx.Env["BASE_CUSTOM_KEY"]) "base-val-42" "Expected BaseEnv key in ProcContext.Env"

                      Expect.equal (ctx.Env["DOTNET_ADD_GLOBAL_TOOLS_TO_PATH"]) "0" "Expected DOTNET_ADD_GLOBAL_TOOLS_TO_PATH=0 in ProcContext.Env"

                      match hostOnlyKeyOpt with
                      | Some hostOnlyKey ->
                          Expect.isFalse (ctx.Env.ContainsKey hostOnlyKey) $"Expected host key '{hostOnlyKey}' omitted from ProcContext.Env"
                      | None -> ()

                      let! childBaseVal = probeCmd "env" [ "BASE_CUSTOM_KEY" ] |> Proc.text

                      let! childGuardVal =
                          probeCmd "env" [ "DOTNET_ADD_GLOBAL_TOOLS_TO_PATH" ]
                          |> Proc.text

                      let! childHostLeak =
                          match hostOnlyKeyOpt with
                          | Some hostOnlyKey -> probeCmd "env" [ hostOnlyKey ] |> Proc.text
                          | None -> Proc.ret ""

                      return childBaseVal, childGuardVal, childHostLeak
                  }

              Expect.equal
                  (runSync baseRuntime combinedCheck)
                  (Ok ("base-val-42", "0", ""))
                  "Expected child process environment to match BaseEnv + DOTNET_CLI_HOME guard without leaking host vars"

              // Verify Cmd.env DOTNET_CLI_HOME on default runtime (BaseEnv = ValueNone), isolated runtime, explicit "1", and explicit unsetEnv
              let cmdGuardVal =
                  probeCmd "env" [ "DOTNET_ADD_GLOBAL_TOOLS_TO_PATH" ]
                  |> Cmd.env "DOTNET_CLI_HOME" (Path.Combine (Path.GetTempPath (), "cmd-cli-home"))

              if isNull (Environment.GetEnvironmentVariable "DOTNET_ADD_GLOBAL_TOOLS_TO_PATH") then
                  Expect.equal
                      (runDefault (Proc.text cmdGuardVal))
                      (Ok "0")
                      "Expected Cmd.env DOTNET_CLI_HOME to inject DOTNET_ADD_GLOBAL_TOOLS_TO_PATH=0 on default runtime"

              let isolatedNoHostGuard =
                  { StepRuntime.createDefault () with
                      BaseEnv = ValueSome (makeRuntimeSafeBase () :> IReadOnlyDictionary<string, string>) }

              Expect.equal
                  (runSync isolatedNoHostGuard (Proc.text cmdGuardVal))
                  (Ok "0")
                  "Expected Cmd.env DOTNET_CLI_HOME to inject DOTNET_ADD_GLOBAL_TOOLS_TO_PATH=0 in child"

              let cmdExplicitOverride =
                  cmdGuardVal
                  |> Cmd.env "DOTNET_ADD_GLOBAL_TOOLS_TO_PATH" "1"

              Expect.equal
                  (runSync isolatedNoHostGuard (Proc.text cmdExplicitOverride))
                  (Ok "1")
                  "Expected explicit Cmd.env DOTNET_ADD_GLOBAL_TOOLS_TO_PATH=1 to win in child"

              let cmdExplicitUnset =
                  cmdGuardVal
                  |> Cmd.unsetEnv "DOTNET_ADD_GLOBAL_TOOLS_TO_PATH"

              Expect.equal
                  (runSync isolatedNoHostGuard (Proc.text cmdExplicitUnset))
                  (Ok "")
                  "Expected explicit Cmd.unsetEnv DOTNET_ADD_GLOBAL_TOOLS_TO_PATH to remain unset in child"
          }

          test "Cmd.stdinText and Cmd.stdinBytes round-trip cleanly through ChildProbe stdin-echo without hanging on EOF" {
              let sampleText = "line one 🚀\nline two 日本語\nfinal line without newline"

              let echoedText =
                  probeCmd "stdin-echo" []
                  |> Cmd.stdinText sampleText
                  |> Proc.text
                  |> runDefault

              Expect.equal echoedText (Ok sampleText) "Expected stdinText to round-trip UTF-8 payload cleanly"

              let emptyEcho =
                  probeCmd "stdin-echo" []
                  |> Cmd.stdinText ""
                  |> Proc.text
                  |> runDefault

              Expect.equal emptyEcho (Ok "") "Expected empty stdinText to send EOF immediately without hanging"

              let payloadBytes = Encoding.UTF8.GetBytes ("raw-bytes-1\nraw-bytes-2\n")

              let echoedLines =
                  probeCmd "stdin-echo" []
                  |> Cmd.stdinBytes payloadBytes
                  |> Proc.lines
                  |> runDefault

              Expect.equal echoedLines (Ok [| "raw-bytes-1"; "raw-bytes-2" |]) "Expected stdinBytes round-trip"
          }

          test "Cmd.tapLines and Proc.run stream Out and Err lines and decode split UTF-8 and CRLF chunk boundaries cleanly" {
              let tapped = ResizeArray<StdStream * string>()
              let streamed = ResizeArray<StdStream * string>()
              let gate = obj ()

              let runtime =
                  { StepRuntime.createDefault () with OnStreamLine = ValueSome (fun s l -> lock gate (fun () -> streamed.Add (s, l))) }

              let runRes =
                  probeCmd "streams" [ "alpha 🚀"; "beta Ω"; "0" ]
                  |> Cmd.tapLines (fun s l -> lock gate (fun () -> tapped.Add (s, l)))
                  |> Proc.run
                  |> runSync runtime

              Expect.equal runRes (Ok ()) "Expected Proc.run to succeed"
              Expect.contains tapped (StdStream.Out, "alpha 🚀") "Expected tapped stdout line"
              Expect.contains tapped (StdStream.Err, "beta Ω") "Expected tapped stderr line"
              Expect.contains streamed (StdStream.Out, "alpha 🚀") "Expected streamed stdout line"
              Expect.contains streamed (StdStream.Err, "beta Ω") "Expected streamed stderr line"

              // Feed arbitrary byte-by-byte chunks splitting 4-byte UTF-8 emoji and CRLF across boundaries via stdin-echo
              let tricky = "first 🚀日本\r\nsecond café\r\nthird"
              let tappedSplit = ResizeArray<StdStream * string>()

              let splitRes =
                  probeCmd "stdin-echo" []
                  |> Cmd.stdinBytes (Encoding.UTF8.GetBytes tricky)
                  |> Cmd.tapLines (fun s l -> tappedSplit.Add (s, l))
                  |> Proc.lines
                  |> runDefault

              Expect.equal splitRes (Ok [| "first 🚀日本"; "second café"; "third" |]) "Expected normalized lines"

              Expect.equal
                  (List.ofSeq tappedSplit)
                  [ StdStream.Out, "first 🚀日本"; StdStream.Out, "second café"; StdStream.Out, "third" ]
                  "Expected tapLines to emit every line including final unterminated line without replacement chars"

              // Exercise incremental UTF-8 decoder directly with 1-byte chunks across multi-byte codepoints & split CRLF
              let emitted = ResizeArray<string>()
              let acc = Utf8StreamAccumulator (true, fun line -> emitted.Add (line))
              let rawBytes = Encoding.UTF8.GetBytes ("héllo 🚀\r\n日本\r\ntail")

              for i = 0 to rawBytes.Length - 1 do
                  acc.Feed ([| rawBytes[i] |])

              acc.Finish ()

              Expect.equal (List.ofSeq emitted) [ "héllo 🚀"; "日本"; "tail" ] "Expected 1-byte chunking to preserve UTF-8 and CRLF"

              Expect.equal (acc.CapturedText ()) "héllo 🚀\r\n日本\r\ntail" "Expected exact full captured text"

              // Exercise PTY mode via Ranvier.Terminal.Subprocess.tryPseudoTerminal + Subprocess.start on ChildProbe ansi
              let ptyChunks = ResizeArray<Ranvier.Terminal.SubprocessOutputKind * byte[]>()

              let ptyRuntime =
                  { StepRuntime.createDefault () with
                      AllowPty = true, ValueSome (80, 24)
                      OnStreamChunk = ValueSome (fun kind bytes -> ptyChunks.Add (kind, bytes)) }

              let ptyRes = runSync ptyRuntime (Proc.run (probeCmd "ansi" []))
              Expect.equal ptyRes (Ok ()) "Expected PTY Proc.run on ChildProbe ansi to succeed"

              let combinedAnsi =
                  Encoding.UTF8.GetString (
                      [| for _, b in ptyChunks do
                             yield! b |]
                  )

              Expect.stringContains combinedAnsi "green" "Expected ANSI output streamed through PTY session"

              Expect.stringContains combinedAnsi "bold-red" "Expected trailing ANSI segment streamed through PTY session"
          } ]

let cancellationAndTimeoutTests =
    testList
        "cancellation-and-timeout"
        [ testTask "Review Focus #4: cancelling sleep-with-child 30000 after 150ms kills child and grandchild within 3s without pipe deadlock" {
              let pidTcs = TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously)

              let cts = new CancellationTokenSource ()

              let runtime = { StepRuntime.createDefault () with CancellationToken = cts.Token }

              let sleepCmd =
                  probeCmd "sleep-with-child" [ "30000" ]
                  |> Cmd.tapLines (fun stream line ->
                      if stream = StdStream.Out then
                          let mutable parsedPid = 0

                          if Int32.TryParse (line.Trim (), NumberStyles.Integer, CultureInfo.InvariantCulture, &parsedPid) then
                              pidTcs.TrySetResult (parsedPid) |> ignore)

              let execTask = Proc.execute runtime (Proc.run sleepCmd)
              let mutable grandchildPidOpt: int voption = ValueNone

              try
                  let! grandchildPid = pidTcs.Task.WaitAsync (TimeSpan.FromSeconds 5.0)
                  grandchildPidOpt <- ValueSome grandchildPid
                  Expect.isGreaterThan grandchildPid 0 "Expected positive grandchild PID from ChildProbe"

                  do! Task.Delay (150)
                  let sw = Stopwatch.StartNew ()
                  cts.Cancel ()

                  let mutable cancelled = false

                  try
                      let! _ = execTask.WaitAsync (TimeSpan.FromSeconds 3.0)
                      ()
                  with
                  | :? TimeoutException -> failtest "Proc.execute deadlocked for > 3s on open grandchild stdout pipe after cancellation"
                  | :? OperationCanceledException -> cancelled <- true

                  Expect.isTrue cancelled "Expected outer cancellation to propagate OperationCanceledException"

                  // Poll briefly until OS reaps grandchild within the 3-second total budget
                  let mutable grandchildDead = false

                  while not grandchildDead
                        && sw.Elapsed < TimeSpan.FromSeconds 3.0 do
                      let exitedNow =
                          try
                              let proc = Process.GetProcessById (grandchildPid)

                              try
                                  proc.HasExited
                              finally
                                  proc.Dispose ()
                          with :? ArgumentException ->
                              true

                      if exitedNow then
                          grandchildDead <- true
                      else
                          do! Task.Delay (20)

                  sw.Stop ()

                  Expect.isTrue
                      grandchildDead
                      $"Expected grandchild PID {grandchildPid} terminated within 3s (elapsed {sw.Elapsed.TotalMilliseconds:F0}ms)"

                  Expect.isLessThan sw.Elapsed (TimeSpan.FromSeconds 3.0) "Expected tree teardown within 3 seconds"
              finally
                  cts.Dispose ()

                  match grandchildPidOpt with
                  | ValueSome pid ->
                      try
                          let p = Process.GetProcessById (pid)

                          try
                              if not p.HasExited then
                                  p.Kill (true)
                          finally
                              p.Dispose ()
                      with _ ->
                          ()
                  | ValueNone -> ()
          }

          testTask "Cmd.timeout and StepTimeout classify expiry as FailureKind.TimedOut while killing descendant tree" {
              let pidTcs = TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously)

              let budget = TimeSpan.FromMilliseconds 250.0

              let timedCmd =
                  probeCmd "sleep-with-child" [ "30000" ]
                  |> Cmd.timeout budget
                  |> Cmd.tapLines (fun stream line ->
                      if stream = StdStream.Out then
                          let mutable parsedPid = 0

                          if Int32.TryParse (line.Trim (), NumberStyles.Integer, CultureInfo.InvariantCulture, &parsedPid) then
                              pidTcs.TrySetResult (parsedPid) |> ignore)

              let sw = Stopwatch.StartNew ()

              let! outcome = (Proc.execute (StepRuntime.createDefault ()) (Proc.run timedCmd)).WaitAsync(TimeSpan.FromSeconds 5.0)

              sw.Stop ()

              match outcome with
              | Error (FailureKind.TimedOut (label, reportedBudget)) ->
                  Expect.stringContains label "sleep-with-child" "Expected command label in TimedOut"
                  Expect.equal reportedBudget budget "Expected configured timeout budget"
              | other -> failtest $"Expected FailureKind.TimedOut, got {other}"

              if pidTcs.Task.IsCompletedSuccessfully then
                  let grandchildPid = pidTcs.Task.Result
                  let mutable dead = false
                  let pollSw = Stopwatch.StartNew ()

                  while not dead
                        && pollSw.Elapsed < TimeSpan.FromSeconds 3.0 do
                      let exitedNow =
                          try
                              let proc = Process.GetProcessById (grandchildPid)

                              try
                                  proc.HasExited
                              finally
                                  proc.Dispose ()
                          with :? ArgumentException ->
                              true

                      if exitedNow then dead <- true else do! Task.Delay (20)

                  Expect.isTrue dead $"Expected grandchild PID {grandchildPid} killed on Cmd.timeout"

              // Also verify StepRuntime.StepTimeout on both a Cmd without Cmd.timeout and Proc.ofTask
              let stepBudget = TimeSpan.FromMilliseconds 120.0

              let stepRuntime = { StepRuntime.createDefault () with StepTimeout = ValueSome stepBudget }

              let! stepCmdOutcome =
                  (Proc.execute stepRuntime (Proc.run (probeCmd "sleep-with-child" [ "30000" ]))).WaitAsync(TimeSpan.FromSeconds 5.0)

              match stepCmdOutcome with
              | Error (FailureKind.TimedOut (_, reportedBudget)) ->
                  Expect.equal reportedBudget stepBudget "Expected StepRuntime.StepTimeout budget on command"
              | other -> failtest $"Expected FailureKind.TimedOut from StepTimeout on Cmd, got {other}"

              let slowTask (ct: CancellationToken) : Task<int> =
                  let work =
                      async {
                          do! Async.Sleep 30000
                          return 1
                      }

                  Async.StartAsTask (work, cancellationToken = ct)

              let! stepTaskOutcome = (Proc.execute stepRuntime (Proc.ofTask slowTask)).WaitAsync(TimeSpan.FromSeconds 5.0)

              match stepTaskOutcome with
              | Error (FailureKind.TimedOut (label, reportedBudget)) ->
                  Expect.equal label "task" "Expected task label on timed-out Proc.ofTask"
                  Expect.equal reportedBudget stepBudget "Expected StepRuntime.StepTimeout budget on Proc.ofTask"
              | other -> failtest $"Expected FailureKind.TimedOut from StepTimeout on Proc.ofTask, got {other}"
          }

          testTask "StepRuntime.StepTimeout accumulates across multiple steps, caps larger Cmd.timeout, and cancels Proc.context.CancellationToken" {
              // (a) Multi-step accumulation: 3 x 90ms = 270ms > 180ms StepTimeout (each individual step < 180ms)
              let accumBudget = TimeSpan.FromMilliseconds 180.0

              let accumRuntime = { StepRuntime.createDefault () with StepTimeout = ValueSome accumBudget }

              let sleep90 (ct: CancellationToken) : Task<unit> =
                  Async.StartAsTask (async { do! Async.Sleep 90 }, cancellationToken = ct)

              let multiStep =
                  proc {
                      do! Proc.ofTask sleep90
                      do! Proc.ofTask sleep90
                      do! Proc.ofTask sleep90
                  }

              let! accumOutcome = (Proc.execute accumRuntime multiStep).WaitAsync(TimeSpan.FromSeconds 3.0)

              match accumOutcome with
              | Error (FailureKind.TimedOut (_, reported)) ->
                  Expect.equal reported accumBudget "Expected cumulative step execution to hit StepTimeout"
              | other -> failtest $"Expected cumulative multi-step proc to fail with FailureKind.TimedOut, got {other}"

              // (b) Cmd.timeout (10s) > StepTimeout (150ms): tighter StepTimeout must win
              let capBudget = TimeSpan.FromMilliseconds 150.0

              let capRuntime = { StepRuntime.createDefault () with StepTimeout = ValueSome capBudget }

              let pidTcs = TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously)

              let longCmdTimeout =
                  probeCmd "sleep-with-child" [ "30000" ]
                  |> Cmd.timeout (TimeSpan.FromSeconds 10.0)
                  |> Cmd.tapLines (fun s line ->
                      if s = StdStream.Out then
                          let mutable p = 0

                          if Int32.TryParse (line.Trim (), NumberStyles.Integer, CultureInfo.InvariantCulture, &p) then
                              pidTcs.TrySetResult (p) |> ignore)

              try
                  let sw = Stopwatch.StartNew ()

                  let! capOutcome = (Proc.execute capRuntime (Proc.run longCmdTimeout)).WaitAsync(TimeSpan.FromSeconds 2.0)

                  sw.Stop ()

                  match capOutcome with
                  | Error (FailureKind.TimedOut (_, reported)) ->
                      Expect.equal reported capBudget "Expected tighter StepTimeout budget to win over larger Cmd.timeout"

                      Expect.isLessThan sw.Elapsed (TimeSpan.FromSeconds 2.0) "Expected command stopped near StepTimeout, not 10s Cmd.timeout"
                  | other -> failtest $"Expected FailureKind.TimedOut capped by StepTimeout, got {other}"
              finally
                  if pidTcs.Task.IsCompletedSuccessfully then
                      try
                          let p = Process.GetProcessById (pidTcs.Task.Result)

                          try
                              if not p.HasExited then
                                  p.Kill (true)
                          finally
                              p.Dispose ()
                      with _ ->
                          ()

              // (c) Proc.context.CancellationToken cancels when StepTimeout expires
              let ctxBudget = TimeSpan.FromMilliseconds 120.0

              let ctxRuntime = { StepRuntime.createDefault () with StepTimeout = ValueSome ctxBudget }

              let waitViaContextTokenOnly =
                  proc {
                      let! ctx = Proc.context

                      do!
                          Proc.ofTask (fun _ignoredStepToken ->
                              Async.StartAsTask (async { do! Async.Sleep 30000 }, cancellationToken = ctx.CancellationToken))
                  }

              let! ctxOutcome = (Proc.execute ctxRuntime waitViaContextTokenOnly).WaitAsync(TimeSpan.FromSeconds 2.0)

              match ctxOutcome with
              | Error (FailureKind.TimedOut (_, reported)) ->
                  Expect.equal reported ctxBudget "Expected Proc.context.CancellationToken to cancel on StepTimeout"
              | other -> failtest $"Expected FailureKind.TimedOut via Proc.context.CancellationToken, got {other}"
          }

          testTask "RedirectedBatchRunner terminates surviving grandchild holding pipes even after direct child has already exited" {
              let pidTcs = TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously)

              let stepBudget = TimeSpan.FromMilliseconds 220.0

              let runtime = { StepRuntime.createDefault () with StepTimeout = ValueSome stepBudget }

              // ChildProbe sleeps only 40ms and exits, while its grandchild holds stdout open for 120s
              let shortParentCmd =
                  probeCmd "sleep-with-child" [ "40" ]
                  |> Cmd.tapLines (fun stream line ->
                      if stream = StdStream.Out then
                          let mutable parsedPid = 0

                          if Int32.TryParse (line.Trim (), NumberStyles.Integer, CultureInfo.InvariantCulture, &parsedPid) then
                              pidTcs.TrySetResult (parsedPid) |> ignore)

              let mutable grandchildPidOpt: int voption = ValueNone

              try
                  let! outcome = (Proc.execute runtime (Proc.run shortParentCmd)).WaitAsync(TimeSpan.FromSeconds 5.0)

                  let! grandchildPid = pidTcs.Task.WaitAsync (TimeSpan.FromSeconds 2.0)
                  grandchildPidOpt <- ValueSome grandchildPid

                  match outcome with
                  | Error (FailureKind.TimedOut (_, reported)) ->
                      Expect.equal reported stepBudget "Expected StepTimeout after parent exited while grandchild held stdout"
                  | other -> failtest $"Expected FailureKind.TimedOut, got {other}"

                  // Windows Process.Kill(true) walks InheritedFromUniqueProcessId via child.SafeHandle after parent exit;
                  // on POSIX, Redirected mode owns no process group and an exited parent's child reparents to init/subreaper.
                  if OperatingSystem.IsWindows () then
                      let mutable grandchildDead = false
                      let pollSw = Stopwatch.StartNew ()

                      while not grandchildDead
                            && pollSw.Elapsed < TimeSpan.FromSeconds 3.0 do
                          let exitedNow =
                              try
                                  let proc = Process.GetProcessById (grandchildPid)

                                  try
                                      proc.HasExited
                                  finally
                                      proc.Dispose ()
                              with :? ArgumentException ->
                                  true

                          if exitedNow then
                              grandchildDead <- true
                          else
                              do! Task.Delay (20)

                      Expect.isTrue grandchildDead $"Expected surviving grandchild PID {grandchildPid} terminated after exited parent timed out"
              finally
                  match grandchildPidOpt with
                  | ValueSome pid ->
                      try
                          let p = Process.GetProcessById (pid)

                          try
                              if not p.HasExited then
                                  p.Kill (true)
                          finally
                              p.Dispose ()
                      with _ ->
                          ()
                  | ValueNone ->
                      if pidTcs.Task.IsCompletedSuccessfully then
                          try
                              let p = Process.GetProcessById (pidTcs.Task.Result)

                              try
                                  if not p.HasExited then
                                      p.Kill (true)
                              finally
                                  p.Dispose ()
                          with _ ->
                              ()
          } ]

[<Sealed>]
type private TrackingDisposable(onDispose: unit -> unit) =
    interface IDisposable with
        member _.Dispose() =
            onDispose ()

let monadAndStaticInspectionTests =
    testList
        "monad-and-static-commands"
        [ test "Proc.staticCommands extracts leading Cmds before monadic Bind or FromTask without executing any process" {
              let mutable sideEffectCount = 0

              let staticOnly =
                  proc {
                      try
                          cmd $"__never_run_1__ --flag a"

                          if true then
                              cmd $"__never_run_2__ --flag b"
                      finally
                          sideEffectCount <- sideEffectCount + 1
                  }

              let cmds1, truncated1 = Proc.staticCommands staticOnly
              Expect.isFalse truncated1 "Expected non-bound proc sequence not to be truncated"
              Expect.equal sideEffectCount 0 "Expected finally compensation never invoked during staticCommands"

              Expect.equal (cmds1 |> List.map _.Executable) [ "__never_run_1__"; "__never_run_2__" ] "Expected both leading executables"

              let withBind =
                  proc {
                      cmd $"__never_run_lead_1__"
                      cmd $"__never_run_lead_2__"

                      let! version = cmd $"__never_run_capture__" |> Proc.text

                      sideEffectCount <- sideEffectCount + 1
                      cmd $"__never_run_dynamic__ {version}"
                  }

              let cmds2, truncated2 = Proc.staticCommands withBind
              Expect.isTrue truncated2 "Expected monadic Bind continuation to mark staticCommands truncated = true"
              Expect.equal sideEffectCount 0 "Expected Bind continuation never invoked during staticCommands"

              Expect.equal
                  (cmds2 |> List.map _.Executable)
                  [ "__never_run_lead_1__"; "__never_run_lead_2__"; "__never_run_capture__" ]
                  "Expected all static commands up to the first monadic Bind extracted"

              let withTask =
                  proc {
                      cmd $"__never_run_before_task__"

                      let! n =
                          Proc.ofTask (fun _ ->
                              sideEffectCount <- sideEffectCount + 1
                              Task.FromResult 99)

                      cmd $"__never_run_after_task__ {n}"
                  }

              let cmds3, truncated3 = Proc.staticCommands withTask
              Expect.isTrue truncated3 "Expected FromTask to mark staticCommands truncated = true"
              Expect.equal sideEffectCount 0 "Expected FromTask never invoked during staticCommands"

              Expect.equal (cmds3 |> List.map _.Executable) [ "__never_run_before_task__" ] "Expected command before FromTask extracted"
          }

          test "proc CE executes Using, TryFinally, For, While, context, annotations, ofTask, ofAsync, and fail cleanly" {
              let annotations = ResizeArray<Annotation>()
              let writtenLines = ResizeArray<string>()
              let mutable disposedCount = 0
              let mutable finallyCount = 0
              let secret = "ctx-secret-55"
              let redactor = Redactor ()
              redactor.Register (secret)

              let runtime =
                  { StepRuntime.createDefault () with
                      WorkDir = Path.GetTempPath ()
                      InheritedEnv = Map.ofList [ "STAGE_ENV_K", Some "stage-v" ]
                      WriteLine = fun line -> writtenLines.Add (line)
                      Annotate = fun ann -> annotations.Add (ann)
                      Redactor = redactor }

              let workflow =
                  proc {
                      use _resource = new TrackingDisposable (fun () -> disposedCount <- disposedCount + 1)

                      try
                          let! ctx = Proc.context
                          ctx.WriteLine $"hello {secret}"
                          Expect.equal (ctx.Env["STAGE_ENV_K"]) "stage-v" "Expected stage env in ProcContext.Env"

                          do! Proc.notice $"notice-{secret}"
                          do! Proc.warn "heads up"
                          do! Proc.error "bad thing"

                          do! Proc.annotate { Annotation.warning "custom" with File = ValueSome "Foo.fs"; Line = ValueSome 12 }

                          let sum = ref 0

                          for x in [ 1; 2; 3 ] do
                              do!
                                  Proc.ofTask (fun _ ->
                                      sum.Value <- sum.Value + x
                                      Task.FromResult ())

                          let count = ref 0

                          while count.Value < 2 do
                              do! Proc.ofAsync (async { count.Value <- count.Value + 1 })

                          return sum.Value * 10 + count.Value
                      finally
                          finallyCount <- finallyCount + 1
                  }

              let res = runSync runtime workflow
              Expect.equal res (Ok 62) "Expected workflow result 62"
              Expect.equal disposedCount 1 "Expected Using resource disposed exactly once"
              Expect.equal finallyCount 1 "Expected TryFinally compensation run once"

              Expect.equal (List.ofSeq writtenLines) [ "hello ***" ] "Expected ProcContext.WriteLine masked via Redactor"

              Expect.equal annotations.Count 4 "Expected 4 annotations emitted"
              Expect.equal annotations[0].Severity AnnotationSeverity.Notice "Expected Notice"
              Expect.equal annotations[0].Message "notice-***" "Expected annotation message masked via Redactor"
              Expect.equal annotations[1].Severity AnnotationSeverity.Warning "Expected Warning"
              Expect.equal annotations[2].Severity AnnotationSeverity.Error "Expected Error"
              Expect.equal annotations[3].File (ValueSome "Foo.fs") "Expected File preserved"
              Expect.equal annotations[3].Line (ValueSome 12) "Expected Line preserved"

              // Verify Using + TryFinally run even when Proc.fail short-circuits
              let mutable failDisposed = false
              let mutable failFinally = false

              let failingWorkflow: Proc<int> =
                  proc {
                      use _d = new TrackingDisposable (fun () -> failDisposed <- true)

                      try
                          return! Proc.fail $"boom-{secret}"
                      finally
                          failFinally <- true
                  }

              let failRes = runSync runtime failingWorkflow

              Expect.equal failRes (Error (FailureKind.Reported "boom-***")) "Expected Proc.fail to report masked reason"

              Expect.isTrue failDisposed "Expected Using disposed on Proc.fail"
              Expect.isTrue failFinally "Expected TryFinally run on Proc.fail"
          } ]

let tests =
    testList "proc" [ captureAndFailureTests; isolationStdinAndStreamingTests; cancellationAndTimeoutTests; monadAndStaticInspectionTests ]
