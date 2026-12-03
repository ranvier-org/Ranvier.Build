namespace Ranvier.Build.Tui

open System
open System.Buffers
open System.Collections
open System.Collections.Generic
open System.Diagnostics
open System.Globalization
open System.IO
open System.IO.Hashing
open System.Net.Sockets
open System.Text
open System.Threading
open System.Threading.Tasks
open Ranvier.Build
open Ranvier.Build.Wire
open Ranvier.Wire
open Ranvier.Wire.Thoth.Json.Core

/// Controls which external non-interactive CLI invocations attach to a running <see cref="T:Ranvier.Build.Tui.TuiBridgeServer"/>.
type TuiBridgePolicy =
    /// Forwards invocations only when an AI coding-agent marker variable is active and <c>RANVIER_BUILD_DISABLE_AI</c> is not enabled.
    | AiOnly
    /// Forwards all external non-interactive CLI invocations unless <c>RANVIER_BUILD_NO_TUI_BRIDGE</c> is enabled.
    | AllExternal
    /// Disables client-side socket forwarding completely.
    | Disabled

/// Classifies the origin and execution mode of a build run observed by the interactive TUI.
type RemoteRunOrigin =
    /// Initiated interactively inside the local TUI session.
    | LocalTui
    /// Forwarded from an AI coding agent and executed inside the TUI's warm <see cref="T:Ranvier.Build.BuildHost"/>.
    | BridgedAi
    /// Executed locally in the AI caller process because its entry fingerprint differed, streaming live telemetry to the TUI.
    | BridgedAiTelemetryOnly
    /// Forwarded from a non-AI external terminal under <see cref="F:Ranvier.Build.Tui.TuiBridgePolicy.AllExternal"/>.
    | BridgedExternal

/// Server-side handler receiving bridged execution requests and live telemetry streams from <see cref="T:Ranvier.Build.Tui.TuiBridgeServer"/>.
type ITuiBridgeHandler =
    /// Content hash fingerprint of the active TUI entry script or assembly compared against incoming <c>BridgeHello</c> frames.
    abstract EntryFingerprint: string
    /// Executes a bridged invocation inside the TUI's warm <see cref="T:Ranvier.Build.BuildHost"/>, streaming output chunks back to the caller.
    abstract BeginBridgedExecution:
        origin: RemoteRunOrigin *
        commandPath: string list *
        args: string[] *
        cwd: string *
        env: (string * string)[] *
        streamWriter: (StdStream -> string -> unit) *
        ct: CancellationToken ->
            Task<RunResult>
    /// Registers a telemetry-only external run when entry fingerprints differ and returns its assigned run identifier.
    abstract BeginTelemetryRun: origin: RemoteRunOrigin * commandSummary: string -> int64
    /// Invoked when a stage begins in a telemetry-only external run.
    abstract OnTelemetryStageStarted: runId: int64 * stagePath: string list -> unit
    /// Invoked when standard output or standard error text is emitted during a telemetry-only external run.
    abstract OnTelemetryOutput: runId: int64 * stagePath: string list * stream: StdStream * text: string -> unit
    /// Invoked when a stage completes in a telemetry-only external run.
    abstract OnTelemetryStageCompleted:
        runId: int64 * stagePath: string list * outcome: StageOutcome * elapsedMs: float * failures: string list -> unit
    /// Invoked when a telemetry-only external run finishes.
    abstract OnTelemetryRunCompleted: runId: int64 * exitCode: int * outcome: StageOutcome * elapsedMs: float -> unit

module internal BridgeHelpers =
    let utf8NoBom = UTF8Encoding (false)

    let envKeyComparer: StringComparer =
        if OperatingSystem.IsWindows () then
            StringComparer.OrdinalIgnoreCase
        else
            StringComparer.Ordinal

    let isEnabledEnvValue (rawOpt: string option) : bool =
        match rawOpt with
        | None -> false
        | Some raw when String.IsNullOrWhiteSpace raw -> false
        | Some raw ->
            let trimmed = raw.Trim ()

            not (
                String.Equals (trimmed, "0", StringComparison.OrdinalIgnoreCase)
                || String.Equals (trimmed, "false", StringComparison.OrdinalIgnoreCase)
                || String.Equals (trimmed, "no", StringComparison.OrdinalIgnoreCase)
                || String.Equals (trimmed, "off", StringComparison.OrdinalIgnoreCase)
            )

    let private knownProbeEnvKeys =
        [| "AGENT"
           "AI_AGENT"
           "CLAUDECODE"
           "CODEX_SANDBOX"
           "GEMINI_CLI"
           "CURSOR_TRACE_ID"
           "ANTIGRAVITY_AGENT"
           "RANVIER_BUILD_DISABLE_AI"
           "RANVIER_BUILD_NO_TUI_BRIDGE"
           "RANVIER_BUILD_RENDERER"
           "GITHUB_ACTIONS"
           "GITHUB_STEP_SUMMARY"
           "NO_COLOR"
           "CI"
           "TERM"
           "COLORTERM" |]

    let private isValidEnvKey (key: string) : bool =
        not (isNull key)
        && key.Length > 0
        && not (key.Contains '=')
        && not (key.Contains '\000')

    let isTransientOrProtectedSocketError (code: SocketError) : bool =
        match code with
        | SocketError.AccessDenied
        | SocketError.TryAgain
        | SocketError.WouldBlock
        | SocketError.InProgress
        | SocketError.AlreadyInProgress
        | SocketError.Interrupted
        | SocketError.TimedOut -> true
        | _ -> false

    let private collectMaskedSensitiveOptionPaths (cmd: CommandSchema) : HashSet<string> =
        let paths = HashSet<string>(StringComparer.Ordinal)

        let rec walk (prefix: string) (node: CommandSchema) =
            for opt in node.Options do
                if opt.Sensitive && opt.DefaultValue = Some "***" then
                    paths.Add (prefix + "/" + opt.Name) |> ignore

            for sub in node.Subcommands do
                walk (prefix + "/" + sub.Name) sub

        walk "" cmd
        paths

    let private registerParsedSensitiveTokens
        (rootCmd: System.CommandLine.RootCommand)
        (rootSchema: CommandSchema)
        (args: string[])
        (redactor: Redactor)
        (sensitiveAllFlags: HashSet<string>)
        (sensitiveValueFlags: HashSet<string>)
        : unit =
        let pr = rootCmd.Parse (args)

        let registerOptionSchema (sclCmd: System.CommandLine.Command) (optSchema: OptionSchema) =
            if optSchema.Sensitive then
                sensitiveAllFlags.Add (optSchema.Name) |> ignore

                for a in optSchema.Aliases do
                    sensitiveAllFlags.Add (a) |> ignore

                match optSchema.ValueKind with
                | InputValueKind.Boolean -> ()
                | _ ->
                    sensitiveValueFlags.Add (optSchema.Name) |> ignore

                    for a in optSchema.Aliases do
                        sensitiveValueFlags.Add (a) |> ignore

                for sclOpt in sclCmd.Options do
                    if String.Equals (sclOpt.Name, optSchema.Name, StringComparison.Ordinal) then
                        let optRes = pr.GetResult (sclOpt)

                        if not (isNull optRes) then
                            for tok in optRes.Tokens do
                                if not (String.IsNullOrWhiteSpace tok.Value) then
                                    redactor.Register (tok.Value)

        let registerArgumentSchema (sclCmd: System.CommandLine.Command) (argSchema: ArgumentSchema) =
            if argSchema.Sensitive then
                for sclArg in sclCmd.Arguments do
                    if String.Equals (sclArg.Name, argSchema.Name, StringComparison.Ordinal) then
                        let argRes = pr.GetResult (sclArg)

                        if not (isNull argRes) then
                            for tok in argRes.Tokens do
                                if not (String.IsNullOrWhiteSpace tok.Value) then
                                    redactor.Register (tok.Value)

        let rec walkPair (sclCmd: System.CommandLine.Command) (cmdSchema: CommandSchema) =
            for optSchema in cmdSchema.Options do
                registerOptionSchema sclCmd optSchema

            for argSchema in cmdSchema.Arguments do
                registerArgumentSchema sclCmd argSchema

            for subSchema in cmdSchema.Subcommands do
                // Single-stage root CLIs with extensions mirror options onto synthetic "default" subcommand as well as rootCmd.
                if
                    obj.ReferenceEquals (sclCmd, rootCmd)
                    && String.Equals (subSchema.Name, "default", StringComparison.Ordinal)
                then
                    for optSchema in subSchema.Options do
                        registerOptionSchema rootCmd optSchema

                    for argSchema in subSchema.Arguments do
                        registerArgumentSchema rootCmd argSchema

                for sclSub in sclCmd.Subcommands do
                    if String.Equals (sclSub.Name, subSchema.Name, StringComparison.Ordinal) then
                        walkPair sclSub subSchema

        walkPair (rootCmd :> System.CommandLine.Command) rootSchema

    let private trySplitInlineFlagValue (token: string) : struct (string * char * string) voption =
        if String.IsNullOrEmpty token || token[0] <> '-' then
            ValueNone
        else
            let eqIdx = token.IndexOf ('=')
            let colonIdx = token.IndexOf (':')

            let sepIdx =
                if eqIdx > 0 && colonIdx > 0 then min eqIdx colonIdx
                elif eqIdx > 0 then eqIdx
                elif colonIdx > 0 then colonIdx
                else -1

            if sepIdx > 0 then
                ValueSome (struct (token.Substring (0, sepIdx), token[sepIdx], token.Substring (sepIdx + 1)))
            else
                ValueNone

    let buildRedactedInvocationSummary
        (app: CliApp)
        (matchedCommandPath: string list)
        (rawArgsInput: string[])
        (envLookup: string -> string option)
        (onQueriedEnvValue: (string -> string -> unit) voption)
        : Redactor * string =
        let queriedSchemaEnvKeys = HashSet<string>(envKeyComparer)

        let schemaDoc =
            app.BuildSchema (
                envReader =
                    fun k ->
                        if isValidEnvKey k then
                            queriedSchemaEnvKeys.Add (k) |> ignore

                        let vOpt = envLookup k

                        match vOpt, onQueriedEnvValue with
                        | Some v, ValueSome record when isValidEnvKey k && not (isNull v) -> record k v
                        | _ -> ()

                        vOpt
            )

        let redactor = Redactor ()

        if queriedSchemaEnvKeys.Count > 0 then
            let activeSensitivePaths = collectMaskedSensitiveOptionPaths schemaDoc.Command

            if activeSensitivePaths.Count > 0 then
                let baselineDoc = app.BuildSchema (envReader = fun _ -> None)
                let baselineSensitivePaths = collectMaskedSensitiveOptionPaths baselineDoc.Command

                for envKey in queriedSchemaEnvKeys do
                    match envLookup envKey with
                    | Some envVal when not (String.IsNullOrWhiteSpace envVal) ->
                        let singleKeyDoc =
                            app.BuildSchema (
                                envReader =
                                    fun q ->
                                        if envKeyComparer.Equals (q, envKey) then
                                            Some envVal
                                        else
                                            None
                            )

                        let singlePaths = collectMaskedSensitiveOptionPaths singleKeyDoc.Command
                        let mutable flipsSensitive = false

                        for p in singlePaths do
                            if not (baselineSensitivePaths.Contains p) then
                                flipsSensitive <- true

                        if flipsSensitive then
                            redactor.Register (envVal)
                    | _ -> ()

        let sensitiveAllFlags = HashSet<string>(StringComparer.Ordinal)
        let sensitiveValueFlags = HashSet<string>(StringComparer.Ordinal)
        let rawArgs = if isNull rawArgsInput then Array.empty else rawArgsInput

        registerParsedSensitiveTokens app.RootCommand schemaDoc.Command rawArgs redactor sensitiveAllFlags sensitiveValueFlags

        let commandSummary =
            if rawArgs.Length > 0 then
                let maskedTokens = Array.zeroCreate<string> rawArgs.Length
                let mutable maskNext = false
                let mutable afterDoubleDash = false

                for i = 0 to rawArgs.Length - 1 do
                    let tok = if isNull rawArgs[i] then "" else rawArgs[i]

                    if
                        not afterDoubleDash
                        && String.Equals (tok, "--", StringComparison.Ordinal)
                    then
                        afterDoubleDash <- true
                        maskNext <- false
                        maskedTokens[i] <- "--"
                    elif maskNext then
                        maskNext <- false

                        if not (String.IsNullOrWhiteSpace tok) then
                            redactor.Register (tok)

                        maskedTokens[i] <- "***"
                    elif not afterDoubleDash then
                        match trySplitInlineFlagValue tok with
                        | ValueSome (struct (flagPart, sep, rhs)) when sensitiveAllFlags.Contains flagPart ->
                            if not (String.IsNullOrWhiteSpace rhs) then
                                redactor.Register (rhs)

                            maskedTokens[i] <- flagPart + string sep + "***"
                        | _ ->
                            if sensitiveValueFlags.Contains tok then
                                maskNext <- true
                                maskedTokens[i] <- redactor.Mask tok
                            else
                                maskedTokens[i] <- redactor.Mask tok
                    else
                        maskedTokens[i] <- redactor.Mask tok

                String.Join (" ", maskedTokens)
            elif not matchedCommandPath.IsEmpty then
                redactor.Mask (String.Join (" ", matchedCommandPath))
            else
                "default"

        redactor, commandSummary

    let prepareClientInvocation (request: CliInvocationRequest) : (string * string)[] * Redactor * string =
        let collected = Dictionary<string, string>(envKeyComparer)

        let envLookup =
            match request.EnvReader with
            | Some r -> r
            | None ->
                fun key ->
                    Environment.GetEnvironmentVariable key
                    |> Option.ofObj

        match request.EnvReader with
        | None ->
            for entry in Environment.GetEnvironmentVariables () do
                let de = unbox<DictionaryEntry> entry

                if not (isNull de.Key) && not (isNull de.Value) then
                    let k = string de.Key

                    if isValidEnvKey k then
                        collected[k] <- string de.Value
        | Some _ ->
            let probeKey (k: string) =
                if isValidEnvKey k then
                    match envLookup k with
                    | Some v when not (isNull v) -> collected[k] <- v
                    | _ -> ()

            for entry in Environment.GetEnvironmentVariables () do
                let de = unbox<DictionaryEntry> entry

                if not (isNull de.Key) then
                    probeKey (string de.Key)

            for i = 0 to knownProbeEnvKeys.Length - 1 do
                probeKey knownProbeEnvKeys[i]

            for k in request.App.EffectiveEnv.Keys do
                probeKey k

        let onQueried =
            if request.EnvReader.IsSome then
                ValueSome (fun (k: string) (v: string) -> collected[k] <- v)
            else
                ValueNone

        let redactor, commandSummary =
            buildRedactedInvocationSummary request.App request.MatchedCommandPath request.Args envLookup onQueried

        let pairs = Array.zeroCreate<string * string> collected.Count
        let mutable idx = 0

        for KeyValue (k, v) in collected do
            pairs[idx] <- (k, v)
            idx <- idx + 1

        Array.sortInPlaceWith (fun (ka, _) (kb, _) -> StringComparer.Ordinal.Compare (ka, kb)) pairs
        pairs, redactor, commandSummary

    let private looksLikeSensitiveFlagName (flag: string) : bool =
        not (String.IsNullOrEmpty flag)
        && flag[0] = '-'
        && (flag.Contains ("secret", StringComparison.OrdinalIgnoreCase)
            || flag.Contains ("token", StringComparison.OrdinalIgnoreCase)
            || flag.Contains ("key", StringComparison.OrdinalIgnoreCase)
            || flag.Contains ("password", StringComparison.OrdinalIgnoreCase)
            || flag.Contains ("passwd", StringComparison.OrdinalIgnoreCase))

    let formatFallbackCommandSummary (commandPath: string list) (args: string[]) : string =
        if not (isNull args) && args.Length > 0 then
            let masked = Array.zeroCreate<string> args.Length
            let mutable maskNext = false

            for i = 0 to args.Length - 1 do
                let tok = if isNull args[i] then "" else args[i]

                if maskNext then
                    maskNext <- false
                    masked[i] <- "***"
                else
                    match trySplitInlineFlagValue tok with
                    | ValueSome (struct (flagPart, sep, _)) when looksLikeSensitiveFlagName flagPart -> masked[i] <- flagPart + string sep + "***"
                    | _ ->
                        if looksLikeSensitiveFlagName tok then
                            maskNext <- true

                        masked[i] <- tok

            String.Join (" ", masked)
        elif not commandPath.IsEmpty then
            String.Join (" ", commandPath)
        else
            "default"

    let formatSecondsCompact (seconds: float) : string =
        let clamped =
            if Double.IsNaN seconds || Double.IsInfinity seconds then
                0.0
            else
                max 0.0 seconds

        if clamped < 60.0 then
            clamped.ToString ("0.0", CultureInfo.InvariantCulture)
            + "s"
        else
            let mins = int (clamped / 60.0)
            let secs = int (clamped - float (mins * 60))
            mins.ToString (CultureInfo.InvariantCulture)
            + "m"
            + secs.ToString ("00", CultureInfo.InvariantCulture)
            + "s"

    let formatMillisecondsCompact (ms: float) : string =
        let clamped =
            if Double.IsNaN ms || Double.IsInfinity ms then
                0.0
            else
                max 0.0 ms

        if clamped < 1000.0 then
            (int (Math.Round clamped)).ToString(CultureInfo.InvariantCulture)
            + "ms"
        else
            formatSecondsCompact (clamped / 1000.0)

    let formatFailureDiagnostic (redactor: Redactor) (fk: FailureKind) : string =
        match fk with
        | FailureKind.ExitCode (cmdText, code, captureOpt) ->
            let baseLine =
                "Command exited with code "
                + code.ToString (CultureInfo.InvariantCulture)
                + ": "
                + redactor.Mask cmdText

            match captureOpt with
            | ValueSome (cap: ProcCapture) when not (String.IsNullOrWhiteSpace cap.Stderr) ->
                baseLine
                + "\n"
                + redactor.Mask (cap.Stderr.TrimEnd ('\r', '\n'))
            | _ -> baseLine
        | FailureKind.StartFailed (cmdText, msg) ->
            "Failed to start '"
            + redactor.Mask cmdText
            + "': "
            + redactor.Mask msg
        | FailureKind.TimedOut (lbl, budget) ->
            "'"
            + redactor.Mask lbl
            + "' timed out after "
            + formatMillisecondsCompact budget.TotalMilliseconds
            + "."
        | FailureKind.DecodeError (cmdText, msg, _) ->
            "Failed to decode output of '"
            + redactor.Mask cmdText
            + "': "
            + redactor.Mask msg
        | FailureKind.Reported msg -> redactor.Mask (if isNull msg then "Stage failed." else msg)
        | FailureKind.ExceptionRaised ex ->
            let raw =
                if isNull ex || isNull ex.Message then
                    "Unhandled exception"
                else
                    ex.Message
            redactor.Mask raw

[<Sealed>]
type internal BridgeTextWriter(stream: StdStream, emit: StdStream -> string -> unit) as this =
    inherit TextWriter()
    do this.NewLine <- "\n"

    override _.Encoding = BridgeHelpers.utf8NoBom

    override _.Write(value: char) =
        emit stream (string value)

    override _.Write(value: string | null) =
        if not (String.IsNullOrEmpty value) then
            emit stream value

    override _.Write(buffer: char[], index: int, count: int) =
        if not (isNull buffer) && count > 0 then
            emit stream (System.String (buffer, index, count))

    override _.WriteLine(value: string | null) =
        let text = if isNull value then "" else value
        emit stream (text + "\n")

    override _.WriteLine() =
        emit stream "\n"

type internal BridgeHello =
    { FormatVersion: int
      EntryFingerprint: string
      IsAi: bool
      CommandPath: string list
      Args: string[]
      CommandSummary: string option
      Cwd: string
      Env: (string * string)[] }

type internal BridgeMode =
    | ExecuteInTui
    | TelemetryOnly of runId: int64

type internal BridgeWelcome = { FormatVersion: int; Mode: BridgeMode }

type internal BridgeStageEvent =
    | StageStarted of stagePath: string list
    | StageOutput of stagePath: string list * stream: StdStream * text: string
    | StageCompleted of stagePath: string list * outcome: StageOutcome * elapsedMs: float * failures: string list

type internal BridgeEventPayload =
    | StageEvent of BridgeStageEvent
    | OutputChunk of stream: StdStream * text: string
    | Completed of exitCode: int * outcome: StageOutcome * elapsedMs: float * timings: StageTiming list
    | Ack

type internal BridgeEvent = { FormatVersion: int; Payload: BridgeEventPayload }

module internal BridgeWire =
    [<Literal>]
    let CurrentFormatVersion = 1

    let private validateFormatVersion (docName: string) (getActual: 'T -> int) (decoder: Decoder<'T>) : Decoder<'T> =
        decoder
        |> Decode.andThen (fun doc ->
            let actual = getActual doc

            if actual = CurrentFormatVersion then
                Decode.succeed doc
            else
                Decode.fail (
                    "Unsupported "
                    + docName
                    + " formatVersion "
                    + actual.ToString (CultureInfo.InvariantCulture)
                    + " (expected "
                    + CurrentFormatVersion.ToString (CultureInfo.InvariantCulture)
                    + ")."
                ))

    let private onTagCase (tag: string) (encoded: IEncodable) : IEncodable =
        Encode.object [ tag, encoded ]

    let private onTagVariantDecoder (cases: (string * Decoder<'T>) list) : Decoder<'T> =
        let decoderMap = Map.ofList cases

        Decode.keys
        |> Decode.andThen (fun keys ->
            match keys with
            | [ tag ] ->
                match Map.tryFind tag decoderMap with
                | Some innerDecoder -> Decode.field tag innerDecoder
                | None -> Decode.fail ("Unrecognized bridge variant tag \"" + tag + "\".")
            | other ->
                let found =
                    other
                    |> List.map (fun k -> "\"" + k + "\"")
                    |> String.concat ", "

                Decode.fail ("Expected single variant tag key, found: " + found))

    let private encodeStringList (xs: string list) : IEncodable =
        Encode.list [ for x in xs -> Encode.string x ]

    let private stdStreamCodec: Codec<StdStream> =
        let encode =
            function
            | StdStream.Out -> Encode.string "out"
            | StdStream.Err -> Encode.string "err"

        let decode =
            Decode.string
            |> Decode.andThen (function
                | "out" -> Decode.succeed StdStream.Out
                | "err" -> Decode.succeed StdStream.Err
                | other -> Decode.fail ("Unrecognized StdStream '" + other + "'."))

        Codec.create encode decode

    let private cacheHitSourceCodec: Codec<CacheHitSource> =
        let encode =
            function
            | MemoryCache -> onTagCase "memory" Encode.nil
            | DiskCache -> onTagCase "disk" Encode.nil

        let decode =
            onTagVariantDecoder
                [ "memory", Decode.unit |> Decode.map (fun () -> MemoryCache); "disk", Decode.unit |> Decode.map (fun () -> DiskCache) ]

        Codec.create encode decode

    let private stageOutcomeCodec: Codec<StageOutcome> =
        let voptionStringCodec =
            Codec.lossyOption Codec.string
            |> Codec.map
                (function
                | Some s -> ValueSome s
                | None -> ValueNone)
                (function
                 | ValueSome s -> Some s
                 | ValueNone -> None)

        let encode =
            function
            | StageOutcome.Succeeded -> onTagCase "succeeded" Encode.nil
            | StageOutcome.Cached src -> onTagCase "cached" (cacheHitSourceCodec.Encoder src)
            | StageOutcome.Skipped reason -> onTagCase "skipped" (voptionStringCodec.Encoder reason)
            | StageOutcome.Failed -> onTagCase "failed" Encode.nil
            | StageOutcome.Cancelled -> onTagCase "cancelled" Encode.nil

        let decode =
            onTagVariantDecoder
                [ "succeeded",
                  Decode.unit
                  |> Decode.map (fun () -> StageOutcome.Succeeded)
                  "cached",
                  cacheHitSourceCodec.Decoder
                  |> Decode.map StageOutcome.Cached
                  "skipped",
                  voptionStringCodec.Decoder
                  |> Decode.map StageOutcome.Skipped
                  "failed",
                  Decode.unit
                  |> Decode.map (fun () -> StageOutcome.Failed)
                  "cancelled",
                  Decode.unit
                  |> Decode.map (fun () -> StageOutcome.Cancelled) ]

        Codec.create encode decode

    let private stageTimingCodec: Codec<StageTiming> =
        let encode (v: StageTiming) =
            Encode.object
                [ "name", Encode.string v.Name
                  "depth", Encode.int v.Depth
                  "elapsedMs", Encode.float v.Elapsed.TotalMilliseconds
                  "outcome", stageOutcomeCodec.Encoder v.Outcome ]

        let decode =
            Decode.object (fun get ->
                let ms = get.Required.Field "elapsedMs" Decode.float

                { Name = get.Required.Field "name" Decode.string
                  Depth = get.Required.Field "depth" Decode.int
                  Elapsed = TimeSpan.FromMilliseconds (max 0.0 ms)
                  Outcome = get.Required.Field "outcome" stageOutcomeCodec.Decoder })

        Codec.create encode decode

    let private envPairDecoder: Decoder<string * string> =
        Decode.array Decode.string
        |> Decode.andThen (fun arr ->
            if arr.Length = 2 then
                Decode.succeed (arr[0], arr[1])
            else
                Decode.fail (
                    "Expected 2-element env pair array, got length "
                    + arr.Length.ToString (CultureInfo.InvariantCulture)
                    + "."
                ))

    let private helloInnerCodec: Codec<BridgeHello> =
        let encode (v: BridgeHello) =
            Encode.object
                [ "formatVersion", Encode.int v.FormatVersion
                  "entryFingerprint", Encode.string v.EntryFingerprint
                  "isAi", Encode.bool v.IsAi
                  "commandPath", encodeStringList v.CommandPath
                  "args", Encode.array (Array.map Encode.string v.Args)
                  match v.CommandSummary with
                  | Some summary -> "commandSummary", Encode.string summary
                  | None -> ()
                  "cwd", Encode.string v.Cwd
                  "env", Encode.array (Array.map (fun (k, vl) -> Encode.array [| Encode.string k; Encode.string vl |]) v.Env) ]

        let decode =
            Decode.object (fun get ->
                { FormatVersion = get.Required.Field "formatVersion" Decode.int
                  EntryFingerprint = get.Required.Field "entryFingerprint" Decode.string
                  IsAi = get.Required.Field "isAi" Decode.bool
                  CommandPath = get.Required.Field "commandPath" (Decode.list Decode.string)
                  Args = get.Required.Field "args" (Decode.array Decode.string)
                  CommandSummary = get.Optional.Field "commandSummary" Decode.string
                  Cwd = get.Required.Field "cwd" Decode.string
                  Env = get.Required.Field "env" (Decode.array envPairDecoder) })
            |> validateFormatVersion "BridgeHello" _.FormatVersion

        Codec.create encode decode

    let private bridgeModeCodec: Codec<BridgeMode> =
        let encode =
            function
            | ExecuteInTui -> onTagCase "executeInTui" Encode.nil
            | TelemetryOnly runId -> onTagCase "telemetryOnly" (Codec.int64.Encoder runId)

        let decode =
            onTagVariantDecoder
                [ "executeInTui", Decode.unit |> Decode.map (fun () -> ExecuteInTui)
                  "telemetryOnly", Codec.int64.Decoder |> Decode.map TelemetryOnly ]

        Codec.create encode decode

    let private welcomeInnerCodec: Codec<BridgeWelcome> =
        let encode (v: BridgeWelcome) =
            Encode.object [ "formatVersion", Encode.int v.FormatVersion; "mode", bridgeModeCodec.Encoder v.Mode ]

        let decode =
            Decode.object (fun get ->
                { FormatVersion = get.Required.Field "formatVersion" Decode.int
                  Mode = get.Required.Field "mode" bridgeModeCodec.Decoder })
            |> validateFormatVersion "BridgeWelcome" _.FormatVersion

        Codec.create encode decode

    let private stageEventCodec: Codec<BridgeStageEvent> =
        let encode =
            function
            | StageStarted stagePath -> onTagCase "started" (encodeStringList stagePath)
            | StageOutput (stagePath, stream, text) ->
                onTagCase
                    "output"
                    (Encode.object [ "stagePath", encodeStringList stagePath; "stream", stdStreamCodec.Encoder stream; "text", Encode.string text ])
            | StageCompleted (stagePath, outcome, elapsedMs, failures) ->
                let stageName =
                    match List.tryLast stagePath with
                    | Some leaf -> leaf
                    | None -> "stage"

                onTagCase
                    "completed"
                    (Encode.object
                        [ "stagePath", encodeStringList stagePath
                          "stageName", Encode.string stageName
                          "outcome", stageOutcomeCodec.Encoder outcome
                          "elapsedMs", Encode.float elapsedMs
                          "failures", encodeStringList failures ])

        let decode =
            onTagVariantDecoder
                [ "started",
                  Decode.list Decode.string
                  |> Decode.map StageStarted
                  "output",
                  Decode.object (fun get ->
                      StageOutput (
                          get.Required.Field "stagePath" (Decode.list Decode.string),
                          get.Required.Field "stream" stdStreamCodec.Decoder,
                          get.Required.Field "text" Decode.string
                      ))
                  "completed",
                  Decode.object (fun get ->
                      let pathOpt = get.Optional.Field "stagePath" (Decode.list Decode.string)
                      let nameOpt = get.Optional.Field "stageName" Decode.string

                      let resolvedPath =
                          match pathOpt with
                          | Some p when not p.IsEmpty -> p
                          | _ ->
                              match nameOpt with
                              | Some n when not (String.IsNullOrEmpty n) -> [ n ]
                              | _ -> [ "stage" ]

                      let failuresOpt = get.Optional.Field "failures" (Decode.list Decode.string)

                      StageCompleted (
                          resolvedPath,
                          get.Required.Field "outcome" stageOutcomeCodec.Decoder,
                          get.Required.Field "elapsedMs" Decode.float,
                          defaultArg failuresOpt []
                      )) ]

        Codec.create encode decode

    let private eventPayloadCodec: Codec<BridgeEventPayload> =
        let encode =
            function
            | StageEvent ev -> onTagCase "stageEvent" (stageEventCodec.Encoder ev)
            | OutputChunk (stream, text) ->
                onTagCase "outputChunk" (Encode.object [ "stream", stdStreamCodec.Encoder stream; "text", Encode.string text ])
            | Completed (exitCode, outcome, elapsedMs, timings) ->
                onTagCase
                    "completed"
                    (Encode.object
                        [ "exitCode", Encode.int exitCode
                          "outcome", stageOutcomeCodec.Encoder outcome
                          "elapsedMs", Encode.float elapsedMs
                          "timings", Encode.list [ for t in timings -> stageTimingCodec.Encoder t ] ])
            | Ack -> onTagCase "ack" Encode.nil

        let decode =
            onTagVariantDecoder
                [ "stageEvent", stageEventCodec.Decoder |> Decode.map StageEvent
                  "outputChunk",
                  Decode.object (fun get -> OutputChunk (get.Required.Field "stream" stdStreamCodec.Decoder, get.Required.Field "text" Decode.string))
                  "completed",
                  Decode.object (fun get ->
                      let timingsOpt = get.Optional.Field "timings" (Decode.list stageTimingCodec.Decoder)

                      Completed (
                          get.Required.Field "exitCode" Decode.int,
                          get.Required.Field "outcome" stageOutcomeCodec.Decoder,
                          get.Required.Field "elapsedMs" Decode.float,
                          defaultArg timingsOpt []
                      ))
                  "ack", Decode.unit |> Decode.map (fun () -> Ack) ]

        Codec.create encode decode

    let private eventInnerCodec: Codec<BridgeEvent> =
        let encode (v: BridgeEvent) =
            Encode.object [ "formatVersion", Encode.int v.FormatVersion; "event", eventPayloadCodec.Encoder v.Payload ]

        let decode =
            Decode.object (fun get ->
                { FormatVersion = get.Required.Field "formatVersion" Decode.int
                  Payload = get.Required.Field "event" eventPayloadCodec.Decoder })
            |> validateFormatVersion "BridgeEvent" _.FormatVersion

        Codec.create encode decode

    let helloCodec: WireCodec<BridgeHello> = WireCodec.ofCodec helloInnerCodec
    let welcomeCodec: WireCodec<BridgeWelcome> = WireCodec.ofCodec welcomeInnerCodec
    let eventCodec: WireCodec<BridgeEvent> = WireCodec.ofCodec eventInnerCodec

/// Deterministic Unix domain socket path and entry fingerprint helpers for the TUI AI execution bridge.
module TuiBridgePaths =
    [<Literal>]
    let private MaxTargetSocketPathLength = 95

    let private sockDomainPrefix = BridgeHelpers.utf8NoBom.GetBytes ("ranvier-build-tui-sock-v1\u0000")
    let private entryFileDomainPrefix = BridgeHelpers.utf8NoBom.GetBytes ("ranvier-build-tui-entry-v1\u0000")
    let private entryMissingDomainPrefix = BridgeHelpers.utf8NoBom.GetBytes ("ranvier-build-tui-entry-missing-v1\u0000")
    let private zeroSep = [| 0uy |]

    let private hashShortHex8 (text: string) : string =
        let hasher = XxHash128 ()
        let bytes = BridgeHelpers.utf8NoBom.GetBytes (text)
        hasher.Append (ReadOnlySpan<byte>(bytes))
        let digest: byte[] = Array.zeroCreate 16
        hasher.GetCurrentHash (Span<byte>(digest))
        |> ignore
        Convert.ToHexStringLower (ReadOnlySpan<byte>(digest, 0, 4))

    let private resolveDefaultSocketDirectory () : string =
        // File leaf "/0123456789abcdef.sock" takes 22 chars; keep total path <= 95 (< 96 chars).
        let maxDirLen = MaxTargetSocketPathLength - 22

        if not (OperatingSystem.IsWindows ()) then
            let xdgRaw = Environment.GetEnvironmentVariable "XDG_RUNTIME_DIR"

            if
                not (String.IsNullOrWhiteSpace xdgRaw)
                && Path.IsPathRooted xdgRaw
            then
                let xdgCandidate = Path.Combine (Path.GetFullPath xdgRaw, "ranvier-build")

                if xdgCandidate.Length <= maxDirLen then
                    xdgCandidate
                else
                    let userTag = hashShortHex8 (Environment.UserName)
                    Path.Combine ("/tmp", "rb-" + userTag)
            else
                let localAppData = Environment.GetFolderPath (Environment.SpecialFolder.LocalApplicationData)

                if not (String.IsNullOrWhiteSpace localAppData) then
                    let appCandidate = Path.Combine (Path.GetFullPath localAppData, "ranvier-build")

                    if appCandidate.Length <= maxDirLen then
                        appCandidate
                    else
                        let userTag = hashShortHex8 (Environment.UserName)
                        Path.Combine ("/tmp", "rb-" + userTag)
                else
                    let userTag = hashShortHex8 (Environment.UserName)
                    Path.Combine ("/tmp", "rb-" + userTag)
        else
            let localAppData = Environment.GetFolderPath (Environment.SpecialFolder.LocalApplicationData)

            if not (String.IsNullOrWhiteSpace localAppData) then
                let fullLocal = Path.GetFullPath localAppData
                let candidate = Path.Combine (fullLocal, "ranvier-build")

                if candidate.Length <= maxDirLen then
                    candidate
                else
                    let shortCandidate = Path.Combine (fullLocal, "rb")

                    if shortCandidate.Length <= maxDirLen then
                        shortCandidate
                    else
                        Path.Combine (Path.GetTempPath (), "rb")
            else
                Path.Combine (Path.GetTempPath (), "rb")

    let internal ensureSocketDirectory (socketPath: string) : unit =
        let parentDir = Path.GetDirectoryName socketPath

        if
            not (String.IsNullOrEmpty parentDir)
            && not (Directory.Exists parentDir)
        then
            if OperatingSystem.IsWindows () then
                Directory.CreateDirectory (parentDir) |> ignore
            else
                Directory.CreateDirectory (
                    parentDir,
                    UnixFileMode.UserRead
                    ||| UnixFileMode.UserWrite
                    ||| UnixFileMode.UserExecute
                )
                |> ignore

    /// Resolves a short (<c>&lt; 96</c>-character) Unix domain socket file path hashed via <c>XxHash128</c> (<c>16</c> hex characters)
    /// from <c>effectiveWorkDir</c> and <c>cliName</c>.
    let resolveSocketPath (socketRootOverride: string option) (effectiveWorkDir: string) (cliName: string) : string =
        if isNull effectiveWorkDir then
            raise (ArgumentNullException (nameof effectiveWorkDir))

        if isNull cliName then
            raise (ArgumentNullException (nameof cliName))

        let rootDir =
            match socketRootOverride with
            | Some customRoot ->
                if isNull customRoot then
                    raise (ArgumentNullException (nameof socketRootOverride))

                if String.IsNullOrWhiteSpace customRoot then
                    raise (ArgumentException ("Socket root override must not be empty or whitespace.", nameof socketRootOverride))

                Path.TrimEndingDirectorySeparator (Path.GetFullPath customRoot)
            | None -> resolveDefaultSocketDirectory ()

        let resolvedWorkDir =
            let rawWd =
                if String.IsNullOrWhiteSpace effectiveWorkDir then
                    Directory.GetCurrentDirectory ()
                else
                    effectiveWorkDir

            let fullWd = Path.TrimEndingDirectorySeparator (Path.GetFullPath rawWd)

            if OperatingSystem.IsWindows () then
                fullWd.ToUpperInvariant ()
            else
                fullWd

        let resolvedCliName =
            if String.IsNullOrWhiteSpace cliName then
                "cli"
            else
                cliName.Trim ()

        let hasher = XxHash128 ()
        hasher.Append (ReadOnlySpan<byte>(sockDomainPrefix))
        hasher.Append (ReadOnlySpan<byte>(BridgeHelpers.utf8NoBom.GetBytes resolvedWorkDir))
        hasher.Append (ReadOnlySpan<byte>(zeroSep))
        hasher.Append (ReadOnlySpan<byte>(BridgeHelpers.utf8NoBom.GetBytes resolvedCliName))

        let digest: byte[] = Array.zeroCreate 16
        hasher.GetCurrentHash (Span<byte>(digest))
        |> ignore
        let hex16 = Convert.ToHexStringLower (ReadOnlySpan<byte>(digest, 0, 8))

        Path.Combine (rootDir, hex16 + ".sock")

    let private tryDiscoverProcessEntryPath () : string option =
        let argv = Environment.GetCommandLineArgs ()
        let mutable i = 0
        let mutable fsxCandidate: string option = None
        let mutable hitDoubleDash = false

        while i < argv.Length
              && fsxCandidate.IsNone
              && not hitDoubleDash do
            let tok = argv[i]

            if String.Equals (tok, "--", StringComparison.Ordinal) then
                hitDoubleDash <- true
            elif
                not (String.IsNullOrWhiteSpace tok)
                && tok.EndsWith (".fsx", StringComparison.OrdinalIgnoreCase)
            then
                try
                    let fullFsx = Path.GetFullPath tok

                    if File.Exists fullFsx then
                        fsxCandidate <- Some fullFsx
                with _ ->
                    ()

            i <- i + 1

        match fsxCandidate with
        | Some scriptPath -> Some scriptPath
        | None ->
            let arg0Opt =
                if
                    argv.Length > 0
                    && not (String.IsNullOrWhiteSpace argv[0])
                then
                    try
                        let fullArg0 = Path.GetFullPath argv[0]
                        if File.Exists fullArg0 then Some fullArg0 else None
                    with _ ->
                        None
                else
                    None

            match arg0Opt with
            | Some entryBin -> Some entryBin
            | None ->
                match Environment.ProcessPath |> Option.ofObj with
                | Some procPath when not (String.IsNullOrWhiteSpace procPath) ->
                    try
                        let fullProc = Path.GetFullPath procPath
                        if File.Exists fullProc then Some fullProc else None
                    with _ ->
                        None
                | _ -> None

    let private hashEntryPath (fullPath: string) : string =
        let hasher = XxHash128 ()

        if File.Exists fullPath then
            hasher.Append (ReadOnlySpan<byte>(entryFileDomainPrefix))
            let buffer = ArrayPool<byte>.Shared.Rent(16384)

            try
                use stream =
                    new FileStream (
                        fullPath,
                        FileMode.Open,
                        FileAccess.Read,
                        FileShare.ReadWrite ||| FileShare.Delete,
                        16384,
                        FileOptions.SequentialScan
                    )

                let mutable reading = true

                while reading do
                    let count = stream.Read (buffer, 0, buffer.Length)

                    if count <= 0 then
                        reading <- false
                    else
                        hasher.Append (ReadOnlySpan<byte>(buffer, 0, count))
            finally
                ArrayPool<byte>.Shared.Return(buffer)
        else
            hasher.Append (ReadOnlySpan<byte>(entryMissingDomainPrefix))
            hasher.Append (ReadOnlySpan<byte>(BridgeHelpers.utf8NoBom.GetBytes fullPath))

        let digest: byte[] = Array.zeroCreate 16
        hasher.GetCurrentHash (Span<byte>(digest))
        |> ignore
        Convert.ToHexStringLower (ReadOnlySpan<byte>(digest))

    /// Computes a deterministic 128-bit <c>XxHash128</c> hex fingerprint of <c>entryPathOverride</c>, or of the active process's
    /// <c>.fsx</c> entry script / managed entry assembly / native executable when <c>None</c>.
    let computeEntryFingerprint (entryPathOverride: string option) : string =
        match entryPathOverride with
        | Some customPath ->
            if isNull customPath then
                raise (ArgumentNullException (nameof entryPathOverride))

            if String.IsNullOrWhiteSpace customPath then
                raise (ArgumentException ("Entry path override must not be empty or whitespace.", nameof entryPathOverride))

            hashEntryPath (Path.GetFullPath customPath)
        | None ->
            match tryDiscoverProcessEntryPath () with
            | Some discovered -> hashEntryPath discovered
            | None -> hashEntryPath "<unknown-entry>"

/// Unix domain socket server hosted inside an interactive TUI session to execute or observe external CLI runs.
[<Sealed>]
type TuiBridgeServer(socketPath: string, handler: ITuiBridgeHandler) =
    do
        if isNull socketPath then
            raise (ArgumentNullException (nameof socketPath))

        if String.IsNullOrWhiteSpace socketPath then
            raise (ArgumentException ("Socket path must not be empty or whitespace.", nameof socketPath))

        if isNull (box handler) then
            raise (ArgumentNullException (nameof handler))

    let resolvedSocketPath = Path.GetFullPath socketPath
    let stopCts = new CancellationTokenSource ()
    let clientGate = obj ()
    let activeClients = Dictionary<int64, Socket * Task>()
    let mutable nextClientId = 0L
    let mutable disposed = 0
    let mutable listeningFlag = 0

    let tryReadSocketFileStamp () : struct (int64 * int64) voption =
        try
            let fi = FileInfo (resolvedSocketPath)
            fi.Refresh ()

            if fi.Exists then
                ValueSome (struct (fi.CreationTimeUtc.Ticks, fi.LastWriteTimeUtc.Ticks))
            else
                ValueNone
        with _ ->
            ValueNone

    let tryBindSocketOnce () : Result<Socket * struct (int64 * int64) voption, SocketError> =
        let s = new Socket (AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified)

        try
            s.Bind (UnixDomainSocketEndPoint (resolvedSocketPath))
            s.Listen (64)

            if not (OperatingSystem.IsWindows ()) then
                try
                    File.SetUnixFileMode (resolvedSocketPath, UnixFileMode.UserRead ||| UnixFileMode.UserWrite)
                with _ ->
                    ()

            let stampOpt = tryReadSocketFileStamp ()
            Ok (s, stampOpt)
        with :? SocketException as sex ->
            try
                s.Dispose ()
            with _ ->
                ()

            Error sex.SocketErrorCode

    let isLiveListenerPresent () : bool =
        use probe = new Socket (AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified)

        try
            probe.Connect (UnixDomainSocketEndPoint (resolvedSocketPath))

            try
                probe.Shutdown (SocketShutdown.Both)
            with _ ->
                ()

            true
        with :? SocketException as sex ->
            BridgeHelpers.isTransientOrProtectedSocketError sex.SocketErrorCode

    let listenSocketOpt, boundSocketStampOpt, ownsSocketFile =
        TuiBridgePaths.ensureSocketDirectory resolvedSocketPath

        match tryBindSocketOnce () with
        | Ok (bound, stampOpt) ->
            listeningFlag <- 1
            ValueSome bound, stampOpt, true
        | Error _ ->
            if isLiveListenerPresent () then
                // Another live TUI instance owns this socket path: leave its socket untouched!
                ValueNone, ValueNone, false
            else
                // Stale socket file from an ungracefully terminated process: unlink and retry once.
                try
                    if File.Exists resolvedSocketPath then
                        File.Delete resolvedSocketPath
                with _ ->
                    ()

                match tryBindSocketOnce () with
                | Ok (boundRetry, stampOpt) ->
                    listeningFlag <- 1
                    ValueSome boundRetry, stampOpt, true
                | Error _ -> ValueNone, ValueNone, false

    let writeEventLine (writeGate: obj) (writer: StreamWriter) (payload: BridgeEventPayload) : unit =
        let frame = { FormatVersion = BridgeWire.CurrentFormatVersion; Payload = payload }
        let encoded = BridgeWire.eventCodec.Encode frame

        lock writeGate (fun () ->
            try
                writer.Write (encoded)
                writer.Write ('\n')
                writer.Flush ()
            with _ ->
                ())

    let handleClientAsync (clientSocket: Socket) : Task =
        task {
            use stream = new NetworkStream (clientSocket, ownsSocket = false)
            use reader = new StreamReader (stream, BridgeHelpers.utf8NoBom, false, 4096, true)
            use writer = new StreamWriter (stream, BridgeHelpers.utf8NoBom, 4096, true)
            writer.NewLine <- "\n"
            let writeGate = obj ()

            try
                let! helloLine = reader.ReadLineAsync (stopCts.Token)

                if not (String.IsNullOrWhiteSpace helloLine) then
                    match BridgeWire.helloCodec.Decode helloLine with
                    | Error _ -> ()
                    | Ok hello ->
                        let fingerprintsMatch = String.Equals (hello.EntryFingerprint, handler.EntryFingerprint, StringComparison.Ordinal)

                        if fingerprintsMatch then
                            let welcome = { FormatVersion = BridgeWire.CurrentFormatVersion; Mode = ExecuteInTui }
                            let welcomeJson = BridgeWire.welcomeCodec.Encode welcome

                            lock writeGate (fun () ->
                                writer.Write (welcomeJson)
                                writer.Write ('\n')
                                writer.Flush ())

                            let origin =
                                if hello.IsAi then
                                    RemoteRunOrigin.BridgedAi
                                else
                                    RemoteRunOrigin.BridgedExternal

                            use runCts = CancellationTokenSource.CreateLinkedTokenSource (stopCts.Token)
                            let mutable execFinished = 0

                            let disconnectMonitorTask =
                                Task.Run<unit>(
                                    Func<Task<unit>>(fun () ->
                                        task {
                                            let mutable keepMonitoring = true

                                            try
                                                while keepMonitoring
                                                      && Volatile.Read (&execFinished) = 0 do
                                                    let! line = reader.ReadLineAsync ()

                                                    if isNull line then
                                                        keepMonitoring <- false

                                                        if Volatile.Read (&execFinished) = 0 then
                                                            try
                                                                runCts.Cancel ()
                                                            with _ ->
                                                                ()
                                                    elif String.Equals (line.Trim (), "cancel", StringComparison.OrdinalIgnoreCase) then
                                                        keepMonitoring <- false

                                                        if Volatile.Read (&execFinished) = 0 then
                                                            try
                                                                runCts.Cancel ()
                                                            with _ ->
                                                                ()
                                            with _ ->
                                                if Volatile.Read (&execFinished) = 0 then
                                                    try
                                                        runCts.Cancel ()
                                                    with _ ->
                                                        ()
                                        })
                                )

                            let streamWriter (stdStream: StdStream) (chunk: string) : unit =
                                if not (String.IsNullOrEmpty chunk) then
                                    writeEventLine writeGate writer (OutputChunk (stdStream, chunk))

                            let startTicks = Stopwatch.GetTimestamp ()

                            let! execResult =
                                task {
                                    try
                                        return!
                                            handler.BeginBridgedExecution (
                                                origin,
                                                hello.CommandPath,
                                                hello.Args,
                                                hello.Cwd,
                                                hello.Env,
                                                streamWriter,
                                                runCts.Token
                                            )
                                    with
                                    | :? OperationCanceledException when runCts.IsCancellationRequested ->
                                        let elapsed = Stopwatch.GetElapsedTime (startTicks)

                                        return { ExitCode = 130; Outcome = StageOutcome.Cancelled; Elapsed = elapsed; Reports = []; Timings = [] }
                                    | ex ->
                                        let msg =
                                            if isNull ex.Message then
                                                "Unhandled exception in bridged execution."
                                            else
                                                ex.Message

                                        writeEventLine writeGate writer (OutputChunk (StdStream.Err, msg + "\n"))
                                        let elapsed = Stopwatch.GetElapsedTime (startTicks)

                                        return { ExitCode = 1; Outcome = StageOutcome.Failed; Elapsed = elapsed; Reports = []; Timings = [] }
                                }

                            Interlocked.Exchange (&execFinished, 1) |> ignore

                            writeEventLine
                                writeGate
                                writer
                                (Completed (execResult.ExitCode, execResult.Outcome, execResult.Elapsed.TotalMilliseconds, execResult.Timings))

                            try
                                clientSocket.Shutdown (SocketShutdown.Send)
                            with _ ->
                                ()

                            let! _ = Task.WhenAny (disconnectMonitorTask :> Task, Task.Delay (250))

                            try
                                clientSocket.Close ()
                            with _ ->
                                ()

                            try
                                do! disconnectMonitorTask
                            with _ ->
                                ()
                        else
                            let origin =
                                if hello.IsAi then
                                    RemoteRunOrigin.BridgedAiTelemetryOnly
                                else
                                    RemoteRunOrigin.BridgedExternal

                            let summary =
                                match hello.CommandSummary with
                                | Some s when not (String.IsNullOrWhiteSpace s) -> s
                                | _ -> BridgeHelpers.formatFallbackCommandSummary hello.CommandPath hello.Args

                            let runId = handler.BeginTelemetryRun (origin, summary)
                            let welcome = { FormatVersion = BridgeWire.CurrentFormatVersion; Mode = TelemetryOnly runId }
                            let welcomeJson = BridgeWire.welcomeCodec.Encode welcome

                            lock writeGate (fun () ->
                                writer.Write (welcomeJson)
                                writer.Write ('\n')
                                writer.Flush ())

                            let mutable readingTelemetry = true
                            let mutable completedObserved = false
                            let telStartTicks = Stopwatch.GetTimestamp ()

                            while readingTelemetry && Volatile.Read (&disposed) = 0 do
                                let! evLine = reader.ReadLineAsync (stopCts.Token)

                                if isNull evLine then
                                    readingTelemetry <- false
                                elif not (String.IsNullOrWhiteSpace evLine) then
                                    match BridgeWire.eventCodec.Decode evLine with
                                    | Error _ -> ()
                                    | Ok ev ->
                                        match ev.Payload with
                                        | StageEvent (StageStarted stagePath) -> handler.OnTelemetryStageStarted (runId, stagePath)
                                        | StageEvent (StageOutput (stagePath, stdStream, text)) ->
                                            handler.OnTelemetryOutput (runId, stagePath, stdStream, text)
                                        | StageEvent (StageCompleted (stagePath, outcome, elapsedMs, failures)) ->
                                            handler.OnTelemetryStageCompleted (runId, stagePath, outcome, elapsedMs, failures)
                                        | OutputChunk (stdStream, text) -> handler.OnTelemetryOutput (runId, [], stdStream, text)
                                        | Completed (exitCode, outcome, elapsedMs, _) ->
                                            completedObserved <- true
                                            readingTelemetry <- false
                                            handler.OnTelemetryRunCompleted (runId, exitCode, outcome, elapsedMs)
                                        | Ack -> ()

                            if not completedObserved then
                                let elapsedMs = Stopwatch.GetElapsedTime(telStartTicks).TotalMilliseconds
                                handler.OnTelemetryRunCompleted (runId, 130, StageOutcome.Cancelled, elapsedMs)

                            writeEventLine writeGate writer Ack

                            try
                                clientSocket.Shutdown (SocketShutdown.Send)
                            with _ ->
                                ()
            with _ ->
                ()

            try
                clientSocket.Dispose ()
            with _ ->
                ()
        }

    let acceptLoopTask =
        match listenSocketOpt with
        | ValueNone -> Task.CompletedTask
        | ValueSome listenSocket ->
            Task.Run<unit>(
                Func<Task<unit>>(fun () ->
                    task {
                        let mutable accepting = true

                        while accepting && Volatile.Read (&disposed) = 0 do
                            try
                                let! accepted = listenSocket.AcceptAsync (stopCts.Token)
                                let mutable assignedId = 0L

                                lock clientGate (fun () ->
                                    if Volatile.Read (&disposed) <> 0 then
                                        try
                                            accepted.Dispose ()
                                        with _ ->
                                            ()
                                    else
                                        nextClientId <- nextClientId + 1L
                                        assignedId <- nextClientId

                                        let clientTask =
                                            Task.Run<unit>(
                                                Func<Task<unit>>(fun () ->
                                                    task {
                                                        try
                                                            do! handleClientAsync accepted
                                                        finally
                                                            lock clientGate (fun () -> activeClients.Remove (assignedId) |> ignore)
                                                    })
                                            )

                                        activeClients[assignedId] <- (accepted, clientTask :> Task))
                            with
                            | :? OperationCanceledException -> accepting <- false
                            | :? ObjectDisposedException -> accepting <- false
                            | :? SocketException when Volatile.Read (&disposed) <> 0 -> accepting <- false
                            | :? SocketException -> ()
                    })
            )

    /// Normalized absolute Unix domain socket path configured on this server.
    member _.SocketPath: string = resolvedSocketPath

    /// <c>true</c> while this server owns the Unix domain socket and its accept loop is active; <c>false</c> when contended or disposed.
    member _.IsListening: bool =
        Volatile.Read (&listeningFlag) = 1
        && Volatile.Read (&disposed) = 0

    interface IDisposable with
        member _.Dispose() =
            if Interlocked.CompareExchange (&disposed, 1, 0) = 0 then
                let graceBudgetMs = 2000
                let graceSw = Stopwatch.StartNew ()
                Interlocked.Exchange (&listeningFlag, 0) |> ignore

                try
                    stopCts.Cancel ()
                with _ ->
                    ()

                if ownsSocketFile then
                    match listenSocketOpt with
                    | ValueSome ls ->
                        try
                            ls.Close ()
                            ls.Dispose ()
                        with _ ->
                            ()
                    | ValueNone -> ()

                    // Unlink immediately after closing listener, before waiting on inflight client tasks,
                    // only if the file metadata still matches our bound socket instance and no new listener owns it.
                    try
                        if File.Exists resolvedSocketPath then
                            let stampMatches =
                                match boundSocketStampOpt, tryReadSocketFileStamp () with
                                | ValueSome (struct (expC, expW)), ValueSome (struct (actC, actW)) -> expC = actC && expW = actW
                                | ValueNone, ValueSome _ -> true
                                | _ -> false

                            if stampMatches && not (isLiveListenerPresent ()) then
                                File.Delete resolvedSocketPath
                    with _ ->
                        ()

                    let inflightSockets, inflightTasks =
                        lock clientGate (fun () ->
                            let socks = ResizeArray<Socket>(activeClients.Count)
                            let tasks = ResizeArray<Task>(activeClients.Count)

                            for KeyValue (_, (sock, tsk)) in activeClients do
                                socks.Add (sock)
                                tasks.Add (tsk)

                            socks.ToArray (), tasks.ToArray ())

                    for i = 0 to inflightSockets.Length - 1 do
                        try
                            inflightSockets[i].Close()
                        with _ ->
                            ()

                    let remainingAcceptMs = max 0 (graceBudgetMs - int graceSw.ElapsedMilliseconds)

                    if remainingAcceptMs > 0 then
                        try
                            acceptLoopTask.Wait (remainingAcceptMs) |> ignore
                        with _ ->
                            ()

                    if inflightTasks.Length > 0 then
                        let remainingInflightMs = max 0 (graceBudgetMs - int graceSw.ElapsedMilliseconds)

                        if remainingInflightMs > 0 then
                            try
                                Task.WaitAll (inflightTasks, remainingInflightMs)
                                |> ignore
                            with _ ->
                                ()

                stopCts.Dispose ()

/// Client-side Unix domain socket forwarder connecting external CLI runs to an active <see cref="T:Ranvier.Build.Tui.TuiBridgeServer"/>.
module TuiBridgeClient =
    let private sendTelemetryFrame (writeGate: obj) (writer: StreamWriter) (broken: int ref) (payload: BridgeEventPayload) : unit =
        if Volatile.Read (&broken.contents) = 0 then
            let frame = { FormatVersion = BridgeWire.CurrentFormatVersion; Payload = payload }
            let encoded = BridgeWire.eventCodec.Encode frame

            lock writeGate (fun () ->
                if Volatile.Read (&broken.contents) = 0 then
                    try
                        writer.Write (encoded)
                        writer.Write ('\n')
                        writer.Flush ()
                    with _ ->
                        Interlocked.Exchange (broken, 1) |> ignore)

    let private flattenReportsPostOrder (reports: ScopeReport list) : ScopeReport[] =
        let acc = ResizeArray<ScopeReport>()

        let rec visit (items: ScopeReport list) =
            for r in items do
                visit r.Nested
                acc.Add (r)

        visit reports
        acc.ToArray ()

    let private resolveMaskedTelemetryOutcome
        (rawOutcome: StageOutcome)
        (rawReports: ScopeReport list)
        (maskedReports: ScopeReport[])
        (clientRedactor: Redactor)
        : StageOutcome =
        match rawOutcome with
        | StageOutcome.Skipped (ValueSome rawReason) ->
            let rawFlat = flattenReportsPostOrder rawReports
            let mutable observerMasked: StageOutcome voption = ValueNone

            if rawFlat.Length = maskedReports.Length then
                let mutable i = 0

                while i < rawFlat.Length && observerMasked.IsNone do
                    if rawFlat[i].Outcome = StageOutcome.Skipped (ValueSome rawReason) then
                        observerMasked <- ValueSome maskedReports[i].Outcome

                    i <- i + 1

            match observerMasked with
            | ValueSome (StageOutcome.Skipped (ValueSome obsReason)) -> StageOutcome.Skipped (ValueSome (clientRedactor.Mask obsReason))
            | ValueSome other -> other
            | ValueNone -> StageOutcome.Skipped (ValueSome (clientRedactor.Mask rawReason))
        | other -> other

    /// Attempts to forward <c>request</c> to an active <see cref="T:Ranvier.Build.Tui.TuiBridgeServer"/> according to <c>policy</c>,
    /// returning <c>ValueNone</c> on policy opt-out, absent socket, or stale-socket cleanup so local execution proceeds transparently.
    let tryForward
        (policy: TuiBridgePolicy)
        (socketPathOverride: string option)
        (entryFingerprintOverride: string option)
        (request: CliInvocationRequest)
        : RunResult voption =
        if isNull (box request) then
            raise (ArgumentNullException (nameof request))

        match policy with
        | TuiBridgePolicy.Disabled -> ValueNone
        | TuiBridgePolicy.AiOnly
        | TuiBridgePolicy.AllExternal ->
            let envLookup =
                match request.EnvReader with
                | Some r -> r
                | None ->
                    fun key ->
                        Environment.GetEnvironmentVariable key
                        |> Option.ofObj

            if BridgeHelpers.isEnabledEnvValue (envLookup "RANVIER_BUILD_NO_TUI_BRIDGE") then
                ValueNone
            else
                let isAi = (AiEnvironment.detectWith envLookup).Value

                if policy = TuiBridgePolicy.AiOnly && not isAi then
                    ValueNone
                else
                    let resolvedSocketPathOpt =
                        match socketPathOverride with
                        | Some customPath ->
                            if String.IsNullOrWhiteSpace customPath then
                                ValueNone
                            else
                                ValueSome (Path.GetFullPath customPath)
                        | None -> ValueSome (TuiBridgePaths.resolveSocketPath None request.App.EffectiveWorkDir request.App.RootCommand.Name)

                    match resolvedSocketPathOpt with
                    | ValueNone -> ValueNone
                    | ValueSome socketPath ->
                        if not (File.Exists socketPath) then
                            ValueNone
                        else
                            use clientSocket = new Socket (AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified)

                            let connected =
                                try
                                    clientSocket.Connect (UnixDomainSocketEndPoint (socketPath))
                                    true
                                with :? SocketException as sex ->
                                    if not (BridgeHelpers.isTransientOrProtectedSocketError sex.SocketErrorCode) then
                                        try
                                            if File.Exists socketPath then
                                                File.Delete socketPath
                                        with _ ->
                                            ()

                                    false

                            if not connected then
                                ValueNone
                            else
                                let entryFp =
                                    match entryFingerprintOverride with
                                    | Some fp when not (String.IsNullOrWhiteSpace fp) -> fp
                                    | _ -> TuiBridgePaths.computeEntryFingerprint None

                                let clientEnv, clientRedactor, commandSummary = BridgeHelpers.prepareClientInvocation request

                                let hello =
                                    { FormatVersion = BridgeWire.CurrentFormatVersion
                                      EntryFingerprint = entryFp
                                      IsAi = isAi
                                      CommandPath = request.MatchedCommandPath
                                      Args = request.Args
                                      CommandSummary = Some commandSummary
                                      Cwd = request.EffectiveWorkDir
                                      Env = clientEnv }

                                use stream = new NetworkStream (clientSocket, ownsSocket = false)
                                use reader = new StreamReader (stream, BridgeHelpers.utf8NoBom, false, 4096, true)
                                use writer = new StreamWriter (stream, BridgeHelpers.utf8NoBom, 4096, true)
                                writer.NewLine <- "\n"
                                let writeGate = obj ()

                                let welcomeOpt =
                                    try
                                        let helloLine = BridgeWire.helloCodec.Encode hello

                                        lock writeGate (fun () ->
                                            writer.Write (helloLine)
                                            writer.Write ('\n')
                                            writer.Flush ())

                                        let welcomeLine = reader.ReadLine ()

                                        if String.IsNullOrWhiteSpace welcomeLine then
                                            ValueNone
                                        else
                                            match BridgeWire.welcomeCodec.Decode welcomeLine with
                                            | Ok w -> ValueSome w
                                            | Error _ -> ValueNone
                                    with _ ->
                                        ValueNone

                                match welcomeOpt with
                                | ValueNone -> ValueNone
                                | ValueSome welcome ->
                                    match welcome.Mode with
                                    | ExecuteInTui ->
                                        let outWriter = defaultArg request.Output Console.Out
                                        let errWriter = defaultArg request.Error Console.Error
                                        let startTicks = Stopwatch.GetTimestamp ()

                                        use _cancelReg =
                                            if request.CancellationToken.CanBeCanceled then
                                                request.CancellationToken.Register (fun () ->
                                                    lock writeGate (fun () ->
                                                        try
                                                            writer.Write ("cancel\n")
                                                            writer.Flush ()
                                                        with _ ->
                                                            ()))
                                            else
                                                Unchecked.defaultof<CancellationTokenRegistration>

                                        let mutable completedResult: RunResult voption = ValueNone
                                        let mutable reading = true

                                        while reading do
                                            let nextLine =
                                                try
                                                    reader.ReadLine ()
                                                with _ ->
                                                    null

                                            if isNull nextLine then
                                                reading <- false
                                            elif not (String.IsNullOrWhiteSpace nextLine) then
                                                match BridgeWire.eventCodec.Decode nextLine with
                                                | Error _ -> ()
                                                | Ok ev ->
                                                    match ev.Payload with
                                                    | OutputChunk (StdStream.Out, text) -> outWriter.Write (text)
                                                    | OutputChunk (StdStream.Err, text) -> errWriter.Write (text)
                                                    | Completed (exitCode, outcome, elapsedMs, timings) ->
                                                        completedResult <-
                                                            ValueSome
                                                                { ExitCode = exitCode
                                                                  Outcome = outcome
                                                                  Elapsed = TimeSpan.FromMilliseconds (max 0.0 elapsedMs)
                                                                  Reports = []
                                                                  Timings = timings }

                                                        reading <- false
                                                    | StageEvent _
                                                    | Ack -> ()

                                        outWriter.Flush ()
                                        errWriter.Flush ()

                                        try
                                            clientSocket.Shutdown (SocketShutdown.Both)
                                        with _ ->
                                            ()

                                        match completedResult with
                                        | ValueSome res -> ValueSome res
                                        | ValueNone ->
                                            let elapsed = Stopwatch.GetElapsedTime (startTicks)

                                            if request.CancellationToken.IsCancellationRequested then
                                                ValueSome
                                                    { ExitCode = 130
                                                      Outcome = StageOutcome.Cancelled
                                                      Elapsed = elapsed
                                                      Reports = []
                                                      Timings = [] }
                                            else
                                                errWriter.WriteLine ("Error: TUI bridge connection closed before execution completed.")
                                                errWriter.Flush ()

                                                ValueSome
                                                    { ExitCode = 1; Outcome = StageOutcome.Failed; Elapsed = elapsed; Reports = []; Timings = [] }

                                    | TelemetryOnly _ ->
                                        let socketBroken = ref 0
                                        let observerGate = obj ()
                                        let completedMaskedReports = ResizeArray<ScopeReport>()

                                        let telemetryObserver =
                                            { new IRunObserver with
                                                member _.OnStageStarted(stagePath, _) =
                                                    let maskedPath = [ for seg in stagePath -> clientRedactor.Mask seg ]
                                                    sendTelemetryFrame writeGate writer socketBroken (StageEvent (StageStarted maskedPath))

                                                member _.OnStageOutput(stagePath, stdStream, text) =
                                                    if not (String.IsNullOrEmpty text) then
                                                        let maskedPath = [ for seg in stagePath -> clientRedactor.Mask seg ]
                                                        let maskedText = clientRedactor.Mask text

                                                        sendTelemetryFrame
                                                            writeGate
                                                            writer
                                                            socketBroken
                                                            (StageEvent (StageOutput (maskedPath, stdStream, maskedText)))

                                                member _.OnStageCompleted(stagePath, report) =
                                                    lock observerGate (fun () -> completedMaskedReports.Add (report))

                                                    let maskedPath =
                                                        if stagePath.IsEmpty then
                                                            [ clientRedactor.Mask report.Name ]
                                                        else
                                                            [ for seg in stagePath -> clientRedactor.Mask seg ]

                                                    let maskedFailures =
                                                        [ for fk in report.Failures -> BridgeHelpers.formatFailureDiagnostic clientRedactor fk ]

                                                    sendTelemetryFrame
                                                        writeGate
                                                        writer
                                                        socketBroken
                                                        (StageEvent (
                                                            StageCompleted (
                                                                maskedPath,
                                                                report.Outcome,
                                                                report.Elapsed.TotalMilliseconds,
                                                                maskedFailures
                                                            )
                                                        ))

                                                member _.OnAnnotation(stagePath, ann) =
                                                    let maskedPath = [ for seg in stagePath -> clientRedactor.Mask seg ]
                                                    let maskedMsg = clientRedactor.Mask ann.Message

                                                    sendTelemetryFrame
                                                        writeGate
                                                        writer
                                                        socketBroken
                                                        (StageEvent (StageOutput (maskedPath, StdStream.Out, "[" + maskedMsg + "]\n"))) }

                                        let localResult =
                                            request.App.Invoke (
                                                request.Args,
                                                ?output = request.Output,
                                                ?error = request.Error,
                                                ?envReader = request.EnvReader,
                                                cancellationToken = request.CancellationToken,
                                                observer = telemetryObserver,
                                                bypassExtensions = true
                                            )

                                        let maskedSnap = lock observerGate (fun () -> completedMaskedReports.ToArray ())

                                        let safeOutcome =
                                            resolveMaskedTelemetryOutcome localResult.Outcome localResult.Reports maskedSnap clientRedactor

                                        sendTelemetryFrame
                                            writeGate
                                            writer
                                            socketBroken
                                            (Completed (localResult.ExitCode, safeOutcome, localResult.Elapsed.TotalMilliseconds, []))

                                        if Volatile.Read (&socketBroken.contents) = 0 then
                                            try
                                                clientSocket.Shutdown (SocketShutdown.Send)
                                                reader.ReadLine () |> ignore
                                            with _ ->
                                                ()

                                        ValueSome localResult

namespace Ranvier.Build.Tui.AssemblyInfo

[<assembly: System.Runtime.CompilerServices.InternalsVisibleTo("Ranvier.Build.Tests")>]
do ()
