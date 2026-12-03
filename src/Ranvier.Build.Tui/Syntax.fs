namespace Ranvier.Build.Tui

open System
open Ranvier.Build

[<Sealed>]
type internal TuiCliExtension(options: TuiOptions) =
    do
        if
            isNull options.CommandName
            || String.IsNullOrWhiteSpace options.CommandName
        then
            raise (ArgumentException ("TuiOptions.CommandName must not be null or whitespace.", nameof options))

        if isNull options.Description then
            raise (ArgumentNullException ("Description"))

    let cmdName = options.CommandName.Trim ()

    interface ICliExtension with
        member _.Id = "tui"

        member _.CreateCommands(getApp) =
            [ command cmdName {
                  description options.Description

                  fun (ctx: CommandContext) ->
                      let selfApp = getApp ()
                      TuiSession.RunInteractive (selfApp, options = options, cancellationToken = ctx.CancellationToken)
              } ]

        member _.TryIntercept(request) =
            TuiBridgeClient.tryForward options.BridgePolicy options.SocketPathOverride options.EntryFingerprintOverride request

/// Auto-opened computation-expression directives mounting the interactive <c>tui</c> subcommand and AI execution bridge inside <c>cli { ... }</c>, <c>runCli</c>, and <c>runScriptCli</c>.
[<AutoOpen>]
module TuiSyntax =
    /// Mounts the <c>tui</c> interactive terminal UI subcommand and low-overhead AI socket bridge with <see cref="P:Ranvier.Build.Tui.TuiOptions.Default"/>.
    let tui: CommandDirective = CommandDirectives.extension (TuiCliExtension (TuiOptions.Default))

    /// Mounts the interactive terminal UI subcommand and AI socket bridge customized by applying <c>configure</c> to <see cref="P:Ranvier.Build.Tui.TuiOptions.Default"/>.
    let tuiWith (configure: TuiOptions -> TuiOptions) : CommandDirective =
        if isNull (box configure) then
            raise (ArgumentNullException (nameof configure))

        let configured = configure TuiOptions.Default
        CommandDirectives.extension (TuiCliExtension (configured))
