---
title: Incremental producers and disk caching
description: Share single-flight DAG computations with early cutoff and persist content-addressed stage and producer stamps on disk
order: 6
---

# Incremental producers and disk caching

Build scripts regularly compute derived metadata or intermediate artifacts — git commit SHAs, tool
paths, generated code, or bundled assets — needed by several downstream stages. Computing them in a
mutable global variable bypasses CLI flags and `--explain`, while recomputing them inside each stage
duplicates subprocess work.

`Ranvier.Build` models shared computations as `Produce<'T>` rules backed by
[Ranvier.Dag](https://github.com/ranvier-org/Ranvier.Dag.NET) and persists cross-process file stamps
through [Ranvier.Persistence](https://ranvier-org.github.io/Ranvier.Persistence.NET/).

![Leaf Opt/Arg inputs and FileStampSpec digests feed an immutable Ranvier.Dag Snapshot, driving single-flight Produce rules, parallel stages, and FileStateStore disk stamps.](/Ranvier.Build/diagrams/dag-cache-flow.svg)

## Defining `Produce<'T>` rules

### `produce`: derived rule without a custom `IHasher<'T>`

Use `produce "name" { ... }` when a rule returns an arbitrary F# record, list, or handle whose
upstream CLI options or upstream producers determine freshness:

```fsharp
open Ranvier.Build

type SdkInfo = { Version: string; Rid: string }

let sdkInfo: Produce<SdkInfo> =
    produce "sdk-info" {
        let! version = cmd $"dotnet --version" |> Proc.text
        let! rid = Opt.string "--rid" |> Opt.def "linux-x64"
        return { Version = version; Rid = rid }
    }
```

### `produceFirewall`: early cutoff with `Ranvier.Dag.IHasher<'T>`

Use `produceFirewall "name" hasher { ... }` when a producer's **output value** may remain unchanged
even after an upstream input changes — for example reading a version header or `git describe` tag.
`Ranvier.Dag` hashes the returned `'T` and cuts off downstream recomputation whenever the output
hash matches the previous run:

```fsharp
let gitCommit: Produce<string> =
    produceFirewall "git-commit" Ranvier.Dag.Hasher.string {
        return! cmd $"git rev-parse HEAD" |> Proc.text
    }
```

### Single-flight diamond deduplication

Inside a `stage` or another `produce` block, bind any mix of `Input<'T>` and `Produce<'T>` values
with `let! ... and! ...`. When two concurrent branches inside `parallel'` demand the same
`Produce<'T>` rule, `Ranvier.Dag.Session` executes its body **at most once** per invocation and
shares the computed result across all waiters.

```fsharp
let packAll =
    stage "pack artifacts" {
        parallel' 2

        stage "pack docker metadata" {
            let! sha = gitCommit
            cmd $"dotnet build tools/Meta/Meta.fsproj -p:Revision={sha}"
        }

        stage "pack nuget" {
            let! sha = gitCommit
            cmd $"dotnet pack src/Lib/Lib.fsproj -p:SourceRevisionId={sha}"
        }
    }
```

## Persistent disk caching (`FileStampSpec`)

In-memory `Ranvier.Dag` memoization accelerates warm `BuildHost` sessions (such as REPL loops and
multi-command test harnesses). To skip unchanged work across **fresh CLI processes**, attach a
`FileStampSpec` via `Stage.cacheByFiles` or `Produce.cacheByFiles`.

### How stamps are computed

`Cache.fs` computes a collision-resistant `XxHash128` hex digest combining four inputs:

1. **Matched files**: Iterative, symlink-safe traversal under `spec.Root` matching `Include` globs
   and pruning `Exclude` subtrees, hashing each sorted forward-slash relative path together with its
   raw file bytes.
2. **Bound leaf CLI inputs**: Exact `Ranvier.Dag.Snapshot` leaf digests of every `Opt` and `Arg`
   bound by the stage or producer (so changing `-c Release` to `-c Debug` produces a distinct cache
   key, while changing an unbound flag like `--verbose` preserves a cache hit).
3. **Upstream producer hashes**: Transitive stable hashes of all upstream `Produce` dependencies.
4. **Explicit cache key**: The logical `key` string passed to `Stage.cacheByFiles` or
   `Produce.cacheByFiles` (bump `"shaders-v1"` to `"shaders-v2"` when external toolchains change).

### Caching a stage (`Stage.cacheByFiles`)

```fsharp
let compileNativeAssets =
    stage "compile shaders" {
        captureOutput
        cmd $"glslc shaders/main.vert -o artifacts/main.vert.spv"
    }
    |> Stage.cacheByFiles
        "shaders-v1"
        { Root = "."
          Include = [ "shaders/**/*.vert"; "shaders/**/*.frag" ]
          Exclude = [ "**/artifacts/**" ] }
```

On a cold run, `compile shaders` executes and writes its stamp entry atomically through
`Ranvier.Persistence.FileStateStore`, reporting `StageOutcome.Succeeded`. On a warm run in a new
process where no shader file or bound CLI option changed, the stage skips subprocess execution and
reports `StageOutcome.Cached CacheHitSource.DiskCache`.

### Caching a typed producer (`Produce.cacheByFiles`)

`Produce.cacheByFiles` serializes the producer's typed `'T` value alongside its input stamp using a
reflection-free `Ranvier.Wire.WireCodec<'T>`:

```fsharp
open Ranvier.Wire

let assetManifest: Produce<string list> =
    produceFirewall "asset-manifest" (Ranvier.Dag.Hasher.list Ranvier.Dag.Hasher.string) {
        let! lines = cmd $"dotnet run --project tools/ManifestGen" |> Proc.lines
        return Array.toList lines
    }
    |> Produce.cacheByFiles
        "asset-manifest-v1"
        (WireCodec.ofCodec (Codec.list Codec.string))
        { Root = "assets"
          Include = [ "**/*.png"; "**/*.svg" ]
          Exclude = [] }
```

## Cache directory resolution and `--no-cache`

When a `StageCommand` executes (or runs `--explain`), `Ranvier.Build` resolves the effective disk
cache directory in three-tier precedence:

1. Command-level `cacheDir "<path>"` directive (resolved relative to the command's `WorkDir`).
2. `host.CacheDir` on an explicit `BuildHost` (`BuildHostOptions.CacheDir`).
3. `<effectiveWorkDir>/.ranvier-build/cache` automatically whenever `HasDiskCache` is `true`.

Passing `--no-cache` (registered automatically on any `StageCommand` with disk-cached stages or
producers) bypasses reading prior memory and disk cache entries for that invocation while still
writing updated stamps when stages succeed.
