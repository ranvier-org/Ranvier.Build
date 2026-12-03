---
title: Commands and CLI trees
description: >-
  Author standalone CLI actions, subcommand hierarchies, and build stage pipelines in one
  computation expression
order: 2
---

# Commands and CLI trees

Traditional build DSLs force every subcommand through build-pipeline banners, timing tables, and
fixed boolean exit codes. Conversely, general CLI parsers require boilerplate handler wiring as soon
as a command needs subprocess orchestration or incremental caching.

`Ranvier.Build` solves both in a single `command "name" { ... }` computation expression whose body
statically classifies into one of three disjoint `CommandKind` variants (`Group`, `Action`, or
`Stages`) without `FS0041` overload ambiguity.

## The three command kinds

| Kind | How it is formed | Runtime contract |
| --- | --- | --- |
| `CommandKind.Group` | Yielding one or more child `Command` values (`command "sub" { ... }`). | Routes to subcommands; exits with `2` (`UsageError`) and prints help when invoked with no subcommand. |
| `CommandKind.Action` | Binding `Opt` / `Arg` / `Input` values and running `Cmd`, `Proc<'T>`, `Command.context`, or `unit` / `int` / `Result<unit, string>` expressions. | Plain CLI tool: zero stage headers, zero timing summary table, custom `int` exit codes, omits `--report` and `--no-cache`, and never emits unsolicited `--json` trailers. |
| `CommandKind.Stages` | Yielding one or more `Stage` or `PlainStage` values. | Structured build pipeline: live terminal status or GitHub Actions groups, post-run timing summary, `--report <path>`, and conditional `--no-cache` when disk caching is present. |

## Writing an `ActionCommand`

An `ActionCommand` binds options up front with `let! ... and! ...`, executes any mix of `Cmd` or
`Proc<'T>` steps, and optionally reads `Command.context` or returns an explicit exit code:

```fsharp
open System.IO
open Ranvier.Build

let verifyHeaderCmd =
    command "verify-header" {
        description "Check that a file starts with the expected SPDX header"
        alias "vh"

        let! target = Arg.file "file" |> Arg.description "Source file to inspect"
        and! expected = Opt.string "--spdx" |> Opt.def "// SPDX-License-Identifier: MIT"
        let! ctx = Command.context

        if not target.Exists then
            ctx.Err.WriteLine($"Missing file: {target.FullName}")
            return 3
        else
            let firstLine = File.ReadLines(target.FullName) |> Seq.tryHead |> Option.defaultValue ""

            if firstLine = expected then
                ctx.Out.WriteLine("Header verified.")
                return 0
            else
                return Error $"Expected '{expected}', found '{firstLine}'."
    }
```

Supported terminal return shapes inside an `ActionCommand` include:

- Implicit `unit` (or `return ()`), exiting with `0` when all preceding `Cmd` and `Proc` steps
  succeed.
- Explicit `int` (`return 42`), propagating that exact exit code to the caller.
- `Result<unit, string>`, exiting `0` on `Ok ()` or logging the masked message to `Err` and exiting
  `1` on `Error msg`.
- `Task<unit>`, `Task<int>`, `Task<Result<unit, string>>`, and their `Async<_>` counterparts via
  `return!`.

### `CommandContext` and secret-safe writers

Binding `let! ctx = Command.context` provides invocation-scoped I/O and environment state without
touching process globals:

| Property | Type | Guarantee |
| --- | --- | --- |
| `ctx.WorkDir` | `string` | Effective absolute working directory (`Environment.CurrentDirectory` is never mutated). |
| `ctx.Env` | `IReadOnlyDictionary<string, string>` | Effective environment overlay including inherited `env` / `unsetEnv` directives and `DOTNET_CLI_HOME` guards. |
| `ctx.Out` | `TextWriter` | Synchronization-safe `RedactingTextWriter` masking every registered sensitive value across `string`, `char[]`, `ReadOnlySpan<char>`, `StringBuilder`, and async writes. |
| `ctx.Err` | `TextWriter` | Synchronization-safe `RedactingTextWriter` over the invocation's error stream. |
| `ctx.CancellationToken` | `CancellationToken` | Linked to caller cancellation, `Thread.Interrupt`, and command/step `timeout` budgets. |
| `ctx.ParseResult` | `ParseResult` | Underlying `System.CommandLine` parse result for advanced inspection. |

## Writing a `StageCommand`

Yielding `Stage` values inside `command "..." { ... }` creates a `StageCommand`:

```fsharp
let ciCmd =
    command "ci" {
        description "Restore, build, and test the solution"
        workdir "."
        timeout (System.TimeSpan.FromMinutes 20.0)

        stage "restore" {
            cmd $"dotnet restore"
        }

        stage "test" {
            let! cfg = Opt.choices "--configuration" [ "Release", "Release"; "Debug", "Debug" ] |> Opt.def "Release"
            cmd $"dotnet test -c {cfg} --no-restore"
        }
    }
```

Every `Opt` and `Arg` referenced by any child `Stage` (or transitive `Produce` rule) is harvested at
tree-compilation time and registered automatically on `ciCmd`'s CLI parser and `--help` screen.

## Grouping subcommands (`GroupCommand`)

Nest `command` blocks inside a parent `command` (or `cli`) to build arbitrarily deep command trees.
Scoped directives such as `workdir`, `env`, `unsetEnv`, and `quiet` inherit downward from parent
groups to child commands unless overridden:

```fsharp
let dbGroup =
    command "db" {
        description "Database migration and seed utilities"
        env "PGCONNECT_TIMEOUT" "5"

        command "migrate" {
            description "Apply pending migrations"
            cmd $"dotnet ef database update"
        }

        command "reset" {
            hidden
            description "Drop and recreate local dev database"
            cmd $"dotnet ef database drop --force"
            cmd $"dotnet ef database update"
        }
    }
```

## Command directives and pipe modifiers

Inside `command "..." { ... }` and `cli { ... }`, directives can be yielded directly in the block:

| Directive | Effect |
| --- | --- |
| `description "text"` | Sets help and `--schema` description text. |
| `alias "-x"` / `aliases [...]` | Adds short or alternate subcommand names (for example `alias "tests"` on `command "test"`). |
| `hidden` | Hides the command from `--help` while keeping it invocable and visible in `--schema`. |
| `cliName "name"` | Sets the root executable display name on `cli` / `runCli`. |
| `workdir "sub"` | Resolves a relative or absolute working directory for all steps or stages beneath it. |
| `env "KEY" "VAL"` / `unsetEnv "KEY"` | Adds or removes an environment variable for child processes without mutating `Environment.SetEnvironmentVariable`. |
| `timeout span` | Sets a total command-level wall-clock budget (maps to exit code `130` when exceeded). |
| `stepTimeout span` | Sets a per-step timeout budget inside an `ActionCommand` (maps to exit code `1`). |
| `quiet` / `verbose` | Suppresses stage chrome and streamed lines (`quiet`), or overrides an inherited `quiet` (`verbose`). |
| `cacheDir "path"` | Overrides the `Ranvier.Persistence` disk-cache directory for `Stage.cacheByFiles` and `Produce.cacheByFiles`. |
| `reserve opt` | Reserves a consumer `Opt`/`Arg` on the command, suppressing any conflicting built-in flag of the same name. |
| `extension ext` | Registers an `ICliExtension` adding synthetic subcommands or pre-execution interception on `cli` / `runCli`. |
| `tui` / `tuiWith fn` | Mounts the interactive `tui` subcommand and AI socket bridge from `Ranvier.Build.Tui` (see [Interactive TUI and AI bridge](interactive-tui.md)). |

Already-constructed `Command` values (such as commands returned from `Ranvier.Build.Recipes`) can
also be customized with `Command.description`, `Command.alias`, `Command.aliases`, `Command.hidden`,
and `Command.workdir`.

## Programmatic `CliApp` execution and testing

Use `cli { ... }` when you want a reusable `CliApp` value instead of immediately exiting the
process. `CliApp.Invoke` and `CliApp.InvokeAsync` accept custom `TextWriter` streams, an optional
persistent `BuildHost`, and a `CancellationToken` — making every CLI testable in-memory without
spawning outer processes or capturing `Console.Out`:

```fsharp
use outWriter = new System.IO.StringWriter()
use errWriter = new System.IO.StringWriter()
use host = new BuildHost()

let app =
    cli {
        cliName "my-cli"
        verifyHeaderCmd
        ciCmd
    }

let result = app.Invoke([ "ci"; "--explain" ], output = outWriter, error = errWriter, host = host)
// result.ExitCode = 0, and outWriter.ToString() holds the deterministic execution plan
```
