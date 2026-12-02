namespace global

open System
open System.IO

module ChildProbePath =
    let resolve () : string =
        Path.Combine (AppContext.BaseDirectory, "ChildProbe.dll")

    let apphost () : string =
        let name =
            if OperatingSystem.IsWindows () then
                "ChildProbe.exe"
            else
                "ChildProbe"

        Path.Combine (AppContext.BaseDirectory, name)
