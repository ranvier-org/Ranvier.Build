---
title: Dry-run --explain, AI mode and wire schemas
description: >-
  Inspect command schemas, dry-run execution plans, renderer modes, and bidirectional Ranvier.Wire
  JSON reports
order: 7
---

# Dry-run `--explain`, AI mode and wire schemas

Every CLI built with `Ranvier.Build` is self-describing and machine-inspectable out of the box —
both for humans reading a terminal and for CI pipelines or AI coding agents driving builds
programmatically.

## Side-effect-free `--schema` and `--explain`

`Ranvier.Build` enforces a strict dry-run guarantee: **neither `--help`, `--schema`, `--explain`,
nor `--explain --json` ever spawns a child process, executes a `Produce` body, or writes/creates
directories on disk.**

### `--schema` (`SchemaDoc`)

Passing `--schema` to the root CLI or any subcommand prints an indented `SchemaDoc`
(`formatVersion = 1`) JSON document describing its `CommandKind`, options (aliases, value kind,
required flag, default preview with secrets masked as `"***"`, fallback `envVar`, closed `choices`,
and `isSensitive`), positional arguments, and recursive subcommands:

```bash
dotnet run --project Build/Build.fsproj -- --schema
dotnet run --project Build/Build.fsproj -- test --schema
```

Because `--schema` sets `ClearsParseErrors = true` with zero token arity, `my-cli deploy --schema`
succeeds even when `deploy` normally requires mandatory positional arguments.

### `--explain` (`ExplainDoc`)

Passing `--explain` walks the target command without side effects:

- Resolves bound CLI options and environment defaults (masking any `Opt.sensitive` value as `***`).
- Evaluates `Input`-bound stage closures and pure skip guards (`when'`, `Stage.whenNot`,
  `whenPlatform`, etc.), recording exact skip reasons.
- Extracts static `Cmd` invocations inside active stages (`Proc.staticCommands`) and formats them
  through `Cmd.toLogString` with secrets masked.
- Queries `Ranvier.Dag.Session.ValidateSync` and non-mutating `Ranvier.Persistence` stamp files to
  report each producer and cached stage's `CacheState`:
  - `WarmMemory` (`[cached in memory]`) when valid in a warm `BuildHost`,
  - `WarmDisk` (`[cached on disk]`) when a matching `FileStampSpec` entry exists on disk,
  - `ComputeRequired` when cold (expanding inner stages if warm, or rendering
    `[depends on: <producers> (not yet computed)]` when cold),
  - `Uncached` when no persistent stamp applies (`--no-cache` or uncached stage).

```bash
# Human-readable plan
dotnet run --project Build/Build.fsproj -- ci --explain --json false

# Structured ExplainDoc JSON
dotnet run --project Build/Build.fsproj -- ci --explain --json
```

## Adaptive renderers and AI environment detection

When a `StageCommand` runs, `Ranvier.Build` selects one of four `IRunRenderer` implementations
without mutating `Console.Out`:

| Renderer | Selected when | Output format |
| --- | --- | --- |
| `SilentJsonRenderer` | `--json` is active (explicitly or via `AiEnvironment`) and `quiet` is not suppressing output. | Keeps stdout pure single-line `RunReportDoc` JSON with zero ANSI or banner noise so tools can parse stdout directly. |
| `GitHubActionsRenderer` | `GITHUB_ACTIONS=true` (and `--json` is off). | Wraps top-level stages in paired `::group::` / `::endgroup::`, emits escaped `::error` / `::warning` / `::notice` commands, and appends a Markdown timing table to `$GITHUB_STEP_SUMMARY` when under GitHub's `1 MiB` (`1,048,576`-byte) cap. |
| `TerminalRenderer` | Interactive TTY outside GitHub Actions (`--json` off). | Updates per-stage `Ranvier.Terminal.TaskStatus` nodes on `BuildHost.Graph`, attaches ConPTY / POSIX PTY to single foreground stages, and renders an inline `Ranvier.Terminal.View.Table` summary within `80` columns without switching to the alternate screen buffer. |
| `PlainRenderer` | Redirected stdout/stderr outside GitHub Actions (`--json` off). | Deterministic ANSI-free UTF-8 stage headers, `[stageName]` parallel line prefixes, and fixed-width ASCII summary table. |

### Lazy AI agent detection (`AiEnvironment`)

`AiEnvironment.detect` checks seven standard agent environment markers lazily per invocation:
`AGENT`, `AI_AGENT`, `CLAUDECODE`, `CODEX_SANDBOX`, `GEMINI_CLI`, `CURSOR_TRACE_ID`, and
`ANTIGRAVITY_AGENT`.

- On a **`StageCommand`**, detecting an agent defaults `--json` to `true` so coding agents receive
  structured `RunReportDoc` failure captures and stage timings instead of spinner frames.

- On an **`ActionCommand`**, `Ranvier.Build` **never** enables unsolicited JSON trailers — plain CLI
  subcommands keep exact stdout fidelity unless you handle `--json` yourself.

- Pass `--json false` on any invocation or set `RANVIER_BUILD_DISABLE_AI=1` in your shell to force
  human rendering inside an agent terminal.

- When `Ranvier.Build.Tui` is mounted (`tui` / `tuiWith`) and an interactive `tui` session is open
  for the workspace, agent CLI invocations automatically forward over a local Unix domain socket
  into the TUI's warm `BuildHost` — returning single-line `RunReportDoc` JSON on `stdout` for
  `StageCommand` runs while preserving plain `stdout` fidelity for `ActionCommand` runs (see
  [Interactive TUI and AI bridge](interactive-tui.md)).

## Bidirectional `Ranvier.Wire` codecs

All three wire documents (`SchemaDoc`, `ExplainDoc`, and `RunReportDoc`) expose public,
reflection-free `Ranvier.Wire.WireCodec<'T>` values in `namespace Ranvier.Build.Wire`:

```fsharp
open System.IO
open Ranvier.Build
open Ranvier.Build.Wire

let inspectSavedReport (reportPath: string) =
    let rawJson = File.ReadAllText(reportPath)

    match RunReportDoc.codec.Decode rawJson with
    | Error err -> failwith $"Invalid report: {err}"
    | Ok report ->
        printfn "Exit code: %d, Outcome: %A" report.ExitCode report.Outcome

        for failure in report.Failures do
            printfn "Failed stage '%s': %A" failure.StageName failure.Detail
```

Every decoder validates `formatVersion = 1` and enforces strict variant tag matching, making
`RunReportDoc.codec`, `ExplainDoc.codec`, and `SchemaDoc.codec` safe for parent orchestrators, CI
bots, and NativeAOT binaries alike.
