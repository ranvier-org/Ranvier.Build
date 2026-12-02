module Ranvier.Build.Tests.InputsTests

open System
open System.CommandLine
open System.Globalization
open System.IO
open System.Threading
open Expecto
open Ranvier.Build

type CheckGroup =
    | All
    | Dotnet
    | Aot

type UnhashablePayload = { Transform: int -> int; Group: CheckGroup; Projects: string list }

let private buildRoot (symbols: RegisteredSymbol list) : RootCommand =
    let root = RootCommand ("test")

    for sym in Input.unionSymbols [ symbols ] do
        match sym.Symbol with
        | :? Option as opt -> root.Add (opt)
        | :? Argument as arg -> root.Add (arg)
        | other -> failwith $"Unexpected symbol type: {other.GetType().FullName}"

    root

let private parseArgs (input: #Input<'T>) (argv: string list) : ParseResult =
    let root = buildRoot input.Symbols
    root.Parse (List.toArray argv)

let private parseAndRead (redactor: Redactor) (input: #Input<'T>) (argv: string list) : 'T =
    let pr = parseArgs input argv

    if pr.Errors.Count > 0 then
        let joined = String.Join ("; ", [ for e in pr.Errors -> e.Message ])
        failtest $"Expected 0 parse errors for argv={argv}, got {pr.Errors.Count}: {joined}"

    input.Read (pr, redactor)

let hierarchyAndDedupTests =
    testList
        "hierarchy-and-dedup"
        [ test "Opt<string> and Arg<string> pass directly to #Input<string> without wrapper and deduplicate shared symbols" {
              let readUpper (src: #Input<string>) (argv: string list) =
                  let value = parseAndRead (Redactor ()) src argv
                  value.ToUpperInvariant ()

              let cfgOpt =
                  Opt.string "--config"
                  |> Opt.alias "-c"
                  |> Opt.def "release"

              let targetArg = Arg.string "target" |> Arg.def "build"

              Expect.equal (readUpper cfgOpt [ "-c"; "debug" ]) "DEBUG" "Expected Opt<string> accepted directly as #Input<string>"

              Expect.equal (readUpper targetArg [ "pack" ]) "PACK" "Expected Arg<string> accepted directly as #Input<string>"

              let stageAInput = cfgOpt |> Input.map (fun c -> $"stageA:{c}")
              let stageBInput = Input.zip cfgOpt targetArg

              let combined = Input.unionSymbols [ stageAInput.Symbols; stageBInput.Symbols ]

              Expect.equal combined.Length 2 "Expected shared cfgOpt deduplicated so total symbols = 2 (cfgOpt + targetArg)"

              Expect.isTrue (obj.ReferenceEquals (combined[0].Symbol, cfgOpt.Symbol.Symbol)) "Expected first-seen order preserved (cfgOpt first)"

              Expect.isTrue (obj.ReferenceEquals (combined[1].Symbol, targetArg.Symbol.Symbol)) "Expected targetArg second"

              let onlyShared = Input.unionSymbols [ stageAInput.Symbols; (cfgOpt |> Input.map id).Symbols ]

              Expect.equal onlyShared.Length 1 "Expected two inputs sharing one Opt to deduplicate to 1 RegisteredSymbol"
          }

          test "modifiers produce independent immutable Opt and Arg instances without mutating earlier bindings" {
              let baseOpt = Opt.string "--mode"

              let debugOpt =
                  baseOpt
                  |> Opt.def "debug"
                  |> Opt.description "Debug mode"

              let prodOpt = baseOpt |> Opt.def "prod" |> Opt.sensitive

              Expect.equal debugOpt.Symbol.IsSensitive false "Expected debugOpt not sensitive"
              Expect.equal (debugOpt.Symbol.DefaultPreview ()) (ValueSome "debug") "Expected debugOpt default preview"
              Expect.equal prodOpt.Symbol.IsSensitive true "Expected prodOpt sensitive"
              Expect.equal (prodOpt.Symbol.DefaultPreview ()) (ValueSome "***") "Expected prodOpt default masked"

              let prBaseMissing = parseArgs baseOpt []

              Expect.isGreaterThan prBaseMissing.Errors.Count 0 "Expected unmodified Opt.string without default to remain required"

              Expect.equal (parseAndRead (Redactor ()) debugOpt []) "debug" "Expected debugOpt default"
              Expect.equal (parseAndRead (Redactor ()) prodOpt []) "prod" "Expected prodOpt default"
          } ]

let choicesTests =
    testList
        "choices"
        [ test "Opt.choices resolves default when omitted, parses valid choice, and records parse error without throwing on unknown token" {
              let groupOpt =
                  Opt.choices "--group" [ "all", All; "dotnet", Dotnet; "aot", Aot ]
                  |> Opt.def All

              Expect.equal groupOpt.Symbol.Choices [| "all"; "dotnet"; "aot" |] "Expected Choices metadata populated"

              Expect.equal groupOpt.Symbol.Kind (InputValueKind.Choice [| "all"; "dotnet"; "aot" |]) "Expected Choice kind"

              Expect.equal (groupOpt.Symbol.DefaultPreview ()) (ValueSome "all") "Expected DefaultPreview to resolve choice key 'all'"

              Expect.equal (parseAndRead (Redactor ()) groupOpt []) All "Expected All when omitted"

              Expect.equal (parseAndRead (Redactor ()) groupOpt [ "--group"; "aot" ]) Aot "Expected Aot for --group aot"

              let prUnknown = parseArgs groupOpt [ "--group"; "unknown" ]

              Expect.isGreaterThan prUnknown.Errors.Count 0 "Expected System.CommandLine parse error on unknown choice"

              let prWrongCase = parseArgs groupOpt [ "--group"; "AOT" ]
              Expect.isGreaterThan prWrongCase.Errors.Count 0 "Expected ordinalOpt.choices to reject mismatched case"
          }

          test "Opt.choicesIgnoreCase matches case-insensitively and registers completions" {
              let cfgOpt =
                  Opt.choicesIgnoreCase "-c" [ "Debug", 1; "Release", 2 ]
                  |> Opt.alias "--configuration"
                  |> Opt.def 2

              Expect.equal (parseAndRead (Redactor ()) cfgOpt [ "-c"; "debug" ]) 1 "Expected lowercase 'debug' matched"

              Expect.equal (parseAndRead (Redactor ()) cfgOpt [ "--configuration"; "RELEASE" ]) 2 "Expected uppercase 'RELEASE' matched"

              let root = buildRoot cfgOpt.Symbols
              let pr = root.Parse ("-c ")
              let labels = [ for item in pr.GetCompletions () -> item.Label ]
              Expect.contains labels "Debug" "Expected completion 'Debug'"
              Expect.contains labels "Release" "Expected completion 'Release'"
          }

          test "Opt.manyChoices parses multi-token and repeated-flag invocations with zero reflection" {
              let projOpt =
                  Opt.manyChoices "--project" [ "core", 1; "dag", 2; "wire", 3 ]
                  |> Opt.alias "-p"

              Expect.equal
                  projOpt.Symbol.Kind
                  (InputValueKind.ValueList (InputValueKind.Choice [| "core"; "dag"; "wire" |]))
                  "Expected ValueList(Choice) kind"

              Expect.equal (parseAndRead (Redactor ()) projOpt []) [] "Expected empty list when omitted"

              Expect.equal (parseAndRead (Redactor ()) projOpt [ "--project"; "core"; "dag" ]) [ 1; 2 ] "Expected [1; 2] for --project core dag"

              Expect.equal (parseAndRead (Redactor ()) projOpt [ "-p"; "core"; "-p"; "dag" ]) [ 1; 2 ] "Expected [1; 2] for -p core -p dag"

              let prBad = parseArgs projOpt [ "--project"; "core"; "bogus" ]

              Expect.isGreaterThan prBad.Errors.Count 0 "Expected parse error when any token in manyChoices is unknown"
          } ]

let envAndSensitivityTests =
    testList
        "env-and-sensitivity"
        [ test "Opt.defFromEnv reads lazily per parse, masks sensitive default, and ignores unset or blank values in Redactor" {
              let mutable currentEnv: Map<string, string> = Map.empty

              let envReader (key: string) =
                  Map.tryFind key currentEnv

              let apiKeyOpt =
                  Opt.stringOption "--nuget-key"
                  |> Opt.defFromEnv envReader "NUGET_API_KEY"
                  |> Opt.sensitive

              Expect.isTrue apiKeyOpt.Symbol.IsSensitive "Expected IsSensitive = true"

              // 1. Unset env var -> None, DefaultPreview = ValueNone, Redactor stays empty (Review Focus #2)
              Expect.equal (apiKeyOpt.Symbol.DefaultPreview ()) ValueNone "Expected ValueNone DefaultPreview when env var is unset"

              let rUnset = Redactor ()
              Expect.equal (parseAndRead rUnset apiKeyOpt []) None "Expected None when env var is unset"
              Expect.isEmpty (rUnset.Snapshot ()) "Expected unset sensitive env var to register nothing in Redactor"

              // 2. Blank / whitespace-only env var -> None, DefaultPreview = ValueNone, Redactor stays empty (Review Focus #2)
              currentEnv <- Map.ofList [ "NUGET_API_KEY", "   \t  " ]

              Expect.equal (apiKeyOpt.Symbol.DefaultPreview ()) ValueNone "Expected ValueNone DefaultPreview when env var is whitespace"

              let rBlank = Redactor ()
              Expect.equal (parseAndRead rBlank apiKeyOpt []) None "Expected whitespace env var treated as None"

              Expect.isEmpty (rBlank.Snapshot ()) "Expected whitespace sensitive env var to register nothing in Redactor"

              // Also verify explicit blank CLI value never registers whitespace in Redactor
              let rBlankCli = Redactor ()

              Expect.equal (parseAndRead rBlankCli apiKeyOpt [ "--nuget-key"; "   " ]) (Some "   ") "Expected explicit CLI arg preserved"

              Expect.isEmpty (rBlankCli.Snapshot ()) "Expected blank CLI secret never registered in Redactor"

              // 3. Populated env var -> lazy read picks up new value, DefaultPreview masks as "***", Redactor registers secret
              currentEnv <- Map.ofList [ "NUGET_API_KEY", "secret-key-v1" ]

              Expect.equal (apiKeyOpt.Symbol.DefaultPreview ()) (ValueSome "***") "Expected sensitive DefaultPreview masked as '***'"

              let rSet1 = Redactor ()

              Expect.equal (parseAndRead rSet1 apiKeyOpt []) (Some "secret-key-v1") "Expected lazy read of secret-key-v1"

              Expect.equal (rSet1.Snapshot ()) [| "secret-key-v1" |] "Expected secret-key-v1 registered in Redactor"

              Expect.equal (rSet1.Mask "push --key secret-key-v1") "push --key ***" "Expected Redactor to mask secret-key-v1"

              // 4. Env var rotated on next parse without re-declaring Opt -> picks up rotated value
              currentEnv <- Map.ofList [ "NUGET_API_KEY", "secret-key-v2" ]
              let rSet2 = Redactor ()

              Expect.equal (parseAndRead rSet2 apiKeyOpt []) (Some "secret-key-v2") "Expected lazy read of rotated secret-key-v2"

              Expect.equal (rSet2.Snapshot ()) [| "secret-key-v2" |] "Expected rotated secret registered in fresh Redactor"

              // 5. Explicit CLI flag overrides env var and registers CLI secret instead of env var
              let rOverride = Redactor ()

              Expect.equal
                  (parseAndRead rOverride apiKeyOpt [ "--nuget-key"; "cli-override-key" ])
                  (Some "cli-override-key")
                  "Expected CLI argument to override env var"

              Expect.equal (rOverride.Snapshot ()) [| "cli-override-key" |] "Expected only resolved CLI secret registered in Redactor"

              // 6. Default process-env overload compiles and resolves unset unique variable to None
              let defaultEnvOpt =
                  Opt.stringOption "--missing-env"
                  |> Opt.defFromEnv $"__RANVIER_UNSET_{Guid.NewGuid ():N}__"
                  |> Opt.sensitive

              let rDefault = Redactor ()

              Expect.equal (parseAndRead rDefault defaultEnvOpt []) None "Expected unset process env var to resolve to None"

              Expect.isEmpty (rDefault.Snapshot ()) "Expected nothing registered in Redactor"
          } ]

module private DagSnapshotVerify =
    open Ranvier.Dag

    let verifySnapshots (symbols: RegisteredSymbol list) (snap1: Snapshot) (snap2: Snapshot) (snap3: Snapshot) (snap4: Snapshot) =
        use engine = new Engine ()

        let derivedRule =
            Rule.derived "test-composite-leaf-rule" (Retention.Count 8) Hasher.unit (fun () ->
                computed {
                    let! hashes =
                        symbols
                        |> Computed.traverse (fun sym -> sym.DemandSnapshotHash ())

                    return hashes.Length
                })

        let n1 = engine.NewSession(snap1).DemandSync(derivedRule, ())
        Expect.equal (engine.RunsOf derivedRule) 1 "Expected initial computation on snap1"

        let n2 = engine.NewSession(snap2).DemandSync(derivedRule, ())
        Expect.equal n2.Hash n1.Hash "Expected identical Ranvier.Dag derived digest for equal option values"
        Expect.equal (engine.RunsOf derivedRule) 1 "Expected memoized hit (0 recomputations) on snap2"

        let n3 = engine.NewSession(snap3).DemandSync(derivedRule, ())

        Expect.notEqual n3.Hash n2.Hash "Expected distinct Ranvier.Dag derived digest when High-durability option changes"

        Expect.equal (engine.RunsOf derivedRule) 2 "Expected recomputation when High-durability option changes"

        let n4 = engine.NewSession(snap4).DemandSync(derivedRule, ())

        Expect.notEqual n4.Hash n3.Hash "Expected distinct Ranvier.Dag derived digest when Low-durability option changes"

        Expect.equal (engine.RunsOf derivedRule) 3 "Expected recomputation when Low-durability option changes"

let snapshotTests =
    testList
        "snapshot"
        [ test
              "Input.buildSnapshot defaults to High durability, honours Opt.durability Low, and hashes leaf inputs for unhashable Input.map projections" {
              let groupOpt =
                  Opt.choices "--group" [ "all", All; "dotnet", Dotnet; "aot", Aot ]
                  |> Opt.def All

              let projOpt =
                  Opt.strings "--project"
                  |> Opt.alias "-p"
                  |> Opt.durability Ranvier.Dag.InputDurability.Low

              let secretOpt =
                  Opt.string "--token"
                  |> Opt.def "tok-alpha"
                  |> Opt.sensitive

              Expect.equal groupOpt.Symbol.Durability Ranvier.Dag.InputDurability.High "Expected default durability to be InputDurability.High"

              Expect.equal projOpt.Symbol.Durability Ranvier.Dag.InputDurability.Low "Expected Opt.durability Low reflected on RegisteredSymbol"

              // Project into an unhashable custom record containing a function value (int -> int)
              let composite: Input<UnhashablePayload> =
                  input {
                      let! g = groupOpt
                      and! ps = projOpt
                      and! _tok = secretOpt

                      let mult =
                          match g with
                          | All -> 1
                          | Dotnet -> 2
                          | Aot -> 3

                      return { Transform = (fun x -> x * mult); Group = g; Projects = ps }
                  }

              let root = buildRoot composite.Symbols

              let buildSnap (argv: string array) =
                  let pr = root.Parse (argv)
                  Expect.equal pr.Errors.Count 0 "Expected 0 parse errors"
                  let red = Redactor ()
                  let snap = Input.buildSnapshot composite.Symbols pr red
                  snap, red, composite.Read (pr, red)

              // Run 1: omitted --group (defaults to All) and -p core
              let snap1, red1, val1 = buildSnap [| "-p"; "core" |]
              Expect.equal (val1.Transform 10) 10 "Expected All -> x * 1"

              Expect.equal (red1.Snapshot ()) [| "tok-alpha" |] "Expected buildSnapshot to register sensitive leaf value in Redactor"

              // Run 2: explicit --group all and -p core -> equal leaf option values
              let snap2, _, _ = buildSnap [| "--group"; "all"; "--project"; "core" |]

              // Run 3: changed --group aot -> High durability leaf changes
              let snap3, _, val3 = buildSnap [| "--group"; "aot"; "--project"; "core" |]
              Expect.equal (val3.Transform 10) 30 "Expected Aot -> x * 3"

              // Run 4: changed -p dag -> Low durability leaf changes
              let snap4, _, _ = buildSnap [| "--group"; "aot"; "--project"; "dag" |]

              for sym in composite.Symbols do
                  Expect.equal
                      (sym.TryGetSnapshotHash snap1)
                      (sym.TryGetSnapshotHash snap2)
                      $"Expected equal leaf digest for {sym.Symbol.Name} when resolved values match"

              Expect.notEqual
                  (groupOpt.Symbol.TryGetSnapshotHash snap2)
                  (groupOpt.Symbol.TryGetSnapshotHash snap3)
                  "Expected distinct leaf digest when --group changes from All to Aot"

              Expect.notEqual
                  (projOpt.Symbol.TryGetSnapshotHash snap3)
                  (projOpt.Symbol.TryGetSnapshotHash snap4)
                  "Expected distinct leaf digest when --project changes from core to dag"

              // Verify end-to-end with a real Ranvier.Dag.Engine + Session + Rule demanding all leaf symbols
              DagSnapshotVerify.verifySnapshots composite.Symbols snap1 snap2 snap3 snap4
          } ]

let scalarAndCombinatorTests =
    testList
        "scalars-and-combinators"
        [ test "covers Opt scalar factories, modifiers, validation, and culture-invariant float parsing" {
              let prevCulture = Thread.CurrentThread.CurrentCulture

              try
                  Thread.CurrentThread.CurrentCulture <- CultureInfo.GetCultureInfo ("fr-FR")

                  let flagOpt =
                      Opt.flag "--quick"
                      |> Opt.aliases [ "-q"; "--fast" ]
                      |> Opt.description "Quick mode"
                      |> Opt.recursive
                      |> Opt.hidden

                  let intOpt =
                      Opt.int "--port"
                      |> Opt.helpName "PORT"
                      |> Opt.def 8080
                      |> Opt.validate (fun p ->
                          if p >= 1 && p <= 65535 then
                              Ok ()
                          else
                              Error "Port out of range")

                  let intOptMaybe = Opt.intOption "--workers"
                  let int64Opt = Opt.int64 "--budget" |> Opt.def 1048576L
                  let floatOpt = Opt.float "--scale" |> Opt.def 1.5

                  let fileOpt =
                      Opt.file "--manifest"
                      |> Opt.def (FileInfo ("paket.dependencies"))

                  let dirOpt =
                      Opt.dir "--out"
                      |> Opt.def (DirectoryInfo ("artifacts"))

                  let semverOpt =
                      Opt.parse "--ver" "SEMVER" (fun s ->
                          if s.StartsWith ("v", StringComparison.Ordinal) then
                              Ok (s.Substring 1)
                          else
                              Error "Version must start with 'v'")
                      |> Opt.def "0.1.0"

                  let rawUnderlying = Option<int>("--raw-num")
                  rawUnderlying.DefaultValueFactory <- Func<Parsing.ArgumentResult, int>(fun _ -> 7)

                  let rawOpt =
                      rawUnderlying
                      |> Opt.raw InputValueKind.Integer Ranvier.Dag.Hasher.int

                  let allInput =
                      input {
                          let! q = flagOpt
                          and! p = intOpt
                          and! w = intOptMaybe
                          and! b = int64Opt
                          and! s = floatOpt
                          and! f = fileOpt
                          and! d = dirOpt
                          and! v = semverOpt
                          and! r = rawOpt
                          return (q, p, w, b, s, f.Name, d.Name, v, r)
                      }

                  let actual =
                      parseAndRead
                          (Redactor ())
                          allInput
                          [ "--fast"
                            "--port"
                            "443"
                            "--workers"
                            "8"
                            "--budget"
                            "9000000000"
                            "--scale"
                            "2.25"
                            "--manifest"
                            "foo/app.fsproj"
                            "--out"
                            "bin/release"
                            "--ver"
                            "v1.2.3"
                            "--raw-num"
                            "99" ]

                  Expect.equal
                      actual
                      (true, 443, Some 8, 9000000000L, 2.25, "app.fsproj", "release", "1.2.3", 99)
                      "Expected all Opt factories to parse cleanly under fr-FR culture"

                  // Validate error paths do not throw when CustomParser or Validator rejects input
                  let prOutOfRange = parseArgs intOpt [ "--port"; "70000" ]
                  Expect.equal prOutOfRange.Errors.Count 1 "Expected validator error on port 70000"

                  let prNotInt = parseArgs intOpt [ "--port"; "not-an-int" ]
                  Expect.equal prNotInt.Errors.Count 1 "Expected CustomParser error without crashing validator"

                  let prBadVer = parseArgs semverOpt [ "--ver"; "1.2.3" ]
                  Expect.equal prBadVer.Errors.Count 1 "Expected Opt.parse error recorded via AddError"

                  // Bare flag without value token on validated/custom-parsed options must report parse error without throwing
                  for bareFlag, optSym in
                      [ "--port", intOpt.Symbol
                        "--budget", (int64Opt |> Opt.validate (fun _ -> Ok ())).Symbol
                        "--scale", (floatOpt |> Opt.validate (fun _ -> Ok ())).Symbol
                        "--manifest", (fileOpt |> Opt.validate (fun _ -> Ok ())).Symbol
                        "--out", (dirOpt |> Opt.validate (fun _ -> Ok ())).Symbol
                        "--ver", (semverOpt |> Opt.validate (fun _ -> Ok ())).Symbol ] do
                      let root = buildRoot [ optSym ]
                      let prBare = root.Parse ([| bareFlag |])

                      Expect.isGreaterThan prBare.Errors.Count 0 $"Expected parse error (not exception) for bare {bareFlag}"

                  let validatedChoices =
                      Opt.choices "--env" [ "dev", 1; "prod", 2 ]
                      |> Opt.def 1
                      |> Opt.validate (fun _ -> Ok ())

                  let prBareChoice = parseArgs validatedChoices [ "--env" ]

                  Expect.isGreaterThan prBareChoice.Errors.Count 0 "Expected parse error (not exception) for bare --env"

                  // Also verify non-defaulted validated Opt.* and Arg.* do not crash on missing token / empty argv
                  let noDefIntOpt =
                      Opt.int "--req-port"
                      |> Opt.validate (fun p -> if p > 0 then Ok () else Error "bad")

                  Expect.isGreaterThan (parseArgs noDefIntOpt []).Errors.Count 0 "Expected required error for omitted --req-port"

                  Expect.isGreaterThan (parseArgs noDefIntOpt [ "--req-port" ]).Errors.Count 0 "Expected missing-arg error for bare --req-port"

                  let noDefIntArg =
                      Arg.int "req-count"
                      |> Arg.validate (fun n -> if n > 0 then Ok () else Error "bad")

                  Expect.isGreaterThan (parseArgs noDefIntArg []).Errors.Count 0 "Expected missing-arg error for omitted req-count"

                  // Zero-token CustomParser invocation (ZeroOrOne option without default passed bare flag) must add error rather than throwing ArgumentOutOfRangeException
                  let zeroOrOneInt =
                      Opt.int "--opt-port"
                      |> Opt.validate (fun _ -> Ok ())

                  zeroOrOneInt.Option.Arity <- ArgumentArity.ZeroOrOne
                  let prZeroTok = parseArgs zeroOrOneInt [ "--opt-port" ]

                  Expect.isGreaterThan
                      prZeroTok.Errors.Count
                      0
                      "Expected zero-token CustomParser to record parse error instead of throwing ArgumentOutOfRangeException"

                  let reqOpt =
                      Opt.string "--must"
                      |> Opt.def "fallback"
                      |> Opt.required

                  let prMissingReq = parseArgs reqOpt []
                  Expect.equal prMissingReq.Errors.Count 1 "Expected Opt.required to enforce CLI presence"
              finally
                  Thread.CurrentThread.CurrentCulture <- prevCulture
          }

          test "covers Arg factories, modifiers, validation, sensitivity, and Input applicative combinators" {
              let cmdArg =
                  Arg.choices "mode" [ "run", 10; "check", 20 ]
                  |> Arg.description "Execution mode"
                  |> Arg.def 10

              let countArg =
                  Arg.int "count"
                  |> Arg.def 2
                  |> Arg.validate (fun n -> if n > 0 then Ok () else Error "Count must be positive")

              let secretArg =
                  Arg.stringOption "token"
                  |> Arg.sensitive
                  |> Arg.hidden

              let mapped3 = Input.map3 (fun m c tok -> (m * c, tok)) cmdArg countArg secretArg
              let red = Redactor ()
              let res = parseAndRead red mapped3 [ "check"; "3"; "arg-secret-xyz" ]

              Expect.equal res (60, Some "arg-secret-xyz") "Expected Arg.choices, Arg.int, Arg.stringOption combined via Input.map3"

              Expect.equal (red.Snapshot ()) [| "arg-secret-xyz" |] "Expected Arg.sensitive registered in Redactor"

              // Omitted defaulted positional arguments (argv = [] and partial argv = [ "check" ])
              Expect.equal (parseAndRead (Redactor ()) mapped3 []) (20, None) "Expected omitted Arg.choices and Arg.int defaults (10 * 2, None)"

              Expect.equal
                  (parseAndRead (Redactor ()) mapped3 [ "check" ])
                  (40, None)
                  "Expected supplied first arg with omitted second/third defaults (20 * 2, None)"

              let defFileArg =
                  Arg.file "f"
                  |> Arg.def (FileInfo ("default.txt"))
                  |> Arg.validate (fun _ -> Ok ())

              let defDirArg =
                  Arg.dir "d"
                  |> Arg.def (DirectoryInfo ("default-dir"))
                  |> Arg.validate (fun _ -> Ok ())

              let defParseArg =
                  Arg.parse "p" "TAG" (fun s -> if s.Length >= 2 then Ok s else Error "short")
                  |> Arg.def "ok-default"
                  |> Arg.validate (fun _ -> Ok ())

              Expect.equal (parseAndRead (Redactor ()) defFileArg []).Name "default.txt" "Expected omitted Arg.file default"

              Expect.equal (parseAndRead (Redactor ()) defDirArg []).Name "default-dir" "Expected omitted Arg.dir default"

              Expect.equal (parseAndRead (Redactor ()) defParseArg []) "ok-default" "Expected omitted Arg.parse default"

              let prInvalidArg = parseArgs countArg [ "0" ]
              Expect.equal prInvalidArg.Errors.Count 1 "Expected Arg.validate error on 0"

              let fileArg = Arg.file "input-file"
              let dirArg = Arg.dir "out-dir"

              let parsedArg = Arg.parse "tag" "TAG" (fun s -> if s.Length >= 2 then Ok s else Error "Tag too short")

              let rawUnderlying = Argument<string>("raw-arg")
              rawUnderlying.DefaultValueFactory <- Func<Parsing.ArgumentResult, string>(fun _ -> "raw-def")

              let rawArg =
                  rawUnderlying
                  |> Arg.raw InputValueKind.String Ranvier.Dag.Hasher.string

              let pairInput = Input.map2 (fun (f: FileInfo) (d: DirectoryInfo) -> f.Name, d.Name) fileArg dirArg

              Expect.equal (parseAndRead (Redactor ()) pairInput [ "a/b.txt"; "c/d" ]) ("b.txt", "d") "Expected Arg.file and Arg.dir parsed"

              Expect.equal (parseAndRead (Redactor ()) parsedArg [ "ok" ]) "ok" "Expected Arg.parse ok"
              Expect.equal (parseArgs parsedArg [ "x" ]).Errors.Count 1 "Expected Arg.parse error on short tag"
              Expect.equal (parseAndRead (Redactor ()) rawArg []) "raw-def" "Expected Arg.raw default"

              let restArgs = Arg.strings "files"

              Expect.equal (parseAndRead (Redactor ()) restArgs [ "x.fs"; "y.fs" ]) [ "x.fs"; "y.fs" ] "Expected Arg.strings list"

              // Input.ret, Input.sequence, Input.traverse
              let pureIn = Input.ret 5

              let seqOpts = [ Opt.int "--a" |> Opt.def 1; Opt.int "--b" |> Opt.def 2; Opt.int "--c" |> Opt.def 3 ]

              let sequenced = Input.sequence seqOpts

              let traversed =
                  [ 10; 20 ]
                  |> Input.traverse (fun k -> Opt.int $"--n{k}" |> Opt.def k)

              let combined = Input.map3 (fun p xs ys -> p + List.sum xs + List.sum ys) pureIn sequenced traversed

              Expect.equal (parseAndRead (Redactor ()) combined [ "--b"; "12"; "--n20"; "30" ]) (5 + 16 + 40) "Expected sequence + traverse + ret"
          }

          test "Opt.raw and Arg.raw clone fresh symbols on sensitive and durability without corrupting base symbol registry" {
              let scliOpt = Option<string>("--raw-secret")
              scliOpt.DefaultValueFactory <- Func<Parsing.ArgumentResult, string>(fun _ -> "raw-opt-default")

              let baseRawOpt =
                  scliOpt
                  |> Opt.raw InputValueKind.String Ranvier.Dag.Hasher.string

              let derivedRawOpt =
                  baseRawOpt
                  |> Opt.sensitive
                  |> Opt.durability Ranvier.Dag.InputDurability.Low

              Expect.isFalse
                  (obj.ReferenceEquals (baseRawOpt.Symbol.Symbol, derivedRawOpt.Symbol.Symbol))
                  "Expected Opt.sensitive / Opt.durability on Opt.raw to clone a distinct Option<string>"

              Expect.isFalse baseRawOpt.Symbol.IsSensitive "Expected baseRawOpt IsSensitive unchanged"

              Expect.equal baseRawOpt.Symbol.Durability Ranvier.Dag.InputDurability.High "Expected baseRawOpt registry durability preserved as High"

              Expect.isTrue derivedRawOpt.Symbol.IsSensitive "Expected derivedRawOpt IsSensitive = true"

              Expect.equal derivedRawOpt.Symbol.Durability Ranvier.Dag.InputDurability.Low "Expected derivedRawOpt registry durability = Low"

              Expect.equal (baseRawOpt.Symbol.DefaultPreview ()) (ValueSome "raw-opt-default") "Expected baseRawOpt preview unmasked"

              Expect.equal (derivedRawOpt.Symbol.DefaultPreview ()) (ValueSome "***") "Expected derivedRawOpt preview masked"

              let scliArg = Argument<string>("raw-pos")
              scliArg.DefaultValueFactory <- Func<Parsing.ArgumentResult, string>(fun _ -> "raw-arg-default")

              let baseRawArg =
                  scliArg
                  |> Arg.raw InputValueKind.String Ranvier.Dag.Hasher.string

              let derivedRawArg =
                  baseRawArg
                  |> Arg.sensitive
                  |> Arg.durability Ranvier.Dag.InputDurability.Low

              Expect.isFalse
                  (obj.ReferenceEquals (baseRawArg.Symbol.Symbol, derivedRawArg.Symbol.Symbol))
                  "Expected Arg.sensitive / Arg.durability on Arg.raw to clone a distinct Argument<string>"

              Expect.isFalse baseRawArg.Symbol.IsSensitive "Expected baseRawArg IsSensitive unchanged"

              Expect.equal baseRawArg.Symbol.Durability Ranvier.Dag.InputDurability.High "Expected baseRawArg registry durability preserved as High"

              Expect.isTrue derivedRawArg.Symbol.IsSensitive "Expected derivedRawArg IsSensitive = true"

              Expect.equal derivedRawArg.Symbol.Durability Ranvier.Dag.InputDurability.Low "Expected derivedRawArg registry durability = Low"
          } ]

let tests =
    testList "inputs" [ hierarchyAndDedupTests; choicesTests; envAndSensitivityTests; snapshotTests; scalarAndCombinatorTests ]
