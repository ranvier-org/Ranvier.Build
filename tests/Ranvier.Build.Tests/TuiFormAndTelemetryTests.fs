module Ranvier.Build.Tests.TuiFormAndTelemetryTests

open System
open System.Collections.Generic
open System.Diagnostics
open System.IO
open Expecto
open Ranvier.Build
open Ranvier.Build.Tui
open Ranvier.Build.Wire
open Ranvier.Terminal
open Ranvier.Terminal.View

type private TargetEnv =
    | Dev
    | Staging
    | Prod

type private CheckTarget =
    | Core
    | Dag
    | Tui

let private mapEnv (pairs: (string * string) list) : string -> string option =
    let dict = Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)

    for k, v in pairs do
        dict[k] <- v

    fun key ->
        let mutable found = ""
        if dict.TryGetValue (key, &found) then Some found else None

[<Sealed>]
type private ManualTimeProvider(initialTicks: int64) =
    inherit TimeProvider()
    let mutable currentTicks = initialTicks

    member _.Advance(delta: TimeSpan) =
        let ticksToAdd = int64 (delta.TotalSeconds * float Stopwatch.Frequency)
        currentTicks <- currentTicks + max 1L ticksToAdd

    override _.GetTimestamp() =
        currentTicks
    override _.TimestampFrequency = Stopwatch.Frequency

let private dummyTuiExtension: ICliExtension =
    { new ICliExtension with
        member _.Id = "tui"
        member _.CreateCommands(_) =
            [ command "tui" {
                  description "Launch interactive TUI"
                  return 0
              } ]
        member _.TryIntercept(_) = ValueNone }

let private findField (fields: FormField array) (flagOrName: string) : FormField =
    match
        fields
        |> Array.tryFind (fun f -> f.FlagOrName = flagOrName)
    with
    | Some f -> f
    | None ->
        let names = String.Join (", ", fields |> Array.map _.FlagOrName)
        failtest $"Expected field '{flagOrName}' in [{names}]"

let private treeAndSelectionTests =
    testList
        "tree-and-selection"
        [ test "VisibleTree omits excludedCommandNames, preserves nested Group hierarchy, and filters matching branches plus ancestors" {
              let app =
                  cli {
                      cliName "my-build"
                      extension dummyTuiExtension

                      command "empty-group" {
                          yield description "Group with no runnable children"
                          yield ([]: Command list)
                      }

                      command "dev" {
                          description "Development workflows"

                          command "setup" {
                              description "Install local tools"
                              return 0
                          }

                          command "local" {
                              alias "serve"
                              description "Run local dev server"
                              return 0
                          }
                      }

                      command "ci" {
                          description "Run full CI pipeline"

                          stage "test" { proc { return () } }
                      }
                  }

              let schema = app.BuildSchema ()
              let store = CommandFormStore (schema.Command, Set.ofList [ "tui" ])

              // DefaultSelectionKey skips Group nodes ("empty-group" and "dev") and selects first runnable leaf in pre-order ("dev/setup")
              Expect.equal store.DefaultSelectionKey (Some "dev/setup") "Expected first runnable command in pre-order traversal"

              let fullTree = store.VisibleTree ""
              let rootKeys = fullTree |> Array.map _.Key
              Expect.isFalse (Array.contains "tui" rootKeys) "Expected 'tui' omitted from VisibleTree"
              Expect.equal rootKeys [| "empty-group"; "dev"; "ci" |] "Expected top-level tree keys without 'tui'"

              let devNode =
                  fullTree
                  |> Array.find (fun item -> item.Key = "dev")
              Expect.equal
                  (devNode.Children |> Array.map _.Key)
                  [| "dev/setup"; "dev/local" |]
                  "Expected nested Group keys 'dev/setup' and 'dev/local'"
              Expect.equal (devNode.Children |> Array.map _.Label) [| "setup"; "local" |] "Expected leaf labels without duplicate prefixes"

              match store.TryGetCommand "dev/local" with
              | Some (path, cmdSchema) ->
                  Expect.equal path [ "dev"; "local" ] "Expected CommandPath ['dev'; 'local']"
                  Expect.equal cmdSchema.Name "local" "Expected CommandSchema for 'local'"
              | None -> failtest "Expected TryGetCommand 'dev/local' to succeed"

              Expect.isNone (store.TryGetCommand "tui") "Expected excluded 'tui' unavailable via TryGetCommand"
              Expect.isNone (store.TryGetCommand "nonexistent") "Expected None for unknown command key"

              // Non-empty search query keeps matching leaf + ancestor branch while pruning non-matching siblings
              let filteredLocal = store.VisibleTree "local"
              Expect.equal (filteredLocal |> Array.map _.Key) [| "dev" |] "Expected only 'dev' ancestor retained for 'local'"
              Expect.equal (filteredLocal[0].Children |> Array.map _.Key) [| "dev/local" |] "Expected only 'dev/local' retained under 'dev'"

              // Case-insensitive alias search ("SERVE" -> "dev/local")
              let filteredAlias = store.VisibleTree "SERVE"
              Expect.equal (filteredAlias |> Array.map _.Key) [| "dev" |] "Expected alias match to retain 'dev' ancestor"
              Expect.equal (filteredAlias[0].Children |> Array.map _.Key) [| "dev/local" |] "Expected alias match to retain 'dev/local'"

              // Non-matching query yields empty array
              Expect.isEmpty (store.VisibleTree "zzz-no-match") "Expected empty tree when nothing matches search query"
          }

          test "CommandFormStore supports both single runnable root schemas (Subcommands = []) and synthetic 'default' root schemas with extensions" {
              let mutable observedTag = ""
              let tagOpt = Opt.string "--tag" |> Opt.def "v1"

              // 1. Standalone single-command root CLI without extensions (Subcommands = [])
              let standaloneApp =
                  cli {
                      cliName "single-cli"

                      stage "only" {
                          let! tag = tagOpt

                          proc {
                              observedTag <- tag
                              return ()
                          }
                      }
                  }

              let standaloneSchema = standaloneApp.BuildSchema ()
              Expect.isEmpty standaloneSchema.Command.Subcommands "Expected standalone single-stage CLI to have Subcommands = []"

              let standaloneStore = CommandFormStore (standaloneSchema.Command, Set.ofList [ "tui" ])
              Expect.isSome standaloneStore.DefaultSelectionKey "Expected runnable DefaultSelectionKey on standalone root schema"
              let rootKey = standaloneStore.DefaultSelectionKey.Value

              let tagField = findField (standaloneStore.GetFields rootKey) "--tag"

              standaloneStore.UpdateField rootKey tagField.Key (function
                  | ScalarInput (k, _, _, defV, _) -> ScalarInput (k, "v2", true, defV, None)
                  | other -> other)

              let standaloneSynth = standaloneStore.Synthesize "single-cli" rootKey
              Expect.equal standaloneSynth.CommandPath [] "Expected empty CommandPath for standalone root command"
              Expect.equal standaloneSynth.ExecutionArgs [| "--tag"; "v2" |] "Expected ExecutionArgs without bogus subcommand name"
              Expect.equal standaloneSynth.DisplayPreview "single-cli --tag v2" "Expected clean DisplayPreview for standalone root"

              use outW = new StringWriter (NewLine = "\n")
              let runRes = standaloneApp.Invoke (standaloneSynth.ExecutionArgs, output = outW)
              Expect.equal runRes.ExitCode 0 "Expected standalone Invoke with ExecutionArgs to succeed"
              Expect.equal observedTag "v2" "Expected standalone root command to receive synthesized --tag v2"

              // 2. Single-command root CLI with tui extension (synthetic "default" + excluded "tui")
              let extApp =
                  cli {
                      cliName "ext-single-cli"
                      extension dummyTuiExtension

                      stage "only" {
                          let! tag = tagOpt

                          proc {
                              observedTag <- tag
                              return ()
                          }
                      }
                  }

              let extStore = CommandFormStore ((extApp.BuildSchema ()).Command, Set.ofList [ "tui" ])
              Expect.equal extStore.DefaultSelectionKey (Some "default") "Expected 'default' selected when single root has tui extension"
              Expect.equal (extStore.VisibleTree "" |> Array.map _.Key) [| "default" |] "Expected only 'default' visible"

              let extTagField = findField (extStore.GetFields "default") "--tag"

              extStore.UpdateField "default" extTagField.Key (function
                  | ScalarInput (k, _, _, defV, _) -> ScalarInput (k, "v3", true, defV, None)
                  | other -> other)

              let extSynth = extStore.Synthesize "ext-single-cli" "default"
              Expect.equal extSynth.CommandPath [ "default" ] "Expected ['default'] CommandPath"
              Expect.equal extSynth.ExecutionArgs [| "default"; "--tag"; "v3" |] "Expected 'default' subcommand in ExecutionArgs"
              let extRes = extApp.Invoke (extSynth.ExecutionArgs, output = outW)
              Expect.equal extRes.ExitCode 0 "Expected extApp.Invoke(['default'; '--tag'; 'v3']) to succeed"
              Expect.equal observedTag "v3" "Expected synthetic 'default' command to receive --tag v3"
          } ]

let private controlMappingAndValidationTests =
    testList
        "controls-and-validation"
        [ test
              "Every InputValueKind maps to its exact FieldControlModel with live numeric and required-field validation plus negative value round-tripping" {
              let flagFalseOpt =
                  Opt.flag "--quick"
                  |> Opt.alias "-q"
                  |> Opt.description "Quick mode"
              let flagTrueOpt = Opt.flag "--color" |> Opt.def true
              let choiceDefOpt =
                  Opt.choices "--env" [ "dev", Dev; "staging", Staging; "prod", Prod ]
                  |> Opt.def Dev

              let rawOptionalChoice = System.CommandLine.Option<string>("--tier")
              let optionalChoiceOpt =
                  rawOptionalChoice
                  |> Opt.raw (InputValueKind.Choice [| "free"; "pro" |]) Ranvier.Dag.Hasher.string

              let manyChoiceOpt = Opt.manyChoices "--check" [ "core", Core; "dag", Dag; "tui", Tui ]
              let intOpt = Opt.int "--offset" |> Opt.def 0
              let int64Opt = Opt.int64 "--budget" |> Opt.def 1024L
              let floatOpt = Opt.float "--scale" |> Opt.def 1.5
              let reqStrOpt = Opt.string "--owner"
              let fileOpt =
                  Opt.file "--manifest"
                  |> Opt.def (FileInfo "paket.dependencies")
              let dirOpt =
                  Opt.dir "--out-dir"
                  |> Opt.def (DirectoryInfo "artifacts")
              let customOpt =
                  Opt.parse "--semver" "SEMVER" (fun s ->
                      if s.StartsWith ("v", StringComparison.Ordinal) then
                          Ok s
                      else
                          Error "Must start with v")
                  |> Opt.def "v0.1.0"
              let stringsOpt = Opt.strings "--project"
              let secretOpt = Opt.stringOption "--api-key" |> Opt.sensitive
              let posIntArg = Arg.int "seed" |> Arg.def 1
              let posMultiArg = Arg.strings "extras"

              let mutable captured = (false, true, Dev, ([]: CheckTarget list), 0, 0L, 0.0, "", ([]: string list), 0, ([]: string list))

              let app =
                  cli {
                      cliName "matrix-cli"

                      command "run" {
                          yield reserve optionalChoiceOpt

                          let! q = flagFalseOpt
                          and! col = flagTrueOpt
                          and! e = choiceDefOpt
                          and! chks = manyChoiceOpt
                          and! off = intOpt
                          and! bud = int64Opt
                          and! scl = floatOpt
                          and! own = reqStrOpt
                          and! _mf = fileOpt
                          and! _od = dirOpt
                          and! _sv = customOpt
                          and! projs = stringsOpt
                          and! _sec = secretOpt
                          and! seed = posIntArg
                          and! extras = posMultiArg

                          captured <- (q, col, e, chks, off, bud, scl, own, projs, seed, extras)
                          return 0
                      }
                  }

              let store = CommandFormStore ((app.BuildSchema ()).Command, Set.empty)
              let fields = store.GetFields "run"

              // Positional arguments appear before options
              Expect.isTrue fields[0].IsPositional "Expected positional 'seed' first"
              Expect.equal fields[0].FlagOrName "seed" "Expected 'seed' first"
              Expect.isTrue fields[1].IsPositional "Expected positional 'extras' second"
              Expect.equal fields[1].FlagOrName "extras" "Expected 'extras' second"

              match (findField fields "--quick").Control with
              | BoolToggle (false, false) -> ()
              | other -> failtest $"Expected BoolToggle(false, false) for --quick, got {other}"

              match (findField fields "--color").Control with
              | BoolToggle (true, true) -> ()
              | other -> failtest $"Expected BoolToggle(true, true) for --color, got {other}"

              match (findField fields "--env").Control with
              | SingleChoice (choices, false, Some "dev", Some "dev") ->
                  Expect.equal choices [| "dev"; "staging"; "prod" |] "Expected choices on --env"
              | other -> failtest $"Expected SingleChoice(..., unsetAllowed=false, Some 'dev', Some 'dev'), got {other}"

              match (findField fields "--tier").Control with
              | SingleChoice (choices, true, None, None) -> Expect.equal choices [| "free"; "pro" |] "Expected choices on optional --tier"
              | other -> failtest $"Expected SingleChoice(..., unsetAllowed=true, None, None) for optional --tier without default, got {other}"

              match (findField fields "--check").Control with
              | MultiChoice (choices, selected, defSet) ->
                  Expect.equal choices [| "core"; "dag"; "tui" |] "Expected MultiChoice options"
                  Expect.isTrue selected.IsEmpty "Expected initial MultiChoice empty"
                  Expect.isTrue defSet.IsEmpty "Expected default MultiChoice empty"
              | other -> failtest $"Expected MultiChoice for --check, got {other}"

              match (findField fields "--offset").Control with
              | ScalarInput (InputValueKind.Integer, "0", true, Some "0", None) -> ()
              | other -> failtest $"Expected ScalarInput(Integer, '0', true, Some '0', None), got {other}"

              match (findField fields "--budget").Control with
              | ScalarInput (InputValueKind.Integer, "1024", true, Some "1024", None) -> ()
              | other -> failtest $"Expected ScalarInput(Integer, '1024', ...), got {other}"

              match (findField fields "--scale").Control with
              | ScalarInput (InputValueKind.Number, "1.5", true, Some "1.5", None) -> ()
              | other -> failtest $"Expected ScalarInput(Number, '1.5', ...), got {other}"

              match (findField fields "--manifest").Control with
              | ScalarInput (InputValueKind.File, "paket.dependencies", true, Some "paket.dependencies", None) -> ()
              | other -> failtest $"Expected ScalarInput(File, ...), got {other}"

              match (findField fields "--out-dir").Control with
              | ScalarInput (InputValueKind.Directory, "artifacts", true, Some "artifacts", None) -> ()
              | other -> failtest $"Expected ScalarInput(Directory, ...), got {other}"

              match (findField fields "--semver").Control with
              | ScalarInput (InputValueKind.Custom "SEMVER", "v0.1.0", true, Some "v0.1.0", None) -> ()
              | other -> failtest $"Expected ScalarInput(Custom 'SEMVER', ...), got {other}"

              match (findField fields "--project").Control with
              | TokenList ([], []) -> ()
              | other -> failtest $"Expected TokenList([], []) for --project, got {other}"

              match (findField fields "extras").Control with
              | TokenList ([], []) -> ()
              | other -> failtest $"Expected TokenList([], []) for positional Multiple = true 'extras', got {other}"

              match (findField fields "--api-key").Control with
              | SecretInput (false, None) -> ()
              | other -> failtest $"Expected SecretInput(false, None) for --api-key, got {other}"

              // Required '--owner' starts unset -> ValidationErrors reports '--owner' missing before dispatch
              let initialSynth = store.Synthesize "matrix-cli" "run"
              Expect.isTrue
                  (initialSynth.ValidationErrors
                   |> List.exists (fun (k, _) -> k = "--owner"))
                  $"Expected required '--owner' in initial ValidationErrors, got {initialSynth.ValidationErrors}"

              // Live numeric validation: "abc" on --offset and "not-a-float" on --scale produce validation errors; valid numbers clear them
              store.UpdateField "run" "--offset" (function
                  | ScalarInput (k, _, _, defV, _) -> ScalarInput (k, "abc", true, defV, None)
                  | other -> other)

              store.UpdateField "run" "--scale" (function
                  | ScalarInput (k, _, _, defV, _) -> ScalarInput (k, "not-a-float", true, defV, None)
                  | other -> other)

              match (findField (store.GetFields "run") "--offset").Control with
              | ScalarInput (_, "abc", true, _, Some errMsg) -> Expect.isNonEmpty errMsg "Expected inline validationError on invalid integer 'abc'"
              | other -> failtest $"Expected ScalarInput with Some validationError, got {other}"

              let badSynth = store.Synthesize "matrix-cli" "run"
              Expect.isTrue
                  (badSynth.ValidationErrors
                   |> List.exists (fun (k, _) -> k = "--offset"))
                  "Expected --offset in ValidationErrors"
              Expect.isTrue
                  (badSynth.ValidationErrors
                   |> List.exists (fun (k, _) -> k = "--scale"))
                  "Expected --scale in ValidationErrors"

              // Fix "--offset" to "42" first to confirm error clears, then "-5" (negative!), large 64-bit "--budget", negative "--scale",
              // uncheck "--color" (default true -> false!), set "--owner", MultiChoice, TokenList with "-v"-like token, and negative positional "seed"
              store.UpdateField "run" "--offset" (function
                  | ScalarInput (k, _, _, defV, _) -> ScalarInput (k, "42", true, defV, None)
                  | other -> other)

              match (findField (store.GetFields "run") "--offset").Control with
              | ScalarInput (_, "42", true, _, None) -> ()
              | other -> failtest $"Expected '42' to clear validationError on --offset, got {other}"

              store.UpdateField "run" "--offset" (function
                  | ScalarInput (k, _, _, defV, _) -> ScalarInput (k, "-5", true, defV, None)
                  | other -> other)

              store.UpdateField "run" "--budget" (function
                  | ScalarInput (k, _, _, defV, _) -> ScalarInput (k, "9000000000", true, defV, None)
                  | other -> other)

              store.UpdateField "run" "--scale" (function
                  | ScalarInput (k, _, _, defV, _) -> ScalarInput (k, "-2.5", true, defV, None)
                  | other -> other)

              store.UpdateField "run" "--owner" (function
                  | ScalarInput (k, _, _, defV, _) -> ScalarInput (k, "ranvier", true, defV, None)
                  | other -> other)

              store.UpdateField "run" "--quick" (function
                  | BoolToggle (_, defV) -> BoolToggle (true, defV)
                  | other -> other)

              store.UpdateField "run" "--color" (function
                  | BoolToggle (_, defV) -> BoolToggle (false, defV)
                  | other -> other)

              store.UpdateField "run" "--env" (function
                  | SingleChoice (cs, u, _, defV) -> SingleChoice (cs, u, Some "prod", defV)
                  | other -> other)

              store.UpdateField "run" "--check" (function
                  | MultiChoice (cs, _, defSet) -> MultiChoice (cs, Set.ofList [ "tui"; "core" ], defSet)
                  | other -> other)

              store.UpdateField "run" "--project" (function
                  | TokenList (_, defItems) -> TokenList ([ "src/A.fsproj"; "-dash-item" ], defItems)
                  | other -> other)

              store.UpdateField "run" "seed" (function
                  | ScalarInput (k, _, _, defV, _) -> ScalarInput (k, "-17", true, defV, None)
                  | other -> other)

              store.UpdateField "run" "extras" (function
                  | TokenList (_, defItems) -> TokenList ([ "extra one"; "extra-two" ], defItems)
                  | other -> other)

              let validSynth = store.Synthesize "matrix-cli" "run"
              Expect.isEmpty validSynth.ValidationErrors $"Expected zero ValidationErrors, got {validSynth.ValidationErrors}"
              Expect.equal validSynth.ModifiedCount 11 "Expected 11 modified fields"

              use outW = new StringWriter (NewLine = "\n")
              use errW = new StringWriter (NewLine = "\n")
              let res = app.Invoke (validSynth.ExecutionArgs, output = outW, error = errW)
              Expect.equal res.ExitCode 0 $"Expected Invoke with synthesized negative/multi args to succeed, stderr: {errW}"

              Expect.equal
                  captured
                  (true,
                   false,
                   Prod,
                   [ Core; Tui ],
                   -5,
                   9000000000L,
                   -2.5,
                   "ranvier",
                   [ "src/A.fsproj"; "-dash-item" ],
                   -17,
                   [ "extra one"; "extra-two" ])
                  "Expected every synthesized control value (including BoolToggle true->false and negative int/float/positional) to round-trip through System.CommandLine"
          }

          test
              "Built-in TUI-managed flags (--schema, --explain, --json, --help, --version) and hidden symbols are omitted while --no-cache and --report remain editable on StageCommands" {
              let tmpCache = Path.Combine (Path.GetTempPath (), "rb-form-cache-" + Guid.NewGuid().ToString("N"))

              try
                  let hiddenOpt =
                      Opt.string "--internal-token"
                      |> Opt.def "x"
                      |> Opt.hidden
                  let visibleOpt = Opt.flag "--verbose"
                  let globalEnvOpt =
                      Opt.string "--global-env"
                      |> Opt.def "ci"
                      |> Opt.recursive

                  let app =
                      cli {
                          cliName "stage-cli"
                          cacheDir tmpCache
                          reserve globalEnvOpt

                          command "build" {
                              Stage.cacheByFiles
                                  "compile-v1"
                                  { Root = "."; Include = [ "*.fs" ]; Exclude = [] }
                                  (stage "compile" {
                                      let! _h = hiddenOpt
                                      and! _v = visibleOpt

                                      proc { return () }
                                  })
                          }

                          command "clean" { return 0 }
                      }

                  let store = CommandFormStore ((app.BuildSchema ()).Command, Set.empty)
                  let buildFieldNames =
                      store.GetFields "build"
                      |> Array.map _.FlagOrName
                      |> Set.ofArray

                  for forbidden in [ "--schema"; "--explain"; "--json"; "--help"; "-h"; "-?"; "--version"; "--internal-token" ] do
                      Expect.isFalse (buildFieldNames.Contains forbidden) $"Expected '{forbidden}' filtered out of GetFields"

                  Expect.isTrue (buildFieldNames.Contains "--verbose") "Expected consumer option '--verbose' present"
                  Expect.isTrue (buildFieldNames.Contains "--global-env") "Expected inherited Opt.recursive '--global-env' editable on subcommand"
                  Expect.isTrue (buildFieldNames.Contains "--no-cache") "Expected '--no-cache' editable on disk-cached StageCommand"
                  Expect.isTrue (buildFieldNames.Contains "--report") "Expected '--report' editable on StageCommand"

                  // Unmodified --report and --no-cache must not pollute ExecutionArgs
                  let cleanSynth = store.Synthesize "stage-cli" "build"
                  Expect.equal cleanSynth.ExecutionArgs [| "build" |] "Expected unmodified --no-cache and --report omitted from ExecutionArgs"
              finally
                  if Directory.Exists tmpCache then
                      try
                          Directory.Delete (tmpCache, true)
                      with _ ->
                          ()
          } ]

let private secretAndClearResetTests =
    testList
        "secrets-clear-and-reset"
        [ test
              "Review Focus #4: SecretInput preserves env default without emitting '***' in ExecutionArgs, masks overrides in DisplayPreview, and TokenList quotes spaces cleanly" {
              let mutable observedSecret: string option = None
              let mutable observedPosSecret = ""
              let mutable observedProjects: string list = []

              let nugetKeyOpt =
                  Opt.stringOption "--nuget-key"
                  |> Opt.defFromEnv "NUGET_API_KEY"
                  |> Opt.sensitive

              let posSecretArg =
                  Arg.string "deploy-token"
                  |> Arg.def "default-pos-secret"
                  |> Arg.sensitive

              let projectsOpt = Opt.strings "--project"

              let app =
                  cli {
                      cliName "publish-cli"

                      command "push" {
                          let! key = nugetKeyOpt
                          and! posSec = posSecretArg
                          and! projs = projectsOpt

                          observedSecret <- key
                          observedPosSecret <- posSec
                          observedProjects <- projs
                          return 0
                      }
                  }

              let envWithSecret = mapEnv [ "NUGET_API_KEY", "env-super-secret-value" ]
              let schema = app.BuildSchema (envReader = envWithSecret)
              let store = CommandFormStore (schema.Command, Set.empty)

              let fields = store.GetFields "push"
              let nugetField = findField fields "--nuget-key"
              Expect.isTrue nugetField.Sensitive "Expected Sensitive = true on --nuget-key"

              match nugetField.Control with
              | SecretInput (true, None) -> ()
              | other -> failtest $"Expected SecretInput(hasEnvDefault = true, overrideValue = None), got {other}"

              // 1. Without override, ExecutionArgs must NOT contain "--nuget-key" or "***" so the command reads its real env default!
              store.UpdateField "push" "--project" (function
                  | TokenList (_, defItems) -> TokenList ([ "dir with spaces/a.fsproj"; "b.fsproj" ], defItems)
                  | other -> other)

              let envDefaultSynth = store.Synthesize "publish-cli" "push"
              Expect.isFalse (Array.contains "***" envDefaultSynth.ExecutionArgs) "ExecutionArgs must never inject masked '***' placeholder"
              Expect.isFalse
                  (Array.contains "--nuget-key" envDefaultSynth.ExecutionArgs)
                  "Unoverridden SecretInput must omit --nuget-key from ExecutionArgs"
              Expect.contains envDefaultSynth.ExecutionArgs "dir with spaces/a.fsproj" "Expected discrete multi-word path element in ExecutionArgs"
              Expect.contains envDefaultSynth.ExecutionArgs "b.fsproj" "Expected second path element in ExecutionArgs"
              Expect.stringContains envDefaultSynth.DisplayPreview "\"dir with spaces/a.fsproj\"" "Expected path with spaces quoted in DisplayPreview"
              Expect.stringContains envDefaultSynth.DisplayPreview "b.fsproj" "Expected path without spaces in DisplayPreview"

              let resEnv = app.Invoke (envDefaultSynth.ExecutionArgs, envReader = envWithSecret)
              Expect.equal resEnv.ExitCode 0 "Expected push invocation with env default to succeed"
              Expect.equal observedSecret (Some "env-super-secret-value") "Expected underlying command to read real env secret, not '***'"
              Expect.equal observedProjects [ "dir with spaces/a.fsproj"; "b.fsproj" ] "Expected discrete TokenList paths preserved verbatim"

              // 2. Setting overrideValue puts real token in ExecutionArgs and "***" in DisplayPreview (zero secret leak in DisplayPreview)
              let cliOverrideSecret = "my-real-token"
              let posOverrideSecret = "my-pos-real-secret"

              store.UpdateField "push" "--nuget-key" (function
                  | SecretInput (hasEnv, _) -> SecretInput (hasEnv, Some cliOverrideSecret)
                  | other -> other)

              store.UpdateField "push" "deploy-token" (function
                  | SecretInput (hasEnv, _) -> SecretInput (hasEnv, Some posOverrideSecret)
                  | other -> other)

              let overrideSynth = store.Synthesize "publish-cli" "push"
              Expect.contains overrideSynth.ExecutionArgs "--nuget-key" "Expected --nuget-key in ExecutionArgs when overridden"
              Expect.contains overrideSynth.ExecutionArgs cliOverrideSecret "Expected real override token in ExecutionArgs"
              Expect.contains overrideSynth.ExecutionArgs posOverrideSecret "Expected real positional secret in ExecutionArgs"
              Expect.isFalse
                  (overrideSynth.DisplayPreview.Contains (cliOverrideSecret, StringComparison.Ordinal))
                  $"DisplayPreview must NEVER contain raw secret '{cliOverrideSecret}': {overrideSynth.DisplayPreview}"
              Expect.isFalse
                  (overrideSynth.DisplayPreview.Contains (posOverrideSecret, StringComparison.Ordinal))
                  $"DisplayPreview must NEVER contain positional secret '{posOverrideSecret}': {overrideSynth.DisplayPreview}"
              Expect.stringContains overrideSynth.DisplayPreview "--nuget-key ***" "Expected '--nuget-key ***' in DisplayPreview"

              let resOverride = app.Invoke (overrideSynth.ExecutionArgs, envReader = envWithSecret)
              Expect.equal resOverride.ExitCode 0 "Expected push invocation with overridden secrets to succeed"
              Expect.equal observedSecret (Some cliOverrideSecret) "Expected overridden --nuget-key received by command"
              Expect.equal observedPosSecret posOverrideSecret "Expected overridden positional secret received by command"
          }

          test
              "ClearField (Ctrl+U) unsets optional ScalarInput, SingleChoice, and SecretInput fields while ResetCommand (Ctrl+D) restores all defaults with ModifiedCount = 0" {
              let rawOptionalChoice = System.CommandLine.Option<string>("--channel")
              let optionalChoiceOpt =
                  rawOptionalChoice
                  |> Opt.raw (InputValueKind.Choice [| "stable"; "preview"; "nightly" |]) Ranvier.Dag.Hasher.string

              let tagOpt = Opt.stringOption "--tag"
              let cfgOpt = Opt.string "--configuration" |> Opt.def "Release"
              let flagOpt = Opt.flag "--no-restore"
              let secretOpt =
                  Opt.stringOption "--token"
                  |> Opt.defFromEnv "MY_TOKEN"
                  |> Opt.sensitive

              let app =
                  cli {
                      cliName "pack-cli"

                      command "pack" {
                          yield reserve optionalChoiceOpt

                          let! _t = tagOpt
                          and! _c = cfgOpt
                          and! _f = flagOpt
                          and! _s = secretOpt
                          return 0
                      }
                  }

              let schema = app.BuildSchema (envReader = mapEnv [ "MY_TOKEN", "from-env" ])
              let store = CommandFormStore (schema.Command, Set.empty)

              // Modify all fields
              store.UpdateField "pack" "--tag" (function
                  | ScalarInput (k, _, _, defV, _) -> ScalarInput (k, "rc1", true, defV, None)
                  | other -> other)

              store.UpdateField "pack" "--channel" (function
                  | SingleChoice (cs, u, _, defV) -> SingleChoice (cs, u, Some "nightly", defV)
                  | other -> other)

              store.UpdateField "pack" "--token" (function
                  | SecretInput (hasEnv, _) -> SecretInput (hasEnv, Some "override-tok")
                  | other -> other)

              store.UpdateField "pack" "--configuration" (function
                  | ScalarInput (k, _, _, defV, _) -> ScalarInput (k, "Debug", true, defV, None)
                  | other -> other)

              store.UpdateField "pack" "--no-restore" (function
                  | BoolToggle (_, defV) -> BoolToggle (true, defV)
                  | other -> other)

              Expect.equal (store.Synthesize "pack-cli" "pack").ModifiedCount 5 "Expected 5 modified fields before ClearField"

              // ClearField (Ctrl+U) on optional --tag, --channel, and --token unsets them
              store.ClearField "pack" "--tag"
              store.ClearField "pack" "--channel"
              store.ClearField "pack" "--token"

              let afterClearFields = store.GetFields "pack"

              match (findField afterClearFields "--tag").Control with
              | ScalarInput (_, "", false, None, None) -> ()
              | other -> failtest $"Expected --tag unset after ClearField, got {other}"

              match (findField afterClearFields "--channel").Control with
              | SingleChoice (_, true, None, None) -> ()
              | other -> failtest $"Expected --channel unset (None) after ClearField, got {other}"

              match (findField afterClearFields "--token").Control with
              | SecretInput (true, None) -> ()
              | other -> failtest $"Expected --token override cleared (SecretInput(true, None)), got {other}"

              let afterClearSynth = store.Synthesize "pack-cli" "pack"
              Expect.equal afterClearSynth.ModifiedCount 2 "Expected remaining 2 modified fields (--configuration and --no-restore)"

              // ResetCommand (Ctrl+D) restores all defaults with ModifiedCount = 0
              store.ResetCommand "pack"
              let afterResetSynth = store.Synthesize "pack-cli" "pack"
              Expect.equal afterResetSynth.ModifiedCount 0 "Expected ModifiedCount = 0 after ResetCommand"
              Expect.equal afterResetSynth.ExecutionArgs [| "pack" |] "Expected ExecutionArgs restored to bare command path"
              Expect.equal afterResetSynth.DisplayPreview "pack-cli pack" "Expected DisplayPreview restored to bare command"

              match (findField (store.GetFields "pack") "--configuration").Control with
              | ScalarInput (_, "Release", true, Some "Release", None) -> ()
              | other -> failtest $"Expected --configuration restored to 'Release', got {other}"

              match (findField (store.GetFields "pack") "--no-restore").Control with
              | BoolToggle (false, false) -> ()
              | other -> failtest $"Expected --no-restore restored to false, got {other}"
          }

          test "ClearField and unset UpdateField on defaulted ScalarInput restore schema default with ModifiedCount = 0 and matching CliApp.Invoke" {
              let mutable observedCfg = ""
              let mutable observedOffset = -999
              let mutable observedTag: string option = None

              let cfgOpt = Opt.string "--configuration" |> Opt.def "Release"
              let offsetOpt = Opt.int "--offset" |> Opt.def 10
              let tagOpt = Opt.stringOption "--tag"

              let app =
                  cli {
                      cliName "def-scalar-cli"

                      command "build" {
                          let! c = cfgOpt
                          and! o = offsetOpt
                          and! t = tagOpt

                          observedCfg <- c
                          observedOffset <- o
                          observedTag <- t
                          return 0
                      }
                  }

              let store = CommandFormStore ((app.BuildSchema ()).Command, Set.empty)

              store.UpdateField "build" "--configuration" (function
                  | ScalarInput (k, _, _, defV, _) -> ScalarInput (k, "Debug", true, defV, None)
                  | other -> other)

              store.UpdateField "build" "--offset" (function
                  | ScalarInput (k, _, _, defV, _) -> ScalarInput (k, "42", true, defV, None)
                  | other -> other)

              store.UpdateField "build" "--tag" (function
                  | ScalarInput (k, _, _, defV, _) -> ScalarInput (k, "rc2", true, defV, None)
                  | other -> other)

              Expect.equal (store.Synthesize "def-scalar-cli" "build").ModifiedCount 3 "Expected 3 modified fields"

              // ClearField on defaulted "--configuration" restores ("Release", true, Some "Release", None) with 0 phantom modification
              store.ClearField "build" "--configuration"

              match (findField (store.GetFields "build") "--configuration").Control with
              | ScalarInput (InputValueKind.String, "Release", true, Some "Release", None) -> ()
              | other -> failtest $"Expected defaulted --configuration restored to ('Release', true, Some 'Release', None), got {other}"

              // UpdateField setting isSet = false on defaulted "--offset" also restores ("10", true, Some "10", None)
              store.UpdateField "build" "--offset" (function
                  | ScalarInput (k, _, _, defV, _) -> ScalarInput (k, "", false, defV, None)
                  | other -> other)

              match (findField (store.GetFields "build") "--offset").Control with
              | ScalarInput (InputValueKind.Integer, "10", true, Some "10", None) -> ()
              | other -> failtest $"Expected defaulted --offset normalized to ('10', true, Some '10', None), got {other}"

              // ClearField on truly unsettable "--tag" (defaultVal = None) keeps ("", false, None, None)
              store.ClearField "build" "--tag"

              match (findField (store.GetFields "build") "--tag").Control with
              | ScalarInput (InputValueKind.String, "", false, None, None) -> ()
              | other -> failtest $"Expected unsettable --tag cleared to ('', false, None, None), got {other}"

              let synth = store.Synthesize "def-scalar-cli" "build"
              Expect.equal synth.ModifiedCount 0 "Expected ModifiedCount = 0 after clearing defaulted and unsettable scalars"
              Expect.equal synth.ExecutionArgs [| "build" |] "Expected bare command path when all fields match defaults"

              let res = app.Invoke (synth.ExecutionArgs)
              Expect.equal res.ExitCode 0 "Expected Invoke to succeed"
              Expect.equal
                  (observedCfg, observedOffset, observedTag)
                  ("Release", 10, None)
                  "Expected resolved CLI values to match restored form defaults"
          }

          test "Emptying defaulted MultiChoice and TokenList options synthesizes bare flags that override non-empty defaults to [] in CliApp.Invoke" {
              let mutable observedProjects: string list = [ "UNSET" ]
              let mutable observedChecks: CheckTarget list = [ Tui ]
              let mutable observedTarget = ""

              let projectsOpt =
                  Opt.strings "--project"
                  |> Opt.def [ "a.fsproj"; "b.fsproj" ]
              let checksOpt =
                  Opt.manyChoices "--check" [ "core", Core; "dag", Dag; "tui", Tui ]
                  |> Opt.def [ Core; Dag ]
              let targetArg = Arg.string "target" |> Arg.def "all"

              let app =
                  cli {
                      cliName "empty-multi-cli"

                      command "test" {
                          let! p = projectsOpt
                          and! c = checksOpt
                          and! t = targetArg

                          observedProjects <- p
                          observedChecks <- c
                          observedTarget <- t
                          return 0
                      }
                  }

              let store = CommandFormStore ((app.BuildSchema ()).Command, Set.empty)

              // Baseline unmodified run uses non-empty defaults
              let initSynth = store.Synthesize "empty-multi-cli" "test"
              Expect.equal initSynth.ModifiedCount 0 "Expected ModifiedCount = 0 initially"
              let initRes = app.Invoke (initSynth.ExecutionArgs)
              Expect.equal initRes.ExitCode 0 "Expected baseline Invoke to succeed"
              Expect.equal
                  (observedProjects, observedChecks, observedTarget)
                  ([ "a.fsproj"; "b.fsproj" ], [ Core; Dag ], "all")
                  "Expected baseline defaults"

              // Deselect all items on --check and empty --project via UpdateField (plus set positional target to verify '--' separation!)
              store.UpdateField "test" "--project" (function
                  | TokenList (_, defItems) -> TokenList ([], defItems)
                  | other -> other)

              store.UpdateField "test" "--check" (function
                  | MultiChoice (cs, _, defSet) -> MultiChoice (cs, Set.empty, defSet)
                  | other -> other)

              store.UpdateField "test" "target" (function
                  | ScalarInput (k, _, _, defV, _) -> ScalarInput (k, "unit", true, defV, None)
                  | other -> other)

              let emptySynth = store.Synthesize "empty-multi-cli" "test"
              Expect.isEmpty emptySynth.ValidationErrors "Expected zero validation errors when emptying optional MultiChoice/TokenList"
              Expect.equal emptySynth.ModifiedCount 3 "Expected 3 modified fields"
              Expect.contains emptySynth.ExecutionArgs "--project" "Expected bare --project flag in ExecutionArgs"
              Expect.contains emptySynth.ExecutionArgs "--check" "Expected bare --check flag in ExecutionArgs"

              use errW = new StringWriter (NewLine = "\n")
              let emptyRes = app.Invoke (emptySynth.ExecutionArgs, error = errW)
              Expect.equal emptyRes.ExitCode 0 $"Expected Invoke with bare multi-value flags to succeed, stderr: {errW}"
              Expect.equal observedProjects [] "Expected bare --project to override non-empty default to []"
              Expect.equal observedChecks [] "Expected bare --check to override non-empty default to []"
              Expect.equal observedTarget "unit" "Expected positional 'target' preserved after bare ZeroOrMore flags"

              // ResetCommand restores non-empty defaults, and ClearField (Ctrl+U) also clears defaulted MultiChoice/TokenList to []
              store.ResetCommand "test"
              Expect.equal (store.Synthesize "empty-multi-cli" "test").ModifiedCount 0 "Expected ModifiedCount = 0 after ResetCommand"
              store.ClearField "test" "--project"
              store.ClearField "test" "--check"
              let clearMultiSynth = store.Synthesize "empty-multi-cli" "test"
              Expect.equal clearMultiSynth.ModifiedCount 2 "Expected ModifiedCount = 2 after ClearField on defaulted MultiChoice/TokenList"
              let clearMultiRes = app.Invoke (clearMultiSynth.ExecutionArgs, error = errW)
              Expect.equal clearMultiRes.ExitCode 0 "Expected Invoke after ClearField on MultiChoice/TokenList to succeed"
              Expect.equal
                  (observedProjects, observedChecks, observedTarget)
                  ([], [], "all")
                  "Expected ClearField to override both list defaults to []"
          }

          test "Zero-token earlier positional slots produce ValidationErrors instead of shifting later positional arguments in Synthesize" {
              // Case A: Unset optional ScalarInput at slot 0 before set optional ScalarInput at slot 1
              let mutable observedPair: (string option * string option) = (None, None)
              let firstArg = Arg.stringOption "first"
              let secondArg = Arg.stringOption "second"

              let pairApp =
                  cli {
                      cliName "pos-cli"

                      command "copy" {
                          let! a = firstArg
                          and! b = secondArg
                          observedPair <- (a, b)
                          return 0
                      }
                  }

              let pairStore = CommandFormStore ((pairApp.BuildSchema ()).Command, Set.empty)

              pairStore.UpdateField "copy" "second" (function
                  | ScalarInput (k, _, _, defV, _) -> ScalarInput (k, "dest-only", true, defV, None)
                  | other -> other)

              let shiftedSynth = pairStore.Synthesize "pos-cli" "copy"
              Expect.isTrue
                  (shiftedSynth.ValidationErrors
                   |> List.exists (fun (k, _) -> k = "first"))
                  $"Expected ValidationErrors on 'first' when 'second' is set while 'first' is unset, got {shiftedSynth.ValidationErrors}"

              // Setting 'first' resolves the positional gap and binds both slots accurately in CliApp.Invoke
              pairStore.UpdateField "copy" "first" (function
                  | ScalarInput (k, _, _, defV, _) -> ScalarInput (k, "src-val", true, defV, None)
                  | other -> other)

              let alignedSynth = pairStore.Synthesize "pos-cli" "copy"
              Expect.isEmpty alignedSynth.ValidationErrors $"Expected zero ValidationErrors once 'first' is set, got {alignedSynth.ValidationErrors}"
              let pairRes = pairApp.Invoke (alignedSynth.ExecutionArgs)
              Expect.equal pairRes.ExitCode 0 "Expected aligned Invoke to succeed"
              Expect.equal observedPair (Some "src-val", Some "dest-only") "Expected exact positional slot alignment"

              // Case B: Unoverridden sensitive Arg at slot 0 (with masked default) before modified Arg at slot 1
              let mutable observedSecPair = ("", "")
              let secFirstArg =
                  Arg.string "secret-token"
                  |> Arg.def "masked-default-sec"
                  |> Arg.sensitive
              let regionArg = Arg.string "region" |> Arg.def "us-east"

              let secApp =
                  cli {
                      cliName "sec-pos-cli"

                      command "deploy" {
                          let! tok = secFirstArg
                          and! reg = regionArg
                          observedSecPair <- (tok, reg)
                          return 0
                      }
                  }

              let secStore = CommandFormStore ((secApp.BuildSchema ()).Command, Set.empty)

              secStore.UpdateField "deploy" "region" (function
                  | ScalarInput (k, _, _, defV, _) -> ScalarInput (k, "eu-west", true, defV, None)
                  | other -> other)

              let unoverriddenSecSynth = secStore.Synthesize "sec-pos-cli" "deploy"
              Expect.isTrue
                  (unoverriddenSecSynth.ValidationErrors
                   |> List.exists (fun (k, _) -> k = "secret-token"))
                  $"Expected ValidationErrors on unoverridden 'secret-token' at slot 0 when slot 1 is modified, got {unoverriddenSecSynth.ValidationErrors}"

              // Providing explicit override on slot 0 unblocks synthesis, masks DisplayPreview, and binds (tok, reg) without shifting
              secStore.UpdateField "deploy" "secret-token" (function
                  | SecretInput (hasEnv, _) -> SecretInput (hasEnv, Some "explicit-sec-value")
                  | other -> other)

              let validSecSynth = secStore.Synthesize "sec-pos-cli" "deploy"
              Expect.isEmpty validSecSynth.ValidationErrors $"Expected zero ValidationErrors, got {validSecSynth.ValidationErrors}"
              Expect.isFalse
                  (validSecSynth.DisplayPreview.Contains ("explicit-sec-value", StringComparison.Ordinal))
                  "Expected secret masked in DisplayPreview"

              let secRes = secApp.Invoke (validSecSynth.ExecutionArgs)
              Expect.equal secRes.ExitCode 0 "Expected deploy Invoke to succeed"
              Expect.equal observedSecPair ("explicit-sec-value", "eu-west") "Expected slot 0 and slot 1 bound without shifting"
          }

          test
              "Dash-prefixed values in ScalarInput, SingleChoice, and SecretInput emit inline --flag=value tokens and parse cleanly via CliApp.Invoke" {
              let mutable observed = ("", "", 0, "")

              let msbuildArgOpt = Opt.string "--msbuild-arg" |> Opt.def "normal"
              let modeOpt =
                  Opt.choices "--mode" [ "standard", "standard"; "-fast", "-fast"; "-strict", "-strict" ]
                  |> Opt.def "standard"
              let offsetOpt = Opt.int "--offset" |> Opt.def 0
              let tokenOpt = Opt.string "--token" |> Opt.sensitive

              let app =
                  cli {
                      cliName "dash-cli"

                      command "build" {
                          let! msb = msbuildArgOpt
                          and! mode = modeOpt
                          and! off = offsetOpt
                          and! tok = tokenOpt

                          observed <- (msb, mode, off, tok)
                          return 0
                      }
                  }

              let store = CommandFormStore ((app.BuildSchema ()).Command, Set.empty)

              store.UpdateField "build" "--msbuild-arg" (function
                  | ScalarInput (k, _, _, defV, _) -> ScalarInput (k, "-p:ContinuousIntegrationBuild=true", true, defV, None)
                  | other -> other)

              store.UpdateField "build" "--mode" (function
                  | SingleChoice (cs, u, _, defV) -> SingleChoice (cs, u, Some "-fast", defV)
                  | other -> other)

              store.UpdateField "build" "--offset" (function
                  | ScalarInput (k, _, _, defV, _) -> ScalarInput (k, "-42", true, defV, None)
                  | other -> other)

              store.UpdateField "build" "--token" (function
                  | SecretInput (hasEnv, _) -> SecretInput (hasEnv, Some "-secret-token")
                  | other -> other)

              let synth = store.Synthesize "dash-cli" "build"
              Expect.isEmpty synth.ValidationErrors $"Expected zero ValidationErrors on dash-prefixed option values, got {synth.ValidationErrors}"
              Expect.contains synth.ExecutionArgs "--msbuild-arg=-p:ContinuousIntegrationBuild=true" "Expected inline --msbuild-arg=-p:... token"
              Expect.contains synth.ExecutionArgs "--mode=-fast" "Expected inline --mode=-fast token"
              Expect.contains synth.ExecutionArgs "--offset=-42" "Expected inline --offset=-42 token"
              Expect.contains synth.ExecutionArgs "--token=-secret-token" "Expected inline --token=-secret-token token"
              Expect.isFalse
                  (synth.DisplayPreview.Contains ("-secret-token", StringComparison.Ordinal))
                  $"DisplayPreview must never leak dash-prefixed secret: {synth.DisplayPreview}"
              Expect.stringContains synth.DisplayPreview "--token=***" "Expected masked '--token=***' in DisplayPreview"

              use errW = new StringWriter (NewLine = "\n")
              let res = app.Invoke (synth.ExecutionArgs, error = errW)
              Expect.equal res.ExitCode 0 $"Expected CliApp.Invoke with dash-prefixed values to exit 0, stderr: {errW}"
              Expect.equal
                  observed
                  ("-p:ContinuousIntegrationBuild=true", "-fast", -42, "-secret-token")
                  "Expected exact dash-prefixed values delivered by System.CommandLine"
          } ]

let private telemetryAndElideTests =
    testList
        "telemetry"
        [ test "SystemTelemetrySampler.Sample reports WorkingSetBytes, MemoryLabel (MB/GB), OsRid, CpuPercent delta, and column-accurate ElidePath" {
              let tp = ManualTimeProvider (1_000_000L)
              let sampler = SystemTelemetrySampler ("C:/wk/ranvier-release/Ranvier.Build", "0.2.0", timeProvider = tp)

              let sample0 = sampler.Sample ()
              Expect.isGreaterThan sample0.WorkingSetBytes 0L "Expected positive WorkingSetBytes"
              Expect.isNonEmpty sample0.MemoryLabel "Expected non-empty MemoryLabel"
              Expect.isTrue
                  (sample0.MemoryLabel.Contains ("MB", StringComparison.Ordinal)
                   || sample0.MemoryLabel.Contains ("GB", StringComparison.Ordinal))
                  $"Expected MemoryLabel in MB or GB, got '{sample0.MemoryLabel}'"
              Expect.isNonEmpty sample0.OsRid "Expected non-empty OsRid"
              Expect.equal sample0.WorkDir "C:/wk/ranvier-release/Ranvier.Build" "Expected WorkDir preserved"
              Expect.equal sample0.VersionLabel "0.2.0" "Expected VersionLabel preserved"
              Expect.equal sample0.CpuPercent ValueNone "Expected ValueNone CpuPercent when zero wall time elapsed"

              tp.Advance (TimeSpan.FromSeconds 1.0)
              let sample1 = sampler.Sample ()

              match sample1.CpuPercent with
              | ValueSome pct -> Expect.isTrue (pct >= 0.0 && pct <= 100.0) $"Expected CpuPercent within [0, 100], got {pct}"
              | ValueNone -> failtest "Expected ValueSome CpuPercent after advancing TimeProvider by 1.0s"

              // Path elision: ASCII path within 16 columns preserving trailing leaf "Ranvier.Build"
              let elided16 = SystemTelemetrySampler.ElidePath 16 "C:/wk/ranvier-release/Ranvier.Build"
              let w16 = (TextRun.prepare elided16).Width
              Expect.isLessThanOrEqual w16 16 $"Expected terminal column width <= 16, got {w16} ('{elided16}')"
              Expect.isTrue
                  (elided16.EndsWith ("Ranvier.Build", StringComparison.Ordinal))
                  $"Expected elided path to end with 'Ranvier.Build', got '{elided16}'"

              // Unelided when maxCols fits full path
              let fullPath = "C:/wk/Ranvier.Build"
              Expect.equal (SystemTelemetrySampler.ElidePath 40 fullPath) fullPath "Expected path unchanged when width <= maxCols"

              // Wide CJK directory segments measured in terminal columns (not UTF-16 length!)
              let cjkParentPath = "C:/wk/日本語のプロジェクト階層/Ranvier.Build"
              let elidedCjkParent = SystemTelemetrySampler.ElidePath 18 cjkParentPath
              let wCjkParent = (TextRun.prepare elidedCjkParent).Width
              Expect.isLessThanOrEqual wCjkParent 18 $"Expected CJK parent path <= 18 cols, got {wCjkParent} ('{elidedCjkParent}')"
              Expect.isTrue
                  (elidedCjkParent.EndsWith ("Ranvier.Build", StringComparison.Ordinal))
                  $"Expected trailing leaf preserved: '{elidedCjkParent}'"

              let cjkLeafPath = "C:/wk/日本語のとても長いフォルダ名"
              for cols in [ 0; 1; 5; 10; 15 ] do
                  let elided = SystemTelemetrySampler.ElidePath cols cjkLeafPath
                  let actualCols = (TextRun.prepare elided).Width
                  Expect.isLessThanOrEqual actualCols (max 0 cols) $"Expected CJK leaf elided width <= {cols}, got {actualCols} ('{elided}')"
          } ]

let tests =
    testList "TuiFormAndTelemetry" [ treeAndSelectionTests; controlMappingAndValidationTests; secretAndClearResetTests; telemetryAndElideTests ]
