namespace Ranvier.Build.Recipes

open System
open System.IO
open System.Security
open System.Text
open System.Threading.Tasks
open Ranvier.Build

/// Auto-opened record types for <see cref="T:Ranvier.Build.Recipes.Cohort"/> recipes.
[<AutoOpen>]
module CohortTypes =
    /// Descriptor for an additional sibling Ranvier repository configurable via <c>dev local</c>.
    type SiblingRepo =
        {
            /// CLI option flag name (for example <c>"--ranvier-css-root"</c> or <c>"ranvier-css-root"</c>).
            FlagName: string
            /// MSBuild property prefix (for example <c>"RanvierCss"</c>, generating <c>&lt;UseLocalRanvierCss&gt;</c> and <c>&lt;RanvierCssRoot&gt;</c>).
            PropertyPrefix: string
            /// Default path relative to the consumer repository root (for example <c>"../Ranvier.Css"</c>).
            DefaultRelativePath: string
            /// Marker project path relative to the sibling checkout root verified before writing <c>Local.Build.props</c>.
            MarkerProject: string
        }

    /// Configuration for dual untraced and <c>.Traced</c> NuGet package creation and cohort verification.
    type PackDualConfig =
        {
            /// Repository root directory.
            Root: string
            /// Packable project paths in dependency order.
            Projects: string list
            /// Output directory for <c>.nupkg</c> artifacts (for example <c>"bin"</c>).
            OutputDir: string
            /// External Ranvier package IDs passed after <c>--external</c> to <c>.github/scripts/packages.cjs</c>.
            ExternalCorePackages: string list
        }

    /// Configuration for pushing NuGet packages with duplicate suppression and secret API-key redaction.
    type NugetPushConfig =
        {
            /// Package glob passed to <c>dotnet nuget push</c> (for example <c>"bin/*.nupkg"</c>).
            Glob: string
            /// Target NuGet v3 feed URL (for example <c>"https://api.nuget.org/v3/index.json"</c>).
            SourceUrl: string
        }

    /// Configuration for the standard Ranvier cohort <c>dev {setup,local,packages}</c> command group.
    type DevConfig =
        {
            /// Repository root directory where <c>Local.Build.props</c> is written.
            Root: string
            /// Solution path restored by <c>dev setup</c>, <c>dev local</c>, and <c>dev packages</c>.
            Solution: string
            /// Default path to the core <c>Ranvier</c> repository relative to <c>Root</c> (for example <c>"../Ranvier"</c>).
            CoreRanvierRootDefault: string
            /// Optional additional sibling Ranvier repositories wired alongside core <c>Ranvier</c>.
            ExtraSiblings: SiblingRepo list
        }

/// Ranvier cohort packaging, NuGet publishing, and sibling-checkout switching recipes.
module Cohort =
    /// Type alias for <see cref="T:Ranvier.Build.Recipes.CohortTypes.SiblingRepo"/>.
    type SiblingRepo = CohortTypes.SiblingRepo
    /// Type alias for <see cref="T:Ranvier.Build.Recipes.CohortTypes.PackDualConfig"/>.
    type PackDualConfig = CohortTypes.PackDualConfig
    /// Type alias for <see cref="T:Ranvier.Build.Recipes.CohortTypes.NugetPushConfig"/>.
    type NugetPushConfig = CohortTypes.NugetPushConfig
    /// Type alias for <see cref="T:Ranvier.Build.Recipes.CohortTypes.DevConfig"/>.
    type DevConfig = CohortTypes.DevConfig

    let private requireNonEmpty (paramName: string) (value: string) =
        if isNull value then
            raise (ArgumentNullException (paramName))

        if String.IsNullOrWhiteSpace value then
            raise (ArgumentException ("Value must not be empty or whitespace.", paramName))

    let private normalizeFlagName (flagName: string) : string =
        requireNonEmpty (nameof flagName) flagName
        let trimmed = flagName.Trim ()

        if trimmed.StartsWith ("--", StringComparison.Ordinal) then
            trimmed
        else
            "--" + trimmed.TrimStart ('-')

    let private normalizePropertyPrefix (prefix: string) : string =
        requireNonEmpty (nameof prefix) prefix
        let trimmed = prefix.Trim ()

        if
            trimmed.EndsWith ("Root", StringComparison.Ordinal)
            && trimmed.Length > 4
        then
            trimmed.Substring (0, trimmed.Length - 4)
        else
            trimmed

    let private inferRepoName (sib: SiblingRepo) : string =
        let cleaned = sib.DefaultRelativePath.Replace('\\', '/').TrimEnd('/')
        let baseName = Path.GetFileName (cleaned)

        if
            not (String.IsNullOrWhiteSpace baseName)
            && baseName <> "."
            && baseName <> ".."
        then
            baseName
        else
            normalizePropertyPrefix sib.PropertyPrefix

    let private formatLocalBuildProps (coreRoot: string) (siblings: struct (SiblingRepo * string) list) : string =
        let sb = StringBuilder ()
        sb.Append ("<Project><PropertyGroup>") |> ignore

        sb.Append ("<UseLocalRanvier>true</UseLocalRanvier>")
        |> ignore

        sb.Append ("<RanvierRoot>") |> ignore

        sb.Append (SecurityElement.Escape coreRoot)
        |> ignore

        sb.Append ("</RanvierRoot>") |> ignore

        for struct (sib, sibPath) in siblings do
            let basePrefix = normalizePropertyPrefix sib.PropertyPrefix
            sb.Append ("<UseLocal") |> ignore
            sb.Append (basePrefix) |> ignore
            sb.Append (">true</UseLocal") |> ignore
            sb.Append (basePrefix) |> ignore
            sb.Append ("><") |> ignore
            sb.Append (basePrefix) |> ignore
            sb.Append ("Root>") |> ignore

            sb.Append (SecurityElement.Escape sibPath)
            |> ignore

            sb.Append ("</") |> ignore
            sb.Append (basePrefix) |> ignore
            sb.Append ("Root>") |> ignore

        sb.Append ("</PropertyGroup></Project>") |> ignore
        sb.ToString ()

    let private formatPackagesBuildProps (siblings: SiblingRepo list) : string =
        let sb = StringBuilder ()

        sb.Append ("<Project><PropertyGroup><UseLocalRanvier>false</UseLocalRanvier>")
        |> ignore

        for sib in siblings do
            let basePrefix = normalizePropertyPrefix sib.PropertyPrefix
            sb.Append ("<UseLocal") |> ignore
            sb.Append (basePrefix) |> ignore
            sb.Append (">false</UseLocal") |> ignore
            sb.Append (basePrefix) |> ignore
            sb.Append (">") |> ignore

        sb.Append ("</PropertyGroup></Project>") |> ignore
        sb.ToString ()

    /// Reusable CLI options for Ranvier cohort packaging and publishing.
    module Opts =
        /// Sensitive NuGet API key option (<c>--nuget-key</c>, defaulting to <c>NUGET_API_KEY</c>).
        let nugetApiKey: Opt<string option> =
            Opt.stringOption "--nuget-key"
            |> Opt.defFromEnv "NUGET_API_KEY"
            |> Opt.sensitive
            |> Opt.description "NuGet API key for package publishing (defaults to NUGET_API_KEY; redacted in logs)"

        /// Dry-run publish flag (<c>--dry-publish</c>) skipping the remote NuGet upload step.
        let dryPublish: Opt<bool> =
            Opt.flag "--dry-publish"
            |> Opt.description "Build and pack without uploading packages"

    /// Composable Ranvier cohort stages for dual untraced/traced packing, NuGet pushing, and sibling switching.
    module Stages =
        /// Cleans stale <c>*.nupkg</c> artifacts in <c>OutputDir</c>, packs each project with <c>RanvierTrace=false</c> and <c>RanvierTrace=true</c>, and runs <c>.github/scripts/packages.cjs</c> when present.
        let packDual (config: PackDualConfig) : PlainStage =
            if isNull (box config) then
                raise (ArgumentNullException (nameof config))

            requireNonEmpty "config.Root" config.Root
            requireNonEmpty "config.OutputDir" config.OutputDir

            if isNull (box config.Projects) then
                raise (ArgumentNullException ("config.Projects"))

            if isNull (box config.ExternalCorePackages) then
                raise (ArgumentNullException ("config.ExternalCorePackages"))

            stage "pack untraced and traced packages" {
                workdir config.Root
                unsetEnv "MSBUILD_EXE_PATH"
                unsetEnv "MSBuildExtensionsPath"
                unsetEnv "MSBuildSDKsPath"
                unsetEnv "MSBuildLoadMicrosoftTargetsReadOnly"
                unsetEnv "MSBUILDENSURESTDOUTFORTASKPROCESSES"

                Proc.ofTask (fun _ ->
                    let outDir =
                        if Path.IsPathRooted config.OutputDir then
                            config.OutputDir
                        else
                            Path.Combine (config.Root, config.OutputDir)

                    if Directory.Exists outDir then
                        for file in Directory.GetFiles (outDir, "*.nupkg") do
                            File.Delete (file)

                        for file in Directory.GetFiles (outDir, "*.snupkg") do
                            File.Delete (file)

                    Task.FromResult (()))

                for project in config.Projects do
                    for traced in [ "false"; "true" ] do
                        stage $"pack {project} (trace={traced})" {
                            cmd $"dotnet pack {project} -c Release -p:RanvierTrace={traced} -m:1 -o {config.OutputDir}"
                        }

                let packagesScript = Path.Combine (config.Root, ".github", "scripts", "packages.cjs")

                stage "check package ids, versions, frameworks, trace builds and dependencies" {
                    whenReason (File.Exists packagesScript) ".github/scripts/packages.cjs not found"

                    let extraLibraries =
                        [ for p in config.Projects do
                              let norm = p.Replace ('\\', '/')

                              if not (norm.StartsWith ("src/", StringComparison.OrdinalIgnoreCase)) then
                                  p ]

                    let args =
                        [ ".github/scripts/packages.cjs"
                          config.OutputDir
                          "src"
                          if not (List.isEmpty extraLibraries) then
                              "--libraries"
                              yield! extraLibraries
                          if not (List.isEmpty config.ExternalCorePackages) then
                              "--external"
                              yield! config.ExternalCorePackages ]

                    Cmd.exec "node" args
                }
            }

        /// Pushes packages matching <c>Glob</c> to <c>SourceUrl</c> using caller-supplied API-key and dry-run inputs.
        let nugetPushWith (apiKeyOpt: Input<string option>) (dryPublishOpt: Input<bool>) (config: NugetPushConfig) : Stage =
            if isNull (box apiKeyOpt) then
                raise (ArgumentNullException (nameof apiKeyOpt))

            if isNull (box dryPublishOpt) then
                raise (ArgumentNullException (nameof dryPublishOpt))

            if isNull (box config) then
                raise (ArgumentNullException (nameof config))

            requireNonEmpty "config.Glob" config.Glob
            requireNonEmpty "config.SourceUrl" config.SourceUrl

            stage "publish" {
                let! key = apiKeyOpt
                and! dry = dryPublishOpt
                whenReason (not dry) "--dry-publish enabled"

                stage "push (requires NUGET_API_KEY or --nuget-key)" {
                    failIfSkipped
                    whenReason key.IsSome "NUGET_API_KEY or --nuget-key is required to push packages"

                    cmd $"dotnet nuget push {config.Glob} --source {config.SourceUrl} --skip-duplicate"
                    |> Cmd.secretOpt "--api-key" key
                }
            }

        /// Pushes packages matching <c>Glob</c> to <c>SourceUrl</c>, binding <see cref="P:Ranvier.Build.Recipes.Cohort.Opts.nugetApiKey"/> and <see cref="P:Ranvier.Build.Recipes.Cohort.Opts.dryPublish"/>.
        let nugetPush (config: NugetPushConfig) : Stage =
            nugetPushWith Opts.nugetApiKey Opts.dryPublish config

        /// Clones missing sibling checkouts, validates marker project files, and writes XML-escaped <c>Local.Build.props</c>.
        let devLocal (config: DevConfig) : Stage =
            if isNull (box config) then
                raise (ArgumentNullException (nameof config))

            requireNonEmpty "config.Root" config.Root
            requireNonEmpty "config.CoreRanvierRootDefault" config.CoreRanvierRootDefault

            if isNull (box config.ExtraSiblings) then
                raise (ArgumentNullException ("config.ExtraSiblings"))

            let defaultCorePath = Path.GetFullPath (Path.Combine (config.Root, config.CoreRanvierRootDefault))

            let ranvierRootOpt =
                Opt.string "--ranvier-root"
                |> Opt.def defaultCorePath
                |> Opt.description "Path to the sibling Ranvier repository"

            let extraOpts =
                config.ExtraSiblings
                |> Input.traverse (fun sib ->
                    let flag = normalizeFlagName sib.FlagName
                    requireNonEmpty "SiblingRepo.PropertyPrefix" sib.PropertyPrefix
                    requireNonEmpty "SiblingRepo.DefaultRelativePath" sib.DefaultRelativePath
                    requireNonEmpty "SiblingRepo.MarkerProject" sib.MarkerProject
                    let defPath = Path.GetFullPath (Path.Combine (config.Root, sib.DefaultRelativePath))

                    Opt.string flag
                    |> Opt.def defPath
                    |> Opt.description $"Path to the sibling {inferRepoName sib} repository"
                    |> Input.map (fun chosen -> sib, chosen))

            stage "configure sibling Ranvier checkouts" {
                workdir config.Root
                let! rawCore = ranvierRootOpt
                and! rawSiblings = extraOpts

                let resolvedCore = Path.GetFullPath (rawCore, config.Root)

                let resolvedSiblings = [ for sib, rawSib in rawSiblings -> struct (sib, Path.GetFullPath (rawSib, config.Root)) ]

                stage "clone Ranvier if missing" {
                    whenReason (not (Directory.Exists resolvedCore)) "checkout already exists"
                    cmd $"git clone https://github.com/ranvier-org/Ranvier.NET.git {resolvedCore}"
                }

                for struct (sib, resolvedSib) in resolvedSiblings do
                    let repoName = inferRepoName sib

                    stage $"clone {repoName} if missing" {
                        whenReason (not (Directory.Exists resolvedSib)) "checkout already exists"
                        cmd $"git clone https://github.com/ranvier-org/{repoName}.git {resolvedSib}"
                    }

                stage "write local configuration" {
                    proc {
                        let! validationResult =
                            Proc.ofTask (fun _ ->
                                let coreMarker = Path.Combine (resolvedCore, "src", "Ranvier", "Ranvier.fsproj")

                                if not (File.Exists coreMarker) then
                                    Task.FromResult (Error $"The path '{resolvedCore}' is not a Ranvier checkout (expected '{coreMarker}').")
                                else
                                    let mutable sibErr: string voption = ValueNone

                                    for struct (sib, resolvedSib) in resolvedSiblings do
                                        if sibErr.IsNone then
                                            let markerPath = Path.Combine (resolvedSib, sib.MarkerProject)

                                            if not (File.Exists markerPath) then
                                                let flag = normalizeFlagName sib.FlagName

                                                sibErr <-
                                                    ValueSome
                                                        $"The path '{resolvedSib}' passed to {flag} is missing marker project '{sib.MarkerProject}'."

                                    match sibErr with
                                    | ValueSome err -> Task.FromResult (Error err)
                                    | ValueNone ->
                                        let xml = formatLocalBuildProps resolvedCore resolvedSiblings
                                        File.WriteAllText (Path.Combine (config.Root, "Local.Build.props"), xml)
                                        Task.FromResult (Ok ()))

                        match validationResult with
                        | Ok () -> return ()
                        | Error msg -> return! Proc.fail msg
                    }
                }
            }

        /// Writes <c>Local.Build.props</c> disabling sibling local overrides (<c>UseLocalRanvier=false</c>).
        let devPackages (config: DevConfig) : PlainStage =
            if isNull (box config) then
                raise (ArgumentNullException (nameof config))

            requireNonEmpty "config.Root" config.Root

            if isNull (box config.ExtraSiblings) then
                raise (ArgumentNullException ("config.ExtraSiblings"))

            stage "configure published package dependencies" {
                workdir config.Root

                Proc.ofTask (fun _ ->
                    let xml = formatPackagesBuildProps config.ExtraSiblings
                    File.WriteAllText (Path.Combine (config.Root, "Local.Build.props"), xml)
                    Task.FromResult (()))
            }

    /// Ready-made Ranvier cohort subcommands.
    module Commands =
        /// Builds the <c>dev {setup,local,packages}</c> command group for switching between published packages and sibling checkouts.
        let dev (config: DevConfig) : Command =
            if isNull (box config) then
                raise (ArgumentNullException (nameof config))

            requireNonEmpty "config.Root" config.Root
            requireNonEmpty "config.Solution" config.Solution
            requireNonEmpty "config.CoreRanvierRootDefault" config.CoreRanvierRootDefault

            if isNull (box config.ExtraSiblings) then
                raise (ArgumentNullException ("config.ExtraSiblings"))

            let restoreStage = Dotnet.Stages.restore { Root = config.Root; Solution = config.Solution; IsolateTools = true }

            command "dev" {
                description "Set up dependencies and switch between published and sibling Ranvier references"
                workdir config.Root

                command "setup" {
                    description "Restore .NET tools and projects"
                    restoreStage
                }

                command "local" {
                    description "Clone sibling checkouts if missing and configure local project references"
                    Stages.devLocal config
                    restoreStage
                }

                command "packages" {
                    description "Switch back to pinned published Ranvier dependencies"
                    Stages.devPackages config
                    restoreStage
                }
            }
