# Ranvier.Build.Tui

Interactive terminal UI, live theme changer (including host-terminal-inherited styling), full-screen
PTY shell passthrough, and microsecond-overhead AI-to-TUI Unix domain socket execution bridge for
`Ranvier.Build` CLIs.

## Quick Start

Open `Ranvier.Build.Tui` and add `tui` inside any `cli`, `runCli`, or `runScriptCli` computation
expression:

```fsharp
open Ranvier.Build
open Ranvier.Build.Tui

[<EntryPoint>]
let main argv =
    runCli argv {
        cliName "build"
        tui

        command "test" {
            description "Run unit and integration checks"
            stage "unit" { cmd "dotnet test" }
        }
    }
```

Invoking `build tui` launches a four-tab interactive workspace (`1 Configure`, `2 Explain`,
`3 Output`, `4 Terminal`) over a warm `BuildHost`. While the TUI is open, AI coding-agent CLI runs
automatically stream through the open TUI over a local Unix domain socket with byte-identical
`stdout`, `stderr`, `--report` files, and exit codes.

## Packages

| Package | Description |
|---|---|
| `Ranvier.Build.Tui` | Standard release build (`net10.0`, exact `[version]` sibling dependency on `Ranvier.Build`) |
| `Ranvier.Build.Tui.Traced` | Traced twin compiled against `Ranvier.Build.Traced` (`[version]` exact sibling dependency) |
