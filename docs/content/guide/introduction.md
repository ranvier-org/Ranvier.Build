---
title: Installation and quick start
description: >-
  Set up Ranvier.Build in a compiled .fsproj, a single-file .fsx script, or a NativeAOT binary
order: 1
---

# Installation and quick start

`Ranvier.Build`, `Ranvier.Build.Recipes`, and `Ranvier.Build.Tui` target `net10.0` and compile with
`fsc --reflectionfree` and `<IsAotCompatible>true</IsAotCompatible>`. You can host them inside a
compiled `Build.fsproj` console project, run them directly from F# Interactive
(`dotnet fsi --exec`), or publish them as a single self-contained NativeAOT binary.

## Compiled `Build.fsproj` (recommended for repositories)

A tiny console project gives instant incremental startup, full IDE/analyzer support via `rfs`, and
zero NuGet script-resolution overhead in CI:

```bash
dotnet new console -lang F# -o Build
dotnet add Build/Build.fsproj package Ranvier.Build
dotnet add Build/Build.fsproj package Ranvier.Build.Recipes
dotnet add Build/Build.fsproj package Ranvier.Build.Tui
```

Author `Build/Program.fs`:

```fsharp
open Ranvier.Build
open Ranvier.Build.Recipes
open Ranvier.Build.Tui

let root = __SOURCE_DIRECTORY__ + "/.."

[<EntryPoint>]
let main argv =
    runCli argv {
        cliName "build"
        description "Repository build and validation CLI"
        workdir root
        tui

        command "build" {
            description "Restore and compile the solution"
            Dotnet.Stages.restore { Root = root; Solution = "MyApp.slnx"; IsolateTools = true }
            Dotnet.Stages.build { Projects = [ "MyApp.slnx" ]; ExtraArgs = [ "-m:1"; "--no-restore" ] }
        }
    }
```

Run any command or launch the interactive terminal UI through `dotnet run`:

```bash
dotnet run --project Build/Build.fsproj -- tui
dotnet run --project Build/Build.fsproj -- build -c Release
dotnet run --project Build/Build.fsproj -- build --explain
dotnet run --project Build/Build.fsproj -- --schema
```

## Standalone `.fsx` build scripts

For single-file scripts without a `.fsproj`, use `runScriptCli` (which strips the `fsi` host binary
and `.fsx` path automatically via `Args.scriptArgs` and infers the script filename via
`Args.scriptName`):

```fsharp
#r "nuget: Ranvier.Build"
#r "nuget: Ranvier.Build.Recipes"
#r "nuget: Ranvier.Build.Tui"

open Ranvier.Build
open Ranvier.Build.Tui

exit (
    runScriptCli {
        description "Single-file task runner"
        tui

        command "hello" {
            let! name = Opt.string "--name" |> Opt.def "world"
            let! ctx = Command.context
            ctx.Out.WriteLine($"Hello, {name}!")
        }
    }
)
```

Always pass `--exec` when invoking `dotnet fsi` from non-interactive shells or CI so FSI exits
immediately instead of entering a REPL loop:

```bash
dotnet fsi --exec build.fsx -- hello --name Ranvier
```

## Publishing as a NativeAOT binary

Because every parser, `FormattableString` command builder, and `Ranvier.Wire` JSON codec is
monomorphic and reflection-free, a CLI built on `Ranvier.Build` publishes cleanly with
`<PublishAot>true</PublishAot>`:

```xml
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net10.0</TargetFramework>
    <PublishAot>true</PublishAot>
    <TreatWarningsAsErrors>true</TreatWarningsAsErrors>
  </PropertyGroup>
  <ItemGroup>
    <Compile Include="Program.fs" />
    <PackageReference Include="Ranvier.Build" Version="0.2.0" />
    <PackageReference Include="Ranvier.Build.Tui" Version="0.2.0" />
  </ItemGroup>
</Project>
```

## Traced package twins (`.Traced`)

Every Ranvier library publishes an untraced package alongside a `.Traced` twin that enables
per-graph reactive event logging on `Ranvier.Graph`. Switch your project conditionally in MSBuild
when diagnosing reactive graph telemetry:

```xml
<PropertyGroup>
  <RanvierPackageSuffix Condition="'$(RanvierTrace)' == 'true'">.Traced</RanvierPackageSuffix>
</PropertyGroup>

<ItemGroup>
  <PackageReference Include="Ranvier.Build$(RanvierPackageSuffix)" Version="0.2.0" />
  <PackageReference Include="Ranvier.Build.Recipes$(RanvierPackageSuffix)" Version="0.2.0" />
  <PackageReference Include="Ranvier.Build.Tui$(RanvierPackageSuffix)" Version="0.2.0" />
</ItemGroup>
```

## Built-in CLI flags and exit codes

`Ranvier.Build` attaches inspection flags automatically according to each command's static kind
(yielding cleanly if your command defines an option of the same name or reserves it via `reserve`):

| Flag | Available on | Behaviour |
| --- | --- | --- |
| `--help`, `-h` | Every command | Prints usage, subcommands, options, and defaults; exits `0`. |
| `--schema` | Every command | Emits `SchemaDoc` (`formatVersion = 1`) JSON describing the command tree; exits `0` without running anything. |
| `--explain` | Every command | Prints a side-effect-free execution plan (or `ExplainDoc` JSON with `--json`) without starting processes or writing files; exits `0`. |
| `--json [true\|false]` | Every command | Enables structured JSON mode (auto-enabled on `StageCommand` when an AI coding agent environment is detected; `--json false` forces human output). |
| `--report <path>` | `StageCommand` only | Writes `RunReportDoc` JSON to `<path>` after execution while keeping normal console rendering. |
| `--no-cache` | `StageCommand` with disk cache | Bypasses reading prior `Stage.cacheByFiles` and `Produce.cacheByFiles` entries while writing fresh stamps on success. |

Exit codes follow a deterministic four-code contract:

| Exit code | Meaning |
| --- | --- |
| `0` | Command or stage pipeline succeeded, or `--help` / `--schema` / `--explain` completed. |
| `1` | Stage failed, step or stage timed out, or an `ActionCommand` returned `Error _` or threw (`ActionCommand` handlers returning `int` propagate their exact return code). |
| `2` | CLI parse or validation error, missing subcommand on a `GroupCommand`, or `Ranvier.Dag.CycleDetected`. |
| `130` | External `CancellationToken` cancellation, command-level `timeout`, or `ThreadInterruptedException` (`Ctrl-C` / FSI cancel). |
