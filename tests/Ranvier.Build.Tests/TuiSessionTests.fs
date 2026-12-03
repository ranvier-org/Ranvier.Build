module Ranvier.Build.Tests.TuiSessionTests

open System
open System.Collections.Generic
open System.Diagnostics
open System.IO
open System.Text
open System.Threading
open System.Threading.Tasks
open Expecto
open Ranvier
open Ranvier.Build
open Ranvier.Build.Tui
open Ranvier.Build.Wire
open Ranvier.Terminal

let private withTempDir (prefix: string) (action: string -> unit) : unit =
    let dir = Path.Combine (Path.GetTempPath (), $"rb-tui-sess-{prefix}-{Guid.NewGuid ():N}")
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

let private frameLine (frame: Frame) (y: int) : string =
    let sb = StringBuilder (frame.Width)

    for x = 0 to frame.Width - 1 do
        let cell = frame.Cells[y * frame.Width + x]

        if cell.Width > 0uy then
            sb.Append (cell.Glyph) |> ignore

    sb.ToString ()

let private frameText (frame: Frame) : string =
    let lines = Array.init frame.Height (fun y -> (frameLine frame y).TrimEnd())
    String.Join ("\n", lines)

let private tryFindSubstringCoords (frame: Frame) (needle: string) : struct (int * int) option =
    let mutable found = None
    let mutable y = 0

    while y < frame.Height && found.IsNone do
        let sb = StringBuilder (frame.Width)
        let colMap = ResizeArray<int>(frame.Width)

        for x = 0 to frame.Width - 1 do
            let cell = frame.Cells[y * frame.Width + x]

            if cell.Width > 0uy then
                for _ = 0 to cell.Glyph.Length - 1 do
                    colMap.Add (x)

                sb.Append (cell.Glyph) |> ignore

        let rowStr = sb.ToString ()
        let idx = rowStr.IndexOf (needle, StringComparison.Ordinal)

        if idx >= 0 && idx < colMap.Count then
            found <- Some (struct (colMap[idx], y))

        y <- y + 1

    found

let private keyPress (k: Key) (scalar: int) (mods: Modifiers) : InputEvent =
    InputEvent.Key { Key = k; Scalar = scalar; Modifiers = mods; Released = false; Paste = false }

let private charKey (ch: char) : InputEvent =
    keyPress Key.Character (int ch) Modifiers.None

let private ctrlChar (ch: char) : InputEvent =
    keyPress Key.Character (int (Char.ToLowerInvariant ch)) Modifiers.Control

let private altChar (ch: char) : InputEvent =
    keyPress Key.Character (int ch) Modifiers.Alt

let private clickAt (x: int) (y: int) : InputEvent list =
    [ InputEvent.Mouse { X = x; Y = y; Button = 0; Action = MouseAction.Press; Delta = 0; Modifiers = Modifiers.None }
      InputEvent.Mouse { X = x; Y = y; Button = 0; Action = MouseAction.Release; Delta = 0; Modifiers = Modifiers.None } ]

let private waitUntil (timeoutMs: int) (step: unit -> unit) (predicate: unit -> bool) (description: string) : unit =
    let sw = Stopwatch.StartNew ()
    step ()

    while not (predicate ())
          && sw.ElapsedMilliseconds < int64 timeoutMs do
        Thread.Sleep (10)
        step ()

    if not (predicate ()) then
        failtest $"Timed out after {timeoutMs}ms waiting for: {description}"

let private syntaxAndBridgeTests =
    testList
        "syntax-and-bridge"
        [ test "tui and tuiWith mount Action subcommand in schema, omit 'tui' from TuiSession tree, and route AI invocations into headless TuiSession" {
              withTempDir "syntax" (fun tmp ->
                  let sockPath = Path.Combine (tmp, "live.sock")
                  let probeDll = ChildProbePath.resolve ()

                  let makeApp () =
                      cli {
                          cliName "demo"
                          workdir tmp

                          tuiWith (fun o ->
                              { o with
                                  SocketPathOverride = Some sockPath
                                  EntryFingerprintOverride = Some "fp-demo-v1"
                                  ShellOverride = Some ("dotnet", [ probeDll; "--interactive-echo" ]) })

                          command "ok" {
                              description "Run quick check"

                              stage "verify" {
                                  proc {
                                      let! ctx = Proc.context
                                      ctx.WriteLine ("hello-from-tui-host")
                                  }
                              }
                          }

                          command "echo-action" {
                              description "Direct action output"

                              fun (ctx: CommandContext) ->
                                  ctx.Out.WriteLine ("action-from-tui-host")
                                  0
                          }
                      }

                  let plainTuiApp =
                      cli {
                          cliName "plain-demo"
                          tui
                          command "build" { return 0 }
                      }

                  let plainSchema = plainTuiApp.BuildSchema ()
                  let plainTuiCmd =
                      plainSchema.Command.Subcommands
                      |> List.tryFind (fun c -> c.Name = "tui")
                  Expect.isSome plainTuiCmd "Expected 'tui' directive to mount 'tui' subcommand in schema"
                  Expect.equal plainTuiCmd.Value.Kind CommandKind.Action "Expected 'tui' subcommand Kind = Action"

                  let app = makeApp ()
                  let opts =
                      { TuiOptions.Default with
                          SocketPathOverride = Some sockPath
                          EntryFingerprintOverride = Some "fp-demo-v1"
                          ShellOverride = Some ("dotnet", [ probeDll; "--interactive-echo" ]) }

                  use session = TuiSession.CreateHeadless (app, options = opts, initialWidth = 124, initialHeight = 35)
                  let frame = Frame.create 124 35
                  session.RenderFrame (frame) |> ignore

                  Expect.equal session.SelectedCommandKey.Peek (Some "ok") "Expected 'ok' selected and 'tui' excluded"
                  let initialText = frameText frame
                  Expect.stringContains initialText "1 Configure" "Expected top bar to render 1 Configure tab"
                  Expect.stringContains initialText "2 Explain" "Expected top bar to render 2 Explain tab"
                  Expect.stringContains initialText "3 Output" "Expected top bar to render 3 Output tab"
                  Expect.stringContains initialText "4 Terminal" "Expected top bar to render 4 Terminal tab"
                  Expect.stringContains initialText "COMMANDS" "Expected COMMANDS sidebar on wide initial render"
                  Expect.stringContains initialText "ok" "Expected 'ok' command in tree"
                  Expect.isFalse (initialText.Contains ("  tui", StringComparison.Ordinal)) "Expected 'tui' omitted from command tree"

                  // 1. StageCommand under CLAUDECODE=1 preserves AI RunReportDoc JSON stdout while TUI 3 Output shows live stage log
                  use aiOut = new StringWriter (NewLine = "\n")
                  use aiErr = new StringWriter (NewLine = "\n")
                  let res = app.Invoke ([ "ok" ], output = aiOut, error = aiErr, envReader = mapEnv [ "CLAUDECODE", "1" ])

                  Expect.equal res.ExitCode 0 $"Expected bridged AI run exit 0, stderr: {aiErr}"
                  match RunReportDoc.codec.Decode (aiOut.ToString().Trim()) with
                  | Error err -> failtest $"Expected valid AI RunReportDoc JSON stdout, got error {err.Message} on: {aiOut}"
                  | Ok report ->
                      Expect.equal report.ExitCode 0 "Expected report ExitCode = 0"
                      Expect.equal report.Stages.Length 1 "Expected 1 stage in AI RunReportDoc"
                      Expect.equal report.Stages[0].Name "verify" "Expected 'verify' stage in AI RunReportDoc"

                  session.Dispatch (altChar '3') |> ignore
                  session.RenderFrame (frame) |> ignore
                  let afterAiText = frameText frame
                  Expect.equal session.TotalRunCount 1 "Expected bridged AI run recorded in TuiSession"
                  Expect.stringContains afterAiText "RUNS (1)" "Expected RUNS (1) panel after bridged AI execution"
                  Expect.stringContains afterAiText "[AI]" "Expected [AI] badge in RUNS panel"
                  Expect.stringContains afterAiText "hello-from-tui-host" "Expected live stage output visible in TUI 3 Output pane"

                  // 2. ActionCommand under CLAUDECODE=1 forwards exact action stdout back to AI caller
                  use actOut = new StringWriter (NewLine = "\n")
                  let actRes = app.Invoke ([ "echo-action" ], output = actOut, envReader = mapEnv [ "CLAUDECODE", "1" ])
                  Expect.equal actRes.ExitCode 0 "Expected bridged AI action exit 0"
                  Expect.equal (actOut.ToString().Trim()) "action-from-tui-host" "Expected exact action stdout returned to AI caller"

                  // 3. Modified script fingerprint falls back to TelemetryOnly and renders [AI*] in RUNS
                  let updatedScriptApp =
                      cli {
                          cliName "demo"
                          workdir tmp

                          tuiWith (fun o -> { o with SocketPathOverride = Some sockPath; EntryFingerprintOverride = Some "fp-demo-v2-edited" })

                          command "ok" { stage "fresh-stage" { proc { return () } } }
                      }

                  use telOut = new StringWriter (NewLine = "\n")
                  let telRes = updatedScriptApp.Invoke ([ "ok" ], output = telOut, envReader = mapEnv [ "CLAUDECODE", "1" ])
                  Expect.equal telRes.ExitCode 0 "Expected TelemetryOnly AI invocation to succeed locally"
                  session.RenderFrame (frame) |> ignore
                  Expect.stringContains (frameText frame) "[AI*]" "Expected [AI*] badge for TelemetryOnly run in RUNS"

                  // 4. Tab 2 Explain renders resolved stage plan
                  session.Dispatch (altChar '2') |> ignore
                  session.RenderFrame (frame) |> ignore
                  Expect.equal session.ActiveTab.Peek TuiTab.ExplainTab "Expected ExplainTab on Alt+2"
                  Expect.stringContains (frameText frame) "verify" "Expected 'verify' stage rendered in 2 Explain tab")
          } ]

let private dynamicRunsTests =
    testList
        "dynamic-runs"
        [ test
              "RUNS panel hides when empty, renders spinner/check/cross/[AI] rows, keeps active runs on Clear, and closes when last settled run clears" {
              withTempDir "runs" (fun tmp ->
                  let sockPath = Path.Combine (tmp, "runs.sock")
                  use slowEntered = new ManualResetEventSlim (false)
                  use releaseSlow = new ManualResetEventSlim (false)

                  let opts = { TuiOptions.Default with SocketPathOverride = Some sockPath; EntryFingerprintOverride = Some "fp-runs" }

                  let app =
                      cli {
                          cliName "demo"
                          workdir tmp
                          tuiWith (fun _ -> opts)

                          command "slow" {
                              stage "hold" {
                                  proc {
                                      slowEntered.Set ()

                                      if not (releaseSlow.Wait (TimeSpan.FromSeconds 10.0)) then
                                          return! Proc.fail "Timed out waiting on releaseSlow"
                                  }
                              }
                          }

                          command "fast" { stage "quick" { proc { return () } } }

                          command "fail" { stage "boom" { proc { return! Proc.fail "intentional failure" } } }
                      }

                  use session = TuiSession.CreateHeadless (app, options = opts, initialWidth = 124, initialHeight = 35)
                  let frame = Frame.create 124 35
                  session.RenderFrame (frame) |> ignore

                  Expect.equal session.TotalRunCount 0 "Expected 0 initial runs"
                  Expect.isFalse ((frameText frame).Contains("RUNS (", StringComparison.Ordinal)) "Expected RUNS panel hidden when 0 runs exist"

                  // Start slow, fast, fail, plus a bridged [AI] run
                  Expect.isSome (session.StartCommandRun "slow") "Expected slow run to start"
                  Expect.isTrue (slowEntered.Wait (TimeSpan.FromSeconds 5.0)) "Expected slow run to enter stage"
                  Expect.isSome (session.StartCommandRun "fast") "Expected fast run to start"
                  Expect.isSome (session.StartCommandRun "fail") "Expected fail run to start"

                  use aiOut = new StringWriter (NewLine = "\n")
                  let aiRes = app.Invoke ([ "fast" ], output = aiOut, envReader = mapEnv [ "AI_AGENT", "1" ])
                  Expect.equal aiRes.ExitCode 0 "Expected AI fast run to succeed"

                  waitUntil
                      5000
                      (fun () -> session.RenderFrame (frame) |> ignore)
                      (fun () ->
                          session.TotalRunCount = 4
                          && session.ActiveRunCount = 1)
                      "fast, fail, and AI runs settled while slow remains active"

                  session.RenderFrame (frame) |> ignore
                  let activeFrameText = frameText frame
                  Expect.stringContains activeFrameText "RUNS (4)" "Expected RUNS (4) header"
                  Expect.stringContains activeFrameText "[AI]" "Expected [AI] prefix on bridged run"
                  Expect.stringContains activeFrameText "✓" "Expected ✓ glyph on succeeded run"
                  Expect.stringContains activeFrameText "✗" "Expected ✗ glyph on failed run"

                  let spinners = [| "⠋"; "⠙"; "⠹"; "⠸"; "⠼"; "⠴"; "⠦"; "⠧"; "⠇"; "⠏" |]
                  Expect.isTrue
                      (spinners
                       |> Array.exists (fun s -> activeFrameText.Contains (s, StringComparison.Ordinal)))
                      "Expected Braille spinner glyph for active slow run"

                  // Clear while slow is still running -> removes 3 settled runs, keeps 1 active run
                  session.ClearCompletedRuns ()
                  session.RenderFrame (frame) |> ignore
                  Expect.equal session.TotalRunCount 1 "Expected 1 active run retained after ClearCompletedRuns"
                  Expect.equal session.ActiveRunCount 1 "Expected ActiveRunCount = 1"
                  Expect.stringContains (frameText frame) "RUNS (1)" "Expected RUNS (1) while active run remains"

                  // Let slow run finish, then click [Clear] in the rendered UI
                  releaseSlow.Set ()

                  waitUntil
                      5000
                      (fun () -> session.RenderFrame (frame) |> ignore)
                      (fun () ->
                          session.ActiveRunCount = 0
                          && session.TotalRunCount = 1)
                      "slow run completion"

                  session.RenderFrame (frame) |> ignore

                  match tryFindSubstringCoords frame "[Clear]" with
                  | Some (struct (cx, cy)) ->
                      for ev in clickAt (cx + 1) cy do
                          session.Dispatch (ev) |> ignore
                  | None -> failtest $"Expected clickable [Clear] in RUNS header:\n{frameText frame}"

                  session.RenderFrame (frame) |> ignore
                  Expect.equal session.TotalRunCount 0 "Expected TotalRunCount = 0 after clicking [Clear]"
                  Expect.isFalse
                      ((frameText frame).Contains("RUNS (", StringComparison.Ordinal))
                      "Expected RUNS panel closed completely when 0 runs remain")
          } ]

let private terminalTabTests =
    testList
        "terminal-tab"
        [ test
              "4 Terminal starts shell lazily in EffectiveWorkDir, hides COMMANDS, spans full width when RUNS empty, isolates Esc/'1'/text, and releases focus on Ctrl+Tab" {
              withTempDir "pty" (fun tmp ->
                  let probeDll = ChildProbePath.resolve ()

                  let opts =
                      { TuiOptions.Default with
                          BridgePolicy = TuiBridgePolicy.Disabled
                          ShellOverride = Some ("dotnet", [ probeDll; "--interactive-echo" ]) }

                  let app =
                      cli {
                          cliName "demo"
                          workdir tmp
                          tuiWith (fun _ -> opts)

                          command "quick" { stage "ok" { proc { return () } } }
                      }

                  use session = TuiSession.CreateHeadless (app, options = opts, initialWidth = 124, initialHeight = 35)
                  let frame = Frame.create 124 35
                  session.RenderFrame (frame) |> ignore
                  Expect.equal session.ActiveTab.Peek TuiTab.ConfigureTab "Expected ConfigureTab initially"

                  // Switch to 4 Terminal
                  session.Dispatch (altChar '4') |> ignore
                  session.RenderFrame (frame) |> ignore
                  Expect.equal session.ActiveTab.Peek TuiTab.TerminalTab "Expected TerminalTab after Alt+4"

                  waitUntil
                      8000
                      (fun () -> session.RenderFrame (frame) |> ignore)
                      (fun () -> (frameText frame).Contains("probe-ready:", StringComparison.Ordinal))
                      "ChildProbe --interactive-echo ready banner"

                  let readyText = frameText frame
                  Expect.isFalse (readyText.Contains ("COMMANDS", StringComparison.Ordinal)) "COMMANDS panel must be hidden on 4 Terminal"
                  Expect.isFalse (readyText.Contains ("RUNS (", StringComparison.Ordinal)) "RUNS panel must be absent when TotalRunCount = 0"
                  let leafName = Path.GetFileName (Path.TrimEndingDirectorySeparator (Path.GetFullPath tmp))
                  Expect.stringContains readyText leafName "Expected shell started in EffectiveWorkDir"

                  // Verify full-width expansion when TotalRunCount = 0: border or content starts at left edge (col 0..2) and reaches right edge
                  let hasFullWidthRow =
                      [ 1 .. frame.Height - 3 ]
                      |> List.exists (fun y ->
                          let line = frameLine frame y
                          line.Length >= 120
                          && line[0] <> ' '
                          && line[frame.Width - 1] <> ' ')
                  Expect.isTrue hasFullWidthRow "Expected terminal pane to span full 124-column width when RUNS is empty"

                  // Send '1', Escape, 'h', 'i', Enter while TerminalTab shell has focus
                  session.Dispatch (charKey '1') |> ignore
                  session.Dispatch (keyPress Key.Escape 0 Modifiers.None)
                  |> ignore
                  session.Dispatch (charKey 'h') |> ignore
                  session.Dispatch (charKey 'i') |> ignore
                  session.Dispatch (keyPress Key.Enter 0 Modifiers.None)
                  |> ignore

                  Expect.equal session.ActiveTab.Peek TuiTab.TerminalTab "Typing '1' inside focused 4 Terminal must NOT switch tabs"
                  Expect.isFalse session.ShouldExit "Pressing Escape inside focused 4 Terminal must NOT exit TUI"

                  try
                      waitUntil
                          5000
                          (fun () -> session.RenderFrame (frame) |> ignore)
                          (fun () -> (frameText frame).Contains("probe>1<ESC>hi", StringComparison.Ordinal))
                          "ChildProbe echoed 'probe>1<ESC>hi'"
                  with _ ->
                      Console.Error.WriteLine (frameText frame)
                      reraise ()

                  // Start a run while on TerminalTab -> RUNS appears on left, COMMANDS stays hidden
                  Expect.isSome (session.StartCommandRun "quick") "Expected quick run to start"
                  waitUntil
                      5000
                      (fun () -> session.RenderFrame (frame) |> ignore)
                      (fun () ->
                          session.TotalRunCount = 1
                          && session.ActiveRunCount = 0)
                      "quick run settled"
                  session.RenderFrame (frame) |> ignore
                  let withRunsText = frameText frame
                  Expect.stringContains withRunsText "RUNS (1)" "Expected RUNS (1) sidebar on 4 Terminal when runs exist"
                  Expect.isFalse (withRunsText.Contains ("COMMANDS", StringComparison.Ordinal)) "COMMANDS must remain hidden on 4 Terminal"

                  // Release focus with Ctrl+Tab, then Alt+1 switches back to ConfigureTab
                  session.Dispatch (keyPress Key.Tab 0 Modifiers.Control)
                  |> ignore
                  session.RenderFrame (frame) |> ignore
                  session.Dispatch (altChar '1') |> ignore
                  session.RenderFrame (frame) |> ignore
                  Expect.equal
                      session.ActiveTab.Peek
                      TuiTab.ConfigureTab
                      "Expected Alt+1 to switch to ConfigureTab after Ctrl+Tab released shell focus")
          } ]

let private vimSafeEscAndQuitTests =
    testList
        "vim-safe-esc-and-quit"
        [ test
              "Esc never sets ShouldExit across popups, text inputs, compact drawers, and root; Ctrl+Q confirms when active and quits immediately when idle" {
              withTempDir "esc" (fun tmp ->
                  use slowStarted = new ManualResetEventSlim (false)
                  use slowCancelled = new ManualResetEventSlim (false)

                  let modeOpt =
                      Opt.choices "--mode" [ "fast", "Fast mode"; "thorough", "Thorough mode" ]
                      |> Opt.def "fast"
                  let noteOpt = Opt.string "--note" |> Opt.def "initial"

                  let opts = { TuiOptions.Default with BridgePolicy = TuiBridgePolicy.Disabled }

                  let app =
                      cli {
                          cliName "demo"
                          workdir tmp
                          tuiWith (fun _ -> opts)

                          command "work" {
                              stage "hold" {
                                  let! _ = modeOpt
                                  and! _ = noteOpt

                                  proc {
                                      let! ctx = Proc.context
                                      use _reg = ctx.CancellationToken.Register (fun () -> slowCancelled.Set ())
                                      slowStarted.Set ()
                                      ctx.CancellationToken.WaitHandle.WaitOne (TimeSpan.FromSeconds 30.0)
                                      |> ignore
                                      ctx.CancellationToken.ThrowIfCancellationRequested ()
                                  }
                              }
                          }
                      }

                  use session = TuiSession.CreateHeadless (app, options = opts, initialWidth = 124, initialHeight = 35)
                  let wideFrame = Frame.create 124 35
                  session.RenderFrame (wideFrame) |> ignore

                  // 1. Open theme popup via Ctrl+T -> Esc closes popup, ShouldExit = false
                  session.Dispatch (ctrlChar 't') |> ignore
                  session.RenderFrame (wideFrame) |> ignore
                  session.Dispatch (keyPress Key.Escape 0 Modifiers.None)
                  |> ignore
                  session.RenderFrame (wideFrame) |> ignore
                  Expect.isFalse session.ShouldExit "Esc after opening theme popup must not exit"

                  // 2. Open choice dropdown (--mode) via click -> Esc closes dropdown, ShouldExit = false
                  match tryFindSubstringCoords wideFrame "fast" with
                  | Some (struct (mx, my)) ->
                      for ev in clickAt mx my do
                          session.Dispatch (ev) |> ignore
                      session.RenderFrame (wideFrame) |> ignore
                      session.Dispatch (keyPress Key.Escape 0 Modifiers.None)
                      |> ignore
                      session.RenderFrame (wideFrame) |> ignore
                      Expect.isFalse session.ShouldExit "Esc on open choice dropdown must not exit"
                  | None -> failtest $"Expected 'fast' choice control in Configure view:\n{frameText wideFrame}"

                  // 3. Focus text box (--note) via click -> type -> Esc unfocuses text box, ShouldExit = false
                  match tryFindSubstringCoords wideFrame "initial" with
                  | Some (struct (nx, ny)) ->
                      for ev in clickAt nx ny do
                          session.Dispatch (ev) |> ignore
                      session.Dispatch (charKey '!') |> ignore
                      session.RenderFrame (wideFrame) |> ignore
                      session.Dispatch (keyPress Key.Escape 0 Modifiers.None)
                      |> ignore
                      session.RenderFrame (wideFrame) |> ignore
                      Expect.isFalse session.ShouldExit "Esc in focused text input must not exit"
                  | None -> failtest $"Expected 'initial' text input in Configure view:\n{frameText wideFrame}"

                  // 4. Compact mode drawer open -> Esc collapses drawer, ShouldExit = false
                  let compactFrame = Frame.create 82 24
                  session.Dispatch (InputEvent.Resize (struct (82, 24)))
                  |> ignore
                  session.RenderFrame (compactFrame) |> ignore

                  match tryFindSubstringCoords compactFrame "▸ Cmd:" with
                  | Some (struct (dx, dy)) ->
                      for ev in clickAt (dx + 1) dy do
                          session.Dispatch (ev) |> ignore
                      session.RenderFrame (compactFrame) |> ignore
                      Expect.stringContains (frameText compactFrame) "▾ Cmd:" "Expected compact Cmd drawer expanded"
                      session.Dispatch (keyPress Key.Escape 0 Modifiers.None)
                      |> ignore
                      session.RenderFrame (compactFrame) |> ignore
                      Expect.stringContains (frameText compactFrame) "▸ Cmd:" "Expected Esc to collapse compact Cmd drawer"
                      Expect.isFalse session.ShouldExit "Esc collapsing compact drawer must not exit"
                  | None -> failtest $"Expected '▸ Cmd:' drawer header in compact frame:\n{frameText compactFrame}"

                  // 5. Idle root Esc -> ShouldExit = false
                  session.Dispatch (InputEvent.Resize (struct (124, 35)))
                  |> ignore
                  session.RenderFrame (wideFrame) |> ignore
                  session.Dispatch (keyPress Key.Escape 0 Modifiers.None)
                  |> ignore
                  Expect.isFalse session.ShouldExit "Esc at idle root must never set ShouldExit = true"

                  // 6. Active run + Ctrl+Q -> ConfirmQuitVisible = true, Esc dismisses, Ctrl+Q + Enter cancels & exits
                  Expect.isSome (session.StartCommandRun "work") "Expected slow work run to start"
                  Expect.isTrue (slowStarted.Wait (TimeSpan.FromSeconds 5.0)) "Expected work stage started"
                  session.RenderFrame (wideFrame) |> ignore
                  Expect.equal session.ActiveRunCount 1 "Expected ActiveRunCount = 1"

                  session.Dispatch (ctrlChar 'q') |> ignore
                  session.RenderFrame (wideFrame) |> ignore
                  Expect.isTrue session.ConfirmQuitVisible "Ctrl+Q with active run must open ConfirmQuitVisible"
                  Expect.isFalse session.ShouldExit "ConfirmQuitVisible must not exit before confirmation"

                  session.Dispatch (keyPress Key.Escape 0 Modifiers.None)
                  |> ignore
                  session.RenderFrame (wideFrame) |> ignore
                  Expect.isFalse session.ConfirmQuitVisible "Esc must dismiss ConfirmQuitVisible"
                  Expect.isFalse session.ShouldExit "Dismissing ConfirmQuitVisible must keep ShouldExit = false"
                  Expect.equal session.ActiveRunCount 1 "Active run must continue after dismissing ConfirmQuitVisible"

                  session.Dispatch (ctrlChar 'q') |> ignore
                  session.RenderFrame (wideFrame) |> ignore
                  Expect.isTrue session.ConfirmQuitVisible "Second Ctrl+Q must reopen ConfirmQuitVisible"
                  session.Dispatch (keyPress Key.Enter 0 Modifiers.None)
                  |> ignore
                  Expect.isTrue session.ShouldExit "Confirming quit with Enter must set ShouldExit = true"
                  Expect.isTrue (slowCancelled.Wait (TimeSpan.FromSeconds 5.0)) "Confirming quit must cancel active runs"

                  // 7. Idle session Ctrl+Q -> exits immediately without confirmation modal
                  use idleSession = TuiSession.CreateHeadless (app, options = opts, initialWidth = 124, initialHeight = 35)
                  idleSession.RenderFrame (wideFrame) |> ignore
                  idleSession.Dispatch (ctrlChar 'q') |> ignore
                  Expect.isFalse idleSession.ConfirmQuitVisible "Idle Ctrl+Q must not show confirmation modal"
                  Expect.isTrue idleSession.ShouldExit "Idle Ctrl+Q must set ShouldExit = true immediately")
          } ]

let private themeAndResponsiveTests =
    testList
        "themes-and-responsive"
        [ test
              "TuiTheme.inherited renders Color.Default backgrounds; Ctrl+T switches to ranvierDark preserving form edits and persisting tui-prefs.json" {
              withTempDir "themes" (fun tmp ->
                  let cachePath = Path.Combine (tmp, ".cache")
                  let verboseOpt =
                      Opt.flag "--verbose"
                      |> Opt.description "Enable verbose diagnostics"
                  let opts = { TuiOptions.Default with BridgePolicy = TuiBridgePolicy.Disabled }

                  let app =
                      cli {
                          cliName "demo"
                          workdir tmp
                          cacheDir cachePath
                          tuiWith (fun _ -> opts)

                          command "check" {
                              description "Run checks"

                              stage "lint" {
                                  let! _ = verboseOpt
                                  proc { return () }
                              }
                          }
                      }

                  let frame = Frame.create 124 35

                  do
                      use session1 = TuiSession.CreateHeadless (app, options = opts, initialWidth = 124, initialHeight = 35)
                      session1.RenderFrame (frame) |> ignore

                      Expect.equal session1.ActiveTheme.Peek.Id "inherited" "Expected DefaultTheme = TuiTheme.inherited"
                      let allDefaultBg =
                          frame.Cells
                          |> Array.forall (fun c -> c.Paint.Background = Color.Default)
                      Expect.isTrue allDefaultBg "Expected TuiTheme.inherited to emit Color.Default backgrounds across Frame"

                      // Toggle --verbose checkbox so form has a modified field
                      match tryFindSubstringCoords frame "[ ]" with
                      | Some (struct (bx, by)) ->
                          for ev in clickAt (bx + 1) by do
                              session1.Dispatch (ev) |> ignore
                      | None -> failtest $"Expected '[ ]' checkbox in Configure view:\n{frameText frame}"

                      session1.RenderFrame (frame) |> ignore
                      Expect.stringContains (frameText frame) "--verbose" "Expected --verbose in synthesized preview"
                      Expect.stringContains (frameText frame) "[modified: 1]" "Expected [modified: 1] badge after toggling --verbose"

                      // Switch theme via Ctrl+T -> Down -> Enter (from Terminal Inherited -> Ranvier Dark)
                      session1.Dispatch (ctrlChar 't') |> ignore
                      session1.RenderFrame (frame) |> ignore
                      session1.Dispatch (keyPress Key.Down 0 Modifiers.None)
                      |> ignore
                      session1.RenderFrame (frame) |> ignore
                      session1.Dispatch (keyPress Key.Enter 0 Modifiers.None)
                      |> ignore
                      session1.RenderFrame (frame) |> ignore

                      Expect.equal session1.ActiveTheme.Peek.Id "ranvier-dark" "Expected ActiveTheme switched to ranvier-dark"

                      let hasDarkCanvasBg =
                          frame.Cells
                          |> Array.exists (fun c -> c.Paint.Background = TuiTheme.ranvierDark.CanvasBg)
                      Expect.isTrue hasDarkCanvasBg "Expected Frame background cells updated to TuiTheme.ranvierDark.CanvasBg"

                      let afterSwitchText = frameText frame
                      Expect.stringContains afterSwitchText "[x]" "Expected checked [x] state preserved across theme switch"
                      Expect.stringContains afterSwitchText "[modified: 1]" "Expected modified form state preserved across theme switch"

                      let prefsFile = Path.Combine (cachePath, "tui-prefs.json")
                      Expect.isTrue (File.Exists prefsFile) $"Expected persisted theme preferences at {prefsFile}"

                      match TuiPrefsDoc.codec.Decode (File.ReadAllText prefsFile) with
                      | Error e -> failtest $"Expected valid tui-prefs.json, got: {e.Message}"
                      | Ok doc -> Expect.equal doc.ThemeId "ranvier-dark" "Expected persisted themeId = ranvier-dark"

                  // New TuiSession on same CliApp reloads ranvier-dark automatically
                  use session2 = TuiSession.CreateHeadless (app, options = opts, initialWidth = 124, initialHeight = 35)
                  Expect.equal session2.ActiveTheme.Peek.Id "ranvier-dark" "Expected new TuiSession to reload saved theme from tui-prefs.json")
          }

          test "Responsive breakpoints render cleanly across 124x35 (wide), 82x24 (compact), and 40x10 (ultra-small)" {
              withTempDir "resp" (fun tmp ->
                  let alphaOpt =
                      Opt.flag "--alpha"
                      |> Opt.description "Alpha unique description text"
                  let betaOpt =
                      Opt.string "--beta"
                      |> Opt.def "val"
                      |> Opt.description "Beta unique description text"
                  let opts = { TuiOptions.Default with BridgePolicy = TuiBridgePolicy.Disabled }

                  let app =
                      cli {
                          cliName "demo"
                          workdir tmp
                          tuiWith (fun _ -> opts)

                          command "build" {
                              description "Build artifacts"

                              stage "compile" {
                                  let! _ = alphaOpt
                                  and! _ = betaOpt
                                  proc { return () }
                              }
                          }
                      }

                  use session = TuiSession.CreateHeadless (app, options = opts, initialWidth = 124, initialHeight = 35)

                  // 1. Wide (124 x 35): inline descriptions visible, COMMANDS sidebar visible
                  let wideFrame = Frame.create 124 35
                  session.RenderFrame (wideFrame) |> ignore
                  let wideText = frameText wideFrame
                  Expect.stringContains wideText "COMMANDS" "Expected COMMANDS sidebar in 124x35 wide layout"
                  Expect.stringContains wideText "Alpha unique description text" "Expected first description visible in wide layout"
                  Expect.stringContains wideText "Beta unique description text" "Expected second description visible in wide layout"

                  // 2. Compact (82 x 24): shows '▸ Cmd:' drawer, '[▴ Sys]' status pill, folds unfocused option descriptions
                  let compactFrame = Frame.create 82 24
                  session.Dispatch (InputEvent.Resize (struct (82, 24)))
                  |> ignore
                  session.RenderFrame (compactFrame) |> ignore
                  let compactText = frameText compactFrame
                  Expect.stringContains compactText "▸ Cmd:" "Expected '▸ Cmd:' drawer header in 82x24 compact layout"
                  Expect.stringContains compactText "[▴ Sys]" "Expected '[▴ Sys]' status pill in 82x24 compact layout"
                  let alphaShown = compactText.Contains ("Alpha unique description text", StringComparison.Ordinal)
                  let betaShown = compactText.Contains ("Beta unique description text", StringComparison.Ordinal)
                  Expect.isFalse (alphaShown && betaShown) "Expected unfocused option descriptions folded in 82x24 compact layout"

                  // 3. Ultra-small (40 x 10): centered notice with dimensions + active run count, zero exceptions
                  let tinyFrame = Frame.create 40 10
                  session.Dispatch (InputEvent.Resize (struct (40, 10)))
                  |> ignore
                  session.RenderFrame (tinyFrame) |> ignore
                  let tinyText = frameText tinyFrame
                  Expect.isNonEmpty (tinyText.Trim ()) "Expected non-blank 40x10 ultra-small frame"
                  Expect.stringContains tinyText "40" "Expected width 40 in ultra-small notice"
                  Expect.stringContains tinyText "10" "Expected height 10 in ultra-small notice")
          } ]

let private fixRound1RegressionTests =
    testList
        "fix-round-1"
        [ test
              "Bridged ExecuteInTui masks Opt.sensitive (--pin/-p), env-backed Opt.sensitive defaults, and Arg.sensitive positional credentials in RUNS and 3 Output while delivering exact secrets" {
              withTempDir "sec-bridge" (fun tmp ->
                  let sockPath = Path.Combine (tmp, "sec.sock")
                  let received = ref ("", None, "", "")

                  let pinOpt =
                      Opt.string "--pin"
                      |> Opt.alias "-p"
                      |> Opt.sensitive

                  let envAuthOpt =
                      Opt.stringOption "--auth-code"
                      |> Opt.defFromEnv "VAULT_AUTH_ENV"
                      |> Opt.sensitive

                  let noteOpt = Opt.string "--note" |> Opt.def "plain"
                  let credArg = Arg.string "cred" |> Arg.sensitive

                  let opts = { TuiOptions.Default with SocketPathOverride = Some sockPath; EntryFingerprintOverride = Some "fp-sec-v1" }

                  let app =
                      cli {
                          cliName "vault"
                          workdir tmp
                          tuiWith (fun _ -> opts)

                          command "deploy" {
                              stage "ship" {
                                  let! pin = pinOpt
                                  and! envAuth = envAuthOpt
                                  and! note = noteOpt
                                  and! cred = credArg

                                  proc { received.Value <- (pin, envAuth, note, cred) }
                              }
                          }
                      }

                  use session = TuiSession.CreateHeadless (app, options = opts, initialWidth = 124, initialHeight = 35)
                  let frame = Frame.create 124 35
                  session.RenderFrame (frame) |> ignore

                  let rawPin = "PIN_SECRET_90210"
                  let rawEnvAuth = "ENV_AUTH_SECRET_7744"
                  let rawCred = "POS_CRED_SECRET_5511"

                  use aiOut = new StringWriter (NewLine = "\n")
                  let res =
                      app.Invoke (
                          [ "deploy"; "-p"; rawPin; "--note"; "tag-" + rawEnvAuth; rawCred ],
                          output = aiOut,
                          envReader = mapEnv [ "CLAUDECODE", "1"; "VAULT_AUTH_ENV", rawEnvAuth ]
                      )

                  Expect.equal res.ExitCode 0 "Expected bridged deploy command to succeed"
                  Expect.equal
                      received.Value
                      (rawPin, Some rawEnvAuth, "tag-" + rawEnvAuth, rawCred)
                      "Expected exact unmasked secrets delivered to stage execution"

                  // Check RUNS sidebar on ConfigureTab
                  session.RenderFrame (frame) |> ignore
                  let configWithRunsText = frameText frame
                  Expect.stringContains configWithRunsText "RUNS (1)" "Expected RUNS (1) visible"
                  Expect.stringContains configWithRunsText "deploy -p ***" "Expected masked -p *** directly visible in RUNS row"
                  Expect.isFalse (configWithRunsText.Contains (rawPin, StringComparison.Ordinal)) "RUNS must not leak --pin/-p Opt.sensitive value"
                  Expect.isFalse
                      (configWithRunsText.Contains (rawEnvAuth, StringComparison.Ordinal))
                      "RUNS must not leak env-backed Opt.sensitive value"
                  Expect.isFalse
                      (configWithRunsText.Contains (rawCred, StringComparison.Ordinal))
                      "RUNS must not leak Arg.sensitive positional value"

                  // Check 3 Output header and body
                  session.Dispatch (altChar '3') |> ignore
                  session.RenderFrame (frame) |> ignore
                  let outputTabText = frameText frame
                  Expect.isFalse (outputTabText.Contains (rawPin, StringComparison.Ordinal)) "3 Output must not leak --pin/-p Opt.sensitive value"
                  Expect.isFalse
                      (outputTabText.Contains (rawEnvAuth, StringComparison.Ordinal))
                      "3 Output must not leak env-backed Opt.sensitive value"
                  Expect.isFalse (outputTabText.Contains (rawCred, StringComparison.Ordinal)) "3 Output must not leak Arg.sensitive positional value"
                  Expect.stringContains
                      outputTabText
                      "deploy -p *** --note tag-*** ***"
                      "Expected all Opt.sensitive, env-backed default, and Arg.sensitive values masked in 3 Output header")
          }

          test
              "3 Output surfaces Proc.fail diagnostics, renders human-readable bypassed AI runs without raw JSON, filters logs on stage row click, and shows stage summary on 4 Terminal" {
              withTempDir "out-stages" (fun tmp ->
                  let sockPath = Path.Combine (tmp, "stages.sock")
                  let probeDll = ChildProbePath.resolve ()

                  let opts =
                      { TuiOptions.Default with
                          SocketPathOverride = Some sockPath
                          EntryFingerprintOverride = Some "fp-stages-v1"
                          ShellOverride = Some ("dotnet", [ probeDll; "--interactive-echo" ]) }

                  let app =
                      cli {
                          cliName "demo"
                          workdir tmp
                          tuiWith (fun _ -> opts)

                          command "broken" { stage "migrate-db" { proc { return! Proc.fail "migration checksum mismatch 409" } } }

                          command "bypassed" {
                              stage "already-warm" {
                                  Stage.when' (false, "already up to date")
                                  proc { return () }
                              }
                          }

                          command "multi" {
                              stage "alpha-stage" {
                                  proc {
                                      let! ctx = Proc.context
                                      ctx.WriteLine ("ALPHA_UNIQUE_LOG_LINE")
                                  }
                              }

                              stage "beta-stage" {
                                  proc {
                                      let! ctx = Proc.context
                                      ctx.WriteLine ("BETA_UNIQUE_LOG_LINE")
                                  }
                              }
                          }
                      }

                  use session = TuiSession.CreateHeadless (app, options = opts, initialWidth = 124, initialHeight = 35)
                  let frame = Frame.create 124 35
                  session.RenderFrame (frame) |> ignore

                  // (a) Stage failing via Proc.fail surfaces its failure reason in 3 Output
                  Expect.isSome (session.StartCommandRun "broken") "Expected broken run to start"
                  waitUntil
                      5000
                      (fun () -> session.RenderFrame (frame) |> ignore)
                      (fun () ->
                          session.ActiveRunCount = 0
                          && session.TotalRunCount = 1)
                      "broken run settled"
                  session.Dispatch (altChar '3') |> ignore
                  session.RenderFrame (frame) |> ignore
                  Expect.stringContains (frameText frame) "migration checksum mismatch 409" "Expected Proc.fail diagnostic message in 3 Output"

                  // (b) All-skipped/bypassed bridged AI StageCommand returns JSON to AI caller without leaking raw JSON into 3 Output
                  use aiOut = new StringWriter (NewLine = "\n")
                  let aiRes = app.Invoke ([ "bypassed" ], output = aiOut, envReader = mapEnv [ "CLAUDECODE", "1" ])
                  Expect.equal aiRes.ExitCode 0 "Expected bypassed AI run exit 0"
                  match RunReportDoc.codec.Decode (aiOut.ToString().Trim()) with
                  | Error err -> failtest $"Expected valid RunReportDoc JSON on AI stdout, got {err.Message}"
                  | Ok doc -> Expect.equal doc.Stages[0].Name "already-warm" "Expected already-warm stage in AI JSON report"

                  session.RenderFrame (frame) |> ignore
                  let bypassedOutputText = frameText frame
                  Expect.isFalse
                      (bypassedOutputText.Contains ("\"formatVersion\"", StringComparison.Ordinal))
                      "3 Output must not leak raw RunReportDoc JSON on bypassed AI run"
                  Expect.stringContains bypassedOutputText "already up to date" "Expected human-readable skip reason in 3 Output"

                  // (c) Clickable stage rows in 3 Output filter to that stage's log and toggle back to all stages
                  Expect.isSome (session.StartCommandRun "multi") "Expected multi run to start"
                  waitUntil
                      5000
                      (fun () -> session.RenderFrame (frame) |> ignore)
                      (fun () ->
                          session.ActiveRunCount = 0
                          && session.TotalRunCount = 3)
                      "multi run settled"
                  session.Dispatch (altChar '3') |> ignore
                  session.RenderFrame (frame) |> ignore
                  let fullMultiText = frameText frame
                  Expect.stringContains fullMultiText "ALPHA_UNIQUE_LOG_LINE" "Expected alpha stage log visible initially"
                  Expect.stringContains fullMultiText "BETA_UNIQUE_LOG_LINE" "Expected beta stage log visible initially"

                  match tryFindSubstringCoords frame "beta-stage" with
                  | Some (struct (bx, by)) ->
                      for ev in clickAt (bx + 1) by do
                          session.Dispatch (ev) |> ignore
                      session.RenderFrame (frame) |> ignore
                      let filteredBetaText = frameText frame
                      Expect.stringContains filteredBetaText "BETA_UNIQUE_LOG_LINE" "Expected beta stage log visible when filtered to beta-stage"
                      Expect.isFalse
                          (filteredBetaText.Contains ("ALPHA_UNIQUE_LOG_LINE", StringComparison.Ordinal))
                          "Expected alpha stage log hidden when filtered to beta-stage"

                      // Click beta-stage again to toggle back to all stages
                      match tryFindSubstringCoords frame "beta-stage" with
                      | Some (struct (bx2, by2)) ->
                          for ev in clickAt (bx2 + 1) by2 do
                              session.Dispatch (ev) |> ignore
                      | None -> failtest "Expected beta-stage row still visible while filtered"

                      session.RenderFrame (frame) |> ignore
                      let unfilteredText = frameText frame
                      Expect.stringContains
                          unfilteredText
                          "ALPHA_UNIQUE_LOG_LINE"
                          "Expected alpha stage log restored after toggling stage filter off"
                      Expect.stringContains
                          unfilteredText
                          "BETA_UNIQUE_LOG_LINE"
                          "Expected beta stage log still visible after toggling stage filter off"
                  | None -> failtest $"Expected clickable 'beta-stage' row in 3 Output:\n{fullMultiText}"

                  // (d) 4 Terminal in Wide mode shows highlighted run's stage summary beneath RUNS
                  session.Dispatch (altChar '4') |> ignore
                  session.RenderFrame (frame) |> ignore
                  let termWithStagesText = frameText frame
                  Expect.stringContains termWithStagesText "RUNS (" "Expected RUNS sidebar on 4 Terminal"
                  Expect.stringContains termWithStagesText "alpha-stage" "Expected alpha-stage in 4 Terminal RUNS stage summary"
                  Expect.stringContains termWithStagesText "beta-stage" "Expected beta-stage in 4 Terminal RUNS stage summary"
                  Expect.isFalse (termWithStagesText.Contains ("COMMANDS", StringComparison.Ordinal)) "COMMANDS must stay hidden on 4 Terminal")
          }

          test
              "Focusing text input on 1 Configure then switching tabs via Alt+2, Ctrl+E, or Ctrl+R allows bare '1'..'4' to switch tabs on first keypress" {
              withTempDir "focus-tab" (fun tmp ->
                  let noteOpt = Opt.string "--note" |> Opt.def "editable"
                  let opts = { TuiOptions.Default with BridgePolicy = TuiBridgePolicy.Disabled }

                  let app =
                      cli {
                          cliName "demo"
                          workdir tmp
                          tuiWith (fun _ -> opts)

                          command "task" {
                              stage "step" {
                                  let! _ = noteOpt
                                  proc { return () }
                              }
                          }
                      }

                  use session = TuiSession.CreateHeadless (app, options = opts, initialWidth = 124, initialHeight = 35)
                  let frame = Frame.create 124 35
                  session.RenderFrame (frame) |> ignore

                  let focusNoteInput () =
                      session.Dispatch (altChar '1') |> ignore
                      session.RenderFrame (frame) |> ignore
                      match tryFindSubstringCoords frame "editable" with
                      | Some (struct (nx, ny)) ->
                          for ev in clickAt nx ny do
                              session.Dispatch (ev) |> ignore
                          session.Dispatch (charKey 'z') |> ignore
                          session.RenderFrame (frame) |> ignore
                      | None -> failtest $"Expected 'editable' text input on 1 Configure:\n{frameText frame}"

                  // 1. Focus input -> Alt+2 -> first bare '1' immediately switches back to ConfigureTab
                  focusNoteInput ()
                  session.Dispatch (altChar '2') |> ignore
                  Expect.equal session.ActiveTab.Peek TuiTab.ExplainTab "Expected ExplainTab after Alt+2"
                  session.Dispatch (charKey '1') |> ignore
                  Expect.equal session.ActiveTab.Peek TuiTab.ConfigureTab "First bare '1' after Alt+2 must switch to ConfigureTab"

                  // 2. Focus input -> Ctrl+E -> first bare '3' immediately switches to OutputTab
                  focusNoteInput ()
                  session.Dispatch (ctrlChar 'e') |> ignore
                  Expect.equal session.ActiveTab.Peek TuiTab.ExplainTab "Expected ExplainTab after Ctrl+E"
                  session.Dispatch (charKey '3') |> ignore
                  Expect.equal session.ActiveTab.Peek TuiTab.OutputTab "First bare '3' after Ctrl+E must switch to OutputTab"

                  // 3. Focus input -> Ctrl+R -> first bare '2' immediately switches to ExplainTab
                  focusNoteInput ()
                  session.Dispatch (ctrlChar 'r') |> ignore
                  Expect.equal session.ActiveTab.Peek TuiTab.OutputTab "Expected OutputTab after Ctrl+R"
                  session.Dispatch (charKey '2') |> ignore
                  Expect.equal session.ActiveTab.Peek TuiTab.ExplainTab "First bare '2' after Ctrl+R must switch to ExplainTab")
          } ]

let private finalReviewRegressionTests =
    testList
        "final-review-regressions"
        [ test "Bypassed sibling leaf stage ('groupB/step') preserves completed 'groupA/step' Succeeded status and separate skipped row + logs" {
              withTempDir "dup-leaf" (fun tmp ->
                  let opts = { TuiOptions.Default with BridgePolicy = TuiBridgePolicy.Disabled }

                  let app =
                      cli {
                          cliName "demo"
                          workdir tmp
                          tuiWith (fun _ -> opts)

                          command "pipeline" {
                              stage "groupA" {
                                  stage "step" {
                                      proc {
                                          let! ctx = Proc.context
                                          ctx.WriteLine ("GROUP_A_STEP_SUCCEEDED_LOG")
                                      }
                                  }
                              }

                              stage "groupB" {
                                  stage "step" {
                                      Stage.when' (false, "groupB step not needed")
                                      proc { return () }
                                  }
                              }
                          }
                      }

                  use session = TuiSession.CreateHeadless (app, options = opts, initialWidth = 124, initialHeight = 35)
                  let frame = Frame.create 124 35
                  session.RenderFrame (frame) |> ignore

                  Expect.isSome (session.StartCommandRun "pipeline") "Expected pipeline run to start"
                  waitUntil
                      5000
                      (fun () -> session.RenderFrame (frame) |> ignore)
                      (fun () ->
                          session.ActiveRunCount = 0
                          && session.TotalRunCount = 1)
                      "pipeline run settled"

                  session.Dispatch (altChar '3') |> ignore
                  session.RenderFrame (frame) |> ignore
                  let outText = frameText frame

                  // Both groupA's Succeeded '✓ step' and groupB's Skipped '↷ step' must appear separately!
                  Expect.stringContains outText "  ✓ step" "Expected groupA child 'step' to remain Succeeded ('✓ step')"
                  Expect.stringContains outText "  ↷ step" "Expected groupB bypassed child 'step' to appear separately as Skipped ('↷ step')"
                  Expect.stringContains outText "GROUP_A_STEP_SUCCEEDED_LOG" "Expected groupA/step output log preserved"
                  Expect.stringContains outText "groupB step not needed" "Expected groupB/step skipped log line preserved (not suppressed!)"

                  // Filtering by groupA shows GROUP_A_STEP_SUCCEEDED_LOG and hides groupB's skip line
                  match tryFindSubstringCoords frame "✓ groupA" with
                  | Some (struct (gx, gy)) ->
                      for ev in clickAt (gx + 1) gy do
                          session.Dispatch (ev) |> ignore
                      session.RenderFrame (frame) |> ignore
                      let groupAText = frameText frame
                      Expect.stringContains groupAText "GROUP_A_STEP_SUCCEEDED_LOG" "Expected groupA log visible when filtered to groupA"
                      Expect.isFalse
                          (groupAText.Contains ("groupB step not needed", StringComparison.Ordinal))
                          "Expected groupB skip log excluded when filtered to groupA"
                  | None -> failtest $"Expected '✓ groupA' stage row in 3 Output:\n{outText}")
          }

          test
              "[AI*] TelemetryOnly runs support per-stage output filtering, forward annotations, and surface redacted Proc.fail diagnostics in 3 Output" {
              withTempDir "ai-star" (fun tmp ->
                  let sockPath = Path.Combine (tmp, "aistar.sock")
                  let secretVal = "AISTAR_SECRET_8899"

                  let hostOpts = { TuiOptions.Default with SocketPathOverride = Some sockPath; EntryFingerprintOverride = Some "fp-tui-v1" }

                  let hostApp =
                      cli {
                          cliName "demo"
                          workdir tmp
                          tuiWith (fun _ -> hostOpts)
                          command "placeholder" { return 0 }
                      }

                  let apiKeyOpt = Opt.string "--api-key" |> Opt.sensitive

                  let clientApp =
                      cli {
                          cliName "demo"
                          workdir tmp
                          tuiWith (fun o -> { o with SocketPathOverride = Some sockPath; EntryFingerprintOverride = Some "fp-client-v2-modified" })

                          command "staged" {
                              stage "first-stage" {
                                  let! key = apiKeyOpt

                                  proc {
                                      let! ctx = Proc.context
                                      ctx.WriteLine ("FIRST_STAGE_ONLY_LOG key=" + key)
                                      do! Proc.annotate (Annotation.warning ("FIRST_STAGE_WARN " + key))
                                  }
                              }

                              stage "second-stage" {
                                  let! key = apiKeyOpt

                                  proc {
                                      let! ctx = Proc.context
                                      ctx.WriteLine ("SECOND_STAGE_ONLY_LOG")
                                      return! Proc.fail ("telemetry failure diagnostic " + key)
                                  }
                              }
                          }
                      }

                  use session = TuiSession.CreateHeadless (hostApp, options = hostOpts, initialWidth = 124, initialHeight = 35)
                  let frame = Frame.create 124 35
                  session.RenderFrame (frame) |> ignore

                  use aiOut = new StringWriter (NewLine = "\n")
                  use aiErr = new StringWriter (NewLine = "\n")
                  let res =
                      clientApp.Invoke (
                          [ "staged"; "--api-key"; secretVal ],
                          output = aiOut,
                          error = aiErr,
                          envReader = mapEnv [ "CLAUDECODE", "1" ]
                      )

                  Expect.equal res.ExitCode 1 "Expected failing TelemetryOnly stage command to exit 1"

                  waitUntil
                      5000
                      (fun () -> session.RenderFrame (frame) |> ignore)
                      (fun () ->
                          session.TotalRunCount = 1
                          && session.ActiveRunCount = 0)
                      "TelemetryOnly run settled in TuiSession"

                  session.Dispatch (altChar '3') |> ignore
                  session.RenderFrame (frame) |> ignore
                  let allOutText = frameText frame

                  Expect.stringContains allOutText "[AI*]" "Expected [AI*] origin badge"
                  Expect.stringContains allOutText "FIRST_STAGE_ONLY_LOG key=***" "Expected first-stage log masked in [AI*] 3 Output"
                  Expect.stringContains allOutText "[FIRST_STAGE_WARN ***]" "Expected OnAnnotation forwarded and masked in [AI*] 3 Output"
                  Expect.stringContains
                      allOutText
                      "telemetry failure diagnostic ***"
                      "Expected Proc.fail diagnostic surfaced and masked in [AI*] 3 Output"
                  Expect.isFalse (allOutText.Contains (secretVal, StringComparison.Ordinal)) "[AI*] 3 Output must never leak secret value"

                  // Click 'first-stage' to filter [AI*] output exclusively to first-stage
                  match tryFindSubstringCoords frame "first-stage" with
                  | Some (struct (fx, fy)) ->
                      for ev in clickAt (fx + 1) fy do
                          session.Dispatch (ev) |> ignore
                      session.RenderFrame (frame) |> ignore
                      let firstOnlyText = frameText frame
                      Expect.stringContains firstOnlyText "FIRST_STAGE_ONLY_LOG" "Expected first-stage log visible when filtered to first-stage"
                      Expect.stringContains firstOnlyText "[FIRST_STAGE_WARN ***]" "Expected first-stage annotation visible when filtered"
                      Expect.isFalse
                          (firstOnlyText.Contains ("SECOND_STAGE_ONLY_LOG", StringComparison.Ordinal))
                          "Expected second-stage log hidden when [AI*] run is filtered to first-stage"
                      Expect.isFalse
                          (firstOnlyText.Contains ("telemetry failure diagnostic", StringComparison.Ordinal))
                          "Expected second-stage failure diagnostic hidden when filtered to first-stage"
                  | None -> failtest $"Expected clickable 'first-stage' row in [AI*] 3 Output:\n{allOutText}")
          }

          test
              "Select dropdown popups match active theme PopupBg/CanvasFg after theme switches and [Theme: ... ▾] highlights on Ctrl+Tab from 4 Terminal" {
              withTempDir "select-theme-focus" (fun tmp ->
                  let probeDll = ChildProbePath.resolve ()

                  let envOpt =
                      Opt.choices "--env" [ "dev-choice", "dev-choice"; "prod-choice", "prod-choice" ]
                      |> Opt.def "dev-choice"

                  let tagsOpt = Opt.manyChoices "--tags" [ "alpha-opt", "alpha-opt"; "omega-opt", "omega-opt" ]
                  let noteOpt = Opt.string "--note" |> Opt.def "keep-me"

                  let opts =
                      { TuiOptions.Default with
                          BridgePolicy = TuiBridgePolicy.Disabled
                          ShellOverride = Some ("dotnet", [ probeDll; "--interactive-echo" ]) }

                  let app =
                      cli {
                          cliName "demo"
                          workdir tmp
                          tuiWith (fun _ -> opts)

                          command "deploy" {
                              stage "ship" {
                                  let! _ = envOpt
                                  and! _ = tagsOpt
                                  and! _ = noteOpt
                                  proc { return () }
                              }
                          }
                      }

                  use session = TuiSession.CreateHeadless (app, options = opts, initialWidth = 124, initialHeight = 35)
                  let frame = Frame.create 124 35
                  session.RenderFrame (frame) |> ignore

                  // Modify --note first so we also confirm CommandFormStore values survive theme switches
                  match tryFindSubstringCoords frame "keep-me" with
                  | Some (struct (nx, ny)) ->
                      for ev in clickAt nx ny do
                          session.Dispatch (ev) |> ignore
                      session.Dispatch (charKey '!') |> ignore
                      session.Dispatch (keyPress Key.Escape 0 Modifiers.None)
                      |> ignore
                      session.RenderFrame (frame) |> ignore
                  | None -> failtest $"Expected 'keep-me' input:\n{frameText frame}"

                  Expect.stringContains (frameText frame) "[modified: 1]" "Expected 1 modified field before theme switch"

                  // Switch to Ranvier Light and open both Select.single ('dev-choice') and Select.multiple ('(none)') popups
                  session.Graph.Run (fun () -> session.ActiveTheme.Value <- TuiTheme.ranvierLight)
                  session.RenderFrame (frame) |> ignore
                  Expect.stringContains (frameText frame) "[modified: 1]" "Expected modified field preserved after switching to Ranvier Light"

                  match tryFindSubstringCoords frame "dev-choice" with
                  | Some (struct (sx, sy)) ->
                      for ev in clickAt sx sy do
                          session.Dispatch (ev) |> ignore
                      session.RenderFrame (frame) |> ignore

                      match tryFindSubstringCoords frame "prod-choice" with
                      | Some (struct (px, py)) ->
                          let popupCell = frame.Cells[py * frame.Width + px]
                          Expect.equal
                              popupCell.Paint.Background
                              TuiTheme.ranvierLight.PopupBg
                              "Expected Select.single popup background to match TuiTheme.ranvierLight.PopupBg"
                      | None -> failtest $"Expected open Select.single popup showing 'prod-choice':\n{frameText frame}"

                      session.Dispatch (keyPress Key.Escape 0 Modifiers.None)
                      |> ignore
                      session.RenderFrame (frame) |> ignore
                  | None -> failtest $"Expected 'dev-choice' Select.single anchor:\n{frameText frame}"

                  // Switch to Ranvier Dark and open Select.multiple ('(none)') popup
                  session.Graph.Run (fun () -> session.ActiveTheme.Value <- TuiTheme.ranvierDark)
                  session.RenderFrame (frame) |> ignore
                  Expect.stringContains (frameText frame) "[modified: 1]" "Expected modified field preserved after switching to Ranvier Dark"

                  match tryFindSubstringCoords frame "(none)" with
                  | Some (struct (mx, my)) ->
                      for ev in clickAt mx my do
                          session.Dispatch (ev) |> ignore
                      session.RenderFrame (frame) |> ignore

                      match tryFindSubstringCoords frame "[ ] omega-opt" with
                      | Some (struct (ox, oy)) ->
                          let multiCell = frame.Cells[oy * frame.Width + ox]
                          Expect.equal
                              multiCell.Paint.Background
                              TuiTheme.ranvierDark.PopupBg
                              "Expected Select.multiple popup background to match TuiTheme.ranvierDark.PopupBg"
                      | None -> failtest $"Expected open Select.multiple popup showing '[ ] omega-opt':\n{frameText frame}"

                      session.Dispatch (keyPress Key.Escape 0 Modifiers.None)
                      |> ignore
                      session.RenderFrame (frame) |> ignore
                  | None -> failtest $"Expected '(none)' Select.multiple anchor:\n{frameText frame}"

                  // Verify [Theme: Ranvier Dark ▾] focus highlight updates immediately upon Ctrl+Tab from 4 Terminal
                  let unfocusedBg =
                      match tryFindSubstringCoords frame "[Theme: Ranvier Dark" with
                      | Some (struct (tx, ty)) -> frame.Cells[ty * frame.Width + tx].Paint.Background
                      | None -> failtest "Expected [Theme: Ranvier Dark ▾] in top bar"

                  Expect.equal unfocusedBg TuiTheme.ranvierDark.SurfaceAltBg "Expected unfocused themeBtn to use SurfaceAltBg"

                  session.Dispatch (altChar '4') |> ignore
                  session.RenderFrame (frame) |> ignore
                  waitUntil
                      5000
                      (fun () -> session.RenderFrame (frame) |> ignore)
                      (fun () -> (frameText frame).Contains("ready", StringComparison.Ordinal))
                      "4 Terminal ChildProbe ready"

                  session.Dispatch (keyPress Key.Tab 0 Modifiers.Control)
                  |> ignore
                  session.RenderFrame (frame) |> ignore

                  match tryFindSubstringCoords frame "[Theme: Ranvier Dark" with
                  | Some (struct (tx, ty)) ->
                      let focusedCell = frame.Cells[ty * frame.Width + tx]
                      Expect.equal
                          focusedCell.Paint.Background
                          TuiTheme.ranvierDark.FocusBg
                          "Expected Ctrl+Tab from 4 Terminal to highlight [Theme: ... ▾] with FocusBg"
                      Expect.equal
                          focusedCell.Paint.Foreground
                          TuiTheme.ranvierDark.Bright
                          "Expected Ctrl+Tab from 4 Terminal to highlight [Theme: ... ▾] with Bright fg"
                  | None -> failtest "Expected [Theme: Ranvier Dark ▾] visible after Ctrl+Tab"

                  // Pressing Tab moves focus to next button and restores unfocused SurfaceAltBg on themeBtn
                  session.Dispatch (keyPress Key.Tab 0 Modifiers.None)
                  |> ignore
                  session.RenderFrame (frame) |> ignore

                  match tryFindSubstringCoords frame "[Theme: Ranvier Dark" with
                  | Some (struct (tx, ty)) ->
                      Expect.equal
                          frame.Cells[ty * frame.Width + tx].Paint.Background
                          TuiTheme.ranvierDark.SurfaceAltBg
                          "Expected themeBtn to return to SurfaceAltBg after Tab moves focus away"
                  | None -> failtest "Expected [Theme: Ranvier Dark ▾] visible after Tab")
          }

          test "StageCommand pre-stage CycleDetected surfaces in 3 Output and LocalTui DisplayPreview masks env-backed secrets" {
              withTempDir "cycle-and-mask" (fun tmp ->
                  let envSecret = "LOCAL_ENV_SECRET_4455"
                  let oldEnv = Environment.GetEnvironmentVariable ("TUI_LOCAL_MASK_ENV")
                  Environment.SetEnvironmentVariable ("TUI_LOCAL_MASK_ENV", envSecret)

                  try
                      let secEnvOpt =
                          Opt.stringOption "--auth"
                          |> Opt.defFromEnv "TUI_LOCAL_MASK_ENV"
                          |> Opt.sensitive

                      let noteOpt =
                          Opt.string "--note"
                          |> Opt.def ("plain-" + envSecret)

                      let prodA =
                          produce "cycle-alpha" {
                              return!
                                  Proc.ofTask (fun _ ->
                                      Task.FromException<string>(Ranvier.Dag.CycleDetected [ "cycle-alpha"; "cycle-beta"; "cycle-alpha" ]))
                          }

                      let opts = { TuiOptions.Default with BridgePolicy = TuiBridgePolicy.Disabled }

                      let app =
                          cli {
                              cliName "demo"
                              workdir tmp
                              tuiWith (fun _ -> opts)

                              command "masked-local" {
                                  stage "step" {
                                      let! _ = secEnvOpt
                                      and! _ = noteOpt
                                      proc { return () }
                                  }
                              }

                              command "cyclic" {
                                  stage "broken-graph" {
                                      let! _ = prodA
                                      proc { return () }
                                  }
                              }
                          }

                      use session = TuiSession.CreateHeadless (app, options = opts, initialWidth = 124, initialHeight = 35)
                      let frame = Frame.create 124 35
                      session.RenderFrame (frame) |> ignore

                      // 1. LocalTui masks env-backed secret even if embedded in a plain option value on DisplayPreview
                      session.Dispatch (ctrlChar '1') |> ignore
                      // Update '--note' to force ModifiedCount > 0 so DisplayPreview includes '--note ...'
                      match tryFindSubstringCoords frame ("plain-" + envSecret) with
                      | Some (struct (nx, ny)) ->
                          for ev in clickAt nx ny do
                              session.Dispatch (ev) |> ignore
                          session.Dispatch (charKey '!') |> ignore
                          session.Dispatch (keyPress Key.Escape 0 Modifiers.None)
                          |> ignore
                          session.RenderFrame (frame) |> ignore
                      | None -> ()

                      Expect.isSome (session.StartCommandRun "masked-local") "Expected masked-local run to start"
                      waitUntil
                          5000
                          (fun () -> session.RenderFrame (frame) |> ignore)
                          (fun () ->
                              session.ActiveRunCount = 0
                              && session.TotalRunCount = 1)
                          "masked-local settled"

                      session.Dispatch (altChar '3') |> ignore
                      session.RenderFrame (frame) |> ignore
                      let maskedOut = frameText frame
                      Expect.isFalse
                          (maskedOut.Contains (envSecret, StringComparison.Ordinal))
                          "LocalTui RUNS and 3 Output header must mask env-backed secret in DisplayPreview"

                      // 2. StageCommand with CycleDetected surfaces cycle error message in 3 Output
                      Expect.isSome (session.StartCommandRun "cyclic") "Expected cyclic stage command run to start"
                      waitUntil
                          5000
                          (fun () -> session.RenderFrame (frame) |> ignore)
                          (fun () ->
                              session.ActiveRunCount = 0
                              && session.TotalRunCount = 2)
                          "cyclic run settled"

                      session.Dispatch (altChar '3') |> ignore
                      session.RenderFrame (frame) |> ignore
                      let cycleText = frameText frame
                      Expect.stringContains cycleText "Dependency cycle detected" "Expected CycleDetected diagnostic visible in 3 Output"
                      Expect.stringContains cycleText "cycle-alpha" "Expected cyclic producer name visible in 3 Output"
                  finally
                      Environment.SetEnvironmentVariable ("TUI_LOCAL_MASK_ENV", oldEnv))
          } ]

let tests =
    testList
        "TuiSession"
        [ syntaxAndBridgeTests
          dynamicRunsTests
          terminalTabTests
          vimSafeEscAndQuitTests
          themeAndResponsiveTests
          fixRound1RegressionTests
          finalReviewRegressionTests ]
