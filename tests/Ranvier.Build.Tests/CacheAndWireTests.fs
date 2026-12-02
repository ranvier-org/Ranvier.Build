module Ranvier.Build.Tests.CacheAndWireTests

open System
open System.Collections.Concurrent
open System.IO
open System.Threading
open Expecto
open FsCheck
open FsCheck.FSharp
open Ranvier.Build
open Ranvier.Build.Wire
open Ranvier.Wire
open Ranvier.Wire.Thoth.Json.Core

let private withTempDir (prefix: string) (action: string -> string -> unit) : unit =
    let baseDir = Path.Combine (Path.GetTempPath (), $"ranvier-build-{prefix}-{Guid.NewGuid ():N}")

    let rootDir = Path.Combine (baseDir, "repo")
    let cacheDir = Path.Combine (baseDir, "cache")
    Directory.CreateDirectory (rootDir) |> ignore

    try
        action rootDir cacheDir
    finally
        if Directory.Exists baseDir then
            try
                Directory.Delete (baseDir, true)
            with _ ->
                ()

let private writeLfFile (fullPath: string) (content: string) : unit =
    let dir = Path.GetDirectoryName (fullPath)

    if not (String.IsNullOrEmpty dir) then
        Directory.CreateDirectory (dir) |> ignore

    File.WriteAllText (fullPath, content.Replace ("\r\n", "\n"))

let private probeCmd (mode: string) (extraArgs: string list) : Cmd =
    let apphost = ChildProbePath.apphost ()

    if File.Exists apphost then
        Cmd.exec apphost (mode :: extraArgs)
    else
        Cmd.exec "dotnet" (ChildProbePath.resolve () :: mode :: extraArgs)

let private makeCacheHost (cacheDir: string) : BuildHost =
    new BuildHost (
        { BuildHostOptions.Default with
            EngineOptions = { Ranvier.Dag.EngineOptions.Default with Workers = 2 }
            CacheDir = Some cacheDir }
    )

type ArtifactPayload = { Config: string; Summary: string; Files: string list; Count: int }

let private artifactPayloadCodec: WireCodec<ArtifactPayload> =
    objectCodec {
        let! config = Codec.field "config" _.Config Codec.string
        and! summary = Codec.field "summary" _.Summary Codec.string
        and! files = Codec.field "files" _.Files (Codec.list Codec.string)
        and! count = Codec.field "count" _.Count Codec.int

        return { Config = config; Summary = summary; Files = files; Count = count }
    }
    |> WireCodec.ofCodec

let private stageDiskCacheTests =
    testList
        "stage-disk-cache"
        [ test
              "Stage.cacheByFiles hits across fresh BuildHost instances, invalidates on file or CLI Opt change, ignores excluded files, and refreshes under BypassDiskCache" {
              withTempDir "stage-cache" (fun rootDir cacheDir ->
                  let srcRootFile = Path.Combine (rootDir, "src", "Root.fs")
                  let srcNestedFile = Path.Combine (rootDir, "src", "Sub", "Nested.fs")
                  let excludedObjFile = Path.Combine (rootDir, "src", "obj", "Generated.fs")

                  writeLfFile srcRootFile "module Root\nlet x = 1\n"
                  writeLfFile srcNestedFile "module Nested\nlet y = 2\n"
                  writeLfFile excludedObjFile "module Generated\nlet z = 0\n"

                  let spec: FileStampSpec = { Root = rootDir; Include = [ "src/**/*.fs" ]; Exclude = [ "**/obj/**"; "**/bin/**" ] }

                  let mutable subprocessRuns = 0

                  let makeCompileStage () =
                      let cfgOpt = Opt.string "-c" |> Opt.def "Release"

                      stage "compile" {
                          let! cfg = cfgOpt

                          let! echoed =
                              proc {
                                  Interlocked.Increment (&subprocessRuns) |> ignore
                                  return! probeCmd "echo-args" [ cfg ] |> Proc.text
                              }

                          if not (echoed.Contains (cfg, StringComparison.Ordinal)) then
                              do! Proc.fail $"Unexpected probe output: {echoed}"
                      }
                      |> Stage.cacheByFiles "compile" spec

                  let firstStage = makeCompileStage ()
                  Expect.isTrue firstStage.HasDiskCache "Expected Stage.cacheByFiles to set HasDiskCache = true"

                  let parentStage = stage "ci" { firstStage }

                  Expect.isTrue parentStage.HasDiskCache "Expected composite parent Stage to propagate HasDiskCache = true"

                  let runOnce (args: string list) (bypass: bool) : StageRunSummary =
                      let stg = makeCompileStage ()
                      use host = makeCacheHost cacheDir

                      (StageExecution.run
                          host
                          { StageExecution.defaultRequest [ stg ] with Args = args; WorkDir = ValueSome rootDir; BypassDiskCache = bypass })
                          .GetAwaiter()
                          .GetResult()

                  // Run 1: cold cache -> executes subprocess once
                  let r1 = runOnce [ "-c"; "Release" ] false
                  Expect.equal r1.Outcome Succeeded "Expected cold run 1 to report Succeeded"
                  Expect.equal subprocessRuns 1 "Expected 1 subprocess execution on cold run 1"

                  // Run 2: fresh BuildHost against same CacheDir -> disk cache hit, 0 subprocesses
                  subprocessRuns <- 0
                  let r2 = runOnce [ "-c"; "Release" ] false
                  Expect.equal r2.Outcome (Cached DiskCache) "Expected run 2 on fresh BuildHost to hit DiskCache"

                  Expect.equal r2.Reports[0].Outcome (Cached DiskCache) "Expected stage ScopeReport to record Cached DiskCache"

                  Expect.equal subprocessRuns 0 "Expected 0 subprocess executions on disk cache hit"

                  // Run 3: editing excluded file under **/obj/** -> still hits disk cache
                  writeLfFile excludedObjFile "module Generated\nlet z = 999\n"
                  subprocessRuns <- 0
                  let r3 = runOnce [ "-c"; "Release" ] false
                  Expect.equal r3.Outcome (Cached DiskCache) "Expected excluded file edit not to invalidate stamp"
                  Expect.equal subprocessRuns 0 "Expected 0 subprocess executions when only excluded file changed"

                  // Run 4: editing matched .fs file -> invalidates stamp and re-executes
                  writeLfFile srcNestedFile "module Nested\nlet y = 42\n"
                  subprocessRuns <- 0
                  let r4 = runOnce [ "-c"; "Release" ] false
                  Expect.equal r4.Outcome Succeeded "Expected matched .fs edit to invalidate stamp and re-run"
                  Expect.equal subprocessRuns 1 "Expected 1 subprocess execution after matched .fs edit"

                  // Run 5: fresh BuildHost after Run 4 -> hits updated stamp
                  subprocessRuns <- 0
                  let r5 = runOnce [ "-c"; "Release" ] false
                  Expect.equal r5.Outcome (Cached DiskCache) "Expected run 5 to hit refreshed stamp"
                  Expect.equal subprocessRuns 0 "Expected 0 subprocess executions on run 5"

                  // Run 6: changing bound CLI Opt (-c Debug) -> invalidates stamp and re-executes
                  subprocessRuns <- 0
                  let r6 = runOnce [ "-c"; "Debug" ] false
                  Expect.equal r6.Outcome Succeeded "Expected bound CLI Opt change to invalidate stamp"
                  Expect.equal subprocessRuns 1 "Expected 1 subprocess execution when -c changed to Debug"

                  // Run 7: BypassDiskCache = true (--no-cache) -> forces re-execution and updates stored stamp
                  // Corrupt the stored Release entry by first running Debug (note same key "compile" holds Debug stamp now!),
                  // then verify Release misses -> writes Release stamp -> then BypassDiskCache on Release forces re-run and keeps Release warm!
                  let _ = runOnce [ "-c"; "Release" ] false
                  subprocessRuns <- 0
                  let r7 = runOnce [ "-c"; "Release" ] true
                  Expect.equal r7.Outcome Succeeded "Expected BypassDiskCache = true to force execution"
                  Expect.equal subprocessRuns 1 "Expected 1 subprocess execution under BypassDiskCache = true"

                  subprocessRuns <- 0
                  let r8 = runOnce [ "-c"; "Release" ] false

                  Expect.equal r8.Outcome (Cached DiskCache) "Expected run after BypassDiskCache = true to hit updated stamp"

                  Expect.equal subprocessRuns 0 "Expected 0 subprocess executions after stamp refresh")
          }

          test
              "PlainStage pipes directly into Stage.cacheByFiles, missing Root hashes as empty set without crashing, and failed runs never persist stamps" {
              withTempDir "stage-edge" (fun rootDir cacheDir ->
                  let missingRoot = Path.Combine (rootDir, "does-not-exist")

                  let spec: FileStampSpec = { Root = missingRoot; Include = [ "**/*.fs"; "?.txt" ]; Exclude = [] }

                  let mutable shouldFail = true
                  let mutable runs = 0

                  let stg =
                      stage "plain-cached" {
                          do! Proc.ofTask (fun _ -> task { Interlocked.Increment (&runs) |> ignore })

                          if shouldFail then
                              do! Proc.fail "compile error"
                      }
                      |> Stage.cacheByFiles "plain-cached" spec

                  use host1 = makeCacheHost cacheDir
                  let failSummary = StageExecution.runSync host1 [] [ stg ]
                  Expect.equal failSummary.Outcome Failed "Expected first run to fail"
                  Expect.equal runs 1 "Expected 1 execution on failed run"

                  // Second run with failure fixed must still execute (failed run must not write stamp)
                  shouldFail <- false
                  use host2 = makeCacheHost cacheDir
                  let okSummary = StageExecution.runSync host2 [] [ stg ]
                  Expect.equal okSummary.Outcome Succeeded "Expected second run to execute and succeed"
                  Expect.equal runs 2 "Expected failed run not to have cached a stamp"

                  // Third run on fresh host hits empty-set stamp for missing Root
                  use host3 = makeCacheHost cacheDir
                  let hitSummary = StageExecution.runSync host3 [] [ stg ]

                  Expect.equal hitSummary.Outcome (Cached DiskCache) "Expected third run to hit DiskCache on missing Root"

                  Expect.equal runs 2 "Expected zero extra runs on third run")
          }

          test "leading when' false directive takes precedence over Stage.cacheByFiles and reports Skipped instead of Cached" {
              withTempDir "stage-skip-vs-cache" (fun rootDir cacheDir ->
                  writeLfFile (Path.Combine (rootDir, "A.fs")) "module A\n"

                  let spec: FileStampSpec = { Root = rootDir; Include = [ "*.fs" ]; Exclude = [] }

                  let activeOpt = Opt.flag "--active"

                  let stg =
                      stage "conditional-cached" {
                          let! active = activeOpt
                          whenReason active "inactive"
                          do! Proc.ofTask (fun _ -> System.Threading.Tasks.Task.FromResult (()))
                      }
                      |> Stage.cacheByFiles "conditional-cached" spec

                  // Populate stamp when active
                  do
                      use host1 = makeCacheHost cacheDir
                      let s1 = StageExecution.runSync host1 [ "--active" ] [ stg ]
                      Expect.equal s1.Outcome Succeeded "Expected active run to succeed"

                  // Run without --active (active = false): must report Skipped, NOT Cached DiskCache
                  use host2 = makeCacheHost cacheDir
                  let s2 = StageExecution.runSync host2 [] [ stg ]

                  Expect.equal s2.Outcome (Skipped (ValueSome "inactive")) "Expected inactive stage to report Skipped rather than Cached")
          }

          test
              "upstream produceFirewall invalidates Stage.cacheByFiles on output change, preserves cache on early cutoff, and pairs OnStageBypassed cleanly" {
              withTempDir "stage-firewall-upstream" (fun rootDir cacheDir ->
                  writeLfFile (Path.Combine (rootDir, "src", "App.fs")) "module App\n"

                  let spec: FileStampSpec = { Root = rootDir; Include = [ "src/**/*.fs" ]; Exclude = [] }

                  let mutable currentVersion = "1.0.0"
                  let mutable stageRuns = 0

                  let versionRule = produceFirewall "git-version" Ranvier.Dag.Hasher.string { return currentVersion }

                  let packStage =
                      stage "pack" {
                          let! _ver = versionRule

                          do! Proc.ofTask (fun _ -> task { Interlocked.Increment (&stageRuns) |> ignore })
                      }
                      |> Stage.cacheByFiles "pack" spec

                  let plainFallback = stage "noop" { do! Proc.ofTask (fun _ -> System.Threading.Tasks.Task.FromResult (())) }

                  let branched = Stage.branch (Opt.flag "--skip-pack") plainFallback packStage

                  Expect.isTrue branched.HasDiskCache "Expected Stage.branch to propagate HasDiskCache from either branch"

                  // Run 1: version 1.0.0 -> executes packStage
                  do
                      use h1 = makeCacheHost cacheDir
                      let s1 = StageExecution.runSync h1 [] [ packStage ]
                      Expect.equal s1.Outcome Succeeded "Expected run 1 to execute"
                      Expect.equal stageRuns 1 "Expected 1 stage run"

                  // Run 2: fresh host, still version 1.0.0 -> hits DiskCache and routes exclusively to OnStageBypassed
                  stageRuns <- 0
                  let mutable starts = 0
                  let mutable completes = 0
                  let mutable bypassed = 0

                  do
                      use h2 = makeCacheHost cacheDir

                      let s2 =
                          (StageExecution.run
                              h2
                              { StageExecution.defaultRequest [ packStage ] with
                                  WorkDir = ValueSome rootDir
                                  OnStageStart = ValueSome (fun _ _ _ -> Interlocked.Increment (&starts) |> ignore)
                                  OnStageComplete = ValueSome (fun _ _ _ -> Interlocked.Increment (&completes) |> ignore)
                                  OnStageBypassed = ValueSome (fun _ _ _ -> Interlocked.Increment (&bypassed) |> ignore) })
                              .GetAwaiter()
                              .GetResult()

                      Expect.equal s2.Outcome (Cached DiskCache) "Expected DiskCache hit when firewall digest unchanged"

                      Expect.equal stageRuns 0 "Expected 0 stage runs on DiskCache hit"
                      Expect.equal starts 0 "Expected OnStageStart not to fire on DiskCache hit"
                      Expect.equal completes 0 "Expected OnStageComplete not to fire without OnStageStart"
                      Expect.equal bypassed 1 "Expected OnStageBypassed to fire once on DiskCache hit"

                  // Run 3: upstream produceFirewall output changes to 2.0.0 -> invalidates Stage.cacheByFiles
                  currentVersion <- "2.0.0"
                  stageRuns <- 0

                  do
                      use h3 = makeCacheHost cacheDir
                      let s3 = StageExecution.runSync h3 [] [ packStage ]

                      Expect.equal s3.Outcome Succeeded "Expected upstream firewall change to invalidate Stage disk stamp"

                      Expect.equal stageRuns 1 "Expected 1 stage execution on new firewall output")
          }

          test "parallel concurrent Stage.cacheByFiles writes succeed race-free, skip reparse loops safely, and self-heal corrupted .record files" {
              withTempDir "stage-parallel-and-reparse" (fun rootDir cacheDir ->
                  let srcDir = Path.Combine (rootDir, "src")
                  writeLfFile (Path.Combine (srcDir, "Mod.fs")) "module Mod\nlet a = 1\n"

                  // Create a self-referential directory reparse loop inside src/ (junction on Windows, symlink on Unix)
                  let loopPath = Path.Combine (srcDir, "loop")

                  if OperatingSystem.IsWindows () then
                      let psi =
                          System.Diagnostics.ProcessStartInfo (
                              "cmd.exe",
                              CreateNoWindow = true,
                              RedirectStandardOutput = true,
                              RedirectStandardError = true
                          )

                      for tok in [ "/c"; "mklink"; "/J"; loopPath; rootDir ] do
                          psi.ArgumentList.Add (tok)

                      use proc = System.Diagnostics.Process.Start (psi)

                      if not (isNull proc) then
                          proc.WaitForExit (5000) |> ignore
                  else
                      try
                          Directory.CreateSymbolicLink (loopPath, rootDir)
                          |> ignore
                      with _ ->
                          ()

                  let spec: FileStampSpec = { Root = rootDir; Include = [ "src/**/*.fs" ]; Exclude = [] }

                  let mutable runs = 0

                  let childStages =
                      [ for idx in 1..4 ->
                            stage $"worker-{idx}" { do! Proc.ofTask (fun _ -> task { Interlocked.Increment (&runs) |> ignore }) }
                            |> Stage.cacheByFiles $"worker-{idx}" spec ]

                  let parStage =
                      stage "parallel-cached" {
                          parallel' 4
                          childStages
                      }

                  // Cold parallel run writes 4 .record files concurrently while skipping src/loop cycle
                  do
                      use h1 = makeCacheHost cacheDir
                      let s1 = StageExecution.runSync h1 [] [ parStage ]
                      Expect.equal s1.Outcome Succeeded "Expected parallel cached stage run to succeed"
                      Expect.equal runs 4 "Expected all 4 workers to run once"

                  // Corrupt one .record file on disk and verify graceful self-healing
                  let recordFiles = Directory.GetFiles (cacheDir, "*.record")
                  Expect.equal recordFiles.Length 4 "Expected 4 persisted .record files in CacheDir"
                  File.WriteAllText (recordFiles[0], "corrupted-non-record-bytes")

                  runs <- 0

                  do
                      use h2 = makeCacheHost cacheDir
                      let s2 = StageExecution.runSync h2 [] [ parStage ]

                      Expect.equal s2.Outcome Succeeded "Expected corrupted .record to self-heal as a cache miss without throwing"

                      Expect.equal runs 1 "Expected only the 1 corrupted worker to recompute while the other 3 hit DiskCache"

                  // Subsequent fresh run hits DiskCache on all 4 workers
                  runs <- 0

                  do
                      use h3 = makeCacheHost cacheDir
                      let s3 = StageExecution.runSync h3 [] [ parStage ]
                      Expect.equal runs 0 "Expected all 4 workers to hit DiskCache after self-healing"

                      Expect.isTrue
                          (s3.Reports[0].Nested
                           |> List.forall (fun r -> r.Outcome = Cached DiskCache))
                          "Expected every nested worker report to record Cached DiskCache"

                  // Remove junction/symlink before recursive temp directory cleanup so Windows Delete doesn't traverse or complain
                  if Directory.Exists loopPath then
                      Directory.Delete (loopPath, false))
          } ]

let private produceDiskCacheTests =
    testList
        "produce-disk-cache"
        [ test
              "Produce.cacheByFiles persists typed payloads via WireCodec across fresh BuildHost instances and propagates HasDiskCache to consumer stages" {
              withTempDir "produce-cache" (fun rootDir cacheDir ->
                  let fileA = Path.Combine (rootDir, "src", "Alpha.fs")
                  let fileB = Path.Combine (rootDir, "src", "Beta.fsx")
                  writeLfFile fileA "module Alpha\nlet v = 10\n"
                  writeLfFile fileB "printfn \"script\"\n"

                  let spec: FileStampSpec = { Root = rootDir; Include = [ "src/*.fs" ]; Exclude = [] }

                  let mutable producerSubprocessRuns = 0
                  let observedPayloads = ConcurrentQueue<ArtifactPayload>()

                  let makePipeline () =
                      let cfgOpt = Opt.string "-c" |> Opt.def "Release"

                      let artifactRule: Produce<ArtifactPayload> =
                          produce "artifact-meta" {
                              let! cfg = cfgOpt

                              let! rawText =
                                  proc {
                                      Interlocked.Increment (&producerSubprocessRuns)
                                      |> ignore

                                      return! probeCmd "echo-args" [ cfg; "ok" ] |> Proc.text
                                  }

                              let content = File.ReadAllText(fileA).Trim()

                              return
                                  { Config = cfg
                                    Summary = $"{rawText.Replace ('\n', '|')}:{content}"
                                    Files = [ "src/Alpha.fs" ]
                                    Count = content.Length }
                          }
                          |> Produce.cacheByFiles "artifact-meta" artifactPayloadCodec spec

                      let consumerStage =
                          stage "consume-artifact" {
                              let! payload = artifactRule

                              do! Proc.ofTask (fun _ -> task { observedPayloads.Enqueue (payload) })
                          }

                      artifactRule, consumerStage

                  let rule0, stg0 = makePipeline ()
                  Expect.isTrue rule0.HasDiskCache "Expected Produce.cacheByFiles to set HasDiskCache = true"

                  Expect.isTrue stg0.HasDiskCache "Expected consumer Stage binding disk-cached Produce to propagate HasDiskCache = true"

                  let runPipeline (args: string list) (bypass: bool) : ArtifactPayload =
                      let _, consumer = makePipeline ()
                      use host = makeCacheHost cacheDir

                      let summary =
                          (StageExecution.run
                              host
                              { StageExecution.defaultRequest [ consumer ] with Args = args; WorkDir = ValueSome rootDir; BypassDiskCache = bypass })
                              .GetAwaiter()
                              .GetResult()

                      Expect.equal summary.Outcome Succeeded "Expected consumer stage to succeed"
                      let mutable item = Unchecked.defaultof<ArtifactPayload>
                      Expect.isTrue (observedPayloads.TryDequeue (&item)) "Expected payload enqueued"
                      item

                  // Cold run 1 on BuildHost 1: executes subprocess and persists typed payload
                  let p1 = runPipeline [ "-c"; "Release" ] false
                  Expect.equal producerSubprocessRuns 1 "Expected 1 producer subprocess execution on cold run"
                  Expect.equal p1.Config "Release" "Expected Config = Release"
                  Expect.equal p1.Files [ "src/Alpha.fs" ] "Expected Files round-tripped"

                  // Cold run 2 on fresh BuildHost 2: restores typed payload via WireCodec with 0 subprocess runs
                  producerSubprocessRuns <- 0
                  let p2 = runPipeline [ "-c"; "Release" ] false

                  Expect.equal producerSubprocessRuns 0 "Expected 0 producer subprocess executions on fresh BuildHost disk hit"

                  Expect.equal p2 p1 "Expected decoded ArtifactPayload on BuildHost 2 to equal BuildHost 1"

                  // Editing non-matching .fsx file (pattern is src/*.fs, single-segment *) does not invalidate
                  writeLfFile fileB "printfn \"updated\"\n"
                  producerSubprocessRuns <- 0
                  let p3 = runPipeline [ "-c"; "Release" ] false

                  Expect.equal producerSubprocessRuns 0 "Expected non-matching .fsx edit not to invalidate src/*.fs stamp"

                  Expect.equal p3 p1 "Expected cached payload preserved"

                  // Editing matching src/Alpha.fs invalidates stamp and persists new payload
                  writeLfFile fileA "module Alpha\nlet v = 9999\n"
                  producerSubprocessRuns <- 0
                  let p4 = runPipeline [ "-c"; "Release" ] false

                  Expect.equal producerSubprocessRuns 1 "Expected matching src/Alpha.fs edit to invalidate Produce disk stamp"

                  Expect.notEqual p4.Count p1.Count "Expected updated Count from new Alpha.fs content"

                  // Fresh BuildHost 5 reads updated payload
                  producerSubprocessRuns <- 0
                  let p5 = runPipeline [ "-c"; "Release" ] false

                  Expect.equal producerSubprocessRuns 0 "Expected fresh BuildHost 5 to hit updated Produce disk stamp"

                  Expect.equal p5 p4 "Expected restored updated ArtifactPayload"

                  // BypassDiskCache = true forces Produce re-execution
                  producerSubprocessRuns <- 0
                  let p6 = runPipeline [ "-c"; "Release" ] true

                  Expect.equal producerSubprocessRuns 1 "Expected BypassDiskCache = true to force Produce re-execution"

                  Expect.equal p6 p4 "Expected recomputed payload to match")
          }

          test "Cache inspection reports Uncached, ComputeRequired, WarmDisk, and WarmMemory without running producers" {
              withTempDir "cache-inspect" (fun rootDir cacheDir ->
                  writeLfFile (Path.Combine (rootDir, "lib.fs")) "module Lib\n"

                  let spec: FileStampSpec = { Root = rootDir; Include = [ "*.fs" ]; Exclude = [] }

                  let mutable runs = 0

                  let prod =
                      produce "lib-meta" {
                          Interlocked.Increment (&runs) |> ignore
                          return "meta-v1"
                      }
                      |> Produce.cacheByFiles "lib-meta" (WireCodec.ofCodec Codec.string) spec

                  let uncachedStg =
                      stage "uncached" {
                          let! _ = prod
                          do! Proc.ofTask (fun _ -> System.Threading.Tasks.Task.FromResult (()))
                      }

                  let cachedStg =
                      stage "cached" {
                          let! _ = prod
                          do! Proc.ofTask (fun _ -> System.Threading.Tasks.Task.FromResult (()))
                      }
                      |> Stage.cacheByFiles "cached" spec

                  // Before any run: cold BuildHost reports Uncached for uncachedStg, ComputeRequired for prod and cachedStg
                  do
                      use coldHost = makeCacheHost cacheDir

                      let prodState = Cache.inspectProducer coldHost rootDir false [] (prod :> IProduceInfo)

                      let uncachedState = Cache.inspectStage coldHost rootDir false [] uncachedStg
                      let cachedState = Cache.inspectStage coldHost rootDir false [] cachedStg

                      Expect.equal prodState CacheState.ComputeRequired "Expected cold producer to be ComputeRequired"

                      Expect.equal uncachedState CacheState.Uncached "Expected uncached stage to be Uncached"

                      Expect.equal cachedState CacheState.ComputeRequired "Expected cold cached stage to be ComputeRequired"

                      Expect.equal runs 0 "Expected inspection to run 0 producer bodies"

                      // Execute once on coldHost -> warms memory AND writes disk stamps
                      let s1 =
                          (StageExecution.run coldHost { StageExecution.defaultRequest [ cachedStg ] with WorkDir = ValueSome rootDir })
                              .GetAwaiter()
                              .GetResult()

                      Expect.equal s1.Outcome Succeeded "Expected execution to succeed"
                      Expect.equal runs 1 "Expected 1 producer run during execution"

                      // On the SAME warm BuildHost, producer reports WarmMemory
                      let warmMemState = Cache.inspectProducer coldHost rootDir false [] (prod :> IProduceInfo)

                      Expect.equal warmMemState CacheState.WarmMemory "Expected producer on warm BuildHost to report WarmMemory"

                      Expect.equal runs 1 "Expected WarmMemory inspection not to re-run producer"

                  // On a brand-new BuildHost pointed at the same CacheDir, both prod and cachedStg report WarmDisk with 0 runs!
                  runs <- 0
                  use freshHost = makeCacheHost cacheDir

                  let diskProdState = Cache.inspectProducer freshHost rootDir false [] (prod :> IProduceInfo)

                  let diskStageState = Cache.inspectStage freshHost rootDir false [] cachedStg

                  Expect.equal diskProdState CacheState.WarmDisk "Expected producer on fresh BuildHost with valid disk stamp to report WarmDisk"

                  Expect.equal diskStageState CacheState.WarmDisk "Expected stage on fresh BuildHost with valid disk stamp to report WarmDisk"

                  Expect.equal runs 0 "Expected WarmDisk inspection to execute 0 producer bodies")
          } ]

let private cleanStringGen: Gen<string> =
    Gen.elements [ "alpha"; "beta"; "build"; "src/File.fs"; "line 1\nline 2\nline 3"; ""; " Release "; "日本語-λ" ]

let private optCleanStringGen: Gen<string option> = Gen.oneof [ Gen.constant None; cleanStringGen |> Gen.map Some ]

let rec private inputValueKindGen (depth: int) : Gen<InputValueKind> =
    let leaf =
        Gen.oneof
            [ Gen.constant InputValueKind.Boolean
              Gen.constant InputValueKind.String
              Gen.constant InputValueKind.Integer
              Gen.constant InputValueKind.Number
              Gen.constant InputValueKind.File
              Gen.constant InputValueKind.Directory
              Gen.nonEmptyListOf (Gen.elements [ "all"; "dotnet"; "aot" ])
              |> Gen.map (fun xs -> InputValueKind.Choice (List.toArray (List.distinct xs)))
              Gen.elements [ "semver"; "rid" ]
              |> Gen.map InputValueKind.Custom ]

    if depth <= 0 then
        leaf
    else
        Gen.oneof
            [ leaf
              inputValueKindGen (depth - 1)
              |> Gen.map InputValueKind.ValueList ]

let private optionSchemaGen: Gen<OptionSchema> =
    gen {
        let! name = Gen.elements [ "--config"; "--quick"; "--token"; "--project" ]
        let! aliases = Gen.listOfLength 1 (Gen.elements [ "-c"; "-q" ])
        let! desc = optCleanStringGen
        let! kind = inputValueKindGen 1
        let! req = Gen.elements [ false; true ]
        let! recFlag = Gen.elements [ false; true ]
        let! hid = Gen.elements [ false; true ]
        let! sens = Gen.elements [ false; true ]
        let! defVal = optCleanStringGen
        let! choices = Gen.listOfLength 2 (Gen.elements [ "Debug"; "Release" ])

        return
            { Name = name
              Aliases = aliases
              Description = desc
              ValueKind = kind
              Required = req
              Recursive = recFlag
              Hidden = hid
              Sensitive = sens
              DefaultValue = defVal
              Choices = choices }
    }

let private argumentSchemaGen: Gen<ArgumentSchema> =
    gen {
        let! name = Gen.elements [ "target"; "project"; "files" ]
        let! desc = optCleanStringGen
        let! kind = inputValueKindGen 1
        let! req = Gen.elements [ false; true ]
        let! mult = Gen.elements [ false; true ]
        let! hid = Gen.elements [ false; true ]
        let! sens = Gen.elements [ false; true ]
        let! defVal = optCleanStringGen
        let! choices = Gen.listOfLength 2 (Gen.elements [ "pack"; "publish" ])

        return
            { Name = name
              Description = desc
              ValueKind = kind
              Required = req
              Multiple = mult
              Hidden = hid
              Sensitive = sens
              DefaultValue = defVal
              Choices = choices }
    }

let private commandKindGen: Gen<CommandKind> = Gen.elements [ CommandKind.Group; CommandKind.Action; CommandKind.Stages ]

let rec private commandSchemaGen (depth: int) : Gen<CommandSchema> =
    gen {
        let! name = Gen.elements [ "ranvier-build"; "ci"; "dev"; "local" ]
        let! desc = optCleanStringGen
        let! aliases = Gen.listOfLength 1 (Gen.elements [ "b"; "t" ])
        let! kind = commandKindGen
        let! opts = Gen.resize 2 (Gen.listOf optionSchemaGen)
        let! args = Gen.resize 2 (Gen.listOf argumentSchemaGen)
        let! stgs = Gen.resize 2 (Gen.listOf (Gen.elements [ "restore"; "build"; "test" ]))
        let! hasCache = Gen.elements [ false; true ]

        let! subs =
            if depth <= 0 then
                Gen.constant []
            else
                Gen.resize 2 (Gen.listOf (commandSchemaGen (depth - 1)))

        return
            { Name = name
              Description = desc
              Aliases = aliases
              Kind = kind
              Options = opts
              Arguments = args
              Stages = stgs
              HasDiskCache = hasCache
              Subcommands = subs }
    }

let private schemaDocGen: Gen<SchemaDoc> = commandSchemaGen 1 |> Gen.map SchemaDoc.create

let private cacheStateGen: Gen<CacheState> =
    Gen.elements [ CacheState.Uncached; CacheState.WarmMemory; CacheState.WarmDisk; CacheState.ComputeRequired ]

let rec private stageExplainGen (depth: int) : Gen<StageExplainDoc> =
    gen {
        let! name = Gen.elements [ "restore"; "compile"; "test"; "pack" ]
        let! desc = optCleanStringGen
        let! cs = cacheStateGen
        let! skip = optCleanStringGen

        let! deps = Gen.resize 2 (Gen.listOf (Gen.elements [ "git-version"; "tool-manifest" ]))

        let! unexp = Gen.resize 1 (Gen.listOf (Gen.elements [ "git-version" ]))
        let! cmds = Gen.resize 2 (Gen.listOf cleanStringGen)
        let! trunc = Gen.elements [ false; true ]
        let! par = Gen.oneof [ Gen.constant None; Gen.choose (0, 8) |> Gen.map Some ]
        let! cof = Gen.elements [ false; true ]

        let! nested =
            if depth <= 0 then
                Gen.constant []
            else
                Gen.resize 2 (Gen.listOf (stageExplainGen (depth - 1)))

        return
            { Name = name
              Description = desc
              CacheState = cs
              SkippedReason = skip
              DependsOnProducers = deps
              UnexpandedProducers = unexp
              Commands = cmds
              CommandsTruncated = trunc
              Parallelism = par
              ContinueOnFailure = cof
              Nested = nested }
    }

let private explainDocGen: Gen<ExplainDoc> =
    gen {
        let! name = Gen.elements [ "ci"; "greet"; "dev" ]
        let! desc = optCleanStringGen
        let! kind = commandKindGen
        let! subs = Gen.resize 2 (Gen.listOf (Gen.elements [ "setup"; "local" ]))

        let! inputs =
            Gen.resize
                2
                (Gen.listOf (
                    gen {
                        let! inName = Gen.elements [ "--config"; "--api-key"; "target" ]
                        let! isArg = Gen.elements [ false; true ]
                        let! isSens = Gen.elements [ false; true ]
                        let! v = optCleanStringGen

                        return { Name = inName; IsArgument = isArg; IsSensitive = isSens; Value = v }
                    }
                ))

        let! prods =
            Gen.resize
                2
                (Gen.listOf (
                    gen {
                        let! pName = Gen.elements [ "version"; "artifacts" ]
                        let! reqs = Gen.resize 1 (Gen.listOf (Gen.elements [ "git-sha" ]))
                        let! fw = Gen.elements [ false; true ]
                        let! dc = Gen.elements [ false; true ]
                        let! cs = cacheStateGen

                        return { Name = pName; Requires = reqs; IsFirewall = fw; HasDiskCache = dc; CacheState = cs }
                    }
                ))

        let! stages = Gen.resize 2 (Gen.listOf (stageExplainGen 1))

        return
            { FormatVersion = ExplainDoc.CurrentFormatVersion
              CommandName = name
              Description = desc
              CommandKind = kind
              Subcommands = subs
              Inputs = inputs
              Producers = prods
              Stages = stages }
    }

let private stageOutcomeGen: Gen<StageOutcome> =
    Gen.oneof
        [ Gen.constant Succeeded
          Gen.constant (Cached MemoryCache)
          Gen.constant (Cached DiskCache)
          Gen.constant (Skipped ValueNone)
          cleanStringGen
          |> Gen.map (fun s -> Skipped (ValueSome s))
          Gen.constant Failed
          Gen.constant Cancelled ]

let private failureDetailGen: Gen<FailureDetail> =
    Gen.oneof
        [ gen {
              let! cmdStr = cleanStringGen
              let! code = Gen.choose (1, 255)

              let! cap =
                  Gen.oneof
                      [ Gen.constant None
                        gen {
                            let! outStr = cleanStringGen
                            let! errStr = cleanStringGen

                            return Some { ExitCode = code; Stdout = outStr; Stderr = errStr }
                        } ]

              return FailureDetail.ExitCode (cmdStr, code, cap)
          }
          gen {
              let! cmdStr = cleanStringGen
              let! msg = cleanStringGen
              return FailureDetail.StartFailed (cmdStr, msg)
          }
          gen {
              let! lbl = cleanStringGen
              let! ms = Gen.choose (1, 60_000) |> Gen.map float
              return FailureDetail.TimedOut (lbl, ms)
          }
          gen {
              let! cmdStr = cleanStringGen
              let! msg = cleanStringGen
              let! raw = cleanStringGen
              return FailureDetail.DecodeError (cmdStr, msg, raw)
          }
          cleanStringGen |> Gen.map FailureDetail.Reported
          cleanStringGen |> Gen.map FailureDetail.Exception ]

let private failureDocGen: Gen<FailureDoc> =
    gen {
        let! stg = Gen.elements [ "compile"; "test"; "publish" ]
        let! prop = Gen.elements [ false; true ]
        let! det = failureDetailGen

        return { Stage = stg; Propagates = prop; Detail = det }
    }

let rec private stageReportGen (depth: int) : Gen<StageReportDoc> =
    gen {
        let! name = Gen.elements [ "restore"; "compile"; "test" ]
        let! outcome = stageOutcomeGen
        let! prop = Gen.elements [ false; true ]
        let! ms = Gen.choose (0, 120_000) |> Gen.map float
        let! fails = Gen.resize 2 (Gen.listOf failureDocGen)

        let! nested =
            if depth <= 0 then
                Gen.constant []
            else
                Gen.resize 2 (Gen.listOf (stageReportGen (depth - 1)))

        return { Name = name; Outcome = outcome; Propagates = prop; ElapsedMs = ms; Failures = fails; Nested = nested }
    }

let private runReportDocGen: Gen<RunReportDoc> =
    gen {
        let! exitCode = Gen.elements [ 0; 1; 2; 130 ]
        let! outcome = stageOutcomeGen
        let! ms = Gen.choose (0, 300_000) |> Gen.map float
        let! stages = Gen.resize 2 (Gen.listOf (stageReportGen 1))
        let! fails = Gen.resize 2 (Gen.listOf failureDocGen)

        return
            { FormatVersion = RunReportDoc.CurrentFormatVersion
              ExitCode = exitCode
              Outcome = outcome
              ElapsedMs = ms
              Stages = stages
              Failures = fails }
    }

let private wireCodecTests =
    testList
        "wire-codecs"
        [ testProperty "SchemaDoc.codec round-trips arbitrary SchemaDoc values losslessly"
          <| Prop.forAll (Arb.fromGen schemaDocGen) (fun doc ->
              let json = SchemaDoc.codec.Encode doc
              let decoded = SchemaDoc.codec.Decode json
              decoded = Ok doc && doc.FormatVersion = 1)

          testProperty "ExplainDoc.codec round-trips arbitrary ExplainDoc values across all CommandKind and CacheState cases"
          <| Prop.forAll (Arb.fromGen explainDocGen) (fun doc ->
              let json = ExplainDoc.codec.Encode doc
              let decoded = ExplainDoc.codec.Decode json
              decoded = Ok doc && doc.FormatVersion = 1)

          testProperty "RunReportDoc.codec round-trips arbitrary RunReportDoc values including compact and indented JSON"
          <| Prop.forAll (Arb.fromGen runReportDocGen) (fun doc ->
              let compact = RunReportDoc.codec.Encode doc
              let indented = WireJson.encodeIndented RunReportDoc.codec doc
              let fromCompact = RunReportDoc.codec.Decode compact
              let fromIndented = RunReportDoc.codec.Decode indented

              fromCompact = Ok doc
              && fromIndented = Ok doc
              && not (indented.Contains ('\r'))
              && doc.FormatVersion = 1)

          test "RunReportDoc preserves full multi-line failure captures and masks sensitive Opt and Cmd.secret values everywhere" {
              let secretApiKey = "nsec_live_987654321_super_secret"

              let keyOpt =
                  Opt.string "--api-key"
                  |> Opt.def secretApiKey
                  |> Opt.sensitive

              // Verify OptionSchema masks sensitive default
              let optSchema = OptionSchema.ofRegisteredSymbol keyOpt.Symbol
              Expect.isSome optSchema "Expected OptionSchema for keyOpt"
              Expect.isTrue optSchema.Value.Sensitive "Expected Sensitive = true in OptionSchema"

              Expect.equal optSchema.Value.DefaultValue (Some "***") "Expected sensitive default masked as *** in OptionSchema"

              let multiLineOut = $"line 1: starting push\nline 2: token={secretApiKey}\nline 3: trailing context"

              let multiLineErr = $"error line A\nerror line B: auth failed for {secretApiKey}\nerror line C: stack frame"

              let failingStage =
                  stage "publish" {
                      let! apiKey = keyOpt

                      let! _ =
                          probeCmd "streams" [ multiLineOut; multiLineErr; "5" ]
                          |> Cmd.secretOpt "--key" (Some apiKey)
                          |> Proc.text

                      return ()
                  }

              use host = new BuildHost ()
              let summary = StageExecution.runSync host [] [ failingStage ]
              Expect.equal summary.Outcome Failed "Expected publish stage to fail with exit code 5"

              let reportDoc = RunReportDoc.fromExecution 1 summary.Outcome summary.Elapsed summary.Reports summary.Redactor

              Expect.equal reportDoc.FormatVersion 1 "Expected FormatVersion = 1"
              Expect.equal reportDoc.ExitCode 1 "Expected ExitCode = 1"
              Expect.equal reportDoc.Failures.Length 1 "Expected 1 flattened FailureDoc"

              let compactJson = RunReportDoc.codec.Encode reportDoc
              let indentedJson = WireJson.encodeIndented RunReportDoc.codec reportDoc

              Expect.isFalse
                  (compactJson.Contains (secretApiKey, StringComparison.Ordinal))
                  "Expected raw secret to be absent from compact RunReportDoc JSON"

              Expect.isFalse
                  (indentedJson.Contains (secretApiKey, StringComparison.Ordinal))
                  "Expected raw secret to be absent from indented RunReportDoc JSON"

              match RunReportDoc.codec.Decode indentedJson with
              | Error err -> failtest $"Expected RunReportDoc.codec.Decode to succeed, got {err}"
              | Ok roundTripped ->
                  Expect.equal roundTripped reportDoc "Expected decoded RunReportDoc to equal original"

                  match roundTripped.Failures[0].Detail with
                  | FailureDetail.ExitCode (maskedCmd, exitCode, Some capture) ->
                      Expect.equal exitCode 5 "Expected exitCode = 5"
                      Expect.stringContains maskedCmd "***" "Expected masked secret in command string"
                      Expect.stringContains capture.Stdout "line 1: starting push" "Expected line 1 preserved"
                      Expect.stringContains capture.Stdout "line 2: token=***" "Expected line 2 preserved and masked"

                      Expect.stringContains capture.Stdout "line 3: trailing context" "Expected line 3 preserved (no first-line truncation)"

                      Expect.stringContains capture.Stderr "error line A" "Expected stderr line A preserved"

                      Expect.stringContains capture.Stderr "error line B: auth failed for ***" "Expected stderr line B preserved and masked"

                      Expect.stringContains capture.Stderr "error line C: stack frame" "Expected stderr line C preserved"
                  | other -> failtest $"Expected FailureDetail.ExitCode with Some capture, got {other}"
          }

          test "Wire decoders reject unsupported formatVersion <> 1 and reject unknown or extra keys on tagged variants" {
              let validSchema =
                  SchemaDoc.create
                      { Name = "tool"
                        Description = None
                        Aliases = []
                        Kind = CommandKind.Action
                        Options = []
                        Arguments = []
                        Stages = []
                        HasDiskCache = false
                        Subcommands = [] }

              let badSchemaJson = (SchemaDoc.codec.Encode validSchema).Replace("\"formatVersion\":1", "\"formatVersion\":2")
              Expect.isError (SchemaDoc.codec.Decode badSchemaJson) "SchemaDoc must reject formatVersion <> 1"

              let validExplain = ExplainDoc.create "tool" None CommandKind.Action [] [] [] []

              Expect.equal validExplain.FormatVersion 1 "Expected ExplainDoc.create to set FormatVersion = 1"

              let badExplainJson = (ExplainDoc.codec.Encode validExplain).Replace("\"formatVersion\":1", "\"formatVersion\":0")
              Expect.isError (ExplainDoc.codec.Decode badExplainJson) "ExplainDoc must reject formatVersion <> 1"

              let badReportJson =
                  """{"formatVersion":99,"exitCode":0,"outcome":{"succeeded":null},"elapsedMs":1.0,"stages":[],"failures":[]}"""

              Expect.isError (RunReportDoc.codec.Decode badReportJson) "RunReportDoc must reject formatVersion <> 1"

              let extraVariantKeysJson =
                  """{"formatVersion":1,"exitCode":0,"outcome":{"succeeded":null,"extraKey":123},"elapsedMs":1.0,"stages":[],"failures":[]}"""

              match RunReportDoc.codec.Decode extraVariantKeysJson with
              | Ok _ -> failtest "onTagVariantDecoder must reject objects with extra unknown keys alongside a valid tag"
              | Error err -> Expect.stringContains (string err) "extraKey" "Expected error message to list actual keys including extraKey"

              let unknownSingleKeyJson =
                  """{"formatVersion":1,"exitCode":0,"outcome":{"mysteryTag":null},"elapsedMs":1.0,"stages":[],"failures":[]}"""

              match RunReportDoc.codec.Decode unknownSingleKeyJson with
              | Ok _ -> failtest "onTagVariantDecoder must reject unrecognized single variant tag"
              | Error err -> Expect.stringContains (string err) "mysteryTag" "Expected error message to name the unrecognized key mysteryTag"
          } ]

let private fixRound1RegressionsTests =
    testList
        "fix-round-1-regressions"
        [ test "disk-cache writes do not retain unbounded flushHooks closures on a long-lived BuildHost" {
              withTempDir "flush-hooks-leak" (fun rootDir cacheDir ->
                  let srcFile = Path.Combine (rootDir, "Mod.fs")
                  writeLfFile srcFile "module Mod\nlet v = 1\n"

                  let spec: FileStampSpec = { Root = rootDir; Include = [ "*.fs" ]; Exclude = [] }

                  let iterOpt = Opt.int "--iter" |> Opt.def 1

                  let cachedProd =
                      produce "iter-prod" {
                          let! i = iterOpt
                          return $"val-{i}"
                      }
                      |> Produce.cacheByFiles "iter-prod" (WireCodec.ofCodec Codec.string) spec

                  let cachedStg =
                      stage "iter-stage" {
                          let! _ = cachedProd
                          do! Proc.ofTask (fun _ -> System.Threading.Tasks.Task.FromResult (()))
                      }
                      |> Stage.cacheByFiles "iter-stage" spec

                  use host = makeCacheHost cacheDir

                  for i in 1..3 do
                      let s =
                          (StageExecution.run
                              host
                              { StageExecution.defaultRequest [ cachedStg ] with Args = [ "--iter"; string i ]; WorkDir = ValueSome rootDir })
                              .GetAwaiter()
                              .GetResult()

                      Expect.equal s.Outcome Succeeded $"Expected run {i} to succeed"

                  let flushHooksField =
                      typeof<BuildHost>
                          .GetField(
                              "flushHooks",
                              System.Reflection.BindingFlags.Instance
                              ||| System.Reflection.BindingFlags.NonPublic
                          )

                  Expect.isNotNull flushHooksField "Expected flushHooks field on BuildHost"

                  let rawCollection = flushHooksField.GetValue (host) :?> System.Collections.ICollection

                  Expect.equal rawCollection.Count 0 "Completed disk-cache writes must not accumulate in BuildHost.flushHooks")
          }

          test
              "DepBoundPlan stage with post-let! workdir and post-let! whenEnv resolves relative FileStampSpec.Root consistently and honours skip directives" {
              withTempDir "dep-post-let-workdir" (fun rootDir cacheDir ->
                  let subCodeFile = Path.Combine (rootDir, "sub", "src", "Code.fs")
                  writeLfFile subCodeFile "module Code\nlet x = 10\n"

                  // Relative Root = "src": only exists under <rootDir>/sub/src, NOT <rootDir>/src
                  let relativeSpec: FileStampSpec = { Root = "src"; Include = [ "**/*.fs" ]; Exclude = [] }

                  let verProd = produceFirewall "ver" Ranvier.Dag.Hasher.string { return "1.0.0" }

                  let mutable stageRuns = 0

                  let depStage =
                      stage "dep-sub-compile" {
                          let! _ver = verProd
                          workdir "sub"
                          whenEnv "ENABLE_DEP_SUB"

                          do! Proc.ofTask (fun _ -> task { Interlocked.Increment (&stageRuns) |> ignore })
                      }
                      |> Stage.cacheByFiles "dep-sub-compile" relativeSpec

                  let activeEnv = readOnlyDict [ "ENABLE_DEP_SUB", "1" ]

                  let inactiveEnv = readOnlyDict ([]: (string * string) list)

                  // Run 1 (active): executes and writes stamp resolved against <rootDir>/sub/src
                  do
                      use h1 = makeCacheHost cacheDir

                      let s1 =
                          (StageExecution.run
                              h1
                              { StageExecution.defaultRequest [ depStage ] with WorkDir = ValueSome rootDir; BaseEnv = ValueSome activeEnv })
                              .GetAwaiter()
                              .GetResult()

                      Expect.equal s1.Outcome Succeeded "Expected cold run 1 to succeed"
                      Expect.equal stageRuns 1 "Expected 1 stage run on cold run 1"

                  // Run 2 (active, fresh BuildHost): must resolve <rootDir>/sub/src on check too -> Cached DiskCache!
                  stageRuns <- 0

                  do
                      use h2 = makeCacheHost cacheDir

                      let s2 =
                          (StageExecution.run
                              h2
                              { StageExecution.defaultRequest [ depStage ] with WorkDir = ValueSome rootDir; BaseEnv = ValueSome activeEnv })
                              .GetAwaiter()
                              .GetResult()

                      Expect.equal s2.Outcome (Cached DiskCache) "Expected post-let! workdir relative Root to hit DiskCache on fresh BuildHost"

                      Expect.equal stageRuns 0 "Expected 0 stage runs on DiskCache hit"

                  // Run 3 (inactive env, fresh BuildHost): post-let! whenEnv must skip rather than returning Cached DiskCache!
                  stageRuns <- 0

                  do
                      use h3 = makeCacheHost cacheDir

                      let s3 =
                          (StageExecution.run
                              h3
                              { StageExecution.defaultRequest [ depStage ] with WorkDir = ValueSome rootDir; BaseEnv = ValueSome inactiveEnv })
                              .GetAwaiter()
                              .GetResult()

                      let isSkipped =
                          match s3.Outcome with
                          | Skipped _ -> true
                          | _ -> false

                      Expect.isTrue isSkipped $"Expected post-let! whenEnv false to report Skipped, got {s3.Outcome}"
                      Expect.equal stageRuns 0 "Expected 0 stage runs when skipped"

                  // Run 4 (edit <rootDir>/sub/src/Code.fs, active): must detect edit in sub/src and re-run
                  writeLfFile subCodeFile "module Code\nlet x = 99\n"
                  stageRuns <- 0

                  do
                      use h4 = makeCacheHost cacheDir

                      let s4 =
                          (StageExecution.run
                              h4
                              { StageExecution.defaultRequest [ depStage ] with WorkDir = ValueSome rootDir; BaseEnv = ValueSome activeEnv })
                              .GetAwaiter()
                              .GetResult()

                      Expect.equal s4.Outcome Succeeded "Expected edit in <rootDir>/sub/src/Code.fs to invalidate stamp"

                      Expect.equal stageRuns 1 "Expected 1 stage run after sub/src edit")
          }

          test "Cache.inspectStage applies leading workdir directives before and after let! when resolving relative FileStampSpec.Root" {
              withTempDir "inspect-workdir" (fun rootDir cacheDir ->
                  let pkgSrcFile = Path.Combine (rootDir, "packages", "core", "src", "Lib.fs")
                  writeLfFile pkgSrcFile "module Lib\nlet k = 1\n"

                  let relativeSpec: FileStampSpec = { Root = "src"; Include = [ "*.fs" ]; Exclude = [] }

                  let pkgOpt = Opt.string "--pkg" |> Opt.def "packages/core"

                  let inputStage =
                      stage "pkg-input" {
                          let! pkgDir = pkgOpt
                          workdir pkgDir
                          do! Proc.ofTask (fun _ -> System.Threading.Tasks.Task.FromResult (()))
                      }
                      |> Stage.cacheByFiles "pkg-input" relativeSpec

                  // Relative Root = "packages": exists at <rootDir>/packages, NOT <rootDir>/packages/core/packages
                  let metaSpec: FileStampSpec = { Root = "packages"; Include = [ "**/*.fs" ]; Exclude = [] }

                  let metaProd =
                      produce "pkg-meta" { return "packages/core" }
                      |> Produce.cacheByFiles "pkg-meta" (WireCodec.ofCodec Codec.string) metaSpec

                  let depStage =
                      stage "pkg-dep" {
                          let! pkgDir = metaProd
                          workdir pkgDir
                          do! Proc.ofTask (fun _ -> System.Threading.Tasks.Task.FromResult (()))
                      }
                      |> Stage.cacheByFiles "pkg-dep" relativeSpec

                  do
                      use coldHost = makeCacheHost cacheDir

                      Expect.equal
                          (Cache.inspectStage coldHost rootDir false [] inputStage)
                          CacheState.ComputeRequired
                          "Cold inputStage should require compute"

                      Expect.equal
                          (Cache.inspectStage coldHost rootDir false [] depStage)
                          CacheState.ComputeRequired
                          "Cold depStage should require compute"

                      let runSummary =
                          (StageExecution.run coldHost { StageExecution.defaultRequest [ inputStage; depStage ] with WorkDir = ValueSome rootDir })
                              .GetAwaiter()
                              .GetResult()

                      Expect.equal runSummary.Outcome Succeeded "Expected initial run of both stages to succeed"

                  // Fresh BuildHost: Cache.inspectStage must apply workdir "packages/core" and report WarmDisk for BOTH
                  do
                      use freshHost = makeCacheHost cacheDir

                      Expect.equal
                          (Cache.inspectStage freshHost rootDir false [] inputStage)
                          CacheState.WarmDisk
                          "Expected WarmDisk on fresh BuildHost for inputStage with post-let! workdir"

                      Expect.equal
                          (Cache.inspectStage freshHost rootDir false [] depStage)
                          CacheState.WarmDisk
                          "Expected WarmDisk on fresh BuildHost for depStage with post-let! workdir"

                  // Edit <rootDir>/packages/core/src/Lib.fs -> both must drop to ComputeRequired
                  writeLfFile pkgSrcFile "module Lib\nlet k = 2\n"

                  do
                      use freshHost2 = makeCacheHost cacheDir

                      Expect.equal
                          (Cache.inspectStage freshHost2 rootDir false [] inputStage)
                          CacheState.ComputeRequired
                          "Expected ComputeRequired after editing packages/core/src/Lib.fs"

                      Expect.equal
                          (Cache.inspectStage freshHost2 rootDir false [] depStage)
                          CacheState.ComputeRequired
                          "Expected ComputeRequired on depStage after editing packages/core/src/Lib.fs")
          }

          test
              "Stage.branch with outer or inner Stage.cacheByFiles never demands untaken branch producers and reports selected branch CacheState in Cache.inspectStage" {
              withTempDir "branch-cache" (fun rootDir cacheDir ->
                  writeLfFile (Path.Combine (rootDir, "App.fs")) "module App\n"

                  let spec: FileStampSpec = { Root = rootDir; Include = [ "*.fs" ]; Exclude = [] }

                  // Part A: Stage.branch ... |> Stage.cacheByFiles (outer cache)
                  let fastFlag = Opt.flag "--fast"
                  let untakenOpt = Opt.string "--untaken" |> Opt.def "u1"
                  let mutable untakenProducerRuns = 0
                  let mutable fastRuns = 0

                  let untakenBombProducer =
                      produceFirewall "untaken-bomb" Ranvier.Dag.Hasher.string {
                          Interlocked.Increment (&untakenProducerRuns)
                          |> ignore

                          return! Proc.fail "untaken branch producer must never be demanded"
                      }

                  let fastBranch = stage "fast-branch" { do! Proc.ofTask (fun _ -> task { Interlocked.Increment (&fastRuns) |> ignore }) }

                  let slowBranch =
                      stage "slow-branch" {
                          let! _ = untakenBombProducer
                          and! _ = untakenOpt
                          do! Proc.ofTask (fun _ -> System.Threading.Tasks.Task.FromResult (()))
                      }

                  let outerCachedBranch =
                      Stage.branch fastFlag fastBranch slowBranch
                      |> Stage.cacheByFiles "outer-branch" spec

                  do
                      use h1 = makeCacheHost cacheDir

                      let s1 =
                          (StageExecution.run
                              h1
                              { StageExecution.defaultRequest [ outerCachedBranch ] with
                                  Args = [ "--fast"; "--untaken"; "u1" ]
                                  WorkDir = ValueSome rootDir })
                              .GetAwaiter()
                              .GetResult()

                      Expect.equal s1.Outcome Succeeded "Expected --fast run 1 to succeed without demanding untaken producer"

                      Expect.equal fastRuns 1 "Expected fastBranch to execute once"
                      Expect.equal untakenProducerRuns 0 "Expected untakenBombProducer to run 0 times"

                  // Fresh host with --fast and CHANGED --untaken flag: must STILL hit DiskCache and run 0 untaken producers!
                  fastRuns <- 0

                  do
                      use h2 = makeCacheHost cacheDir

                      let state = Cache.inspectStage h2 rootDir false [ "--fast"; "--untaken"; "u2" ] outerCachedBranch

                      Expect.equal state CacheState.WarmDisk "Expected outerCachedBranch with --fast and changed --untaken to inspect as WarmDisk"

                      let s2 =
                          (StageExecution.run
                              h2
                              { StageExecution.defaultRequest [ outerCachedBranch ] with
                                  Args = [ "--fast"; "--untaken"; "u2" ]
                                  WorkDir = ValueSome rootDir })
                              .GetAwaiter()
                              .GetResult()

                      Expect.equal s2.Outcome (Cached DiskCache) "Expected outerCachedBranch to hit DiskCache despite untaken option change"

                      Expect.equal fastRuns 0 "Expected 0 fastRuns on DiskCache hit"
                      Expect.equal untakenProducerRuns 0 "Expected untakenBombProducer to remain at 0 runs"

                  // Part B: Stage.branch with inner Stage.cacheByFiles on only one branch
                  let plainBranch = stage "plain-branch" { do! Proc.ofTask (fun _ -> System.Threading.Tasks.Task.FromResult (())) }

                  let cachedPackBranch =
                      stage "cached-pack-branch" { do! Proc.ofTask (fun _ -> System.Threading.Tasks.Task.FromResult (())) }
                      |> Stage.cacheByFiles "inner-pack" spec

                  let skipPackOpt = Opt.flag "--skip-pack"
                  let innerBranched = Stage.branch skipPackOpt plainBranch cachedPackBranch

                  do
                      use h3 = makeCacheHost cacheDir

                      Expect.equal
                          (Cache.inspectStage h3 rootDir false [ "--skip-pack" ] innerBranched)
                          CacheState.Uncached
                          "When plainBranch is selected (--skip-pack), inspectStage must report Uncached"

                      Expect.equal
                          (Cache.inspectStage h3 rootDir false [] innerBranched)
                          CacheState.ComputeRequired
                          "When cold cachedPackBranch is selected, inspectStage must report ComputeRequired (not Uncached)"

                      let s3 =
                          (StageExecution.run h3 { StageExecution.defaultRequest [ innerBranched ] with WorkDir = ValueSome rootDir })
                              .GetAwaiter()
                              .GetResult()

                      Expect.equal s3.Outcome Succeeded "Expected cachedPackBranch execution to succeed"

                  do
                      use h4 = makeCacheHost cacheDir

                      Expect.equal
                          (Cache.inspectStage h4 rootDir false [] innerBranched)
                          CacheState.WarmDisk
                          "When warm cachedPackBranch is selected on fresh BuildHost, inspectStage must report WarmDisk"

                      Expect.equal
                          (Cache.inspectStage h4 rootDir false [ "--skip-pack" ] innerBranched)
                          CacheState.Uncached
                          "When plainBranch is selected on fresh BuildHost, inspectStage must still report Uncached")
          } ]

let private fixRound2RegressionsTests =
    testList
        "fix-round-2-regressions"
        [ test
              "nested Stage.branch unwraps one step at a time, evaluates leaf PreGuards once, and skips guarded inner branch with branch scope name without evaluating inner condition" {
              withTempDir "nested-branch-guards" (fun rootDir cacheDir ->
                  writeLfFile (Path.Combine (rootDir, "Main.fs")) "module Main\n"

                  let spec: FileStampSpec = { Root = rootDir; Include = [ "*.fs" ]; Exclude = [] }

                  // 1. Verify leaf PreGuard inside Stage.branch is evaluated exactly ONCE (not duplicated)
                  let mutable leafGuardEvals = 0

                  let countedLeafGuard =
                      Opt.flag "--skip-leaf"
                      |> Input.map (fun flag ->
                          Interlocked.Increment (&leafGuardEvals) |> ignore
                          flag)

                  let guardedLeaf =
                      stage "guarded-leaf" { do! Proc.ofTask (fun _ -> System.Threading.Tasks.Task.FromResult (())) }
                      |> Stage.whenNot countedLeafGuard "leaf-skipped"

                  let altLeaf = stage "alt-leaf" { do! Proc.ofTask (fun _ -> System.Threading.Tasks.Task.FromResult (())) }

                  let branchWithLeafGuard = Stage.branch (Opt.flag "--take-alt") altLeaf guardedLeaf

                  do
                      use h = makeCacheHost cacheDir
                      let s = StageExecution.runSync h [] [ branchWithLeafGuard ]
                      Expect.equal s.Outcome Succeeded "Expected guardedLeaf to run when --skip-leaf omitted"

                      Expect.equal leafGuardEvals 1 "Leaf PreGuard inside Stage.branch must be evaluated exactly once"

                  // 2. Verify nested Stage.branch where inner BranchPlan carries Stage.whenNot:
                  //    when skipped, inner condition must NOT be evaluated and report/timing/status name must be the inner BranchPlan name!
                  let outerFlag = Opt.flag "--take-left"
                  let skipInnerFlag = Opt.flag "--skip-inner-branch"
                  let mutable innerCondEvals = 0

                  let innerBombCond =
                      Opt.flag "--inner-choice"
                      |> Input.map (fun v ->
                          Interlocked.Increment (&innerCondEvals) |> ignore

                          if v then
                              true
                          else
                              invalidOp "inner condition must not be read when inner BranchPlan is skipped")

                  let leftLeaf = stage "left-leaf" { do! Proc.ofTask (fun _ -> System.Threading.Tasks.Task.FromResult (())) }

                  let innerTrue = stage "inner-true" { do! Proc.ofTask (fun _ -> System.Threading.Tasks.Task.FromResult (())) }

                  let innerFalse = stage "inner-false" { do! Proc.ofTask (fun _ -> System.Threading.Tasks.Task.FromResult (())) }

                  let guardedInnerBranch =
                      Stage.branch innerBombCond innerTrue innerFalse
                      |> Stage.whenNot skipInnerFlag "inner-branch-skipped"

                  let nestedBranched =
                      Stage.branch outerFlag leftLeaf guardedInnerBranch
                      |> Stage.cacheByFiles "nested-outer-cache" spec

                  do
                      use h2 = makeCacheHost cacheDir

                      // Inspecting while inner branch is skipped must also not evaluate innerBombCond
                      let inspectedSkipped = Cache.inspectStage h2 rootDir false [ "--skip-inner-branch" ] nestedBranched

                      Expect.equal innerCondEvals 0 "Cache.inspectStage must not evaluate inner branch condition when inner PreGuard skips"

                      Expect.equal inspectedSkipped CacheState.Uncached "Skipped guarded inner branch should inspect as Uncached"

                      let sSkip = StageExecution.runSync h2 [ "--skip-inner-branch" ] [ nestedBranched ]

                      Expect.equal innerCondEvals 0 "StageExecution must not evaluate inner branch condition when inner PreGuard skips"

                      Expect.equal sSkip.Outcome (Skipped (ValueSome "inner-branch-skipped")) "Expected inner PreGuard skip outcome"

                      Expect.equal sSkip.Reports[0].Name "inner-true|inner-false" "Skipped ScopeReport.Name must be guarded inner BranchPlan name"

                      Expect.equal sSkip.Timings[0].Name "inner-true|inner-false" "Skipped StageTiming.Name must be guarded inner BranchPlan name"

                      let statusMap = h2.RunOnGraph (fun () -> h2.StageStatuses.Peek)

                      Expect.equal
                          (Map.tryFind "inner-true|inner-false" statusMap)
                          (Some (ValueSome (Skipped (ValueSome "inner-branch-skipped"))))
                          "StageStatuses must record Skipped under guarded inner BranchPlan name"

                  // 3. When inner branch is active (--inner-choice), outer DiskCache forwards through both levels keeping both branch flags in stamp
                  do
                      use h3 = makeCacheHost cacheDir

                      let sRun =
                          (StageExecution.run
                              h3
                              { StageExecution.defaultRequest [ nestedBranched ] with Args = [ "--inner-choice" ]; WorkDir = ValueSome rootDir })
                              .GetAwaiter()
                              .GetResult()

                      Expect.equal sRun.Outcome Succeeded "Expected active nested innerTrue branch to succeed"

                  do
                      use h4 = makeCacheHost cacheDir

                      let sHit =
                          (StageExecution.run
                              h4
                              { StageExecution.defaultRequest [ nestedBranched ] with Args = [ "--inner-choice" ]; WorkDir = ValueSome rootDir })
                              .GetAwaiter()
                              .GetResult()

                      Expect.equal sHit.Outcome (Cached DiskCache) "Expected fresh BuildHost with same multi-level branch flags to hit DiskCache"

                      // Switching outer branch flag (--take-left) must invalidate stamp and run leftLeaf
                      let sSwitched =
                          (StageExecution.run
                              h4
                              { StageExecution.defaultRequest [ nestedBranched ] with
                                  Args = [ "--take-left"; "--inner-choice" ]
                                  WorkDir = ValueSome rootDir })
                              .GetAwaiter()
                              .GetResult()

                      Expect.equal
                          sSwitched.Outcome
                          Succeeded
                          "Switching outer branch flag in nested branch must invalidate forwarded DiskCache stamp")
          } ]

let tests =
    testSequenced (
        testList "cache-and-wire" [ stageDiskCacheTests; produceDiskCacheTests; wireCodecTests; fixRound1RegressionsTests; fixRound2RegressionsTests ]
    )
