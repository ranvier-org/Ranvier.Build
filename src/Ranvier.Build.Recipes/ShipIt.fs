namespace Ranvier.Build.Recipes

open System
open System.Collections.Generic
open System.IO
open System.Text
open System.Text.Json
open System.Threading.Tasks
open Ranvier.Build

/// CRLF-safe EasyBuild.ShipIt changelog checks, options, stages, and commands.
module ShipIt =
    let private utf8NoBom = UTF8Encoding (encoderShouldEmitUTF8Identifier = false)

    let private requireNonEmpty (paramName: string) (value: string) =
        if isNull value then
            raise (ArgumentNullException (paramName))

        if String.IsNullOrWhiteSpace value then
            raise (ArgumentException ("Value must not be empty or whitespace.", paramName))

    let private isExcludedDir (dirName: string) : bool =
        String.Equals (dirName, ".git", StringComparison.OrdinalIgnoreCase)
        || String.Equals (dirName, "node_modules", StringComparison.OrdinalIgnoreCase)
        || String.Equals (dirName, "fable_modules", StringComparison.OrdinalIgnoreCase)
        || String.Equals (dirName, "bin", StringComparison.OrdinalIgnoreCase)
        || String.Equals (dirName, "obj", StringComparison.OrdinalIgnoreCase)
        || String.Equals (dirName, "artifacts", StringComparison.OrdinalIgnoreCase)
        || String.Equals (dirName, "dist", StringComparison.OrdinalIgnoreCase)
        || String.Equals (dirName, ".nacara", StringComparison.OrdinalIgnoreCase)
        || String.Equals (dirName, ".superpowers", StringComparison.OrdinalIgnoreCase)

    let private discoverChangelogFiles (rootFull: string) : string list =
        if not (Directory.Exists rootFull) then
            []
        else
            let found = ResizeArray<string>()
            let stack = Stack<string>()
            stack.Push (rootFull)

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
                            Directory.GetFiles (current)
                        with _ ->
                            Array.empty

                    for i = 0 to files.Length - 1 do
                        let f = files[i]

                        if String.Equals (Path.GetFileName (f), "CHANGELOG.md", StringComparison.OrdinalIgnoreCase) then
                            found.Add (f)

                    let subDirs =
                        try
                            Directory.GetDirectories (current)
                        with _ ->
                            Array.empty

                    for i = 0 to subDirs.Length - 1 do
                        let sub = subDirs[i]
                        let name = Path.GetFileName (sub)

                        if not (isExcludedDir name) then
                            stack.Push (sub)

            found.Sort (fun a b ->
                let relA = Path.GetRelativePath(rootFull, a).Replace('\\', '/')
                let relB = Path.GetRelativePath(rootFull, b).Replace('\\', '/')
                StringComparer.Ordinal.Compare (relA, relB))

            List.ofSeq found

    let private frontMatterHasCr (text: string) : bool =
        if
            text.StartsWith ("---\r\n", StringComparison.Ordinal)
            || String.Equals (text, "---\r", StringComparison.Ordinal)
        then
            true
        elif text.StartsWith ("---\n", StringComparison.Ordinal) then
            let mutable pos = 4
            let len = text.Length
            let mutable closed = false
            let mutable foundCr = false

            while pos < len && not closed && not foundCr do
                let nlIdx = text.IndexOf ('\n', pos)
                let lineEnd = if nlIdx < 0 then len else nlIdx

                if lineEnd > pos && text[lineEnd - 1] = '\r' then
                    foundCr <- true
                else
                    let span = text.AsSpan (pos, lineEnd - pos)

                    if span.SequenceEqual ("---".AsSpan()) then
                        closed <- true

                    pos <- if nlIdx < 0 then len else nlIdx + 1

            foundCr
        else
            false

    /// Scans all <c>CHANGELOG.md</c> files under a repository root for <c>\r\n</c> YAML front matter, either failing with an actionable diagnostic or normalizing line endings to <c>\n</c> while preserving UTF-8 content and BOM presence.
    let checkChangelogsLf (root: string) (normalize: bool) : Result<string list, string> =
        requireNonEmpty (nameof root) root

        if not (Directory.Exists root) then
            Ok []
        else
            let rootFull = Path.GetFullPath root
            let files = discoverChangelogFiles rootFull
            let inspected = ResizeArray<string>(files.Length)
            let offending = ResizeArray<string>()

            for fullPath in files do
                let rel = Path.GetRelativePath(rootFull, fullPath).Replace('\\', '/')
                inspected.Add (rel)
                let rawBytes = File.ReadAllBytes (fullPath)

                let hasBom =
                    rawBytes.Length >= 3
                    && rawBytes[0] = 0xEFuy
                    && rawBytes[1] = 0xBBuy
                    && rawBytes[2] = 0xBFuy

                let offset = if hasBom then 3 else 0
                let text = utf8NoBom.GetString (rawBytes, offset, rawBytes.Length - offset)

                if frontMatterHasCr text then
                    if normalize then
                        let normalizedText = text.Replace("\r\n", "\n").Replace("\r", "\n")
                        let bodyBytes = utf8NoBom.GetBytes (normalizedText)

                        let finalBytes =
                            if not hasBom then
                                bodyBytes
                            else
                                let withBom = Array.zeroCreate<byte>(3 + bodyBytes.Length)
                                withBom[0] <- 0xEFuy
                                withBom[1] <- 0xBBuy
                                withBom[2] <- 0xBFuy
                                Buffer.BlockCopy (bodyBytes, 0, withBom, 3, bodyBytes.Length)
                                withBom

                        File.WriteAllBytes (fullPath, finalBytes)
                    else
                        offending.Add (rel)

            if offending.Count > 0 then
                let joined = String.Join (", ", offending)

                Error
                    $"CRLF line endings detected in YAML front matter of: {joined}. EasyBuild.ShipIt ignores CRLF front matter and resets versions to 0.1.0; convert changelogs to LF or pass --normalize-lf."
            else
                Ok (List.ofSeq inspected)

    type private ReleaseInputs =
        { AllowBranches: string list
          PreRelease: string option
          RemoteHostname: string option
          RemoteOwner: string option
          RemoteRepo: string option
          SkipInvalidCommit: bool
          SkipMergeCommit: bool
          DryRun: bool
          NormalizeLf: bool }

    let private buildReleaseArgs (mode: string) (inputs: ReleaseInputs) : string list =
        [ "--mode"
          mode
          for branch in inputs.AllowBranches do
              if not (String.IsNullOrWhiteSpace branch) then
                  "--allow-branch"
                  branch
          match inputs.PreRelease with
          | Some prefix when not (String.IsNullOrWhiteSpace prefix) ->
              "--pre-release"
              prefix
          | _ -> ()
          match inputs.RemoteHostname with
          | Some host when not (String.IsNullOrWhiteSpace host) ->
              "--remote-hostname"
              host
          | _ -> ()
          match inputs.RemoteOwner with
          | Some owner when not (String.IsNullOrWhiteSpace owner) ->
              "--remote-owner"
              owner
          | _ -> ()
          match inputs.RemoteRepo with
          | Some repo when not (String.IsNullOrWhiteSpace repo) ->
              "--remote-repo"
              repo
          | _ -> ()
          if inputs.SkipInvalidCommit then
              "--skip-invalid-commit"
          if inputs.SkipMergeCommit then
              "--skip-merge-commit"
          if inputs.DryRun then
              "--dry-run" ]

    let private verifyChangelogsStage (root: string) (normalize: bool) : PlainStage =
        stage "verify changelog LF line endings" {
            proc {
                let! checkResult = Proc.ofTask (fun _ -> Task.FromResult (checkChangelogsLf root normalize))

                match checkResult with
                | Ok _ -> return ()
                | Error msg -> return! Proc.fail msg
            }
        }

    let private isShipItRegistered (manifestPath: string) : bool =
        if not (File.Exists manifestPath) then
            false
        else
            try
                use doc = JsonDocument.Parse (File.ReadAllText (manifestPath))
                let mutable toolsObj = Unchecked.defaultof<JsonElement>

                if
                    doc.RootElement.TryGetProperty ("tools", &toolsObj)
                    && toolsObj.ValueKind = JsonValueKind.Object
                then
                    let mutable found = false

                    for prop in toolsObj.EnumerateObject () do
                        if String.Equals (prop.Name, "easybuild.shipit", StringComparison.OrdinalIgnoreCase) then
                            found <- true

                    found
                else
                    false
            with _ ->
                false

    let private isTopLevelUpdatersKey (line: string) : bool =
        if
            line.Length = 0
            || line[0] = ' '
            || line[0] = '\t'
            || line[0] = '#'
        then
            false
        else
            let commentIdx = line.IndexOf ('#')

            let codePart =
                (if commentIdx >= 0 then
                     line.Substring (0, commentIdx)
                 else
                     line)
                    .TrimEnd()

            String.Equals (codePart, "updaters:", StringComparison.Ordinal)

    let private isTopLevelYamlLine (line: string) : bool =
        line.Length > 0
        && line[0] <> ' '
        && line[0] <> '\t'
        && line[0] <> '#'

    let private frontMatterHasUpdaterFile (fmLines: ResizeArray<string>) (relProj: string) : bool =
        let plainTarget = $"file: {relProj}"
        let doubleQuoted = $"file: \"{relProj}\""
        let singleQuoted = $"file: '{relProj}'"
        let mutable found = false
        let mutable i = 0

        while i < fmLines.Count && not found do
            let trimmed = fmLines[i].Trim()

            if
                not (trimmed.StartsWith ('#'))
                && (String.Equals (trimmed, plainTarget, StringComparison.Ordinal)
                    || String.Equals (trimmed, doubleQuoted, StringComparison.Ordinal)
                    || String.Equals (trimmed, singleQuoted, StringComparison.Ordinal))
            then
                found <- true

            i <- i + 1

        found

    let private trySplitFrontMatter (normalizedExisting: string) : struct (ResizeArray<string> * string * bool) voption =
        if not (normalizedExisting.StartsWith ("---\n", StringComparison.Ordinal)) then
            ValueNone
        else
            let fmLines = ResizeArray<string>()
            let len = normalizedExisting.Length
            let mutable pos = 4
            let mutable closedAfterFence = -1
            let mutable fenceHadNewline = false

            while pos <= len && closedAfterFence < 0 do
                if pos = len then
                    pos <- len + 1
                else
                    let nlIdx = normalizedExisting.IndexOf ('\n', pos)
                    let lineEnd = if nlIdx < 0 then len else nlIdx
                    let span = normalizedExisting.AsSpan (pos, lineEnd - pos)

                    if span.SequenceEqual ("---".AsSpan()) then
                        fenceHadNewline <- (nlIdx >= 0)
                        closedAfterFence <- if nlIdx < 0 then len else nlIdx + 1
                    else
                        fmLines.Add (normalizedExisting.Substring (pos, lineEnd - pos))
                        pos <- if nlIdx < 0 then len + 1 else nlIdx + 1

            if closedAfterFence < 0 then
                ValueNone
            else
                let rest = normalizedExisting.Substring (closedAfterFence)
                ValueSome (struct (fmLines, rest, fenceHadNewline))

    let private writeUtf8PreservingBom (path: string) (hasBom: bool) (content: string) : unit =
        let bodyBytes = utf8NoBom.GetBytes (content)

        let outBytes =
            if not hasBom then
                bodyBytes
            else
                let b = Array.zeroCreate<byte>(3 + bodyBytes.Length)
                b[0] <- 0xEFuy
                b[1] <- 0xBBuy
                b[2] <- 0xBFuy
                Buffer.BlockCopy (bodyBytes, 0, b, 3, bodyBytes.Length)
                b

        File.WriteAllBytes (path, outBytes)

    let private configureProjectUpdaters (root: string) (changelogRelOrAbs: string) (projects: string list) : Result<unit, string> =
        if List.isEmpty projects then
            Error "At least one --project path is required."
        else
            let rootFull = Path.GetFullPath root
            let changelogFull = Path.GetFullPath (changelogRelOrAbs, rootFull)

            let changelogDir =
                match
                    Path.GetDirectoryName changelogFull
                    |> Option.ofObj
                with
                | Some d when d.Length > 0 -> d
                | _ -> rootFull

            Directory.CreateDirectory (changelogDir) |> ignore

            let relProjects = ResizeArray<string>()

            for proj in projects do
                let projFull = Path.GetFullPath (proj, rootFull)
                let rel = Path.GetRelativePath(changelogDir, projFull).Replace('\\', '/')
                relProjects.Add (rel)

            if not (File.Exists changelogFull) then
                let sb = StringBuilder ()
                sb.Append ("---\n") |> ignore
                sb.Append ("updaters:\n") |> ignore

                for relProj in relProjects do
                    sb.Append ("  - xml:\n") |> ignore
                    sb.Append ("      file: ") |> ignore
                    sb.Append (relProj) |> ignore

                    sb.Append ("\n      selector: /Project/PropertyGroup/Version\n")
                    |> ignore

                sb.Append ("---\n\n# Changelog\n") |> ignore
                File.WriteAllBytes (changelogFull, utf8NoBom.GetBytes (sb.ToString ()))
                Ok ()
            else
                let rawBytes = File.ReadAllBytes (changelogFull)

                let hasBom =
                    rawBytes.Length >= 3
                    && rawBytes[0] = 0xEFuy
                    && rawBytes[1] = 0xBBuy
                    && rawBytes[2] = 0xBFuy

                let offset = if hasBom then 3 else 0

                let existing = utf8NoBom.GetString(rawBytes, offset, rawBytes.Length - offset).Replace("\r\n", "\n").Replace("\r", "\n")

                let parsedFmOpt = trySplitFrontMatter existing

                let missingEntries =
                    match parsedFmOpt with
                    | ValueSome (struct (fmLines, _, _)) ->
                        [ for relProj in relProjects do
                              if not (frontMatterHasUpdaterFile fmLines relProj) then
                                  relProj ]
                    | ValueNone -> List.ofSeq relProjects

                if List.isEmpty missingEntries then
                    // Ensure LF normalization if the file previously held CRs
                    writeUtf8PreservingBom changelogFull hasBom existing
                    Ok ()
                else
                    let newItemLines = ResizeArray<string>(missingEntries.Length * 3)

                    for relProj in missingEntries do
                        newItemLines.Add ("  - xml:")
                        newItemLines.Add ($"      file: {relProj}")
                        newItemLines.Add ("      selector: /Project/PropertyGroup/Version")

                    let updated =
                        match parsedFmOpt with
                        | ValueNone ->
                            let sb = StringBuilder ()
                            sb.Append ("---\nupdaters:\n") |> ignore

                            for itemLine in newItemLines do
                                sb.Append (itemLine) |> ignore
                                sb.Append ('\n') |> ignore

                            sb.Append ("---\n\n") |> ignore
                            sb.Append (existing) |> ignore
                            sb.ToString ()
                        | ValueSome (struct (fmLines, rest, _fenceHadNewline)) ->
                            let mutable updatersIdx = -1
                            let mutable i = 0

                            while i < fmLines.Count && updatersIdx < 0 do
                                if isTopLevelUpdatersKey fmLines[i] then
                                    updatersIdx <- i

                                i <- i + 1

                            if updatersIdx >= 0 then
                                let mutable scanIdx = updatersIdx + 1

                                while scanIdx < fmLines.Count
                                      && not (isTopLevelYamlLine fmLines[scanIdx]) do
                                    scanIdx <- scanIdx + 1

                                let mutable lastContentIdx = updatersIdx
                                let mutable k = updatersIdx + 1

                                while k < scanIdx do
                                    if not (String.IsNullOrWhiteSpace fmLines[k]) then
                                        lastContentIdx <- k

                                    k <- k + 1

                                fmLines.InsertRange (lastContentIdx + 1, newItemLines)
                            else
                                while fmLines.Count > 0
                                      && String.IsNullOrWhiteSpace fmLines[fmLines.Count - 1] do
                                    fmLines.RemoveAt (fmLines.Count - 1)

                                fmLines.Add ("updaters:")
                                fmLines.AddRange (newItemLines)

                            let sb = StringBuilder ()
                            sb.Append ("---\n") |> ignore

                            for line in fmLines do
                                sb.Append (line) |> ignore
                                sb.Append ('\n') |> ignore

                            sb.Append ("---\n") |> ignore
                            sb.Append (rest) |> ignore
                            sb.ToString ()

                    writeUtf8PreservingBom changelogFull hasBom updated
                    Ok ()

    /// Reusable CLI options for EasyBuild.ShipIt workflows.
    module Opts =
        /// Allowed release branches (<c>--allow-branch</c>).
        let allowBranches: Opt<string list> =
            Opt.strings "--allow-branch"
            |> Opt.description "Branches allowed for changelog generation (defaults to main when omitted)"

        /// ShipIt release mode (<c>--mode</c>: <c>pull-request</c>, <c>local</c>, or <c>push</c>; defaults to <c>"pull-request"</c>).
        let mode: Opt<string> =
            Opt.choicesIgnoreCase "--mode" [ "pull-request", "pull-request"; "local", "local"; "push", "push" ]
            |> Opt.def "pull-request"
            |> Opt.description "ShipIt operation mode (local, pull-request, or push; default: pull-request)"

        /// Optional prerelease version prefix (<c>--pre-release</c>, for example <c>"beta"</c>).
        let preRelease: Opt<string option> =
            Opt.stringOption "--pre-release"
            |> Opt.description "Generate a pre-release version with the specified prefix (for example beta)"

        /// Optional Git remote hostname override (<c>--remote-hostname</c>).
        let remoteHostname: Opt<string option> =
            Opt.stringOption "--remote-hostname"
            |> Opt.description "Git remote hostname override (for example github.com)"

        /// Optional Git remote owner/organization override (<c>--remote-owner</c>).
        let remoteOwner: Opt<string option> =
            Opt.stringOption "--remote-owner"
            |> Opt.description "Git remote owner or organization name override"

        /// Optional Git remote repository name override (<c>--remote-repo</c>).
        let remoteRepo: Opt<string option> =
            Opt.stringOption "--remote-repo"
            |> Opt.description "Git remote repository name override"

        /// Skips invalid conventional commits instead of failing (<c>--skip-invalid-commit</c>).
        let skipInvalidCommit: Opt<bool> =
            Opt.flag "--skip-invalid-commit"
            |> Opt.description "Skip invalid commits instead of failing"

        /// Skips merge commits starting with <c>Merge </c> (<c>--skip-merge-commit</c>).
        let skipMergeCommit: Opt<bool> =
            Opt.flag "--skip-merge-commit"
            |> Opt.description "Skip merge commits when generating changelogs"

        /// Previews release changes without modifying files or opening pull requests (<c>--dry-run</c>).
        let dryRun: Opt<bool> =
            Opt.flag "--dry-run"
            |> Opt.description "Preview release changes without applying them"

        /// Normalizes CRLF <c>CHANGELOG.md</c> YAML front matter to LF before running ShipIt (<c>--normalize-lf</c>).
        let normalizeLf: Opt<bool> =
            Opt.flag "--normalize-lf"
            |> Opt.description "Convert CRLF changelog front matter to LF before invoking EasyBuild.ShipIt"

        /// Sensitive GitHub authentication token (<c>--token</c>, defaulting to <c>GITHUB_TOKEN</c> and masked as <c>***</c>).
        let githubToken: Opt<string option> =
            Opt.stringOption "--token"
            |> Opt.defFromEnv "GITHUB_TOKEN"
            |> Opt.sensitive
            |> Opt.description "GitHub token for authentication (defaults to GITHUB_TOKEN; redacted in logs)"

        /// Local tool version installed by <c>shipit setup</c> when unregistered (<c>--tool-version</c>, default <c>"3.3.0"</c>).
        let toolVersion: Opt<string> =
            Opt.string "--tool-version"
            |> Opt.def "3.3.0"
            |> Opt.description "EasyBuild.ShipIt tool version to install when unregistered (default: 3.3.0)"

        /// Applies organization-level GitHub Actions permissions in <c>shipit init github</c> (<c>--org</c>).
        let org: Opt<bool> =
            Opt.flag "--org"
            |> Opt.description "Also configure GitHub Actions pull-request permissions at the organization level"

    let private releaseInputsBundle: Input<ReleaseInputs> =
        let targetBundle =
            input {
                let! allowBranches = Opts.allowBranches
                and! preRelease = Opts.preRelease
                and! remoteHostname = Opts.remoteHostname
                return struct (allowBranches, preRelease, remoteHostname)
            }

        let remoteBundle =
            input {
                let! remoteOwner = Opts.remoteOwner
                and! remoteRepo = Opts.remoteRepo
                and! skipInvalidCommit = Opts.skipInvalidCommit
                return struct (remoteOwner, remoteRepo, skipInvalidCommit)
            }

        let flagsBundle =
            input {
                let! skipMergeCommit = Opts.skipMergeCommit
                and! dryRun = Opts.dryRun
                and! normalizeLf = Opts.normalizeLf
                return struct (skipMergeCommit, dryRun, normalizeLf)
            }

        input {
            let! struct (allowBranches, preRelease, remoteHostname) = targetBundle
            and! struct (remoteOwner, remoteRepo, skipInvalidCommit) = remoteBundle
            and! struct (skipMergeCommit, dryRun, normalizeLf) = flagsBundle

            return
                { AllowBranches = allowBranches
                  PreRelease = preRelease
                  RemoteHostname = remoteHostname
                  RemoteOwner = remoteOwner
                  RemoteRepo = remoteRepo
                  SkipInvalidCommit = skipInvalidCommit
                  SkipMergeCommit = skipMergeCommit
                  DryRun = dryRun
                  NormalizeLf = normalizeLf }
        }

    /// Composable EasyBuild.ShipIt stages with CRLF front-matter protection.
    module Stages =
        /// Runs <see cref="M:Ranvier.Build.Recipes.ShipIt.checkChangelogsLf"/> before invoking <c>&lt;dotnetExecutable&gt; shipit --mode local</c>.
        let bumpLocalWithDotnet (dotnetExecutable: string) (root: string) : Stage =
            requireNonEmpty (nameof dotnetExecutable) dotnetExecutable
            requireNonEmpty (nameof root) root

            stage "bump" {
                workdir root
                let! rel = releaseInputsBundle

                verifyChangelogsStage root rel.NormalizeLf

                stage "shipit local" { Cmd.exec dotnetExecutable ("shipit" :: buildReleaseArgs "local" rel) }
            }

        /// Runs <see cref="M:Ranvier.Build.Recipes.ShipIt.checkChangelogsLf"/> before invoking <c>dotnet shipit --mode local</c>, blocking CRLF front matter unless <c>--normalize-lf</c> is set.
        let bumpLocal (root: string) : Stage =
            bumpLocalWithDotnet "dotnet" root

    /// Ready-made <c>shipit</c> command hierarchy (<c>bump</c>, <c>generate</c>, <c>github</c>, <c>setup</c>, and <c>init {project,changelog,workflows,github}</c>).
    module Commands =
        /// Builds the <c>shipit</c> command group using an explicit <c>dotnet</c> launcher executable.
        let shipitWithDotnet (dotnetExecutable: string) (root: string) : Command =
            requireNonEmpty (nameof dotnetExecutable) dotnetExecutable
            requireNonEmpty (nameof root) root

            let generateStage =
                stage "shipit generate" {
                    workdir root
                    let! mode = Opts.mode
                    and! rel = releaseInputsBundle

                    verifyChangelogsStage root rel.NormalizeLf

                    stage "run shipit" { Cmd.exec dotnetExecutable ("shipit" :: buildReleaseArgs mode rel) }
                }

            let githubStage =
                stage "shipit github" {
                    workdir root
                    let! mode = Opts.mode
                    and! rel = releaseInputsBundle
                    and! token = Opts.githubToken

                    verifyChangelogsStage root rel.NormalizeLf

                    stage "run shipit github" {
                        Cmd.exec dotnetExecutable ("shipit" :: "github" :: buildReleaseArgs mode rel)
                        |> Cmd.secretOpt "--token" token
                    }
                }

            let setupStage =
                stage "shipit setup" {
                    workdir root
                    let! version = Opts.toolVersion
                    let manifestPath = Path.Combine (root, ".config", "dotnet-tools.json")

                    stage "ensure local tool manifest" {
                        whenReason (not (File.Exists manifestPath)) ".config/dotnet-tools.json already exists"
                        Cmd.exec dotnetExecutable [ "new"; "tool-manifest" ]
                    }

                    stage "register EasyBuild.ShipIt" {
                        whenReason (not (isShipItRegistered manifestPath)) "easybuild.shipit already registered"

                        Cmd.exec dotnetExecutable [ "tool"; "install"; "EasyBuild.ShipIt"; "--version"; version; "--local" ]
                    }

                    Dotnet.Stages.restoreToolsIsolated root
                }

            let changelogOpt =
                Opt.string "--changelog"
                |> Opt.def "CHANGELOG.md"
                |> Opt.description "Path to CHANGELOG.md relative to the repository root"

            let projectsOpt =
                Opt.strings "--project"
                |> Opt.validate (fun xs ->
                    if List.isEmpty xs then
                        Error "Specify at least one project via --project."
                    else
                        Ok ())
                |> Opt.description "Project file(s) whose <Version> should be updated by this changelog"

            let changelogPathArg =
                Arg.stringOption "path"
                |> Arg.description "Optional path where CHANGELOG.md should be created (defaults to CHANGELOG.md)"

            command "shipit" {
                description "Automate conventional-commit changelogs and release pull requests via EasyBuild.ShipIt"
                workdir root

                command "bump" {
                    description "Calculate and apply release versions locally with CRLF changelog guard"
                    Stages.bumpLocalWithDotnet dotnetExecutable root
                }

                command "generate" {
                    description "Generate changelogs and apply configured updaters"
                    generateStage
                }

                command "github" {
                    description "Publish release changes or pull requests to GitHub"
                    githubStage
                }

                command "setup" {
                    description "Ensure a local tool manifest exists, register EasyBuild.ShipIt, and restore tools"
                    setupStage
                }

                command "init" {
                    description "Initialize ShipIt changelogs, project updaters, workflows, or GitHub settings"

                    command "project" {
                        description "Create or update a changelog with XML <Version> project updaters"

                        stage "configure project updaters" {
                            workdir root
                            let! changelogPath = changelogOpt
                            and! projects = projectsOpt

                            proc {
                                let! result = Proc.ofTask (fun _ -> Task.FromResult (configureProjectUpdaters root changelogPath projects))

                                match result with
                                | Ok () -> return ()
                                | Error msg -> return! Proc.fail msg
                            }
                        }
                    }

                    command "changelog" {
                        description "Create a minimal CHANGELOG.md template"

                        stage "init changelog" {
                            workdir root
                            let! pathOpt = changelogPathArg

                            let args =
                                match pathOpt with
                                | Some p when not (String.IsNullOrWhiteSpace p) -> [ "shipit"; "init"; "changelog"; p ]
                                | _ -> [ "shipit"; "init"; "changelog" ]

                            Cmd.exec dotnetExecutable args
                        }
                    }

                    command "workflows" {
                        description "Create recommended GitHub Actions workflows without overwriting existing files"

                        stage "init workflows" {
                            workdir root
                            Cmd.exec dotnetExecutable [ "shipit"; "init"; "workflows" ]
                        }
                    }

                    command "github" {
                        description "Apply or preview recommended GitHub repository settings"

                        stage "init github" {
                            workdir root
                            let! includeOrg = Opts.org
                            and! dry = Opts.dryRun

                            let args =
                                [ "shipit"
                                  "init"
                                  "github"
                                  if includeOrg then
                                      "--org"
                                  if dry then
                                      "--dry-run" ]

                            Cmd.exec dotnetExecutable args
                        }
                    }
                }
            }

        /// Builds the <c>shipit</c> command group (<c>bump</c>, <c>generate</c>, <c>github</c>, <c>setup</c>, and <c>init {project,changelog,workflows,github}</c>).
        let shipit (root: string) : Command =
            shipitWithDotnet "dotnet" root
