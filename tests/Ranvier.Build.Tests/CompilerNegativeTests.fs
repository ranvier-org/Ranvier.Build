module Ranvier.Build.Tests.CompilerNegativeTests

open System
open System.IO
open Expecto
open Ranvier.Build

let private configuration =
#if DEBUG
    "Debug"
#else
    "Release"
#endif

let private ranvierTrace =
#if RANVIER_TRACE
    "true"
#else
    "false"
#endif

let private repoRoot () : string =
    Path.GetFullPath (Path.Combine (AppContext.BaseDirectory, "..", "..", "..", "..", ".."))

let private buildNegativeProbe (projectFileName: string) : int * string =
    let root = repoRoot ()

    let projPath = Path.Combine (root, "tests", "Ranvier.Build.CompilerProbe.Negative", projectFileName)

    if not (File.Exists projPath) then
        failtest $"Negative compiler probe project not found at '{projPath}'."

    let scratchRoot = Path.Combine (Path.GetTempPath (), $"ranvier-negprobe-{Guid.NewGuid ():N}")

    let cliHome = Path.Combine (scratchRoot, "cli-home")

    let probeScratch =
        scratchRoot
        + Path.DirectorySeparatorChar.ToString ()

    Directory.CreateDirectory (cliHome) |> ignore

    try
        let buildCmd =
            Cmd.exec
                "dotnet"
                [ "build"
                  projPath
                  "-c"
                  configuration
                  $"-p:RanvierTrace={ranvierTrace}"
                  "-p:IsExcludedFromRootBuild=false"
                  "-p:BuildProjectReferences=false"
                  "-p:RestoreRecursive=false"
                  $"-p:ProbeScratchDir={probeScratch}"
                  "-nr:false"
                  "--disable-build-servers"
                  "-v:minimal" ]
            |> Cmd.workdir root
            |> Cmd.unsetEnv "MSBUILD_EXE_PATH"
            |> Cmd.unsetEnv "MSBuildExtensionsPath"
            |> Cmd.unsetEnv "MSBuildSDKsPath"
            |> Cmd.unsetEnv "MSBuildLoadMicrosoftTargetsReadOnly"
            |> Cmd.unsetEnv "MSBUILDENSURESTDOUTFORTASKPROCESSES"
            |> Cmd.env "DOTNET_CLI_HOME" cliHome
            |> Cmd.env "DOTNET_NOLOGO" "1"
            |> Cmd.env "DOTNET_SKIP_FIRST_TIME_EXPERIENCE" "1"
            |> Cmd.env "DOTNET_CLI_DO_NOT_USE_MSBUILD_SERVER" "1"
            |> Cmd.env "MSBUILDDISABLENODEREUSE" "1"
            |> Cmd.timeout (TimeSpan.FromSeconds 90.0)

        let res = (Proc.execute (StepRuntime.createDefault ()) (Proc.attempt buildCmd)).GetAwaiter().GetResult()

        match res with
        | Ok cap -> cap.ExitCode, cap.Stdout + "\n" + cap.Stderr
        | Error fk -> failtest $"Negative compiler probe '{projectFileName}' failed to execute dotnet build: {fk}"
    finally
        try
            if Directory.Exists (scratchRoot) then
                Directory.Delete (scratchRoot, true)
        with _ ->
            ()

let tests =
    testSequenced (
        testList
            "stage-compiler-negative"
            [ test "LateOptAfterProc fails compilation with F# type mismatch when binding Opt after Proc" {
                  let exitCode, output = buildNegativeProbe "LateOptAfterProc.fsproj"
                  Expect.notEqual exitCode 0 $"Expected non-zero exit code for LateOptAfterProc, got 0:\n{output}"

                  Expect.isFalse (output.Contains ("NETSDK1004", StringComparison.Ordinal)) $"Must invoke fsc rather than failing restore:\n{output}"

                  Expect.isFalse (output.Contains ("FS0078", StringComparison.Ordinal)) $"Must locate Ranvier.Build.dll cleanly:\n{output}"

                  Expect.stringContains output "No overloads match for method 'Bind'" $"Expected Bind overload rejection in output:\n{output}"

                  Expect.stringContains output "InputStageBody" $"Expected InputStageBody vs LeafStageBody mismatch in output:\n{output}"

                  Expect.stringContains output "LateOptAfterProc.fs" $"Expected diagnostic pointing to LateOptAfterProc.fs:\n{output}"
              }

              test "OptStageInsideLet fails compilation with F# type mismatch when yielding non-plain Stage inside let!" {
                  let exitCode, output = buildNegativeProbe "OptStageInsideLet.fsproj"
                  Expect.notEqual exitCode 0 $"Expected non-zero exit code for OptStageInsideLet, got 0:\n{output}"

                  Expect.isFalse (output.Contains ("NETSDK1004", StringComparison.Ordinal)) $"Must invoke fsc rather than failing restore:\n{output}"

                  Expect.isFalse (output.Contains ("FS0078", StringComparison.Ordinal)) $"Must locate Ranvier.Build.dll cleanly:\n{output}"

                  Expect.stringContains output "No overloads match for method 'Bind'" $"Expected Bind overload rejection in output:\n{output}"

                  Expect.stringContains output "UnboundStageBody" $"Expected UnboundStageBody vs LeafStageBody mismatch in output:\n{output}"

                  Expect.stringContains output "OptStageInsideLet.fs" $"Expected diagnostic pointing to OptStageInsideLet.fs:\n{output}"
              } ]
    )
