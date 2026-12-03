module Ranvier.Build.Cli.Program

open System
open System.IO
open System.Runtime.InteropServices
open Ranvier.Build
open Ranvier.Build.Recipes
open Ranvier.Build.Tui

type CheckGroup =
    | All
    | DotnetGroup
    | AotGroup

module Spec =
    let private findRepoRoot () : string =
        let rec searchUp (dir: string) =
            if File.Exists (Path.Combine (dir, "Ranvier.Build.slnx")) then
                ValueSome dir
            else
                match Directory.GetParent dir |> Option.ofObj with
                | Some parent -> searchUp parent.FullName
                | None -> ValueNone

        match searchUp AppContext.BaseDirectory with
        | ValueSome found -> found
        | ValueNone -> Path.GetFullPath (Path.Combine (__SOURCE_DIRECTORY__, ".."))

    let root = findRepoRoot ()
    let solution = "Ranvier.Build.slnx"
    let coreLibrary = "src/Ranvier.Build/Ranvier.Build.fsproj"
    let recipesLibrary = "src/Ranvier.Build.Recipes/Ranvier.Build.Recipes.fsproj"
    let tuiLibrary = "src/Ranvier.Build.Tui/Ranvier.Build.Tui.fsproj"
    let packages = [ coreLibrary; recipesLibrary; tuiLibrary ]
    let unitTests = "tests/Ranvier.Build.Tests/Ranvier.Build.Tests.fsproj"
    let aotSmoke = "tests/Ranvier.Build.AotSmoke/Ranvier.Build.AotSmoke.fsproj"

    let externalCorePackages = [ "Ranvier"; "Ranvier.Wire"; "Ranvier.Dag"; "Ranvier.Persistence"; "Ranvier.Terminal" ]

    let extraSiblings: Cohort.SiblingRepo list =
        [ { FlagName = "--ranvier-dag-root"
            PropertyPrefix = "RanvierDag"
            DefaultRelativePath = "../Ranvier.Dag"
            MarkerProject = "src/Ranvier.Dag/Ranvier.Dag.fsproj" }
          { FlagName = "--ranvier-persistence-root"
            PropertyPrefix = "RanvierPersistence"
            DefaultRelativePath = "../Ranvier.Persistence"
            MarkerProject = "src/Ranvier.Persistence/Ranvier.Persistence.fsproj" }
          { FlagName = "--ranvier-terminal-root"
            PropertyPrefix = "RanvierTerminal"
            DefaultRelativePath = "../Ranvier.Terminal"
            MarkerProject = "src/Ranvier.Terminal/Ranvier.Terminal.fsproj" } ]

    let formatSpec: Dotnet.FantomasConfig = { Root = root; Paths = []; BatchMaxChars = Dotnet.DefaultBatchMaxChars }

module Options =
    let group: Opt<CheckGroup> =
        Opt.choices "--group" [ "all", All; "dotnet", DotnetGroup; "aot", AotGroup ]
        |> Opt.def All
        |> Opt.description "Checks to run: all, dotnet, or aot (default: all)"

    let watch: Opt<bool> =
        Opt.flag "--watch"
        |> Opt.alias "-w"
        |> Opt.description "Serve documentation locally and rebuild on changes"

module Stages =
    let restore = Dotnet.Stages.restore { Root = Spec.root; Solution = Spec.solution; IsolateTools = true }

    let build =
        Dotnet.Stages.build { Projects = Spec.packages @ [ Spec.unitTests; Spec.aotSmoke ]; ExtraArgs = [ "-m:1"; "--no-restore" ] }

    let checks (groupInput: Input<CheckGroup>) : Stage =
        stage "checks" {
            let! group = groupInput

            stage "dotnet" {
                when' (group = All || group = DotnetGroup)
                Dotnet.Stages.testTracedAndUntraced [ Spec.unitTests ]
            }

            stage "aot" {
                when' (group = All || group = AotGroup)

                Dotnet.Stages.aotSmoke
                    { Project = Spec.aotSmoke
                      OutputDir = "artifacts/aot"
                      ExecutableName = "Ranvier.Build.AotSmoke"
                      Rid = RuntimeInformation.RuntimeIdentifier }

                stage "publish and verify NativeAOT Build driver" {
                    let rid = RuntimeInformation.RuntimeIdentifier
                    let hostPath =
                        Environment.GetEnvironmentVariable "PATH"
                        |> Option.ofObj
                        |> Option.defaultValue ""

                    env "PATH" (Dotnet.sanitizedAotPath hostPath)
                    cmd
                        $"dotnet publish Build/Build.fsproj -c Release -r {rid} -p:PublishAot=true -p:TrimmerSingleWarn=false -p:TreatWarningsAsErrors=true -o artifacts/aot-driver"

                    proc {
                        let! ctx = Proc.context
                        let exeName =
                            if OperatingSystem.IsWindows () then
                                "Build.exe"
                            else
                                "Build"
                        let driverExe = Path.Combine (ctx.WorkDir, "artifacts", "aot-driver", exeName)
                        let! schemaOut = Proc.text (Cmd.exec driverExe [ "--schema" ])

                        match Ranvier.Build.Wire.SchemaDoc.codec.Decode schemaOut with
                        | Ok doc when
                            doc.Command.Subcommands
                            |> List.exists (fun c -> c.Name = "tui")
                            ->
                            ()
                        | Ok _ -> return! Proc.fail "NativeAOT Build driver --schema output did not list 'tui'."
                        | Error err ->
                            return!
                                Proc.fail (
                                    "Failed to decode NativeAOT Build driver --schema JSON: "
                                    + err.Message
                                )
                    }
                }
            }
        }
        |> Stage.whenNot Dotnet.Opts.skipTests "--skip-tests enabled"

    let pack =
        Cohort.Stages.packDual { Root = Spec.root; Projects = Spec.packages; OutputDir = "bin"; ExternalCorePackages = Spec.externalCorePackages }

    let publish = Cohort.Stages.nugetPush { Glob = "bin/*.nupkg"; SourceUrl = "https://api.nuget.org/v3/index.json" }

    let docs: Stage =
        stage "documentation" {
            let! watch = Options.watch

            stage "check menu coverage" { cmd $"dotnet run --project docs/docs.fsproj -- check-menus" }

            stage "generate site" {
                when' (not watch)
                cmd $"dotnet run --project docs/docs.fsproj -- build"
            }

            stage "serve site" {
                when' watch
                cmd $"dotnet run --project docs/docs.fsproj -- watch"
            }
        }

[<EntryPoint>]
let main argv =
    runCli argv {
        cliName "build"
        description "Ranvier.Build development, validation and releases"
        workdir Spec.root
        unsetEnv "MSBUILD_EXE_PATH"
        unsetEnv "MSBuildExtensionsPath"
        unsetEnv "MSBuildSDKsPath"
        unsetEnv "MSBuildLoadMicrosoftTargetsReadOnly"
        unsetEnv "MSBUILDENSURESTDOUTFORTASKPROCESSES"
        tui

        command "tools" {
            description "Restore pinned tools individually to avoid SDK tool-metadata collisions on fresh runners"
            Dotnet.Stages.restoreToolsIsolated Spec.root
        }

        Cohort.Commands.dev
            { Root = Spec.root
              Solution = Spec.solution
              CoreRanvierRootDefault = "../Ranvier"
              ExtraSiblings = Spec.extraSiblings }

        command "build" {
            description "Build the libraries, unit tests, and NativeAOT smoke project"
            Stages.restore
            Stages.build
        }

        command "test" {
            alias "tests"
            description "Run the checks; --group selects a CI shard (default: all)"
            Stages.restore
            Stages.build
            Stages.checks Options.group
        }

        command "ci" {
            description "Run all CI gates locally and pack the validated libraries"
            Stages.restore
            Dotnet.Stages.fantomasCheck Spec.formatSpec
            Stages.build
            Stages.checks (Input.ret All)
            Stages.pack
        }

        command "format" {
            description "Format F# source files (--dry-format to check without rewriting)"
            Stages.restore
            Dotnet.Stages.fantomas Spec.formatSpec
        }

        command "pack" {
            description "Pack all packages, untraced and traced, and verify them with packages.cjs"
            Stages.restore
            Stages.pack
        }

        command "publish" {
            description "Validate, pack, and publish packages to NuGet (--dry-publish to skip upload)"
            Stages.restore
            Stages.build
            Stages.checks (Input.ret All)
            Stages.pack
            Stages.publish
        }

        command "docs" {
            description "Validate menu coverage and build the Nacara documentation site (--watch to serve)"
            Stages.restore
            Stages.docs
        }

        command "bump" {
            description "Calculate release versions with EasyBuild.ShipIt in local mode"
            ShipIt.Stages.bumpLocal Spec.root
        }

        ShipIt.Commands.shipit Spec.root
    }
