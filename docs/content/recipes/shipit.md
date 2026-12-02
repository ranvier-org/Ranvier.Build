---
title: CRLF-safe EasyBuild.ShipIt releases
description: Automate conventional-commit releases and protect Windows checkouts against silent CRLF front-matter resets
order: 3
---

# CRLF-safe `EasyBuild.ShipIt` releases

Most `ranvier-org` repositories cut releases with
[EasyBuild.ShipIt](https://github.com/easybuild-org/EasyBuild.ShipIt): pushing a `feat` or `fix`
commit to `main` triggers `shipit.yml`, opening or updating a `release/main` pull request updating
each package's `CHANGELOG.md` and `<Version>`; merging that PR with its `chore: release ...` title
triggers `publish.yml` via NuGet Trusted Publishing.

## Why CRLF front matter is dangerous on Windows

Each packaged project stores release state (`last_commit_released`, `include`, `depends_on`, and XML
`<Version>` `updaters`) in the YAML front matter at the top of its `CHANGELOG.md`.

In `EasyBuild.ShipIt` `3.3.0`, a `CHANGELOG.md` checked out on Windows with CRLF (`\r\n`) line
endings (`git config core.autocrlf true`) causes ShipIt to **silently ignore the entire YAML front
matter**, treating every package as an unreleased first release and resetting versions to `0.1.0`.

## `ShipIt.checkChangelogsLf` and `--normalize-lf`

`Ranvier.Build.Recipes.ShipIt` guards every local and CI ShipIt invocation automatically:

```fsharp
open Ranvier.Build.Recipes

match ShipIt.checkChangelogsLf "." false with
| Ok checkedFiles ->
    printfn "Verified %d LF changelog(s)." checkedFiles.Length
| Error diagnostic ->
    eprintfn "%s" diagnostic
```

- Traverses the repository iteratively (excluding `.git`, `node_modules`, `fable_modules`, `bin`,
  `obj`, `artifacts`, `dist`, `.nacara`, `.superpowers`, and symlink reparse points).
- Inspects the YAML front matter (`--- ... ---`) of every `CHANGELOG.md` for `\r` bytes.
- When `normalize = false`, returns an actionable `Error` naming every offending relative path and
  halting before `dotnet shipit` ever runs.
- When `normalize = true` (or when `--normalize-lf` is passed on the CLI), rewrites offending
  changelogs to LF (`\n`) while preserving UTF-8 content and BOM presence.

## Wiring `bump` and `shipit` into a CLI

```fsharp
open Ranvier.Build
open Ranvier.Build.Recipes

let root = __SOURCE_DIRECTORY__ + "/.."

[<EntryPoint>]
let main argv =
    runCli argv {
        cliName "build"
        workdir root

        command "bump" {
            description "Compute release versions with EasyBuild.ShipIt in local mode"
            ShipIt.Stages.bumpLocal root
        }

        ShipIt.Commands.shipit root
    }
```

### Subcommands provided by `ShipIt.Commands.shipit`

| Command | Purpose |
| --- | --- |
| `shipit bump` | Verifies LF changelogs (or normalizes with `--normalize-lf`) and runs `dotnet shipit --mode local`. |
| `shipit generate` | Runs `dotnet shipit` with `--mode <pull-request\|local\|push>` after LF verification. |
| `shipit github` | Runs `dotnet shipit github`, binding `--token` (`Opt.defFromEnv "GITHUB_TOKEN" |> Opt.sensitive`) so tokens are masked as `***` everywhere. |
| `shipit setup` | Ensures `.config/dotnet-tools.json` exists, installs `EasyBuild.ShipIt` (`--tool-version`, default `3.3.0`) when absent, and restores tools in isolation. |
| `shipit init changelog` | Creates an LF `CHANGELOG.md` template if missing. |
| `shipit init project` | Splices XML `/Project/PropertyGroup/Version` `updaters` entries into `CHANGELOG.md` front matter without disturbing trailing top-level YAML keys. |
| `shipit init workflows` / `shipit init github` | Delegates to `dotnet shipit init` to scaffold workflows or GitHub repository permissions (`--org`, redacted `--token`). |

## Lockstep exact-sibling changelogs

When two packages in the same repository set `<RanvierExactSiblingVersions>` to `true` (for example
`Ranvier.Build` and `Ranvier.Build.Recipes`), configure mutual `include` paths and `depends_on` in
LF `CHANGELOG.md` front matter so every version bump updates both packages in lockstep:

```yaml
---
include:
  - ../Ranvier.Build/
  - ../../Directory.Build.props
depends_on:
  - ../Ranvier.Build/
updaters:
  - xml:
      file: Ranvier.Build.Recipes.fsproj
      selector: /Project/PropertyGroup/Version
---
```
