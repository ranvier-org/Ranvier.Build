namespace Ranvier.Build.Tui

open System
open System.Globalization
open System.Runtime.InteropServices
open System.Text
open Ranvier.Terminal

/// Snapshot of process resource consumption and host metadata displayed in the TUI status bar.
type SystemTelemetry =
    {
        /// Normalized process CPU utilization percentage across logical processors (<c>0.0</c> to <c>100.0</c>), or <c>ValueNone</c> when unavailable.
        CpuPercent: float voption
        /// Process physical working set in bytes.
        WorkingSetBytes: int64
        /// Human-readable working set label formatted in <c>MB</c> or <c>GB</c> under invariant culture.
        MemoryLabel: string
        /// Runtime identifier describing the active operating system and architecture (for example <c>"win-x64"</c>).
        OsRid: string
        /// Unelided working directory configured on the sampler.
        WorkDir: string
        /// CLI or package version label configured on the sampler.
        VersionLabel: string
    }

module private TelemetryFormatting =
    [<Literal>]
    let BytesPerMegabyte = 1_048_576.0

    [<Literal>]
    let BytesPerGigabyte = 1_073_741_824.0

    [<Literal>]
    let OneGigabyteBytes = 1_073_741_824L

    let sanitizeSingleLine (text: string) : string =
        if String.IsNullOrEmpty text then
            ""
        else
            text.Replace("\r\n", " ").Replace('\r', ' ').Replace('\n', ' ')

    let formatMemoryLabel (bytes: int64) : string =
        let clamped = max 0L bytes

        if clamped = 0L then
            "0 MB"
        elif clamped >= OneGigabyteBytes then
            let gb = float clamped / BytesPerGigabyte
            gb.ToString ("0.0", CultureInfo.InvariantCulture)
            + " GB"
        else
            let mb = max 1L (int64 (Math.Round (float clamped / BytesPerMegabyte)))
            mb.ToString (CultureInfo.InvariantCulture) + " MB"

    let tryReadCpuTotalTime () : TimeSpan voption =
        try
            ValueSome Environment.CpuUsage.TotalTime
        with _ ->
            ValueNone

    let elideSuffixGlyphs (maxCols: int) (text: string) : string =
        if maxCols <= 0 || String.IsNullOrEmpty text then
            ""
        elif maxCols = 1 then
            "…"
        else
            let run = TextRun.prepare text

            if run.Width <= maxCols then
                text
            else
                let budget = maxCols - 1
                let mutable used = 0
                let mutable idx = run.Glyphs.Length - 1
                let mutable startIdx = run.Glyphs.Length
                let mutable keepScanning = true

                while idx >= 0 && keepScanning do
                    let g = run.Glyphs[idx]
                    let gCols = max 0 g.Columns

                    if used + gCols <= budget then
                        used <- used + gCols
                        startIdx <- idx
                        idx <- idx - 1
                    else
                        keepScanning <- false

                let sb = StringBuilder ()
                sb.Append ('…') |> ignore

                for i = startIdx to run.Glyphs.Length - 1 do
                    let g = run.Glyphs[i]

                    if g.Columns > 0 then
                        sb.Append (g.Text) |> ignore

                sb.ToString ()

    let elidePrefixGlyphs (maxCols: int) (text: string) : string =
        if maxCols <= 0 || String.IsNullOrEmpty text then
            ""
        elif maxCols = 1 then
            "…"
        else
            let run = TextRun.prepare text

            if run.Width <= maxCols then
                text
            else
                let budget = maxCols - 1
                let sb = StringBuilder ()
                let mutable used = 0
                let mutable idx = 0
                let mutable keepScanning = true

                while idx < run.Glyphs.Length && keepScanning do
                    let g = run.Glyphs[idx]
                    let gCols = max 0 g.Columns

                    if used + gCols <= budget then
                        if g.Columns > 0 then
                            sb.Append (g.Text) |> ignore

                        used <- used + gCols
                        idx <- idx + 1
                    else
                        keepScanning <- false

                sb.Append('…').ToString()

    let elidePathColumns (maxCols: int) (path: string) : string =
        if maxCols <= 0 || String.IsNullOrEmpty path then
            ""
        else
            let clean = sanitizeSingleLine path
            let fullRun = TextRun.prepare clean

            if fullRun.Width <= maxCols then
                clean
            elif maxCols = 1 then
                "…"
            else
                let trimmed = clean.TrimEnd ('/', '\\')

                if String.IsNullOrEmpty trimmed then
                    elidePrefixGlyphs maxCols clean
                else
                    let lastSep = trimmed.LastIndexOfAny ([| '/'; '\\' |])

                    if lastSep < 0 then
                        elidePrefixGlyphs maxCols clean
                    else
                        let sep = string trimmed[lastSep]
                        let leaf = trimmed.Substring (lastSep + 1)
                        let leafRun = TextRun.prepare leaf

                        if 2 + leafRun.Width <= maxCols then
                            // Split path segments before leaf so we preserve as many trailing segments as fit,
                            // and include the root prefix (e.g. "C:/" or "/") when columns allow.
                            let prefixPart = trimmed.Substring (0, lastSep)
                            let rawSegments = prefixPart.Split ([| '/'; '\\' |], StringSplitOptions.None)

                            let isUnc = trimmed.StartsWith ("\\\\", StringComparison.Ordinal)

                            let rootPrefix =
                                if isUnc then
                                    ""
                                elif trimmed[0] = '/' || trimmed[0] = '\\' then
                                    sep
                                elif
                                    rawSegments.Length > 0
                                    && not (String.IsNullOrEmpty rawSegments[0])
                                then
                                    rawSegments[0] + sep
                                else
                                    ""

                            let firstMiddleIdx = if trimmed[0] = '/' || trimmed[0] = '\\' then 0 else 1

                            let mutable suffix = sep + leaf
                            let mutable segIdx = rawSegments.Length - 1
                            let mutable keepGrowing = true

                            while segIdx >= firstMiddleIdx && keepGrowing do
                                let seg = rawSegments[segIdx]

                                if String.IsNullOrEmpty seg then
                                    segIdx <- segIdx - 1
                                else
                                    let candidateSuffix = sep + seg + suffix
                                    let candidateWidth = (TextRun.prepare ("…" + candidateSuffix)).Width

                                    if candidateWidth <= maxCols then
                                        suffix <- candidateSuffix
                                        segIdx <- segIdx - 1
                                    else
                                        keepGrowing <- false

                            if not (String.IsNullOrEmpty rootPrefix) then
                                let withRoot = rootPrefix + "…" + suffix

                                if (TextRun.prepare withRoot).Width <= maxCols then
                                    withRoot
                                else
                                    "…" + suffix
                            else
                                "…" + suffix
                        elif 1 + leafRun.Width <= maxCols then
                            "…" + leaf
                        else
                            elideSuffixGlyphs maxCols leaf

/// Thread-safe sampler measuring process CPU percentage, working-set memory, and column-accurate path elision.
[<Sealed>]
type SystemTelemetrySampler(workDir: string, versionLabel: string, ?timeProvider: TimeProvider) =
    do
        if isNull workDir then
            raise (ArgumentNullException (nameof workDir))

        if isNull versionLabel then
            raise (ArgumentNullException (nameof versionLabel))

    let clock =
        match timeProvider with
        | Some tp when not (isNull (box tp)) -> tp
        | _ -> TimeProvider.System

    let osRid =
        let rid = RuntimeInformation.RuntimeIdentifier
        if String.IsNullOrWhiteSpace rid then "unknown" else rid

    let processorCount = float (max 1 Environment.ProcessorCount)
    let gate = obj ()
    let mutable lastTimestamp = clock.GetTimestamp ()
    let mutable lastCpuTime = TelemetryFormatting.tryReadCpuTotalTime ()
    let mutable lastCpuPercent: float voption = ValueNone

    /// Captures a point-in-time <see cref="T:Ranvier.Build.Tui.SystemTelemetry"/> snapshot.
    member _.Sample() : SystemTelemetry =
        let cpuPct =
            lock gate (fun () ->
                let nowTs = clock.GetTimestamp ()
                let wallDelta = clock.GetElapsedTime (lastTimestamp, nowTs)

                if wallDelta.TotalMilliseconds >= 1.0 then
                    let currentCpu = TelemetryFormatting.tryReadCpuTotalTime ()

                    match lastCpuTime, currentCpu with
                    | ValueSome prevCpu, ValueSome curCpu ->
                        let cpuDeltaSec = max 0.0 (curCpu - prevCpu).TotalSeconds
                        let denomSec = wallDelta.TotalSeconds * processorCount
                        let rawPct =
                            if denomSec > 0.0 then
                                (cpuDeltaSec / denomSec) * 100.0
                            else
                                0.0

                        let clamped =
                            if Double.IsNaN rawPct || Double.IsInfinity rawPct then
                                0.0
                            else
                                Math.Clamp (rawPct, 0.0, 100.0)

                        lastTimestamp <- nowTs
                        lastCpuTime <- ValueSome curCpu
                        lastCpuPercent <- ValueSome clamped
                    | _, curOpt ->
                        lastTimestamp <- nowTs
                        lastCpuTime <- curOpt
                        lastCpuPercent <- ValueNone

                lastCpuPercent)

        let workingSet = max 0L Environment.WorkingSet

        { CpuPercent = cpuPct
          WorkingSetBytes = workingSet
          MemoryLabel = TelemetryFormatting.formatMemoryLabel workingSet
          OsRid = osRid
          WorkDir = workDir
          VersionLabel = versionLabel }

    /// Elides <c>path</c> so its rendered terminal cell width never exceeds <c>maxCols</c>, preserving the trailing leaf segment when <c>maxCols</c> permits.
    static member ElidePath (maxCols: int) (path: string) : string =
        TelemetryFormatting.elidePathColumns maxCols path
