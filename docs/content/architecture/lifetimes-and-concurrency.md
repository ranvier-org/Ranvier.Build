---
title: Host lifecycle, graph threading and cancellation
description: Lifecycle invariants of BuildHost, StageScope, and Redactor, reactive graph dispatch, and deterministic subprocess teardown
order: 1
---

# Host lifecycle, graph threading and cancellation

`Ranvier.Build` coordinates four concurrent subsystems during a run: `Ranvier.Dag` demand sessions,
a reactive `Ranvier.Graph` telemetry graph, `Ranvier.Persistence` file-stamp stores, and OS child
process trees (`Ranvier.Terminal.Subprocess` and redirected pipes). This page specifies the exact
ownership, activation, threading, and disposal contracts of each stateful primitive.

![CliApp.Invoke coordinates an invocation worker, StageScope subprocess trees, and a dedicated Ranvier.Build.GraphDispatcher thread driving Ranvier.Graph signals.](/Ranvier.Build/diagrams/host-threading.svg)

## `BuildHost`

### 1. Owned state

Each `BuildHost` instance owns:

- One `Ranvier.Dag.Engine` (`host.DagEngine`) holding memoized `Produce` traces and `Rule.firewall`
  digests across invocations.
- One `Ranvier.Graph` (`host.Graph`) paired with a dedicated background thread
  (`Ranvier.Build.GraphDispatcher`) and three live reactive signals:
  `ActiveStageCount: Signal<int>`, `ActiveStepCount: Signal<int>`, and
  `StageStatuses: Signal<Map<string, StageOutcome>>`.
- A thread-safe dictionary of normalized per-directory `DiskCacheStore`
  (`Ranvier.Persistence.FileStateStore`) instances and active invocation registrations.

### 2. Explicit setup vs automatic activation

- **Automatic ephemeral activation**: `runCli`, `runScriptCli`, and `CliApp.Invoke` / `InvokeAsync`
  (when `?host` is omitted) allocate an ephemeral `BuildHost` for the duration of that single
  invocation and dispose it deterministically before returning.
- **Explicit persistent setup**: Interactive hosts (`SageFs`, watch loops, and multi-invocation test
  suites) construct `use host = new BuildHost(?options)` explicitly and pass `host = host` to
  `CliApp.Invoke`, preserving warm in-memory `Ranvier.Dag` memoization across runs.

### 3. Resolution vs explicit wiring

`Ranvier.Build` never stores an ambient static `BuildHost`. Omitting `?host` creates an isolated
ephemeral host with `BuildHostOptions.Default`; sharing memoized `Produce` state or customizing
`EngineOptions`, `DeterminismCheck`, `CacheDir`, or `TimeProvider` requires passing an explicit
`BuildHost`.

### 4. Runtime invariants

- Every reactive signal read, write, and `Ranvier.Terminal.TaskStatus` mount/dispose on `host.Graph`
  executes exclusively on the `Ranvier.Build.GraphDispatcher` thread via `PostToGraph` /
  `RunOnGraph`, eliminating cross-thread signal races during `parallel'` execution.
- Within a single invocation, all `Produce` demands share one immutable `Ranvier.Dag.Snapshot` and
  one `Ranvier.Dag.Session`.
- Disk cache stores (`GetOrCreateCacheStore`) never create `.ranvier-build/cache` directories on
  cold reads, preserving the zero-mutation guarantee of `--explain`.

### 5. Deterministic disposal

Calling `host.Dispose()` (or `DisposeAsync()`) cancels every active invocation's linked
`CancellationTokenSource`, awaits in-flight invocation and `Produce` tasks, executes registered
persistence flush hooks, drains and disposes all `Ranvier.Graph` roots on the dispatcher thread,
joins the dispatcher thread, and disposes `DagEngine`.

---

## `StageScope`

### 1. Owned state

Each scheduled stage creates an isolated `StageScope` owning:

- An absolute `WorkDir` string and case-appropriate `Env` overlay map
  (`StringComparer.OrdinalIgnoreCase` on Windows, `Ordinal` on POSIX), **never** mutating
  `Environment.CurrentDirectory` or `Environment.SetEnvironmentVariable`.
- Linked `CancellationTokenSource` instances driven by `host.TimeProvider` for stage `timeout`
  (including multiple dynamic `timeout` directives) and per-attempt `stepTimeout`.
- Bounded failure stdout/stderr tail buffers (`<= 65,536` characters) and structured `Annotation`
  accumulators.

### 2. Activation and inheritance

`StageScope` activates automatically when its enclosing `StageCommand` or parent `Stage` schedules
it after evaluating pure skip guards in declaration order. `WorkDir`, `Env`, `AcceptExitCodes`,
`StepTimeout`, and output verbosity inherit downward from `CliApp` -> `Command` -> parent `Stage` ->
child `Stage` -> per-`Cmd` overrides.

### 3. Resolution vs explicit wiring

Inside `Proc<'T>` steps, `let! ctx = Proc.context` resolves the enclosing `StageScope` (or
`ActionCommand` step runtime) automatically; outside a step, nothing can read ambient stage state.

### 4. Runtime invariants

- Stage `timeout` spans all `retry` attempts; `stepTimeout` resets on every individual step attempt.
- Stage/step timeouts record `FailureKind.TimedOut` and execute `onFailure` handlers, whereas outer
  cancellation skips `onFailure` and propagates `OperationCanceledException` after `finally'`
  completes.
- Every `OnStageStart` renderer notification is paired `1`-to-`1` with `OnStageComplete`, even if a
  stage thunk throws synchronously on retry.

### 5. Deterministic disposal

`StageScope` runs `finally'` teardown stages in a guaranteed `try ... finally` block (allocating a
fresh `5.0`-second teardown grace `CancellationTokenSource` when the parent token is already
cancelled) and disposes all linked timeout token sources before recording its `ScopeReport`.

---

## `Redactor` (invocation-scoped secret hygiene)

- **Owned state**: A per-invocation `HashSet<string>` of registered secret values sorted
  longest-first on snapshot reads so overlapping secrets never leave partial suffixes exposed.
- **Activation & isolation**: Created fresh at the start of every `CliApp` invocation — never shared
  on `BuildHost` and never stored in process-global statics.
- **Invariants**: Registering `null`, `""`, or whitespace-only strings (for example an unset
  `Opt.defFromEnv` on an `Opt.sensitive` option) is a safe no-op, preventing empty-pattern
  exceptions or accidental space masking while masking real secrets across `Cmd.toLogString`,
  `RedactingTextWriter`, renderer lines, `--schema`, `--explain`, and `RunReportDoc`.

---

## Cancellation, `Thread.Interrupt`, and descendant process trees

Interactive F# hosts such as `SageFs` cancel long-running evaluations via `Thread.Interrupt()` in
addition to `CancellationToken`:

1. `CliApp.Invoke` executes the invocation pipeline on a dedicated `TaskCreationOptions.LongRunning`
   worker and waits on `(workerTask :> Task).Wait()`, which natively wakes on
   `ThreadInterruptedException`.
2. On either `CancellationToken` cancellation or `ThreadInterruptedException`, `Ranvier.Build`
   cancels the invocation `CancellationTokenSource`, kills active child process trees via
   `Process.Kill(entireProcessTree = true)` (unblocking pipe readers even when a grandchild process
   inherited stdout), awaits `finally'` teardown up to a `6,000`ms outer ceiling (covering
   `StageExecution`'s `5.0`-second `finally'` grace budget), disposes the invocation token source
   inside the worker's own `finally` block, and either returns exit code `130` (`CancellationToken`)
   or rethrows `ThreadInterruptedException` (`Thread.Interrupt`).
