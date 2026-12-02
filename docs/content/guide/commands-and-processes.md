---
title: Processes, interpolation and output readers
description: Build shell-injection-safe commands with typed FormattableString holes and read or stream child processes with Proc<'T>
order: 4
---

# Processes, interpolation and output readers

Running external tools is the heart of every CLI and build script. Shell-parsed strings split paths
containing spaces, while raw `string list` arrays become noisy for long compiler or bundler flags.

`Ranvier.Build` pairs a typed `FormattableString` command builder (`cmd $"..."`) with explicit
`Proc<'T>` execution modes so unobserved commands stay a single line and observed or fallible
commands return typed values without reflection.

## Typed hole semantics in `cmd $"..."`

`cmd $"..."` parses uninterpolated whitespace and quotes in the template while inspecting each
`{hole}` argument directly to populate `ProcessStartInfo.ArgumentList` — no shell (`cmd.exe` or
`/bin/sh`) ever re-parses your arguments:

```fsharp
open Ranvier.Build

let repoRoot = @"C:\Users\alice\My Projects\App"
let extraFlags = [ "--no-restore"; "-warnaserror" ]
let token = "ghp_live_secret_123"

let publishCmd =
    cmd $"dotnet build {repoRoot}/App.fsproj -p:RepoRoot={repoRoot} {extraFlags} --token {Cmd.secret token}"
```

Every interpolation hole follows four deterministic rules:

| Hole value type | Resulting `ArgumentList` tokens | Notes |
| --- | --- | --- |
| Scalar (`string`, `FileInfo`, `DirectoryInfo`, `int`, `IFormattable`) | Exactly `1` argument (even if it contains spaces or quotes; `""` passes one empty argument). | Can also attach directly to adjacent literal text such as `-p:RepoRoot={repoRoot}` to form one combined argument. |
| `seq<string>` (`string list`, `string[]`) or `CmdArgs` | `0..N` separate arguments (`[]` splices zero arguments cleanly). | Must stand as its own whitespace-delimited token; attaching a multi-arg hole to text (`-p:{extraFlags}`) raises `ArgumentException` naming the hole. |
| `Cmd.split rawText` (`SplitArgs`) | `0..N` separate arguments parsed with POSIX/Windows quote rules. | Explicit opt-in when splitting a user-provided flag string such as `DOTNET_ARGS="--tl:off -v:minimal"`. |
| `Cmd.secret value` (`Secret`) | `1` raw argument passed to the child process, registered in `Redactor`. | Masked as `***` in `Cmd.toLogString`, `--explain`, failure diagnostics, and `RunReportDoc`; null/whitespace secrets are safe no-ops in `Redactor`. |

:::warning Empty executable holes fail fast
If hole `0` (executable position) expands to zero tokens — for example
`cmd $"{[] : string list} build"` or `cmd $"{Cmd.split \"   \"}"` — `cmd` raises `ArgumentException`
immediately rather than shifting `"build"` into `Executable`.
:::

## Composing arguments with `Cmd.*` and `CmdArgs`

Because F# 9 forbids interpolating functions (`'a -> 'b`) inside `$"..."` (`FS3884`),
`Ranvier.Build` provides two complementary surfaces:

- **`Cmd.*` pipe combinators** (`Cmd -> Cmd`) transform a `Cmd` in a pipeline.
- **`[<RequireQualifiedAccess>] module CmdArgs`** builds `CmdArgs` values that can either be spliced
  inside `{...}` holes or piped via `Cmd.withArgs`.

```fsharp
let nugetPush (apiKey: string option) (dryRun: bool) =
    cmd $"dotnet nuget push bin/*.nupkg {CmdArgs.argIf dryRun [ \"--skip-duplicate\" ]}"
    |> Cmd.opt "--source" (Some "https://api.nuget.org/v3/index.json")
    |> Cmd.secretOpt "--api-key" apiKey
    |> Cmd.workdir "artifacts"
    |> Cmd.env "DOTNET_NOLOGO" "1"
    |> Cmd.timeout (System.TimeSpan.FromMinutes 5.0)
```

Key `Cmd` modifiers:

| Modifier | Purpose |
| --- | --- |
| `Cmd.exec exe args` / `Cmd.ofLine line` | Construct a `Cmd` from an explicit argument sequence or a raw command-line string without interpolation. |
| `Cmd.arg`, `Cmd.args`, `Cmd.argIf`, `Cmd.opt` | Append single, multiple, conditional, or `--flag value` (`Some v`) arguments. |
| `Cmd.secretArg`, `Cmd.secretOpt` | Append sensitive arguments or optional `--flag secret` pairs registered in `Redactor`. |
| `Cmd.workdir path` | Override working directory for this command (resolved relative to the enclosing stage/command `WorkDir`). |
| `Cmd.env key val` / `Cmd.unsetEnv key` / `Cmd.envMap map` | Override or remove child environment variables (`None` in `envMap` unsets an inherited host variable). |
| `Cmd.stdinText text` / `Cmd.stdinBytes bytes` | Write UTF-8 text or raw bytes to child `stdin`, then close `stdin` cleanly so tools waiting on EOF never hang. |
| `Cmd.acceptExit codes` | Treat non-zero exit codes (for example `[ 0; 1 ]` for `grep` or `diff`) as success. |
| `Cmd.timeout span` | Enforce a per-command wall-clock timeout, killing the entire child process tree on expiry. |
| `Cmd.noPty` | Force redirected stdout/stderr pipes even when running as a single foreground stage on an interactive terminal. |
| `Cmd.tapLines (fun stream line -> ...)` | Observe masked `StdOut` / `StdErr` lines as they stream without buffering the full output in memory. |

### Automatic `DOTNET_CLI_HOME` `PATH` protection

On Windows, setting a scratch `DOTNET_CLI_HOME` without `DOTNET_ADD_GLOBAL_TOOLS_TO_PATH=0` causes
the .NET SDK to permanently append `<scratch>\.dotnet\tools` to the user's registry `PATH`. Whenever
a child environment in `Ranvier.Build` sets `DOTNET_CLI_HOME` without an explicit
`DOTNET_ADD_GLOBAL_TOOLS_TO_PATH` entry, `Ranvier.Build` injects `DOTNET_ADD_GLOBAL_TOOLS_TO_PATH=0`
into that child environment automatically.

## Observing and chaining processes with `Proc<'T>`

Inside a `stage` or `command`, yielding a `Cmd` directly runs it in streaming mode (`Proc.run`) and
fails the enclosing scope on an unexpected exit code. When you need to read stdout, decode JSON,
branch on exit codes, or emit CI annotations, lift `Cmd` into `Proc<'T>`:

| Reader / primitive | Return type | Behaviour |
| --- | --- | --- |
| `Proc.run cmd` | `Proc<unit>` | Streams output live (PTY when foreground interactive, redirected otherwise); fails on disallowed exit code. |
| `Proc.text cmd` | `Proc<string>` | Runs redirected, validates exit code, and returns trimmed stdout (`\r\n` normalized to `\n`). |
| `Proc.lines cmd` | `Proc<string[]>` | Runs redirected, validates exit code, and returns normalized non-trailing-newline lines. |
| `Proc.raw cmd` | `Proc<ProcCapture>` | Runs redirected, validates exit code, and returns `{ ExitCode; StdOut; StdErr; Elapsed }`. |
| `Proc.json codec cmd` | `Proc<'T>` | Runs redirected, validates exit code, and decodes stdout with a reflection-free `Ranvier.Wire.WireCodec<'T>`. |
| `Proc.attempt cmd` | `Proc<ProcCapture>` | Never fails on non-zero exit codes; returns `ProcCapture` so callers inspect `capture.ExitCode` directly. |
| `Proc.ofTask (fun ct -> ...)` / `Proc.ofAsync` | `Proc<'T>` | Runs in-process .NET async I/O inside the step lifecycle (deferring filesystem work out of `--explain`). |
| `Proc.context` | `Proc<ProcContext>` | Reads `WorkDir`, `Env`, `IsInteractive`, `CancellationToken`, and `Mask`. |
| `Proc.notice` / `Proc.warn` / `Proc.error` / `Proc.annotate` | `Proc<unit>` | Emits structured diagnostics rendered as GitHub Actions `::notice` / `::warning` / `::error` commands in CI and styled callouts locally. |
| `Proc.fail reason` | `Proc<'T>` | Fails the current step immediately with `FailureKind.ExplicitFailure reason`. |

Compose multiple steps monadically with `proc { ... }` inside a stage, producer, or action command:

```fsharp
let verifyCleanGitTree: Proc<unit> =
    proc {
        let! status = cmd $"git status --porcelain" |> Proc.lines

        if status.Length > 0 then
            do!
                Annotation.error $"Working tree has {status.Length} uncommitted path(s)."
                |> Annotation.withTitle "Dirty checkout"
                |> Proc.annotate

            return! Proc.fail "Commit or stash changes before releasing."
    }
```
