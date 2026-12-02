namespace Ranvier.Build.Recipes

open System
open System.Collections.Generic
open System.IO
open System.Runtime.InteropServices
open System.Text
open System.Text.Json
open System.Threading.Tasks
open Ranvier.Build

/// Auto-opened record types for <see cref="T:Ranvier.Build.Recipes.Dotnet"/> recipes.
[<AutoOpen>]
module DotnetTypes =
    /// Host and directory-probing settings for deterministic NativeAOT <c>PATH</c> sanitization.
    type AotPathConfig =
        {
            /// <c>true</c> for Windows path separators (<c>;</c>), case-insensitive deduplication, and Visual Studio Installer probing; <c>false</c> for POSIX (<c>:</c>).
            IsWindows: bool
            /// Optional user profile root whose <c>.dotnet/tools</c> directory is preserved while scratch <c>.dotnet/tools</c> entries are stripped.
            UserProfile: string option
            /// Optional Visual Studio Installer directory (containing <c>vswhere.exe</c>) appended on Windows when present.
            VsInstallerDir: string option
            /// Predicate checking whether a candidate directory exists on disk.
            DirectoryExists: string -> bool
        }

    /// Configuration for restoring repository tools and a solution or project.
    type RestoreConfig =
        {
            /// Repository root directory containing <c>.config/dotnet-tools.json</c> and the solution.
            Root: string
            /// Solution (<c>.sln</c>, <c>.slnx</c>) or project path passed to <c>dotnet restore</c>.
            Solution: string
            /// <c>true</c> to restore each local tool in its own isolated manifest under <c>.config/.tool-restore/</c>; <c>false</c> to run standard <c>dotnet tool restore</c>.
            IsolateTools: bool
        }

    /// Configuration for building one or more .NET projects or solutions.
    type BuildConfig =
        {
            /// Project or solution paths built in declaration order.
            Projects: string list
            /// Extra arguments appended to each <c>dotnet build</c> invocation (for example <c>["-m:1"; "--no-restore"]</c>).
            ExtraArgs: string list
        }

    /// Configuration for formatting or checking F# source files with Fantomas in bounded argument batches.
    type FantomasConfig =
        {
            /// Repository root directory used as the working directory and default discovery root.
            Root: string
            /// Explicit relative or absolute file/directory targets; when empty (<c>[]</c>), discovers <c>*.fs</c> recursively under <c>Root</c>.
            Paths: string list
            /// Maximum rendered command-line length per <c>dotnet fantomas</c> batch (defaults to <c>24_000</c> when <c>&lt;= 0</c>).
            BatchMaxChars: int
        }

    /// Configuration for publishing and running a NativeAOT smoke executable.
    type AotSmokeConfig =
        {
            /// Project path (<c>.fsproj</c> or <c>.csproj</c>) published with <c>dotnet publish</c>.
            Project: string
            /// Output directory passed to <c>dotnet publish -o</c>.
            OutputDir: string
            /// Published executable base name (automatically suffixed with <c>.exe</c> on Windows when absent).
            ExecutableName: string
            /// Target runtime identifier (falls back to <c>RuntimeInformation.RuntimeIdentifier</c> when empty).
            Rid: string
        }

/// Standard .NET options, NativeAOT <c>PATH</c> hygiene, and composable build stages.
module Dotnet =
    /// Type alias for <see cref="T:Ranvier.Build.Recipes.DotnetTypes.AotPathConfig"/>.
    type AotPathConfig = DotnetTypes.AotPathConfig
    /// Type alias for <see cref="T:Ranvier.Build.Recipes.DotnetTypes.RestoreConfig"/>.
    type RestoreConfig = DotnetTypes.RestoreConfig
    /// Type alias for <see cref="T:Ranvier.Build.Recipes.DotnetTypes.BuildConfig"/>.
    type BuildConfig = DotnetTypes.BuildConfig
    /// Type alias for <see cref="T:Ranvier.Build.Recipes.DotnetTypes.FantomasConfig"/>.
    type FantomasConfig = DotnetTypes.FantomasConfig
    /// Type alias for <see cref="T:Ranvier.Build.Recipes.DotnetTypes.AotSmokeConfig"/>.
    type AotSmokeConfig = DotnetTypes.AotSmokeConfig

    /// Default per-invocation character ceiling for batched <c>dotnet fantomas</c> commands (<c>24_000</c>, well below Windows's <c>32,767</c>-character <c>CreateProcessW</c> limit).
    [<Literal>]
    let DefaultBatchMaxChars = 24_000

    /// Default Windows installation directory for <c>vswhere.exe</c>.
    [<Literal>]
    let DefaultVsInstallerDir = @"C:\Program Files (x86)\Microsoft Visual Studio\Installer"

    let private requireNonEmpty (paramName: string) (value: string) =
        if isNull value then
            raise (ArgumentNullException (paramName))

        if String.IsNullOrWhiteSpace value then
            raise (ArgumentException ("Value must not be empty or whitespace.", paramName))

    let private normalizePathEntry (isWindows: bool) (rawEntry: string) : string =
        if isNull rawEntry then
            ""
        else
            let trimmed = rawEntry.Trim().Trim('"').Trim()

            if trimmed.Length = 0 then
                ""
            else
                let sep = if isWindows then '\\' else '/'
                let alt = if isWindows then '/' else '\\'
                let replaced = trimmed.Replace (alt, sep)

                let isDriveRoot (s: string) =
                    isWindows
                    && s.Length = 3
                    && Char.IsLetter (s[0])
                    && s[1] = ':'
                    && s[2] = '\\'

                let isPosixRoot (s: string) =
                    not isWindows && s.Length = 1 && s[0] = '/'

                let mutable cur = replaced

                while cur.Length > 1
                      && cur[cur.Length - 1] = sep
                      && not (isDriveRoot cur)
                      && not (isPosixRoot cur) do
                    cur <- cur.Substring (0, cur.Length - 1)

                cur

    /// Sanitizes a raw <c>PATH</c> string according to an explicit <see cref="T:Ranvier.Build.Recipes.AotPathConfig"/> without mutating process environment variables.
    let sanitizeAotPathWith (config: AotPathConfig) (rawPath: string) : string =
        if isNull (box config) then
            raise (ArgumentNullException (nameof config))

        let pathSep = if config.IsWindows then ';' else ':'
        let dirSep = if config.IsWindows then '\\' else '/'

        let cmp =
            if config.IsWindows then
                StringComparer.OrdinalIgnoreCase
            else
                StringComparer.Ordinal

        let strCmp =
            if config.IsWindows then
                StringComparison.OrdinalIgnoreCase
            else
                StringComparison.Ordinal

        let toolsSuffix =
            string dirSep
            + ".dotnet"
            + string dirSep
            + "tools"

        let userToolsOpt =
            match config.UserProfile with
            | Some prof when not (String.IsNullOrWhiteSpace prof) ->
                let normProf = normalizePathEntry config.IsWindows prof
                ValueSome (normProf.TrimEnd (dirSep) + toolsSuffix)
            | _ -> ValueNone

        let seen = HashSet<string>(cmp)
        let kept = ResizeArray<string>()

        let parts =
            if isNull rawPath then
                Array.empty
            else
                rawPath.Split (pathSep)

        for i = 0 to parts.Length - 1 do
            let norm = normalizePathEntry config.IsWindows parts[i]

            if norm.Length > 0 then
                let isDotnetTools = norm.EndsWith (toolsSuffix, strCmp)

                let isScratchTools =
                    if not isDotnetTools then
                        false
                    else
                        match userToolsOpt with
                        | ValueSome userTools -> not (String.Equals (norm, userTools, strCmp))
                        | ValueNone -> true

                let isGitLinkerShadow =
                    config.IsWindows
                    && norm.EndsWith (@"\Git\usr\bin", StringComparison.OrdinalIgnoreCase)

                if
                    not isScratchTools
                    && not isGitLinkerShadow
                    && seen.Add (norm)
                then
                    kept.Add (norm)

        if config.IsWindows then
            match config.VsInstallerDir with
            | Some instDir when not (String.IsNullOrWhiteSpace instDir) ->
                let normInst = normalizePathEntry true instDir

                if
                    normInst.Length > 0
                    && config.DirectoryExists normInst
                    && seen.Add (normInst)
                then
                    kept.Add (normInst)
            | _ -> ()

        String.Join (string pathSep, kept)

    /// Sanitizes a <c>PATH</c> string for the current host platform, dropping scratch <c>.dotnet/tools</c> folders and Windows Git <c>usr\bin</c> linker shadows while appending the Visual Studio Installer directory when present.
    let sanitizedAotPath (rawPath: string) : string =
        let userProf =
            match
                Environment.GetEnvironmentVariable ("USERPROFILE")
                |> Option.ofObj
            with
            | Some p when not (String.IsNullOrWhiteSpace p) -> Some p
            | _ ->
                let special = Environment.GetFolderPath (Environment.SpecialFolder.UserProfile)

                if String.IsNullOrWhiteSpace special then
                    None
                else
                    Some special

        let cfg: AotPathConfig =
            { IsWindows = OperatingSystem.IsWindows ()
              UserProfile = userProf
              VsInstallerDir = Some DefaultVsInstallerDir
              DirectoryExists = Directory.Exists }

        sanitizeAotPathWith cfg rawPath

    let private tryReadManifestTools (manifestPath: string) : Result<struct (string * string) list, string> =
        try
            use doc = JsonDocument.Parse (File.ReadAllText (manifestPath))
            let mutable toolsElem = Unchecked.defaultof<JsonElement>

            if
                doc.RootElement.TryGetProperty ("tools", &toolsElem)
                && toolsElem.ValueKind = JsonValueKind.Object
            then
                let acc = ResizeArray<struct (string * string)>()

                for prop in toolsElem.EnumerateObject () do
                    acc.Add (struct (prop.Name, prop.Value.GetRawText ()))

                Ok (List.ofSeq acc)
            else
                Ok []
        with ex ->
            Error ex.Message

    let private writeIsolatedToolManifest (rootDir: string) (toolName: string) (rawRegistrationJson: string) : string =
        if
            String.IsNullOrWhiteSpace toolName
            || toolName.IndexOfAny ([| '/'; '\\' |]) >= 0
            || toolName.Contains ("..", StringComparison.Ordinal)
        then
            invalidArg (nameof toolName) $"Invalid dotnet tool manifest key '{toolName}'."

        let outDir = Path.Combine (rootDir, ".config", ".tool-restore")
        Directory.CreateDirectory (outDir) |> ignore
        let outFile = Path.Combine (outDir, $"{toolName}.json")

        use ms = new MemoryStream ()
        use writer = new Utf8JsonWriter (ms, JsonWriterOptions (Indented = true))
        writer.WriteStartObject ()
        writer.WriteNumber ("version", 1)
        writer.WriteBoolean ("isRoot", true)
        writer.WritePropertyName ("tools")
        writer.WriteStartObject ()
        writer.WritePropertyName (toolName)
        use regDoc = JsonDocument.Parse (rawRegistrationJson)
        regDoc.RootElement.WriteTo (writer)
        writer.WriteEndObject ()
        writer.WriteEndObject ()
        writer.Flush ()

        File.WriteAllBytes (outFile, ms.ToArray ())
        outFile

    let private isExcludedFantomasDir (rootFull: string) (dirFull: string) : bool =
        let name = Path.GetFileName (dirFull)

        if
            String.Equals (name, "obj", StringComparison.OrdinalIgnoreCase)
            || String.Equals (name, "bin", StringComparison.OrdinalIgnoreCase)
            || String.Equals (name, "dist", StringComparison.OrdinalIgnoreCase)
            || String.Equals (name, "artifacts", StringComparison.OrdinalIgnoreCase)
            || String.Equals (name, ".nacara", StringComparison.OrdinalIgnoreCase)
            || String.Equals (name, "node_modules", StringComparison.OrdinalIgnoreCase)
            || String.Equals (name, "fable_modules", StringComparison.OrdinalIgnoreCase)
            || String.Equals (name, ".git", StringComparison.OrdinalIgnoreCase)
            || String.Equals (name, ".superpowers", StringComparison.OrdinalIgnoreCase)
        then
            true
        elif String.Equals (name, "output", StringComparison.OrdinalIgnoreCase) then
            let rel = Path.GetRelativePath(rootFull, dirFull).Replace('\\', '/')

            String.Equals (rel, "docs/output", StringComparison.OrdinalIgnoreCase)
            || rel.EndsWith ("/docs/output", StringComparison.OrdinalIgnoreCase)
        else
            false

    let private hasExcludedAncestor (rootFull: string) (fileFull: string) : bool =
        let rel = Path.GetRelativePath(rootFull, fileFull).Replace('\\', '/')
        let segments = rel.Split ('/')
        let mutable excluded = false
        let mutable i = 0

        while i < segments.Length - 1 && not excluded do
            let seg = segments[i]

            if
                String.Equals (seg, "obj", StringComparison.OrdinalIgnoreCase)
                || String.Equals (seg, "bin", StringComparison.OrdinalIgnoreCase)
                || String.Equals (seg, "dist", StringComparison.OrdinalIgnoreCase)
                || String.Equals (seg, "artifacts", StringComparison.OrdinalIgnoreCase)
                || String.Equals (seg, ".nacara", StringComparison.OrdinalIgnoreCase)
                || String.Equals (seg, "node_modules", StringComparison.OrdinalIgnoreCase)
                || String.Equals (seg, "fable_modules", StringComparison.OrdinalIgnoreCase)
                || String.Equals (seg, ".git", StringComparison.OrdinalIgnoreCase)
                || String.Equals (seg, ".superpowers", StringComparison.OrdinalIgnoreCase)
            then
                excluded <- true
            elif
                i + 1 < segments.Length - 1
                && String.Equals (seg, "docs", StringComparison.OrdinalIgnoreCase)
                && String.Equals (segments[i + 1], "output", StringComparison.OrdinalIgnoreCase)
            then
                excluded <- true

            i <- i + 1

        excluded

    let private discoverFantomasFiles (rootDir: string) (paths: string list) : string list =
        if not (Directory.Exists rootDir) then
            []
        else
            let rootFull = Path.GetFullPath rootDir

            let seen =
                HashSet<string>(
                    if OperatingSystem.IsWindows () then
                        StringComparer.OrdinalIgnoreCase
                    else
                        StringComparer.Ordinal
                )

            let results = ResizeArray<string>()

            let addCandidateFile (fullFile: string) =
                if
                    fullFile.EndsWith (".fs", StringComparison.OrdinalIgnoreCase)
                    && not (hasExcludedAncestor rootFull fullFile)
                then
                    let rel = Path.GetRelativePath(rootFull, fullFile).Replace('\\', '/')

                    let formatted =
                        if
                            rel.StartsWith ("..", StringComparison.Ordinal)
                            || Path.IsPathRooted rel
                        then
                            fullFile
                        else
                            rel

                    if seen.Add (formatted) then
                        results.Add (formatted)

            let walkDirectory (startDir: string) =
                let stack = Stack<string>()
                stack.Push (startDir)

                while stack.Count > 0 do
                    let current = stack.Pop ()
                    let dirInfo = DirectoryInfo (current)

                    let isReparse =
                        try
                            (dirInfo.Attributes &&& FileAttributes.ReparsePoint)
                            <> enum 0
                        with _ ->
                            true

                    if dirInfo.Exists && not isReparse then
                        let files =
                            try
                                Directory.GetFiles (current, "*.fs")
                            with _ ->
                                Array.empty

                        for i = 0 to files.Length - 1 do
                            addCandidateFile files[i]

                        let subDirs =
                            try
                                Directory.GetDirectories (current)
                            with _ ->
                                Array.empty

                        for i = 0 to subDirs.Length - 1 do
                            let sub = subDirs[i]

                            if not (isExcludedFantomasDir rootFull sub) then
                                stack.Push (sub)

            if List.isEmpty paths then
                walkDirectory rootFull
            else
                for p in paths do
                    if not (String.IsNullOrWhiteSpace p) then
                        let fullTarget =
                            if Path.IsPathRooted p then
                                Path.GetFullPath p
                            else
                                Path.GetFullPath (Path.Combine (rootFull, p))

                        if File.Exists fullTarget then
                            addCandidateFile fullTarget
                        elif
                            Directory.Exists fullTarget
                            && not (isExcludedFantomasDir rootFull fullTarget)
                        then
                            walkDirectory fullTarget

            results.Sort (StringComparer.Ordinal)
            List.ofSeq results

    let private quotedTokenLength (token: string) : int =
        if token.Length = 0 then
            2
        else
            let mutable needsQuotes = false

            for i = 0 to token.Length - 1 do
                let c = token[i]

                if Char.IsWhiteSpace c || c = '"' || c = '\'' then
                    needsQuotes <- true

            if not needsQuotes then
                token.Length
            else
                let mutable extra = 2

                for i = 0 to token.Length - 1 do
                    if token[i] = '"' || token[i] = '\\' then
                        extra <- extra + 1

                token.Length + extra

    let private batchFantomasFiles (maxChars: int) (check: bool) (files: string list) : string list list =
        let budget = if maxChars <= 0 then DefaultBatchMaxChars else maxChars

        let baseLen =
            "dotnet fantomas".Length
            + (if check then " --check".Length else 0)

        let batches = ResizeArray<string list>()
        let current = ResizeArray<string>()
        let mutable curLen = baseLen

        for file in files do
            let cost = 1 + quotedTokenLength file

            if current.Count > 0 && curLen + cost > budget then
                batches.Add (List.ofSeq current)
                current.Clear ()
                current.Add (file)
                curLen <- baseLen + cost
            else
                current.Add (file)
                curLen <- curLen + cost

        if current.Count > 0 then
            batches.Add (List.ofSeq current)

        List.ofSeq batches

    /// Reusable CLI options for standard .NET build pipelines.
    module Opts =
        /// Build configuration option (<c>--configuration</c> / <c>-c</c>, <c>Debug</c> or <c>Release</c> case-insensitively, defaulting to <c>"Release"</c>).
        let configuration: Opt<string> =
            Opt.choicesIgnoreCase "--configuration" [ "Release", "Release"; "Debug", "Debug" ]
            |> Opt.alias "-c"
            |> Opt.def "Release"
            |> Opt.description "Build configuration (Debug or Release; default: Release)"

        /// Inner-loop fast-path flag (<c>--quick</c> / <c>-q</c>) skipping restore stages.
        let quick: Opt<bool> =
            Opt.flag "--quick"
            |> Opt.alias "-q"
            |> Opt.description "Skip tool and package restores for faster inner-loop runs"

        /// Flag (<c>--skip-tests</c>) skipping test execution stages.
        let skipTests: Opt<bool> =
            Opt.flag "--skip-tests"
            |> Opt.description "Skip running test suites"

        /// Flag (<c>--dry-format</c>) running Fantomas with <c>--check</c> without rewriting files.
        let dryFormat: Opt<bool> =
            Opt.flag "--dry-format"
            |> Opt.description "Check formatting without rewriting files"

        /// Flag (<c>--ci</c>) enabling continuous-integration execution behavior.
        let isCi: Opt<bool> =
            Opt.flag "--ci"
            |> Opt.description "Run in continuous integration mode"

    /// Composable .NET build, restore, formatting, test, and NativeAOT smoke stages.
    module Stages =
        /// Restores every entry in <c>.config/dotnet-tools.json</c> inside an isolated <c>.config/.tool-restore/&lt;tool&gt;.json</c> manifest without mutating disk during <c>--explain</c>.
        let restoreToolsIsolated (root: string) : PlainStage =
            requireNonEmpty (nameof root) root

            stage "restore tools in isolated SDK processes" {
                workdir root
                unsetEnv "MSBUILD_EXE_PATH"
                unsetEnv "MSBuildExtensionsPath"
                unsetEnv "MSBuildSDKsPath"
                unsetEnv "MSBuildLoadMicrosoftTargetsReadOnly"
                unsetEnv "MSBUILDENSURESTDOUTFORTASKPROCESSES"
                let manifestPath = Path.Combine (root, ".config", "dotnet-tools.json")
                whenReason (File.Exists manifestPath) ".config/dotnet-tools.json not found"

                match tryReadManifestTools manifestPath with
                | Error parseErr -> Proc.fail $"Failed to parse '{manifestPath}': {parseErr}"
                | Ok tools ->
                    for struct (toolName, rawRegistrationJson) in tools do
                        let isolatedManifestPath = Path.Combine (root, ".config", ".tool-restore", $"{toolName}.json")

                        stage $"restore {toolName}" {
                            Proc.ofTask (fun _ ->
                                writeIsolatedToolManifest root toolName rawRegistrationJson
                                |> ignore

                                Task.FromResult (()))

                            Cmd.exec "dotnet" [ "tool"; "restore"; "--tool-manifest"; isolatedManifestPath; "--verbosity"; "q" ]
                        }
            }

        /// Restores local .NET tools (isolated or shared) and the configured solution, skipped when <c>--quick</c> is set.
        let restore (config: RestoreConfig) : Stage =
            if isNull (box config) then
                raise (ArgumentNullException (nameof config))

            requireNonEmpty "config.Root" config.Root
            requireNonEmpty "config.Solution" config.Solution

            stage "restore" {
                workdir config.Root
                unsetEnv "MSBUILD_EXE_PATH"
                unsetEnv "MSBuildExtensionsPath"
                unsetEnv "MSBuildSDKsPath"
                unsetEnv "MSBuildLoadMicrosoftTargetsReadOnly"
                unsetEnv "MSBUILDENSURESTDOUTFORTASKPROCESSES"
                let! cfg = Opts.configuration

                if config.IsolateTools then
                    restoreToolsIsolated config.Root
                else
                    stage "restore tools" {
                        whenReason (File.Exists (Path.Combine (config.Root, ".config", "dotnet-tools.json"))) ".config/dotnet-tools.json not found"

                        cmd $"dotnet tool restore --verbosity q"
                    }

                stage "restore solution" { cmd $"dotnet restore {config.Solution} -p:Configuration={cfg}" }
            }
            |> Stage.whenNot Opts.quick "--quick enabled"

        /// Builds each configured project or solution in the active <c>--configuration</c> (<c>Release</c> by default).
        let build (config: BuildConfig) : Stage =
            if isNull (box config) then
                raise (ArgumentNullException (nameof config))

            if isNull (box config.Projects) then
                raise (ArgumentNullException ("config.Projects"))

            if isNull (box config.ExtraArgs) then
                raise (ArgumentNullException ("config.ExtraArgs"))

            stage "build" {
                unsetEnv "MSBUILD_EXE_PATH"
                unsetEnv "MSBuildExtensionsPath"
                unsetEnv "MSBuildSDKsPath"
                unsetEnv "MSBuildLoadMicrosoftTargetsReadOnly"
                unsetEnv "MSBUILDENSURESTDOUTFORTASKPROCESSES"
                let! cfg = Opts.configuration

                for project in config.Projects do
                    stage $"build {project}" { cmd $"dotnet build {project} -c {cfg} {config.ExtraArgs}" }
            }

        /// Runs each test project twice in <c>Release</c> configuration (<c>-m:1</c>): first untraced, then with <c>-p:RanvierTrace=true</c>.
        let testTracedAndUntraced (testProjects: string list) : PlainStage =
            if isNull (box testProjects) then
                raise (ArgumentNullException (nameof testProjects))

            stage "test the suite, untraced and traced" {
                unsetEnv "MSBUILD_EXE_PATH"
                unsetEnv "MSBuildExtensionsPath"
                unsetEnv "MSBuildSDKsPath"
                unsetEnv "MSBuildLoadMicrosoftTargetsReadOnly"
                unsetEnv "MSBUILDENSURESTDOUTFORTASKPROCESSES"

                for project in testProjects do
                    stage $"test {project} (untraced)" { cmd $"dotnet test {project} -c Release -m:1" }

                    stage $"test {project} (traced)" { cmd $"dotnet test {project} -c Release -m:1 -p:RanvierTrace=true" }
            }

        /// Runs <c>dotnet fantomas</c> in bounded command-line batches using a caller-supplied check-mode input.
        let fantomasWith (dryFormat: Input<bool>) (config: FantomasConfig) : Stage =
            if isNull (box dryFormat) then
                raise (ArgumentNullException (nameof dryFormat))

            if isNull (box config) then
                raise (ArgumentNullException (nameof config))

            requireNonEmpty "config.Root" config.Root

            if isNull (box config.Paths) then
                raise (ArgumentNullException ("config.Paths"))

            stage "format" {
                workdir config.Root
                unsetEnv "MSBUILD_EXE_PATH"
                unsetEnv "MSBuildExtensionsPath"
                unsetEnv "MSBuildSDKsPath"
                unsetEnv "MSBuildLoadMicrosoftTargetsReadOnly"
                unsetEnv "MSBUILDENSURESTDOUTFORTASKPROCESSES"
                let! check = dryFormat
                let files = discoverFantomasFiles config.Root config.Paths
                let batches = batchFantomasFiles config.BatchMaxChars check files

                for batch in batches do
                    let args =
                        if check then
                            "fantomas" :: "--check" :: batch
                        else
                            "fantomas" :: batch

                    Cmd.exec "dotnet" args
            }

        /// Runs <c>dotnet fantomas --check</c> in bounded command-line batches without registering <c>--dry-format</c>.
        let fantomasCheck (config: FantomasConfig) : PlainStage =
            if isNull (box config) then
                raise (ArgumentNullException (nameof config))

            requireNonEmpty "config.Root" config.Root

            if isNull (box config.Paths) then
                raise (ArgumentNullException ("config.Paths"))

            stage "format" {
                workdir config.Root
                unsetEnv "MSBUILD_EXE_PATH"
                unsetEnv "MSBuildExtensionsPath"
                unsetEnv "MSBuildSDKsPath"
                unsetEnv "MSBuildLoadMicrosoftTargetsReadOnly"
                unsetEnv "MSBUILDENSURESTDOUTFORTASKPROCESSES"
                let files = discoverFantomasFiles config.Root config.Paths
                let batches = batchFantomasFiles config.BatchMaxChars true files

                for batch in batches do
                    Cmd.exec "dotnet" ("fantomas" :: "--check" :: batch)
            }

        /// Runs <c>dotnet fantomas</c> in bounded command-line batches, binding <see cref="P:Ranvier.Build.Recipes.Dotnet.Opts.dryFormat"/> (<c>--dry-format</c> -> <c>--check</c>).
        let fantomas (config: FantomasConfig) : Stage =
            fantomasWith Opts.dryFormat config

        /// Publishes a NativeAOT smoke project for the target RID under sanitized child <c>PATH</c> and executes the compiled binary.
        let aotSmoke (config: AotSmokeConfig) : PlainStage =
            if isNull (box config) then
                raise (ArgumentNullException (nameof config))

            requireNonEmpty "config.Project" config.Project
            requireNonEmpty "config.OutputDir" config.OutputDir
            requireNonEmpty "config.ExecutableName" config.ExecutableName

            stage "publish and run the NativeAOT smoke test" {
                unsetEnv "MSBUILD_EXE_PATH"
                unsetEnv "MSBuildExtensionsPath"
                unsetEnv "MSBuildSDKsPath"
                unsetEnv "MSBuildLoadMicrosoftTargetsReadOnly"
                unsetEnv "MSBUILDENSURESTDOUTFORTASKPROCESSES"

                let effectiveRid =
                    if
                        isNull config.Rid
                        || String.IsNullOrWhiteSpace config.Rid
                    then
                        RuntimeInformation.RuntimeIdentifier
                    else
                        config.Rid

                let exeFileName =
                    if
                        OperatingSystem.IsWindows ()
                        && not (config.ExecutableName.EndsWith (".exe", StringComparison.OrdinalIgnoreCase))
                    then
                        config.ExecutableName + ".exe"
                    else
                        config.ExecutableName

                let hostPath =
                    Environment.GetEnvironmentVariable ("PATH")
                    |> Option.ofObj
                    |> Option.defaultValue ""

                env "PATH" (sanitizedAotPath hostPath)

                cmd $"dotnet publish {config.Project} -c Release -r {effectiveRid} -o {config.OutputDir}"

                if Path.IsPathRooted config.OutputDir then
                    Cmd.exec (Path.Combine (config.OutputDir, exeFileName)) []
                else
                    proc {
                        let! ctx = Proc.context

                        let resolvedExe = Path.GetFullPath (Path.Combine (ctx.WorkDir, config.OutputDir, exeFileName))

                        do! Proc.run (Cmd.exec resolvedExe [])
                    }
            }
