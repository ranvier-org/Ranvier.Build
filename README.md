# Ranvier.Build

Typed CLI applications, incremental build DAGs, content-addressed file caching, and isolated
subprocess execution for .NET and NativeAOT, built on
[`Ranvier`](https://github.com/ranvier-org/Ranvier.NET),
[`Ranvier.Dag`](https://github.com/ranvier-org/Ranvier.Dag.NET),
[`Ranvier.Persistence`](https://github.com/ranvier-org/Ranvier.Persistence.NET),
[`Ranvier.Wire`](https://github.com/ranvier-org/Ranvier.Wire), and
[`Ranvier.Terminal`](https://github.com/ranvier-org/Ranvier.Terminal.NET).

| Package | What it holds |
|---|---|
| [`Ranvier.Build`](src/Ranvier.Build/README.md) | Unified `Input<'T>` / `Opt<'T>` / `Arg<'T>` options, typed `cmd $"..."` holes and `Proc<'T>` readers, `produce` / `produceFirewall` DAG rules, `stage` / `command` / `cli` CEs, `BuildHost`, PTY/redirected subprocess streaming, and `Ranvier.Wire` `--schema`, `--explain`, and `--report` codecs |
| [`Ranvier.Build.Traced`](src/Ranvier.Build/README.md) | The traced twin of `Ranvier.Build`: identical assembly name, namespaces, and version compiled against the `.Traced` Ranvier cohort |
| [`Ranvier.Build.Recipes`](src/Ranvier.Build.Recipes/README.md) | Composable `.NET`, `EasyBuild.ShipIt` (with CRLF YAML front-matter protection), and `ranvier-org` cohort recipes (`Dotnet`, `Cohort`, `ShipIt`) |
| [`Ranvier.Build.Recipes.Traced`](src/Ranvier.Build.Recipes/README.md) | The traced twin of `Ranvier.Build.Recipes`, compiled against `Ranvier.Build.Traced` |
| [`Ranvier.Build.Tui`](src/Ranvier.Build.Tui/README.md) | Interactive terminal UI (`tui` / `tuiWith`), live theme switcher, PTY shell passthrough, and warm AI coding-agent Unix domain socket bridge |
| [`Ranvier.Build.Tui.Traced`](src/Ranvier.Build.Tui/README.md) | The traced twin of `Ranvier.Build.Tui`, compiled against `Ranvier.Build.Traced` |

Target framework: **`net10.0`**. All three libraries compile with `fsc --reflectionfree`,
`<IsAotCompatible>true</IsAotCompatible>`, and XML documentation enforcement, verified in CI by
publishing and running `tests/Ranvier.Build.AotSmoke` under NativeAOT.

## Installation

```bash
dotnet add package Ranvier.Build
dotnet add package Ranvier.Build.Recipes
dotnet add package Ranvier.Build.Tui
```

Or in a standalone single-file `.fsx` build script without a `.fsproj`:

```fsharp
#r "nuget: Ranvier.Build"
#r "nuget: Ranvier.Build.Recipes"
#r "nuget: Ranvier.Build.Tui"
```

## Quick Example

`Ranvier.Build` distinguishes plain CLI actions (`ActionCommand`) from structured incremental build
pipelines (`StageCommand`) at compile time:

```fsharp
open Ranvier.Build
open Ranvier.Build.Recipes
open Ranvier.Build.Tui

let checkCmd =
    command "check" {
        description "Typecheck a project file without build-stage chrome"
        let! project = Arg.file "project" |> Arg.description "Path to .fsproj"
        and! strict = Opt.flag "--strict" |> Opt.alias "-s"
        let flags = if strict then [ "-warnaserror" ] else []
        cmd $"dotnet build {project} --no-restore {flags}"
    }

let gitSha =
    produceFirewall "git-sha" Ranvier.Dag.Hasher.string {
        return! cmd $"git rev-parse --short HEAD" |> Proc.text
    }

let packCmd =
    command "pack" {
        description "Pack libraries stamped with the current commit"

        stage "pack" {
            let! sha = gitSha
            and! cfg = Dotnet.Opts.configuration
            captureOutput
            cmd $"dotnet pack -c {cfg} -p:SourceRevisionId={sha} -o bin"
        }
    }

[<EntryPoint>]
let main argv =
    runCli argv {
        cliName "tool"
        tui
        checkCmd
        packCmd
    }
```

## Architecture & Scoped Primitives

```mermaid
flowchart LR
    CLI["Opt / Arg (Input<'T>)"] --> Snap["Ranvier.Dag Snapshot"]
    Snap --> Prod["Produce / ProduceFirewall"]
    Prod --> Stg["StageScope (PTY / Redirected)"]
    Stg --> Persist["Ranvier.Persistence Disk Cache"]
    Stg --> Wire["Ranvier.Wire (Schema / Explain / Report)"]
    TUI["TuiSession & TuiBridgeServer"] --> Snap
    TUI --> Wire
```

### `BuildHost` Lifecycle

#### Owned State

`BuildHost` owns one `Ranvier.Dag.Engine` retaining memoized `Produce` traces across runs, one
dedicated-thread `Ranvier.Graph` tracking live stage and step telemetry signals (`ActiveStageCount`,
`ActiveStepCount`, `StageStatuses`), and optional `CacheDir` settings for `Ranvier.Persistence`.

#### Explicit Setup vs Automatic Activation

One-shot entry points (`runCli`, `runScriptCli`, and `CliApp.Invoke` without `host`) allocate a
temporary `BuildHost` for the invocation, flush pending cache writes, and dispose it before
returning. Interactive hosts, REPL sessions, and multi-run test harnesses construct
`use host = new BuildHost(?options)` explicitly and pass `host = host` to `CliApp.Invoke`.

#### Default Resolution vs Explicit Wiring

Calling `cli.Invoke(args)` resolves an ephemeral host configured with `BuildHostOptions.Default`.
Retaining in-memory `Ranvier.Dag` rule caches across invocations or overriding `EngineOptions`,
`DeterminismCheck`, `CacheDir`, or `TimeProvider` requires passing an explicit `BuildHost`.

#### Runtime Invariants

All `Produce` demands within an invocation share one `Ranvier.Dag.Session` over an immutable
`Snapshot`. Reactive `Ranvier.Graph` signal mutations execute exclusively on the host's dedicated
graph dispatcher thread, and secret values live in a per-invocation `Redactor` that never persists
across runs on `BuildHost`.

#### Deterministic Disposal

`BuildHost.Dispose()` (and `DisposeAsync()`) cancels in-flight invocation tokens, awaits active
subprocess and teardown completion, flushes registered persistence hooks, drains and disposes the
`Ranvier.Graph` on its dispatcher thread, and disposes `DagEngine`.

### `StageScope` Lifecycle

#### Owned State

Each executing stage scope owns an inherited absolute `WorkDir` (never mutating
`Environment.CurrentDirectory`), an inherited `Env` map, linked stage and step
`CancellationTokenSource` instances, failure evidence captures, and buffered `OutputBuffer` state.

#### Activation & Inheritance

`StageScope` activates automatically when its enclosing `StageCommand` or parent `Stage` schedules
it after evaluating pure skip guards in declaration order. `WorkDir`, `Env`, `AcceptExitCodes`,
`StepTimeout`, and output verbosity inherit downward from `CliApp` to `Command`, parent `Stage`,
child `Stage`, and per-`Cmd` overrides.

#### Runtime Invariants & Deterministic Disposal

Stage `timeout` spans all `retry` attempts while `stepTimeout` resets per step attempt. Stage or
step timeouts fail with `FailureKind.TimedOut` and run `onFailure`, whereas external cancellation
skips `onFailure`, runs `finally'` teardown stages under a bounded grace token, disposes linked
cancellation sources, and records the `ScopeReport` in a `try ... finally` block.

### `TuiSession` & `TuiBridgeServer` Lifecycle

#### Owned State

`TuiSession` owns a UI `Ranvier.Graph` serialized through `QueuedTuiGraphDispatcher`, a
`CommandFormStore`, run and PTY `OutputBuffer` instances, an optional `TuiBridgeServer` bound to a
`< 96`-character (`<= 95`-character target, from documentation: `src/Ranvier.Build.Tui/Bridge.fs`)
Unix domain socket, and a session-owned or caller-supplied `BuildHost`.

#### Activation & Resolution

Invoking `<cli> tui` runs `TuiSession.RunInteractive` on an alternate-screen `Ranvier.Terminal`
session, whereas `TuiSession.CreateHeadless` mounts the workspace in-memory without touching OS
console modes. External AI agent runs attach automatically under `TuiBridgePolicy.AiOnly` when their
`XxHash128` entry fingerprint matches (`ExecuteInTui`) or stream redacted live telemetry when edited
(`TelemetryOnly`).

#### Runtime Invariants & Deterministic Disposal

All UI signal updates and reactive layout passes execute under `uiGate`, `Esc` never exits the TUI,
and a second TUI on a live socket sets `IsListening = false` without unlinking the owner's `.sock`
file. `Dispose()` stops the telemetry timer, unlinks any owned socket whose timestamps match,
cancels active runs and child PTY shells within a `2,000` ms grace budget (from documentation:
`src/Ranvier.Build.Tui/Session.fs`), and disposes the UI graph and owned `BuildHost`.

## Documentation

- [**Documentation Site (`docs/`)**](https://ranvier-org.github.io/Ranvier.Build.NET/) — Full Nacara
  guide, literate `.fsx` walkthrough, cohort recipes, lifecycle architecture, and generated F# API
  reference (`./build.sh docs`).

- [**Core Library Guide (`src/Ranvier.Build/README.md`)**](src/Ranvier.Build/README.md) — Detailed
  reference for `Opt` / `Arg`, `cmd` typed holes, `Proc<'T>`, `produce` / `produceFirewall`,
  `Stage.cacheByFiles`, renderers, and `Ranvier.Wire` codecs.

- [**Recipes Guide (`src/Ranvier.Build.Recipes/README.md`)**](src/Ranvier.Build.Recipes/README.md) —
  Composable `Dotnet`, `Cohort`, and CRLF-safe `ShipIt` stages and command groups.

- [**TUI & AI Bridge Guide (`src/Ranvier.Build.Tui/README.md`)**](src/Ranvier.Build.Tui/README.md) —
  Four-tab interactive terminal UI (`tui` / `tuiWith`), live themes, PTY shell passthrough, and
  Unix domain socket bridge.

## Development

This repository dogfoods `Ranvier.Build`, `Ranvier.Build.Recipes`, and `Ranvier.Build.Tui` in
[`Program.fs`](Build/Program.fs):

On POSIX use `./build.sh`. On Windows use `.\build.cmd` in cmd or PowerShell.
The launcher needs Python 3 and, on the first run, the .NET SDK and native C++ toolchain.
It publishes to `.artifacts/build` and reuses the executable while the Build inputs match.
Use the launcher for cached runs too. It supplies a process argument name distinct from
the `build` subcommand, as required by System.CommandLine.

```bash
./build.sh dev setup
./build.sh tui
./build.sh ci
```

### Common Commands

- `./build.sh tui` launches the interactive four-tab terminal UI and
  warm AI execution socket bridge over the repository's own CLI.

- `./build.sh dev local` configures `Local.Build.props` against
  sibling `Ranvier`, `Ranvier.Dag`, `Ranvier.Persistence`, and `Ranvier.Terminal` checkouts;
  `dev packages` restores pinned NuGet package references.

- `./build.sh test --group dotnet` runs the Expecto + FsCheck suite
  on both untraced and `-p:RanvierTrace=true` builds.

- `./build.sh test --group aot` publishes and runs
  `tests/Ranvier.Build.AotSmoke` under NativeAOT with `TreatWarningsAsErrors=true`.

- `./build.sh format` formats F# sources with Fantomas
  (`--dry-format` checks without rewriting).

- Conventional Commit pull-request titles follow `type(scope): summary` with `[a-z0-9._/-]` scope
  characters (enforced by `.github/scripts/contrib.cjs`).

## License

MIT License — see [`LICENSE`](LICENSE).
