module Ranvier.Build.Tests.CmdTests

open System
open System.Globalization
open System.IO
open System.Threading
open System.Threading.Tasks
open Expecto
open Ranvier.Build

let redactorTests =
    testList
        "redactor"
        [ test "ignores null, empty, and whitespace-only secrets without throwing or masking spaces" {
              let redactor = Redactor ()
              redactor.Register (Unchecked.defaultof<string>)
              redactor.Register ("")
              redactor.Register (" ")
              redactor.Register ("   \t\r\n  ")
              redactor.RegisterMany ([ ""; "   "; "\t" ])

              Expect.isEmpty (redactor.Snapshot ()) "Expected empty snapshot after blank registrations"
              let sample = "dotnet build My Solution.slnx --configuration Release"
              Expect.equal (redactor.Mask sample) sample "Expected spaces and text untouched"
              Expect.equal (redactor.Mask "") "" "Expected empty input untouched"
          }

          test "sorts secrets longest-first so prefix secret never exposes tail of longer secret" {
              let redactor = Redactor ()
              redactor.Register ("tok")
              redactor.Register ("tok-secret-123")

              let snap = redactor.Snapshot ()
              Expect.equal snap [| "tok-secret-123"; "tok" |] "Expected longest-first snapshot ordering"

              let masked = redactor.Mask ("header=tok-secret-123&short=tok&end")
              Expect.equal masked "header=***&short=***&end" "Expected full longer secret masked before prefix"
          }

          test "does not re-mask emitted asterisk placeholders when '*' is registered" {
              let redactor = Redactor ()
              redactor.Register ("my-secret-value")
              redactor.Register ("*")

              let masked = redactor.Mask ("key=my-secret-value")
              Expect.equal masked "key=***" "Expected placeholder not expanded by shorter '*' secret"
          }

          test "concurrent Register and Mask calls are thread-safe" {
              let redactor = Redactor ()

              let tasks =
                  [| for i in 1..32 ->
                         Task.Run (fun () ->
                             let s = $"secret-token-{i:D4}"
                             redactor.Register (s)
                             let out = redactor.Mask ($"prefix:{s}:suffix")

                             Expect.equal out "prefix:***:suffix" "Expected concurrent Mask to redact registered secret") |]

              Task.WaitAll (tasks)
              Expect.equal (redactor.Snapshot().Length) 32 "Expected all 32 distinct secrets registered"
          } ]

let cmdBuilderTests =
    testList
        "cmd"
        [ test "preserves paths with spaces in scalar and attached holes and quotes spaces in toLogString" {
              let pathWithSpaces = @"C:\My Repo\App.fsproj"
              let rootWithSpaces = @"C:\My Root\Ranvier"
              let c = cmd $"dotnet build {pathWithSpaces} -p:RanvierRoot={rootWithSpaces}"

              Expect.equal c.Executable "dotnet" "Expected dotnet executable"

              Expect.equal
                  c.Args
                  [ "build"; @"C:\My Repo\App.fsproj"; @"-p:RanvierRoot=C:\My Root\Ranvier" ]
                  "Expected scalar and attached holes kept intact without space splitting"

              let logLine = Cmd.toLogString (Redactor ()) c

              Expect.equal
                  logLine
                  "dotnet build \"C:\\My Repo\\App.fsproj\" \"-p:RanvierRoot=C:\\My Root\\Ranvier\""
                  "Expected tokens containing spaces to be double-quoted in log output"
          }

          test "splices string list holes with zero empty tokens when empty list is passed" {
              let c = cmd $"""dotnet fantomas {if false then [ "--check" ] else []} {[ "A.fs"; "B C.fs" ]}"""

              Expect.equal c.Executable "dotnet" "Expected dotnet executable"
              Expect.equal c.Args [ "fantomas"; "A.fs"; "B C.fs" ] "Expected zero empty tokens from empty list hole"
          }

          test "splits Cmd.split hole respecting nested quotes" {
              let c = cmd $"""dotnet test {Cmd.split "--filter \"Name=Foo Bar\" --no-build"}"""

              Expect.equal c.Executable "dotnet" "Expected dotnet executable"
              Expect.equal c.Args [ "test"; "--filter"; "Name=Foo Bar"; "--no-build" ] "Expected quote-aware split"
          }

          test "raises ArgumentException on empty executable or attached multi-argument holes" {
              Expect.throwsT<ArgumentException>
                  (fun () -> cmd $"{([]: string list)}" |> ignore)
                  "Expected empty list in executable position to throw ArgumentException"

              Expect.throwsT<ArgumentException>
                  (fun () -> cmd $"""{Cmd.split "   "}""" |> ignore)
                  "Expected whitespace Cmd.split in executable position to throw ArgumentException"

              Expect.throwsT<ArgumentException>
                  (fun () -> cmd $"{CmdArgs.empty}" |> ignore)
                  "Expected empty CmdArgs in executable position to throw ArgumentException"

              let attachedSeqEx = Expect.throwsC (fun () -> cmd $"""-p:{[ "A"; "B" ]}""" |> ignore) id

              Expect.isTrue (attachedSeqEx :? ArgumentException) "Expected ArgumentException for attached seq<string>"
              Expect.stringContains attachedSeqEx.Message "0" "Expected attached seq<string> error to name hole 0"

              let attachedSplitEx = Expect.throwsC (fun () -> cmd $"""-p:{Cmd.split "--foo --bar"}""" |> ignore) id

              Expect.isTrue (attachedSplitEx :? ArgumentException) "Expected ArgumentException for attached SplitArgs"
              Expect.stringContains attachedSplitEx.Message "0" "Expected attached SplitArgs error to name hole 0"

              let attachedCmdArgsEx =
                  Expect.throwsC
                      (fun () ->
                          cmd $"""-p:{CmdArgs.opt "--cfg" (Some "Release")}"""
                          |> ignore)
                      id

              Expect.isTrue (attachedCmdArgsEx :? ArgumentException) "Expected ArgumentException for attached CmdArgs"
              Expect.stringContains attachedCmdArgsEx.Message "0" "Expected attached CmdArgs error to name hole 0"

              Expect.throwsT<ArgumentException>
                  (fun () -> cmd $"   " |> ignore)
                  "Expected whitespace-only command template to throw ArgumentException"

              Expect.throwsT<ArgumentException>
                  (fun () -> Cmd.ofLine "dotnet \"unclosed quote" |> ignore)
                  "Expected unterminated quote to throw ArgumentException"
          }

          test "empty or blank executable hole with trailing arguments raises ArgumentException without shifting arguments into Executable" {
              let emptyListShiftEx = Expect.throwsC (fun () -> cmd $"{([]: string list)} build" |> ignore) id

              Expect.isTrue (emptyListShiftEx :? ArgumentException) "Expected ArgumentException for empty list before trailing args"

              Expect.stringContains emptyListShiftEx.Message "0" "Expected empty list executable error to name hole 0"

              let emptySplitShiftEx = Expect.throwsC (fun () -> cmd $"""{Cmd.split "   "} --no-build""" |> ignore) id

              Expect.isTrue (emptySplitShiftEx :? ArgumentException) "Expected ArgumentException for whitespace Cmd.split before trailing args"

              Expect.stringContains emptySplitShiftEx.Message "0" "Expected whitespace Cmd.split executable error to name hole 0"

              let emptyCmdArgsShiftEx = Expect.throwsC (fun () -> cmd $"{CmdArgs.empty} --flag" |> ignore) id

              Expect.isTrue (emptyCmdArgsShiftEx :? ArgumentException) "Expected ArgumentException for empty CmdArgs before trailing args"

              Expect.stringContains emptyCmdArgsShiftEx.Message "0" "Expected empty CmdArgs executable error to name hole 0"

              let blankScalarShiftEx = Expect.throwsC (fun () -> cmd $"""{"   "} build""" |> ignore) id

              Expect.isTrue
                  (blankScalarShiftEx :? ArgumentException)
                  "Expected ArgumentException for whitespace scalar executable before trailing args"
          }

          test "raises ArgumentNullException naming the hole when a hole value is null" {
              let nullStr: string = Unchecked.defaultof<string>

              let ex = Expect.throwsC (fun () -> cmd $"dotnet build {nullStr}" |> ignore) (fun ex -> ex)

              Expect.isTrue (ex :? ArgumentNullException) $"Expected ArgumentNullException, got {ex.GetType().FullName}"

              Expect.stringContains ex.Message "0" "Expected exception message to identify hole 0"
          }

          test "masks Cmd.secret and Cmd.secretOpt as *** via Cmd.toLogString and ignores blank secrets" {
              let key = "nuget-super-secret-key"

              let c1 = cmd $"dotnet nuget push pkg.nupkg --api-key {Cmd.secret key} -p:Token={Cmd.secret key}"

              let r1 = Redactor ()
              let log1 = Cmd.toLogString r1 c1

              Expect.equal log1 "dotnet nuget push pkg.nupkg --api-key *** -p:Token=***" "Expected standalone and attached Cmd.secret values masked"

              Expect.equal (r1.Mask $"leaked={key}") "leaked=***" "Expected cmd.Secrets registered into passed Redactor"

              let c2 =
                  cmd $"dotnet nuget push pkg.nupkg"
                  |> Cmd.secretOpt "--api-key" (Some key)

              let log2 = Cmd.toLogString (Redactor ()) c2
              Expect.equal log2 "dotnet nuget push pkg.nupkg --api-key ***" "Expected piped Cmd.secretOpt masked"

              let c3 = cmd $"""dotnet nuget push pkg.nupkg {CmdArgs.secretOpt "--api-key" (Some key)} --skip-duplicate"""

              let log3 = Cmd.toLogString (Redactor ()) c3

              Expect.equal log3 "dotnet nuget push pkg.nupkg --api-key *** --skip-duplicate" "Expected hole-spliced Cmd.secretOpt masked in position"

              let cBlank =
                  cmd $"""dotnet nuget push pkg.nupkg {Cmd.secret ""}"""
                  |> Cmd.secretOpt "--api-key" (Some "   ")

              let logBlank = Cmd.toLogString (Redactor ()) cBlank

              Expect.equal logBlank "dotnet nuget push pkg.nupkg \"\" --api-key \"   \"" "Expected blank secrets not to corrupt log masking"

              let cQuotedSecret = cmd $"""tool --token {Cmd.secret "sec\"with space"}"""

              let logQuotedSecret = Cmd.toLogString (Redactor ()) cQuotedSecret

              Expect.equal logQuotedSecret "tool --token ***" "Expected secret containing quotes and spaces masked before quoting"

              let cSingleQuotes = cmd $"git commit -m 'feat: hello world'"

              Expect.equal cSingleQuotes.Args [ "commit"; "-m"; "feat: hello world" ] "Expected single-quoted literal grouped into one argument"
          }

          test "Cmd.effectiveEnv injects DOTNET_ADD_GLOBAL_TOOLS_TO_PATH=0 for DOTNET_CLI_HOME unless overridden" {
              let autoGuarded =
                  cmd $"dotnet tool restore"
                  |> Cmd.env "DOTNET_CLI_HOME" @"C:\scratch\cli"
                  |> Cmd.effectiveEnv

              Expect.equal
                  (Map.tryFind "DOTNET_ADD_GLOBAL_TOOLS_TO_PATH" autoGuarded)
                  (Some (Some "0"))
                  "Expected DOTNET_ADD_GLOBAL_TOOLS_TO_PATH=0 injected automatically"

              let explicitOverride =
                  cmd $"dotnet tool restore"
                  |> Cmd.env "DOTNET_CLI_HOME" @"C:\scratch\cli"
                  |> Cmd.env "DOTNET_ADD_GLOBAL_TOOLS_TO_PATH" "1"
                  |> Cmd.effectiveEnv

              Expect.equal
                  (Map.tryFind "DOTNET_ADD_GLOBAL_TOOLS_TO_PATH" explicitOverride)
                  (Some (Some "1"))
                  "Expected explicit DOTNET_ADD_GLOBAL_TOOLS_TO_PATH=1 to win"

              let unsetCliHome =
                  cmd $"dotnet tool restore"
                  |> Cmd.unsetEnv "DOTNET_CLI_HOME"
                  |> Cmd.effectiveEnv

              Expect.equal
                  (Map.tryFind "DOTNET_ADD_GLOBAL_TOOLS_TO_PATH" unsetCliHome)
                  None
                  "Expected unset DOTNET_CLI_HOME not to inject DOTNET_ADD_GLOBAL_TOOLS_TO_PATH"
          }

          test "formats IFormattable and FileSystemInfo holes with CultureInfo.InvariantCulture" {
              let previous = Thread.CurrentThread.CurrentCulture

              try
                  Thread.CurrentThread.CurrentCulture <- CultureInfo.GetCultureInfo ("fr-FR")
                  let ratio = 1.5
                  let file = FileInfo (@"C:\Temp\My File.txt")
                  let c = cmd $"tool --ratio {ratio} --file {file}"

                  Expect.equal c.Args [ "--ratio"; "1.5"; "--file"; file.FullName ] "Expected invariant 1.5 and FullName"
              finally
                  Thread.CurrentThread.CurrentCulture <- previous
          }

          test "supports escaped braces, combinators, and modifiers on Cmd" {
              let tapped = ResizeArray<StdStream * string>()

              let c =
                  Cmd.ofLine "dotnet build -bl:{}"
                  |> Cmd.arg "--no-restore"
                  |> Cmd.args [ "-v"; "minimal" ]
                  |> Cmd.argIf false [ "--should-not-appear" ]
                  |> Cmd.argIf true [ "-warnaserror" ]
                  |> Cmd.opt "-c" (Some "Release")
                  |> Cmd.opt "--framework" None
                  |> Cmd.secretArg "sec-arg-1"
                  |> Cmd.workdir @"C:\wk\repo"
                  |> Cmd.envMap (Map.ofList [ "A", Some "1"; "B", None ])
                  |> Cmd.acceptExit [ 0; 2 ]
                  |> Cmd.stdinText "hello"
                  |> Cmd.timeout (TimeSpan.FromSeconds 30.0)
                  |> Cmd.noPty
                  |> Cmd.tapLines (fun stream line -> tapped.Add (stream, line))

              Expect.equal c.Executable "dotnet" "Expected executable"

              Expect.equal
                  c.Args
                  [ "build"; "-bl:{}"; "--no-restore"; "-v"; "minimal"; "-warnaserror"; "-c"; "Release"; "sec-arg-1" ]
                  "Expected assembled args"

              Expect.equal c.Secrets [ "sec-arg-1" ] "Expected secretArg recorded"
              Expect.equal c.WorkDir (ValueSome @"C:\wk\repo") "Expected WorkDir set"
              Expect.equal c.AcceptExitCodes (ValueSome [ 0; 2 ]) "Expected AcceptExitCodes set"
              Expect.equal c.Stdin (TextStdin "hello") "Expected TextStdin set"
              Expect.equal c.Timeout (ValueSome (TimeSpan.FromSeconds 30.0)) "Expected Timeout set"
              Expect.isTrue c.ForceRedirected "Expected ForceRedirected = true"
              Expect.equal c.LineTaps.Length 1 "Expected 1 line tap"

              let cEscaped = cmd $"dotnet build -bl:{{}}"
              Expect.equal cEscaped.Args [ "build"; "-bl:{}" ] "Expected {{}} unescaped to {}"

              let cBytes = c |> Cmd.stdinBytes [| 1uy; 2uy |]
              Expect.equal cBytes.Stdin (BytesStdin [| 1uy; 2uy |]) "Expected BytesStdin set"
          } ]

let tests = testList "cmd" [ redactorTests; cmdBuilderTests ]
