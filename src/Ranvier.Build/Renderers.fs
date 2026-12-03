namespace Ranvier.Build

open System
open System.Collections.Generic
open System.Globalization
open System.IO
open System.Text
open System.Text.RegularExpressions
open Ranvier
open Ranvier.Terminal
open Ranvier.Terminal.Css
open Ranvier.Terminal.View

/// Per-invocation observer receiving secret-redacted stage lifecycle, output, and annotation events without mutating <c>BuildHost</c> global signals.
type IRunObserver =
    /// Invoked when an active stage scope begins executing at the hierarchical stage path under the given output mode.
    abstract OnStageStarted: stagePath: string list * mode: StageOutputMode -> unit
    /// Invoked when a stage emits redacted output text on standard output or standard error.
    abstract OnStageOutput: stagePath: string list * stream: StdStream * text: string -> unit
    /// Invoked when an executed, cached, skipped, failed, or cancelled stage scope settles at the hierarchical stage path with a redacted <c>ScopeReport</c>.
    abstract OnStageCompleted: stagePath: string list * report: ScopeReport -> unit
    /// Invoked when a step inside the active stage path emits a structured redacted <c>Annotation</c>.
    abstract OnAnnotation: stagePath: string list * annotation: Annotation -> unit

type internal IRunRenderer =
    inherit IDisposable
    abstract AllowPty: bool * (int * int) voption
    abstract OnStageStart: stageName: string -> depth: int -> mode: StageOutputMode -> unit
    abstract OnStageComplete: report: ScopeReport -> depth: int -> mode: StageOutputMode -> unit
    abstract OnStageBypassed: report: ScopeReport -> depth: int -> mode: StageOutputMode -> unit
    abstract OnStreamChunk: stageName: string -> kind: SubprocessOutputKind -> bytes: byte[] -> unit
    abstract OnStageStreamLine: stageName: string -> stream: StdStream -> inParallel: bool -> line: string -> unit
    abstract OnCapturedFailureLine: stageName: string -> stream: StdStream -> line: string -> unit
    abstract OnWriteLine: line: string -> unit
    abstract OnAnnotation: annotation: Annotation -> unit
    abstract RenderSummary: summary: StageRunSummary -> unit

module internal RenderFormatting =
    [<Literal>]
    let MaxGitHubStepSummaryBytes = 1_048_576L

    let private ansiStripRegex = Regex (@"\x1b\[[0-9;?]*[A-Za-z]", RegexOptions.Compiled)

    let stripAnsi (text: string) : string =
        if String.IsNullOrEmpty text then
            ""
        else
            ansiStripRegex.Replace (text, "")

    let sanitizeSingleLine (text: string) : string =
        if String.IsNullOrEmpty text then
            ""
        else
            text.Replace("\r\n", " ").Replace('\r', ' ').Replace('\n', ' ')

    /// Truncates <c>text</c> so its terminal cell width never exceeds <c>maxCols</c>, appending <c>…</c> when elided.
    let elideColumns (maxCols: int) (text: string) : string =
        let clean = sanitizeSingleLine text

        if maxCols <= 0 then
            ""
        elif String.IsNullOrEmpty clean then
            ""
        else
            let run = TextRun.prepare clean

            if run.Width <= maxCols then
                clean
            elif maxCols = 1 then
                "…"
            else
                let budget = maxCols - 1
                let sb = StringBuilder ()
                let mutable used = 0
                let mutable idx = 0

                while idx < run.Glyphs.Length
                      && used + max 1 run.Glyphs[idx].Columns <= budget do
                    let g = run.Glyphs[idx]

                    if g.Columns > 0 then
                        sb.Append (g.Text) |> ignore
                        used <- used + g.Columns

                    idx <- idx + 1

                sb.Append('…').ToString()

    let padRightColumns (targetCols: int) (text: string) : string =
        let clipped = elideColumns targetCols text
        let w = (TextRun.prepare clipped).Width

        if w >= targetCols then
            clipped
        else
            clipped + String (' ', targetCols - w)

    let padLeftColumns (targetCols: int) (text: string) : string =
        let clipped = elideColumns targetCols text
        let w = (TextRun.prepare clipped).Width

        if w >= targetCols then
            clipped
        else
            String (' ', targetCols - w) + clipped

    let formatDuration (elapsed: TimeSpan) : string =
        let ms = max 0.0 elapsed.TotalMilliseconds

        if ms < 1000.0 then
            let rounded = int (Math.Round (ms))
            $"{rounded.ToString (CultureInfo.InvariantCulture)}ms"
        elif elapsed.TotalSeconds < 60.0 then
            let s = elapsed.TotalSeconds.ToString ("0.00", CultureInfo.InvariantCulture)
            $"{s}s"
        else
            let mins = int elapsed.TotalMinutes
            let secs = elapsed.Seconds
            let minStr = mins.ToString (CultureInfo.InvariantCulture)
            let secStr = secs.ToString ("00", CultureInfo.InvariantCulture)
            $"{minStr}m {secStr}s"

    let formatOutcomePlain (redactor: Redactor) (outcome: StageOutcome) : string =
        match outcome with
        | StageOutcome.Succeeded -> "Succeeded"
        | StageOutcome.Cached MemoryCache -> "Cached (mem)"
        | StageOutcome.Cached DiskCache -> "Cached (disk)"
        | StageOutcome.Skipped ValueNone -> "Skipped"
        | StageOutcome.Skipped (ValueSome r) -> $"Skipped ({redactor.Mask r})"
        | StageOutcome.Failed -> "Failed"
        | StageOutcome.Cancelled -> "Cancelled"

    let formatOutcomeTerminal (redactor: Redactor) (outcome: StageOutcome) : string =
        match outcome with
        | StageOutcome.Succeeded -> "✓ Succeeded"
        | StageOutcome.Cached MemoryCache -> "◆ Cached (mem)"
        | StageOutcome.Cached DiskCache -> "◆ Cached (disk)"
        | StageOutcome.Skipped ValueNone -> "↷ Skipped"
        | StageOutcome.Skipped (ValueSome r) -> $"↷ Skipped: {redactor.Mask r}"
        | StageOutcome.Failed -> "× Failed"
        | StageOutcome.Cancelled -> "– Cancelled"

    let formatFailureSummary (redactor: Redactor) (fk: FailureKind) : string =
        match fk with
        | FailureKind.ExitCode (cmdText, code, _) ->
            let codeStr = code.ToString (CultureInfo.InvariantCulture)
            $"Command exited with code {codeStr}: {redactor.Mask cmdText}"
        | FailureKind.StartFailed (cmdText, msg) -> $"Failed to start '{redactor.Mask cmdText}': {redactor.Mask msg}"
        | FailureKind.TimedOut (lbl, budget) -> $"'{redactor.Mask lbl}' timed out after {formatDuration budget}."
        | FailureKind.DecodeError (cmdText, msg, _) -> $"Failed to decode output of '{redactor.Mask cmdText}': {redactor.Mask msg}"
        | FailureKind.Reported msg -> redactor.Mask msg
        | FailureKind.ExceptionRaised ex ->
            let msg =
                if isNull ex || isNull ex.Message then
                    "Unhandled exception"
                else
                    ex.Message

            redactor.Mask msg

    let escapeGhaData (text: string) : string =
        if String.IsNullOrEmpty text then
            ""
        else
            text.Replace("%", "%25").Replace("\r", "%0D").Replace("\n", "%0A")

    let escapeGhaProperty (text: string) : string =
        if String.IsNullOrEmpty text then
            ""
        else
            text.Replace("%", "%25").Replace("\r", "%0D").Replace("\n", "%0A").Replace(":", "%3A").Replace(",", "%2C")

    let formatGhaAnnotation (redactor: Redactor) (ann: Annotation) : string =
        let masked = StepRuntime.maskAnnotation redactor ann

        let cmdPrefix =
            match masked.Severity with
            | AnnotationSeverity.Notice -> "::notice"
            | AnnotationSeverity.Warning -> "::warning"
            | AnnotationSeverity.Error -> "::error"

        let props = ResizeArray<string>(6)

        match masked.File with
        | ValueSome f -> props.Add ($"file={escapeGhaProperty f}")
        | ValueNone -> ()

        match masked.Line with
        | ValueSome l -> props.Add ($"line={l.ToString (CultureInfo.InvariantCulture)}")
        | ValueNone -> ()

        match masked.EndLine with
        | ValueSome el -> props.Add ($"endLine={el.ToString (CultureInfo.InvariantCulture)}")
        | ValueNone -> ()

        match masked.Column with
        | ValueSome c -> props.Add ($"col={c.ToString (CultureInfo.InvariantCulture)}")
        | ValueNone -> ()

        match masked.EndColumn with
        | ValueSome ec -> props.Add ($"endColumn={ec.ToString (CultureInfo.InvariantCulture)}")
        | ValueNone -> ()

        match masked.Title with
        | ValueSome t -> props.Add ($"title={escapeGhaProperty t}")
        | ValueNone -> ()

        let escapedMsg = escapeGhaData masked.Message

        if props.Count = 0 then
            $"{cmdPrefix}::{escapedMsg}"
        else
            let propHeader = String.Join (",", props)
            $"{cmdPrefix} {propHeader}::{escapedMsg}"

    let formatPlainAnnotation (redactor: Redactor) (ann: Annotation) : string =
        let masked = StepRuntime.maskAnnotation redactor ann

        let level =
            match masked.Severity with
            | AnnotationSeverity.Notice -> "notice"
            | AnnotationSeverity.Warning -> "warning"
            | AnnotationSeverity.Error -> "error"

        let loc =
            match masked.File, masked.Line, masked.Column with
            | ValueSome f, ValueSome l, ValueSome c ->
                let lStr = l.ToString (CultureInfo.InvariantCulture)
                let cStr = c.ToString (CultureInfo.InvariantCulture)
                $" {f}({lStr},{cStr})"
            | ValueSome f, ValueSome l, ValueNone ->
                let lStr = l.ToString (CultureInfo.InvariantCulture)
                $" {f}({lStr})"
            | ValueSome f, ValueNone, _ -> $" {f}"
            | ValueNone, _, _ -> ""

        let titlePart =
            match masked.Title with
            | ValueSome t -> $" {t}:"
            | ValueNone -> ":"

        $"[{level}]{loc}{titlePart} {masked.Message}"

    let escapeMarkdownCell (text: string) : string =
        (sanitizeSingleLine text).Replace("|", "\\|")

    let renderFrameRowsInline (capabilities: Capabilities) (frame: Frame) : string =
        let sb = StringBuilder (frame.Width * frame.Height * 2)

        let appendColor (foreground: bool) (c: Color) =
            match capabilities.Colors, c with
            | Monochrome, _ -> ()
            | _, Default ->
                sb.Append (if foreground then ";39" else ";49")
                |> ignore
            | _, Indexed idx ->
                sb.Append (if foreground then ";38;5;" else ";48;5;")
                |> ignore

                sb.Append (int idx) |> ignore
            | TrueColor, Rgb rgb ->
                sb.Append (if foreground then ";38;2;" else ";48;2;")
                |> ignore

                sb.Append ((rgb >>> 16) &&& 255) |> ignore
                sb.Append (';') |> ignore
                sb.Append ((rgb >>> 8) &&& 255) |> ignore
                sb.Append (';') |> ignore
                sb.Append (rgb &&& 255) |> ignore
            | Palette256, Rgb rgb ->
                let red = ((rgb >>> 16) &&& 255) * 5 / 255
                let green = ((rgb >>> 8) &&& 255) * 5 / 255
                let blue = (rgb &&& 255) * 5 / 255

                sb.Append (if foreground then ";38;5;" else ";48;5;")
                |> ignore

                sb.Append (16 + 36 * red + 6 * green + blue)
                |> ignore

        let appendPaint (p: Paint) =
            sb.Append ("\u001b[0") |> ignore

            if
                p.Attributes &&& Attributes.Bold
                <> Attributes.None
            then
                sb.Append (";1") |> ignore

            if p.Attributes &&& Attributes.Dim <> Attributes.None then
                sb.Append (";2") |> ignore

            if
                p.Attributes &&& Attributes.Italic
                <> Attributes.None
            then
                sb.Append (";3") |> ignore

            if
                p.Attributes &&& Attributes.Underline
                <> Attributes.None
            then
                sb.Append (";4") |> ignore

            if
                p.Attributes &&& Attributes.Reverse
                <> Attributes.None
            then
                sb.Append (";7") |> ignore

            if
                p.Attributes &&& Attributes.Strike
                <> Attributes.None
            then
                sb.Append (";9") |> ignore

            appendColor true p.Foreground
            appendColor false p.Background
            sb.Append ('m') |> ignore

        for y = 0 to frame.Height - 1 do
            let rowOffset = y * frame.Width
            let mutable lastNonBlank = frame.Width - 1

            while (lastNonBlank >= 0
                   && frame.Cells[rowOffset + lastNonBlank].Glyph = " "
                   && Paint.equal frame.Cells[rowOffset + lastNonBlank].Paint Paint.empty) do
                lastNonBlank <- lastNonBlank - 1

            let mutable curPaint = Paint.empty
            let mutable styledActive = false
            let mutable x = 0

            while x <= lastNonBlank do
                let cell = frame.Cells[rowOffset + x]

                if cell.Width <> 0uy then
                    if not (Paint.equal curPaint cell.Paint) then
                        if Paint.equal cell.Paint Paint.empty then
                            if styledActive then
                                sb.Append ("\u001b[0m") |> ignore
                                styledActive <- false

                            curPaint <- Paint.empty
                        else
                            appendPaint cell.Paint
                            curPaint <- cell.Paint
                            styledActive <- true

                    sb.Append (cell.Glyph) |> ignore

                x <- x + max 1 (int cell.Width)

            if styledActive then
                sb.Append ("\u001b[0m") |> ignore

            sb.Append ('\n') |> ignore

        sb.ToString ()

[<Sealed>]
type internal SilentJsonRenderer(error: TextWriter, redactor: Redactor, suppressAllOutput: bool) =
    let gate = obj ()

    interface IRunRenderer with
        member _.AllowPty = false, ValueNone
        member _.OnStageStart _ _ _ = ()
        member _.OnStageComplete _ _ _ = ()
        member _.OnStageBypassed _ _ _ = ()
        member _.OnStreamChunk _ _ _ = ()
        member _.OnStageStreamLine _ _ _ _ = ()
        member _.OnCapturedFailureLine _ _ _ = ()
        member _.OnWriteLine _ = ()

        member _.OnAnnotation ann =
            if not suppressAllOutput then
                match ann.Severity with
                | AnnotationSeverity.Error
                | AnnotationSeverity.Warning -> lock gate (fun () -> error.WriteLine (RenderFormatting.formatPlainAnnotation redactor ann))
                | AnnotationSeverity.Notice -> ()

        member _.RenderSummary _ = ()
        member _.Dispose() = ()

[<Sealed>]
type internal PlainRenderer(output: TextWriter, error: TextWriter, redactor: Redactor, width: int, quietCommand: bool) =
    let gate = obj ()
    let safeWidth = max 40 width

    interface IRunRenderer with
        member _.AllowPty = false, ValueNone

        member _.OnStageStart stageName depth mode =
            if
                not quietCommand
                && mode <> SilentOutput
                && mode <> QuietOutput
            then
                let indent = String (' ', min 8 (depth * 2))
                lock gate (fun () -> output.WriteLine ($"{indent}==> {redactor.Mask stageName}"))

        member _.OnStageComplete report _ _ =
            if
                report.Outcome = StageOutcome.Failed
                && not report.Failures.IsEmpty
            then
                lock gate (fun () ->
                    for fk in report.Failures do
                        error.WriteLine ($"[{redactor.Mask report.Name}] {RenderFormatting.formatFailureSummary redactor fk}"))

        member _.OnStageBypassed report depth mode =
            if
                not quietCommand
                && mode <> SilentOutput
                && mode <> QuietOutput
            then
                let indent = String (' ', min 8 (depth * 2))
                let label = RenderFormatting.formatOutcomePlain redactor report.Outcome
                lock gate (fun () -> output.WriteLine ($"{indent}==> {redactor.Mask report.Name} [{label}]"))

        member _.OnStreamChunk _ _ _ = ()

        member _.OnStageStreamLine stageName stream inParallel line =
            if not quietCommand then
                let cleanLine = RenderFormatting.stripAnsi (redactor.Mask line)

                let formatted =
                    if inParallel then
                        let cleanStage = RenderFormatting.stripAnsi (redactor.Mask stageName)
                        $"[{cleanStage}] {cleanLine}"
                    else
                        cleanLine

                lock gate (fun () ->
                    match stream with
                    | Out -> output.WriteLine (formatted)
                    | Err -> error.WriteLine (formatted))

        member _.OnCapturedFailureLine stageName _ line =
            let clean = RenderFormatting.stripAnsi (redactor.Mask line)
            lock gate (fun () -> error.WriteLine ($"[{redactor.Mask stageName}] {clean}"))

        member _.OnWriteLine line =
            if not quietCommand then
                let clean = RenderFormatting.stripAnsi (redactor.Mask line)
                lock gate (fun () -> output.WriteLine (clean))

        member _.OnAnnotation ann =
            let formatted = RenderFormatting.formatPlainAnnotation redactor ann

            lock gate (fun () ->
                match ann.Severity with
                | AnnotationSeverity.Notice -> output.WriteLine (formatted)
                | AnnotationSeverity.Warning
                | AnnotationSeverity.Error -> error.WriteLine (formatted))

        member _.RenderSummary summary =
            if not quietCommand && not summary.Timings.IsEmpty then
                let durCol = 10
                let outCol = 20
                let stgCol = max 12 (safeWidth - outCol - durCol - 4)

                lock gate (fun () ->
                    let header =
                        RenderFormatting.padRightColumns stgCol "Stage"
                        + "  "
                        + RenderFormatting.padRightColumns outCol "Outcome"
                        + "  "
                        + RenderFormatting.padLeftColumns durCol "Duration"

                    let ruleLine = String ('-', min safeWidth header.Length)
                    output.WriteLine (ruleLine)
                    output.WriteLine (header)
                    output.WriteLine (ruleLine)

                    for t in summary.Timings do
                        let indented =
                            String (' ', min 8 (t.Depth * 2))
                            + redactor.Mask t.Name

                        let stgCell = RenderFormatting.padRightColumns stgCol indented

                        let outCell = RenderFormatting.padRightColumns outCol (RenderFormatting.formatOutcomePlain redactor t.Outcome)

                        let durCell = RenderFormatting.padLeftColumns durCol (RenderFormatting.formatDuration t.Elapsed)

                        output.WriteLine ($"{stgCell}  {outCell}  {durCell}")

                    output.WriteLine (ruleLine))

        member _.Dispose() = ()

[<Sealed>]
type internal GitHubActionsRenderer(output: TextWriter, error: TextWriter, redactor: Redactor, stepSummaryPath: string option, quietCommand: bool) =
    static let utf8NoBom = UTF8Encoding (false)
    let gate = obj ()
    let openGroups = HashSet<string>(StringComparer.Ordinal)

    let appendStepSummary (summary: StageRunSummary) : unit =
        match stepSummaryPath with
        | None -> ()
        | Some rawPath when String.IsNullOrWhiteSpace rawPath -> ()
        | Some summaryPath ->
            let sb = StringBuilder ()
            sb.Append ("### Build Summary\n\n") |> ignore

            sb.Append ("| Stage | Outcome | Duration |\n")
            |> ignore

            sb.Append ("|---|---|---:|\n") |> ignore

            for t in summary.Timings do
                let prefix =
                    if t.Depth > 0 then
                        String.replicate (min 4 t.Depth) "&nbsp;&nbsp;"
                    else
                        ""

                let stageCell =
                    prefix
                    + RenderFormatting.escapeMarkdownCell (redactor.Mask t.Name)

                let outcomeCell = RenderFormatting.escapeMarkdownCell (RenderFormatting.formatOutcomePlain redactor t.Outcome)

                let durCell = RenderFormatting.formatDuration t.Elapsed

                sb.Append ($"| {stageCell} | {outcomeCell} | {durCell} |\n")
                |> ignore

            sb.Append ('\n') |> ignore
            let payloadBytes = utf8NoBom.GetBytes (sb.ToString ())

            try
                let existingBytes =
                    if File.Exists summaryPath then
                        FileInfo(summaryPath).Length
                    else
                        0L

                if existingBytes + int64 payloadBytes.Length > RenderFormatting.MaxGitHubStepSummaryBytes then
                    let totalStr = (existingBytes + int64 payloadBytes.Length).ToString(CultureInfo.InvariantCulture)
                    let maxStr = RenderFormatting.MaxGitHubStepSummaryBytes.ToString (CultureInfo.InvariantCulture)

                    lock gate (fun () ->
                        error.WriteLine (
                            $"Warning: Skipping GITHUB_STEP_SUMMARY append because size ({totalStr} bytes) would exceed {maxStr} bytes."
                        ))
                else
                    let parentDir = Path.GetDirectoryName (summaryPath)

                    if
                        not (String.IsNullOrEmpty parentDir)
                        && not (Directory.Exists parentDir)
                    then
                        Directory.CreateDirectory (parentDir) |> ignore

                    use fs = new FileStream (summaryPath, FileMode.Append, FileAccess.Write, FileShare.Read)

                    fs.Write (payloadBytes, 0, payloadBytes.Length)
                    fs.Flush ()
            with
            | :? IOException as ioEx ->
                lock gate (fun () -> error.WriteLine ($"Warning: Failed to write GITHUB_STEP_SUMMARY: {redactor.Mask ioEx.Message}"))
            | :? UnauthorizedAccessException as uaEx ->
                lock gate (fun () -> error.WriteLine ($"Warning: Failed to write GITHUB_STEP_SUMMARY: {redactor.Mask uaEx.Message}"))

    interface IRunRenderer with
        member _.AllowPty = false, ValueNone

        member _.OnStageStart stageName depth mode =
            if
                not quietCommand
                && depth = 0
                && mode <> QuietOutput
                && mode <> SilentOutput
            then
                lock gate (fun () ->
                    if openGroups.Add (stageName) then
                        output.WriteLine ($"::group::{RenderFormatting.escapeGhaData (redactor.Mask stageName)}"))

        member _.OnStageComplete report depth _ =
            lock gate (fun () ->
                if depth = 0 && openGroups.Remove (report.Name) then
                    output.WriteLine ("::endgroup::")

                if report.Outcome = StageOutcome.Failed then
                    for fk in report.Failures do
                        let ann =
                            Annotation.error (RenderFormatting.formatFailureSummary redactor fk)
                            |> Annotation.withTitle report.Name

                        output.WriteLine (RenderFormatting.formatGhaAnnotation redactor ann))

        member _.OnStageBypassed _ _ _ = ()
        member _.OnStreamChunk _ _ _ = ()

        member _.OnStageStreamLine stageName stream inParallel line =
            if not quietCommand then
                let masked = redactor.Mask line

                let formatted =
                    if inParallel then
                        $"[{redactor.Mask stageName}] {masked}"
                    else
                        masked

                lock gate (fun () ->
                    match stream with
                    | Out -> output.WriteLine (formatted)
                    | Err -> error.WriteLine (formatted))

        member _.OnCapturedFailureLine stageName _ line =
            lock gate (fun () -> error.WriteLine ($"[{redactor.Mask stageName}] {redactor.Mask line}"))

        member _.OnWriteLine line =
            if not quietCommand then
                lock gate (fun () -> output.WriteLine (redactor.Mask line))

        member _.OnAnnotation ann =
            let formatted = RenderFormatting.formatGhaAnnotation redactor ann
            lock gate (fun () -> output.WriteLine (formatted))

        member _.RenderSummary summary =
            lock gate (fun () ->
                if openGroups.Count > 0 then
                    for _ in openGroups do
                        output.WriteLine ("::endgroup::")

                    openGroups.Clear ())

            appendStepSummary summary

        member _.Dispose() = ()

[<NoEquality; NoComparison>]
type private StageTerminalSlot = { StatusSignal: Signal<TaskStatus.State>; MountedStatus: Mounted }

[<Sealed>]
type internal TerminalRenderer
    (
        host: BuildHost,
        output: TextWriter,
        error: TextWriter,
        redactor: Redactor,
        width: int,
        allowPty: bool,
        capabilities: Capabilities,
        quietCommand: bool
    ) =
    let writeGate = obj ()
    let safeWidth = max 40 width

    let ptyDims =
        if allowPty then
            true, ValueSome (safeWidth, 24)
        else
            false, ValueNone

    let slots = Dictionary<string, Queue<StageTerminalSlot>>(StringComparer.Ordinal)

    let statusStyle (st: TaskStatus.State) : Declaration list =
        match st with
        | TaskStatus.Success -> [ Foreground (Rgb 0x22C55E) ]
        | TaskStatus.Failure -> [ Foreground (Rgb 0xEF4444); Attributes Attributes.Bold ]
        | TaskStatus.Cancelled -> [ Foreground (Rgb 0xEAB308) ]
        | _ -> [ Foreground (Rgb 0x38BDF8) ]

    let outcomeDeclarations (outcome: StageOutcome) : Declaration list =
        match outcome with
        | StageOutcome.Succeeded -> [ Foreground (Rgb 0x22C55E) ]
        | StageOutcome.Cached _ -> [ Foreground (Rgb 0x38BDF8) ]
        | StageOutcome.Skipped _ -> [ Foreground (Rgb 0xEAB308); Attributes Attributes.Dim ]
        | StageOutcome.Failed -> [ Foreground (Rgb 0xEF4444); Attributes Attributes.Bold ]
        | StageOutcome.Cancelled -> [ Foreground (Rgb 0xEAB308) ]

    let outcomeToTaskState (outcome: StageOutcome) : TaskStatus.State =
        match outcome with
        | StageOutcome.Succeeded
        | StageOutcome.Cached _
        | StageOutcome.Skipped _ -> TaskStatus.Success
        | StageOutcome.Failed -> TaskStatus.Failure
        | StageOutcome.Cancelled -> TaskStatus.Cancelled

    interface IRunRenderer with
        member _.AllowPty = ptyDims

        member _.OnStageStart stageName depth mode =
            let maskedStageName = redactor.Mask stageName

            if not host.IsDisposed then
                host.PostToGraph (fun () ->
                    let sigState = createSignal TaskStatus.Spinner

                    let mounted = View.mount host.Graph (fun () -> TaskStatus.create [] statusStyle 4 (fun () -> 0) (fun () -> sigState.Value))

                    let mutable queue = Unchecked.defaultof<Queue<StageTerminalSlot>>

                    if not (slots.TryGetValue (maskedStageName, &queue)) then
                        queue <- System.Collections.Generic.Queue<StageTerminalSlot>()
                        slots[maskedStageName] <- queue

                    queue.Enqueue ({ StatusSignal = sigState; MountedStatus = mounted }))

            if
                not quietCommand
                && mode <> SilentOutput
                && mode <> QuietOutput
                && mode <> CaptureOutput
            then
                let indent = String (' ', min 8 (depth * 2))

                let clippedName = RenderFormatting.elideColumns (max 8 (safeWidth - indent.Length - 2)) maskedStageName

                lock writeGate (fun () -> output.WriteLine ($"{indent}\u001b[1;36m▸\u001b[0m \u001b[1m{clippedName}\u001b[0m"))

        member _.OnStageComplete report _ _ =
            let maskedStageName = redactor.Mask report.Name

            if not host.IsDisposed then
                host.PostToGraph (fun () ->
                    let mutable queue = Unchecked.defaultof<Queue<StageTerminalSlot>>

                    if
                        slots.TryGetValue (maskedStageName, &queue)
                        && queue.Count > 0
                    then
                        let slot = queue.Dequeue ()
                        slot.StatusSignal.Value <- outcomeToTaskState report.Outcome
                        View.dispose slot.MountedStatus

                        if queue.Count = 0 then
                            slots.Remove (maskedStageName) |> ignore)

            if
                report.Outcome = StageOutcome.Failed
                && not report.Failures.IsEmpty
            then
                lock writeGate (fun () ->
                    for fk in report.Failures do
                        error.WriteLine ($"\u001b[31m[{maskedStageName}] {RenderFormatting.formatFailureSummary redactor fk}\u001b[0m"))

        member _.OnStageBypassed report depth mode =
            if
                not quietCommand
                && mode <> SilentOutput
                && mode <> QuietOutput
            then
                let indent = String (' ', min 8 (depth * 2))
                let badge = RenderFormatting.formatOutcomeTerminal redactor report.Outcome

                let clipped = RenderFormatting.elideColumns (max 8 (safeWidth - indent.Length)) $"{redactor.Mask report.Name} ({badge})"

                lock writeGate (fun () -> output.WriteLine ($"{indent}\u001b[2m{clipped}\u001b[0m"))

        member _.OnStreamChunk _ _ _ = ()

        member _.OnStageStreamLine stageName stream inParallel line =
            if not quietCommand then
                let masked = redactor.Mask line

                let formatted =
                    if inParallel then
                        $"[{redactor.Mask stageName}] {masked}"
                    else
                        masked

                lock writeGate (fun () ->
                    match stream with
                    | Out -> output.WriteLine (formatted)
                    | Err -> error.WriteLine (formatted))

        member _.OnCapturedFailureLine stageName stream line =
            let masked = redactor.Mask line
            let prefix = $"[{redactor.Mask stageName}] "

            lock writeGate (fun () ->
                match stream with
                | Out -> output.WriteLine (prefix + masked)
                | Err -> error.WriteLine (prefix + masked))

        member _.OnWriteLine line =
            if not quietCommand then
                lock writeGate (fun () -> output.WriteLine (redactor.Mask line))

        member _.OnAnnotation ann =
            let formatted = RenderFormatting.formatPlainAnnotation redactor ann

            lock writeGate (fun () ->
                match ann.Severity with
                | AnnotationSeverity.Notice -> output.WriteLine ($"\u001b[36m{formatted}\u001b[0m")
                | AnnotationSeverity.Warning -> error.WriteLine ($"\u001b[33m{formatted}\u001b[0m")
                | AnnotationSeverity.Error -> error.WriteLine ($"\u001b[31m{formatted}\u001b[0m"))

        member _.RenderSummary summary =
            if
                not quietCommand
                && not summary.Timings.IsEmpty
                && not host.IsDisposed
            then
                let items = List.toArray summary.Timings
                let visibleRows = max 1 items.Length
                let tableHeight = 1 + visibleRows
                let durWidth = 12
                let outWidth = 22
                let stgWidth = max 16 (safeWidth - outWidth - durWidth)
                let totalTableWidth = min safeWidth (stgWidth + outWidth + durWidth)
                let adjustedStgWidth = max 8 (totalTableWidth - outWidth - durWidth)

                let columns: TableColumn<StageTiming>[] =
                    [| { Header = "Stage"
                         Width = Cells adjustedStgWidth
                         Text =
                           fun row ->
                               let indented =
                                   String (' ', min 8 (row.Depth * 2))
                                   + redactor.Mask row.Name

                               RenderFormatting.elideColumns (max 1 (adjustedStgWidth - 1)) indented
                         Style = fun _ _ -> [] }
                       { Header = "Outcome"
                         Width = Cells outWidth
                         Text =
                           fun row ->
                               let lbl = RenderFormatting.formatOutcomeTerminal redactor row.Outcome
                               RenderFormatting.elideColumns (max 1 (outWidth - 1)) lbl
                         Style = fun _ row -> outcomeDeclarations row.Outcome }
                       { Header = "Duration"
                         Width = Cells durWidth
                         Text = fun row -> RenderFormatting.padLeftColumns durWidth (RenderFormatting.formatDuration row.Elapsed)
                         Style = fun _ _ -> [ Attributes Attributes.Dim ] } |]

                let renderedTable =
                    host.RunOnGraph (fun () ->
                        let table =
                            Table.create
                                [ Width (Cells totalTableWidth); Height (Cells tableHeight); ScrollbarVisibility ScrollbarVisibility.Hidden ]
                                [ Attributes Attributes.Bold ]
                                []
                                []
                                (fun _ _ -> ())

                        Table.update columns visibleRows items 0 0 table
                        |> ignore

                        let mounted = View.mount host.Graph (fun () -> table.Root)

                        try
                            let capacity = max 256 (totalTableWidth * tableHeight * 64)

                            let offscreenCapabilities = { Colors = capabilities.Colors; SynchronizedOutput = false }

                            let renderer = Renderer.create totalTableWidth tableHeight capacity offscreenCapabilities

                            Layout.render mounted renderer.Back
                            Renderer.encode renderer |> ignore
                            Renderer.commit renderer
                            RenderFormatting.renderFrameRowsInline offscreenCapabilities renderer.Back
                        finally
                            View.dispose mounted)

                lock writeGate (fun () -> output.Write (renderedTable))

        member _.Dispose() =
            if not host.IsDisposed then
                try
                    host.RunOnGraph (fun () ->
                        for KeyValue (_, queue) in slots do
                            for slot in queue do
                                View.dispose slot.MountedStatus

                        slots.Clear ())
                with :? ObjectDisposedException ->
                    ()

module private ObserverMasking =
    let maskFailureKind (redactor: Redactor) (failure: FailureKind) : FailureKind =
        match failure with
        | FailureKind.ExitCode (cmdText, code, captureOpt) ->
            let maskedCapture =
                match captureOpt with
                | ValueSome cap -> ValueSome { ExitCode = cap.ExitCode; Stdout = redactor.Mask cap.Stdout; Stderr = redactor.Mask cap.Stderr }
                | ValueNone -> ValueNone

            FailureKind.ExitCode (redactor.Mask cmdText, code, maskedCapture)
        | FailureKind.StartFailed (cmdText, msg) -> FailureKind.StartFailed (redactor.Mask cmdText, redactor.Mask msg)
        | FailureKind.TimedOut (lbl, budget) -> FailureKind.TimedOut (redactor.Mask lbl, budget)
        | FailureKind.DecodeError (cmdText, msg, rawStdout) ->
            FailureKind.DecodeError (redactor.Mask cmdText, redactor.Mask msg, redactor.Mask rawStdout)
        | FailureKind.Reported msg -> FailureKind.Reported (redactor.Mask msg)
        | FailureKind.ExceptionRaised ex ->
            if isNull ex || isNull ex.Message then
                FailureKind.ExceptionRaised ex
            else
                let maskedMsg = redactor.Mask ex.Message

                if String.Equals (maskedMsg, ex.Message, StringComparison.Ordinal) then
                    FailureKind.ExceptionRaised ex
                else
                    FailureKind.ExceptionRaised (Exception (maskedMsg))

    let rec maskScopeReport (redactor: Redactor) (report: ScopeReport) : ScopeReport =
        let maskedOutcome =
            match report.Outcome with
            | StageOutcome.Skipped (ValueSome reason) -> StageOutcome.Skipped (ValueSome (redactor.Mask reason))
            | other -> other

        { Name = redactor.Mask report.Name
          Outcome = maskedOutcome
          Propagates = report.Propagates
          Elapsed = report.Elapsed
          Failures =
            report.Failures
            |> List.map (maskFailureKind redactor)
          Nested =
            report.Nested
            |> List.map (maskScopeReport redactor) }

[<NoEquality; NoComparison>]
type private PtyStageStreamState = { Decoder: Decoder; Path: string list; Buffer: StringBuilder }

[<Sealed>]
type internal ObservingRunRenderer(inner: IRunRenderer, observer: IRunObserver, redactor: Redactor) =
    static let utf8NoBom = UTF8Encoding (encoderShouldEmitUTF8Identifier = false, throwOnInvalidBytes = false)
    let gate = obj ()
    let activeStack = ResizeArray<string>()
    let ptyStates = Dictionary<string, PtyStageStreamState>(StringComparer.Ordinal)

    let resolvePathForStageLocked (maskedStage: string) : string list =
        let mutable foundIdx = -1
        let mutable i = activeStack.Count - 1

        while i >= 0 && foundIdx < 0 do
            if String.Equals (activeStack[i], maskedStage, StringComparison.Ordinal) then
                foundIdx <- i

            i <- i - 1

        if foundIdx >= 0 then
            [ for j = 0 to foundIdx do
                  activeStack[j] ]
        elif activeStack.Count = 0 then
            [ maskedStage ]
        else
            [ for j = 0 to activeStack.Count - 1 do
                  activeStack[j] ]
            @ [ maskedStage ]

    let drainThroughLineBreakLocked (buf: StringBuilder) : string voption =
        let mutable lastBreak = -1
        let mutable i = buf.Length - 1

        while i >= 0 && lastBreak < 0 do
            let ch = buf[i]

            if ch = '\n' || ch = '\r' then
                lastBreak <- i

            i <- i - 1

        if lastBreak < 0 then
            ValueNone
        else
            let len = lastBreak + 1
            let segment = buf.ToString (0, len)
            buf.Remove (0, len) |> ignore
            ValueSome (redactor.Mask segment)

    let flushPtyStageLocked (rawStageName: string) : (string list * string) voption =
        let mutable state = Unchecked.defaultof<PtyStageStreamState>

        if ptyStates.TryGetValue (rawStageName, &state) then
            ptyStates.Remove (rawStageName) |> ignore
            let chars = Array.zeroCreate<char> 4
            let written = state.Decoder.GetChars (Array.empty, 0, 0, chars, 0, true)

            if written > 0 then
                state.Buffer.Append (chars, 0, written) |> ignore

            if state.Buffer.Length > 0 then
                let remaining = state.Buffer.ToString ()
                state.Buffer.Clear () |> ignore
                ValueSome (state.Path, redactor.Mask remaining)
            else
                ValueNone
        else
            ValueNone

    interface IRunRenderer with
        member _.AllowPty = inner.AllowPty

        member _.OnStageStart stageName depth mode =
            inner.OnStageStart stageName depth mode
            let maskedName = redactor.Mask stageName

            let path =
                lock gate (fun () ->
                    while activeStack.Count > max 0 depth do
                        activeStack.RemoveAt (activeStack.Count - 1)

                    activeStack.Add (maskedName)
                    List.ofSeq activeStack)

            observer.OnStageStarted (path, mode)

        member _.OnStageComplete report depth mode =
            inner.OnStageComplete report depth mode
            let maskedReport = ObserverMasking.maskScopeReport redactor report

            let trailingPty, path =
                lock gate (fun () ->
                    let flushed = flushPtyStageLocked report.Name

                    while activeStack.Count > max 0 depth do
                        activeStack.RemoveAt (activeStack.Count - 1)

                    let parentPath = List.ofSeq activeStack
                    flushed, parentPath @ [ maskedReport.Name ])

            match trailingPty with
            | ValueSome (ptyPath, text) when text.Length > 0 -> observer.OnStageOutput (ptyPath, StdStream.Out, text)
            | _ -> ()

            observer.OnStageCompleted (path, maskedReport)

        member _.OnStageBypassed report depth mode =
            inner.OnStageBypassed report depth mode
            let maskedReport = ObserverMasking.maskScopeReport redactor report

            let path =
                lock gate (fun () ->
                    while activeStack.Count > max 0 depth do
                        activeStack.RemoveAt (activeStack.Count - 1)

                    (List.ofSeq activeStack) @ [ maskedReport.Name ])

            observer.OnStageCompleted (path, maskedReport)

        member _.OnStreamChunk stageName kind bytes =
            inner.OnStreamChunk stageName kind bytes

            match kind with
            | SubprocessOutputKind.TerminalOutput ->
                if not (isNull bytes) && bytes.Length > 0 then
                    let maskedStage = redactor.Mask stageName

                    let path, readyOpt =
                        lock gate (fun () ->
                            let path = resolvePathForStageLocked maskedStage
                            let mutable state = Unchecked.defaultof<PtyStageStreamState>

                            if not (ptyStates.TryGetValue (stageName, &state)) then
                                state <- { Decoder = utf8NoBom.GetDecoder (); Path = path; Buffer = StringBuilder () }
                                ptyStates[stageName] <- state

                            let maxChars = utf8NoBom.GetMaxCharCount (bytes.Length)
                            let chars = Array.zeroCreate<char> maxChars
                            let written = state.Decoder.GetChars (bytes, 0, bytes.Length, chars, 0, false)

                            if written > 0 then
                                state.Buffer.Append (chars, 0, written) |> ignore

                            path, drainThroughLineBreakLocked state.Buffer)

                    match readyOpt with
                    | ValueSome maskedText when maskedText.Length > 0 -> observer.OnStageOutput (path, StdStream.Out, maskedText)
                    | _ -> ()
            | SubprocessOutputKind.StandardOutput
            | SubprocessOutputKind.StandardError ->
                let flushedOpt = lock gate (fun () -> flushPtyStageLocked stageName)

                match flushedOpt with
                | ValueSome (ptyPath, text) when text.Length > 0 -> observer.OnStageOutput (ptyPath, StdStream.Out, text)
                | _ -> ()

        member _.OnStageStreamLine stageName stream inParallel line =
            inner.OnStageStreamLine stageName stream inParallel line
            let maskedStage = redactor.Mask stageName

            let shouldEmit, path =
                lock gate (fun () ->
                    let isPtyOut =
                        (stream = StdStream.Out
                         && ptyStates.ContainsKey stageName)

                    not isPtyOut, resolvePathForStageLocked maskedStage)

            if shouldEmit then
                let maskedLine = redactor.Mask (if isNull line then "" else line)
                observer.OnStageOutput (path, stream, maskedLine + "\n")

        member _.OnCapturedFailureLine stageName stream line =
            inner.OnCapturedFailureLine stageName stream line
            let maskedStage = redactor.Mask stageName
            let path = lock gate (fun () -> resolvePathForStageLocked maskedStage)
            let maskedLine = redactor.Mask (if isNull line then "" else line)
            observer.OnStageOutput (path, stream, maskedLine + "\n")

        member _.OnWriteLine line =
            inner.OnWriteLine line

            let pendingFlushes, path =
                lock gate (fun () ->
                    let keys = Seq.toArray ptyStates.Keys
                    let flushed = ResizeArray<string list * string>()

                    for k in keys do
                        match flushPtyStageLocked k with
                        | ValueSome pair -> flushed.Add pair
                        | ValueNone -> ()

                    flushed.ToArray (), List.ofSeq activeStack)

            for ptyPath, text in pendingFlushes do
                if text.Length > 0 then
                    observer.OnStageOutput (ptyPath, StdStream.Out, text)

            let maskedLine = redactor.Mask (if isNull line then "" else line)
            observer.OnStageOutput (path, StdStream.Out, maskedLine + "\n")

        member _.OnAnnotation ann =
            inner.OnAnnotation ann
            let path = lock gate (fun () -> List.ofSeq activeStack)
            observer.OnAnnotation (path, StepRuntime.maskAnnotation redactor ann)

        member _.RenderSummary summary =
            inner.RenderSummary summary

        member _.Dispose() =
            let pendingFlushes =
                lock gate (fun () ->
                    let keys = Seq.toArray ptyStates.Keys
                    let flushed = ResizeArray<string list * string>()

                    for k in keys do
                        match flushPtyStageLocked k with
                        | ValueSome pair -> flushed.Add pair
                        | ValueNone -> ()

                    ptyStates.Clear ()
                    activeStack.Clear ()
                    flushed.ToArray ())

            for ptyPath, text in pendingFlushes do
                if text.Length > 0 then
                    observer.OnStageOutput (ptyPath, StdStream.Out, text)

            inner.Dispose ()
