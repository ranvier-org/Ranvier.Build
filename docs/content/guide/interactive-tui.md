---
title: Interactive TUI and AI bridge
description: >-
  Mount a four-tab terminal UI, live theme switcher, PTY shell, and warm AI socket bridge onto any
  Ranvier.Build CLI
order: 8
---

# Interactive TUI and AI bridge

`Ranvier.Build.Tui` turns any `Ranvier.Build` CLI into a responsive terminal workspace without
duplicating option definitions, help text, or stage logic. Adding one `tui` directive mounts a
`tui` subcommand backed by `Ranvier.Terminal` and attaches a local Unix domain socket bridge so AI
coding agents share the running TUI's warm `BuildHost`.

## Quick start

Reference `Ranvier.Build.Tui` alongside `Ranvier.Build`, open `Ranvier.Build.Tui`, and yield `tui`
inside `cli`, `runCli`, or `runScriptCli`:

```bash
dotnet add Build/Build.fsproj package Ranvier.Build.Tui
```

```fsharp
open Ranvier.Build
open Ranvier.Build.Recipes
open Ranvier.Build.Tui

[<EntryPoint>]
let main argv =
    runCli argv {
        cliName "build"
        description "Repository build, test, and release CLI"
        tui

        command "test" {
            description "Run unit and NativeAOT smoke checks"
            let! cfg = Dotnet.Opts.configuration

            stage "unit" {
                cmd $"dotnet test -c {cfg} --no-restore"
            }
        }
    }
```

Launch the interactive workspace from any terminal:

```bash
dotnet run --project Build/Build.fsproj -- tui
```

Notice that `tui` registers itself as an `ActionCommand` in `--help` and `--schema`, while
`TuiSession` automatically filters the `tui` subcommand out of its own `COMMANDS` tree so users do
not recursively launch nested TUI sessions.

## Workspace layout and tabs

On wide terminals (`100` columns by `26` rows or larger, from documentation:
`src/Ranvier.Build.Tui/Views.fs`), `TuiSession` arranges a top navigation bar, a two-column main
workspace (`30`-cell left sidebar + flexible right pane, from documentation:
`src/Ranvier.Build.Tui/Views.fs`) hosting `4` primary tabs (from documentation:
`src/Ranvier.Build.Tui/Views.fs`), and a `2`-row telemetry status bar (from documentation:
`src/Ranvier.Build.Tui/Views.fs`):

- **Tabs `1`–`3` (`Configure`, `Explain`, `Output`)**: The left sidebar displays `COMMANDS` on top
  and dynamically mounts `RUNS (N)` (`[Clear]`) **underneath `COMMANDS` at the bottom of the left
  sidebar** whenever active or settled runs exist.

- **Tab `4` (`Terminal`)**: `COMMANDS` hides automatically. When no runs are present, the left
  sidebar closes completely so the PTY shell spans the full terminal width; when runs exist, the
  left sidebar shows `RUNS (N)` (plus a `STAGES` summary list when viewport height is `18` rows or
  taller, from documentation: `src/Ranvier.Build.Tui/Views.fs`) in place of `COMMANDS`.

| Tab | Shortcut | Purpose |
| --- | --- | --- |
| `1 Configure` | `Alt+1` or `1` | Schema-driven typed form controls, live validation, and a secret-masked CLI preview (`SynthesizedCommand.DisplayPreview`). |
| `2 Explain` | `Alt+2`, `2`, or `Ctrl+E` | Side-effect-free `ExplainDoc` plan queried against the session's warm `BuildHost`, showing `WarmMemory` and `WarmDisk` cache states. |
| `3 Output` | `Alt+3` or `3` | Live stage progress tree (`✓`, `◆`, `↷`, `–`, `✗`) with per-stage log filtering and scrollable `OutputBuffer` history. |
| `4 Terminal` | `Alt+4` or `4` | Full-height interactive ConPTY / POSIX PTY shell (`pwsh`, `$SHELL`, or `ShellOverride`) hosted inside the workspace. |

On compact viewports (`50` to `99` columns wide or `12` to `25` rows tall, from documentation:
`src/Ranvier.Build.Tui/Views.fs`), the left sidebar folds into collapsible top-strip `Cmd`
(`▸ Cmd: ...`, omitted on `4 Terminal`) and `Runs` (`▸ Runs: ...`, shown when runs exist) drawers,
and the status bar condenses to `1` row with a `[▴ Sys]` popup button (from documentation:
`src/Ranvier.Build.Tui/Views.fs`). Below `50` columns or `12` rows (from documentation:
`src/Ranvier.Build.Tui/Views.fs`), the view switches to a minimal resize prompt rather than clipping
controls.

### Schema-driven form synthesis (`CommandFormStore`)

Every command's options and positional arguments map directly from `SchemaDoc` (`formatVersion = 1`,
from documentation: `src/Ranvier.Build/Wire.fs`) to typed controls without reflection:

- **Flags and choices**: `Opt.flag` renders a `BoolToggle`; `Opt.choices` renders a `SingleChoice`
  dropdown or a `MultiChoice` checklist for list-valued choice options.

- **Scalars and token lists**: Numeric, string, file, and directory inputs validate inline via
  `ScalarInput`, while repeatable options and multi-value arguments edit discrete `TokenList` items
  without shell word-splitting hazards.

- **Sensitive inputs**: Options marked `Opt.sensitive` use `SecretInput`, tracking whether an
  environment default is set without revealing its value and masking any typed override as `***` in
  previews and run summaries.

## Keyboard navigation and Vim-safe `Esc`

`Ranvier.Build.Tui` enforces predictable keyboard ergonomics so modal editors, shell sessions, and
in-flight builds never collide:

| Shortcut | Action |
| --- | --- |
| `Ctrl+R` | Synthesizes discrete `ExecutionArgs` for the selected command, starts an asynchronous run on `TuiSession.Host`, and switches to `3 Output`. |
| `Ctrl+E` | Opens `2 Explain` for the currently configured command arguments without spawning processes. |
| `Ctrl+D` | Resets all modified fields on the selected command back to their schema defaults. |
| `Ctrl+T` | Opens the live theme switcher modal (cycling previews immediately with repeated `Ctrl+T` or arrow keys). |
| `Alt+K` | Clears completed (`✓`, `✗`, `–`) entries from `RUNS` while keeping active runs intact. |
| `Ctrl+C` | Cancels the selected active run outside `4 Terminal`, or displays a `Press Ctrl+Q to quit TUI` reminder when idle. |
| `Esc` | Dismisses modals, popups, focused text inputs, or compact drawers step by step — **never** exits the TUI. |
| `Ctrl+Q` | Exits immediately when idle, or opens a confirmation modal if runs are still in flight. |
| `Ctrl+Tab` | Escapes focus from the `4 Terminal` PTY shell back to the TUI tab bar (every other key inside `4 Terminal` passes straight to the child shell). |

## Live themes and `tui-prefs.json`

`TuiTheme.builtIn` ships `6` palettes (from documentation: `src/Ranvier.Build.Tui/Themes.fs`):

- **`Terminal Inherited` (`inherited`, default)**: Uses `Color.Default` surfaces and ANSI `16`-color
  indices (`Color.Indexed`, from documentation: `src/Ranvier.Build.Tui/Themes.fs`) with reverse
  selection highlights so the TUI matches your terminal emulator's native palette and transparency.

- **True-color presets**: `Ranvier Dark` (`ranvier-dark`), `Ranvier Light` (`ranvier-light`),
  `Catppuccin Mocha` (`catppuccin-mocha`), `Nord` (`nord`), and `Solarized Dark` (`solarized-dark`).

Selecting a theme in `Ctrl+T` persists a `TuiPrefsDoc` (`formatVersion = 1`, from documentation:
`src/Ranvier.Build.Tui/Themes.fs`) to `<CacheDir>/tui-prefs.json` whenever a cache directory is
configured, restoring your chosen palette on subsequent launches.

## Customizing `tuiWith` and `TuiOptions`

Use `tuiWith` to customize the subcommand name, append custom `TuiTheme` palettes, override the
interactive shell, or widen socket forwarding policy:

```fsharp
open Ranvier.Build
open Ranvier.Build.Tui

let app =
    cli {
        cliName "forge"

        tuiWith (fun opts ->
            { opts with
                CommandName = "ui"
                DefaultTheme = TuiTheme.ranvierDark
                BridgePolicy = TuiBridgePolicy.AllExternal
                VersionLabel = Some "0.2.0" })

        command "build" {
            stage "compile" { cmd $"dotnet build" }
        }
    }
```

## AI coding-agent socket bridge

While `build tui` is running in your terminal, non-interactive CLI invocations from AI coding agents
(`CLAUDECODE`, `CODEX_SANDBOX`, `GEMINI_CLI`, `CURSOR_TRACE_ID`, `ANTIGRAVITY_AGENT`, `AI_AGENT`, or
`AGENT`) automatically discover the TUI's local Unix domain socket:

- **Same script/binary (`[AI]` in `RUNS`)**: When the caller's `XxHash128` entry fingerprint matches
  the running TUI, the invocation executes inside the TUI's warm `BuildHost` (`ExecuteInTui`),
  reusing in-memory `Ranvier.Dag` memoization while returning identical `stdout` (including
  single-line `RunReportDoc` JSON on `StageCommand`), `stderr`, `--report` files, and exit codes to
  the agent.

- **Edited `.fsx` script or rebuilt binary (`[AI*]` in `RUNS`)**: When fingerprints differ, the TUI
  switches that connection to `TelemetryOnly` so the caller runs its newly edited code locally while
  streaming live redacted stage progress and output into the open TUI.

- **Zero-wait fallback and opt-out**: If no TUI is open, a single `File.Exists` check falls back to
  local execution with zero network wait. Set `RANVIER_BUILD_NO_TUI_BRIDGE=1` on any command to
  bypass the bridge explicitly, or configure `BridgePolicy = TuiBridgePolicy.Disabled`.

## Headless rendering for tests and previews

`TuiSession.CreateHeadless` mounts the full reactive view tree, `CommandFormStore`, and optional
socket bridge onto an in-memory `Ranvier.Terminal.Frame` without touching OS console modes:

```fsharp
open Ranvier.Build
open Ranvier.Build.Tui
open Ranvier.Terminal

let renderPreview (app: CliApp) =
    let opts =
        { TuiOptions.Default with
            BridgePolicy = TuiBridgePolicy.Disabled
            DefaultTheme = TuiTheme.ranvierDark }

    use session = TuiSession.CreateHeadless(app, options = opts, initialWidth = 124, initialHeight = 35)
    let frame = Frame.create 124 35
    session.RenderFrame(frame) |> ignore
    frame
```

Every `TuiSession` behavioral guarantee — keyboard routing, theme switching, responsive breakpoints,
and live AI socket forwarding — is deterministic and testable in CI and under NativeAOT without a
real TTY.
