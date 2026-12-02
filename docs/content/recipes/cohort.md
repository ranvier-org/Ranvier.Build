---
title: Cohort packaging and sibling checkouts
description: Pack untraced and .Traced NuGet twins, verify nuspec graphs with packages.cjs, publish safely, and switch sibling Ranvier checkouts
order: 2
---

# Cohort packaging and sibling checkouts

Repositories in `ranvier-org` follow two cross-cutting conventions:

1. Every library publishes both a standard release package (`Ranvier.<Name>`) and a `.Traced` twin
   (`Ranvier.<Name>.Traced`) whose `.nuspec` dependencies and `RanvierTrace=true` assembly metadata
   match across the entire dependency graph.
2. During cross-repo feature work, `Local.Build.props` switches `PackageReference`s to local sibling
   `ProjectReference`s (`<UseLocalRanvier>true</UseLocalRanvier>`), then switches back cleanly to
   published NuGet floors before release.

`Cohort` (`Ranvier.Build.Recipes`) provides ready-made stages and command trees for both workflows.

## Dual `.Traced` packaging (`Cohort.Stages.packDual`)

`Cohort.Stages.packDual` cleans stale `*.nupkg` / `*.snupkg` files inside `OutputDir` (deferred into
`Proc.ofTask` so `--explain` never deletes existing artifacts), packs each project in `Projects`
with `RanvierTrace=false` and `RanvierTrace=true`, and runs `node .github/scripts/packages.cjs`
when that script exists in the repository:

```fsharp
open Ranvier.Build
open Ranvier.Build.Recipes

let packStage =
    Cohort.Stages.packDual
        { Root = "."
          Projects =
              [ "src/Ranvier.Build/Ranvier.Build.fsproj"
                "src/Ranvier.Build.Recipes/Ranvier.Build.Recipes.fsproj" ]
          OutputDir = "bin"
          ExternalCorePackages =
              [ "Ranvier"
                "Ranvier.Wire"
                "Ranvier.Dag"
                "Ranvier.Persistence"
                "Ranvier.Terminal" ] }
```

Projects located outside `src/` (such as database or transport adapters under `adapters/`) are
passed automatically after `--libraries` to `packages.cjs`, while `ExternalCorePackages` are passed
after `--external`.

## Secret-safe NuGet publishing (`Cohort.Stages.nugetPush`)

`Cohort.Stages.nugetPush` binds `--nuget-key` (`Opt.defFromEnv "NUGET_API_KEY"` marked
`Opt.sensitive`) and `--dry-publish`:

```fsharp
let publishStage =
    Cohort.Stages.nugetPush
        { Glob = "bin/*.nupkg"
          SourceUrl = "https://api.nuget.org/v3/index.json" }
```

- When `--dry-publish` is passed, the stage skips cleanly with reason `"--dry-publish enabled"`.
- When `--dry-publish` is **not** passed and neither `--nuget-key` nor `NUGET_API_KEY` is supplied,
  an inner `failIfSkipped` gate fails fast with exit code `1` before invoking `dotnet nuget push`.
- When a key is present, `--api-key` is passed via `Cmd.secretOpt` so logs, `--explain`, and reports
  always render `--api-key ***`.

## Switching sibling checkouts (`Cohort.Commands.dev`)

`Cohort.Commands.dev` constructs a complete `dev` subcommand group (`dev setup`, `dev local`, and
`dev packages`) supporting core `Ranvier` plus any list of `Cohort.SiblingRepo` descriptors:

```fsharp
let devCommand =
    Cohort.Commands.dev
        { Root = "."
          Solution = "Ranvier.Build.slnx"
          CoreRanvierRootDefault = "../Ranvier"
          ExtraSiblings =
              [ { FlagName = "--ranvier-dag-root"
                  PropertyPrefix = "RanvierDag"
                  DefaultRelativePath = "../Ranvier.Dag"
                  MarkerProject = "src/Ranvier.Dag/Ranvier.Dag.fsproj" }
                { FlagName = "--ranvier-persistence-root"
                  PropertyPrefix = "RanvierPersistence"
                  DefaultRelativePath = "../Ranvier.Persistence"
                  MarkerProject = "src/Ranvier.Persistence/Ranvier.Persistence.fsproj" } ] }
```

| Subcommand | Behaviour |
| --- | --- |
| `dev setup` | Runs isolated tool restore and `dotnet restore` on `Solution`. |
| `dev local` | Clones missing sibling checkouts from `https://github.com/ranvier-org/<Repo>.git` when absent, validates each `MarkerProject`, writes XML-escaped (`SecurityElement.Escape`) `<UseLocal*>` and `<*Root>` properties to `Local.Build.props`, and restores `Solution`. |
| `dev packages` | Writes `<UseLocalRanvier>false</UseLocalRanvier>` (and `false` for every `ExtraSiblings` prefix) to `Local.Build.props`, then restores pinned NuGet packages. |

## `Ranvier.Dag` dogfood parity in under 90 lines

Combining `Dotnet`, `Cohort`, and `ShipIt` expresses the entire `10`-command surface of
`Ranvier.Dag/build.fsx` (`tools`, `dev {setup,local,packages}`, `build`, `test` with alias `tests`
and `--group`, `ci`, `format`, `pack`, `publish`, `bump`, and `shipit`) in a compact, declarative
entrypoint — the exact pattern dogfooded by `Ranvier.Build` itself in `Build/Program.fs`.
