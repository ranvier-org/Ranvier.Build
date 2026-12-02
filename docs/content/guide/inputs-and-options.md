---
title: Typed inputs, options and arguments
description: Define reflection-free CLI flags, validated choices, sensitive tokens, and applicative option bundles hashed into Ranvier.Dag
order: 3
---

# Typed inputs, options and arguments

`Ranvier.Build` models every CLI option, positional argument, and composed configuration bundle in a
single type hierarchy rooted at `Input<'T>`:

- `Opt<'T>` inherits `Input<'T>` and wraps a `System.CommandLine` named option (`--configuration`,
  `-q`).

- `Arg<'T>` inherits `Input<'T>` and wraps a positional CLI argument (`<project>`, `<files>...`).

- `Input<'T>` supports applicative composition (`Input.map`, `Input.map2`, `Input.zip`, and
  `input { ... }`) so `Opt<'T>`, `Arg<'T>`, and composed `Input<'T>` records bind directly inside
  `command`, `produce`, and `stage` blocks with zero wrapper conversions.

Because `Ranvier.Build` compiles with `fsc --reflectionfree`, every constructor wires an explicit
monomorphic parser and leaf `Ranvier.Dag.IHasher` rather than calling `System.Type` reflection
binders.

## Constructing options (`Opt.*`)

| Constructor | Type | Behaviour |
| --- | --- | --- |
| `Opt.flag "--quick"` | `Opt<bool>` | Boolean switch (`ZeroOrOne` arity, defaults to `false`). |
| `Opt.string "--output"` | `Opt<string>` | Required single-token string unless given `Opt.def` or `Opt.defFromEnv`. |
| `Opt.stringOption "--tag"` | `Opt<string option>` | Optional string (`None` when omitted, `Some value` when passed). |
| `Opt.strings "--allow-branch"` | `Opt<string list>` | Repeatable multi-token option (`--allow-branch main --allow-branch release`, defaults to `[]`). |
| `Opt.int "--jobs"` / `Opt.int64` / `Opt.float` | `Opt<int>` / `Opt<int64>` / `Opt<float>` | Culture-invariant numeric options returning exit code `2` on invalid input. |
| `Opt.file "--config"` / `Opt.dir "--root"` | `Opt<FileInfo>` / `Opt<DirectoryInfo>` | Legal file-path options hashed by normalized full path string. |
| `Opt.choices "--group" [ ... ]` | `Opt<'T>` | Case-sensitive closed set of `(cliToken, mappedValue)` pairs with shell completions and descriptive error messages. |
| `Opt.choicesIgnoreCase "-c" [ ... ]` | `Opt<'T>` | Case-insensitive variant of `Opt.choices` (ideal for `Debug` / `Release`). |
| `Opt.manyChoices "--target" [ ... ]` | `Opt<'T list>` | Repeatable closed-choice list. |
| `Opt.parse "--port" "port" tryParse` | `Opt<'T>` | Custom `string -> Result<'T, string>` parser hashed by raw CLI token. |

### Option modifiers

Pipe an `Opt<'T>` through modifiers to refine its CLI surface, default resolution, validation, and
caching semantics:

```fsharp
type TargetEnv =
    | Staging
    | Production

let envOpt =
    Opt.choicesIgnoreCase "--env" [ "staging", Staging; "prod", Production ]
    |> Opt.alias "-e"
    |> Opt.def Staging
    |> Opt.description "Deployment environment (staging or prod)"

let apiKeyOpt =
    Opt.stringOption "--api-key"
    |> Opt.defFromEnv "NUGET_API_KEY"
    |> Opt.sensitive
    |> Opt.description "NuGet API key (falls back to NUGET_API_KEY; masked in logs)"

let portOpt =
    Opt.int "--port"
    |> Opt.def 8080
    |> Opt.validate (fun p ->
        if p >= 1024 && p <= 65535 then
            Ok ()
        else
            Error "Port must be between 1024 and 65535.")
```

- **Lazy `Opt.defFromEnv`**: Environment fallback variables are read lazily when an invocation
  parses arguments — never at module initialization time — and `--schema` / `--help` record the
  fallback variable name (`envVar`) without leaking ambient secrets.

- **`Opt.sensitive`**: Marks the option as secret (`isSensitive = true` in `--schema`), masks its
  default preview as `"***"`, and registers any parsed or environment-resolved value in the
  invocation's `Redactor` before any step, renderer, `--explain` walk, or `--report` runs.

- **`Opt.durability`**: Sets the `Ranvier.Dag.InputDurability` (`Volatile`, `Low`, `Medium`, `High`)
  of the underlying `SnapshotInput` for long-lived `BuildHost` sessions.

## Positional arguments (`Arg.*`)

`Arg` mirrors `Opt` for positional parameters:

```fsharp
let targetProject =
    Arg.file "project"
    |> Arg.description "Path to the .fsproj to inspect"

let extraTargets =
    Arg.strings "targets"
    |> Arg.description "Zero or more target names"
```

Available constructors include `Arg.string`, `Arg.stringOption`, `Arg.strings`, `Arg.int`,
`Arg.file`, `Arg.dir`, `Arg.choices`, `Arg.parse`, and `Arg.raw`, paired with `Arg.description`,
`Arg.def`, `Arg.sensitive`, `Arg.hidden`, `Arg.durability`, and `Arg.validate`.

## Applicative composition (`input { ... }`)

Bundle related options into a domain record once using the applicative `input` computation
expression (`let! ... and! ...`), then reuse that `Input<'Config>` across multiple commands,
producers, and stages:

```fsharp
type PackSettings =
    { Configuration: string
      OutputDir: string
      IncludeSymbols: bool }

let packSettings: Input<PackSettings> =
    input {
        let! cfg =
            Opt.choicesIgnoreCase "--configuration" [ "Release", "Release"; "Debug", "Debug" ]
            |> Opt.alias "-c"
            |> Opt.def "Release"
        and! outDir = Opt.string "--output" |> Opt.alias "-o" |> Opt.def "bin"
        and! symbols = Opt.flag "--symbols"

        return
            { Configuration = cfg
              OutputDir = outDir
              IncludeSymbols = symbols }
    }
```

:::info Why `Input.map` and `input { ... }` need no `IHasher<'T>`
Each leaf `Opt` and `Arg` registers its own typed `Ranvier.Dag.SnapshotInput` using its primitive
hasher (`Hasher.string`, `Hasher.int`, `Hasher.bool`, `Hasher.list`, etc.). When a `Produce` rule
or `Stage.cacheByFiles` binds `packSettings`, `Ranvier.Dag` tracks the leaf CLI symbols directly.
Projecting options into custom F# discriminated unions or records never requires writing boilerplate
`IHasher<PackSettings>` implementations, and passing an unrelated CLI flag (such as `--dry-publish`)
never invalidates producers that did not read it.
:::

## Defining shared options once

Each `Opt<'T>` or `Arg<'T>` value allocates a stable `RegisteredSymbol` identity when constructed.
Bind shared options as module-level `let` values (such as `Dotnet.Opts.configuration`) rather than
calling `Opt.string "--configuration"` inside a function on every stage, so multiple stages in the
same `StageCommand` share a single CLI option registration and a single `Ranvier.Dag.Snapshot` key.
