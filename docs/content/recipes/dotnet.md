---
title: .NET, Fantomas and NativeAOT recipes
description: Composable restore, build, dual traced test, batched Fantomas formatting, and Windows-safe NativeAOT smoke stages in Ranvier.Build.Recipes
order: 1
---

# `.NET`, Fantomas and NativeAOT recipes

`Ranvier.Build.Recipes` (`namespace Ranvier.Build.Recipes`) packages the recurring `.NET` build,
tool-restore, formatting, and NativeAOT verification patterns shared across F# repositories into
named configuration records and à-la-carte `Opt` / `Stage` / `PlainStage` building blocks.

## Shared `.NET` options (`Dotnet.Opts`)

| Option | Type | CLI surface & default |
| --- | --- | --- |
| `Dotnet.Opts.configuration` | `Opt<string>` | `--configuration` / `-c` (`Release` or `Debug`, case-insensitive, default `"Release"`). |
| `Dotnet.Opts.quick` | `Opt<bool>` | `--quick` / `-q` (skips tool and package restore when `true`). |
| `Dotnet.Opts.skipTests` | `Opt<bool>` | `--skip-tests` (skips test and NativeAOT verification stages when `true`). |
| `Dotnet.Opts.dryFormat` | `Opt<bool>` | `--dry-format` (passes `--check` to Fantomas without rewriting files). |
| `Dotnet.Opts.isCi` | `Opt<bool>` | `--ci` (defaults lazily from the `CI` environment variable). |

## Isolated tool restore (`Dotnet.Stages.restoreToolsIsolated`)

On fresh CI runners, restoring multiple .NET local tools in one shared `dotnet tool restore` call
can collide on SDK tool-cache metadata. `Dotnet.Stages.restoreToolsIsolated root` reads
`.config/dotnet-tools.json` with `System.Text.Json.JsonDocument` and restores each tool through its
own isolated `.config/.tool-restore/<tool>.json` manifest written via `Utf8JsonWriter`:

```fsharp
open Ranvier.Build
open Ranvier.Build.Recipes

let toolsCmd =
    command "tools" {
        description "Restore pinned local .NET tools in isolated manifests"
        Dotnet.Stages.restoreToolsIsolated "."
    }
```

Manifest files under `.config/.tool-restore/` are written strictly inside `Proc.ofTask` at execution
time, so `--schema` and `--explain` never touch the filesystem.

Combine isolated tool restore with `dotnet restore` using `Dotnet.Stages.restore` (automatically
skipped when `--quick` is passed):

```fsharp
let restoreStage =
    Dotnet.Stages.restore
        { Root = "."
          Solution = "MyRepo.slnx"
          IsolateTools = true }
```

## Build, dual `.Traced` tests, and MSBuild SDK isolation

```fsharp
let buildStage =
    Dotnet.Stages.build
        { Projects = [ "src/MyLib/MyLib.fsproj"; "tests/MyLib.Tests/MyLib.Tests.fsproj" ]
          ExtraArgs = [ "-m:1"; "--no-restore" ] }

let testStage =
    Dotnet.Stages.testTracedAndUntraced [ "tests/MyLib.Tests/MyLib.Tests.fsproj" ]
```

- **`Dotnet.Stages.testTracedAndUntraced`** runs each test project twice in `Release` mode — first
  untraced (`RanvierTrace=false`), then against the `.Traced` Ranvier cohort
  (`-p:RanvierTrace=true`).
- **Outer SDK host hygiene**: Every `Dotnet.Stages` invocation unsets inherited host MSBuild SDK
  variables (`MSBUILD_EXE_PATH`, `MSBuildExtensionsPath`, `MSBuildSDKsPath`,
  `MSBuildLoadMicrosoftTargetsReadOnly`, and `MSBUILDENSURESTDOUTFORTASKPROCESSES`) inside the child
  environment so invoking `dotnet run --project Build/Build.fsproj` from a directory with a
  different SDK version never overrides your repository's `global.json`.

## Batched Fantomas formatting (`Dotnet.Stages.fantomas`)

Passing hundreds of `.fs` paths in a single `dotnet fantomas` command can exceed Windows's
`32,767`-character `CreateProcessW` limit. Both `Dotnet.Stages.fantomas` and `fantomasCheck`
discover `.fs` files iteratively (excluding `obj`, `bin`, `dist`, `artifacts`, `docs/output`,
`.nacara`, `node_modules`, `fable_modules`, `.git`, `.superpowers`, and symlink reparse points) and
partition them into deterministic command-line batches under `BatchMaxChars` (`24,000` by default):

```fsharp
let formatSpec: Dotnet.FantomasConfig =
    { Root = "."
      Paths = []
      BatchMaxChars = Dotnet.DefaultBatchMaxChars }

let formatCmd =
    command "format" {
        Dotnet.Stages.restore { Root = "."; Solution = "MyRepo.slnx"; IsolateTools = true }
        Dotnet.Stages.fantomas formatSpec
    }

let ciFormatStage = Dotnet.Stages.fantomasCheck formatSpec
```

## NativeAOT smoke gate & Windows `PATH` sanitization

On Windows developer machines, NativeAOT `ilc` / `link.exe` builds frequently fail for two
environment reasons:

1. `C:\Program Files (x86)\Microsoft Visual Studio\Installer` (`vswhere.exe`) is absent from user
   `PATH`.
2. Accumulated scratch `<temp>\.dotnet\tools` entries bloat `PATH`, or Git's `usr\bin\link.exe`
   shadows MSVC `link.exe`.

`Dotnet.sanitizedAotPath` (and the pure, cross-platform testable `Dotnet.sanitizeAotPathWith`)
cleans a `PATH` string without mutating `Environment.GetEnvironmentVariable "PATH"`:

- Strips scratch `.dotnet\tools` entries while keeping `%USERPROFILE%\.dotnet\tools`.
- Removes `\Git\usr\bin` linker shadows on Windows.
- Deduplicates entries case-insensitively on Windows (ordinal on POSIX).
- Appends `Dotnet.DefaultVsInstallerDir` on Windows when present on disk.

`Dotnet.Stages.aotSmoke` wires that sanitized `PATH` into `dotnet publish` and executes the compiled
native binary immediately afterwards:

```fsharp
let aotGate =
    Dotnet.Stages.aotSmoke
        { Project = "tests/MyLib.AotSmoke/MyLib.AotSmoke.fsproj"
          OutputDir = "artifacts/aot"
          ExecutableName = "MyLib.AotSmoke"
          Rid = System.Runtime.InteropServices.RuntimeInformation.RuntimeIdentifier }
```
