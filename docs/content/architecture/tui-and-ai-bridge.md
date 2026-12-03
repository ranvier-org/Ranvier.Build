---
title: TUI session and AI socket bridge
description: >-
  Lifecycle invariants of TuiSession and TuiBridgeServer, UI graph dispatch, fingerprint routing,
  and socket contention safety
order: 2
---

# TUI session and AI socket bridge

`Ranvier.Build.Tui` layers an interactive `Ranvier.Terminal.View` workspace and a Unix domain socket
bridge atop `Ranvier.Build`'s `ICliExtension` seam without introducing reflection, global mutable
singletons, or unsafe socket unlinking. This page documents the five-facet lifecycle contracts of
`TuiSession` and `TuiBridgeServer`, along with the wire protocol and secret-hygiene invariants
governing bridged AI runs.

## `TuiSession`

### 1. Owned state

Each `TuiSession` instance owns:

- One dedicated UI `Ranvier.Graph` (`session.Graph`) scheduled through `QueuedTuiGraphDispatcher`
  over a `ConcurrentQueue<unit -> unit>`, holding reactive signals for viewport dimensions, active
  `TuiTab`, `TuiTheme`, selected command, `TuiRunSummary array`, `OutputSnapshot` views, and modal
  visibility.

- A `CommandFormStore` indexing visible subcommands and per-command typed `FormField` arrays derived
  from `CliApp.BuildSchema()`.

- Run-tracking collections (`runRecords`, `inflightRunCts`, `inflightRunTasks`) with per-run and
  per-stage `Ranvier.Terminal.OutputBuffer` ring buffers, plus lazy `4 Terminal` `SubprocessSession`
  state.

- One periodic `SystemTelemetrySampler` timer, an optional `TuiBridgeServer` (when
  `options.BridgePolicy <> TuiBridgePolicy.Disabled`), and either a session-owned or caller-supplied
  `BuildHost` (`session.Host`).

### 2. Explicit setup vs automatic activation

- **Automatic CLI activation**: Invoking `<cli> tui` executes the `ActionCommand` mounted by the
  `tui` / `tuiWith` directive, which calls `TuiSession.RunInteractive`. `RunInteractive` opens an
  alternate-screen `Ranvier.Terminal` session, drives the `16` ms (from documentation:
  `src/Ranvier.Build.Tui/Session.fs`) wake-assisted poll/render loop, and restores raw console modes
  in a `try ... finally` block on exit.

- **Explicit headless setup**: Test suites, documentation snapshot generators, and NativeAOT smoke
  gates call `TuiSession.CreateHeadless(app, ?options, ?host, ?initialWidth, ?initialHeight)`
  directly and pump frames deterministically via `session.Dispatch(event)` and
  `session.RenderFrame(frame)` without touching `System.Console`.

### 3. Resolution vs explicit wiring

`TuiSession` never reads or mutates process-wide static UI state:

- When `?host` is omitted, `CreateHeadless` / `RunInteractive` allocates a private `BuildHost`
  configured with `app.EffectiveCacheDir` (`ownsHost = true`) and disposes it with the session.

- When `?host = Some callerHost` is supplied, `TuiSession` shares `callerHost`'s warm
  `Ranvier.Dag.Engine` and disk-cache stores (`ownsHost = false`) and leaves `callerHost` alive when
  the session closes.

- Socket paths resolve deterministically from `(app.EffectiveWorkDir, app.RootCommand.Name)` via
  `TuiBridgePaths.resolveSocketPath` unless `TuiOptions.SocketPathOverride` is wired explicitly.

### 4. Runtime invariants

- **Single-gate UI graph serialization**: Background build callbacks, bridge handlers, PTY readers,
  and telemetry timers never mutate UI signals directly; they enqueue closures onto `uiQueue` and
  trigger `wakeCallback`. All `session.Graph` mutations and `Layout.renderReactive` passes execute
  exclusively under `uiGate`.

- **Lazy shell startup**: The `4 Terminal` child shell process is spawned only when the user first
  activates `TerminalTab`, keeping headless sessions and `1 Configure` / `2 Explain` / `3 Output`
  workflows free of idle shell processes.

- **Modal and quit safety**: `Esc` follows a strict dismissal hierarchy (quit-confirm modal ->
  theme/`Sys` popup -> `Select` dropdown -> focused text input -> compact drawer -> no-op) and never
  sets `ShouldExit`. Inside a focused `4 Terminal` pane, only `Ctrl+Tab` returns focus to TUI
  chrome while every other chord (`Ctrl+C`, `Ctrl+Q`, `Alt+1..4`) forwards to the PTY child.

### 5. Deterministic disposal

`TuiSession.Dispose()` is idempotent (`Interlocked.CompareExchange`) and executes teardown in strict
dependency order:

1. Disables `wakeCallback`, disposes the telemetry timer, and cancels `sessionStopCts`.

2. Disposes `TuiBridgeServer` (closing and unlinking any owned Unix domain socket immediately).

3. Cancels all in-flight run `CancellationTokenSource` tokens and waits up to `2,000` ms (from
   documentation: `src/Ranvier.Build.Tui/Session.fs`) for active run tasks to settle.

4. Cancels and awaits `SubprocessSession.Close()` up to `2,000` ms (from documentation:
   `src/Ranvier.Build.Tui/Session.fs`) if a `4 Terminal` shell was started.

5. Disposes the mounted `Ranvier.Terminal.View` tree and `session.Graph` under `uiGate`, then
   disposes `session.Host` if `ownsHost = true`.

---

## `TuiBridgeServer`

### 1. Owned state

Each `TuiBridgeServer` instance owns:

- A normalized absolute Unix domain socket path (`server.SocketPath`), an optional bound `Socket`
  (`AddressFamily.Unix`, backlog `64`, from documentation: `src/Ranvier.Build.Tui/Bridge.fs`), and
  the `(CreationTimeUtc, LastWriteTimeUtc)` file-metadata stamp recorded when binding
  (`ownsSocketFile`).

- A `CancellationTokenSource` (`stopCts`), an asynchronous `AcceptAsync` background loop, and a
  synchronized table (`activeClients`) tracking in-flight client sockets and handler tasks.

### 2. Explicit setup vs automatic activation

- **Automatic session activation**: `TuiSession` constructs and owns a `TuiBridgeServer`
  automatically whenever `options.BridgePolicy` is `AiOnly` or `AllExternal`, omitting it completely
  when `BridgePolicy = Disabled`.

- **Explicit standalone setup**: Custom orchestrators and protocol tests can instantiate
  `use server = new TuiBridgeServer(socketPath, handler)` directly against any `ITuiBridgeHandler`
  implementation.

### 3. Resolution vs explicit wiring

On the client side, `TuiCliExtension` implements `ICliExtension.TryIntercept` and delegates to
`TuiBridgeClient.tryForward`. When `SocketPathOverride` and `EntryFingerprintOverride` are `None`,
both client and server derive the identical `< 96`-character (`<= 95`-character target, from
documentation: `src/Ranvier.Build.Tui/Bridge.fs`) `.sock` path from `XxHash128(workDir, cliName)`
and compute the `128`-bit `XxHash128` content digest of the active `.fsx` script or entry binary via
`TuiBridgePaths.computeEntryFingerprint`.

### 4. Runtime invariants

- **Second-TUI contention safety**: If `Bind` fails because the `.sock` file already exists,
  `TuiBridgeServer` probes the endpoint with a non-destructive connect check before touching disk.
  If another live listener answers (or reports a transient error), the new server sets
  `IsListening = false` and `ownsSocketFile = false`, leaving the first TUI's socket intact. Only a
  confirmed stale socket (`ConnectionRefused` from an ungracefully terminated process) is unlinked
  and rebound once.

- **POSIX permission hardening**: On non-Windows platforms, socket parent directories are created
  with `0700` (`UserRead | UserWrite | UserExecute`) and bound socket files are restricted to `0600`
  (`UserRead | UserWrite`, from documentation: `src/Ranvier.Build.Tui/Bridge.fs`).

- **Fingerprint-gated execution vs telemetry fallback**:

  - When `BridgeHello.EntryFingerprint = handler.EntryFingerprint`, the server replies with
    `ExecuteInTui`, runs the command against the TUI's warm `BuildHost` using the caller's `Cwd` and
    `Env` map without mutating process globals, streams `OutputChunk` frames back to the caller, and
    cancels `runCts` immediately (`ExitCode = 130`, from documentation:
    `src/Ranvier.Build.Tui/Bridge.fs`) if the client socket disconnects or sends `"cancel"`.

  - When fingerprints differ, the server replies with `TelemetryOnly runId` so the caller executes
    its modified script/binary in its own process and streams redacted stage/output events to the
    TUI, ending with a server `Ack` handshake.

- **End-to-end secret hygiene**: Before sending `BridgeHello` or any `TelemetryOnly` event,
  `prepareClientInvocation` builds a per-invocation `Redactor` covering parsed `Opt.sensitive` /
  `Arg.sensitive` tokens, inline `--secret=value` / `--secret:value` assignments, and queried
  environment variables that flip masked defaults, ensuring raw secret values never appear in TUI
  `RUNS` summaries, stage skip reasons, or output logs.

### 5. Deterministic disposal

`TuiBridgeServer.Dispose()` atomically clears `IsListening`, cancels `stopCts`, and — only when
`ownsSocketFile = true` — closes the listening socket, verifies that the `.sock` file's timestamps
still match `boundSocketStampOpt` with no new live listener attached before unlinking it, closes
in-flight client sockets, and waits up to a shared `2,000` ms grace budget (from documentation:
`src/Ranvier.Build.Tui/Bridge.fs`) for the accept loop and active client tasks to drain.

## Bridge wire protocol (`FormatVersion = 1`)

All frames over the Unix domain socket are UTF-8 newline-delimited JSON (`\n`) encoded and decoded
via reflection-free `Ranvier.Wire` codecs in `BridgeWire` (`formatVersion = 1`, from documentation:
`src/Ranvier.Build.Tui/Bridge.fs`):

```text
External CLI / AI Agent                       TuiBridgeServer (Open TUI)
         │                                                 │
         ├── BridgeHello (fingerprint, isAi, args, env) ──>│
         │                                                 │
         │   [Case A: EntryFingerprint matches]            │
         │<── BridgeWelcome (ExecuteInTui) ────────────────┤
         │<── BridgeEvent (OutputChunk out/err)* ──────────┤
         │<── BridgeEvent (Completed exitCode, timings) ───┤
         │                                                 │
         │   [Case B: EntryFingerprint differs]            │
         │<── BridgeWelcome (TelemetryOnly runId) ─────────┤
         ├── BridgeEvent (StageStarted / OutputChunk)* ───>│
         ├── BridgeEvent (Completed exitCode, outcome) ───>│
         │<── BridgeEvent (Ack) ───────────────────────────┤
```
