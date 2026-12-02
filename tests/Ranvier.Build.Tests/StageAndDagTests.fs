module Ranvier.Build.Tests.StageAndDagTests

open System
open System.Collections.Concurrent
open System.Collections.Generic
open System.IO
open System.Runtime.InteropServices
open System.Threading
open System.Threading.Tasks
open Expecto
open Ranvier
open Ranvier.Build
open Ranvier.Dag

let private probeCmd (mode: string) (extraArgs: string list) : Cmd =
    let apphost = ChildProbePath.apphost ()

    if File.Exists apphost then
        Cmd.exec apphost (mode :: extraArgs)
    else
        Cmd.exec "dotnet" (ChildProbePath.resolve () :: mode :: extraArgs)

[<Sealed>]
type private ManualTimer(callback: TimerCallback, state: obj | null, dueTime: TimeSpan, period: TimeSpan, owner: ManualTimeProvider) =
    let gate = obj ()
    let mutable disposed = false
    let mutable nextDueTicks: int64 voption = ValueNone
    let mutable periodTicks: int64 = -1L

    let configureLocked (due: TimeSpan) (per: TimeSpan) =
        if disposed then
            false
        else
            periodTicks <-
                if
                    per = Timeout.InfiniteTimeSpan
                    || per < TimeSpan.Zero
                then
                    -1L
                else
                    per.Ticks

            if due = Timeout.InfiniteTimeSpan then
                nextDueTicks <- ValueNone
                true
            elif due <= TimeSpan.Zero then
                nextDueTicks <- ValueSome owner.NowTicks
                true
            else
                nextDueTicks <- ValueSome (owner.NowTicks + due.Ticks)
                true

    do configureLocked dueTime period |> ignore

    member _.TryCollectDue(nowTicks: int64) : bool =
        lock gate (fun () ->
            if disposed then
                false
            else
                match nextDueTicks with
                | ValueSome due when due <= nowTicks ->
                    if periodTicks > 0L then
                        nextDueTicks <- ValueSome (nowTicks + periodTicks)
                    else
                        nextDueTicks <- ValueNone

                    true
                | _ -> false)

    member _.Fire() =
        callback.Invoke (state)

    interface ITimer with
        member _.Change(due, per) =
            let ok = lock gate (fun () -> configureLocked due per)

            if ok then
                owner.FireDueTimers ()

            ok

        member _.Dispose() =
            lock gate (fun () ->
                disposed <- true
                nextDueTicks <- ValueNone)

        member this.DisposeAsync() =
            (this :> ITimer).Dispose()
            ValueTask ()

and [<Sealed>] private ManualTimeProvider() =
    inherit TimeProvider()
    let gate = obj ()
    let mutable nowTicks = DateTimeOffset(2026, 12, 2, 0, 0, 0, TimeSpan.Zero).UtcTicks
    let timers = ResizeArray<ManualTimer>()

    member _.NowTicks = lock gate (fun () -> nowTicks)

    member _.FireDueTimers() =
        let due =
            lock gate (fun () ->
                let now = nowTicks

                [| for t in timers do
                       if t.TryCollectDue (now) then
                           t |])

        for t in due do
            t.Fire ()

    member this.Advance(delta: TimeSpan) =
        lock gate (fun () -> nowTicks <- nowTicks + delta.Ticks)
        this.FireDueTimers ()

    override _.GetUtcNow() =
        DateTimeOffset (lock gate (fun () -> nowTicks), TimeSpan.Zero)

    override _.TimestampFrequency = TimeSpan.TicksPerSecond

    override _.GetTimestamp() =
        lock gate (fun () -> nowTicks)

    override this.CreateTimer(callback, state, dueTime, period) =
        let timer = new ManualTimer (callback, state, dueTime, period, this)
        lock gate (fun () -> timers.Add (timer))
        this.FireDueTimers ()
        timer :> ITimer

let private dslAndErgonomicsTests =
    testList
        "dsl-and-ergonomics"
        [ test "single-block stage compiles with captureOutput after let!, inline PlainStage children, and preserves PlainStage vs Stage typing" {
              let cfgOpt = Opt.string "-c" |> Opt.def "Release"
              let observed = ConcurrentQueue<string>()

              let plainHelper: PlainStage = stage "plain-helper" { do! Proc.ofTask (fun _ -> task { observed.Enqueue ("plain-helper") }) }

              let buildStage: Stage =
                  stage "build" {
                      let! cfg = cfgOpt
                      captureOutput

                      let! echoed = probeCmd "echo-args" [ cfg ] |> Proc.text
                      observed.Enqueue ($"echoed:{echoed}")

                      plainHelper

                      stage "inline-plain" {
                          when' (cfg = "Release")

                          do! Proc.ofTask (fun _ -> task { observed.Enqueue ($"inline:{cfg}") })
                      }
                  }
                  |> Stage.description "Build artifacts"

              Expect.equal buildStage.Name "build" "Expected stage Name"
              Expect.equal buildStage.Description (ValueSome "Build artifacts") "Expected Stage.description"
              Expect.isFalse buildStage.HasDiskCache "Expected default HasDiskCache = false"
              Expect.equal buildStage.Symbols.Length 1 "Expected cfgOpt harvested statically onto buildStage"
              Expect.equal plainHelper.Symbols.Length 0 "Expected PlainStage to carry zero symbols"

              use host = new BuildHost ()
              let streamedLines = ConcurrentQueue<string>()

              let summary =
                  (StageExecution.run
                      host
                      { StageExecution.defaultRequest [ buildStage ] with
                          Args = [ "-c"; "Release" ]
                          OnStreamLine = ValueSome (fun _ line -> streamedLines.Enqueue (line)) })
                      .GetAwaiter()
                      .GetResult()

              Expect.equal summary.Outcome Succeeded "Expected stage run to succeed"
              Expect.isEmpty (streamedLines.ToArray ()) "Expected captureOutput to suppress live lines on success"

              Expect.equal
                  (List.ofArray (observed.ToArray ()))
                  [ "echoed:1\nRelease"; "plain-helper"; "inline:Release" ]
                  "Expected post-let! Proc, PlainStage reference, and inline PlainStage to run in order"
          }

          test "multi-way let! ... and! ... resolves cleanly across Input, Opt, Arg, Produce, and StageDep without FS0041" {
              let optA = Opt.string "--alpha" |> Opt.def "A"
              let optB = Opt.int "--beta" |> Opt.def 7
              let argC = Arg.string "gamma" |> Arg.def "G"

              let prod1: Produce<string> =
                  produce "prod-1" {
                      let! a = optA
                      and! b = optB
                      return $"{a}-{b}"
                  }

              let prod2: Produce<int> =
                  produce "prod-2" {
                      let! p1 = prod1
                      and! c = argC
                      return p1.Length + c.Length
                  }

              Expect.isFalse prod1.IsFirewall "Expected produce to have IsFirewall = false"
              Expect.equal prod1.Name "prod-1" "Expected Producer Name"
              Expect.equal prod2.Requires.Length 1 "Expected prod2.Requires to record prod1"
              Expect.equal prod2.Requires[0].Name "prod-1" "Expected upstream producer name"
              Expect.equal prod2.Symbols.Length 3 "Expected prod2.Symbols to include transitive + direct symbols"

              let recorded = ResizeArray<string>()

              // Pure 3-way Input stage (InputStageBody)
              let pureInputStage =
                  stage "three-inputs" {
                      let! a = optA
                      and! b = optB
                      and! c = argC

                      do! Proc.ofTask (fun _ -> task { lock recorded (fun () -> recorded.Add ($"in:{a}:{b}:{c}")) })
                  }

              // Mixed 4-way Input + Produce + Arg stage (DepStageBody)
              let mixedDepStage =
                  stage "mixed-deps" {
                      let! p1 = prod1
                      and! b = optB
                      and! p2 = prod2
                      and! c = argC

                      do! Proc.ofTask (fun _ -> task { lock recorded (fun () -> recorded.Add ($"dep:{p1}:{b}:{p2}:{c}")) })
                  }

              // Explicit StageDep combinators
              let explicitDep = StageDep.zip (StageDep.ofInput optA) (StageDep.ofProduce prod2)

              let explicitDepStage =
                  stage "explicit-dep" {
                      let! a, p2 = explicitDep

                      do! Proc.ofTask (fun _ -> task { lock recorded (fun () -> recorded.Add ($"exp:{a}:{p2}")) })
                  }

              use host = new BuildHost ()

              let summary =
                  StageExecution.runSync host [ "--alpha"; "X"; "--beta"; "42"; "ZED" ] [ pureInputStage; mixedDepStage; explicitDepStage ]

              Expect.equal summary.Outcome Succeeded "Expected all multi-bind stages to succeed"
              Expect.equal (host.DagEngine.RunsOf prod1.Rule) 1 "Expected prod1 to execute once across stages"
              Expect.equal (host.DagEngine.RunsOf prod2.Rule) 1 "Expected prod2 to execute once across stages"

              Expect.equal (List.ofSeq recorded) [ "in:X:42:ZED"; "dep:X-42:42:7:ZED"; "exp:X:7" ] "Expected bound values across all stages"
          }

          test "whenSome, whenOk, whenEnv, whenPlatform, whenAll, whenAny, Stage.branch, workdir, and env directives behave deterministically" {
              let branchFlag = Opt.flag "--fast"
              let tagOpt = Opt.stringOption "--tag"
              let log = ResizeArray<string>()

              let fastBranch = stage "fast-path" { do! Proc.ofTask (fun _ -> task { lock log (fun () -> log.Add ("fast")) }) }

              let fullBranch =
                  stage "full-path" {
                      let! tag = tagOpt

                      whenSome tag (fun t -> stage "tagged" { do! Proc.ofTask (fun _ -> task { lock log (fun () -> log.Add ($"tag:{t}")) }) })

                      whenOk (Ok 99) (fun n -> stage "ok-stage" { do! Proc.ofTask (fun _ -> task { lock log (fun () -> log.Add ($"ok:{n}")) }) })

                      whenOk (Error "nope") (fun (_: int) ->
                          stage "err-stage" { do! Proc.ofTask (fun _ -> task { lock log (fun () -> log.Add ("err")) }) })
                  }

              let branched = Stage.branch branchFlag fastBranch fullBranch

              let tempSubDir = Path.Combine (Path.GetTempPath (), $"ranvier-stage-wd-{Guid.NewGuid ():N}")

              Directory.CreateDirectory (tempSubDir) |> ignore

              try
                  let envAndDirStage: PlainStage =
                      stage "env-and-dir" {
                          workdir tempSubDir
                          env "RANVIER_STAGE_TEST" "hello-stage"
                          whenEnv "RANVIER_STAGE_TEST"
                          whenAll [ true; true ]
                          whenAny [ false; true ]

                          if RuntimeInformation.IsOSPlatform (OSPlatform.Windows) then
                              whenWindows
                          elif RuntimeInformation.IsOSPlatform (OSPlatform.Linux) then
                              whenLinux
                          else
                              whenMacOS

                          let! ctx = Proc.context

                          do!
                              Proc.ofTask (fun _ ->
                                  task {
                                      lock log (fun () ->
                                          let envVal = ctx.Env["RANVIER_STAGE_TEST"]

                                          log.Add ($"wd:{Path.GetFullPath ctx.WorkDir = Path.GetFullPath tempSubDir}")

                                          log.Add ($"env:{envVal}"))
                                  })
                      }

                  let skippedEnvStage: PlainStage =
                      stage "missing-env" {
                          unsetEnv "RANVIER_STAGE_MISSING"
                          whenEnv "RANVIER_STAGE_MISSING"
                          do! Proc.ofTask (fun _ -> task { lock log (fun () -> log.Add ("should-not-run")) })
                      }

                  use host = new BuildHost ()
                  let origCwd = Environment.CurrentDirectory

                  let s1 = StageExecution.runSync host [ "--tag"; "v1.0" ] [ branched; envAndDirStage; skippedEnvStage ]

                  Expect.equal Environment.CurrentDirectory origCwd "Environment.CurrentDirectory must never mutate"
                  Expect.equal s1.Outcome Succeeded "Expected pipeline to succeed"

                  Expect.equal
                      (List.ofSeq log)
                      [ "tag:v1.0"; "ok:99"; "wd:True"; "env:hello-stage" ]
                      "Expected full branch, whenSome, whenOk(Ok), workdir, and env to execute while missing-env skipped"

                  match s1.Reports[2].Outcome with
                  | Skipped (ValueSome reason) -> Expect.stringContains reason "RANVIER_STAGE_MISSING" "Expected missing env skip reason"
                  | other -> failtest $"Expected Skipped with reason, got {other}"

                  log.Clear ()
                  let s2 = StageExecution.runSync host [ "--fast" ] [ branched ]
                  Expect.equal s2.Outcome Succeeded "Expected fast branch to succeed"

                  Expect.equal (List.ofSeq log) [ "fast" ] "Expected Stage.branch to run fastBranch when --fast is set"
              finally
                  if Directory.Exists (tempSubDir) then
                      Directory.Delete (tempSubDir, true)
          } ]

let private dagAndParallelTests =
    testList
        "dag-and-parallel"
        [ test "parallel' 4 shares single-flight Produce execution once and preserves declaration order in reports and timings" {
              let mutable producerBodyRuns = 0

              let sharedProducer =
                  produce "shared-artifact" {
                      do!
                          Proc.ofTask (fun ct ->
                              task {
                                  Interlocked.Increment (&producerBodyRuns)
                                  |> ignore

                                  do! Task.Delay (60, ct)
                              })

                      return "artifact-hash-abc"
                  }

              let results = ConcurrentDictionary<string, string>()

              let makeWorker (idx: int) (delayMs: int) : Stage =
                  stage $"worker-{idx}" {
                      let! v = sharedProducer

                      do!
                          Proc.ofTask (fun ct ->
                              task {
                                  do! Task.Delay (delayMs, ct)
                                  results[$"worker-{idx}"] <- v
                              })
                  }

              let parallelParent =
                  stage "parallel-suite" {
                      parallel' 4
                      makeWorker 1 80
                      makeWorker 2 10
                      makeWorker 3 50
                      makeWorker 4 5
                  }

              use host = new BuildHost ()
              let summary = StageExecution.runSync host [] [ parallelParent ]

              Expect.equal summary.Outcome Succeeded "Expected parallel suite to succeed"

              Expect.equal (host.DagEngine.RunsOf sharedProducer.Rule) 1 "Expected DagEngine.RunsOf = 1 under parallel single-flight"

              Expect.equal producerBodyRuns 1 "Expected producer body to execute exactly once"

              for i in 1..4 do
                  Expect.equal results[$"worker-{i}"] "artifact-hash-abc" $"Expected worker-{i} to receive shared value"

              let nestedNames = summary.Reports[0].Nested |> List.map _.Name

              Expect.equal nestedNames [ "worker-1"; "worker-2"; "worker-3"; "worker-4" ] "Expected declaration order in Nested reports"

              let timingNames =
                  summary.Timings
                  |> List.map (fun t -> t.Name, t.Depth)

              Expect.equal
                  timingNames
                  [ "parallel-suite", 0; "worker-1", 1; "worker-2", 1; "worker-3", 1; "worker-4", 1 ]
                  "Expected deterministic depth and declaration order in StageTiming list"
          }

          test
              "leaf CLI input tracking keeps Produce warm when unrelated flags change and early cutoff stops downstream recomputation on produceFirewall" {
              let flagA = Opt.string "--flag-a" |> Opt.def "alpha-1"
              let unrelatedFlag = Opt.string "--unrelated" |> Opt.def "u-1"

              let firewallDigest =
                  produceFirewall "normalized-digest" Hasher.string {
                      let! a = flagA
                      // Normalize prefix before '-' so "alpha-1" and "alpha-2" yield equal digest "alpha",
                      // while "beta-1" yields "beta".
                      let prefix =
                          match a.IndexOf ('-') with
                          | idx when idx > 0 -> a.Substring (0, idx)
                          | _ -> a

                      return prefix
                  }

              Expect.isTrue firewallDigest.IsFirewall "Expected produceFirewall to set IsFirewall = true"

              let downstreamDerived =
                  produce "downstream-package" {
                      let! digest = firewallDigest
                      return $"pkg:{digest}"
                  }

              let observedOutputs = ResizeArray<string>()

              let consumerStage =
                  stage "consume" {
                      let! pkg = downstreamDerived
                      and! u = unrelatedFlag

                      do! Proc.ofTask (fun _ -> task { observedOutputs.Add ($"{pkg}|{u}") })
                  }

              use host = new BuildHost ()

              // Run 1: initial cold evaluation
              let r1 = StageExecution.runSync host [ "--flag-a"; "alpha-1"; "--unrelated"; "u-1" ] [ consumerStage ]

              Expect.equal r1.Outcome Succeeded "Run 1 should succeed"
              Expect.equal (host.DagEngine.RunsOf firewallDigest.Rule) 1 "Run 1 firewall RunsOf = 1"
              Expect.equal (host.DagEngine.RunsOf downstreamDerived.Rule) 1 "Run 1 downstream RunsOf = 1"

              // Run 2: only --unrelated changes -> neither firewallDigest nor downstreamDerived re-runs!
              let r2 = StageExecution.runSync host [ "--flag-a"; "alpha-1"; "--unrelated"; "u-2" ] [ consumerStage ]

              Expect.equal r2.Outcome Succeeded "Run 2 should succeed"

              Expect.equal (host.DagEngine.RunsOf firewallDigest.Rule) 1 "Unrelated flag must not invalidate firewallDigest"

              Expect.equal (host.DagEngine.RunsOf downstreamDerived.Rule) 1 "Unrelated flag must not invalidate downstreamDerived"

              // Run 3: --flag-a changes from "alpha-1" to "alpha-2" -> firewallDigest re-runs (RunsOf = 2),
              // computes equal digest "alpha", and early cutoff skips downstreamDerived (RunsOf stays 1)!
              let r3 = StageExecution.runSync host [ "--flag-a"; "alpha-2"; "--unrelated"; "u-2" ] [ consumerStage ]

              Expect.equal r3.Outcome Succeeded "Run 3 should succeed"

              Expect.equal (host.DagEngine.RunsOf firewallDigest.Rule) 2 "Changed --flag-a must recompute firewallDigest (RunsOf = 2)"

              Expect.equal (host.DagEngine.RunsOf downstreamDerived.Rule) 1 "Equal firewall digest must early-cutoff downstreamDerived (RunsOf = 1)"

              // Run 4: --flag-a changes to "beta-1" -> firewallDigest outputs "beta" (different hash),
              // so downstreamDerived recomputes (RunsOf = 2)!
              let r4 = StageExecution.runSync host [ "--flag-a"; "beta-1"; "--unrelated"; "u-2" ] [ consumerStage ]

              Expect.equal r4.Outcome Succeeded "Run 4 should succeed"
              Expect.equal (host.DagEngine.RunsOf firewallDigest.Rule) 3 "Run 4 firewall RunsOf = 3"

              Expect.equal (host.DagEngine.RunsOf downstreamDerived.Rule) 2 "Changed firewall digest must recompute downstreamDerived (RunsOf = 2)"

              Expect.equal
                  (List.ofSeq observedOutputs)
                  [ "pkg:alpha|u-1"; "pkg:alpha|u-2"; "pkg:alpha|u-2"; "pkg:beta|u-2" ]
                  "Expected exact outputs across all 4 incremental runs"
          } ]

let private reviewFocus3AndResilienceTests =
    testList
        "resilience-and-lifecycle"
        [ test
              "Review Focus #3: Stage.whenNot skips before running Produce (RunsOf = 0); active retry reuses Produce once and onFailure reads TryGetProduce after retries exhaust" {
              let dryOpt = Opt.flag "--dry"

              let expensiveProducer = produce "expensive-version" { return "1.2.3-rc1" }

              let neverDemandedProducer = produce "cold-producer" { return "never" }

              let mutable deployAttempts = 0
              let mutable onFailureCalls = 0
              let mutable failureObservedVer: string voption = ValueNone
              let mutable failureObservedCold: string voption = ValueNone
              let mutable failureStageName = ""

              let deployStage =
                  stage "deploy" {
                      let! ver = expensiveProducer
                      retry 1

                      onFailure (fun ctx ->
                          proc {
                              onFailureCalls <- onFailureCalls + 1
                              failureStageName <- ctx.StageName
                              failureObservedVer <- ctx.TryGetProduce expensiveProducer
                              failureObservedCold <- ctx.TryGetProduce neverDemandedProducer
                          })

                      do!
                          Proc.ofTask (fun _ ->
                              task {
                                  deployAttempts <- deployAttempts + 1

                                  return! Task.FromException (InvalidOperationException $"deploy boom ({ver}) #{deployAttempts}")
                              })
                  }
                  |> Stage.whenNot dryOpt "--dry is set"

              use host = new BuildHost ()

              // Part A: skipped via --dry -> 0 producer runs!
              let drySummary = StageExecution.runSync host [ "--dry" ] [ deployStage ]

              Expect.equal (host.DagEngine.RunsOf expensiveProducer.Rule) 0 "Skipped stage must execute 0 upstream producers"

              Expect.equal deployAttempts 0 "Skipped stage must execute 0 attempts"
              Expect.equal onFailureCalls 0 "Skipped stage must not run onFailure"

              Expect.equal drySummary.Reports[0].Outcome (Skipped (ValueSome "--dry is set")) "Expected Skipped with reason"

              // Part B: active run fails both attempt 1 and retry attempt 2 -> 2 stage attempts, 1 producer run, 1 onFailure call after retries exhaust!
              let activeSummary = StageExecution.runSync host [] [ deployStage ]
              Expect.equal activeSummary.Outcome Failed "Expected failed outcome after retries exhaust"
              Expect.equal deployAttempts 2 "Expected 1 initial attempt + 1 retry = 2 attempts"

              Expect.equal (host.DagEngine.RunsOf expensiveProducer.Rule) 1 "Expected expensiveProducer to run once across retries"

              Expect.equal (host.DagEngine.RunsOf neverDemandedProducer.Rule) 0 "TryGetProduce must never execute cold producers"

              Expect.equal onFailureCalls 1 "Expected onFailure to run once only after retries exhaust"
              Expect.equal failureStageName "deploy" "Expected FailureContext.StageName = deploy"

              Expect.equal failureObservedVer (ValueSome "1.2.3-rc1") "Expected TryGetProduce to return computed producer value"

              Expect.equal failureObservedCold ValueNone "Expected TryGetProduce on cold producer to return ValueNone"

              // Part C: retry recovery (attempt 1 fails, attempt 2 succeeds) -> 0 onFailure calls, Succeeded!
              let mutable flakyAttempts = 0
              let mutable flakyOnFailure = 0

              let flakyStage =
                  stage "flaky-deploy" {
                      let! ver = expensiveProducer
                      retry 1

                      onFailure (fun _ -> proc { flakyOnFailure <- flakyOnFailure + 1 })

                      do!
                          Proc.ofTask (fun _ ->
                              task {
                                  flakyAttempts <- flakyAttempts + 1

                                  if flakyAttempts = 1 then
                                      return! Task.FromException (InvalidOperationException $"transient {ver}")
                              })
                  }

              let recoveredSummary = StageExecution.runSync host [] [ flakyStage ]
              Expect.equal recoveredSummary.Outcome Succeeded "Expected retry recovery to succeed"
              Expect.equal flakyAttempts 2 "Expected 2 attempts on flaky stage"
              Expect.equal flakyOnFailure 0 "Expected onFailure not to run when retry succeeds"

              Expect.equal (host.DagEngine.RunsOf expensiveProducer.Rule) 1 "Expected warm producer to stay at 1 total run"
          }

          test
              "stage timeout records FailureKind.TimedOut and runs onFailure + finally'; invocation CancellationToken records Cancelled, skips onFailure, and still runs finally'" {
              // 1. Stage timeout triggers TimedOut, runs onFailure, and runs finally'
              let events = ConcurrentQueue<string>()
              let mutable observedPrimary: FailureKind voption = ValueNone

              let timedOutStage: PlainStage =
                  stage "slow-stage" {
                      timeout (TimeSpan.FromMilliseconds 120.0)
                      retry 2

                      onFailure (fun ctx ->
                          proc {
                              observedPrimary <- ValueSome ctx.Primary
                              events.Enqueue ("timeout-onFailure")
                          })

                      finally' (stage "slow-cleanup" { do! Proc.ofTask (fun _ -> task { events.Enqueue ("timeout-finally") }) })

                      do!
                          Proc.ofTask (fun ct ->
                              task {
                                  events.Enqueue ("attempt-start")
                                  do! Task.Delay (5_000, ct)
                              })
                  }

              use host = new BuildHost ()
              let timeoutSummary = StageExecution.runSync host [] [ timedOutStage ]

              Expect.equal timeoutSummary.Outcome Failed "Stage timeout must classify as Failed"

              match observedPrimary with
              | ValueSome (FailureKind.TimedOut (label, _)) -> Expect.equal label "slow-stage" "Expected TimedOut label to name the timed-out stage"
              | other -> failtest $"Expected FailureKind.TimedOut, got {other}"

              let timeoutEvents = List.ofArray (events.ToArray ())

              Expect.equal
                  timeoutEvents
                  [ "attempt-start"; "timeout-onFailure"; "timeout-finally" ]
                  "Expected stage timeout not to retry past budget and to run onFailure then finally'"

              // 2. Invocation CancellationToken records Cancelled, skips onFailure, and runs finally' under grace budget
              let cancelEvents = ConcurrentQueue<string>()
              use invCts = new CancellationTokenSource ()

              let enteredGate = new TaskCompletionSource (TaskCreationOptions.RunContinuationsAsynchronously)

              let cancellableStage: PlainStage =
                  stage "cancellable-stage" {
                      onFailure (fun _ -> proc { cancelEvents.Enqueue ("cancel-onFailure-MUST-NOT-RUN") })

                      finally' (
                          stage "cancel-cleanup" {
                              do!
                                  Proc.ofTask (fun graceCt ->
                                      task {
                                          Expect.isFalse graceCt.IsCancellationRequested "Expected finally' to receive an uncancelled 5s grace token"

                                          do! Task.Delay (25, graceCt)
                                          cancelEvents.Enqueue ("cancel-finally")
                                      })
                          }
                      )

                      do!
                          Proc.ofTask (fun ct ->
                              task {
                                  enteredGate.TrySetResult () |> ignore
                                  do! Task.Delay (30_000, ct)
                              })
                  }

              let runTask =
                  StageExecution.run host { StageExecution.defaultRequest [ cancellableStage ] with CancellationToken = invCts.Token }

              enteredGate.Task.Wait (TimeSpan.FromSeconds 5.0)
              |> ignore

              invCts.Cancel ()

              let cancelSummary = runTask.GetAwaiter().GetResult()
              Expect.equal cancelSummary.Outcome Cancelled "Invocation cancellation must classify as Cancelled"
              Expect.equal cancelSummary.Reports[0].Outcome Cancelled "Stage report must classify as Cancelled"

              Expect.equal (List.ofArray (cancelEvents.ToArray ())) [ "cancel-finally" ] "Cancellation must skip onFailure and still run finally'"
          }

          test "continueOnFailure, failIfSkipped, acceptExit, captureOutput failure dump, and annotations bypassing quiet/captureOutput" {
              let dumpedLines = ResizeArray<string * StdStream * string>()
              let annotations = ResizeArray<Annotation>()

              let nonPropagatingFail: PlainStage =
                  stage "soft-fail" {
                      continueOnFailure
                      captureOutput
                      do! Proc.warn "heads up from soft-fail"
                      probeCmd "streams" [ "captured-out"; "captured-err"; "5" ]
                  }

              let acceptedNonZero: PlainStage =
                  stage "accepted-exit" {
                      quiet
                      acceptExit [ 0; 7 ]
                      do! Proc.notice "notice from quiet stage"
                      probeCmd "streams" [ "quiet-out"; "quiet-err"; "7" ]
                  }

              let strictSkipped: PlainStage =
                  stage "strict-skip" {
                      failIfSkipped
                      whenReason false "missing credentials"
                      probeCmd "echo-args" [ "unreachable" ]
                  }

              use host = new BuildHost ()

              let s1 =
                  (StageExecution.run
                      host
                      { StageExecution.defaultRequest [ nonPropagatingFail; acceptedNonZero ] with
                          OnCapturedFailureLine = ValueSome (fun stg stream line -> dumpedLines.Add (stg, stream, line))
                          OnAnnotation = ValueSome (fun ann -> annotations.Add (ann)) })
                      .GetAwaiter()
                      .GetResult()

              Expect.equal s1.Outcome Succeeded "continueOnFailure child failure should not fail overall pipeline"
              Expect.equal s1.Reports[0].Outcome Failed "soft-fail own outcome should still be Failed"
              Expect.isFalse s1.Reports[0].Propagates "soft-fail Propagates should be false"
              Expect.equal s1.Reports[1].Outcome Succeeded "accepted-exit 7 should succeed"
              Expect.isTrue s1.Reports[1].Propagates "normal stage Propagates should be true"
              Expect.equal annotations.Count 2 "Annotations must bypass both captureOutput and quiet"

              Expect.isTrue
                  (dumpedLines
                   |> Seq.exists (fun (stg, s, l) -> stg = "soft-fail" && s = Out && l = "captured-out"))
                  "Failed captureOutput stage must dump buffered stdout lines"

              Expect.isTrue
                  (dumpedLines
                   |> Seq.exists (fun (stg, s, l) -> stg = "soft-fail" && s = Err && l = "captured-err"))
                  "Failed captureOutput stage must dump buffered stderr lines"

              let s2 = StageExecution.runSync host [] [ strictSkipped ]
              Expect.equal s2.Outcome Failed "failIfSkipped must turn a skipped stage into Failed"

              match s2.Reports[0].Failures with
              | [ FailureKind.Reported msg ] ->
                  Expect.stringContains msg "missing credentials" "Expected failIfSkipped message to include skip reason"
              | other -> failtest $"Expected single FailureKind.Reported, got {other}"
          }

          test "BuildHost.Dispose cancels in-flight invocations deterministically and is idempotent" {
              let host = new BuildHost ()

              let started = new TaskCompletionSource (TaskCreationOptions.RunContinuationsAsynchronously)

              let finallyRan = new TaskCompletionSource (TaskCreationOptions.RunContinuationsAsynchronously)

              let longStage: PlainStage =
                  stage "long-running" {
                      finally' (stage "dispose-cleanup" { do! Proc.ofTask (fun _ -> task { finallyRan.TrySetResult () |> ignore }) })

                      do!
                          Proc.ofTask (fun ct ->
                              task {
                                  started.TrySetResult () |> ignore
                                  do! Task.Delay (30_000, ct)
                              })
                  }

              let runTask = StageExecution.run host (StageExecution.defaultRequest [ longStage ])
              Expect.isTrue (started.Task.Wait (TimeSpan.FromSeconds 5.0)) "Expected longStage to start"

              host.Dispose ()
              host.Dispose () // idempotent second call

              let summary = runTask.GetAwaiter().GetResult()
              Expect.equal summary.Outcome Cancelled "Disposing BuildHost must cancel in-flight invocation"

              Expect.isTrue finallyRan.Task.IsCompleted "Disposing BuildHost must await finally' teardown before returning"
          }

          test
              "stepTimeout resets per retry attempt, records TimedOut + onFailure on exhaustion, and Stage.whenInput / Stage.when' / parallel' 0 / silent / verbose work" {
              // 1. stepTimeout resets per retry attempt: attempt 1 times out, attempt 2 finishes fast -> Succeeded!
              let mutable stepAttempts = 0

              let retryStepTimeoutStage: PlainStage =
                  stage "step-timeout-recover" {
                      stepTimeout (TimeSpan.FromMilliseconds 80.0)
                      retry 1

                      do!
                          Proc.ofTask (fun ct ->
                              task {
                                  let n = Interlocked.Increment (&stepAttempts)

                                  if n = 1 then
                                      do! Task.Delay (5_000, ct)
                              })
                  }

              // 2. stepTimeout exhausting all retries -> Failed with FailureKind.TimedOut and runs onFailure
              let mutable exhaustedPrimary: FailureKind voption = ValueNone

              let exhaustedStepTimeoutStage: PlainStage =
                  stage "step-timeout-exhaust" {
                      stepTimeout (TimeSpan.FromMilliseconds 60.0)
                      retry 1

                      onFailure (fun ctx -> proc { exhaustedPrimary <- ValueSome ctx.Primary })

                      do! Proc.ofTask (fun ct -> task { do! Task.Delay (5_000, ct) })
                  }

              // 3. Stage.whenInput, overloaded Stage.when'(cond, ?reason), parallel' 0, silent -> verbose override
              let enableOpt = Opt.flag "--enable-extra"
              let producerRuns = ref 0

              let guardedProducer =
                  produce "when-input-prod" {
                      Interlocked.Increment (&producerRuns.contents)
                      |> ignore

                      return "enabled"
                  }

              let whenInputStage =
                  stage "extra" {
                      let! v = guardedProducer
                      Stage.when' ((v = "enabled"), "unexpected value")
                      return ()
                  }
                  |> Stage.whenInput enableOpt "--enable-extra not passed"

              let streamed = ConcurrentQueue<string>()

              let silentWithVerboseChild: PlainStage =
                  stage "silent-parent" {
                      silent
                      parallel' 0

                      stage "verbose-child" {
                          verbose
                          probeCmd "streams" [ "visible-from-verbose"; ""; "0" ]
                      }

                      stage "skipped-overload" {
                          Stage.when' (false, "overloaded reason")
                          probeCmd "echo-args" [ "never" ]
                      }
                  }

              use host = new BuildHost ()

              let r1 = StageExecution.runSync host [] [ retryStepTimeoutStage; whenInputStage ]
              Expect.equal r1.Outcome Succeeded "stepTimeout recovery + skipped whenInput stage should succeed"
              Expect.equal stepAttempts 2 "Expected 2 step attempts"
              Expect.equal producerRuns.Value 0 "Stage.whenInput false must skip before demanding Produce"

              Expect.equal r1.Reports[1].Outcome (Skipped (ValueSome "--enable-extra not passed")) "Expected Stage.whenInput skip reason"

              let r2 = StageExecution.runSync host [ "--enable-extra" ] [ whenInputStage ]
              Expect.equal r2.Outcome Succeeded "Stage.whenInput true should succeed"
              Expect.equal producerRuns.Value 1 "Stage.whenInput true should run producer once"

              let r3 = StageExecution.runSync host [] [ exhaustedStepTimeoutStage ]
              Expect.equal r3.Outcome Failed "Exhausted stepTimeout must fail stage"

              match exhaustedPrimary with
              | ValueSome (FailureKind.TimedOut _) -> ()
              | other -> failtest $"Expected FailureKind.TimedOut in onFailure, got {other}"

              let r4 =
                  (StageExecution.run
                      host
                      { StageExecution.defaultRequest [ silentWithVerboseChild ] with
                          OnStreamLine = ValueSome (fun _ line -> streamed.Enqueue (line)) })
                      .GetAwaiter()
                      .GetResult()

              Expect.equal r4.Outcome Succeeded "silent parent with parallel' 0 should succeed"

              Expect.contains (streamed.ToArray ()) "visible-from-verbose" "verbose child should restore live streaming inside silent parent"

              Expect.equal r4.Reports[0].Nested[1].Outcome (Skipped (ValueSome "overloaded reason")) "Expected Stage.when'(false, reason) skip reason"
          } ]

let private fixRound1RegressionTests =
    testList
        "fix-round-1-regressions"
        [ test "BuildHost.Graph executes exclusively on dedicated dispatcher thread and preserves ordered telemetry under parallel'" {
              let callerThreadId = Thread.CurrentThread.ManagedThreadId
              let customSyncCtx = SynchronizationContext ()
              let prevSyncCtx = SynchronizationContext.Current
              SynchronizationContext.SetSynchronizationContext (customSyncCtx)

              try
                  use host = new BuildHost ()
                  let observedThreads = ConcurrentDictionary<int, bool>()
                  let mutable peakStages = 0
                  let mutable peakSteps = 0

                  host.RunOnGraph (fun () ->
                      observedThreads[Thread.CurrentThread.ManagedThreadId] <- true

                      createEffect (fun () ->
                          observedThreads[Thread.CurrentThread.ManagedThreadId] <- true
                          let sc = host.ActiveStageCount.Value
                          let stc = host.ActiveStepCount.Value
                          let _ = host.StageStatuses.Value

                          if sc > peakStages then
                              peakStages <- sc

                          if stc > peakSteps then
                              peakSteps <- stc))

                  let parStage: PlainStage =
                      stage "telemetry-root" {
                          parallel' 4

                          for i in 1..4 do
                              stage $"w-{i}" { do! Proc.ofTask (fun ct -> task { do! Task.Delay (15, ct) }) }
                      }

                  for _ in 1..10 do
                      let summary = StageExecution.runSync host [] [ parStage ]
                      Expect.equal summary.Outcome Succeeded "Expected parallel telemetry stage to succeed"

                      let finalStages, finalSteps, finalMap =
                          host.RunOnGraph (fun () -> host.ActiveStageCount.Value, host.ActiveStepCount.Value, host.StageStatuses.Value)

                      Expect.equal finalStages 0 "ActiveStageCount must settle to 0 without out-of-order post corruption"

                      Expect.equal finalSteps 0 "ActiveStepCount must settle to 0 without out-of-order post corruption"

                      Expect.equal finalMap["telemetry-root"] (ValueSome Succeeded) "Expected telemetry-root Succeeded"

                      for i in 1..4 do
                          Expect.equal finalMap[$"w-{i}"] (ValueSome Succeeded) $"Expected w-{i} Succeeded in StageStatuses"

                  Expect.isTrue
                      (obj.ReferenceEquals (SynchronizationContext.Current, customSyncCtx))
                      "Caller SynchronizationContext must never be clobbered"

                  let threadIds = observedThreads.Keys |> Seq.toArray

                  Expect.equal threadIds.Length 1 $"Expected single dedicated Graph dispatcher thread, got {threadIds.Length}"

                  Expect.notEqual threadIds[0] callerThreadId "Graph dispatcher thread must be dedicated background thread"

                  Expect.isGreaterThanOrEqual peakStages 2 "Expected concurrent active stages tracked on Graph"
                  Expect.isGreaterThanOrEqual peakSteps 2 "Expected concurrent active steps tracked on Graph"
              finally
                  SynchronizationContext.SetSynchronizationContext (prevSyncCtx)
          }

          test "stage timeout on slow Produce awaits and terminates spawned ChildProbe tree before returning or disposing BuildHost" {
              let grandchildPidTcs = TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously)

              let mutable producerSettled = 0

              let slowChildProducer =
                  produce "slow-subprocess-producer" {
                      let c =
                          probeCmd "sleep-with-child" [ "30000" ]
                          |> Cmd.tapLines (fun stream line ->
                              if stream = Out then
                                  let mutable parsed = 0

                                  if
                                      Int32.TryParse (line.Trim (), &parsed)
                                      && parsed > 0
                                  then
                                      grandchildPidTcs.TrySetResult (parsed) |> ignore)

                      try
                          return! Proc.text c
                      finally
                          Thread.Sleep (50)
                          Volatile.Write (&producerSettled, 1)
                  }

              let consumerStage =
                  stage "impatient-consumer" {
                      timeout (TimeSpan.FromMilliseconds 250.0)
                      let! v = slowChildProducer
                      do! Proc.notice v
                  }

              let mutable gcPidOpt: int voption = ValueNone

              try
                  let host = new BuildHost ()

                  let runTask = StageExecution.run host (StageExecution.defaultRequest [ consumerStage ])

                  let gotPid = grandchildPidTcs.Task.Wait (TimeSpan.FromSeconds 5.0)

                  Expect.isTrue gotPid "Expected ChildProbe sleep-with-child to report grandchild PID before stage timeout"

                  let gcPid = grandchildPidTcs.Task.Result
                  gcPidOpt <- ValueSome gcPid

                  let summary = runTask.GetAwaiter().GetResult()
                  Expect.equal summary.Outcome Failed "Expected impatient-consumer to fail with TimedOut"

                  Expect.equal (Volatile.Read (&producerSettled)) 1 "In-flight Produce task must fully settle before StageExecution.run returns"

                  host.Dispose ()

                  if OperatingSystem.IsWindows () then
                      let stillAlive =
                          try
                              let p = System.Diagnostics.Process.GetProcessById (gcPid)
                              not p.HasExited
                          with :? ArgumentException ->
                              false

                      Expect.isFalse stillAlive $"Expected grandchild PID {gcPid} to be terminated before run/Dispose returned"
              finally
                  match gcPidOpt with
                  | ValueSome pid ->
                      try
                          let p = System.Diagnostics.Process.GetProcessById (pid)

                          if not p.HasExited then
                              p.Kill (true)
                      with _ ->
                          ()
                  | ValueNone -> ()
          }

          test "dynamic StageDirectives inside use and after let! Proc execute properly instead of becoming no-ops" {
              let events = ResizeArray<string>()
              let dumped = ResizeArray<string>()

              let makeDisp tag =
                  { new IDisposable with
                      member _.Dispose() =
                          events.Add ($"dispose:{tag}") }

              let skipInUseStage: PlainStage =
                  stage "skip-in-use" {
                      use _d = makeDisp "u1"
                      whenReason false "skipped-inside-use"
                      do! Proc.ofTask (fun _ -> task { events.Add ("UNREACHABLE-after-use-when") })
                  }

              let skipAfterProcStage: PlainStage =
                  stage "skip-after-proc" {
                      let! echoed = probeCmd "echo-args" [ "halt-here" ] |> Proc.text
                      whenReason (not (echoed.Contains ("halt-here", StringComparison.Ordinal))) "skipped-after-proc"
                      do! Proc.ofTask (fun _ -> task { events.Add ("UNREACHABLE-after-proc-when") })
                  }

              let dynamicLifecycleStage: PlainStage =
                  stage "dynamic-lifecycle" {
                      use _d = makeDisp "u2"
                      let! _ = probeCmd "echo-args" [ "setup" ] |> Proc.text
                      captureOutput
                      continueOnFailure

                      onFailure (fun ctx -> proc { events.Add ($"onFailure:{ctx.StageName}") })

                      finally' (stage "dyn-finally" { do! Proc.ofTask (fun _ -> task { events.Add ("dyn-finally") }) })

                      probeCmd "streams" [ "dyn-captured-out"; "dyn-captured-err"; "4" ]
                  }

              use host = new BuildHost ()

              let summary =
                  (StageExecution.run
                      host
                      { StageExecution.defaultRequest [ skipInUseStage; skipAfterProcStage; dynamicLifecycleStage ] with
                          OnCapturedFailureLine = ValueSome (fun _ _ line -> dumped.Add (line)) })
                      .GetAwaiter()
                      .GetResult()

              Expect.equal summary.Outcome Succeeded "Pipeline should succeed since first two stages skipped and third has continueOnFailure"

              Expect.equal summary.Reports[0].Outcome (Skipped (ValueSome "skipped-inside-use")) "whenReason inside use must skip stage"

              Expect.equal summary.Reports[1].Outcome (Skipped (ValueSome "skipped-after-proc")) "whenReason after Proc must skip stage"

              Expect.equal summary.Reports[2].Outcome Failed "dynamicLifecycleStage own outcome must be Failed"
              Expect.isFalse summary.Reports[2].Propagates "dynamic continueOnFailure must set Propagates = false"
              Expect.contains dumped "dyn-captured-out" "dynamic captureOutput must buffer and dump output on failure"

              Expect.equal
                  (List.ofSeq events)
                  [ "dispose:u1"; "dispose:u2"; "onFailure:dynamic-lifecycle"; "dyn-finally" ]
                  "Expected use disposals, dynamic onFailure, and dynamic finally' with zero unreachable steps"
          }

          test "stage timeout under parallel' preserves fast sibling failures in FailureContext.Secondary without duplicate TimedOut" {
              let mutable capturedPrimary: FailureKind voption = ValueNone
              let mutable capturedSecondary: FailureKind list = []

              let suite: PlainStage =
                  stage "parallel-timeout-suite" {
                      timeout (TimeSpan.FromMilliseconds 140.0)
                      parallel' 2

                      onFailure (fun ctx ->
                          proc {
                              capturedPrimary <- ValueSome ctx.Primary
                              capturedSecondary <- ctx.Secondary
                          })

                      stage "fast-fail-sibling" { do! Proc.fail "fast-sibling-boom" }

                      stage "hanging-sibling" { do! Proc.ofTask (fun ct -> task { do! Task.Delay (10_000, ct) }) }
                  }

              use host = new BuildHost ()
              let summary = StageExecution.runSync host [] [ suite ]
              Expect.equal summary.Outcome Failed "Expected parallel timeout suite to fail"

              match capturedPrimary with
              | ValueSome (FailureKind.TimedOut (lbl, _)) -> Expect.equal lbl "parallel-timeout-suite" "Expected stage timeout as Primary failure"
              | other -> failtest $"Expected TimedOut Primary, got {other}"

              Expect.equal
                  capturedSecondary
                  [ FailureKind.Reported "fast-sibling-boom" ]
                  "Expected fast sibling failure preserved in Secondary with zero duplicate TimedOut entries"
          }

          test "stage timeout and stepTimeout honour BuildHost.TimeProvider virtual time" {
              let fakeClock = new ManualTimeProvider ()

              use host = new BuildHost ({ BuildHostOptions.Default with TimeProvider = fakeClock })

              let entered = TaskCompletionSource (TaskCreationOptions.RunContinuationsAsynchronously)

              let virtualTimeoutStage: PlainStage =
                  stage "virtual-timeout" {
                      timeout (TimeSpan.FromSeconds 30.0)

                      do!
                          Proc.ofTask (fun ct ->
                              task {
                                  entered.TrySetResult () |> ignore
                                  do! Task.Delay (Timeout.InfiniteTimeSpan, ct)
                              })
                  }

              let sw = System.Diagnostics.Stopwatch.StartNew ()

              let runTask = StageExecution.run host (StageExecution.defaultRequest [ virtualTimeoutStage ])

              Expect.isTrue (entered.Task.Wait (TimeSpan.FromSeconds 5.0)) "Expected virtualTimeoutStage to enter step"

              fakeClock.Advance (TimeSpan.FromSeconds 31.0)
              let finishedFast = runTask.Wait (TimeSpan.FromSeconds 2.0)

              if not finishedFast then
                  host.Dispose ()
                  failtest "Stage timeout did not honour BuildHost.TimeProvider.Advance within 2s"

              let summary = runTask.GetAwaiter().GetResult()
              sw.Stop ()

              Expect.equal summary.Outcome Failed "Expected virtual 30s timeout to trigger immediately on Advance"
              Expect.isLessThan sw.Elapsed (TimeSpan.FromSeconds 5.0) "Must not wait 30s of wall-clock time"

              Expect.equal summary.Reports[0].Elapsed (TimeSpan.FromSeconds 31.0) "Report Elapsed must reflect TimeProvider"
          }

          test
              "OnStageStart and OnStageComplete callbacks are strictly 1-to-1 paired across skipped, failIfSkipped, demand-failing, and pre-cancelled runs" {
              let starts = ResizeArray<string>()
              let completes = ResizeArray<string>()
              let gate = obj ()
              let skipFlag = Opt.flag "--skip-pre"

              let failingProducer = produce "boom-producer" { return! Proc.fail "producer-exploded" }

              let preGuardSkipped =
                  stage "s-preguard-skip" { do! Proc.notice "nope" }
                  |> Stage.whenNot skipFlag "pre-skipped"

              let directiveSkipped: PlainStage =
                  stage "s-directive-skip" {
                      when' false
                      do! Proc.notice "nope"
                  }

              let normalOk: PlainStage = stage "s-normal-ok" { do! Proc.ret () }

              let failSkipped: PlainStage =
                  stage "s-fail-if-skipped" {
                      continueOnFailure
                      failIfSkipped
                      whenReason false "must-fail"
                      do! Proc.ret ()
                  }

              let depFailing =
                  stage "s-dep-fail" {
                      let! _ = failingProducer
                      do! Proc.ret ()
                  }

              use host = new BuildHost ()

              let _ =
                  (StageExecution.run
                      host
                      { StageExecution.defaultRequest [ preGuardSkipped; directiveSkipped; normalOk; failSkipped; depFailing ] with
                          Args = [ "--skip-pre" ]
                          OnStageStart = ValueSome (fun name _ _ -> lock gate (fun () -> starts.Add (name)))
                          OnStageComplete = ValueSome (fun rpt _ _ -> lock gate (fun () -> completes.Add (rpt.Name))) })
                      .GetAwaiter()
                      .GetResult()

              Expect.equal
                  (List.ofSeq starts)
                  (List.ofSeq completes)
                  "Every OnStageComplete must have a matching prior OnStageStart in exact 1-to-1 correspondence"

              Expect.equal
                  (List.ofSeq starts)
                  [ "s-normal-ok"; "s-fail-if-skipped"; "s-dep-fail" ]
                  "Active/failed stages must pair start+complete while skipped stages fire neither"

              // Also verify pre-cancelled invocation fires 0 orphan callbacks
              starts.Clear ()
              completes.Clear ()
              use preCancelledCts = new CancellationTokenSource ()
              preCancelledCts.Cancel ()

              let cancelSummary =
                  (StageExecution.run
                      host
                      { StageExecution.defaultRequest [ normalOk ] with
                          CancellationToken = preCancelledCts.Token
                          OnStageStart = ValueSome (fun name _ _ -> lock gate (fun () -> starts.Add (name)))
                          OnStageComplete = ValueSome (fun rpt _ _ -> lock gate (fun () -> completes.Add (rpt.Name))) })
                      .GetAwaiter()
                      .GetResult()

              Expect.equal cancelSummary.Outcome Cancelled "Expected pre-cancelled summary Outcome = Cancelled"

              Expect.equal (List.ofSeq starts) (List.ofSeq completes) "Pre-cancelled run must keep start/complete 1-to-1"

              Expect.isEmpty (List.ofSeq completes) "Pre-cancelled unstarted stage must not fire OnStageComplete"
          }

          test
              "multiple dynamic timeout directives recognize earlier shorter timeout firing and retry itemFactory exception pairs OnStageStart/Complete" {
              // 1. Calling timeout twice in one attempt (shorter 80ms then longer 10s) recognizes 80ms timeout as TimedOut
              let multiTimeoutStage: PlainStage =
                  stage "multi-dyn-timeout" {
                      let! _ = Proc.ret ()
                      timeout (TimeSpan.FromMilliseconds 80.0)
                      timeout (TimeSpan.FromSeconds 10.0)
                      do! Proc.ofTask (fun ct -> task { do! Task.Delay (5_000, ct) })
                  }

              use host = new BuildHost ()
              let sTimeout = StageExecution.runSync host [] [ multiTimeoutStage ]
              Expect.equal sTimeout.Outcome Failed "Expected shorter dynamic timeout to fail stage"

              match sTimeout.Reports[0].Failures with
              | [ FailureKind.TimedOut (lbl, budget) ] ->
                  Expect.equal lbl "multi-dyn-timeout" "Expected stage name in TimedOut"
                  Expect.equal budget (TimeSpan.FromMilliseconds 80.0) "Expected fired shorter 80ms budget reported"
              | other -> failtest $"Expected single FailureKind.TimedOut(80ms), got {other}"

              // 2. Synchronous exception inside itemFactory () on retry (attempt >= 1) still pairs OnStageStart and OnStageComplete
              let starts = ResizeArray<string>()
              let completes = ResizeArray<string>()
              let mutable factoryCalls = 0

              let retryFactoryBoomStage: PlainStage =
                  stage "retry-factory-boom" {
                      retry 1

                      if
                          (factoryCalls <- factoryCalls + 1
                           factoryCalls > 1)
                      then
                          failwith "sync-factory-boom-on-retry"

                      do! Proc.fail "attempt-0-step-fail"
                  }

              let sRetry =
                  (StageExecution.run
                      host
                      { StageExecution.defaultRequest [ retryFactoryBoomStage ] with
                          OnStageStart = ValueSome (fun name _ _ -> starts.Add (name))
                          OnStageComplete = ValueSome (fun rpt _ _ -> completes.Add (rpt.Name)) })
                      .GetAwaiter()
                      .GetResult()

              Expect.equal sRetry.Outcome Failed "Expected retry-factory-boom to report Failed rather than escaping unhandled"
              Expect.equal (List.ofSeq starts) [ "retry-factory-boom" ] "Expected OnStageStart fired once"
              Expect.equal (List.ofSeq completes) [ "retry-factory-boom" ] "Expected OnStageComplete paired 1-to-1 when retry itemFactory throws"
          } ]

let tests =
    testList "stage" [ dslAndErgonomicsTests; dagAndParallelTests; reviewFocus3AndResilienceTests; fixRound1RegressionTests ]
