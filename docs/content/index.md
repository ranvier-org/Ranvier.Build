---
title: Ranvier.Build
description: Typed reflection-free CLI authoring, incremental build DAGs, content-addressed file caching, and isolated subprocess execution on .NET 10 and NativeAOT
toc: false
---

# Ranvier.Build

Typed CLI applications, incremental build orchestration, content-addressed file caching, and
isolated subprocess execution for .NET 10 and NativeAOT, built on
[Ranvier](https://ranvier-org.github.io/Ranvier/),
[Ranvier.Dag](https://github.com/ranvier-org/Ranvier.Dag),
[Ranvier.Persistence](https://ranvier-org.github.io/Ranvier.Persistence/),
`Ranvier.Wire`, and
[Ranvier.Terminal](https://github.com/ranvier-org/Ranvier.Terminal).

`Ranvier.Build` unifies standalone command-line tools and multi-stage build pipelines behind a
single reflection-free F# DSL: plain CLI actions run with custom exit codes and zero build chrome,
while stage pipelines gain `Ranvier.Dag` memoization, `XxHash128` file-stamp caching, ConPTY /
POSIX PTY streaming, GitHub Actions workflow groups, and structured `Ranvier.Wire` JSON reports.

## Two modes, one DSL

```fsharp
open Ranvier.Build
open Ranvier.Build.Recipes

// 1. Standalone CLI subcommand (ActionCommand): no stage banners, custom exit codes
let lintCmd =
    command "lint" {
        description "Verify F# formatting without modifying files"
        let! target = Arg.dir "path" |> Arg.description "Directory to inspect"
        cmd $"dotnet fantomas --check {target}"
    }

// 2. Incremental DAG rule with early-cutoff output hashing
let gitRevision =
    produceFirewall "git-revision" Ranvier.Dag.Hasher.string {
        return! cmd $"git rev-parse --short HEAD" |> Proc.text
    }

// 3. Cached build pipeline (StageCommand)
let packCmd =
    command "pack" {
        description "Pack libraries stamped with the current commit"

        stage "pack" {
            let! sha = gitRevision
            and! cfg = Dotnet.Opts.configuration
            captureOutput
            cmd $"dotnet pack -c {cfg} -p:SourceRevisionId={sha} -o bin"
        }
        |> Stage.cacheByFiles
            "pack-artifacts-v1"
            { Root = "."
              Include = [ "src/**/*.fs"; "src/**/*.fsproj" ]
              Exclude = [ "**/obj/**"; "**/bin/**" ] }
    }

[<EntryPoint>]
let main argv =
    runCli argv {
        cliName "tool"
        lintCmd
        packCmd
    }
```

## Packages

| Package | Purpose |
| --- | --- |
| `Ranvier.Build` | Core CLI (`command`, `cli`, `Opt`, `Arg`), subprocess runner (`cmd`, `Proc`), incremental DAG rules (`produce`, `produceFirewall`), `Stage` DSL, disk cache, renderers, and `Ranvier.Wire` schemas. |
| `Ranvier.Build.Traced` | Traced twin of `Ranvier.Build`, compiled against the `.Traced` Ranvier package cohort with identical assembly name and API surface. |
| `Ranvier.Build.Recipes` | Composable `.NET`, `EasyBuild.ShipIt` (with CRLF changelog protection), and `ranvier-org` cohort recipes (`Dotnet`, `Cohort`, `ShipIt`). |
| `Ranvier.Build.Recipes.Traced` | Traced twin of `Ranvier.Build.Recipes`, compiled against `Ranvier.Build.Traced`. |

## Where to go next

- [Installation and quick start](guide/introduction.md): project-backed CLIs, single-file `.fsx`
  scripts, NativeAOT publishing, and built-in flags.

- [Commands and CLI trees](guide/cli-and-commands.md): `GroupCommand`, `ActionCommand`, and
  `StageCommand` classification, exit codes, and `Command.context`.

- [Typed inputs, options and arguments](guide/inputs-and-options.md): reflection-free `Opt<'T>` and
  `Arg<'T>`, applicative `input { ... }`, secret redaction, and `Ranvier.Dag.Snapshot` leaf hashing.

- [Processes, interpolation and output readers](guide/commands-and-processes.md): typed `cmd $"..."`
  argument holes, `CmdArgs`, child environment isolation, and `Proc<'T>` readers.

- [Stages, conditions and parallelism](guide/stages-and-pipelines.md): `Stage` vs `PlainStage`,
  pure skip guards, `parallel'`, retries, timeouts, and `finally'` teardown.

- [Incremental producers and disk caching](guide/producers-and-caching.md): `produceFirewall` early
  cutoff, diamond deduplication, `FileStampSpec`, and `Ranvier.Persistence` disk stamps.

- [Dry-run `--explain`, AI mode and wire schemas](guide/inspection-and-wire.md): side-effect-free
  plan inspection, renderers, and `SchemaDoc` / `ExplainDoc` / `RunReportDoc` codecs.

- [End-to-end literate walkthrough](guide/walkthrough.fsx): a complete runnable script combining
  action commands, producers, cached stages, and report decoding.

- [Cohort recipes](recipes/dotnet.md) and [Architecture](architecture/lifetimes-and-concurrency.md):
  ready-made `.NET` / `Cohort` / `ShipIt` modules, `BuildHost` lifecycle, and NativeAOT design.
