module Ranvier.Build.CompilerProbe.Negative.OptStageInsideLet

open Ranvier.Build

let childWithHiddenOpt: Stage =
    stage "hidden-opt-child" {
        let! secretFlag = Opt.flag "--hidden-flag"
        when' (not secretFlag)
        cmd $"dotnet --version"
    }

let invalidParentStage =
    stage "parent-yielding-opt-stage-in-let" {
        let! cfg = Opt.string "-c" |> Opt.def "Release"
        childWithHiddenOpt
        cmd $"dotnet build -c {cfg}"
    }
