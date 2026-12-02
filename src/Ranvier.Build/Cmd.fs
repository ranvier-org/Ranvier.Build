namespace Ranvier.Build

open System
open System.Collections.Generic
open System.Globalization
open System.IO
open System.Text

/// Marks a raw command-line fragment to be split on unquoted whitespace into zero or more discrete arguments.
[<Struct>]
type SplitArgs = internal SplitArgs of string

/// Carries pre-tokenized command arguments paired with per-argument secret flags (<c>true</c> when secret).
type CmdArgs = internal CmdArgs of items: struct (string * bool) list

/// Identifies which child standard output stream produced a line.
type StdStream =
    /// Standard output stream (<c>stdout</c>).
    | Out
    /// Standard error stream (<c>stderr</c>).
    | Err

/// Configures standard input content supplied to a child process.
type CmdStdin =
    /// No standard input payload is written; child stdin is closed or empty.
    | EmptyStdin
    /// UTF-8 text written to child standard input.
    | TextStdin of string
    /// Raw byte buffer written to child standard input.
    | BytesStdin of byte[]

/// Immutable specification of an external subprocess invocation and its per-command overrides.
type Cmd =
    {
        /// Executable file name or path to invoke.
        Executable: string
        /// Discrete command-line arguments passed after the executable.
        Args: string list
        /// Non-whitespace secret values referenced by this command for log and report redaction.
        Secrets: string list
        /// Optional per-command working directory override.
        WorkDir: string voption
        /// Per-command environment variable overrides (<c>Some value</c> sets; <c>None</c> unsets).
        Env: Map<string, string option>
        /// Optional list of exit codes treated as successful for this command.
        AcceptExitCodes: int list voption
        /// Standard input payload passed to the child process.
        Stdin: CmdStdin
        /// Optional per-command execution timeout.
        Timeout: TimeSpan voption
        /// Forces redirected pipe execution instead of a pseudo-terminal when <c>true</c>.
        ForceRedirected: bool
        /// Observers invoked in registration order as complete lines arrive from child output streams.
        LineTaps: (StdStream -> string -> unit) list
    }

module internal CmdParsing =
    let addSecret (acc: ResizeArray<string>) (seen: HashSet<string>) (value: string) =
        if
            not (String.IsNullOrWhiteSpace value)
            && seen.Add (value)
        then
            acc.Add (value)

    let mergeSecrets (existing: string list) (incoming: seq<string>) : string list =
        let seen = HashSet<string>(StringComparer.Ordinal)
        let acc = ResizeArray<string>()

        for s in existing do
            addSecret acc seen s

        for s in incoming do
            addSecret acc seen s

        List.ofSeq acc

    let appendCmdArgs (CmdArgs items) (c: Cmd) : Cmd =
        if List.isEmpty items then
            c
        else
            let extraArgs = ResizeArray<string>()
            let extraSecrets = ResizeArray<string>()

            for struct (argVal, isSecret) in items do
                extraArgs.Add (argVal)

                if isSecret && not (String.IsNullOrWhiteSpace argVal) then
                    extraSecrets.Add (argVal)

            let mergedSecrets =
                if extraSecrets.Count = 0 then
                    c.Secrets
                else
                    mergeSecrets c.Secrets extraSecrets

            { c with Args = c.Args @ List.ofSeq extraArgs; Secrets = mergedSecrets }

    let splitRawLine (paramName: string) (raw: string) : string list =
        if isNull raw then
            raise (ArgumentNullException (paramName))

        let tokens = ResizeArray<string>()
        let buf = StringBuilder ()
        let mutable quote = '\000'
        let mutable wasQuoted = false
        let mutable i = 0
        let len = raw.Length

        let flushToken () =
            if buf.Length > 0 || wasQuoted then
                tokens.Add (buf.ToString ())
                buf.Clear () |> ignore
                wasQuoted <- false

        while i < len do
            let ch = raw[i]

            if quote = '\'' then
                if ch = '\'' then
                    quote <- '\000'
                else
                    buf.Append (ch) |> ignore

                i <- i + 1
            elif quote = '"' then
                if ch = '\\' then
                    let mutable slashes = 0

                    while i + slashes < len && raw[i + slashes] = '\\' do
                        slashes <- slashes + 1

                    let after = i + slashes

                    if after < len && raw[after] = '"' then
                        buf.Append ('\\', slashes / 2) |> ignore

                        if slashes % 2 = 1 then
                            buf.Append ('"') |> ignore
                        else
                            quote <- '\000'

                        i <- after + 1
                    else
                        buf.Append ('\\', slashes) |> ignore
                        i <- after
                elif ch = '"' then
                    quote <- '\000'
                    i <- i + 1
                else
                    buf.Append (ch) |> ignore
                    i <- i + 1
            else if Char.IsWhiteSpace ch then
                flushToken ()
                i <- i + 1
            elif ch = '\\' then
                let mutable slashes = 0

                while i + slashes < len && raw[i + slashes] = '\\' do
                    slashes <- slashes + 1

                let after = i + slashes

                if after < len && raw[after] = '"' then
                    buf.Append ('\\', slashes / 2) |> ignore

                    if slashes % 2 = 1 then
                        buf.Append ('"') |> ignore
                    else
                        wasQuoted <- true
                        quote <- '"'

                    i <- after + 1
                else
                    buf.Append ('\\', slashes) |> ignore
                    i <- after
            elif ch = '"' then
                wasQuoted <- true
                quote <- '"'
                i <- i + 1
            elif ch = '\'' then
                wasQuoted <- true
                quote <- '\''
                i <- i + 1
            else
                buf.Append (ch) |> ignore
                i <- i + 1

        if quote <> '\000' then
            raise (
                ArgumentException (
                    "Unterminated quote ("
                    + string quote
                    + ") in command string.",
                    paramName
                )
            )

        flushToken ()
        List.ofSeq tokens

    type Segment =
        | Literal of string
        | Hole of index: int * alignment: int voption * format: string voption

    type ParsedToken = { Segments: Segment list; WasQuoted: bool }

    let private parsePlaceholder (fmt: string) (startAfterOpenBrace: int) (argCount: int) : Segment * int =
        let len = fmt.Length
        let mutable pos = startAfterOpenBrace

        while pos < len && fmt[pos] = ' ' do
            pos <- pos + 1

        let idxStart = pos

        while pos < len && fmt[pos] >= '0' && fmt[pos] <= '9' do
            pos <- pos + 1

        if pos = idxStart then
            raise (ArgumentException ("Malformed placeholder index in command format string.", "line"))

        let mutable holeIndex = 0

        if not (Int32.TryParse (fmt.AsSpan (idxStart, pos - idxStart), NumberStyles.None, CultureInfo.InvariantCulture, &holeIndex)) then
            raise (ArgumentException ("Invalid placeholder index in command format string.", "line"))

        if holeIndex < 0 || holeIndex >= argCount then
            let hStr = holeIndex.ToString (CultureInfo.InvariantCulture)
            let cStr = argCount.ToString (CultureInfo.InvariantCulture)
            raise (
                ArgumentException (
                    "Placeholder {"
                    + hStr
                    + "} is out of range for "
                    + cStr
                    + " argument(s).",
                    "line"
                )
            )

        while pos < len && fmt[pos] = ' ' do
            pos <- pos + 1

        let mutable alignment = ValueNone

        if pos < len && fmt[pos] = ',' then
            pos <- pos + 1

            while pos < len && fmt[pos] = ' ' do
                pos <- pos + 1

            let alignStart = pos

            if pos < len && (fmt[pos] = '-' || fmt[pos] = '+') then
                pos <- pos + 1

            let digitsStart = pos

            while pos < len && fmt[pos] >= '0' && fmt[pos] <= '9' do
                pos <- pos + 1

            if pos = digitsStart then
                let hStr = holeIndex.ToString (CultureInfo.InvariantCulture)
                raise (
                    ArgumentException (
                        "Invalid alignment specifier in placeholder {"
                        + hStr
                        + "}.",
                        "line"
                    )
                )

            let mutable alignVal = 0

            if
                not (
                    Int32.TryParse (fmt.AsSpan (alignStart, pos - alignStart), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, &alignVal)
                )
            then
                let hStr = holeIndex.ToString (CultureInfo.InvariantCulture)
                raise (
                    ArgumentException (
                        "Invalid alignment specifier in placeholder {"
                        + hStr
                        + "}.",
                        "line"
                    )
                )

            alignment <- ValueSome alignVal

            while pos < len && fmt[pos] = ' ' do
                pos <- pos + 1

        let mutable formatOpt = ValueNone

        if pos < len && fmt[pos] = ':' then
            pos <- pos + 1
            let fmtBuf = StringBuilder ()
            let mutable closed = false

            while pos < len && not closed do
                let c = fmt[pos]

                if c = '}' then
                    if pos + 1 < len && fmt[pos + 1] = '}' then
                        fmtBuf.Append ('}') |> ignore
                        pos <- pos + 2
                    else
                        closed <- true
                elif c = '{' then
                    if pos + 1 < len && fmt[pos + 1] = '{' then
                        fmtBuf.Append ('{') |> ignore
                        pos <- pos + 2
                    else
                        let hStr = holeIndex.ToString (CultureInfo.InvariantCulture)
                        raise (
                            ArgumentException (
                                "Unescaped '{' inside format specifier for hole {"
                                + hStr
                                + "}.",
                                "line"
                            )
                        )
                else
                    fmtBuf.Append (c) |> ignore
                    pos <- pos + 1

            if not closed then
                let hStr = holeIndex.ToString (CultureInfo.InvariantCulture)
                raise (
                    ArgumentException (
                        "Unterminated placeholder {"
                        + hStr
                        + "} in command format string.",
                        "line"
                    )
                )

            formatOpt <- ValueSome (fmtBuf.ToString ())
            Hole (holeIndex, alignment, formatOpt), pos + 1
        elif pos < len && fmt[pos] = '}' then
            Hole (holeIndex, alignment, formatOpt), pos + 1
        else
            let hStr = holeIndex.ToString (CultureInfo.InvariantCulture)
            raise (
                ArgumentException (
                    "Malformed placeholder {"
                    + hStr
                    + "} in command format string.",
                    "line"
                )
            )

    let private scanFormatTokens (fmt: string) (argCount: int) : ParsedToken list =
        let tokens = ResizeArray<ParsedToken>()
        let segments = ResizeArray<Segment>()
        let buf = StringBuilder ()
        let mutable quote = '\000'
        let mutable wasQuoted = false
        let mutable i = 0
        let len = fmt.Length

        let flushLiteral () =
            if buf.Length > 0 then
                segments.Add (Literal (buf.ToString ()))
                buf.Clear () |> ignore

        let flushToken () =
            flushLiteral ()

            if segments.Count > 0 then
                tokens.Add ({ Segments = List.ofSeq segments; WasQuoted = wasQuoted })

                segments.Clear ()
                wasQuoted <- false
            elif wasQuoted then
                tokens.Add ({ Segments = [ Literal "" ]; WasQuoted = true })

                wasQuoted <- false

        while i < len do
            let ch = fmt[i]

            if ch = '{' then
                if i + 1 < len && fmt[i + 1] = '{' then
                    buf.Append ('{') |> ignore
                    i <- i + 2
                else
                    flushLiteral ()
                    let holeSeg, nextPos = parsePlaceholder fmt (i + 1) argCount
                    segments.Add (holeSeg)
                    i <- nextPos
            elif ch = '}' then
                if i + 1 < len && fmt[i + 1] = '}' then
                    buf.Append ('}') |> ignore
                    i <- i + 2
                else
                    raise (ArgumentException ("Unescaped '}' in command format string.", "line"))
            elif quote = '\'' then
                if ch = '\'' then
                    quote <- '\000'
                else
                    buf.Append (ch) |> ignore

                i <- i + 1
            elif quote = '"' then
                if ch = '\\' then
                    let mutable slashes = 0

                    while i + slashes < len && fmt[i + slashes] = '\\' do
                        slashes <- slashes + 1

                    let after = i + slashes

                    if after < len && fmt[after] = '"' then
                        buf.Append ('\\', slashes / 2) |> ignore

                        if slashes % 2 = 1 then
                            buf.Append ('"') |> ignore
                        else
                            quote <- '\000'

                        i <- after + 1
                    else
                        buf.Append ('\\', slashes) |> ignore
                        i <- after
                elif ch = '"' then
                    quote <- '\000'
                    i <- i + 1
                else
                    buf.Append (ch) |> ignore
                    i <- i + 1
            else if Char.IsWhiteSpace ch then
                flushToken ()
                i <- i + 1
            elif ch = '\\' then
                let mutable slashes = 0

                while i + slashes < len && fmt[i + slashes] = '\\' do
                    slashes <- slashes + 1

                let after = i + slashes

                if after < len && fmt[after] = '"' then
                    buf.Append ('\\', slashes / 2) |> ignore

                    if slashes % 2 = 1 then
                        buf.Append ('"') |> ignore
                    else
                        wasQuoted <- true
                        quote <- '"'

                    i <- after + 1
                else
                    buf.Append ('\\', slashes) |> ignore
                    i <- after
            elif ch = '"' then
                wasQuoted <- true
                quote <- '"'
                i <- i + 1
            elif ch = '\'' then
                wasQuoted <- true
                quote <- '\''
                i <- i + 1
            else
                buf.Append (ch) |> ignore
                i <- i + 1

        if quote <> '\000' then
            raise (
                ArgumentException (
                    "Unterminated quote ("
                    + string quote
                    + ") in command format string.",
                    "line"
                )
            )

        flushToken ()
        List.ofSeq tokens

    type private HoleResolution =
        | ScalarValue of text: string * secret: string voption
        | MultiValues of items: struct (string * bool) list

    let private resolveHole (holeIndex: int) (formatOpt: string voption) (rawObj: obj | null) : HoleResolution =
        let hStr = holeIndex.ToString (CultureInfo.InvariantCulture)

        match rawObj with
        | null -> raise (ArgumentNullException ("hole[" + hStr + "]", "Command hole {" + hStr + "} cannot be null."))
        | :? Secret as s ->
            let value = s.Value

            if isNull value then
                raise (
                    ArgumentNullException (
                        "hole[" + hStr + "]",
                        "Secret value in hole {"
                        + hStr
                        + "} cannot be null."
                    )
                )

            let secretOpt =
                if String.IsNullOrWhiteSpace value then
                    ValueNone
                else
                    ValueSome value

            ScalarValue (value, secretOpt)
        | :? SplitArgs as (SplitArgs raw) ->
            let parts = splitRawLine ("hole[" + hStr + "]") raw
            MultiValues [ for p in parts -> struct (p, false) ]
        | :? CmdArgs as (CmdArgs items) -> MultiValues items
        | :? IEnumerable<string> as xs ->
            let acc = ResizeArray<struct (string * bool)>()

            for item in xs do
                if isNull item then
                    raise (
                        ArgumentNullException (
                            "hole[" + hStr + "]",
                            "Sequence in command hole {"
                            + hStr
                            + "} contains a null element."
                        )
                    )

                acc.Add (struct (item, false))

            MultiValues (List.ofSeq acc)
        | :? FileSystemInfo as fsi -> ScalarValue (fsi.FullName, ValueNone)
        | :? string as str -> ScalarValue (str, ValueNone)
        | :? IFormattable as formattable ->
            let fmtStr =
                match formatOpt with
                | ValueSome f -> f
                | ValueNone -> null

            ScalarValue (formattable.ToString (fmtStr, CultureInfo.InvariantCulture), ValueNone)
        | other ->
            let text = Convert.ToString (other, CultureInfo.InvariantCulture)
            ScalarValue ((if isNull text then "" else text), ValueNone)

    let private applyAlignment (alignment: int voption) (text: string) : string =
        match alignment with
        | ValueNone -> text
        | ValueSome width ->
            let target = abs width

            if text.Length >= target then text
            elif width > 0 then text.PadLeft (target, ' ')
            else text.PadRight (target, ' ')

    let buildFromFormattable (line: FormattableString) : Cmd =
        if isNull (box line) then
            raise (ArgumentNullException (nameof line))

        let fmt = line.Format

        if isNull fmt then
            raise (ArgumentNullException (nameof line))

        let parsedTokens = scanFormatTokens fmt line.ArgumentCount

        if List.isEmpty parsedTokens then
            raise (ArgumentException ("Command resolved to zero tokens; a non-whitespace executable is required.", nameof line))

        let resolvedTokens = ResizeArray<string>()
        let secrets = ResizeArray<string>()
        let seenSecrets = HashSet<string>(StringComparer.Ordinal)
        let mutable isFirstToken = true

        for tok in parsedTokens do
            match tok.Segments with
            | [ Hole (idx, alignOpt, fmtOpt) ] when not tok.WasQuoted ->
                match resolveHole idx fmtOpt (line.GetArgument idx) with
                | MultiValues items ->
                    if alignOpt.IsSome || fmtOpt.IsSome then
                        let iStr = idx.ToString (CultureInfo.InvariantCulture)
                        raise (
                            ArgumentException (
                                "Multi-argument hole {"
                                + iStr
                                + "} cannot specify alignment or format specifiers.",
                                "hole[" + iStr + "]"
                            )
                        )

                    for struct (argVal, isSecret) in items do
                        resolvedTokens.Add (argVal)

                        if isSecret then
                            addSecret secrets seenSecrets argVal
                | ScalarValue (text, secretOpt) ->
                    resolvedTokens.Add (applyAlignment alignOpt text)

                    match secretOpt with
                    | ValueSome s -> addSecret secrets seenSecrets s
                    | ValueNone -> ()
            | segs ->
                let sb = StringBuilder ()

                for seg in segs do
                    match seg with
                    | Literal lit -> sb.Append (lit) |> ignore
                    | Hole (idx, alignOpt, fmtOpt) ->
                        match resolveHole idx fmtOpt (line.GetArgument idx) with
                        | MultiValues _ ->
                            let iStr = idx.ToString (CultureInfo.InvariantCulture)

                            raise (
                                ArgumentException (
                                    "Multi-argument hole {"
                                    + iStr
                                    + "} must appear as a standalone unquoted whitespace-delimited token.",
                                    "hole[" + iStr + "]"
                                )
                            )
                        | ScalarValue (text, secretOpt) ->
                            sb.Append (applyAlignment alignOpt text) |> ignore

                            match secretOpt with
                            | ValueSome s -> addSecret secrets seenSecrets s
                            | ValueNone -> ()

                resolvedTokens.Add (sb.ToString ())

            if isFirstToken then
                isFirstToken <- false

                if
                    resolvedTokens.Count = 0
                    || String.IsNullOrWhiteSpace resolvedTokens[0]
                then
                    let firstHoleOpt =
                        tok.Segments
                        |> List.tryPick (fun seg ->
                            match seg with
                            | Hole (idx, _, _) -> Some idx
                            | Literal _ -> None)

                    match firstHoleOpt with
                    | Some idx ->
                        let iStr = idx.ToString (CultureInfo.InvariantCulture)

                        raise (
                            ArgumentException (
                                "Executable token in hole {"
                                + iStr
                                + "} resolved to empty or whitespace instead of a non-whitespace executable.",
                                "hole[" + iStr + "]"
                            )
                        )
                    | None -> raise (ArgumentException ("Command executable must not be empty or whitespace.", nameof line))

        let exe = resolvedTokens[0]

        let args =
            if resolvedTokens.Count = 1 then
                []
            else
                [ for i = 1 to resolvedTokens.Count - 1 do
                      resolvedTokens[i] ]

        { Executable = exe
          Args = args
          Secrets = List.ofSeq secrets
          WorkDir = ValueNone
          Env = Map.empty
          AcceptExitCodes = ValueNone
          Stdin = EmptyStdin
          Timeout = ValueNone
          ForceRedirected = false
          LineTaps = [] }

    let applyDotnetCliHomeGuard (env: Map<string, string option>) : Map<string, string option> =
        let hasDotnetCliHomeValue =
            env
            |> Map.exists (fun key valueOpt ->
                String.Equals (key, "DOTNET_CLI_HOME", StringComparison.OrdinalIgnoreCase)
                && valueOpt.IsSome)

        if not hasDotnetCliHomeValue then
            env
        else
            let hasExplicitToolsFlag =
                env
                |> Map.exists (fun key _ -> String.Equals (key, "DOTNET_ADD_GLOBAL_TOOLS_TO_PATH", StringComparison.OrdinalIgnoreCase))

            if hasExplicitToolsFlag then
                env
            else
                Map.add "DOTNET_ADD_GLOBAL_TOOLS_TO_PATH" (Some "0") env

    let quoteLogToken (token: string) : string =
        if token.Length = 0 then
            "\"\""
        else
            let mutable needsQuotes = false

            for i = 0 to token.Length - 1 do
                let c = token[i]

                if Char.IsWhiteSpace c || c = '"' || c = '\'' then
                    needsQuotes <- true

            if not needsQuotes then
                token
            else
                let sb = StringBuilder (token.Length + 2)
                sb.Append ('"') |> ignore
                let mutable slashes = 0

                for i = 0 to token.Length - 1 do
                    let c = token[i]

                    if c = '\\' then
                        slashes <- slashes + 1
                    elif c = '"' then
                        sb.Append ('\\', slashes * 2 + 1) |> ignore
                        sb.Append ('"') |> ignore
                        slashes <- 0
                    else
                        if slashes > 0 then
                            sb.Append ('\\', slashes) |> ignore
                            slashes <- 0

                        sb.Append (c) |> ignore

                if slashes > 0 then
                    sb.Append ('\\', slashes * 2) |> ignore

                sb.Append ('"') |> ignore
                sb.ToString ()

/// Builders for standalone multi-argument <c>CmdArgs</c> values interpolated inside <c>cmd</c> holes.
[<RequireQualifiedAccess>]
module CmdArgs =
    /// Empty <c>CmdArgs</c> value splicing zero arguments.
    let empty: CmdArgs = CmdArgs []

    /// Creates a <c>CmdArgs</c> value carrying a single non-secret argument.
    let arg (value: string) : CmdArgs =
        if isNull value then
            raise (ArgumentNullException (nameof value))

        CmdArgs [ struct (value, false) ]

    /// Creates a <c>CmdArgs</c> value carrying a sequence of discrete non-secret arguments.
    let args (values: seq<string>) : CmdArgs =
        if isNull (box values) then
            raise (ArgumentNullException (nameof values))

        let items = ResizeArray<struct (string * bool)>()

        for v in values do
            if isNull v then
                raise (ArgumentNullException (nameof values, "Argument sequence cannot contain null elements."))

            items.Add (struct (v, false))

        CmdArgs (List.ofSeq items)

    /// Conditionally creates a <c>CmdArgs</c> value from <c>values</c> when <c>condition</c> is <c>true</c>, or <c>empty</c> otherwise.
    let argIf (condition: bool) (values: seq<string>) : CmdArgs =
        if isNull (box values) then
            raise (ArgumentNullException (nameof values))

        if not condition then empty else args values

    /// Creates <c>[ flag; value ]</c> when <c>Some value</c> is supplied, or <c>empty</c> when <c>None</c>.
    let opt (flag: string) (value: string option) : CmdArgs =
        if isNull flag then
            raise (ArgumentNullException (nameof flag))

        if String.IsNullOrWhiteSpace flag then
            raise (ArgumentException ("Option flag must not be empty or whitespace.", nameof flag))

        match value with
        | None -> empty
        | Some v ->
            if isNull v then
                raise (ArgumentNullException (nameof value, "Option value cannot be Some null."))

            CmdArgs [ struct (flag, false); struct (v, false) ]

    /// Creates a <c>CmdArgs</c> value carrying a single secret argument.
    let secretArg (value: string) : CmdArgs =
        if isNull value then
            raise (ArgumentNullException (nameof value))

        CmdArgs [ struct (value, true) ]

    /// Creates <c>[ flag; value ]</c> when <c>Some value</c> is supplied, marking <c>value</c> as secret while keeping <c>flag</c> visible.
    let secretOpt (flag: string) (value: string option) : CmdArgs =
        if isNull flag then
            raise (ArgumentNullException (nameof flag))

        if String.IsNullOrWhiteSpace flag then
            raise (ArgumentException ("Option flag must not be empty or whitespace.", nameof flag))

        match value with
        | None -> empty
        | Some v ->
            if isNull v then
                raise (ArgumentNullException (nameof value, "Secret option value cannot be Some null."))

            CmdArgs [ struct (flag, false); struct (v, true) ]

/// Combinators and constructors for building and inspecting <c>Cmd</c> specifications.
[<RequireQualifiedAccess>]
module Cmd =
    /// Constructs a command from an explicit executable name and argument sequence.
    let exec (executable: string) (args: seq<string>) : Cmd =
        if isNull executable then
            raise (ArgumentNullException (nameof executable))

        if String.IsNullOrWhiteSpace executable then
            raise (ArgumentException ("Executable must not be empty or whitespace.", nameof executable))

        if isNull (box args) then
            raise (ArgumentNullException (nameof args))

        let argList = ResizeArray<string>()

        for item in args do
            if isNull item then
                raise (ArgumentNullException (nameof args, "Command arguments cannot contain null elements."))

            argList.Add (item)

        { Executable = executable
          Args = List.ofSeq argList
          Secrets = []
          WorkDir = ValueNone
          Env = Map.empty
          AcceptExitCodes = ValueNone
          Stdin = EmptyStdin
          Timeout = ValueNone
          ForceRedirected = false
          LineTaps = [] }

    /// Parses a raw command line into an executable and discrete arguments using quote-aware splitting.
    let ofLine (line: string) : Cmd =
        let parts = CmdParsing.splitRawLine (nameof line) line

        match parts with
        | [] -> raise (ArgumentException ("Command line must contain a non-whitespace executable.", nameof line))
        | exe :: rest ->
            if String.IsNullOrWhiteSpace exe then
                raise (ArgumentException ("Command executable must not be empty or whitespace.", nameof line))

            exec exe rest

    /// Marks a raw string to be split into zero or more arguments on unquoted whitespace inside a standalone <c>cmd</c> hole.
    let split (raw: string) : SplitArgs =
        if isNull raw then
            raise (ArgumentNullException (nameof raw))

        SplitArgs raw

    /// Wraps a scalar string as a <c>Secret</c> so its value is recorded for redaction as <c>***</c>.
    let secret (value: string) : Secret =
        if isNull value then
            raise (ArgumentNullException (nameof value))

        Secret value

    /// Appends pre-built <c>CmdArgs</c> onto a command.
    let withArgs (cmdArgs: CmdArgs) (c: Cmd) : Cmd =
        CmdParsing.appendCmdArgs cmdArgs c

    /// Appends a single argument onto a command.
    let arg (value: string) (c: Cmd) : Cmd =
        CmdParsing.appendCmdArgs (CmdArgs.arg value) c

    /// Appends a sequence of discrete arguments onto a command.
    let args (values: seq<string>) (c: Cmd) : Cmd =
        CmdParsing.appendCmdArgs (CmdArgs.args values) c

    /// Conditionally appends a sequence of discrete arguments when the condition is <c>true</c>.
    let argIf (condition: bool) (values: seq<string>) (c: Cmd) : Cmd =
        CmdParsing.appendCmdArgs (CmdArgs.argIf condition values) c

    /// Appends <c>[ flag; value ]</c> when <c>Some value</c> is supplied, or leaves the command unchanged when <c>None</c>.
    let opt (flag: string) (value: string option) (c: Cmd) : Cmd =
        CmdParsing.appendCmdArgs (CmdArgs.opt flag value) c

    /// Appends a single secret argument onto a command and registers its value for redaction.
    let secretArg (value: string) (c: Cmd) : Cmd =
        CmdParsing.appendCmdArgs (CmdArgs.secretArg value) c

    /// Appends <c>[ flag; value ]</c> when <c>Some value</c> is supplied, marking <c>value</c> as secret while keeping <c>flag</c> visible.
    let secretOpt (flag: string) (value: string option) (c: Cmd) : Cmd =
        CmdParsing.appendCmdArgs (CmdArgs.secretOpt flag value) c

    /// Overrides the working directory for this command without mutating <c>Environment.CurrentDirectory</c>.
    let workdir (path: string) (c: Cmd) : Cmd =
        if isNull path then
            raise (ArgumentNullException (nameof path))

        if String.IsNullOrWhiteSpace path then
            raise (ArgumentException ("Working directory must not be empty or whitespace.", nameof path))

        { c with WorkDir = ValueSome path }

    /// Sets an environment variable override for this command.
    let env (key: string) (value: string) (c: Cmd) : Cmd =
        if isNull key then
            raise (ArgumentNullException (nameof key))

        if String.IsNullOrWhiteSpace key then
            raise (ArgumentException ("Environment variable name must not be empty or whitespace.", nameof key))

        if isNull value then
            raise (ArgumentNullException (nameof value))

        { c with Env = Map.add key (Some value) c.Env }

    /// Marks an environment variable to be removed from the child process environment.
    let unsetEnv (key: string) (c: Cmd) : Cmd =
        if isNull key then
            raise (ArgumentNullException (nameof key))

        if String.IsNullOrWhiteSpace key then
            raise (ArgumentException ("Environment variable name must not be empty or whitespace.", nameof key))

        { c with Env = Map.add key None c.Env }

    /// Merges a map of environment variable overrides (<c>Some value</c> sets; <c>None</c> unsets) onto this command.
    let envMap (entries: Map<string, string option>) (c: Cmd) : Cmd =
        let merged =
            entries
            |> Map.fold
                (fun acc key valueOpt ->
                    if isNull key || String.IsNullOrWhiteSpace key then
                        raise (ArgumentException ("Environment variable name must not be null or whitespace.", nameof entries))

                    match valueOpt with
                    | Some v when isNull v -> raise (ArgumentNullException (nameof entries, $"Environment variable '{key}' cannot have Some null."))
                    | _ -> Map.add key valueOpt acc)
                c.Env

        { c with Env = merged }

    /// Configures the exit codes treated as successful for this command.
    let acceptExit (codes: seq<int>) (c: Cmd) : Cmd =
        if isNull (box codes) then
            raise (ArgumentNullException (nameof codes))

        let list = List.ofSeq codes

        if List.isEmpty list then
            raise (ArgumentException ("Accepted exit code list must contain at least one exit code.", nameof codes))

        { c with AcceptExitCodes = ValueSome list }

    /// Supplies UTF-8 text to write to child standard input.
    let stdinText (text: string) (c: Cmd) : Cmd =
        if isNull text then
            raise (ArgumentNullException (nameof text))

        { c with Stdin = TextStdin text }

    /// Supplies raw bytes to write to child standard input.
    let stdinBytes (bytes: byte[]) (c: Cmd) : Cmd =
        if isNull bytes then
            raise (ArgumentNullException (nameof bytes))

        { c with Stdin = BytesStdin bytes }

    /// Sets a positive execution timeout override for this command.
    let timeout (span: TimeSpan) (c: Cmd) : Cmd =
        if span <= TimeSpan.Zero then
            raise (ArgumentOutOfRangeException (nameof span, "Command timeout must be greater than zero."))

        { c with Timeout = ValueSome span }

    /// Forces redirected pipe execution for this command instead of using a pseudo-terminal.
    let noPty (c: Cmd) : Cmd =
        { c with ForceRedirected = true }

    /// Registers a line observer callback invoked as lines arrive on child stdout or stderr.
    let tapLines (tap: StdStream -> string -> unit) (c: Cmd) : Cmd =
        if isNull (box tap) then
            raise (ArgumentNullException (nameof tap))

        { c with LineTaps = c.LineTaps @ [ tap ] }

    /// Computes the effective environment overrides for this command, injecting <c>DOTNET_ADD_GLOBAL_TOOLS_TO_PATH=0</c> when <c>DOTNET_CLI_HOME</c> is set without an explicit override.
    let effectiveEnv (c: Cmd) : Map<string, string option> =
        CmdParsing.applyDotnetCliHomeGuard c.Env

    /// Formats a command line for human/diagnostic display, registering <c>cmd.Secrets</c> into the <c>Redactor</c>, masking secrets, and quoting tokens with whitespace.
    let toLogString (redactor: Redactor) (c: Cmd) : string =
        let effectiveRedactor = if isNull (box redactor) then Redactor () else redactor

        effectiveRedactor.RegisterMany (c.Secrets)

        let sb = StringBuilder ()

        sb.Append (CmdParsing.quoteLogToken (effectiveRedactor.Mask c.Executable))
        |> ignore

        for arg in c.Args do
            sb.Append (' ') |> ignore

            sb.Append (CmdParsing.quoteLogToken (effectiveRedactor.Mask arg))
            |> ignore

        effectiveRedactor.Mask (sb.ToString ())

/// Auto-opened typed <c>FormattableString</c> command builder syntax.
[<AutoOpen>]
module CmdSyntax =
    /// Parses an interpolated <c>FormattableString</c> into a <c>Cmd</c>, preserving scalar arguments with spaces and splicing typed collection holes without reflection.
    let cmd (line: FormattableString) : Cmd =
        CmdParsing.buildFromFormattable line
