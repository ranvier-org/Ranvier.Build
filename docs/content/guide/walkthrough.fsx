(**
---
title: End-to-end walkthrough
description: >-
  A type-checked literate F# guide building a multi-command CLI with interactive TUI, incremental
  producers, disk caching, and wire report decoding
order: 9
---
*)
(*** hide ***)
#load "../../literate.fsx"

open System
open System.IO
open Ranvier.Build
open Ranvier.Build.Tui
open Ranvier.Build.Wire

(**
# End-to-end walkthrough

This page is a literate `.fsx` script type-checked against `Ranvier.Build.dll`,
`Ranvier.Build.Recipes.dll`, and `Ranvier.Build.Tui.dll` on every documentation build. We will
assemble a small tool `forge` that combines:

1. Shared typed CLI options (`Opt` and `input { ... }`),

2. A plain CLI subcommand (`ActionCommand`) with custom exit codes and secret-safe output,

3. An early-cutoff `produceFirewall` rule shared across parallel stages,

4. A file-stamped `Stage.cacheByFiles` build stage, and

5. Interactive `tui` support plus programmatic invocation via `BuildHost` and `RunReportDoc.codec`.

## 1. Shared options and applicative bundles

Define shared `Opt<'T>` values once at module scope so every command or stage that binds them shares
a single CLI flag registration and `Ranvier.Dag.Snapshot` leaf key:
*)

type Profile =
    | FastDebug
    | OptimizedRelease

type BuildOptions = { Profile: Profile; OutputDir: string; DeployToken: string option }

let profileOpt: Opt<Profile> =
    Opt.choicesIgnoreCase "--profile" [ "debug", FastDebug; "release", OptimizedRelease ]
    |> Opt.alias "-p"
    |> Opt.def OptimizedRelease
    |> Opt.description "Compilation profile (debug or release)"

let outputDirOpt: Opt<string> =
    Opt.string "--out"
    |> Opt.alias "-o"
    |> Opt.def "artifacts/out"
    |> Opt.description "Directory for compiled outputs"

let deployTokenOpt: Opt<string option> =
    Opt.stringOption "--token"
    |> Opt.defFromEnv "FORGE_DEPLOY_TOKEN"
    |> Opt.sensitive
    |> Opt.description "Deployment token (redacted in logs, --explain, and reports)"

let buildOptions: Input<BuildOptions> =
    input {
        let! profile = profileOpt
        and! outDir = outputDirOpt
        and! token = deployTokenOpt

        return { Profile = profile; OutputDir = outDir; DeployToken = token }
    }

(**
## 2. Plain CLI action (`ActionCommand`)

`check-env` inspects the workspace without build-stage banners or timing tables and returns custom
process exit codes (`0` when ready, `4` when the target directory is absent):
*)

let checkEnvCommand: Command =
    command "check-env" {
        description "Verify that a workspace directory exists before building"
        let! target =
            Arg.dir "workspace"
            |> Arg.description "Workspace root directory"
        and! opts = buildOptions
        let! ctx = Command.context

        if not target.Exists then
            ctx.Err.WriteLine ($"Workspace missing: {target.FullName}")
            return 4
        else
            ctx.Out.WriteLine ($"Workspace ready ({opts.OutputDir}); token={opts.DeployToken}")
            return 0
    }

(**
Because `deployTokenOpt` was marked `Opt.sensitive`, writing `opts.DeployToken` to `ctx.Out`
automatically masks any secret value as `***` through `RedactingTextWriter`.

## 3. Incremental `produceFirewall` rule

Next, define a `Produce<string>` rule that queries the current `dotnet --version`. Using
`produceFirewall` with `Ranvier.Dag.Hasher.string` means downstream nodes are cut off whenever the
SDK version string is unchanged:
*)

let dotnetSdkVersion: Produce<string> =
    produceFirewall "dotnet-sdk-version" Ranvier.Dag.Hasher.string { return! cmd $"dotnet --version" |> Proc.text }

(**
## 4. Parallel stages and `Stage.cacheByFiles`

Now compose a `StageCommand` (`ci`) that demands `dotnetSdkVersion` across parallel stages and
caches packaging with `Stage.cacheByFiles`:
*)

let verifyAndCompileStage: Stage =
    stage "verify" {
        parallel' 2

        stage "sdk-banner" {
            let! sdk = dotnetSdkVersion

            proc { do! Proc.notice $"Using .NET SDK {sdk}" }
        }

        stage "compile" {
            let! opts = buildOptions
            and! sdk = dotnetSdkVersion

            let cfg =
                match opts.Profile with
                | FastDebug -> "Debug"
                | OptimizedRelease -> "Release"

            captureOutput
            cmd $"dotnet build -c {cfg} -p:SdkStamp={sdk} -o {opts.OutputDir}"
        }
    }

let cachedBundleStage: Stage =
    stage "bundle" {
        let! opts = buildOptions
        captureOutput
        cmd $"dotnet pack -o {opts.OutputDir}"
        |> Cmd.secretOpt "--api-key" opts.DeployToken
    }
    |> Stage.cacheByFiles "forge-bundle-v1" { Root = "."; Include = [ "src/**/*.fs"; "src/**/*.fsproj" ]; Exclude = [ "**/bin/**"; "**/obj/**" ] }

let ciCommand: Command =
    command "ci" {
        description "Compile and bundle artifacts incrementally"
        timeout (TimeSpan.FromMinutes 15.0)
        verifyAndCompileStage
        cachedBundleStage
    }

(**
## 5. Assembling `CliApp`, `tui`, and decoding wire reports

Combine `tui`, `checkEnvCommand`, and `ciCommand` into a reusable `CliApp`. Adding `tui` mounts the
interactive `forge tui` workspace and AI execution socket bridge, while callers can invoke commands
from `[<EntryPoint>]`, inspect `--explain` in-memory with a persistent `BuildHost`, or decode saved
`--report` files via `RunReportDoc.codec`:
*)

let forgeApp: CliApp =
    cli {
        cliName "forge"
        description "Example CLI and incremental build pipeline"
        tui
        checkEnvCommand
        ciCommand
    }

let previewPlanJson () : Result<ExplainDoc, string> =
    use host = new BuildHost ()
    use out = new StringWriter ()
    use err = new StringWriter ()
    let runResult = forgeApp.Invoke ([ "ci"; "--explain"; "--json" ], output = out, error = err, host = host)

    if runResult.ExitCode <> 0 then
        Error (err.ToString ())
    else
        ExplainDoc.codec.Decode (out.ToString ())
        |> Result.mapError string
