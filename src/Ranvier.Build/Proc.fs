namespace Ranvier.Build

open System
open System.Collections
open System.Collections.Generic
open System.ComponentModel
open System.Diagnostics
open System.IO
open System.Runtime.ExceptionServices
open System.Text
open System.Threading
open System.Threading.Tasks
open Ranvier.Terminal
open Ranvier.Wire

/// Ambient step execution context readable inside <c>Proc</c> computations via <c>Proc.context</c>.
[<NoEquality; NoComparison>]
type ProcContext =
    {
        /// Inherited absolute working directory for the current step (never mutating <c>Environment.CurrentDirectory</c>).
        WorkDir: string
        /// Effective read-only environment map inherited by the current step.
        Env: IReadOnlyDictionary<string, string>
        /// Invocation-scoped secret registry used to mask sensitive values in logs and diagnostics.
        Redactor: Redactor
        /// Step cancellation token combining invocation/stage cancellation and any active step timeout.
        CancellationToken: CancellationToken
        /// Writes a redacted diagnostic/status line to the enclosing command or stage output sink.
        WriteLine: string -> unit
        /// Emits a structured <see cref="T:Ranvier.Build.Annotation"/> bypassing quiet capture buffers.
        Annotate: Annotation -> unit
    }

/// Internal step execution configuration shared between <c>ProcTests</c>, <c>Produce</c>, <c>Execution</c>, and <c>Command</c>.
[<NoEquality; NoComparison>]
type internal StepRuntime =
    {
        WorkDir: string
        BaseEnv: IReadOnlyDictionary<string, string> voption
        InheritedEnv: Map<string, string option>
        AcceptExitCodes: int list
        StepTimeout: TimeSpan voption
        TimeProvider: TimeProvider
        AllowPty: bool * (int * int) voption
        /// Optional raw stream callback receiving unmasked UTF-8 subprocess byte chunks (callers rendering text must filter through <c>Redactor.Mask</c>).
        OnStreamChunk: (SubprocessOutputKind -> byte[] -> unit) voption
        /// Optional line stream callback receiving UTF-8 lines already filtered through <c>Redactor.Mask</c>.
        OnStreamLine: (StdStream -> string -> unit) voption
        WriteLine: string -> unit
        Annotate: Annotation -> unit
        Redactor: Redactor
        CancellationToken: CancellationToken
    }

module internal StepRuntime =
    let envKeyComparer: StringComparer =
        if OperatingSystem.IsWindows () then
            StringComparer.OrdinalIgnoreCase
        else
            StringComparer.Ordinal

    let createDefault () : StepRuntime =
        { WorkDir = Directory.GetCurrentDirectory ()
          BaseEnv = ValueNone
          InheritedEnv = Map.empty
          AcceptExitCodes = [ 0 ]
          StepTimeout = ValueNone
          TimeProvider = TimeProvider.System
          AllowPty = false, ValueNone
          OnStreamChunk = ValueNone
          OnStreamLine = ValueNone
          WriteLine = ignore
          Annotate = ignore
          Redactor = Redactor ()
          CancellationToken = CancellationToken.None }

    let resolveWorkDir (parentWorkDir: string) (overrideDir: string voption) : string =
        let baseDir =
            if String.IsNullOrWhiteSpace parentWorkDir then
                Directory.GetCurrentDirectory ()
            else
                Path.GetFullPath parentWorkDir

        match overrideDir with
        | ValueNone -> baseDir
        | ValueSome candidate ->
            if Path.IsPathRooted candidate then
                Path.GetFullPath candidate
            else
                Path.GetFullPath (Path.Combine (baseDir, candidate))

    let private isValidEnvKey (key: string) : bool =
        not (isNull key)
        && key.Length > 0
        && not (key.Contains '=')
        && not (key.Contains '\000')

    let private readHostEnv () : Dictionary<string, string> =
        let dict = Dictionary<string, string>(envKeyComparer)

        for entry in Environment.GetEnvironmentVariables () do
            let de = unbox<DictionaryEntry> entry

            if not (isNull de.Key) && not (isNull de.Value) then
                let k = string de.Key

                if isValidEnvKey k then
                    dict[k] <- string de.Value

        dict

    let private computeEffectiveEnvDict
        (baseSource: Dictionary<string, string>)
        (inheritedEnv: Map<string, string option>)
        (cmdEnv: Map<string, string option>)
        : Dictionary<string, string> =
        let effective = Dictionary<string, string>(baseSource, envKeyComparer)
        let mutable explicitToolsUnset = false

        let applyLayer (layer: Map<string, string option>) =
            for KeyValue (k, vOpt) in layer do
                let isToolsFlag = String.Equals (k, "DOTNET_ADD_GLOBAL_TOOLS_TO_PATH", StringComparison.OrdinalIgnoreCase)

                match vOpt with
                | Some v ->
                    effective[k] <- v

                    if isToolsFlag then
                        explicitToolsUnset <- false
                | None ->
                    effective.Remove (k) |> ignore

                    if isToolsFlag then
                        explicitToolsUnset <- true

        applyLayer inheritedEnv
        applyLayer cmdEnv

        let mutable cliHomeVal = ""

        if
            effective.TryGetValue ("DOTNET_CLI_HOME", &cliHomeVal)
            && not (String.IsNullOrWhiteSpace cliHomeVal)
            && not (effective.ContainsKey ("DOTNET_ADD_GLOBAL_TOOLS_TO_PATH"))
            && not explicitToolsUnset
        then
            effective["DOTNET_ADD_GLOBAL_TOOLS_TO_PATH"] <- "0"

        effective

    let private resolveBaseEnvDict (runtime: StepRuntime) (hostEnvOpt: Dictionary<string, string> voption) : Dictionary<string, string> =
        match runtime.BaseEnv with
        | ValueSome baseEnv ->
            let dict = Dictionary<string, string>(envKeyComparer)

            for KeyValue (k, v) in baseEnv do
                if isValidEnvKey k then
                    dict[k] <- if isNull v then "" else v

            dict
        | ValueNone ->
            match hostEnvOpt with
            | ValueSome hostEnv -> hostEnv
            | ValueNone -> readHostEnv ()

    let buildContextEnv (runtime: StepRuntime) : IReadOnlyDictionary<string, string> =
        let baseDict = resolveBaseEnvDict runtime ValueNone
        computeEffectiveEnvDict baseDict runtime.InheritedEnv Map.empty :> IReadOnlyDictionary<string, string>

    let buildChildEnvOverrides (runtime: StepRuntime) (cmdEnv: Map<string, string option>) : (string * string option) list =
        let hostEnv = readHostEnv ()
        let baseDict = resolveBaseEnvDict runtime (ValueSome hostEnv)
        let effective = computeEffectiveEnvDict baseDict runtime.InheritedEnv cmdEnv
        let overrides = ResizeArray<string * string option>()

        for KeyValue (hk, _) in hostEnv do
            if not (effective.ContainsKey hk) then
                overrides.Add (hk, None)

        for KeyValue (ek, ev) in effective do
            let mutable hv = ""

            if
                not (hostEnv.TryGetValue (ek, &hv))
                || not (String.Equals (hv, ev, StringComparison.Ordinal))
            then
                overrides.Add (ek, Some ev)

        List.ofSeq overrides

    let maskAnnotation (redactor: Redactor) (annotation: Annotation) : Annotation =
        let maskedTitle =
            match annotation.Title with
            | ValueSome t -> ValueSome (redactor.Mask t)
            | ValueNone -> ValueNone

        { annotation with Message = redactor.Mask annotation.Message; Title = maskedTitle }

    let toProcContext (runtime: StepRuntime) (envSnapshot: IReadOnlyDictionary<string, string>) (ct: CancellationToken) : ProcContext =
        { WorkDir = resolveWorkDir runtime.WorkDir ValueNone
          Env = envSnapshot
          Redactor = runtime.Redactor
          CancellationToken = ct
          WriteLine = fun line -> runtime.WriteLine (runtime.Redactor.Mask (if isNull line then "" else line))
          Annotate = fun ann -> runtime.Annotate (maskAnnotation runtime.Redactor ann) }

/// Stateful incremental UTF-8 stream decoder and CRLF-aware line splitter with optional bounded tail capture.
[<Sealed>]
type internal Utf8StreamAccumulator(fullCapture: bool, onLine: string -> unit) =
    static let utf8NoBom = UTF8Encoding (encoderShouldEmitUTF8Identifier = false, throwOnInvalidBytes = false)

    static let maxTailChars = 65536
    let decoder = utf8NoBom.GetDecoder ()
    let captureBuf = StringBuilder ()
    let lineBuf = StringBuilder ()
    let mutable pendingCr = false

    let appendCapture (chars: char[]) (count: int) =
        if count > 0 then
            if fullCapture then
                captureBuf.Append (chars, 0, count) |> ignore
            elif count >= maxTailChars then
                captureBuf.Clear () |> ignore

                captureBuf.Append (chars, count - maxTailChars, maxTailChars)
                |> ignore
            else
                let overflow = captureBuf.Length + count - maxTailChars

                if overflow > 0 then
                    captureBuf.Remove (0, overflow) |> ignore

                captureBuf.Append (chars, 0, count) |> ignore

    let feedChars (chars: char[]) (count: int) =
        appendCapture chars count

        for i = 0 to count - 1 do
            let ch = chars[i]

            if pendingCr then
                pendingCr <- false

                if ch = '\n' then
                    let line = lineBuf.ToString ()
                    lineBuf.Clear () |> ignore
                    onLine line
                elif ch = '\r' then
                    let line = lineBuf.ToString ()
                    lineBuf.Clear () |> ignore
                    onLine line
                    pendingCr <- true
                else
                    let line = lineBuf.ToString ()
                    lineBuf.Clear () |> ignore
                    onLine line
                    lineBuf.Append (ch) |> ignore
            else if ch = '\r' then
                pendingCr <- true
            elif ch = '\n' then
                let line = lineBuf.ToString ()
                lineBuf.Clear () |> ignore
                onLine line
            else
                lineBuf.Append (ch) |> ignore

    member _.Feed(bytes: byte[]) : unit =
        if not (isNull bytes) && bytes.Length > 0 then
            let maxChars = utf8NoBom.GetMaxCharCount (bytes.Length)
            let chars = Array.zeroCreate<char> maxChars
            let written = decoder.GetChars (bytes, 0, bytes.Length, chars, 0, false)

            if written > 0 then
                feedChars chars written

    member _.Finish() : unit =
        let chars = Array.zeroCreate<char> 4
        let written = decoder.GetChars (Array.empty, 0, 0, chars, 0, true)

        if written > 0 then
            feedChars chars written

        if pendingCr then
            pendingCr <- false
            let line = lineBuf.ToString ()
            lineBuf.Clear () |> ignore
            onLine line
        elif lineBuf.Length > 0 then
            let line = lineBuf.ToString ()
            lineBuf.Clear () |> ignore
            onLine line

    member _.CapturedText() : string =
        captureBuf.ToString ()

module private RedirectedBatchRunner =
    let private utf8NoBom = UTF8Encoding (encoderShouldEmitUTF8Identifier = false)

    let validateOptions (options: SubprocessOptions) : unit =
        let validString name (value: string) =
            if isNull value || value.Contains '\000' then
                invalidArg name "Values must be non-null and contain no NUL characters."

        validString "FileName" options.FileName

        if String.IsNullOrWhiteSpace options.FileName then
            invalidArg "FileName" "An executable path is required."

        for argument in options.Arguments do
            validString "Arguments" argument

        options.WorkingDirectory
        |> Option.iter (validString "WorkingDirectory")

        for key, value in options.Environment do
            validString "Environment" key

            if key.Length = 0 || key.Contains '=' then
                invalidArg "Environment" "Environment names must be nonempty and contain no equals sign."

            value |> Option.iter (validString "Environment")

        if options.OutputCapacity < 1 then
            invalidArg "OutputCapacity" "Output capacity must be positive."

    /// Starts a redirected batch child process returning a <see cref="T:Ranvier.Terminal.SubprocessSession"/>.
    /// Closes <c>StandardInput</c> immediately after writing <c>stdinPayload</c> so EOF-reading children complete,
    /// and serializes <c>Process.Kill(true)</c> against <c>Process.Dispose()</c> so Windows tree termination never
    /// races <c>WaitForExitAsync</c> cleanup.
    let startRedirected (options: SubprocessOptions) (stdinPayload: byte[]) (cancellation: CancellationToken) : SubprocessSession =
        validateOptions options
        cancellation.ThrowIfCancellationRequested ()

        let psi = ProcessStartInfo (options.FileName)
        psi.UseShellExecute <- false
        psi.CreateNoWindow <- true
        psi.RedirectStandardInput <- true
        psi.RedirectStandardOutput <- true
        psi.RedirectStandardError <- true

        for arg in options.Arguments do
            psi.ArgumentList.Add (arg)

        options.WorkingDirectory
        |> Option.iter (fun wd -> psi.WorkingDirectory <- wd)

        for key, valueOpt in options.Environment do
            match valueOpt with
            | Some text -> psi.Environment[key] <- text
            | None -> psi.Environment.Remove (key) |> ignore

        let child = new Process (StartInfo = psi)

        let inputStream, stdoutStream, stderrStream, waitingExit =
            try
                if not (child.Start ()) then
                    invalidOp "The subprocess did not start."

                let waitTask = child.WaitForExitAsync ()

                child.StandardInput.BaseStream, child.StandardOutput.BaseStream, child.StandardError.BaseStream, waitTask
            with _ ->
                child.Dispose ()
                reraise ()

        waitingExit.ContinueWith (
            (fun (t: Task) ->
                if t.IsFaulted then
                    t.Exception |> ignore),
            TaskScheduler.Default
        )
        |> ignore

        let gate = obj ()
        let processGate = obj ()
        let mutable childDisposed = false
        let queue = LinkedList<SubprocessChunk>()
        let mutable queued = 0
        let mutable dropped = 0L
        let mutable closing = false
        let mutable finished = false
        let mutable readable: TaskCompletionSource<bool> option = None

        let notifyReaders available =
            match readable with
            | Some wait ->
                readable <- None
                wait.TrySetResult available |> ignore
            | None -> ()

        let ioCancellation = new CancellationTokenSource ()
        let ioToken = ioCancellation.Token

        let mutable space = TaskCompletionSource (TaskCreationOptions.RunContinuationsAsynchronously)

        let terminationFailure = TaskCompletionSource (TaskCreationOptions.RunContinuationsAsynchronously)

        let notifySpace () =
            let previous = space
            space <- TaskCompletionSource (TaskCreationOptions.RunContinuationsAsynchronously)
            previous.TrySetResult () |> ignore

        let stopOutput () =
            lock gate (fun () ->
                closing <- true
                notifySpace ())

        let enqueue kind (bytes: byte[]) =
            task {
                let mutable accepted = false

                while not accepted do
                    let pending =
                        lock gate (fun () ->
                            if closing then
                                dropped <- dropped + int64 bytes.Length
                                accepted <- true
                                Task.CompletedTask
                            elif bytes.Length <= options.OutputCapacity - queued then
                                queue.AddLast { Kind = kind; Bytes = bytes }
                                |> ignore

                                queued <- queued + bytes.Length
                                notifyReaders true
                                accepted <- true
                                Task.CompletedTask
                            else
                                space.Task)

                    do! pending
            }

        let isBenignKillException (ex: exn) : bool =
            match ex with
            | :? InvalidOperationException
            | :? Win32Exception -> true
            | :? AggregateException as agg ->
                agg.Flatten().InnerExceptions
                |> Seq.forall (fun inner ->
                    inner :? InvalidOperationException
                    || inner :? Win32Exception)
            | _ -> false

        let kill () =
            stopOutput ()

            try
                lock processGate (fun () ->
                    if not childDisposed then
                        child.Kill (true))
            with error ->
                if not (isBenignKillException error) then
                    terminationFailure.TrySetException error |> ignore

            try
                ioCancellation.Cancel ()
            with :? ObjectDisposedException ->
                ()

        let stdinPump =
            if stdinPayload.Length = 0 then
                try
                    inputStream.Dispose ()
                with _ ->
                    ()

                Task.FromResult (())
            else
                Task.Run<unit>(fun () ->
                    task {
                        try
                            do! inputStream.WriteAsync(stdinPayload.AsMemory (), ioToken).AsTask()
                            do! inputStream.FlushAsync (ioToken)
                        with
                        | :? IOException
                        | :? ObjectDisposedException -> ()
                        | :? OperationCanceledException when ioToken.IsCancellationRequested -> ()

                        try
                            inputStream.Dispose ()
                        with _ ->
                            ()
                    })

        stdinPump.ContinueWith (
            (fun (t: Task<unit>) ->
                if t.IsFaulted then
                    t.Exception |> ignore),
            TaskScheduler.Default
        )
        |> ignore

        let outputs = [| StandardOutput, stdoutStream; StandardError, stderrStream |]

        let pumps =
            outputs
            |> Array.map (fun (kind, stream) ->
                Task.Run<unit>(fun () ->
                    task {
                        try
                            let buffer = Array.zeroCreate<byte>(min 8192 options.OutputCapacity)
                            let mutable reading = true

                            while reading do
                                let! count = stream.ReadAsync(buffer.AsMemory (), ioToken).AsTask()

                                if count = 0 then
                                    reading <- false
                                else
                                    do! enqueue kind buffer[.. count - 1]
                        with
                        | :? OperationCanceledException when ioToken.IsCancellationRequested -> ()
                        | error ->
                            stream.Dispose ()
                            kill ()
                            ExceptionDispatchInfo.Throw error
                    }))

        for pump in pumps do
            pump.ContinueWith (
                (fun (t: Task<unit>) ->
                    if t.IsFaulted then
                        t.Exception |> ignore),
                TaskScheduler.Default
            )
            |> ignore

        let completion =
            Task.Run<int>(fun () ->
                task {
                    let mutable code = 0
                    let mutable failure = None

                    try
                        let! firstDone = Task.WhenAny (waitingExit, terminationFailure.Task)
                        do! firstDone
                        let! _ = Task.WhenAll pumps
                        code <- lock processGate (fun () -> child.ExitCode)
                    with error ->
                        failure <- Some error

                    let cleanup action =
                        try
                            action ()
                        with error ->
                            if failure.IsNone then
                                failure <- Some error

                    cleanup stopOutput
                    cleanup ioCancellation.Cancel
                    cleanup inputStream.Dispose
                    cleanup stdoutStream.Dispose
                    cleanup stderrStream.Dispose

                    cleanup (fun () ->
                        lock processGate (fun () ->
                            if not childDisposed then
                                childDisposed <- true
                                child.Dispose ()))

                    cleanup ioCancellation.Dispose

                    match failure with
                    | Some error -> ExceptionDispatchInfo.Throw error
                    | None -> ()

                    return code
                })

        let registration = cancellation.Register (Action kill)

        completion.ContinueWith (
            (fun (_: Task<int>) ->
                lock gate (fun () ->
                    finished <- true
                    notifyReaders (queued > 0))

                registration.Dispose ()),
            TaskScheduler.Default
        )
        |> ignore

        { Drain =
            fun maximum ->
                if maximum < 1 then
                    invalidArg "maximum" "Drain byte limit must be positive."

                lock gate (fun () ->
                    let result = ResizeArray<SubprocessChunk>()
                    let mutable budget = maximum

                    while budget > 0 && queue.Count > 0 do
                        let chunk = queue.First.Value
                        let count = min budget chunk.Bytes.Length

                        if count = chunk.Bytes.Length then
                            queue.RemoveFirst ()
                            result.Add chunk
                        else
                            result.Add { chunk with Bytes = chunk.Bytes[.. count - 1] }

                            queue.First.Value <- { chunk with Bytes = chunk.Bytes[count..] }

                        budget <- budget - count
                        queued <- queued - count

                    if budget <> maximum then
                        notifySpace ()

                    result.ToArray ())
          WaitToRead =
            fun token ->
                if token.IsCancellationRequested then
                    Task.FromCanceled<bool> token
                else
                    lock gate (fun () ->
                        if queued > 0 then
                            Task.FromResult true
                        elif finished then
                            Task.FromResult false
                        else
                            let wait =
                                match readable with
                                | Some pending -> pending
                                | None ->
                                    let pending = TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously)

                                    readable <- Some pending
                                    pending

                            wait.Task.WaitAsync token)
          DroppedBytes = fun () -> lock gate (fun () -> dropped)
          Write = fun _ _ -> Task.FromException (new ObjectDisposedException ("StandardInput"))
          Resize = fun _ _ -> invalidOp "Resize requires a pseudoterminal mode."
          Exit = completion
          Close =
            fun () ->
                kill ()
                completion :> Task }

    let encodeStdinBytes (stdinSpec: CmdStdin) : byte[] =
        match stdinSpec with
        | EmptyStdin -> Array.empty
        | TextStdin text -> utf8NoBom.GetBytes text
        | BytesStdin bytes -> bytes

[<NoEquality; NoComparison>]
type internal StepExecScope =
    { Runtime: StepRuntime
      EnvSnapshot: IReadOnlyDictionary<string, string>
      OuterToken: CancellationToken
      StepToken: CancellationToken
      StepTimeoutCts: CancellationTokenSource | null
      StepBudget: TimeSpan voption }

    member this.IsOuterCancelled = this.OuterToken.IsCancellationRequested

    member this.IsStepTimedOut =
        not (isNull this.StepTimeoutCts)
        && this.StepTimeoutCts.IsCancellationRequested
        && not this.OuterToken.IsCancellationRequested

type internal StaticScanItem =
    | ScanInstr of pushSelf: (ResizeArray<Cmd> -> Stack<StaticScanItem> -> struct (bool * bool))
    | MarkTruncated

type internal IProcBind<'T> =
    abstract PushStaticScan: ResizeArray<Cmd> * Stack<StaticScanItem> -> struct (bool * bool)

    abstract Execute: StepExecScope * (StepExecScope -> Proc<'T> -> Task<Result<'T, FailureKind>>) -> Task<Result<'T, FailureKind>>

and internal ProcInstr<'T> =
    | Pure of value: 'T
    | Delay of thunk: (unit -> Proc<'T>)
    | RunCmd of cmd: Cmd * project: (unit -> 'T)
    | CaptureCmd of cmd: Cmd * project: (Redactor -> ProcCapture -> Result<'T, FailureKind>)
    | AttemptCmd of cmd: Cmd * project: (ProcCapture -> 'T)
    | FromTask of run: (StepExecScope -> Task<Result<'T, FailureKind>>)
    | Annotate of annotation: Annotation * project: (unit -> 'T)
    | Fail of reason: string
    | Bind of bindNode: IProcBind<'T>
    | TryFinally of body: Proc<'T> * compensation: (unit -> unit)

/// Free-monad computation describing subprocess invocations, typed output decoding, diagnostics, and async steps.
and [<Struct; NoEquality; NoComparison>] Proc<'T> = internal { Instr: ProcInstr<'T> }

module private ProcStaticScanner =
    let rec makeScanItem (p: Proc<'A>) : StaticScanItem =
        ScanInstr (fun acc stack ->
            match p.Instr with
            | Pure _ -> struct (false, false)
            | Delay thunk ->
                let next = thunk ()
                stack.Push (makeScanItem next)
                struct (false, false)
            | RunCmd (c, _) ->
                acc.Add (c)
                struct (false, false)
            | CaptureCmd (c, _) ->
                acc.Add (c)
                struct (false, false)
            | AttemptCmd (c, _) ->
                acc.Add (c)
                struct (false, false)
            | Annotate _ -> struct (false, false)
            | Fail _ -> struct (true, false)
            | FromTask _ -> struct (false, true)
            | TryFinally (body, _) ->
                stack.Push (makeScanItem body)
                struct (false, false)
            | Bind bindNode -> bindNode.PushStaticScan (acc, stack))

    let collect (root: Proc<'T>) : Cmd list * bool =
        let acc = ResizeArray<Cmd>()
        let stack = Stack<StaticScanItem>()
        stack.Push (makeScanItem root)
        let mutable halted = false
        let mutable truncated = false

        while stack.Count > 0 && not halted && not truncated do
            match stack.Pop () with
            | MarkTruncated -> truncated <- true
            | ScanInstr stepFn ->
                let struct (h, t) = stepFn acc stack

                if h then
                    halted <- true

                if t then
                    truncated <- true

        List.ofSeq acc, truncated

[<Sealed>]
type private MapBindNode<'A, 'T>(source: Proc<'A>, mapping: 'A -> 'T) =
    interface IProcBind<'T> with
        member _.PushStaticScan(_, stack) =
            stack.Push (ProcStaticScanner.makeScanItem source)
            struct (false, false)

        member _.Execute(scope, evalT) =
            ignore evalT

            task {
                let! firstRes = ProcInterpreter.eval scope source

                match firstRes with
                | Error err -> return Error err
                | Ok value ->
                    if scope.IsOuterCancelled then
                        return raise (OperationCanceledException (scope.OuterToken))
                    elif scope.IsStepTimedOut then
                        return Error (FailureKind.TimedOut ("step", scope.StepBudget.Value))
                    else
                        try
                            return Ok (mapping value)
                        with
                        | :? ThreadInterruptedException as tie ->
                            ExceptionDispatchInfo.Throw tie
                            return Unchecked.defaultof<_>
                        | :? Ranvier.Dag.CycleDetected as cd ->
                            ExceptionDispatchInfo.Throw cd
                            return Unchecked.defaultof<_>
                        | :? OperationCanceledException when scope.IsOuterCancelled -> return raise (OperationCanceledException (scope.OuterToken))
                        | :? OperationCanceledException when scope.IsStepTimedOut ->
                            return Error (FailureKind.TimedOut ("step", scope.StepBudget.Value))
                        | ex -> return Error (FailureKind.ExceptionRaised ex)
            }

and [<Sealed>] private CombineBindNode<'T>(first: Proc<unit>, second: Proc<'T>) =
    interface IProcBind<'T> with
        member _.PushStaticScan(_, stack) =
            stack.Push (ProcStaticScanner.makeScanItem second)
            stack.Push (ProcStaticScanner.makeScanItem first)
            struct (false, false)

        member _.Execute(scope, evalT) =
            task {
                let! firstRes = ProcInterpreter.eval scope first

                match firstRes with
                | Error err -> return Error err
                | Ok () -> return! evalT scope second
            }

and [<Sealed>] private MonadicBindNode<'A, 'T>(first: Proc<'A>, binder: 'A -> Proc<'T>) =
    interface IProcBind<'T> with
        member _.PushStaticScan(_, stack) =
            stack.Push (MarkTruncated)
            stack.Push (ProcStaticScanner.makeScanItem first)
            struct (false, false)

        member _.Execute(scope, evalT) =
            task {
                let! firstRes = ProcInterpreter.eval scope first

                match firstRes with
                | Error err -> return Error err
                | Ok value ->
                    if scope.IsOuterCancelled then
                        return raise (OperationCanceledException (scope.OuterToken))
                    elif scope.IsStepTimedOut then
                        return Error (FailureKind.TimedOut ("step", scope.StepBudget.Value))
                    else
                        let mutable nextProc = Unchecked.defaultof<Proc<'T>>
                        let mutable bindErr: FailureKind voption = ValueNone

                        try
                            nextProc <- binder value
                        with
                        | :? ThreadInterruptedException as tie -> ExceptionDispatchInfo.Throw tie
                        | :? OperationCanceledException when scope.IsOuterCancelled -> raise (OperationCanceledException (scope.OuterToken))
                        | :? OperationCanceledException when scope.IsStepTimedOut ->
                            bindErr <- ValueSome (FailureKind.TimedOut ("step", scope.StepBudget.Value))
                        | ex -> bindErr <- ValueSome (FailureKind.ExceptionRaised ex)

                        match bindErr with
                        | ValueSome err -> return Error err
                        | ValueNone -> return! evalT scope nextProc
            }

and [<Sealed>] private WhileBindNode(guard: unit -> bool, body: Proc<unit>) =
    interface IProcBind<unit> with
        member _.PushStaticScan(_, _) =
            struct (false, true)

        member _.Execute(scope, _) =
            task {
                let mutable failure: FailureKind voption = ValueNone
                let mutable keepGoing = true

                while keepGoing && failure.IsNone do
                    if scope.IsOuterCancelled then
                        raise (OperationCanceledException (scope.OuterToken))
                    elif scope.IsStepTimedOut then
                        failure <- ValueSome (FailureKind.TimedOut ("step", scope.StepBudget.Value))
                    else
                        let mutable cond = false

                        try
                            cond <- guard ()
                        with
                        | :? ThreadInterruptedException as tie -> ExceptionDispatchInfo.Throw tie
                        | :? OperationCanceledException when scope.IsOuterCancelled -> raise (OperationCanceledException (scope.OuterToken))
                        | :? OperationCanceledException when scope.IsStepTimedOut ->
                            failure <- ValueSome (FailureKind.TimedOut ("step", scope.StepBudget.Value))
                        | ex -> failure <- ValueSome (FailureKind.ExceptionRaised ex)

                        if failure.IsNone then
                            if not cond then
                                keepGoing <- false
                            else
                                let! stepRes = ProcInterpreter.eval scope body

                                match stepRes with
                                | Ok () -> ()
                                | Error err -> failure <- ValueSome err

                match failure with
                | ValueSome err -> return Error err
                | ValueNone -> return Ok ()
            }

and private ProcCommandMode =
    | StreamedRun
    | CheckedCapture
    | UncheckedAttempt

and private ProcInterpreter =
    static member private selectSubprocessMode (runtime: StepRuntime) (cmdMode: ProcCommandMode) (c: Cmd) : SubprocessMode =
        match cmdMode with
        | CheckedCapture
        | UncheckedAttempt -> SubprocessMode.Redirected
        | StreamedRun ->
            let allowPty, dimsOpt = runtime.AllowPty

            if
                not allowPty
                || c.ForceRedirected
                || c.Stdin <> EmptyStdin
            then
                SubprocessMode.Redirected
            else
                let cols, rows =
                    match dimsOpt with
                    | ValueSome (w, h) when w >= 1 && h >= 1 -> w, h
                    | _ -> 80, 24

                Subprocess.tryPseudoTerminal cols rows
                |> Option.defaultValue SubprocessMode.Redirected

    static member private isAcceptedExitCode (runtime: StepRuntime) (c: Cmd) (code: int) : bool =
        let accepted =
            match c.AcceptExitCodes with
            | ValueSome codes -> codes
            | ValueNone ->
                if List.isEmpty runtime.AcceptExitCodes then
                    [ 0 ]
                else
                    runtime.AcceptExitCodes

        List.contains code accepted

    static member private classifyTimeoutBudget
        (scope: StepExecScope)
        (cmdTimeoutCts: CancellationTokenSource | null)
        (cmdBudget: TimeSpan voption)
        : TimeSpan voption =
        let cmdFired =
            not (isNull cmdTimeoutCts)
            && cmdTimeoutCts.IsCancellationRequested

        let stepFired = scope.IsStepTimedOut

        match cmdFired, stepFired with
        | true, false -> cmdBudget
        | false, true -> scope.StepBudget
        | true, true ->
            match cmdBudget, scope.StepBudget with
            | ValueSome a, ValueSome b -> ValueSome (if a <= b then a else b)
            | ValueSome a, ValueNone -> ValueSome a
            | ValueNone, ValueSome b -> ValueSome b
            | ValueNone, ValueNone -> ValueNone
        | false, false -> ValueNone

    static member private runCommand (scope: StepExecScope) (cmdMode: ProcCommandMode) (c: Cmd) : Task<Result<ProcCapture, FailureKind>> =
        task {
            let runtime = scope.Runtime

            if scope.IsOuterCancelled then
                return raise (OperationCanceledException (scope.OuterToken))
            else
                let cmdLabel = Cmd.toLogString runtime.Redactor c

                if scope.IsStepTimedOut then
                    return Error (FailureKind.TimedOut (cmdLabel, scope.StepBudget.Value))
                else
                    let workDir = StepRuntime.resolveWorkDir runtime.WorkDir c.WorkDir
                    let envList = StepRuntime.buildChildEnvOverrides runtime c.Env
                    let mode = ProcInterpreter.selectSubprocessMode runtime cmdMode c

                    let options: SubprocessOptions =
                        { Subprocess.command c.Executable c.Args with
                            WorkingDirectory = Some workDir
                            Environment = envList
                            Mode = mode
                            OutputCapacity = 262144 }

                    let cmdTimeoutCts =
                        match c.Timeout with
                        | ValueSome span -> new CancellationTokenSource (span, runtime.TimeProvider)
                        | ValueNone -> null

                    let cmdLinkedCts =
                        if isNull cmdTimeoutCts then
                            null
                        else
                            CancellationTokenSource.CreateLinkedTokenSource (scope.StepToken, cmdTimeoutCts.Token)

                    let effectiveCt =
                        if isNull cmdLinkedCts then
                            scope.StepToken
                        else
                            cmdLinkedCts.Token

                    try
                        let mutable startFailure: FailureKind voption = ValueNone
                        let mutable sessionOpt: SubprocessSession voption = ValueNone

                        try
                            let session =
                                match options.Mode with
                                | SubprocessMode.Redirected ->
                                    let stdinBytes = RedirectedBatchRunner.encodeStdinBytes c.Stdin
                                    RedirectedBatchRunner.startRedirected options stdinBytes effectiveCt
                                | SubprocessMode.WindowsPseudoConsole _
                                | SubprocessMode.PosixPseudoTerminal _ -> Subprocess.start options effectiveCt

                            sessionOpt <- ValueSome session
                        with
                        | :? ThreadInterruptedException as tie -> ExceptionDispatchInfo.Throw tie
                        | :? OperationCanceledException when scope.IsOuterCancelled -> raise (OperationCanceledException (scope.OuterToken))
                        | :? OperationCanceledException ->
                            match ProcInterpreter.classifyTimeoutBudget scope cmdTimeoutCts c.Timeout with
                            | ValueSome budget -> startFailure <- ValueSome (FailureKind.TimedOut (cmdLabel, budget))
                            | ValueNone -> raise (OperationCanceledException (scope.OuterToken))
                        | :? Win32Exception
                        | :? IOException
                        | :? InvalidOperationException
                        | :? ArgumentException
                        | :? PlatformNotSupportedException
                        | :? UnauthorizedAccessException as ex ->
                            startFailure <- ValueSome (FailureKind.StartFailed (cmdLabel, runtime.Redactor.Mask ex.Message))
                        | ex -> startFailure <- ValueSome (FailureKind.ExceptionRaised ex)

                        match startFailure with
                        | ValueSome err -> return Error err
                        | ValueNone ->
                            let session = sessionOpt.Value
                            let fullCapture = (cmdMode <> StreamedRun)
                            let taps = c.LineTaps
                            let isStreamed = (cmdMode = StreamedRun)

                            let dispatchLine (streamKind: StdStream) (line: string) =
                                for tap in taps do
                                    tap streamKind line

                                if isStreamed then
                                    match runtime.OnStreamLine with
                                    | ValueSome onLine -> onLine streamKind (runtime.Redactor.Mask line)
                                    | ValueNone -> ()

                            let stdoutAcc = Utf8StreamAccumulator (fullCapture, fun line -> dispatchLine StdStream.Out line)

                            let stderrAcc = Utf8StreamAccumulator (fullCapture, fun line -> dispatchLine StdStream.Err line)

                            let processChunks (chunks: SubprocessChunk[]) =
                                for i = 0 to chunks.Length - 1 do
                                    let chunk = chunks[i]

                                    if isStreamed then
                                        match runtime.OnStreamChunk with
                                        | ValueSome onChunk -> onChunk chunk.Kind chunk.Bytes
                                        | ValueNone -> ()

                                    match chunk.Kind with
                                    | StandardOutput
                                    | TerminalOutput -> stdoutAcc.Feed (chunk.Bytes)
                                    | StandardError -> stderrAcc.Feed (chunk.Bytes)

                            let mutable exitCode = 0
                            let mutable execFailure: FailureKind voption = ValueNone
                            let mutable outerCancelled = false

                            try
                                let mutable reading = true

                                while reading do
                                    let! hasMore = session.WaitToRead effectiveCt

                                    if not hasMore then
                                        let remaining = session.Drain Int32.MaxValue

                                        if remaining.Length > 0 then
                                            processChunks remaining

                                        reading <- false
                                    else
                                        let drained = session.Drain 65536

                                        if drained.Length > 0 then
                                            processChunks drained

                                stdoutAcc.Finish ()
                                stderrAcc.Finish ()
                                let! code = session.Exit
                                exitCode <- code
                            with
                            | :? ThreadInterruptedException as tie ->
                                try
                                    do! session.Close ()
                                with _ ->
                                    ()

                                ExceptionDispatchInfo.Throw tie
                            | :? OperationCanceledException ->
                                try
                                    do! session.Close ()
                                with _ ->
                                    ()

                                if scope.IsOuterCancelled then
                                    outerCancelled <- true
                                else
                                    match ProcInterpreter.classifyTimeoutBudget scope cmdTimeoutCts c.Timeout with
                                    | ValueSome budget -> execFailure <- ValueSome (FailureKind.TimedOut (cmdLabel, budget))
                                    | ValueNone -> outerCancelled <- true
                            | ex ->
                                try
                                    do! session.Close ()
                                with _ ->
                                    ()

                                if scope.IsOuterCancelled then
                                    outerCancelled <- true
                                else
                                    match ProcInterpreter.classifyTimeoutBudget scope cmdTimeoutCts c.Timeout with
                                    | ValueSome budget -> execFailure <- ValueSome (FailureKind.TimedOut (cmdLabel, budget))
                                    | ValueNone -> execFailure <- ValueSome (FailureKind.ExceptionRaised ex)

                            if outerCancelled then
                                return raise (OperationCanceledException (scope.OuterToken))
                            else
                                match execFailure with
                                | ValueSome err -> return Error err
                                | ValueNone ->
                                    let rawCapture: ProcCapture =
                                        { ExitCode = exitCode; Stdout = stdoutAcc.CapturedText (); Stderr = stderrAcc.CapturedText () }

                                    match cmdMode with
                                    | UncheckedAttempt -> return Ok rawCapture
                                    | StreamedRun
                                    | CheckedCapture ->
                                        if ProcInterpreter.isAcceptedExitCode runtime c exitCode then
                                            return Ok rawCapture
                                        else
                                            let maskedCapture: ProcCapture =
                                                { ExitCode = exitCode
                                                  Stdout = runtime.Redactor.Mask rawCapture.Stdout
                                                  Stderr = runtime.Redactor.Mask rawCapture.Stderr }

                                            return Error (FailureKind.ExitCode (cmdLabel, exitCode, ValueSome maskedCapture))
                    finally
                        if not (isNull cmdLinkedCts) then
                            cmdLinkedCts.Dispose ()

                        if not (isNull cmdTimeoutCts) then
                            cmdTimeoutCts.Dispose ()
        }

    static member eval<'T> (scope: StepExecScope) (source: Proc<'T>) : Task<Result<'T, FailureKind>> =
        task {
            let runtime = scope.Runtime

            if scope.IsOuterCancelled then
                return raise (OperationCanceledException (scope.OuterToken))
            elif scope.IsStepTimedOut then
                return Error (FailureKind.TimedOut ("step", scope.StepBudget.Value))
            else
                match source.Instr with
                | Pure value -> return Ok value
                | Delay thunk ->
                    let mutable nextProc = Unchecked.defaultof<Proc<'T>>
                    let mutable delayErr: FailureKind voption = ValueNone

                    try
                        nextProc <- thunk ()
                    with
                    | :? ThreadInterruptedException as tie -> ExceptionDispatchInfo.Throw tie
                    | :? OperationCanceledException when scope.IsOuterCancelled -> raise (OperationCanceledException (scope.OuterToken))
                    | :? OperationCanceledException when scope.IsStepTimedOut ->
                        delayErr <- ValueSome (FailureKind.TimedOut ("step", scope.StepBudget.Value))
                    | ex -> delayErr <- ValueSome (FailureKind.ExceptionRaised ex)

                    match delayErr with
                    | ValueSome err -> return Error err
                    | ValueNone -> return! ProcInterpreter.eval scope nextProc

                | RunCmd (c, project) ->
                    let! cmdRes = ProcInterpreter.runCommand scope StreamedRun c

                    match cmdRes with
                    | Error err -> return Error err
                    | Ok _ -> return Ok (project ())

                | CaptureCmd (c, project) ->
                    let! cmdRes = ProcInterpreter.runCommand scope CheckedCapture c

                    match cmdRes with
                    | Error err -> return Error err
                    | Ok cap -> return project runtime.Redactor cap

                | AttemptCmd (c, project) ->
                    let! cmdRes = ProcInterpreter.runCommand scope UncheckedAttempt c

                    match cmdRes with
                    | Error err -> return Error err
                    | Ok cap -> return Ok (project cap)

                | Annotate (ann, project) ->
                    runtime.Annotate (StepRuntime.maskAnnotation runtime.Redactor ann)
                    return Ok (project ())

                | Fail reason -> return Error (FailureKind.Reported (runtime.Redactor.Mask reason))

                | FromTask run -> return! run scope

                | Bind bindNode -> return! bindNode.Execute (scope, ProcInterpreter.eval<'T>)

                | TryFinally (body, compensation) ->
                    let mutable bodyRes: Result<'T, FailureKind> voption = ValueNone
                    let mutable escapedEx: ExceptionDispatchInfo voption = ValueNone

                    try
                        let! r = ProcInterpreter.eval scope body
                        bodyRes <- ValueSome r
                    with ex ->
                        escapedEx <- ValueSome (ExceptionDispatchInfo.Capture ex)

                    let mutable compFailure: FailureKind voption = ValueNone

                    try
                        compensation ()
                    with
                    | :? ThreadInterruptedException as tie -> ExceptionDispatchInfo.Throw tie
                    | :? OperationCanceledException when scope.IsOuterCancelled -> raise (OperationCanceledException (scope.OuterToken))
                    | :? OperationCanceledException when scope.IsStepTimedOut ->
                        compFailure <- ValueSome (FailureKind.TimedOut ("step", scope.StepBudget.Value))
                    | ex -> compFailure <- ValueSome (FailureKind.ExceptionRaised ex)

                    match escapedEx with
                    | ValueSome edi ->
                        edi.Throw ()
                        return Unchecked.defaultof<_>
                    | ValueNone ->
                        match bodyRes.Value, compFailure with
                        | Error primaryErr, _ -> return Error primaryErr
                        | Ok _, ValueSome compErr -> return Error compErr
                        | Ok value, ValueNone -> return Ok value
        }

module private ProcTextHelpers =
    let splitNormalizedLines (stdout: string) : string[] =
        if String.IsNullOrEmpty stdout then
            Array.empty
        else
            let normalized = stdout.Replace("\r\n", "\n").Replace('\r', '\n')

            let trimmed =
                if normalized.EndsWith ('\n') then
                    normalized.Substring (0, normalized.Length - 1)
                else
                    normalized

            trimmed.Split ('\n')

/// Combinators and readers for building and inspecting <see cref="T:Ranvier.Build.Proc`1"/> computations.
[<RequireQualifiedAccess>]
module Proc =
    /// Lifts a pure value into a <see cref="T:Ranvier.Build.Proc`1"/> without spawning any process.
    let ret (value: 'T) : Proc<'T> =
        { Instr = Pure value }

    /// Transforms the successful result of a <see cref="T:Ranvier.Build.Proc`1"/> while preserving static command visibility.
    let map (mapping: 'A -> 'B) (source: Proc<'A>) : Proc<'B> =
        if isNull (box mapping) then
            raise (ArgumentNullException (nameof mapping))

        { Instr = Bind (MapBindNode<'A, 'B>(source, mapping) :> IProcBind<'B>) }

    /// Sequentially binds the result of a <see cref="T:Ranvier.Build.Proc`1"/> into a continuation returning the next <see cref="T:Ranvier.Build.Proc`1"/>.
    let bind (binder: 'A -> Proc<'B>) (source: Proc<'A>) : Proc<'B> =
        if isNull (box binder) then
            raise (ArgumentNullException (nameof binder))

        { Instr = Bind (MonadicBindNode<'A, 'B>(source, binder) :> IProcBind<'B>) }

    /// Runs a command streaming output according to the active step policy (PTY when eligible, otherwise redirected pipes) and failing on unaccepted exit codes.
    let run (c: Cmd) : Proc<unit> =
        { Instr = RunCmd (c, id) }

    /// Runs a command quietly in redirected mode, failing with full <see cref="T:Ranvier.Build.ProcCapture"/> on unaccepted exit codes, and returns captured stdout with trailing CR/LF characters trimmed.
    let text (c: Cmd) : Proc<string> =
        { Instr = CaptureCmd (c, fun _ cap -> Ok (cap.Stdout.TrimEnd ('\r', '\n'))) }

    /// Runs a command quietly in redirected mode, failing on unaccepted exit codes, and returns the full <see cref="T:Ranvier.Build.ProcCapture"/>.
    let raw (c: Cmd) : Proc<ProcCapture> =
        { Instr = CaptureCmd (c, fun _ cap -> Ok cap) }

    /// Runs a command quietly in redirected mode, failing on unaccepted exit codes, and splits normalized <c>\n</c> stdout lines (dropping a single trailing newline and returning an empty array on empty stdout).
    let lines (c: Cmd) : Proc<string[]> =
        { Instr = CaptureCmd (c, fun _ cap -> Ok (ProcTextHelpers.splitNormalizedLines cap.Stdout)) }

    /// Runs a command quietly in redirected mode and decodes captured stdout through a <see cref="T:Ranvier.Wire.WireCodec`1"/>, classifying codec errors as <see cref="F:Ranvier.Build.FailureKind.DecodeError"/>.
    let json (codec: WireCodec<'T>) (c: Cmd) : Proc<'T> =
        if isNull (box codec) then
            raise (ArgumentNullException (nameof codec))

        { Instr =
            CaptureCmd (
                c,
                fun redactor cap ->
                    match codec.Decode cap.Stdout with
                    | Ok decoded -> Ok decoded
                    | Error wireErr ->
                        let cmdLabel = Cmd.toLogString redactor c

                        Error (FailureKind.DecodeError (cmdLabel, redactor.Mask wireErr.Message, redactor.Mask cap.Stdout))
            ) }

    /// Runs a command quietly in redirected mode and returns <see cref="T:Ranvier.Build.ProcCapture"/> for any process that started and exited, regardless of exit code; launch failures still report <see cref="F:Ranvier.Build.FailureKind.StartFailed"/>.
    let attempt (c: Cmd) : Proc<ProcCapture> =
        { Instr = AttemptCmd (c, id) }

    /// Lifts a cancellation-aware <see cref="T:System.Threading.Tasks.Task`1"/> into <see cref="T:Ranvier.Build.Proc`1"/> under the active step timeout and cancellation budget.
    let ofTask (run: CancellationToken -> Task<'T>) : Proc<'T> =
        if isNull (box run) then
            raise (ArgumentNullException (nameof run))

        { Instr =
            FromTask (fun scope ->
                task {
                    if scope.IsOuterCancelled then
                        return raise (OperationCanceledException (scope.OuterToken))
                    elif scope.IsStepTimedOut then
                        return Error (FailureKind.TimedOut ("task", scope.StepBudget.Value))
                    else
                        try
                            let! value = run scope.StepToken
                            return Ok value
                        with
                        | :? ThreadInterruptedException as tie ->
                            ExceptionDispatchInfo.Throw tie
                            return Unchecked.defaultof<_>
                        | :? Ranvier.Dag.CycleDetected as cd ->
                            ExceptionDispatchInfo.Throw cd
                            return Unchecked.defaultof<_>
                        | :? OperationCanceledException when scope.IsOuterCancelled -> return raise (OperationCanceledException (scope.OuterToken))
                        | :? OperationCanceledException when scope.IsStepTimedOut ->
                            return Error (FailureKind.TimedOut ("task", scope.StepBudget.Value))
                        | ex -> return Error (FailureKind.ExceptionRaised ex)
                }) }

    /// Lifts an F# <see cref="T:Microsoft.FSharp.Control.FSharpAsync`1"/> computation into <see cref="T:Ranvier.Build.Proc`1"/> under the active step cancellation budget.
    let ofAsync (computation: Async<'T>) : Proc<'T> =
        if isNull (box computation) then
            raise (ArgumentNullException (nameof computation))

        ofTask (fun ct -> Async.StartAsTask (computation, cancellationToken = ct))

    /// Reads the ambient <see cref="T:Ranvier.Build.ProcContext"/> for the currently executing step.
    let context: Proc<ProcContext> =
        { Instr =
            FromTask (fun scope ->
                let ctx = StepRuntime.toProcContext scope.Runtime scope.EnvSnapshot scope.StepToken
                Task.FromResult (Ok ctx)) }

    /// Emits a structured <see cref="T:Ranvier.Build.Annotation"/> to the active invocation renderer.
    let annotate (annotation: Annotation) : Proc<unit> =
        { Instr = Annotate (annotation, id) }

    /// Emits an informational <see cref="F:Ranvier.Build.AnnotationSeverity.Notice"/> diagnostic annotation.
    let notice (message: string) : Proc<unit> =
        annotate (Annotation.notice message)

    /// Emits a <see cref="F:Ranvier.Build.AnnotationSeverity.Warning"/> diagnostic annotation.
    let warn (message: string) : Proc<unit> =
        annotate (Annotation.warning message)

    /// Emits an <see cref="F:Ranvier.Build.AnnotationSeverity.Error"/> diagnostic annotation without halting execution.
    let error (message: string) : Proc<unit> =
        annotate (Annotation.error message)

    /// Fails the enclosing step immediately with <see cref="F:Ranvier.Build.FailureKind.Reported"/>.
    let fail (reason: string) : Proc<'T> =
        if isNull reason then
            raise (ArgumentNullException (nameof reason))

        { Instr = Fail reason }

    /// Extracts all leading static <see cref="T:Ranvier.Build.Cmd"/> invocations without executing any subprocess; the returned boolean is <c>true</c> when inspection stopped at a dynamic <c>Bind</c> continuation or <c>FromTask</c>.
    let staticCommands (source: Proc<'T>) : Cmd list * bool =
        ProcStaticScanner.collect source

    /// Internal step interpreter executing a <see cref="T:Ranvier.Build.Proc`1"/> against a <see cref="T:Ranvier.Build.StepRuntime"/>.
    let internal execute (runtime: StepRuntime) (source: Proc<'T>) : Task<Result<'T, FailureKind>> =
        task {
            runtime.CancellationToken.ThrowIfCancellationRequested ()
            let envSnap = StepRuntime.buildContextEnv runtime

            let stepTimeoutCts =
                match runtime.StepTimeout with
                | ValueSome span -> new CancellationTokenSource (span, runtime.TimeProvider)
                | ValueNone -> null

            let stepLinkedCts =
                if isNull stepTimeoutCts then
                    null
                else
                    CancellationTokenSource.CreateLinkedTokenSource (runtime.CancellationToken, stepTimeoutCts.Token)

            let stepToken =
                if isNull stepLinkedCts then
                    runtime.CancellationToken
                else
                    stepLinkedCts.Token

            let scope: StepExecScope =
                { Runtime = runtime
                  EnvSnapshot = envSnap
                  OuterToken = runtime.CancellationToken
                  StepToken = stepToken
                  StepTimeoutCts = stepTimeoutCts
                  StepBudget = runtime.StepTimeout }

            try
                try
                    return! ProcInterpreter.eval scope source
                with
                | :? ThreadInterruptedException as tie ->
                    ExceptionDispatchInfo.Throw tie
                    return Unchecked.defaultof<_>
                | :? OperationCanceledException when scope.IsOuterCancelled -> return raise (OperationCanceledException (scope.OuterToken))
                | :? OperationCanceledException when scope.IsStepTimedOut -> return Error (FailureKind.TimedOut ("step", scope.StepBudget.Value))
            finally
                if not (isNull stepLinkedCts) then
                    stepLinkedCts.Dispose ()

                if not (isNull stepTimeoutCts) then
                    stepTimeoutCts.Dispose ()
        }

/// Computation expression builder for sequencing <see cref="T:Ranvier.Build.Cmd"/> and <see cref="T:Ranvier.Build.Proc`1"/> operations via <c>proc { ... }</c>.
[<Sealed>]
type ProcBuilder() =
    /// Yields a <see cref="T:Ranvier.Build.Cmd"/> for streamed execution via <c>Proc.run</c>.
    member _.Yield(c: Cmd) : Proc<unit> =
        Proc.run c

    /// Binds the result of a <see cref="T:Ranvier.Build.Proc`1"/> step into the remaining computation.
    member _.Bind(first: Proc<'A>, cont: 'A -> Proc<'T>) : Proc<'T> =
        Proc.bind cont first

    /// Wraps a pure value in a <see cref="T:Ranvier.Build.Proc`1"/>.
    member _.Return(value: 'T) : Proc<'T> =
        Proc.ret value

    /// Returns an existing <see cref="T:Ranvier.Build.Proc`1"/> directly.
    member _.ReturnFrom(source: Proc<'T>) : Proc<'T> = source

    /// Returns a no-op <c>Proc&lt;unit&gt;</c> step.
    member _.Zero() : Proc<unit> =
        Proc.ret ()

    /// Sequences a <c>Proc&lt;unit&gt;</c> step before a subsequent <see cref="T:Ranvier.Build.Proc`1"/> while preserving static command inspection across both steps.
    member _.Combine(first: Proc<unit>, second: Proc<'T>) : Proc<'T> =
        { Instr = Bind (CombineBindNode<'T>(first, second) :> IProcBind<'T>) }

    /// Delays construction of a <see cref="T:Ranvier.Build.Proc`1"/> body thunk.
    member _.Delay(thunk: unit -> Proc<'T>) : Proc<'T> =
        if isNull (box thunk) then
            raise (ArgumentNullException (nameof thunk))

        { Instr = Delay thunk }

    /// Executes a <c>while</c> loop lazily at runtime without unbounded recursion under <c>Tailcalls=false</c>.
    member _.While(guard: unit -> bool, body: Proc<unit>) : Proc<unit> =
        if isNull (box guard) then
            raise (ArgumentNullException (nameof guard))

        { Instr = Bind (WhileBindNode (guard, body) :> IProcBind<unit>) }

    /// Ensures a synchronous cleanup action runs when the wrapped <see cref="T:Ranvier.Build.Proc`1"/> completes, fails, or cancels.
    member _.TryFinally(body: Proc<'T>, compensation: unit -> unit) : Proc<'T> =
        if isNull (box compensation) then
            raise (ArgumentNullException (nameof compensation))

        { Instr = TryFinally (body, compensation) }

    /// Deterministically disposes an <see cref="T:System.IDisposable"/> resource when the inner <see cref="T:Ranvier.Build.Proc`1"/> scope exits.
    member _.Using<'D, 'T when 'D :> IDisposable>(r: 'D, body: 'D -> Proc<'T>) : Proc<'T> =
        if isNull (box body) then
            raise (ArgumentNullException (nameof body))

        { Instr =
            TryFinally (
                { Instr = Delay (fun () -> body r) },
                fun () ->
                    if not (isNull (box r)) then
                        r.Dispose ()
            ) }

    /// Iterates lazily over a sequence at runtime, disposing its enumerator deterministically when the loop finishes, fails, or cancels.
    member this.For(items: seq<'A>, body: 'A -> Proc<unit>) : Proc<unit> =
        if isNull (box items) then
            raise (ArgumentNullException (nameof items))

        if isNull (box body) then
            raise (ArgumentNullException (nameof body))

        this.Bind (
            Proc.ofTask (fun _ -> Task.FromResult (items.GetEnumerator ())),
            fun enum -> this.Using (enum, fun e -> this.While ((fun () -> e.MoveNext ()), { Instr = Delay (fun () -> body e.Current) }))
        )

/// Auto-opened <c>proc { ... }</c> computation expression syntax.
[<AutoOpen>]
module ProcBuilderSyntax =
    /// Computation expression builder for <see cref="T:Ranvier.Build.Proc`1"/> workflows.
    let proc = ProcBuilder ()

module internal AssemblyVisibility =
    [<assembly: System.Runtime.CompilerServices.InternalsVisibleTo("Ranvier.Build.Tests")>]
    do ()
