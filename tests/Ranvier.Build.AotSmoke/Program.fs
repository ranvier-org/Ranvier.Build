module Ranvier.Build.AotSmoke.Program

open System
open System.Globalization
open System.IO
open System.Threading
open Ranvier.Build
open Ranvier.Build.Recipes
open Ranvier.Build.Wire

type LintMode =
    | Strict
    | Advisory

let private intStr (n: int) : string =
    n.ToString (CultureInfo.InvariantCulture)

let private check (condition: bool) (message: string) =
    if not condition then
        Console.Error.WriteLine ("AOT check failed: " + message)
        exit 1

let private runSelfProbe (argv: string[]) : int =
    if argv.Length < 3 then
        Console.Error.WriteLine ("Probe requires mode and argument.")
        2
    else
        match argv[1] with
        | "header" ->
            let cfg = argv[2]
            Console.Out.WriteLine ("surface:" + cfg + ":v1")
            0
        | "emit" ->
            let outPath = argv[2]
            let mutable secretOk = false
            let mutable flagCount = 0

            for i = 3 to argv.Length - 1 do
                if argv[i] = "--flag-a" || argv[i] = "--flag-b" then
                    flagCount <- flagCount + 1
                elif
                    argv[i] = "--token"
                    && i + 1 < argv.Length
                    && argv[i + 1] = "s3cr3t-aot-token"
                then
                    secretOk <- true

            if not secretOk || flagCount <> 2 then
                let okText = if secretOk then "true" else "false"
                Console.Error.WriteLine (
                    "Unexpected probe args: secretOk="
                    + okText
                    + ", flagCount="
                    + intStr flagCount
                )
                3
            else
                let parent = Path.GetDirectoryName outPath

                if not (String.IsNullOrEmpty parent) then
                    Directory.CreateDirectory (parent) |> ignore

                File.WriteAllText (outPath, "ok:" + intStr flagCount + "\n")
                Console.Out.WriteLine ("emitted")
                0
        | other ->
            Console.Error.WriteLine ("Unknown probe mode: " + other)
            2

[<EntryPoint>]
let main argv =
    if argv.Length > 0 && argv[0] = "--self-probe" then
        runSelfProbe argv
    else
        let selfExe =
            match Environment.ProcessPath |> Option.ofObj with
            | Some p when not (String.IsNullOrWhiteSpace p) -> p
            | _ ->
                Console.Error.WriteLine ("Environment.ProcessPath was unavailable.")
                exit 1

        let scratchDir =
            Path.Combine (
                Path.GetTempPath (),
                "ranvier-build-aotsmoke-"
                + Guid.NewGuid().ToString("N")
            )

        Directory.CreateDirectory (scratchDir) |> ignore

        try
            let srcDir = Path.Combine (scratchDir, "src")
            Directory.CreateDirectory (srcDir) |> ignore
            let srcFile = Path.Combine (srcDir, "Sample.fs")
            File.WriteAllText (srcFile, "module Sample\nlet answer = 42\n")

            let changelogPath = Path.Combine (scratchDir, "CHANGELOG.md")
            File.WriteAllText (changelogPath, "---\nupdaters: []\n---\n\n# Changelog\n")

            // Exercise Ranvier.Build.Recipes under NativeAOT as well
            let cleanedPath =
                Dotnet.sanitizedAotPath (
                    Environment.GetEnvironmentVariable ("PATH")
                    |> Option.ofObj
                    |> Option.defaultValue ""
                )

            check (not (String.IsNullOrWhiteSpace cleanedPath)) "Dotnet.sanitizedAotPath returned non-empty PATH"

            match ShipIt.checkChangelogsLf scratchDir false with
            | Ok files -> check (files.Length = 1) "ShipIt.checkChangelogsLf found LF changelog"
            | Error err -> check false ("ShipIt.checkChangelogsLf failed: " + err)

            let cachePath = Path.Combine (scratchDir, ".ranvier-build-cache")
            let outArtifact = Path.Combine (scratchDir, "dir with spaces", "artifact.txt")
            let reportColdPath = Path.Combine (scratchDir, "report-cold.json")
            let reportWarmPath = Path.Combine (scratchDir, "report-warm.json")
            let secretToken = "s3cr3t-aot-token"

            let mutable stageSubprocessRuns = 0

            let makeApp () =
                let modeOpt =
                    Opt.choices "--mode" [ "strict", Strict; "advisory", Advisory ]
                    |> Opt.def Strict
                    |> Opt.description "Action verification mode"

                let codeOpt =
                    Opt.int "--code"
                    |> Opt.def 0
                    |> Opt.description "Exit code returned by action"

                let cfgOpt =
                    Opt.choices "-c" [ "Release", "Release"; "Debug", "Debug" ]
                    |> Opt.alias "--configuration"
                    |> Opt.def "Release"
                    |> Opt.description "Build configuration"

                let surfaceFirewall =
                    produceFirewall "surface-header" Ranvier.Dag.Hasher.string {
                        let! cfg = cfgOpt
                        return!
                            cmd $"{selfExe} --self-probe header {cfg}"
                            |> Proc.text
                    }

                let stampSpec: FileStampSpec = { Root = scratchDir; Include = [ "src/**/*.fs" ]; Exclude = [ "**/obj/**"; "**/bin/**" ] }

                let compileStage =
                    stage "compile" {
                        let! header = surfaceFirewall
                        and! cfg = cfgOpt

                        let extraFlags = [ "--flag-a"; "--flag-b" ]

                        proc {
                            Interlocked.Increment (&stageSubprocessRuns)
                            |> ignore

                            if header <> ("surface:" + cfg + ":v1") then
                                return! Proc.fail ("Unexpected firewall header: " + header)
                        }

                        cmd $"{selfExe} --self-probe emit {outArtifact} {extraFlags} --token {Cmd.secret secretToken}"
                    }
                    |> Stage.cacheByFiles "aot-compile" stampSpec

                cli {
                    cliName "aot-smoke"
                    workdir scratchDir
                    cacheDir cachePath

                    command "lint" {
                        description "Plain CLI action command parsing Opt.choices and returning custom exit code"
                        let! mode = modeOpt
                        and! customCode = codeOpt
                        let! ctx = Command.context

                        let modeText =
                            match mode with
                            | Strict -> "strict"
                            | Advisory -> "advisory"

                        ctx.Out.WriteLine ("lint:" + modeText)
                        return customCode
                    }

                    command "build" {
                        description "Incremental stage pipeline with firewall producer and persistent file cache"
                        compileStage
                    }
                }

            let envNoAi (key: string) : string option =
                if String.Equals (key, "RANVIER_BUILD_DISABLE_AI", StringComparison.OrdinalIgnoreCase) then
                    Some "1"
                elif String.Equals (key, "GITHUB_ACTIONS", StringComparison.OrdinalIgnoreCase) then
                    None
                else
                    Environment.GetEnvironmentVariable key
                    |> Option.ofObj

            // 1. Plain ActionCommand parsing Opt.choices and returning custom exit codes (0 and custom 42)
            let app1 = makeApp ()
            use lintOut0 = new StringWriter ()
            use lintErr0 = new StringWriter ()
            let lintRes0 =
                app1.Invoke ([ "lint"; "--mode"; "advisory"; "--code"; "0" ], output = lintOut0, error = lintErr0, envReader = envNoAi)

            check
                (lintRes0.ExitCode = 0)
                ("ActionCommand exit code 0 (got "
                 + intStr lintRes0.ExitCode
                 + ")")
            check (lintOut0.ToString().Trim() = "lint:advisory") "ActionCommand output matched Opt.choices without stage chrome"

            use lintOut42 = new StringWriter ()
            use lintErr42 = new StringWriter ()
            let lintRes42 =
                app1.Invoke ([ "lint"; "--mode"; "strict"; "--code"; "42" ], output = lintOut42, error = lintErr42, envReader = envNoAi)

            check
                (lintRes42.ExitCode = 42)
                ("ActionCommand custom exit code 42 (got "
                 + intStr lintRes42.ExitCode
                 + ")")

            // 2. StageCommand cold run with produceFirewall, Stage.cacheByFiles, cmd typed holes, and --report
            use buildOutCold = new StringWriter ()
            use buildErrCold = new StringWriter ()
            let coldRes =
                app1.Invoke (
                    [ "build"; "-c"; "Release"; "--report"; reportColdPath ],
                    output = buildOutCold,
                    error = buildErrCold,
                    envReader = envNoAi
                )

            check
                (coldRes.ExitCode = 0)
                ("Cold StageCommand exit code 0 (got "
                 + intStr coldRes.ExitCode
                 + "; stderr: "
                 + buildErrCold.ToString ()
                 + ")")

            check
                (stageSubprocessRuns = 1)
                ("Cold StageCommand ran stage body once (got "
                 + intStr stageSubprocessRuns
                 + ")")
            check (File.Exists outArtifact) "Typed scalar path hole with spaces wrote artifact file"
            check (File.Exists reportColdPath) "Cold --report wrote JSON file"

            // Warm run on a fresh CliApp / BuildHost hitting persistent FileStateStore disk cache
            let app2 = makeApp ()
            use buildOutWarm = new StringWriter ()
            use buildErrWarm = new StringWriter ()
            let warmRes =
                app2.Invoke (
                    [ "build"; "-c"; "Release"; "--report"; reportWarmPath ],
                    output = buildOutWarm,
                    error = buildErrWarm,
                    envReader = envNoAi
                )

            check
                (warmRes.ExitCode = 0)
                ("Warm StageCommand exit code 0 (got "
                 + intStr warmRes.ExitCode
                 + ")")

            check
                (stageSubprocessRuns = 1)
                ("Warm StageCommand hit DiskCache without re-running stage body (runs="
                 + intStr stageSubprocessRuns
                 + ")")

            check (File.Exists reportWarmPath) "Warm --report wrote JSON file"

            // 3. Round-trip decode and re-encode written reports via RunReportDoc.codec
            let rawColdJson = File.ReadAllText (reportColdPath)
            let rawWarmJson = File.ReadAllText (reportWarmPath)
            check (not (rawColdJson.Contains (secretToken, StringComparison.Ordinal))) "Cold report redacted Cmd.secret value"
            check (not (rawWarmJson.Contains (secretToken, StringComparison.Ordinal))) "Warm report redacted Cmd.secret value"

            match RunReportDoc.codec.Decode rawColdJson with
            | Error err ->
                check
                    false
                    ("Failed to decode cold RunReportDoc: "
                     + err.Message)
            | Ok coldDoc ->
                check (coldDoc.FormatVersion = 1) "Cold report FormatVersion = 1"
                check (coldDoc.ExitCode = 0) "Cold report ExitCode = 0"
                check (coldDoc.Outcome = Succeeded) "Cold report Outcome = Succeeded"
                check
                    (coldDoc.Stages.Length = 1
                     && coldDoc.Stages[0].Outcome = Succeeded)
                    "Cold compile stage Outcome = Succeeded"

                let reencoded = RunReportDoc.codec.Encode coldDoc

                match RunReportDoc.codec.Decode reencoded with
                | Error err ->
                    check
                        false
                        ("Failed round-trip re-decode of cold RunReportDoc: "
                         + err.Message)
                | Ok roundTripped ->
                    check
                        (roundTripped.ExitCode = coldDoc.ExitCode
                         && roundTripped.Stages.Length = 1)
                        "Round-tripped cold RunReportDoc preserved structure"

            match RunReportDoc.codec.Decode rawWarmJson with
            | Error err ->
                check
                    false
                    ("Failed to decode warm RunReportDoc: "
                     + err.Message)
            | Ok warmDoc ->
                check (warmDoc.FormatVersion = 1) "Warm report FormatVersion = 1"
                check (warmDoc.ExitCode = 0) "Warm report ExitCode = 0"
                check
                    (warmDoc.Stages.Length = 1
                     && warmDoc.Stages[0].Outcome = Cached DiskCache)
                    "Warm compile stage Outcome = Cached DiskCache"

            Console.WriteLine ("Ranvier.Build NativeAOT smoke checks passed.")
            0
        finally
            if Directory.Exists scratchDir then
                try
                    Directory.Delete (scratchDir, true)
                with _ ->
                    ()
