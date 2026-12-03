module Ranvier.Build.Tests.Main

open Expecto

let private scaffoldTests =
    testList
        "scaffold"
        [ test "ChildProbe fixture assembly exists alongside test output" {
              let probe = ChildProbePath.resolve ()
              Expect.isTrue (System.IO.File.Exists probe) $"Expected ChildProbe at {probe}"
          } ]

[<Tests>]
let allTests =
    testSequenced (
        testList
            "ranvier-build"
            [ scaffoldTests
              CmdTests.tests
              InputsTests.tests
              ProcTests.tests
              StageAndDagTests.tests
              CacheAndWireTests.tests
              CommandAndExplainTests.tests
              CompilerNegativeTests.tests
              RecipesTests.tests
              ExtensionAndObserverTests.tests
              TuiBridgeTests.tests
              TuiFormAndTelemetryTests.tests
              TuiSessionTests.tests ]
    )

[<EntryPoint>]
let main argv =
    runTestsInAssemblyWithCLIArgs [] argv
