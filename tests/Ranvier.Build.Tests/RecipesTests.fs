module Ranvier.Build.Tests.RecipesTests

open System
open System.IO
open System.Runtime.InteropServices
open System.Text
open System.Text.Json
open System.Xml.Linq
open Expecto
open Ranvier.Build
open Ranvier.Build.Recipes
open Ranvier.Build.Wire

let private withTempDir (prefix: string) (action: string -> unit) : unit =
    let dir = Path.Combine (Path.GetTempPath (), $"ranvier-recipes-{prefix}-{Guid.NewGuid ():N}")
    Directory.CreateDirectory (dir) |> ignore

    try
        action dir
    finally
        if Directory.Exists dir then
            try
                Directory.Delete (dir, true)
            with _ ->
                ()

let private invokeCapture (app: CliApp) (args: string list) : RunResult * string * string =
    use outWriter = new StringWriter ()
    use errWriter = new StringWriter ()
    let envReader key =
        if String.Equals (key, "RANVIER_BUILD_DISABLE_AI", StringComparison.OrdinalIgnoreCase) then
            Some "1"
        elif String.Equals (key, "NUGET_API_KEY", StringComparison.OrdinalIgnoreCase) then
            None
        elif String.Equals (key, "GITHUB_TOKEN", StringComparison.OrdinalIgnoreCase) then
            None
        else
            Environment.GetEnvironmentVariable key
            |> Option.ofObj

    let res = app.Invoke (args, output = outWriter, error = errWriter, envReader = envReader)
    res, outWriter.ToString (), errWriter.ToString ()

let rec private collectAllCommands (stages: StageExplainDoc list) : string list =
    [ for stg in stages do
          yield! stg.Commands
          yield! collectAllCommands stg.Nested ]

// BEGIN_DAG_PARITY
module private DagParityBuild =
    let create (root: string) : CliApp =
        let library = "src/Ranvier.Dag/Ranvier.Dag.fsproj"
        let unitTests = "tests/Ranvier.Dag.Tests/Ranvier.Dag.Tests.fsproj"
        let groupOpt =
            Opt.choices "--group" [ "all", "all"; "dotnet", "dotnet"; "aot", "aot" ]
            |> Opt.def "all"
            |> Opt.description "Checks to run: all, or a single group (default: all)"
        let restore = Dotnet.Stages.restore { Root = root; Solution = "Ranvier.Dag.slnx"; IsolateTools = true }
        let build = Dotnet.Stages.build { Projects = [ library; unitTests ]; ExtraArgs = [ "-m:1"; "--no-restore" ] }
        let formatSpec: Dotnet.FantomasConfig = { Root = root; Paths = []; BatchMaxChars = 24_000 }
        let pack =
            Cohort.Stages.packDual { Root = root; Projects = [ library ]; OutputDir = "bin"; ExternalCorePackages = [ "Ranvier" ] }
        let checks (group: Input<string>) =
            stage "checks" {
                let! g = group
                stage "dotnet" {
                    when' (g = "all" || g = "dotnet")
                    Dotnet.Stages.testTracedAndUntraced [ unitTests ]
                }
                stage "aot" {
                    when' (g = "all" || g = "aot")
                    Dotnet.Stages.aotSmoke
                        { Project = "tests/Ranvier.Dag.AotSmoke/Ranvier.Dag.AotSmoke.fsproj"
                          OutputDir = "artifacts/aot"
                          ExecutableName = "Ranvier.Dag.AotSmoke"
                          Rid = RuntimeInformation.RuntimeIdentifier }
                }
            }
            |> Stage.whenNot Dotnet.Opts.skipTests "--skip-tests enabled"

        cli {
            cliName "build.fsx"
            description "Ranvier.Dag development, validation and releases"
            workdir root
            command "tools" {
                description "Restore pinned tools individually"
                Dotnet.Stages.restoreToolsIsolated root
            }
            Cohort.Commands.dev { Root = root; Solution = "Ranvier.Dag.slnx"; CoreRanvierRootDefault = "../Ranvier"; ExtraSiblings = [] }
            command "build" {
                description "Build the library and the test project"
                restore
                build
            }
            command "test" {
                alias "tests"
                description "Run the checks; --group selects a CI shard (default: all)"
                restore
                build
                checks groupOpt
            }
            command "ci" {
                description "Run the CI gates locally and pack the validated library"
                restore
                Dotnet.Stages.fantomasCheck formatSpec
                build
                checks (Input.ret "all")
                pack
            }
            command "format" {
                description "Format source files (--dry-format to check)"
                restore
                Dotnet.Stages.fantomas formatSpec
            }
            command "pack" {
                description "Pack all packages, untraced and traced, and check them"
                restore
                pack
            }
            command "publish" {
                description "Validate and publish (--dry-publish to skip upload)"
                restore
                build
                checks (Input.ret "all")
                pack
                Cohort.Stages.nugetPush { Glob = "bin/*.nupkg"; SourceUrl = "https://api.nuget.org/v3/index.json" }
            }
            command "bump" {
                description "Calculate release versions with ShipIt in local mode"
                ShipIt.Stages.bumpLocal root
            }
            ShipIt.Commands.shipit root
        }
// END_DAG_PARITY

let private dotnetTests =
    testList
        "dotnet"
        [ test
              "Dotnet.Stages.restoreToolsIsolated parses multi-tool dotnet-tools.json without mutating disk on --explain and writes valid isolated manifests on run" {
              withTempDir "tools-isolated" (fun tempDir ->
                  let configDir = Path.Combine (tempDir, ".config")
                  Directory.CreateDirectory (configDir) |> ignore

                  let manifestJson =
                      """{
  "version": 1,
  "isRoot": true,
  "tools": {
    "fantomas": {
      "version": "8.1.0",
      "commands": [ "fantomas" ],
      "rollForward": true
    },
    "easybuild.shipit": {
      "version": "3.3.0",
      "commands": [ "shipit" ],
      "rollForward": false
    }
  }
}"""

                  File.WriteAllText (Path.Combine (configDir, "dotnet-tools.json"), manifestJson)

                  let app = cli { command "tools" { Dotnet.Stages.restoreToolsIsolated tempDir } }

                  let toolRestoreDir = Path.Combine (configDir, ".tool-restore")

                  let explainRes, explainOut, _ = invokeCapture app [ "tools"; "--explain"; "--json" ]
                  Expect.equal explainRes.ExitCode 0 "Expected --explain --json to succeed"
                  Expect.isFalse (Directory.Exists toolRestoreDir) "Expected --explain not to create .config/.tool-restore"

                  match ExplainDoc.codec.Decode (explainOut.Trim ()) with
                  | Error err -> failtest $"Failed to decode ExplainDoc: {err.Message}"
                  | Ok doc ->
                      let cmds = collectAllCommands doc.Stages
                      Expect.equal cmds.Length 2 "Expected two isolated dotnet tool restore commands in --explain"

                  let runRes, _, runErr = invokeCapture app [ "tools" ]
                  Expect.equal runRes.ExitCode 0 $"Expected isolated tool restore to succeed; stderr: {runErr}"
                  Expect.isTrue (Directory.Exists toolRestoreDir) "Expected .config/.tool-restore directory created on execution"

                  for expectedTool, expectedVersion, expectedRollForward in [ "fantomas", "8.1.0", true; "easybuild.shipit", "3.3.0", false ] do
                      let isolatedFile = Path.Combine (toolRestoreDir, $"{expectedTool}.json")
                      Expect.isTrue (File.Exists isolatedFile) $"Expected isolated manifest {isolatedFile}"

                      use parsed = JsonDocument.Parse (File.ReadAllText (isolatedFile))
                      let root = parsed.RootElement
                      Expect.equal (root.GetProperty("version").GetInt32()) 1 "Expected version = 1"
                      Expect.isTrue (root.GetProperty("isRoot").GetBoolean()) "Expected isRoot = true"

                      let toolsObj = root.GetProperty ("tools")
                      let props = [ for p in toolsObj.EnumerateObject () -> p ]
                      Expect.equal props.Length 1 $"Expected single isolated tool entry in {isolatedFile}"
                      Expect.equal props[0].Name expectedTool "Expected matching tool key"
                      Expect.equal (props[0].Value.GetProperty("version").GetString()) expectedVersion "Expected matching tool version"
                      Expect.equal (props[0].Value.GetProperty("rollForward").GetBoolean()) expectedRollForward "Expected matching rollForward")
          }

          test
              "Dotnet.sanitizedAotPath drops scratch .dotnet/tools and Git usr/bin shadows, deduplicates case-insensitively on Windows, keeps USERPROFILE/.dotnet/tools, and never mutates Environment PATH" {
              let winCfg: Dotnet.AotPathConfig =
                  { IsWindows = true
                    UserProfile = Some @"C:\Users\alice"
                    VsInstallerDir = Some @"C:\Program Files (x86)\Microsoft Visual Studio\Installer"
                    DirectoryExists =
                      fun p -> String.Equals (p, @"C:\Program Files (x86)\Microsoft Visual Studio\Installer", StringComparison.OrdinalIgnoreCase) }

              let rawInput =
                  String.Join (
                      ";",
                      [ @"C:\Windows\System32"
                        @"c:\windows\system32\"
                        @"C:\Temp\scratch-cli-1\.dotnet\tools"
                        @"C:\Temp\scratch-cli-2/.dotnet/tools/"
                        @"C:\Users\alice\.dotnet\tools\"
                        @"C:\Program Files\Git\usr\bin"
                        @"C:\Program Files\Git\cmd"
                        @"C:\Program Files\dotnet" ]
                  )

              let cleaned = Dotnet.sanitizeAotPathWith winCfg rawInput
              let entries = cleaned.Split (';') |> Array.toList

              Expect.equal
                  entries
                  [ @"C:\Windows\System32"
                    @"C:\Users\alice\.dotnet\tools"
                    @"C:\Program Files\Git\cmd"
                    @"C:\Program Files\dotnet"
                    @"C:\Program Files (x86)\Microsoft Visual Studio\Installer" ]
                  "Expected scratch .dotnet\\tools and Git\\usr\\bin removed, duplicates collapsed, user tools kept, and VS Installer appended"

              let beforeHostPath = Environment.GetEnvironmentVariable ("PATH")
              let liveSample =
                  match
                      Environment.GetFolderPath (Environment.SpecialFolder.UserProfile)
                      |> Option.ofObj
                  with
                  | Some prof when not (String.IsNullOrWhiteSpace prof) ->
                      let sep = Path.PathSeparator
                      let userTools = Path.Combine (prof, ".dotnet", "tools")
                      let scratchTools = Path.Combine (Path.GetTempPath (), "fake-cli-home-xyz", ".dotnet", "tools")
                      String.Join (string sep, [ userTools; scratchTools; userTools ])
                  | _ -> ""

              let liveCleaned = Dotnet.sanitizedAotPath liveSample
              let afterHostPath = Environment.GetEnvironmentVariable ("PATH")
              Expect.equal afterHostPath beforeHostPath "Expected Dotnet.sanitizedAotPath never to mutate process PATH"
              Expect.isFalse
                  (liveCleaned.Contains ("fake-cli-home-xyz", StringComparison.OrdinalIgnoreCase))
                  "Expected live sanitizedAotPath to strip scratch .dotnet/tools"
          }

          test
              "Dotnet.Stages.fantomas excludes ignored directories, splits large file lists under BatchMaxChars, and passes --check under --dry-format" {
              withTempDir "fantomas-batch" (fun tempDir ->
                  let srcDir = Path.Combine (tempDir, "src", "DeepModule")
                  Directory.CreateDirectory (srcDir) |> ignore

                  for i = 1 to 60 do
                      File.WriteAllText (Path.Combine (srcDir, $"ComponentFileNumber_{i:D3}.fs"), $"module M{i}\n")

                  for ignoredRel in
                      [ "obj"; "bin"; "dist"; "artifacts"; "docs/output"; ".nacara"; "node_modules"; "fable_modules"; ".git"; ".superpowers" ] do
                      let d = Path.Combine (tempDir, ignoredRel)
                      Directory.CreateDirectory (d) |> ignore
                      File.WriteAllText (Path.Combine (d, "ShouldBeIgnored.fs"), "module Ignored\n")

                  let maxChars = 450

                  let app = cli { command "format" { Dotnet.Stages.fantomas { Root = tempDir; Paths = []; BatchMaxChars = maxChars } } }

                  let resNormal, outNormal, _ = invokeCapture app [ "format"; "--explain"; "--json" ]
                  Expect.equal resNormal.ExitCode 0 "Expected format --explain --json to exit 0"

                  match ExplainDoc.codec.Decode (outNormal.Trim ()) with
                  | Error err -> failtest $"Decode failed: {err.Message}"
                  | Ok doc ->
                      let cmds = collectAllCommands doc.Stages
                      Expect.isGreaterThan cmds.Length 3 "Expected 60 files under BatchMaxChars=450 to split into multiple batches"

                      for c in cmds do
                          Expect.isLessThanOrEqual c.Length maxChars $"Expected batch command length <= {maxChars}, got {c.Length}: {c}"
                          Expect.isFalse (c.Contains ("--check", StringComparison.Ordinal)) "Expected normal format command to omit --check"
                          Expect.isFalse (c.Contains ("ShouldBeIgnored.fs", StringComparison.Ordinal)) "Expected ignored directory files excluded"

                  let resDry, outDry, _ = invokeCapture app [ "format"; "--dry-format"; "--explain"; "--json" ]
                  Expect.equal resDry.ExitCode 0 "Expected format --dry-format --explain --json to exit 0"

                  match ExplainDoc.codec.Decode (outDry.Trim ()) with
                  | Error err -> failtest $"Decode failed: {err.Message}"
                  | Ok doc ->
                      let cmds = collectAllCommands doc.Stages
                      Expect.isGreaterThan cmds.Length 3 "Expected multiple --check batches"

                      for c in cmds do
                          Expect.isLessThanOrEqual c.Length maxChars $"Expected --check batch command length <= {maxChars}, got {c.Length}"
                          Expect.isTrue (c.Contains ("dotnet fantomas --check ", StringComparison.Ordinal)) $"Expected --check flag in {c}")
          }

          test "Dotnet.Opts.configuration parses Debug and Release case-insensitively and defaults to Release" {
              withTempDir "dotnet-opts" (fun tempDir ->
                  let app =
                      cli { command "build" { Dotnet.Stages.build { Projects = [ "src/App/App.fsproj" ]; ExtraArgs = [ "--no-restore" ] } } }

                  let resDef, outDef, _ = invokeCapture app [ "build"; "--explain"; "--json" ]
                  Expect.equal resDef.ExitCode 0 "Expected default configuration explain to succeed"

                  match ExplainDoc.codec.Decode (outDef.Trim ()) with
                  | Error e -> failtest e.Message
                  | Ok doc ->
                      let cmds = collectAllCommands doc.Stages
                      Expect.equal cmds [ "dotnet build src/App/App.fsproj -c Release --no-restore" ] "Expected default Release"

                  let resDbg, outDbg, _ = invokeCapture app [ "build"; "-c"; "debug"; "--explain"; "--json" ]
                  Expect.equal resDbg.ExitCode 0 "Expected -c debug case-insensitive parse to succeed"

                  match ExplainDoc.codec.Decode (outDbg.Trim ()) with
                  | Error e -> failtest e.Message
                  | Ok doc ->
                      let cmds = collectAllCommands doc.Stages
                      Expect.equal cmds [ "dotnet build src/App/App.fsproj -c Debug --no-restore" ] "Expected canonical Debug")
          } ]

let private cohortTests =
    testList
        "cohort"
        [ test "Cohort.Commands.dev writes XML-escaped Local.Build.props for paths containing & and ' on dev local and false on dev packages" {
              withTempDir "cohort-dev" (fun baseDir ->
                  let repoDir = Path.Combine (baseDir, "MyRepo")
                  Directory.CreateDirectory (repoDir) |> ignore

                  let trickyParent = Path.Combine (baseDir, "R&D's Sibling Checkouts")
                  let fakeRanvier = Path.Combine (trickyParent, "Ranvier")
                  let fakeCss = Path.Combine (trickyParent, "Ranvier.Css")
                  Directory.CreateDirectory (Path.Combine (fakeRanvier, "src", "Ranvier"))
                  |> ignore
                  File.WriteAllText (Path.Combine (fakeRanvier, "src", "Ranvier", "Ranvier.fsproj"), "<Project />")
                  Directory.CreateDirectory (Path.Combine (fakeCss, "src", "Ranvier.Css"))
                  |> ignore
                  File.WriteAllText (Path.Combine (fakeCss, "src", "Ranvier.Css", "Ranvier.Css.fsproj"), "<Project />")

                  let cssSibling: Cohort.SiblingRepo =
                      { FlagName = "--ranvier-css-root"
                        PropertyPrefix = "RanvierCss"
                        DefaultRelativePath = "../Ranvier.Css"
                        MarkerProject = "src/Ranvier.Css/Ranvier.Css.fsproj" }

                  let app =
                      cli {
                          Cohort.Commands.dev
                              { Root = repoDir; Solution = "MyRepo.slnx"; CoreRanvierRootDefault = "../Ranvier"; ExtraSiblings = [ cssSibling ] }
                      }

                  let propsPath = Path.Combine (repoDir, "Local.Build.props")

                  // --explain must not write Local.Build.props
                  let expRes, _, _ =
                      invokeCapture app [ "dev"; "local"; "--ranvier-root"; fakeRanvier; "--ranvier-css-root"; fakeCss; "--explain" ]

                  Expect.equal expRes.ExitCode 0 "Expected dev local --explain to exit 0"
                  Expect.isFalse (File.Exists propsPath) "Expected dev local --explain not to write Local.Build.props"

                  // Execute dev local (--quick skips dotnet restore while writing Local.Build.props)
                  let localRes, _, localErr =
                      invokeCapture app [ "dev"; "local"; "--ranvier-root"; fakeRanvier; "--ranvier-css-root"; fakeCss; "--quick" ]

                  Expect.equal localRes.ExitCode 0 $"Expected dev local --quick to exit 0; err: {localErr}"
                  Expect.isTrue (File.Exists propsPath) "Expected Local.Build.props written"

                  let rawXml = File.ReadAllText (propsPath)
                  Expect.stringContains rawXml "&amp;" "Expected '&' XML-escaped as &amp;"
                  Expect.stringContains rawXml "&apos;" "Expected ''' XML-escaped as &apos;"

                  let xdoc = XDocument.Parse (rawXml)
                  let propGroup = xdoc.Root.Element (XName.Get "PropertyGroup")
                  Expect.equal (propGroup.Element(XName.Get "UseLocalRanvier").Value) "true" "Expected UseLocalRanvier=true"
                  Expect.equal (propGroup.Element(XName.Get "RanvierRoot").Value) (Path.GetFullPath fakeRanvier) "Expected round-tripped RanvierRoot"
                  Expect.equal (propGroup.Element(XName.Get "UseLocalRanvierCss").Value) "true" "Expected UseLocalRanvierCss=true"
                  Expect.equal
                      (propGroup.Element(XName.Get "RanvierCssRoot").Value)
                      (Path.GetFullPath fakeCss)
                      "Expected round-tripped RanvierCssRoot"

                  // Switch back to published packages
                  let pkgRes, _, pkgErr = invokeCapture app [ "dev"; "packages"; "--quick" ]
                  Expect.equal pkgRes.ExitCode 0 $"Expected dev packages --quick to exit 0; err: {pkgErr}"

                  let pkgXdoc = XDocument.Parse (File.ReadAllText (propsPath))
                  let pkgProps = pkgXdoc.Root.Element (XName.Get "PropertyGroup")
                  Expect.equal (pkgProps.Element(XName.Get "UseLocalRanvier").Value) "false" "Expected UseLocalRanvier=false"
                  Expect.equal (pkgProps.Element(XName.Get "UseLocalRanvierCss").Value) "false" "Expected UseLocalRanvierCss=false"

                  // Invalid marker path fails cleanly with exit code 1
                  let invalidDir = Path.Combine (baseDir, "NotARanvierCheckout")
                  Directory.CreateDirectory (invalidDir) |> ignore
                  let badRes, _, _ =
                      invokeCapture app [ "dev"; "local"; "--ranvier-root"; invalidDir; "--ranvier-css-root"; fakeCss; "--quick" ]

                  Expect.equal badRes.ExitCode 1 "Expected dev local with missing Ranvier.fsproj marker to fail")
          }

          test "Cohort.Stages.packDual preserves existing .nupkg files during --explain and wires packages.cjs arguments" {
              withTempDir "cohort-pack" (fun tempDir ->
                  let binDir = Path.Combine (tempDir, "bin")
                  Directory.CreateDirectory (binDir) |> ignore
                  let sentinelNupkg = Path.Combine (binDir, "Sentinel.0.1.0.nupkg")
                  File.WriteAllText (sentinelNupkg, "placeholder")

                  let scriptsDir = Path.Combine (tempDir, ".github", "scripts")
                  Directory.CreateDirectory (scriptsDir) |> ignore
                  File.WriteAllText (Path.Combine (scriptsDir, "packages.cjs"), "// stub\n")

                  let app =
                      cli {
                          command "pack" {
                              Cohort.Stages.packDual
                                  { Root = tempDir
                                    Projects = [ "src/Pkg/Pkg.fsproj"; "adapters/Pkg.Extra/Pkg.Extra.fsproj" ]
                                    OutputDir = "bin"
                                    ExternalCorePackages = [ "Ranvier"; "Ranvier.Wire" ] }
                          }
                      }

                  let expRes, expOut, _ = invokeCapture app [ "pack"; "--explain"; "--json" ]
                  Expect.equal expRes.ExitCode 0 "Expected pack --explain --json to succeed"
                  Expect.isTrue (File.Exists sentinelNupkg) "Expected packDual --explain not to delete existing .nupkg"

                  match ExplainDoc.codec.Decode (expOut.Trim ()) with
                  | Error e -> failtest e.Message
                  | Ok doc ->
                      let cmds = collectAllCommands doc.Stages
                      Expect.contains
                          cmds
                          "node .github/scripts/packages.cjs bin src --libraries adapters/Pkg.Extra/Pkg.Extra.fsproj --external Ranvier Ranvier.Wire"
                          "Expected packages.cjs command with --libraries and --external")
          }

          test "Cohort.Stages.nugetPush skips under --dry-publish, fails via failIfSkipped when key is absent, and masks --nuget-key in --explain" {
              let app =
                  cli { command "publish" { Cohort.Stages.nugetPush { Glob = "bin/*.nupkg"; SourceUrl = "https://api.nuget.org/v3/index.json" } } }

              let dryRes, _, _ = invokeCapture app [ "publish"; "--dry-publish" ]
              Expect.equal dryRes.ExitCode 0 "Expected --dry-publish to skip push cleanly without key"

              let missingKeyRes, _, _ = invokeCapture app [ "publish" ]
              Expect.equal missingKeyRes.ExitCode 1 "Expected real push without key to fail via failIfSkipped"

              let secretVal = "nuget-secret-token-xyz-987"
              let expRes, expOut, expErr = invokeCapture app [ "publish"; "--nuget-key"; secretVal; "--explain"; "--json" ]
              Expect.equal expRes.ExitCode 0 "Expected publish --explain --json with key to succeed"
              Expect.isFalse (expOut.Contains (secretVal, StringComparison.Ordinal)) "Expected --nuget-key redacted in stdout"
              Expect.isFalse (expErr.Contains (secretVal, StringComparison.Ordinal)) "Expected --nuget-key redacted in stderr"
              Expect.stringContains expOut "--api-key ***" "Expected masked --api-key *** in explained command"
          } ]

let private shipItTests =
    testList
        "shipit"
        [ test
              "ShipIt.checkChangelogsLf rejects CRLF YAML front matter when normalize=false, converts to LF preserving UTF-8 when normalize=true, and blocks ShipIt.Stages.bumpLocal before spawning dotnet shipit" {
              withTempDir "shipit-crlf" (fun tempDir ->
                  let pkgDir = Path.Combine (tempDir, "src", "Pkg")
                  Directory.CreateDirectory (pkgDir) |> ignore
                  let changelogPath = Path.Combine (pkgDir, "CHANGELOG.md")

                  // Also place a CRLF CHANGELOG.md inside an ignored bin/ folder to verify ignored dirs are skipped
                  let ignoredDir = Path.Combine (tempDir, "bin")
                  Directory.CreateDirectory (ignoredDir) |> ignore
                  File.WriteAllBytes (
                      Path.Combine (ignoredDir, "CHANGELOG.md"),
                      UTF8Encoding(false).GetBytes("---\r\nlast_commit_released: ignored\r\n---\r\n")
                  )

                  let crlfContent =
                      "---\r\nlast_commit_released: 0123456789abcdef\r\nforce_version: 0.2.0\r\n---\r\n\r\n# Changelog — café 🚀\r\n\r\n* Initial release\r\n"

                  File.WriteAllBytes (changelogPath, UTF8Encoding(false).GetBytes(crlfContent))

                  // 1. normalize = false returns Error naming CHANGELOG.md and leaves file untouched
                  match ShipIt.checkChangelogsLf tempDir false with
                  | Ok files -> failtest $"Expected Error for CRLF front matter, got Ok {files}"
                  | Error msg ->
                      Expect.stringContains msg "src/Pkg/CHANGELOG.md" "Expected offending path named in error"
                      Expect.stringContains msg "--normalize-lf" "Expected actionable --normalize-lf hint in error"

                  Expect.isTrue
                      (File.ReadAllText(changelogPath).Contains("\r\n", StringComparison.Ordinal))
                      "Expected checkChangelogsLf with normalize=false not to rewrite file"

                  // 2. bumpLocal blocks BEFORE spawning dotnet shipit when normalize = false
                  let bumpApp =
                      cli { command "bump" { ShipIt.Stages.bumpLocalWithDotnet "nonexistent-dotnet-binary-that-must-not-spawn" tempDir } }

                  let blockedRes, blockedOut, blockedErr = invokeCapture bumpApp [ "bump" ]
                  Expect.equal blockedRes.ExitCode 1 "Expected bumpLocal to fail fast on CRLF front matter"
                  let combinedDiag = blockedOut + "\n" + blockedErr
                  Expect.stringContains combinedDiag "src/Pkg/CHANGELOG.md" "Expected CRLF diagnostic output"
                  Expect.isFalse
                      (combinedDiag.Contains ("nonexistent-dotnet-binary-that-must-not-spawn", StringComparison.Ordinal))
                      "Expected bumpLocal to halt before attempting to spawn dotnet shipit"

                  Expect.equal blockedRes.Reports.Length 1 "Expected single top-level bump stage report"
                  Expect.equal blockedRes.Reports[0].Nested.Length 1 "Expected second nested stage (shipit execution) never started"

                  // 3. normalize = true rewrites CRLF to LF preserving UTF-8 without BOM corruption
                  match ShipIt.checkChangelogsLf tempDir true with
                  | Error msg -> failtest $"Expected Ok when normalize=true, got Error: {msg}"
                  | Ok files -> Expect.equal files [ "src/Pkg/CHANGELOG.md" ] "Expected normalized file listed"

                  let rewrittenBytes = File.ReadAllBytes (changelogPath)
                  let hasBom =
                      rewrittenBytes.Length >= 3
                      && rewrittenBytes[0] = 0xEFuy
                      && rewrittenBytes[1] = 0xBBuy
                      && rewrittenBytes[2] = 0xBFuy

                  Expect.isFalse hasBom "Expected UTF-8 without BOM preserved"
                  let rewrittenText = Encoding.UTF8.GetString (rewrittenBytes)
                  Expect.isFalse (rewrittenText.Contains ('\r')) "Expected all CR characters removed"
                  Expect.stringContains rewrittenText "force_version: 0.2.0\n---\n\n# Changelog — café 🚀\n" "Expected UTF-8 content preserved"

                  // Subsequent check with normalize = false now succeeds
                  Expect.equal
                      (ShipIt.checkChangelogsLf tempDir false)
                      (Ok [ "src/Pkg/CHANGELOG.md" ])
                      "Expected normalized CHANGELOG.md to pass checkChangelogsLf false"

                  // 4. Verify --normalize-lf on bumpLocal normalizes CRLF front matter before invoking shipit, and preserves BOM when present
                  let bomChangelogDir = Path.Combine (tempDir, "src", "BomPkg")
                  Directory.CreateDirectory (bomChangelogDir)
                  |> ignore
                  let bomChangelogPath = Path.Combine (bomChangelogDir, "CHANGELOG.md")
                  let utf8WithBom = UTF8Encoding (encoderShouldEmitUTF8Identifier = true)
                  let bomBytes =
                      Array.append
                          (utf8WithBom.GetPreamble ())
                          (utf8WithBom.GetBytes ("---\r\nlast_commit_released: deadbeef\r\n---\r\n\r\n# BOM Changelog\r\n"))

                  File.WriteAllBytes (bomChangelogPath, bomBytes)

                  let normBumpApp = cli { command "bump" { ShipIt.Stages.bumpLocalWithDotnet (ChildProbePath.apphost ()) tempDir } }

                  let normRes, _, _ = invokeCapture normBumpApp [ "bump"; "--normalize-lf" ]
                  // ChildProbe exits 2 for unknown mode 'shipit', proving the CRLF check stage succeeded and normalized first
                  Expect.equal normRes.Reports[0].Nested[0].Outcome Succeeded "Expected verify changelog stage to succeed under --normalize-lf"
                  let afterBomBytes = File.ReadAllBytes (bomChangelogPath)
                  Expect.isTrue
                      (afterBomBytes.Length >= 3
                       && afterBomBytes[0] = 0xEFuy
                       && afterBomBytes[1] = 0xBBuy
                       && afterBomBytes[2] = 0xBFuy)
                      "Expected UTF-8 BOM preserved when originally present"

                  let afterBomText = utf8WithBom.GetString (afterBomBytes, 3, afterBomBytes.Length - 3)
                  Expect.isFalse (afterBomText.Contains ('\r')) "Expected BOM changelog normalized to LF")
          }

          test "ShipIt.Commands.shipit redacts --token and supports init project XML updater registration" {
              withTempDir "shipit-cmd" (fun tempDir ->
                  let app = cli { ShipIt.Commands.shipit tempDir }

                  let tokenVal = "ghp_super_secret_shipit_pat_token_42"
                  let expRes, expOut, expErr =
                      invokeCapture
                          app
                          [ "shipit"
                            "github"
                            "--allow-branch"
                            "main"
                            "--mode"
                            "pull-request"
                            "--skip-merge-commit"
                            "--token"
                            tokenVal
                            "--explain"
                            "--json" ]

                  Expect.equal expRes.ExitCode 0 "Expected shipit github --explain --json to succeed"
                  Expect.isFalse (expOut.Contains (tokenVal, StringComparison.Ordinal)) "Expected --token redacted in stdout"
                  Expect.isFalse (expErr.Contains (tokenVal, StringComparison.Ordinal)) "Expected --token redacted in stderr"
                  Expect.stringContains expOut "--token ***" "Expected masked --token *** in explained command"

                  // Run shipit init project twice to verify LF creation and idempotent updater registration
                  let projDir = Path.Combine (tempDir, "src", "MyLib")
                  Directory.CreateDirectory (projDir) |> ignore
                  File.WriteAllText (
                      Path.Combine (projDir, "MyLib.fsproj"),
                      "<Project><PropertyGroup><Version>0.1.0</Version></PropertyGroup></Project>\n"
                  )

                  for _ in 1..2 do
                      let initRes, _, initErr =
                          invokeCapture
                              app
                              [ "shipit"; "init"; "project"; "--changelog"; "src/MyLib/CHANGELOG.md"; "--project"; "src/MyLib/MyLib.fsproj" ]

                      Expect.equal initRes.ExitCode 0 $"Expected shipit init project to succeed; err: {initErr}"

                  let clText = File.ReadAllText (Path.Combine (projDir, "CHANGELOG.md"))
                  Expect.isFalse (clText.Contains ('\r')) "Expected shipit init project to write LF line endings"
                  Expect.stringContains clText "file: MyLib.fsproj" "Expected relative project updater path"
                  Expect.stringContains clText "selector: /Project/PropertyGroup/Version" "Expected Version XML selector"

                  let occurrences =
                      clText.Split("file: MyLib.fsproj", StringSplitOptions.None).Length
                      - 1

                  Expect.equal occurrences 1 "Expected repeating shipit init project not to duplicate XML updater")
          }

          test
              "shipit init project preserves single YAML front matter on empty fences, EOF closing fences, and trailing top-level keys after updaters" {
              withTempDir "shipit-fm-edge" (fun tempDir ->
                  let app = cli { ShipIt.Commands.shipit tempDir }

                  // (a) Empty front matter: ---\n---\n# Changelog\n
                  let emptyDir = Path.Combine (tempDir, "src", "EmptyFm")
                  Directory.CreateDirectory (emptyDir) |> ignore
                  File.WriteAllText (
                      Path.Combine (emptyDir, "EmptyFm.fsproj"),
                      "<Project><PropertyGroup><Version>0.1.0</Version></PropertyGroup></Project>\n"
                  )
                  let emptyCl = Path.Combine (emptyDir, "CHANGELOG.md")
                  File.WriteAllBytes (emptyCl, UTF8Encoding(false).GetBytes("---\n---\n# Changelog\n"))

                  let rEmpty, _, errEmpty =
                      invokeCapture
                          app
                          [ "shipit"; "init"; "project"; "--changelog"; "src/EmptyFm/CHANGELOG.md"; "--project"; "src/EmptyFm/EmptyFm.fsproj" ]

                  Expect.equal rEmpty.ExitCode 0 $"Expected init project on empty front matter to succeed; err: {errEmpty}"
                  Expect.equal
                      (File.ReadAllText (emptyCl))
                      "---\nupdaters:\n  - xml:\n      file: EmptyFm.fsproj\n      selector: /Project/PropertyGroup/Version\n---\n# Changelog\n"
                      "Expected single front-matter block on empty ---\\n---\\n changelog"

                  // (b) Closing --- at EOF without trailing newline
                  let eofDir = Path.Combine (tempDir, "src", "EofFm")
                  Directory.CreateDirectory (eofDir) |> ignore
                  File.WriteAllText (
                      Path.Combine (eofDir, "EofFm.fsproj"),
                      "<Project><PropertyGroup><Version>0.1.0</Version></PropertyGroup></Project>\n"
                  )
                  let eofCl = Path.Combine (eofDir, "CHANGELOG.md")
                  File.WriteAllBytes (eofCl, UTF8Encoding(false).GetBytes("---\nlast_commit_released: 123456\n---"))

                  let rEof, _, errEof =
                      invokeCapture
                          app
                          [ "shipit"; "init"; "project"; "--changelog"; "src/EofFm/CHANGELOG.md"; "--project"; "src/EofFm/EofFm.fsproj" ]

                  Expect.equal rEof.ExitCode 0 $"Expected init project on EOF closing fence to succeed; err: {errEof}"
                  let eofResult = File.ReadAllText (eofCl)
                  let eofFenceLines =
                      eofResult.Split ('\n')
                      |> Array.filter (fun l -> l = "---")
                      |> Array.length

                  Expect.equal eofFenceLines 2 $"Expected exactly 2 '---' fence lines on EOF closing fence, got:\n{eofResult}"
                  Expect.stringContains
                      eofResult
                      "last_commit_released: 123456\nupdaters:\n  - xml:\n      file: EofFm.fsproj\n"
                      "Expected existing key preserved before updaters"

                  // (c) Existing updaters: followed by another top-level key (force_version: 0.2.0)
                  let midDir = Path.Combine (tempDir, "src", "MidFm")
                  Directory.CreateDirectory (midDir) |> ignore
                  File.WriteAllText (
                      Path.Combine (midDir, "Existing.fsproj"),
                      "<Project><PropertyGroup><Version>0.1.0</Version></PropertyGroup></Project>\n"
                  )
                  File.WriteAllText (
                      Path.Combine (midDir, "Second.fsproj"),
                      "<Project><PropertyGroup><Version>0.1.0</Version></PropertyGroup></Project>\n"
                  )
                  let midCl = Path.Combine (midDir, "CHANGELOG.md")
                  let initialMid =
                      "---\nlast_commit_released: abcdef01\nupdaters:\n  - xml:\n      file: Existing.fsproj\n      selector: /Project/PropertyGroup/Version\nforce_version: 0.2.0\n---\n\n# Changelog\n"

                  File.WriteAllBytes (midCl, UTF8Encoding(false).GetBytes(initialMid))

                  let rMid, _, errMid =
                      invokeCapture
                          app
                          [ "shipit"; "init"; "project"; "--changelog"; "src/MidFm/CHANGELOG.md"; "--project"; "src/MidFm/Second.fsproj" ]

                  Expect.equal rMid.ExitCode 0 $"Expected init project with trailing top-level key to succeed; err: {errMid}"
                  let expectedMid =
                      "---\nlast_commit_released: abcdef01\nupdaters:\n  - xml:\n      file: Existing.fsproj\n      selector: /Project/PropertyGroup/Version\n  - xml:\n      file: Second.fsproj\n      selector: /Project/PropertyGroup/Version\nforce_version: 0.2.0\n---\n\n# Changelog\n"

                  Expect.equal
                      (File.ReadAllText (midCl))
                      expectedMid
                      "Expected new XML updater spliced inside updaters sequence before trailing top-level force_version key")
          } ]

let private dogfoodParityTests =
    testList
        "dogfood-parity"
        [ test
              "Ranvier.Dag/build.fsx full command surface is expressed in < 90 lines and passes --schema and --explain across every subcommand with zero side effects" {
              let sourceFile = Path.Combine (__SOURCE_DIRECTORY__, "RecipesTests.fs")
              let allLines = File.ReadAllLines (sourceFile)
              let startIdx =
                  allLines
                  |> Array.findIndex (fun l -> l.Trim () = "// BEGIN_DAG_PARITY")
              let endIdx =
                  allLines
                  |> Array.findIndex (fun l -> l.Trim () = "// END_DAG_PARITY")
              let parityLineCount = endIdx - startIdx - 1
              Expect.isGreaterThan parityLineCount 20 "Expected non-trivial DagParityBuild definition"
              Expect.isLessThan parityLineCount 90 $"Expected DagParityBuild to be strictly < 90 lines, got {parityLineCount}"

              withTempDir "dag-parity" (fun emptyRoot ->
                  let cwdBefore = Environment.CurrentDirectory
                  let pathBefore = Environment.GetEnvironmentVariable ("PATH")
                  let app = DagParityBuild.create emptyRoot

                  let rootSchemaRes, rootSchemaOut, _ = invokeCapture app [ "--schema" ]
                  Expect.equal rootSchemaRes.ExitCode 0 "Expected root --schema to exit 0"

                  match SchemaDoc.codec.Decode (rootSchemaOut.Trim ()) with
                  | Error err -> failtest $"SchemaDoc decode failed: {err.Message}"
                  | Ok schema ->
                      let topNames = schema.Command.Subcommands |> List.map _.Name
                      Expect.equal
                          topNames
                          [ "tools"; "dev"; "build"; "test"; "ci"; "format"; "pack"; "publish"; "bump"; "shipit" ]
                          "Expected exact top-level command parity with Ranvier.Dag/build.fsx"

                      let testCmdSchema =
                          schema.Command.Subcommands
                          |> List.find (fun c -> c.Name = "test")
                      Expect.contains testCmdSchema.Aliases "tests" "Expected 'tests' alias on 'test' command"

                  let subcommandInvocations =
                      [ [ "tools" ]
                        [ "dev" ]
                        [ "dev"; "setup" ]
                        [ "dev"; "local" ]
                        [ "dev"; "packages" ]
                        [ "build" ]
                        [ "test"; "--group"; "dotnet" ]
                        [ "tests"; "--group"; "aot" ]
                        [ "ci" ]
                        [ "format"; "--dry-format" ]
                        [ "pack" ]
                        [ "publish"; "--dry-publish" ]
                        [ "bump" ]
                        [ "shipit" ]
                        [ "shipit"; "bump" ]
                        [ "shipit"; "generate" ]
                        [ "shipit"; "github" ]
                        [ "shipit"; "setup" ]
                        [ "shipit"; "init" ]
                        [ "shipit"
                          "init"
                          "project"
                          "--changelog"
                          "src/Ranvier.Dag/CHANGELOG.md"
                          "--project"
                          "src/Ranvier.Dag/Ranvier.Dag.fsproj" ]
                        [ "shipit"; "init"; "changelog" ]
                        [ "shipit"; "init"; "workflows" ]
                        [ "shipit"; "init"; "github"; "--dry-run" ] ]

                  for cmdPath in subcommandInvocations do
                      let sRes, _, sErr = invokeCapture app (cmdPath @ [ "--schema" ])
                      Expect.equal sRes.ExitCode 0 $"Expected --schema exit 0 for {String.Join (' ', cmdPath)}; err: {sErr}"

                      let eRes, _, eErr = invokeCapture app (cmdPath @ [ "--explain" ])
                      Expect.equal eRes.ExitCode 0 $"Expected --explain exit 0 for {String.Join (' ', cmdPath)}; err: {eErr}"

                      let ejRes, ejOut, ejErr = invokeCapture app (cmdPath @ [ "--explain"; "--json" ])
                      Expect.equal ejRes.ExitCode 0 $"Expected --explain --json exit 0 for {String.Join (' ', cmdPath)}; err: {ejErr}"
                      Expect.isOk (ExplainDoc.codec.Decode (ejOut.Trim ())) $"Expected valid ExplainDoc JSON for {String.Join (' ', cmdPath)}"

                  let entriesAfter = Directory.GetFileSystemEntries (emptyRoot)
                  Expect.isEmpty entriesAfter "Expected zero files or directories created during --schema and --explain sweeps"
                  Expect.equal Environment.CurrentDirectory cwdBefore "Expected CurrentDirectory unchanged"
                  Expect.equal (Environment.GetEnvironmentVariable ("PATH")) pathBefore "Expected PATH unchanged")
          } ]

let tests = testList "recipes" [ dotnetTests; cohortTests; shipItTests; dogfoodParityTests ]
