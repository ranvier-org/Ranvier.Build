namespace Ranvier.Build

open System

/// Lazy per-invocation AI agent environment detection honouring <c>RANVIER_BUILD_DISABLE_AI</c>.
module AiEnvironment =
    let private markerVariables =
        [| "AGENT"; "AI_AGENT"; "CLAUDECODE"; "CODEX_SANDBOX"; "GEMINI_CLI"; "CURSOR_TRACE_ID"; "ANTIGRAVITY_AGENT" |]

    let internal isEnabledValue (rawOpt: string option) : bool =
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

    /// Lazily detects whether any supported AI coding-agent marker variable is active in <c>envReader</c>,
    /// returning <c>false</c> when <c>RANVIER_BUILD_DISABLE_AI</c> is enabled.
    let detectWith (envReader: string -> string option) : Lazy<bool> =
        if isNull (box envReader) then
            raise (ArgumentNullException (nameof envReader))

        lazy
            (if isEnabledValue (envReader "RANVIER_BUILD_DISABLE_AI") then
                 false
             else
                 let mutable idx = 0
                 let mutable hit = false

                 while idx < markerVariables.Length && not hit do
                     if isEnabledValue (envReader markerVariables[idx]) then
                         hit <- true

                     idx <- idx + 1

                 hit)

    /// Lazily detects whether any supported AI coding-agent marker variable is active in the current process environment,
    /// returning <c>false</c> when <c>RANVIER_BUILD_DISABLE_AI</c> is enabled.
    let detect () : Lazy<bool> =
        detectWith (fun key ->
            Environment.GetEnvironmentVariable key
            |> Option.ofObj)
