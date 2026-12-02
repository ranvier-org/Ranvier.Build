---
title: Stages, conditions and parallelism
description: Structure hierarchical build stages with static CLI visibility, pure skip conditions, bounded parallelism, retries, and teardown guarantees
order: 5
---

# Stages, conditions and parallelism

Stages group commands, nested sub-stages, and `Proc` computations into named units with hierarchical
timing, output buffering, retries, timeouts, and failure/teardown hooks.

## `Stage` vs `PlainStage`: static graph visibility

`Ranvier.Build` enforces one crucial compile-time invariant: **every CLI `Opt`/`Arg`, upstream
`Produce` rule, and disk-cache registration must be statically visible before execution begins** so
`--help`, `--schema`, `--explain`, and `Ranvier.Dag` scheduling see the complete graph.

To make this natural without two separate builders, `PlainStage` inherits from `Stage`:

- A `stage "..." { ... }` block with **no** `let!` bindings over `Input<'T>` or `Produce<'T>`
  returns a `PlainStage` (`PlainStage :> Stage`).
- A `stage "..." { ... }` block that binds `let! x = someOpt` or `let! v = someProducer` (or
  attaches `Stage.cacheByFiles`, `Stage.whenInput`, `Stage.whenNot`, or `Stage.branch`) returns a
  `Stage`.
- Top-level `command` blocks and unbound parent `stage` blocks accept **both** `Stage` and
  `PlainStage` children.
- Inside a `let!` continuation, only `PlainStage` children, `StageDirective` modifiers, `Cmd` steps,
  and `Proc<unit>` steps are accepted — attempting to nest an `Opt`-binding `Stage` inside a `let!`
  closure fails at compile time instead of silently hiding that CLI flag from `--help` and
  `--schema`!

```fsharp
// PlainStage: usable anywhere, including inside a parent stage's let! body
let unitTests (cfg: string) : PlainStage =
    stage $"unit tests ({cfg})" {
        captureOutput
        cmd $"dotnet test -c {cfg} --no-build"
    }

// Stage: statically advertises --configuration to every enclosing StageCommand
let testSuite: Stage =
    stage "test" {
        let! cfg = Opt.choicesIgnoreCase "-c" [ "Release", "Release"; "Debug", "Debug" ] |> Opt.def "Release"
        unitTests cfg
    }
```

## Pure skip conditions and `failIfSkipped`

Conditions in `Ranvier.Build` are pure and side-effect-free so `--explain` evaluates skip states
accurately without spawning subprocesses:

### Inside `stage "..." { ... }` (evaluated in declaration order)

| Directive | Behaviour |
| --- | --- |
| `when' cond` / `whenReason cond "reason"` | Skips the stage when `cond` is `false`, recording the optional reason in summaries, `--explain`, and `RunReportDoc`. |
| `whenAll conds` / `whenAny conds` | Requires all conditions (`whenAll`) or at least one condition (`whenAny`) to hold. |
| `whenEnv "CI"` | Runs only when the named environment variable is set and non-empty in the effective environment. |
| `whenWindows` / `whenLinux` / `whenMacOS` / `whenPlatform os` | OS platform guards evaluated without external processes. |
| `whenSome optValue (fun x -> stage ...)` | Unwraps `'T option` into a child `PlainStage` when `Some`, skipping cleanly when `None`. |
| `whenOk resultValue (fun x -> stage ...)` | Unwraps `Result<'T, 'E>` into a child `PlainStage` when `Ok`. |
| `failIfSkipped` | Converts a `Skipped` outcome on this stage into `FailureKind.SkippedRequiredStage` (exit code `1`), useful for release gates such as missing credentials. |

### Pre-producer stage combinators (`Stage.*`)

When a stage depends on an expensive upstream `Produce<'T>` rule (`let! bundle = buildFrontend`), a
`when'` written *after* `let!` can only run after `buildFrontend` has already been demanded. Attach
`Stage.whenInput` or `Stage.whenNot` *outside* the stage to short-circuit **before** demanding any
upstream producer:

```fsharp
let deployPreview =
    stage "deploy preview" {
        let! bundleDir = frontendBundleProducer
        cmd $"npx wrangler pages deploy {bundleDir}"
    }
    |> Stage.whenNot Dotnet.Opts.quick "--quick enabled"
```

When `--quick` is passed, `deploy preview` records `StageOutcome.Skipped (Some "--quick enabled")`
and `frontendBundleProducer` executes `0` times.

Use `Stage.branch condition whenTrueStage whenFalseStage` to select statically between two `Stage`
subtrees while registering both branches' CLI options up front.

## Bounded parallelism (`parallel'`)

Add `parallel' maxConcurrency` inside a parent stage to run its immediate child stages concurrently
up to `maxConcurrency` (`>= 1`):

```fsharp
let checks =
    stage "checks" {
        parallel' 3

        stage "unit-tests" {
            cmd $"dotnet test tests/Unit/Unit.fsproj --no-build"
        }

        stage "aot-smoke" {
            cmd $"dotnet publish tests/AotSmoke/AotSmoke.fsproj -c Release"
        }

        stage "package-audit" {
            cmd $"node .github/scripts/packages.cjs bin src"
        }
    }
```

`parallel'` enforces deterministic output isolation automatically:

- Pseudo-terminals (ConPTY / POSIX PTY) are disabled across parallel branches (`AllowPty = false`),
  reserving PTYs strictly for single active foreground stages.
- Renderer events for each branch are buffered per branch and flushed atomically under a lock on
  completion, with streamed lines prefixed by `[<stageName>] ` across `PlainRenderer`,
  `GitHubActionsRenderer`, and `TerminalRenderer` so concurrent compilers never scramble lines.
- If multiple sibling branches fail before cancellation completes, the primary failure is reported
  alongside all sibling failures in `FailureContext.Secondary`.

## Retries, timeouts, `onFailure`, and `finally'`

```fsharp
let integrationTest =
    stage "integration" {
        timeout (System.TimeSpan.FromMinutes 10.0)
        stepTimeout (System.TimeSpan.FromMinutes 3.0)
        retry 2
        captureOutput

        finally' (
            stage "stop containers" {
                continueOnFailure
                cmd $"docker compose down --volumes --remove-orphans"
            }
        )

        onFailure (fun ctx ->
            proc {
                do! Proc.warn $"Stage '{ctx.StageName}' failed ({ctx.Primary}); dumping container logs."
                let! _ = cmd $"docker compose logs --tail 100" |> Proc.attempt
                return ()
            })

        cmd $"docker compose up -d --wait"
        cmd $"dotnet test tests/Integration/Integration.fsproj"
    }
```

Key lifecycle invariants:

- **`timeout` vs `stepTimeout`**: `timeout` spans the entire stage across all `retry` attempts;
  `stepTimeout` resets on each individual `Cmd` / `Proc` execution.
- **Producer reuse across retries**: If a stage's own step fails and `retry` re-runs the stage,
  already-succeeded upstream `Produce` values memoized in `Ranvier.Dag` are reused immediately
  without re-running those producers.
- **`onFailure` vs cancellation**: `onFailure` runs when the stage fails or hits a stage/step
  timeout (`FailureKind.TimedOut`), and is skipped on external cancellation (`Ctrl-C` /
  `CancellationToken`).
- **`finally'` teardown guarantee**: `finally'` runs on success, failure, timeout, **and** external
  cancellation (including `Thread.Interrupt`), receiving a dedicated `5.0`-second teardown grace
  token when the outer token has already been cancelled.
- **`captureOutput`**: Buffers streamed child output in memory during normal execution and flushes
  the captured tail automatically if the stage fails, keeping green builds compact while preserving
  full compiler diagnostics on failure.
