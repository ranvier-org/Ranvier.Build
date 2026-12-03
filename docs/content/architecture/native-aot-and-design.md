---
title: Reflection-free and NativeAOT architecture
description: How Ranvier.Build achieves fsc --reflectionfree, zero trim/AOT warnings, and FS0041-free computation expressions
order: 2
---

# Reflection-free and NativeAOT architecture

All three packages — `Ranvier.Build`, `Ranvier.Build.Recipes`, and `Ranvier.Build.Tui` — compile
with `<RanvierAotClean>true</RanvierAotClean>`, which enables two strict compiler gates in
`Directory.Build.targets`:

1. **`fsc --reflectionfree`**: The F# compiler rejects reflection-emitting constructs at compile
   time, including `typeof<'T>`, `typedefof<_>`, F# quotation reflection, synthetic `%+A`
   record/union `ToString()` generation, and `sprintf` / non-`string` `$"{x}"` format specifiers
   backed by `FSharp.Core.PrintfImpl`.

2. **`<IsAotCompatible>true</IsAotCompatible>` + zero-`<NoWarn>` NativeAOT gates**: Every CI run
   publishes both `tests/Ranvier.Build.AotSmoke` and `Build/Build.fsproj` (with `tui` mounted) under
   NativeAOT (`ilc`) with `<TrimmerSingleWarn>false</TrimmerSingleWarn>`,
   `<TreatWarningsAsErrors>true</TreatWarningsAsErrors>`, and zero `<NoWarn>` suppressions across
   the entire dependency closure (including `FSharp.Core` and `Ranvier.Terminal` `0.1.4+`).

3. **Automatic consumer `--reflectionfree` on `PublishAot=true`**: `Ranvier.Build` ships
   `build/Ranvier.Build.targets` and `buildTransitive/Ranvier.Build.targets` (and their `.Traced`
   counterparts), which default `--reflectionfree` and `Tailcalls=false` whenever a referencing F#
   project sets `PublishAot=true` (opt out via
   `<RanvierBuildReflectionFree>false</RanvierBuildReflectionFree>`).

## Monomorphic `System.CommandLine` bindings

`System.CommandLine`'s convenience overloads rely on `System.Type` converters that trigger
trim/AOT warnings or fail under `--reflectionfree`. In `Inputs.fs`, every `Opt` and `Arg` factory
wires two explicit delegates instead:

- A monomorphic `CustomParser` (`Func<ArgumentResult, 'T>`) guarded by `singleTokenParser` so bare
  flags with zero tokens never index out of bounds.
- A monomorphic `DefaultValueFactory` paired with a typed `Ranvier.Dag.SnapshotInput<'Leaf>` and
  primitive `Ranvier.Dag.IHasher<'Leaf>`.

## Zero `PrintfImpl` string formatting

Under F#, interpolating a non-`string` value such as `$"{count} error(s)"` lowers through
`PrintfModule` / `PrintfImpl`, pulling reflection-heavy formatting tables into the assembly. Across
`Ranvier.Build` and `Ranvier.Build.Recipes`, internal diagnostic and renderer formatting uses
explicit `Int32.ToString(CultureInfo.InvariantCulture)` concatenation or `StringBuilder`, keeping
`PrintfFormat` / `PrintfModule` metadata references in `Ranvier.Build.dll` and
`Ranvier.Build.Recipes.dll` at `0`.

Meanwhile, user-facing `cmd $"..."` takes `System.FormattableString` directly — a standard .NET BCL
type constructed by the compiler with an `object[]` argument array and composite format string — so
callers write ergonomic `cmd $"dotnet test {proj} -m:{jobs}"` with zero reflection!

## Disjoint `[<Struct>]` computation expressions without `FS0041`

Supporting multiple authoring styles inside a single `stage "..." { ... }` or
`command "..." { ... }` block in F# easily triggers `FS0041` overload-resolution errors if `Yield`,
`Bind`, `Combine`, or `Run` share overlapping generic type parameters.

`Ranvier.Build` avoids `FS0041` and heap closures by partitioning CE state into mutually disjoint,
non-generic `[<Struct>]` carrier types:

### In `StageBuilder` (`Stage.fs`)

| Struct carrier | Represents | Returns from `Run` |
| --- | --- | --- |
| `LeafStageBody` | Pure `StageDirective`s, `Cmd`s, `Proc<unit>` steps, and nested `PlainStage`s (`0` CLI/DAG bindings). | `PlainStage` (`:> Stage`) |
| `UnboundStageBody` | Parent stage containing at least one child `Stage` (carrying child CLI symbols, producers, or disk caches). | `Stage` |
| `InputStageBody` | Stage starting with `let! ... and! ...` over `Input<'T>` values. | `Stage` |
| `DepStageBody` | Stage starting with `let! ... and! ...` over `StageDep<'T>` (`Produce<'T>` + `Input<'T>`). | `Stage` |

Because `Bind` returns `InputStageBody` or `DepStageBody` while continuation bodies require
`LeafStageBody`, placing a second `Opt` after a `Proc` step or hiding an `Opt`-carrying `Stage`
inside a `let!` closure is rejected at compile time (verified in CI by
`Ranvier.Build.CompilerProbe.Negative`).

### In `CommandBuilder` (`Command.fs`)

Five non-generic `[<Struct>]` carriers (`CommandHeader`, `GroupCommandBody`, `StageCommandBody`,
`ActionStep`, and `ActionCommandBody`) statically separate subcommand groups, stage pipelines, and
plain CLI action commands while preserving forward-only step scoping (`StepScopeDelta`) for
`workdir`, `env`, `stepTimeout`, `acceptExit`, and `quiet`.

## Avoiding NativeAOT `IL3054` generic-recursion limits

Deeply nested generic `Tuple<'A, Tuple<'B, ...>>` chains in combinator libraries can cause NativeAOT
`ilc` to flag `IL3054` generic-expansion recursion warnings when rooting full library assemblies.
`Ranvier.Build` avoids deep nested generic chains in two ways:

1. **Flat object codecs in `Wire.fs`**: `SchemaDoc`, `ExplainDoc`, and `RunReportDoc` codecs decode
   JSON fields directly via `Ranvier.Wire`'s `Encode.object` / `Decode.object` field readers and a
   `Map`-backed `onTagVariantDecoder` rather than chaining 8-deep curried tuple combinators.
2. **Grouped struct sub-bundles for large option sets**: When a recipe binds many options at once
   (such as `ShipIt`'s `9` release options), `input { ... }` composes three `3`-field `struct`
   sub-bundles rather than nesting `Input.zip` nine levels deep.
