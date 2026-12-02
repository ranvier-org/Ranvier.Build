# Ranvier.Build

Reflection-free, NativeAOT-compatible CLI authoring, incremental build orchestration, isolated
subprocess execution, and persistent file caching on `net10.0`.

## Quickstart

```fsharp
open Ranvier.Build

let configOpt =
    Opt.choicesIgnoreCase "--configuration" [ "Release", "Release"; "Debug", "Debug" ]
    |> Opt.alias "-c"
    |> Opt.def "Release"
    |> Opt.description "Build configuration"

let stampRule =
    produceFirewall "git-describe" Ranvier.Dag.Hasher.string {
        return! cmd $"git describe --always --dirty" |> Proc.text
    }

let buildStage =
    stage "build" {
        let! cfg = configOpt
        and! stamp = stampRule
        captureOutput
        cmd $"dotnet build -c {cfg} -p:InformationalVersion={stamp}"
    }
    |> Stage.cacheByFiles
        "build-lib"
        { Root = "."
          Include = [ "src/**/*.fs"; "src/**/*.fsproj" ]
          Exclude = [ "**/obj/**"; "**/bin/**" ] }

[<EntryPoint>]
let main argv =
    runCli argv {
        cliName "build"
        command "ci" { buildStage }
    }
```

## Core Capabilities

### 1. Unified CLI Inputs (`Input<'T>`, `Opt<'T>`, `Arg<'T>`)

`Opt<'T>` and `Arg<'T>` inherit from `Input<'T>` with monomorphic constructors that compile cleanly
under `fsc --reflectionfree`:

| Constructor family | Purpose |
|---|---|
| `Opt.flag`, `Opt.string`, `Opt.stringOption`, `Opt.int`, `Opt.int64`, `Opt.float` | Typed scalar options hashed into `Ranvier.Dag.Snapshot` |
| `Opt.file`, `Opt.dir`, `Opt.strings` | Path options and multi-value string lists |
| `Opt.choices`, `Opt.choicesIgnoreCase`, `Opt.manyChoices`, `Opt.parse` | Validated enum/DU choices and custom parsers returning exit code `2` on invalid tokens |
| `Opt.sensitive`, `Opt.defFromEnv`, `Opt.durability` | Per-invocation secret masking (`***`), lazy environment defaults, and `Ranvier.Dag` durability tiers |
| `Input.map`, `Input.zip`, `Input.traverse`, `input { ... }` | Applicative option bundles requiring no extra `IHasher<'U>` on projected F# types |

### 2. Safe Command Construction (`cmd` & `Proc<'T>`)

`cmd $"..."` inspects `FormattableString` arguments without reflection so arguments with spaces
never split accidentally:

- **Scalar holes** (`string`, `FileSystemInfo`, culture-invariant `IFormattable`) become one
  `ArgumentList` entry (or splice cleanly into adjacent prefixes like `-p:OutDir={dir}`).

- **Sequence & split holes** (`seq<string>`, `Cmd.args`, `Cmd.split`) expand to zero or more
  discrete arguments when placed standalone.

- **Secret holes** (`Cmd.secret`, `Cmd.secretOpt`) pass the raw value to the child process while
  registering it in the invocation's `Redactor` so logs, `--explain`, and `--report` mask it as
  `***`.

- **Windows `DOTNET_CLI_HOME` safety**: Setting `DOTNET_CLI_HOME` on a child command or stage
  automatically injects `DOTNET_ADD_GLOBAL_TOOLS_TO_PATH=0` unless explicitly overridden.

`Proc<'T>` separates streaming commands (`Proc.run` / yielded `Cmd`) from structured capture
(`Proc.text`, `Proc.raw`, `Proc.lines`, `Proc.json`, and non-throwing `Proc.attempt`).

### 3. Single-Block CEs & Disjoint Command Kinds

`command "name" { ... }` classifies statically into one of three kinds:

| Kind | Triggered by | Built-in behaviour |
|---|---|---|
| `Group` | Yielding child `Command`s | Registers `--schema` and `--explain`; requires a subcommand (exit `2` when omitted) |
| `Action` | Binding `Input`s / running `Cmd`, `Proc`, or `CommandContext` handlers | Plain CLI tool mode: custom `int` exit codes, zero stage banners, zero unsolicited `--json` trailer |
| `Stages` | Yielding `Stage` / `PlainStage` workflows | Build pipeline mode: stage timings, GHA groups/annotations, `--report <path>`, and `--no-cache` when disk-cached |

### 4. Incremental `Produce` Rules & Persistent Disk Cache

- **`produce` and `produceFirewall`**: Backed by `Ranvier.Dag.Engine` single-flight sessions.
  `produceFirewall` hashes outputs with an explicit `Ranvier.Dag.IHasher<'T>` for early cutoff.

- **`Stage.cacheByFiles` and `Produce.cacheByFiles`**: Compute deterministic xxHash128 digests over
  sorted relative paths, file contents, bound CLI leaf digests, and upstream producer hashes,
  persisting entries atomically via `Ranvier.Persistence.FileStateStore`.

- **Side-effect-free `--explain`**: Inspects warm memory and disk cache readiness and expands
  `Input`-bound stages without spawning any child process or mutating files.

### 5. `BuildHost` and `StageScope` Semantics

#### `BuildHost`

- **Owned state**: Owns `DagEngine` (`Ranvier.Dag.Engine`), a dedicated-thread `Graph`
  (`Ranvier.Graph`) publishing `ActiveStageCount`, `ActiveStepCount`, and `StageStatuses`, and
  optional `CacheDir` configuration.

- **Activation & resolution**: `runCli`, `runScriptCli`, and `CliApp.Invoke` without `host` create
  and dispose an ephemeral `BuildHost` automatically; warm REPLs and test runners construct
  `new BuildHost(?options)` explicitly and pass `host = host` to retain memoized DAG state or
  customize `EngineOptions`, `DeterminismCheck`, `CacheDir`, or `TimeProvider`.

- **Invariants & disposal**: Graph mutations run solely on the dedicated dispatcher thread,
  `Redactor` instances stay invocation-scoped, and `Dispose()` / `DisposeAsync()` cancels active
  invocations, awaits subprocesses, flushes persistence hooks, and disposes `Graph` and
  `DagEngine`.

#### `StageScope`

- **Owned state**: Owns inherited `WorkDir` and `Env` maps (never mutating process globals), linked
  `CancellationTokenSource` budgets, step failure captures, and `OutputBuffer` state.

- **Activation, invariants & disposal**: Activated automatically per scheduled stage with downward
  directive inheritance; distinguishes stage/step timeouts (`FailureKind.TimedOut`, running
  `onFailure`) from external cancellation (skipping `onFailure`, running `finally'` under a grace
  budget), and disposes tokens deterministically in `try ... finally`.

## Packages

| Package | Description |
|---|---|
| `Ranvier.Build` | Standard release build (`net10.0`, `--reflectionfree`, `<IsAotCompatible>true</IsAotCompatible>`) |
| `Ranvier.Build.Traced` | Identical assembly and API surface compiled against the `.Traced` Ranvier package cohort |
