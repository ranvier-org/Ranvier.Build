module Ranvier.Build.CompilerProbe.Negative.LateOptAfterProc

open Ranvier.Build

let invalidLateOptStage =
    stage "late-opt-after-proc" {
        let! out = cmd $"dotnet --version" |> Proc.text
        let! lateFlag = Opt.flag "--late"

        if lateFlag then
            cmd $"dotnet --info {out}"
    }
