namespace Ranvier.Build.Tui

open System
open System.Collections.Generic
open System.Globalization
open System.Text
open Ranvier
open Ranvier.Build
open Ranvier.Build.Wire
open Ranvier.Keyboard
open Ranvier.Terminal
open Ranvier.Terminal.Css
open Ranvier.Terminal.View

/// Active primary workspace tab inside an interactive <see cref="T:Ranvier.Build.Tui.TuiSession"/>.
type TuiTab =
    /// Schema-driven typed command form and live command-line preview (<c>1 Configure</c>).
    | ConfigureTab
    /// Side-effect-free stage, producer, and cache readiness plan (<c>2 Explain</c>).
    | ExplainTab
    /// Live stage progress and scrollable command output stream (<c>3 Output</c>).
    | OutputTab
    /// Full-height interactive PTY/shell passthrough (<c>4 Terminal</c>).
    | TerminalTab

type internal TuiBreakpoint =
    | UltraSmall
    | Compact
    | Wide

type internal TuiStageProgressItem = { Key: string; Name: string; Depth: int; IsRunning: bool; Outcome: StageOutcome voption; ElapsedMs: float }

type internal TuiRunSummary =
    { RunId: int64
      Origin: RemoteRunOrigin
      CommandSummary: string
      IsRunning: bool
      ExitCode: int voption
      Outcome: StageOutcome voption
      ElapsedSeconds: float
      Stages: TuiStageProgressItem array }

[<NoEquality; NoComparison>]
type internal TuiViewHandles =
    { mutable RootNode: Node option
      mutable RunOutputNode: Node option
      mutable TerminalOutputNode: Node option
      mutable EscapeFocusTarget: Node option
      FocusedTextEditors: HashSet<Node> }

    member this.HasFocusedTextEditor: bool =
        if this.FocusedTextEditors.Count = 0 then
            false
        else
            match this.RootNode with
            | None -> false
            | Some root ->
                let mutable found = false

                for ed in this.FocusedTextEditors do
                    if not found && ed.Focused then
                        let mutable cur: Node option = Some ed
                        let mutable attached = false
                        let mutable visible = true

                        while cur.IsSome && visible do
                            let n = cur.Value

                            if not n.Style.Visible then
                                visible <- false
                            elif obj.ReferenceEquals (n, root) then
                                attached <- true
                                cur <- None
                            else
                                cur <- n.Parent

                        if visible && attached then
                            found <- true

                found

[<NoEquality; NoComparison>]
type internal TuiViewModel =
    { CliName: string
      RootDescription: string option
      FormStore: CommandFormStore
      Themes: TuiTheme array
      SocketPathDisplay: string
      Viewport: Signal<struct (int * int)>
      ActiveTab: Signal<TuiTab>
      ActiveTheme: Signal<TuiTheme>
      SelectedCommandKey: Signal<string option>
      FilterQuery: Signal<string>
      ExpandedTreeKeys: Signal<Set<string>>
      PreviewRevision: Signal<int>
      FormStructureRevision: Signal<int>
      SettledRunRevision: Signal<int>
      Runs: Signal<TuiRunSummary array>
      SelectedRunId: Signal<int64 option>
      SelectedStageFilter: Signal<string option>
      SelectedRunOutput: Signal<OutputSnapshot>
      SelectedRunHistoryOffset: Signal<int>
      SpinnerTick: Signal<int>
      Telemetry: Signal<SystemTelemetry>
      StatusNotice: Signal<string>
      ThemePopupOpen: Signal<bool>
      ThemePopupCursor: Signal<int>
      SysPopupOpen: Signal<bool>
      ConfirmQuitOpen: Signal<bool>
      CompactCmdDrawerOpen: Signal<bool>
      CompactRunsDrawerOpen: Signal<bool>
      ShellSnapshot: Signal<OutputSnapshot>
      ShellHistoryOffset: Signal<int>
      ShellExited: Signal<int voption>
      OnSelectTab: TuiTab -> unit
      OnSelectTheme: TuiTheme -> unit
      OnToggleThemePopup: unit -> unit
      OnToggleSysPopup: unit -> unit
      OnRunCurrentCommand: unit -> unit
      OnResetCurrentCommand: unit -> unit
      OnClearField: string -> string -> unit
      OnAddTokenItem: string -> string -> unit
      OnRemoveTokenItem: string -> string -> int -> unit
      OnSelectRun: int64 -> unit
      OnToggleStageFilter: string -> unit
      OnClearStageFilter: unit -> unit
      OnSelectRunStageFromSidebar: int64 -> string -> unit
      OnCancelSelectedRun: unit -> unit
      OnClearCompletedRuns: unit -> unit
      OnRestartShell: unit -> unit
      OnTerminalInput: InputEvent -> bool
      OnConfirmQuit: unit -> unit
      OnCancelQuit: unit -> unit
      OnRequestQuit: unit -> unit
      EvaluateExplain: string[] -> Result<ExplainDoc, int * string> }

module internal Views =
    let isNodeAttachedToRoot (root: Node) (node: Node) : bool =
        let mutable cur: Node option = Some node
        let mutable attached = false
        let mutable visible = true

        while cur.IsSome && visible do
            let n = cur.Value

            if not n.Style.Visible then
                visible <- false
            elif obj.ReferenceEquals (n, root) then
                attached <- true
                cur <- None
            else
                cur <- n.Parent

        visible && attached

    let spinnerFrames = [| "⠋"; "⠙"; "⠹"; "⠸"; "⠼"; "⠴"; "⠦"; "⠧"; "⠇"; "⠏" |]

    let classifyBreakpoint (width: int) (height: int) : TuiBreakpoint =
        if width < 50 || height < 12 then UltraSmall
        elif width < 100 || height < 26 then Compact
        else Wide

    let spinnerGlyph (tick: int) : string =
        let idx =
            ((tick % spinnerFrames.Length)
             + spinnerFrames.Length)
                %
                spinnerFrames.Length
        spinnerFrames[idx]

    let formatSecondsCompact (seconds: float) : string =
        BridgeHelpers.formatSecondsCompact seconds

    let formatMillisecondsCompact (ms: float) : string =
        BridgeHelpers.formatMillisecondsCompact ms

    let originPrefix (origin: RemoteRunOrigin) : string =
        match origin with
        | RemoteRunOrigin.LocalTui -> ""
        | RemoteRunOrigin.BridgedAi -> "[AI] "
        | RemoteRunOrigin.BridgedAiTelemetryOnly -> "[AI*] "
        | RemoteRunOrigin.BridgedExternal -> "[EXT] "

    let runStatusGlyph (tick: int) (run: TuiRunSummary) : string =
        if run.IsRunning then
            spinnerGlyph tick
        else
            match run.Outcome, run.ExitCode with
            | ValueSome StageOutcome.Cancelled, _ -> "–"
            | _, ValueSome 130 -> "–"
            | ValueSome StageOutcome.Failed, _ -> "✗"
            | _, ValueSome code when code <> 0 -> "✗"
            | _ -> "✓"

    let stageStatusGlyph (tick: int) (stg: TuiStageProgressItem) : string =
        if stg.IsRunning then
            spinnerGlyph tick
        else
            match stg.Outcome with
            | ValueSome StageOutcome.Succeeded -> "✓"
            | ValueSome (StageOutcome.Cached _) -> "◆"
            | ValueSome (StageOutcome.Skipped _) -> "↷"
            | ValueSome StageOutcome.Cancelled -> "–"
            | ValueSome StageOutcome.Failed -> "✗"
            | ValueNone -> "·"

    let elideSingleLine (maxCols: int) (raw: string) : string =
        if maxCols <= 0 || String.IsNullOrEmpty raw then
            ""
        else
            let clean = raw.Replace("\r\n", " ").Replace('\r', ' ').Replace('\n', ' ')
            let run = TextRun.prepare clean

            if run.Width <= maxCols then
                clean
            elif maxCols = 1 then
                "…"
            else
                let budget = maxCols - 1
                let sb = StringBuilder ()
                let mutable used = 0
                let mutable i = 0

                while i < run.Glyphs.Length
                      && used + max 1 run.Glyphs[i].Columns <= budget do
                    let g = run.Glyphs[i]

                    if g.Columns > 0 then
                        sb.Append (g.Text) |> ignore
                        used <- used + g.Columns

                    i <- i + 1

                sb.Append('…').ToString()

    let formatRunLine (maxCols: int) (tick: int) (run: TuiRunSummary) : string =
        let glyph = runStatusGlyph tick run
        let prefix = originPrefix run.Origin
        let timerText = formatSecondsCompact run.ElapsedSeconds
        let leftRaw = glyph + " " + prefix + run.CommandSummary
        let timerCols = (TextRun.prepare timerText).Width

        if maxCols <= timerCols + 4 then
            elideSingleLine maxCols (leftRaw + " " + timerText)
        else
            let leftBudget = max 1 (maxCols - timerCols - 1)
            let leftTrimmed = elideSingleLine leftBudget leftRaw
            let leftCols = (TextRun.prepare leftTrimmed).Width
            let pad = max 1 (maxCols - leftCols - timerCols)
            leftTrimmed + System.String (' ', pad) + timerText

    let private highlightDeclarations (theme: TuiTheme) : Declaration list =
        if theme.UseReverseHighlight then
            [ Css.color theme.Accent
              Css.backgroundColor theme.SurfaceAltBg
              Css.attributes (Attributes.Bold ||| Attributes.Reverse) ]
        else
            [ Css.color theme.BadgeInk; Css.backgroundColor theme.Accent; Css.attributes Attributes.Bold ]

    let private subtleButtonDeclarations (theme: TuiTheme) (focused: bool) : Declaration list =
        if focused then
            if theme.UseReverseHighlight then
                [ Css.color theme.Accent; Css.backgroundColor theme.SurfaceAltBg; Css.attributes Attributes.Reverse ]
            else
                [ Css.color theme.Bright; Css.backgroundColor theme.FocusBg; Css.attributes Attributes.Bold ]
        else
            [ Css.color theme.CanvasFg; Css.backgroundColor theme.SurfaceAltBg; Css.attributes Attributes.None ]

    let private trackTextEditor (handles: TuiViewHandles) (editorNode: Node) : Node =
        editorNode
        |> Dsl.onFocusChanged (fun focused ->
            if focused then
                handles.FocusedTextEditors.Add (editorNode)
                |> ignore
            else
                handles.FocusedTextEditors.Remove (editorNode)
                |> ignore)
        |> ignore

        onCleanup (fun () ->
            handles.FocusedTextEditors.Remove (editorNode)
            |> ignore)
        editorNode

    let private formatCacheStateBadge (state: CacheState) : string =
        match state with
        | CacheState.WarmMemory -> "[warm memory]"
        | CacheState.WarmDisk -> "[warm disk]"
        | CacheState.ComputeRequired -> "[compute]"
        | CacheState.Uncached -> "[uncached]"

    let private buildExplainLines (vm: TuiViewModel) (cmdKeyOpt: string option) : string array =
        match cmdKeyOpt with
        | None -> [| "Select a command to inspect its execution plan." |]
        | Some cmdKey ->
            let synth = vm.FormStore.Synthesize vm.CliName cmdKey
            let lines = ResizeArray<string>()
            lines.Add ("$ " + synth.DisplayPreview)
            lines.Add ("")

            if not synth.ValidationErrors.IsEmpty then
                lines.Add ("Validation errors:")

                for _, msg in synth.ValidationErrors do
                    lines.Add ("  ✗ " + msg)

                lines.ToArray ()
            else
                match vm.EvaluateExplain synth.ExecutionArgs with
                | Error (code, msg) ->
                    lines.Add (
                        "Explain error (code "
                        + code.ToString (CultureInfo.InvariantCulture)
                        + "):"
                    )

                    let split = (if isNull msg then "" else msg).Split('\n')

                    for i = 0 to split.Length - 1 do
                        lines.Add ("  " + split[i].TrimEnd('\r'))

                    lines.ToArray ()
                | Ok doc ->
                    let kindLabel =
                        match doc.CommandKind with
                        | CommandKind.Stages -> "[stages]"
                        | CommandKind.Action -> "[action]"
                        | CommandKind.Group -> "[group]"

                    lines.Add ("Command: " + doc.CommandName + " " + kindLabel)

                    match doc.Description with
                    | Some d when not (String.IsNullOrWhiteSpace d) -> lines.Add ("  " + d)
                    | _ -> ()

                    if not doc.Inputs.IsEmpty then
                        lines.Add ("")
                        lines.Add ("Inputs:")

                        for inp in doc.Inputs do
                            let valStr = defaultArg inp.Value "(unset)"
                            lines.Add ("  " + inp.Name + " = " + valStr)

                    if not doc.Producers.IsEmpty then
                        lines.Add ("")
                        lines.Add ("Producers:")

                        for prod in doc.Producers do
                            let reqText =
                                if prod.Requires.IsEmpty then
                                    ""
                                else
                                    " <- " + String.Join (", ", prod.Requires)

                            lines.Add (
                                "  • "
                                + prod.Name
                                + " "
                                + formatCacheStateBadge prod.CacheState
                                + reqText
                            )

                    if not doc.Stages.IsEmpty then
                        lines.Add ("")
                        lines.Add ("Stages:")
                        let stack = Stack<int * StageExplainDoc>()

                        let topArr = List.toArray doc.Stages

                        for i = topArr.Length - 1 downto 0 do
                            stack.Push ((0, topArr[i]))

                        while stack.Count > 0 do
                            let depth, stg = stack.Pop ()
                            let indent = System.String (' ', (depth + 1) * 2)

                            let statusPart =
                                match stg.SkippedReason with
                                | Some reason -> "[skip: " + reason + "]"
                                | None -> formatCacheStateBadge stg.CacheState

                            lines.Add (indent + "▸ " + stg.Name + " " + statusPart)

                            for cmdLine in stg.Commands do
                                lines.Add (indent + "    $ " + cmdLine)

                            if stg.CommandsTruncated then
                                lines.Add (indent + "    … (dynamic continuation)")

                            let nestedArr = List.toArray stg.Nested

                            for j = nestedArr.Length - 1 downto 0 do
                                stack.Push ((depth + 1, nestedArr[j]))

                    lines.ToArray ()

    let private buildCommandFilterAndTree (vm: TuiViewModel) (handles: TuiViewHandles) (treeHeightDecl: Declaration) : Node =
        let filterRow = Node.create [ Css.direction Row; Css.height (Css.cells 1); Css.gap 1 ] [||]
        let filterPrefix = Dsl.label "/ "
        let filterInput =
            Widgets.input [ Css.width (Css.flex 1); Css.height (Css.cells 1) ] vm.FilterQuery
            |> trackTextEditor handles

        createEffect (fun () ->
            let theme = vm.ActiveTheme.Value
            Node.setStyle [ Css.color theme.Accent ] filterPrefix
            Node.setStyle [ Css.width (Css.flex 1); Css.height (Css.cells 1); Css.color theme.Bright; Css.backgroundColor theme.InputBg ] filterInput)

        Node.setChildren [| filterPrefix; filterInput |] filterRow

        let treeItemsSig = createSignal (vm.FormStore.VisibleTree vm.FilterQuery.Peek)

        createEffect (fun () ->
            let q = vm.FilterQuery.Value
            treeItemsSig.Value <- vm.FormStore.VisibleTree q)

        let treeNode =
            Navigation.tree [ treeHeightDecl; Css.width (Css.flex 1) ] treeItemsSig vm.ExpandedTreeKeys vm.SelectedCommandKey

        Node.create [ Css.direction Column; Css.width (Css.flex 1); treeHeightDecl; Css.gap 1 ] [| filterRow; treeNode |]

    let private buildRunsRowsList (vm: TuiViewModel) (maxRowCols: unit -> int) : Node =
        let listContainer = Node.create [ Css.direction Column; Css.width (Css.flex 1); Css.height (Css.flex 1) ] [||]

        createEffect (fun () ->
            let runs = vm.Runs.Value
            let tick = vm.SpinnerTick.Value
            let selectedId = vm.SelectedRunId.Value
            let theme = vm.ActiveTheme.Value
            let cols = max 12 (maxRowCols ())

            let rowNodes =
                Array.init runs.Length (fun idx ->
                    let run = runs[idx]
                    let text = formatRunLine cols tick run
                    let isSel = (selectedId = Some run.RunId)

                    let fgColor =
                        if run.IsRunning then
                            theme.Accent
                        else
                            match run.Outcome, run.ExitCode with
                            | ValueSome StageOutcome.Cancelled, _
                            | _, ValueSome 130 -> theme.Warning
                            | ValueSome StageOutcome.Failed, _ -> theme.Danger
                            | _, ValueSome c when c <> 0 -> theme.Danger
                            | _ -> theme.Success

                    let rowDecls =
                        if isSel then
                            if theme.UseReverseHighlight then
                                [ Css.height (Css.cells 1)
                                  Css.width (Css.flex 1)
                                  Css.color fgColor
                                  Css.backgroundColor theme.SurfaceBg
                                  Css.attributes Attributes.Reverse ]
                            else
                                [ Css.height (Css.cells 1); Css.width (Css.flex 1); Css.color fgColor; Css.backgroundColor theme.FocusBg ]
                        else
                            [ Css.height (Css.cells 1); Css.width (Css.flex 1); Css.color fgColor; Css.backgroundColor theme.SurfaceBg ]

                    Widgets.button rowDecls text (fun () -> vm.OnSelectRun run.RunId))

            Node.setChildren rowNodes listContainer)

        listContainer

    let private buildFieldRow
        (vm: TuiViewModel)
        (handles: TuiViewHandles)
        (cmdKey: string)
        (bp: TuiBreakpoint)
        (field: FormField)
        : Node * Node list =
        let fieldFocused = createSignal false

        let attachFocusTracking (n: Node) : Node =
            n
            |> Dsl.onFocusChanged (fun f -> fieldFocused.Value <- f)
            |> Dsl.onEvent (fun ev ->
                match ev with
                | Key k when
                    not k.Released
                    && not k.Paste
                    && k.Key = Key.Character
                    && (k.Scalar = int 'u' || k.Scalar = int 'U')
                    && (k.Modifiers &&& Modifiers.Control
                        <> Modifiers.None)
                    ->
                    vm.OnClearField cmdKey field.Key
                    true
                | _ -> false)

        let reqSuffix = if field.Required then " *" else ""
        let headerTitle =
            field.FlagOrName
            + reqSuffix
            + " ["
            + field.TypeBadge
            + "]"

        let popups = ResizeArray<Node>()

        let controlNode =
            match field.Control with
            | BoolToggle (initialVal, defVal) ->
                let sigBool = createSignal initialVal
                let mutable initialized = false

                createEffect (fun () ->
                    let v = sigBool.Value

                    if initialized then
                        vm.FormStore.UpdateField cmdKey field.Key (fun _ -> BoolToggle (v, defVal))
                        vm.PreviewRevision.Value <- vm.PreviewRevision.Peek + 1
                    else
                        initialized <- true)

                let cb =
                    Widgets.checkbox [ Css.height (Css.cells 1) ] headerTitle sigBool
                    |> attachFocusTracking

                createEffect (fun () ->
                    let theme = vm.ActiveTheme.Value
                    let foc = fieldFocused.Value

                    Node.setStyle
                        (if foc && theme.UseReverseHighlight then
                             [ Css.height (Css.cells 1)
                               Css.color theme.Accent
                               Css.backgroundColor theme.SurfaceBg
                               Css.attributes Attributes.Reverse ]
                         elif foc then
                             [ Css.height (Css.cells 1); Css.color theme.Bright; Css.backgroundColor theme.FocusBg ]
                         else
                             [ Css.height (Css.cells 1); Css.color theme.CanvasFg; Css.backgroundColor theme.SurfaceBg ])
                        cb)

                cb

            | SingleChoice (choices, unsetAllowed, initialSelected, defVal) ->
                let unsetToken = "__ranvier_unset__"

                let optionPairs =
                    [| if unsetAllowed then
                           yield (unsetToken, "(unset)")
                       for c in choices do
                           yield (c, c) |]

                let optionsSig = createSignal optionPairs

                let initialKey =
                    match initialSelected with
                    | Some s -> Some s
                    | None when unsetAllowed -> Some unsetToken
                    | None -> None

                let selSig = createSignal initialKey
                let mutable initialized = false

                createEffect (fun () ->
                    let chosen = selSig.Value

                    if initialized then
                        let mapped =
                            match chosen with
                            | Some k when String.Equals (k, unsetToken, StringComparison.Ordinal) -> None
                            | other -> other

                        vm.FormStore.UpdateField cmdKey field.Key (fun _ -> SingleChoice (choices, unsetAllowed, mapped, defVal))
                        vm.PreviewRevision.Value <- vm.PreviewRevision.Peek + 1
                    else
                        initialized <- true)

                let initialTheme = vm.ActiveTheme.Peek

                let anchor, popup =
                    Select.single
                        [ Css.height (Css.cells 1); Css.minWidth 16; Css.color initialTheme.Bright; Css.backgroundColor initialTheme.InputBg ]
                        [ Css.border Rounded
                          Css.paddingXY 1 0
                          Css.minWidth 20
                          Css.color initialTheme.CanvasFg
                          Css.backgroundColor initialTheme.PopupBg ]
                        "(select)"
                        6
                        optionsSig
                        selSig

                popup
                |> Dsl.bindStyle (fun () ->
                    let theme = vm.ActiveTheme.Value
                    [ Css.color theme.CanvasFg; Css.backgroundColor theme.PopupBg ])
                |> ignore

                let trackedAnchor = attachFocusTracking anchor
                popups.Add (popup)

                let lbl = Dsl.label (headerTitle + ": ")

                createEffect (fun () ->
                    let theme = vm.ActiveTheme.Value
                    Node.setStyle [ Css.color theme.CanvasFg ] lbl
                    Node.setStyle
                        [ Css.height (Css.cells 1); Css.minWidth 16; Css.color theme.Bright; Css.backgroundColor theme.InputBg ]
                        trackedAnchor)

                Node.create [ Css.direction Row; Css.height (Css.cells 1); Css.gap 1 ] [| lbl; trackedAnchor |]

            | MultiChoice (choices, initialSet, defSet) ->
                let optionPairs = [| for c in choices -> (c, c) |]
                let optionsSig = createSignal optionPairs
                let checkedSig = createSignal initialSet
                let mutable initialized = false

                createEffect (fun () ->
                    let curSet = checkedSig.Value

                    if initialized then
                        vm.FormStore.UpdateField cmdKey field.Key (fun _ -> MultiChoice (choices, curSet, defSet))
                        vm.PreviewRevision.Value <- vm.PreviewRevision.Peek + 1
                    else
                        initialized <- true)

                let initialTheme = vm.ActiveTheme.Peek

                let anchor, popup =
                    Select.multiple
                        [ Css.height (Css.cells 1); Css.minWidth 18; Css.color initialTheme.Bright; Css.backgroundColor initialTheme.InputBg ]
                        [ Css.border Rounded
                          Css.paddingXY 1 0
                          Css.minWidth 22
                          Css.color initialTheme.CanvasFg
                          Css.backgroundColor initialTheme.PopupBg ]
                        "(none)"
                        6
                        optionsSig
                        checkedSig

                popup
                |> Dsl.bindStyle (fun () ->
                    let theme = vm.ActiveTheme.Value
                    [ Css.color theme.CanvasFg; Css.backgroundColor theme.PopupBg ])
                |> ignore

                let trackedAnchor = attachFocusTracking anchor
                popups.Add (popup)
                let lbl = Dsl.label (headerTitle + ": ")

                createEffect (fun () ->
                    let theme = vm.ActiveTheme.Value
                    Node.setStyle [ Css.color theme.CanvasFg ] lbl
                    Node.setStyle
                        [ Css.height (Css.cells 1); Css.minWidth 18; Css.color theme.Bright; Css.backgroundColor theme.InputBg ]
                        trackedAnchor)

                Node.create [ Css.direction Row; Css.height (Css.cells 1); Css.gap 1 ] [| lbl; trackedAnchor |]

            | ScalarInput (kind, initialText, _, defaultVal, initialErr) ->
                let textSig = createSignal initialText
                let errSig = createSignal initialErr
                let mutable initialized = false

                createEffect (fun () ->
                    let txt = textSig.Value

                    if initialized then
                        vm.FormStore.UpdateField cmdKey field.Key (fun _ -> ScalarInput (kind, txt, true, defaultVal, None))
                        let updatedFields = vm.FormStore.GetFields cmdKey

                        let latestErr =
                            updatedFields
                            |> Array.tryPick (fun f ->
                                if String.Equals (f.Key, field.Key, StringComparison.Ordinal) then
                                    match f.Control with
                                    | ScalarInput (_, _, _, _, e) -> e
                                    | _ -> None
                                else
                                    None)

                        errSig.Value <- latestErr
                        vm.PreviewRevision.Value <- vm.PreviewRevision.Peek + 1
                    else
                        initialized <- true)

                let lbl = Dsl.label (headerTitle + ": ")

                let editor =
                    Widgets.input [ Css.width (Css.flex 1); Css.height (Css.cells 1); Css.minWidth 14 ] textSig
                    |> trackTextEditor handles
                    |> attachFocusTracking

                let rowNode =
                    Node.create [ Css.direction Row; Css.height (Css.cells 1); Css.width (Css.flex 1); Css.gap 1 ] [| lbl; editor |]
                let errNode = Node.create [ Css.height (Css.cells 1) ] [||]
                let wrapper = Node.create [ Css.direction Column; Css.width (Css.flex 1) ] [| rowNode |]

                createEffect (fun () ->
                    let theme = vm.ActiveTheme.Value
                    Node.setStyle [ Css.color theme.CanvasFg ] lbl
                    Node.setStyle
                        [ Css.width (Css.flex 1)
                          Css.height (Css.cells 1)
                          Css.minWidth 14
                          Css.color theme.Bright
                          Css.backgroundColor theme.InputBg ]
                        editor
                    Node.setStyle [ Css.height (Css.cells 1); Css.color theme.Danger ] errNode)

                createEffect (fun () ->
                    match errSig.Value with
                    | Some errMsg ->
                        Node.setText ("    ✗ " + errMsg) errNode
                        Node.setChildren [| rowNode; errNode |] wrapper
                    | None -> Node.setChildren [| rowNode |] wrapper)

                wrapper

            | TokenList (items, defItems) ->
                let lbl = Dsl.label (headerTitle + ":")
                let addBtn =
                    Widgets.button [ Css.height (Css.cells 1) ] "[+ Add]" (fun () -> vm.OnAddTokenItem cmdKey field.Key)
                    |> attachFocusTracking

                let topRow = Node.create [ Css.direction Row; Css.height (Css.cells 1); Css.gap 2 ] [| lbl; addBtn |]
                let itemRows = ResizeArray<Node>()
                let currentItems = Array.ofList items

                for idx = 0 to currentItems.Length - 1 do
                    let itemSig = createSignal currentItems[idx]
                    let mutable itemInit = false

                    createEffect (fun () ->
                        let nextVal = itemSig.Value

                        if itemInit then
                            currentItems[idx] <- nextVal
                            vm.FormStore.UpdateField cmdKey field.Key (fun _ -> TokenList (Array.toList currentItems, defItems))
                            vm.PreviewRevision.Value <- vm.PreviewRevision.Peek + 1
                        else
                            itemInit <- true)

                    let itemEditor =
                        Widgets.input [ Css.width (Css.flex 1); Css.height (Css.cells 1) ] itemSig
                        |> trackTextEditor handles
                        |> attachFocusTracking

                    let capturedIdx = idx
                    let rmBtn =
                        Widgets.button [ Css.height (Css.cells 1) ] "[×]" (fun () -> vm.OnRemoveTokenItem cmdKey field.Key capturedIdx)
                        |> attachFocusTracking

                    createEffect (fun () ->
                        let theme = vm.ActiveTheme.Value
                        Node.setStyle
                            [ Css.width (Css.flex 1); Css.height (Css.cells 1); Css.color theme.Bright; Css.backgroundColor theme.InputBg ]
                            itemEditor
                        Node.setStyle [ Css.height (Css.cells 1); Css.color theme.Danger ] rmBtn)

                    itemRows.Add (
                        Node.create
                            [ Css.direction Row; Css.height (Css.cells 1); Css.width (Css.flex 1); Css.gap 1 ]
                            [| Dsl.label "  • "; itemEditor; rmBtn |]
                    )

                createEffect (fun () ->
                    let theme = vm.ActiveTheme.Value
                    Node.setStyle [ Css.color theme.CanvasFg ] lbl
                    Node.setStyle [ Css.height (Css.cells 1); Css.color theme.Accent ] addBtn)

                Node.create [ Css.direction Column; Css.width (Css.flex 1) ] (Array.append [| topRow |] (itemRows.ToArray ()))

            | SecretInput (hasEnvDefault, initialOverride) ->
                let secretLen =
                    match initialOverride with
                    | Some s -> s.Length
                    | None -> 0

                let secretValueRef = ref (defaultArg initialOverride "")
                let displaySig = createSignal (System.String ('•', secretLen))

                let statusLabel =
                    Dsl.text (fun () ->
                        let _ = vm.PreviewRevision.Value

                        if (secretValueRef.Value).Length > 0 then "(override set)"
                        elif hasEnvDefault then "•••••••• (env default)"
                        else "(unset)")

                let secretBox = Node.create [ Css.width (Css.flex 1); Css.height (Css.cells 1); Css.minWidth 14 ] [||]
                secretBox.Focusable <- true

                secretBox
                |> trackTextEditor handles
                |> attachFocusTracking
                |> Dsl.onEvent (fun ev ->
                    match ev with
                    | Key k when not k.Released ->
                        match k.LogicalKey with
                        | LogicalKey.Editing EditingKey.Backspace when not k.Paste && secretValueRef.Value.Length > 0 ->
                            let cur = secretValueRef.Value
                            let next = cur.Substring (0, cur.Length - 1)
                            secretValueRef.Value <- next
                            displaySig.Value <- System.String ('•', next.Length)
                            let ov = if next.Length = 0 then None else Some next
                            vm.FormStore.UpdateField cmdKey field.Key (fun _ -> SecretInput (hasEnvDefault, ov))
                            vm.PreviewRevision.Value <- vm.PreviewRevision.Peek + 1
                            true
                        | LogicalKey.Character _
                        | LogicalKey.Whitespace Space when
                            k.Scalar >= 32
                            && k.Scalar <= 0x10FFFF
                            && (k.Paste
                                || k.Modifiers
                                   &&& (Modifiers.Control ||| Modifiers.Alt)
                                    =
                                    Modifiers.None)
                            ->
                            let ch = Char.ConvertFromUtf32 k.Scalar
                            let next = secretValueRef.Value + ch
                            secretValueRef.Value <- next
                            displaySig.Value <- System.String ('•', next.Length)
                            vm.FormStore.UpdateField cmdKey field.Key (fun _ -> SecretInput (hasEnvDefault, Some next))
                            vm.PreviewRevision.Value <- vm.PreviewRevision.Peek + 1
                            true
                        | _ -> false
                    | _ -> false)
                |> ignore

                createEffect (fun () ->
                    let masked = displaySig.Value
                    Node.setText masked secretBox
                    Node.setCaret masked.Length secretBox)

                let lbl = Dsl.label (headerTitle + ": ")

                createEffect (fun () ->
                    let theme = vm.ActiveTheme.Value
                    Node.setStyle [ Css.color theme.CanvasFg ] lbl
                    Node.setStyle [ Css.color theme.Muted ] statusLabel
                    Node.setStyle
                        [ Css.width (Css.flex 1)
                          Css.height (Css.cells 1)
                          Css.minWidth 14
                          Css.color theme.Warning
                          Css.backgroundColor theme.InputBg ]
                        secretBox)

                Node.create [ Css.direction Row; Css.height (Css.cells 1); Css.width (Css.flex 1); Css.gap 1 ] [| lbl; secretBox; statusLabel |]

        let container = Node.create [ Css.direction Column; Css.width (Css.flex 1) ] [||]

        match field.Description with
        | None -> Node.setChildren [| controlNode |] container
        | Some desc when String.IsNullOrWhiteSpace desc -> Node.setChildren [| controlNode |] container
        | Some desc ->
            let descNode = Dsl.label ("    " + desc)

            createEffect (fun () ->
                let theme = vm.ActiveTheme.Value
                Node.setStyle [ Css.color theme.Muted; Css.wrap true ] descNode)

            if bp = Wide then
                Node.setChildren [| controlNode; descNode |] container
            else
                let foldMarker = Dsl.label "▸ "
                let topWithFold = Node.create [ Css.direction Row; Css.width (Css.flex 1) ] [| foldMarker; controlNode |]

                createEffect (fun () ->
                    let theme = vm.ActiveTheme.Value
                    Node.setStyle [ Css.color theme.Muted ] foldMarker)

                createEffect (fun () ->
                    if fieldFocused.Value then
                        Node.setText "▾ " foldMarker
                        Node.setChildren [| topWithFold; descNode |] container
                    else
                        Node.setText "▸ " foldMarker
                        Node.setChildren [| topWithFold |] container)

        container, List.ofSeq popups

    let buildWorkspace (vm: TuiViewModel) : Node * TuiViewHandles =
        let handles =
            { RootNode = None
              RunOutputNode = None
              TerminalOutputNode = None
              EscapeFocusTarget = None
              FocusedTextEditors = HashSet<Node>(HashIdentity.Reference) }

        let breakpointMemo =
            createMemo (fun _ ->
                let struct (w, h) = vm.Viewport.Value
                classifyBreakpoint w h)

        // Permanent OutputView nodes so resizing/tab-switching never tears down buffers or focus
        let runOutputNode =
            OutputView.create [ Css.width (Css.flex 1); Css.height (Css.flex 1); Css.border Rounded ] vm.SelectedRunOutput vm.SelectedRunHistoryOffset
            |> Dsl.id "tui-run-output"

        let termOutputNode =
            OutputView.interactive
                [ Css.width (Css.flex 1); Css.height (Css.flex 1); Css.border Rounded ]
                vm.ShellSnapshot
                vm.ShellHistoryOffset
                vm.OnTerminalInput
            |> Dsl.id "tui-terminal-output"

        handles.RunOutputNode <- Some runOutputNode
        handles.TerminalOutputNode <- Some termOutputNode

        createEffect (fun () ->
            let theme = vm.ActiveTheme.Value
            Node.mergeStyle [ Css.color theme.CanvasFg; Css.backgroundColor theme.SurfaceBg ] runOutputNode
            Node.mergeStyle [ Css.color theme.CanvasFg; Css.backgroundColor theme.TerminalBg ] termOutputNode)

        // 1. Top Bar
        let cliTitleLabel = Dsl.label (" " + vm.CliName + " ")
        let rootDescLabel = Dsl.label ""

        let themeBtnFocusedSig = createSignal false

        let themeBtn =
            Widgets.button [ Css.height (Css.cells 1) ] "" (fun () -> vm.OnToggleThemePopup ())
            |> Dsl.id "tui-theme-btn"
            |> Dsl.onFocusChanged (fun focused -> themeBtnFocusedSig.Value <- focused)

        handles.EscapeFocusTarget <- Some themeBtn

        let tabConfigureBtn = Widgets.button [ Css.height (Css.cells 1) ] " 1 Configure " (fun () -> vm.OnSelectTab ConfigureTab)
        let tabExplainBtn = Widgets.button [ Css.height (Css.cells 1) ] " 2 Explain " (fun () -> vm.OnSelectTab ExplainTab)
        let tabOutputBtn = Widgets.button [ Css.height (Css.cells 1) ] " 3 Output " (fun () -> vm.OnSelectTab OutputTab)
        let tabTerminalBtn = Widgets.button [ Css.height (Css.cells 1) ] " 4 Terminal " (fun () -> vm.OnSelectTab TerminalTab)
        let quitBtn = Widgets.button [ Css.height (Css.cells 1) ] " [×] " (fun () -> vm.OnRequestQuit ())

        let spacer = Node.create [ Css.width (Css.flex 1); Css.height (Css.cells 1) ] [||]

        let topBar =
            Node.create
                [ Css.direction Row; Css.height (Css.cells 1); Css.width (Css.flex 1); Css.gap 1 ]
                [| cliTitleLabel
                   rootDescLabel
                   spacer
                   themeBtn
                   tabConfigureBtn
                   tabExplainBtn
                   tabOutputBtn
                   tabTerminalBtn
                   quitBtn |]

        createEffect (fun () ->
            let theme = vm.ActiveTheme.Value
            let tab = vm.ActiveTab.Value
            let bp = breakpointMemo.Value
            let themeBtnFocused = themeBtnFocusedSig.Value

            Node.setText ("[Theme: " + theme.Name + " ▾]") themeBtn

            match vm.RootDescription with
            | Some desc when bp = Wide && not (String.IsNullOrWhiteSpace desc) ->
                Node.setText (elideSingleLine 24 desc) rootDescLabel
                Node.setStyle [ Css.visible true; Css.color theme.Muted; Css.backgroundColor theme.SurfaceAltBg ] rootDescLabel
            | _ ->
                Node.setText "" rootDescLabel
                Node.setStyle [ Css.visible false ] rootDescLabel

            Node.setStyle
                [ Css.direction Row
                  Css.height (Css.cells 1)
                  Css.width (Css.flex 1)
                  Css.gap 1
                  Css.backgroundColor theme.SurfaceAltBg
                  Css.color theme.CanvasFg ]
                topBar
            Node.setStyle
                (Css.height (Css.cells 1)
                 :: highlightDeclarations theme)
                cliTitleLabel
            Node.setStyle
                (Css.height (Css.cells 1)
                 :: subtleButtonDeclarations theme themeBtnFocused)
                themeBtn
            Node.setStyle [ Css.width (Css.flex 1); Css.height (Css.cells 1); Css.backgroundColor theme.SurfaceAltBg ] spacer
            Node.setStyle [ Css.height (Css.cells 1); Css.color theme.Danger; Css.backgroundColor theme.SurfaceAltBg ] quitBtn

            let setTabStyle (isAct: bool) (btn: Node) =
                if isAct then
                    Node.setStyle
                        (Css.height (Css.cells 1)
                         :: highlightDeclarations theme)
                        btn
                else
                    Node.setStyle [ Css.height (Css.cells 1); Css.color theme.Muted; Css.backgroundColor theme.SurfaceAltBg ] btn

            setTabStyle (tab = ConfigureTab) tabConfigureBtn
            setTabStyle (tab = ExplainTab) tabExplainBtn
            setTabStyle (tab = OutputTab) tabOutputBtn
            setTabStyle (tab = TerminalTab) tabTerminalBtn)

        // 2. Compact Mode Collapsible Drawers ("▸ Cmd: ..." and "▸ Runs: ...")
        let compactCmdHeaderBtn =
            Widgets.button [ Css.height (Css.cells 1); Css.width (Css.flex 1) ] "" (fun () ->
                vm.CompactCmdDrawerOpen.Value <- not vm.CompactCmdDrawerOpen.Peek)

        let compactTreeBody = buildCommandFilterAndTree vm handles (Css.height (Css.cells 6))

        let compactCmdDrawer = Node.create [ Css.direction Column; Css.width (Css.flex 1) ] [||]

        let compactRunsHeaderBtn =
            Widgets.button [ Css.height (Css.cells 1); Css.width (Css.flex 1) ] "" (fun () ->
                vm.CompactRunsDrawerOpen.Value <- not vm.CompactRunsDrawerOpen.Peek)

        let compactRunsClearBtn = Widgets.button [ Css.height (Css.cells 1) ] "[Clear]" (fun () -> vm.OnClearCompletedRuns ())

        let compactRunsHeaderRow =
            Node.create
                [ Css.direction Row; Css.height (Css.cells 1); Css.width (Css.flex 1); Css.gap 1 ]
                [| compactRunsHeaderBtn; compactRunsClearBtn |]

        let compactRunsList =
            buildRunsRowsList vm (fun () ->
                let struct (w, _) = vm.Viewport.Peek
                max 20 (w - 4))

        let compactRunsBody = Node.create [ Css.direction Column; Css.width (Css.flex 1); Css.maxHeight 5 ] [| compactRunsList |]

        let compactRunsDrawer = Node.create [ Css.direction Column; Css.width (Css.flex 1) ] [||]
        let compactDrawersContainer = Node.create [ Css.direction Column; Css.width (Css.flex 1) ] [||]

        createEffect (fun () ->
            let bp = breakpointMemo.Value
            let tab = vm.ActiveTab.Value
            let runs = vm.Runs.Value
            let cmdOpen = vm.CompactCmdDrawerOpen.Value
            let runsOpen = vm.CompactRunsDrawerOpen.Value
            let selCmd = defaultArg vm.SelectedCommandKey.Value "(none)"
            let theme = vm.ActiveTheme.Value
            let tick = vm.SpinnerTick.Value

            if bp <> Compact then
                Node.setStyle [ Css.visible false ] compactDrawersContainer
                Node.setChildren [||] compactDrawersContainer
            else
                Node.setStyle
                    [ Css.direction Column; Css.width (Css.flex 1); Css.visible true; Css.backgroundColor theme.SurfaceAltBg ]
                    compactDrawersContainer

                let cmdPrefix = if cmdOpen then "▾ Cmd: " else "▸ Cmd: "
                Node.setText (cmdPrefix + selCmd) compactCmdHeaderBtn
                Node.setStyle
                    [ Css.height (Css.cells 1); Css.width (Css.flex 1); Css.color theme.Bright; Css.backgroundColor theme.SurfaceAltBg ]
                    compactCmdHeaderBtn
                Node.setChildren
                    (if cmdOpen then
                         [| compactCmdHeaderBtn; compactTreeBody |]
                     else
                         [| compactCmdHeaderBtn |])
                    compactCmdDrawer

                let mutable activeCnt = 0
                let mutable doneCnt = 0

                for i = 0 to runs.Length - 1 do
                    if runs[i].IsRunning then
                        activeCnt <- activeCnt + 1
                    else
                        doneCnt <- doneCnt + 1

                let runsPrefix = if runsOpen then "▾ Runs: " else "▸ Runs: "

                let runsSummary =
                    (if activeCnt > 0 then
                         spinnerGlyph tick
                         + " "
                         + activeCnt.ToString (CultureInfo.InvariantCulture)
                         + " · "
                     else
                         "")
                    + "✓ "
                    + doneCnt.ToString (CultureInfo.InvariantCulture)

                Node.setText (runsPrefix + runsSummary) compactRunsHeaderBtn
                Node.setStyle
                    [ Css.height (Css.cells 1); Css.width (Css.flex 1); Css.color theme.Accent; Css.backgroundColor theme.SurfaceAltBg ]
                    compactRunsHeaderBtn
                Node.setStyle [ Css.height (Css.cells 1); Css.color theme.Muted; Css.backgroundColor theme.SurfaceAltBg ] compactRunsClearBtn
                Node.setChildren
                    (if runsOpen then
                         [| compactRunsHeaderRow; compactRunsBody |]
                     else
                         [| compactRunsHeaderRow |])
                    compactRunsDrawer

                let drawers = ResizeArray<Node>(2)

                if tab <> TerminalTab then
                    drawers.Add (compactCmdDrawer)

                if runs.Length > 0 then
                    drawers.Add (compactRunsDrawer)

                Node.setChildren (drawers.ToArray ()) compactDrawersContainer)

        // 3. Left Sidebar (Wide mode: COMMANDS + Dynamic RUNS)
        let commandsTitle = Dsl.label "COMMANDS"
        let wideTreeBody = buildCommandFilterAndTree vm handles (Css.height (Css.flex 1))

        let commandsPanel =
            Node.create
                [ Css.direction Column; Css.width (Css.flex 1); Css.height (Css.flex 1); Css.border Rounded; Css.paddingXY 1 0 ]
                [| commandsTitle; wideTreeBody |]

        let runsTitle = Dsl.label ""
        let runsSpacer = Node.create [ Css.width (Css.flex 1); Css.height (Css.cells 1) ] [||]
        let runsClearBtn = Widgets.button [ Css.height (Css.cells 1) ] "[Clear]" (fun () -> vm.OnClearCompletedRuns ())
        let runsHeaderRow =
            Node.create [ Css.direction Row; Css.height (Css.cells 1); Css.width (Css.flex 1) ] [| runsTitle; runsSpacer; runsClearBtn |]
        let wideRunsList = buildRunsRowsList vm (fun () -> 26)
        let termStagesHeader = Dsl.label "STAGES"
        let termStagesList = Node.create [ Css.direction Column; Css.width (Css.flex 1); Css.maxHeight 10 ] [||]
        let termStagesBox = Node.create [ Css.direction Column; Css.width (Css.flex 1) ] [| termStagesHeader; termStagesList |]

        let runsPanel =
            Node.create [ Css.direction Column; Css.width (Css.flex 1); Css.border Rounded; Css.paddingXY 1 0 ] [| runsHeaderRow; wideRunsList |]

        let leftSidebar = Node.create [ Css.direction Column; Css.width (Css.cells 30); Css.height (Css.flex 1); Css.gap 1 ] [||]

        createEffect (fun () ->
            let bp = breakpointMemo.Value
            let struct (_, vh) = vm.Viewport.Value
            let tab = vm.ActiveTab.Value
            let runs = vm.Runs.Value
            let selId = vm.SelectedRunId.Value
            let tick = vm.SpinnerTick.Value
            let theme = vm.ActiveTheme.Value

            Node.setStyle
                [ Css.direction Column
                  Css.width (Css.flex 1)
                  Css.height (Css.flex 1)
                  Css.border Rounded
                  Css.paddingXY 1 0
                  Css.color theme.CanvasFg
                  Css.backgroundColor theme.SurfaceBg ]
                commandsPanel
            Node.setStyle [ Css.color theme.Accent; Css.attributes Attributes.Bold ] commandsTitle
            Node.setStyle [ Css.color theme.Accent; Css.attributes Attributes.Bold ] runsTitle
            Node.setStyle [ Css.color theme.Muted; Css.attributes Attributes.Bold ] termStagesHeader
            Node.setStyle [ Css.height (Css.cells 1); Css.color theme.Muted; Css.backgroundColor theme.SurfaceBg ] runsClearBtn

            if runs.Length > 0 then
                Node.setText
                    ("RUNS ("
                     + runs.Length.ToString (CultureInfo.InvariantCulture)
                     + ")")
                    runsTitle
            else
                Node.setText "" runsTitle

            let highlightedRunOpt =
                if runs.Length = 0 then
                    None
                else
                    match selId with
                    | Some rid -> runs |> Array.tryFind (fun r -> r.RunId = rid)
                    | None -> Some runs[runs.Length - 1]

            let showTermStages =
                tab = TerminalTab
                && vh >= 18
                && (match highlightedRunOpt with
                    | Some hr -> hr.Stages.Length > 0
                    | None -> false)

            if showTermStages then
                let hr = highlightedRunOpt.Value
                let stgRows =
                    Array.init hr.Stages.Length (fun idx ->
                        let stg = hr.Stages[idx]
                        let indent = System.String (' ', stg.Depth * 2)
                        let rawLabel =
                            indent
                            + stageStatusGlyph tick stg
                            + " "
                            + stg.Name
                        let text = elideSingleLine 26 rawLabel
                        let btn =
                            Widgets.button
                                [ Css.height (Css.cells 1); Css.width (Css.flex 1); Css.color theme.CanvasFg; Css.backgroundColor theme.SurfaceBg ]
                                text
                                (fun () -> vm.OnSelectRunStageFromSidebar hr.RunId stg.Key)
                        btn)

                Node.setChildren stgRows termStagesList
                Node.setChildren [| runsHeaderRow; wideRunsList; termStagesBox |] runsPanel
            else
                Node.setChildren [||] termStagesList
                Node.setChildren [| runsHeaderRow; wideRunsList |] runsPanel

            let runsPanelHeight =
                if tab = TerminalTab then
                    Css.height (Css.flex 1)
                else
                    Css.height (Css.cells (min 10 (runs.Length + 3)))

            Node.setStyle
                [ Css.direction Column
                  Css.width (Css.flex 1)
                  runsPanelHeight
                  Css.border Rounded
                  Css.paddingXY 1 0
                  Css.color theme.CanvasFg
                  Css.backgroundColor theme.SurfaceBg ]
                runsPanel

            if bp <> Wide then
                Node.setStyle [ Css.visible false ] leftSidebar
                Node.setChildren [||] leftSidebar
            elif tab = TerminalTab then
                if runs.Length = 0 then
                    Node.setStyle [ Css.visible false ] leftSidebar
                    Node.setChildren [||] leftSidebar
                else
                    Node.setStyle
                        [ Css.direction Column
                          Css.width (Css.cells 30)
                          Css.height (Css.flex 1)
                          Css.visible true
                          Css.backgroundColor theme.CanvasBg ]
                        leftSidebar
                    Node.setChildren [| runsPanel |] leftSidebar
            else
                Node.setStyle
                    [ Css.direction Column
                      Css.width (Css.cells 30)
                      Css.height (Css.flex 1)
                      Css.gap 1
                      Css.visible true
                      Css.backgroundColor theme.CanvasBg ]
                    leftSidebar

                if runs.Length > 0 then
                    Node.setChildren [| commandsPanel; runsPanel |] leftSidebar
                else
                    Node.setChildren [| commandsPanel |] leftSidebar)

        // 4A. Tab 1: Configure Pane
        let cmdHeaderTitle = Dsl.label ""
        let cmdDescLabel = Dsl.label ""
        let previewBar = Dsl.label ""
        let fieldsScrollArea = Node.create [ Css.direction Column; Css.width (Css.flex 1); Css.height (Css.flex 1); Css.gap 1 ] [||]

        let runActionBtn = Widgets.button [ Css.height (Css.cells 1) ] " [ ▶ Run (Ctrl+R) ] " (fun () -> vm.OnRunCurrentCommand ())
        let explainActionBtn =
            Widgets.button [ Css.height (Css.cells 1) ] " [ Explain Plan (Ctrl+E) ] " (fun () -> vm.OnSelectTab ExplainTab)
        let resetActionBtn =
            Widgets.button [ Css.height (Css.cells 1) ] " [ Reset Defaults (Ctrl+D) ] " (fun () -> vm.OnResetCurrentCommand ())

        let configureActionsRow =
            Node.create [ Css.direction Row; Css.height (Css.cells 1); Css.gap 2 ] [| runActionBtn; explainActionBtn; resetActionBtn |]

        let configurePane =
            Node.create
                [ Css.direction Column
                  Css.width (Css.flex 1)
                  Css.height (Css.flex 1)
                  Css.border Rounded
                  Css.paddingXY 1 0
                  Css.gap 1 ]
                [| cmdHeaderTitle; cmdDescLabel; previewBar; fieldsScrollArea; configureActionsRow |]

        let fieldPopupsSig = createSignal ([||]: Node array)

        createEffect (fun () ->
            let cmdKeyOpt = vm.SelectedCommandKey.Value
            let _ = vm.PreviewRevision.Value
            let _ = vm.FormStructureRevision.Value
            let theme = vm.ActiveTheme.Value

            Node.setStyle
                [ Css.direction Column
                  Css.width (Css.flex 1)
                  Css.height (Css.flex 1)
                  Css.border Rounded
                  Css.paddingXY 1 0
                  Css.gap 1
                  Css.color theme.CanvasFg
                  Css.backgroundColor theme.SurfaceBg ]
                configurePane

            Node.setStyle
                (Css.height (Css.cells 1)
                 :: highlightDeclarations theme)
                runActionBtn
            Node.setStyle [ Css.height (Css.cells 1); Css.color theme.Accent; Css.backgroundColor theme.SurfaceAltBg ] explainActionBtn
            Node.setStyle [ Css.height (Css.cells 1); Css.color theme.Muted; Css.backgroundColor theme.SurfaceAltBg ] resetActionBtn

            match cmdKeyOpt with
            | None ->
                Node.setText "No runnable commands configured." cmdHeaderTitle
                Node.setStyle [ Css.color theme.Muted ] cmdHeaderTitle
                Node.setStyle [ Css.visible false ] cmdDescLabel
                Node.setText "" previewBar
            | Some cmdKey ->
                let synth = vm.FormStore.Synthesize vm.CliName cmdKey

                match vm.FormStore.TryGetCommand cmdKey with
                | None ->
                    Node.setText cmdKey cmdHeaderTitle
                    Node.setStyle [ Css.visible false ] cmdDescLabel
                | Some (_, schema) ->
                    let kindBadge =
                        match schema.Kind with
                        | CommandKind.Stages -> "[stages]"
                        | CommandKind.Action -> "[action]"
                        | CommandKind.Group -> "[group]"

                    let aliasText =
                        if schema.Aliases.IsEmpty then
                            ""
                        else
                            " (" + String.Join (", ", schema.Aliases) + ")"

                    Node.setText (schema.Name + aliasText + "  " + kindBadge) cmdHeaderTitle
                    Node.setStyle [ Css.color theme.Bright; Css.attributes Attributes.Bold ] cmdHeaderTitle

                    match schema.Description with
                    | Some d when not (String.IsNullOrWhiteSpace d) ->
                        Node.setText d cmdDescLabel
                        Node.setStyle [ Css.visible true; Css.color theme.Muted; Css.wrap true ] cmdDescLabel
                    | _ ->
                        Node.setText "" cmdDescLabel
                        Node.setStyle [ Css.visible false ] cmdDescLabel

                let modBadge =
                    if synth.ModifiedCount > 0 then
                        "  [modified: "
                        + synth.ModifiedCount.ToString (CultureInfo.InvariantCulture)
                        + "]"
                    else
                        ""

                Node.setText ("$ " + synth.DisplayPreview + modBadge) previewBar
                Node.setStyle
                    [ Css.height (Css.cells 1)
                      Css.width (Css.flex 1)
                      Css.color (
                          if synth.ValidationErrors.IsEmpty then
                              theme.Accent
                          else
                              theme.Danger
                      )
                      Css.backgroundColor theme.SurfaceAltBg ]
                    previewBar)

        createEffect (fun () ->
            let cmdKeyOpt = vm.SelectedCommandKey.Value
            let _ = vm.FormStructureRevision.Value
            let _ = vm.ActiveTheme.Value
            let bp = breakpointMemo.Value

            if bp = UltraSmall then
                Node.setChildren [||] fieldsScrollArea
                fieldPopupsSig.Value <- [||]
            else
                match cmdKeyOpt with
                | None ->
                    Node.setChildren [||] fieldsScrollArea
                    fieldPopupsSig.Value <- [||]
                | Some cmdKey ->
                    let fields = untrack (fun () -> vm.FormStore.GetFields cmdKey)

                    if fields.Length = 0 then
                        let emptyNote = Dsl.label "(No configurable options or positional arguments)"

                        createEffect (fun () ->
                            let theme = vm.ActiveTheme.Value
                            Node.setStyle [ Css.color theme.Muted ] emptyNote)

                        Node.setChildren [| emptyNote |] fieldsScrollArea
                        fieldPopupsSig.Value <- [||]
                    else
                        let rowNodes = ResizeArray<Node>(fields.Length)
                        let collectedPopups = ResizeArray<Node>()

                        for i = 0 to fields.Length - 1 do
                            let rowNode, pList = untrack (fun () -> buildFieldRow vm handles cmdKey bp fields[i])
                            rowNodes.Add (rowNode)

                            for p in pList do
                                collectedPopups.Add (p)

                        Node.setChildren (rowNodes.ToArray ()) fieldsScrollArea
                        fieldPopupsSig.Value <- collectedPopups.ToArray ())

        // 4B. Tab 2: Explain Pane
        let explainItemsSig = createSignal ([| "" |])
        let explainSelSig = createSignal 0
        let explainScrollSig = createSignal 0
        let explainViewportSig = createSignal { Width = 60; Height = 16 }

        let explainList =
            Widgets.virtualTextListWithCache
                [ Css.width (Css.flex 1); Css.height (Css.flex 1) ]
                65536
                explainViewportSig
                explainItemsSig
                explainSelSig
                explainScrollSig

        let explainPane =
            Node.create
                [ Css.direction Column; Css.width (Css.flex 1); Css.height (Css.flex 1); Css.border Rounded; Css.paddingXY 1 0 ]
                [| explainList |]

        createEffect (fun () ->
            let struct (w, h) = vm.Viewport.Value
            let bp = breakpointMemo.Value
            let sideW = if bp = Wide then 31 else 0
            let vw = max 10 (w - sideW - 4)
            let vh = max 4 (h - 6)
            explainViewportSig.Value <- { Width = vw; Height = vh })

        createEffect (fun () ->
            let tab = vm.ActiveTab.Value
            let cmdKeyOpt = vm.SelectedCommandKey.Value
            let _ = vm.PreviewRevision.Value
            let _ = vm.SettledRunRevision.Value
            let theme = vm.ActiveTheme.Value

            Node.setStyle
                [ Css.direction Column
                  Css.width (Css.flex 1)
                  Css.height (Css.flex 1)
                  Css.border Rounded
                  Css.paddingXY 1 0
                  Css.color theme.CanvasFg
                  Css.backgroundColor theme.SurfaceBg ]
                explainPane

            if tab = ExplainTab then
                let lines = untrack (fun () -> buildExplainLines vm cmdKeyOpt)
                explainItemsSig.Value <- if lines.Length = 0 then [| "" |] else lines)

        // 4C. Tab 3: Output Pane
        let outHeaderLabel = Dsl.label ""
        let outSpacer = Node.create [ Css.width (Css.flex 1); Css.height (Css.cells 1) ] [||]
        let allStagesBtn = Widgets.button [ Css.height (Css.cells 1) ] "[All stages]" (fun () -> vm.OnClearStageFilter ())
        let cancelRunBtn =
            Widgets.button [ Css.height (Css.cells 1) ] "[ ■ Cancel Run (Ctrl+C) ]" (fun () -> vm.OnCancelSelectedRun ())
        let backConfigBtn =
            Widgets.button [ Css.height (Css.cells 1) ] "[ ← Configure (Alt+1) ]" (fun () -> vm.OnSelectTab ConfigureTab)
        let outHeaderRow =
            Node.create
                [ Css.direction Row; Css.height (Css.cells 1); Css.width (Css.flex 1); Css.gap 1 ]
                [| outHeaderLabel; outSpacer; allStagesBtn; cancelRunBtn; backConfigBtn |]
        let stageRowsContainer = Node.create [ Css.direction Column; Css.width (Css.flex 1); Css.maxHeight 5 ] [||]

        let outputPane =
            Node.create
                [ Css.direction Column; Css.width (Css.flex 1); Css.height (Css.flex 1); Css.gap 1 ]
                [| outHeaderRow; stageRowsContainer; runOutputNode |]

        createEffect (fun () ->
            let runs = vm.Runs.Value
            let selId = vm.SelectedRunId.Value
            let stageFilter = vm.SelectedStageFilter.Value
            let tick = vm.SpinnerTick.Value
            let theme = vm.ActiveTheme.Value

            Node.setStyle [ Css.height (Css.cells 1); Css.color theme.Muted; Css.backgroundColor theme.SurfaceAltBg ] backConfigBtn
            Node.setStyle
                [ Css.direction Column; Css.width (Css.flex 1); Css.height (Css.flex 1); Css.gap 1; Css.backgroundColor theme.CanvasBg ]
                outputPane

            match stageFilter with
            | Some _ ->
                Node.setStyle
                    [ Css.visible true; Css.height (Css.cells 1); Css.color theme.Accent; Css.backgroundColor theme.SurfaceAltBg ]
                    allStagesBtn
            | None -> Node.setStyle [ Css.visible false ] allStagesBtn

            let activeRunOpt =
                match selId with
                | Some rid -> runs |> Array.tryFind (fun r -> r.RunId = rid)
                | None -> if runs.Length > 0 then Some runs[runs.Length - 1] else None

            match activeRunOpt with
            | None ->
                Node.setText "No runs yet — press Ctrl+R on 1 Configure to launch a command." outHeaderLabel
                Node.setStyle [ Css.color theme.Muted ] outHeaderLabel
                Node.setStyle [ Css.visible false ] cancelRunBtn
                Node.setStyle [ Css.visible false ] stageRowsContainer
                Node.setChildren [||] stageRowsContainer
            | Some run ->
                let hdr =
                    runStatusGlyph tick run
                    + " "
                    + originPrefix run.Origin
                    + run.CommandSummary
                    + "  ("
                    + formatSecondsCompact run.ElapsedSeconds
                    + ")"

                Node.setText hdr outHeaderLabel
                Node.setStyle [ Css.color theme.Bright; Css.attributes Attributes.Bold ] outHeaderLabel

                if run.IsRunning then
                    Node.setStyle
                        [ Css.visible true; Css.height (Css.cells 1); Css.color theme.Danger; Css.backgroundColor theme.SurfaceAltBg ]
                        cancelRunBtn
                else
                    Node.setStyle [ Css.visible false ] cancelRunBtn

                if run.Stages.Length = 0 then
                    Node.setStyle [ Css.visible false ] stageRowsContainer
                    Node.setChildren [||] stageRowsContainer
                else
                    Node.setStyle
                        [ Css.visible true; Css.direction Column; Css.width (Css.flex 1); Css.maxHeight 5; Css.backgroundColor theme.SurfaceBg ]
                        stageRowsContainer

                    let stgNodes =
                        Array.init run.Stages.Length (fun idx ->
                            let stg = run.Stages[idx]
                            let isFiltered = (stageFilter = Some stg.Key)
                            let indent = System.String (' ', stg.Depth * 2)
                            let dur =
                                if stg.IsRunning then
                                    ""
                                else
                                    "  " + formatMillisecondsCompact stg.ElapsedMs

                            let caption =
                                indent
                                + stageStatusGlyph tick stg
                                + " "
                                + stg.Name
                                + dur
                                + (if isFiltered then "  [filtered]" else "")

                            let rowDecls =
                                if isFiltered then
                                    Css.height (Css.cells 1)
                                    :: Css.width (Css.flex 1)
                                    :: highlightDeclarations theme
                                else
                                    [ Css.height (Css.cells 1)
                                      Css.width (Css.flex 1)
                                      Css.color theme.CanvasFg
                                      Css.backgroundColor theme.SurfaceBg ]

                            Widgets.button rowDecls caption (fun () -> vm.OnToggleStageFilter stg.Key))

                    Node.setChildren stgNodes stageRowsContainer)

        // 4D. Tab 4: Terminal Pane
        let shellExitLabel = Dsl.label ""
        let restartShellBtn =
            Widgets.button [ Css.height (Css.cells 1) ] " [ Restart Shell (Enter) ] " (fun () -> vm.OnRestartShell ())
        let shellRestartBar =
            Node.create [ Css.direction Row; Css.height (Css.cells 1); Css.width (Css.flex 1); Css.gap 2 ] [| shellExitLabel; restartShellBtn |]

        let terminalPane =
            Node.create [ Css.direction Column; Css.width (Css.flex 1); Css.height (Css.flex 1) ] [| termOutputNode |]

        createEffect (fun () ->
            let exitedOpt = vm.ShellExited.Value
            let theme = vm.ActiveTheme.Value

            Node.setStyle [ Css.direction Column; Css.width (Css.flex 1); Css.height (Css.flex 1); Css.backgroundColor theme.CanvasBg ] terminalPane

            match exitedOpt with
            | ValueNone -> Node.setChildren [| termOutputNode |] terminalPane
            | ValueSome code ->
                Node.setText
                    (" Interactive shell exited (code "
                     + code.ToString (CultureInfo.InvariantCulture)
                     + ").")
                    shellExitLabel
                Node.setStyle [ Css.color theme.Warning ] shellExitLabel
                Node.setStyle
                    (Css.height (Css.cells 1)
                     :: highlightDeclarations theme)
                    restartShellBtn
                Node.setStyle
                    [ Css.direction Row
                      Css.height (Css.cells 1)
                      Css.width (Css.flex 1)
                      Css.gap 2
                      Css.backgroundColor theme.SurfaceAltBg ]
                    shellRestartBar
                Node.setChildren [| shellRestartBar; termOutputNode |] terminalPane)

        // Right Main Pane switcher
        let rightMainPane = Node.create [ Css.direction Column; Css.width (Css.flex 1); Css.height (Css.flex 1) ] [||]

        createEffect (fun () ->
            let tab = vm.ActiveTab.Value
            let activeChild =
                match tab with
                | ConfigureTab -> configurePane
                | ExplainTab -> explainPane
                | OutputTab -> outputPane
                | TerminalTab -> terminalPane

            Node.setChildren [| activeChild |] rightMainPane)

        let mainRow =
            Node.create [ Css.direction Row; Css.width (Css.flex 1); Css.height (Css.flex 1); Css.gap 1 ] [| leftSidebar; rightMainPane |]

        // 5. Telemetry Status Bar (Wide 2-row vs Compact 1-row with [▴ Sys])
        let statusRow1Text = Dsl.label ""
        let statusRow2Text = Dsl.label ""
        let compactStatusText = Dsl.label ""
        let compactStatusSpacer = Node.create [ Css.width (Css.flex 1); Css.height (Css.cells 1) ] [||]
        let sysPillBtn = Widgets.button [ Css.height (Css.cells 1) ] "[▴ Sys]" (fun () -> vm.OnToggleSysPopup ())
        let compactStatusRow =
            Node.create
                [ Css.direction Row; Css.height (Css.cells 1); Css.width (Css.flex 1); Css.gap 1 ]
                [| compactStatusText; compactStatusSpacer; sysPillBtn |]
        let statusBar = Node.create [ Css.direction Column; Css.width (Css.flex 1) ] [||]

        createEffect (fun () ->
            let bp = breakpointMemo.Value
            let struct (w, _) = vm.Viewport.Value
            let runs = vm.Runs.Value
            let tick = vm.SpinnerTick.Value
            let tel = vm.Telemetry.Value
            let notice = vm.StatusNotice.Value
            let theme = vm.ActiveTheme.Value

            let mutable activeCount = 0

            for i = 0 to runs.Length - 1 do
                if runs[i].IsRunning then
                    activeCount <- activeCount + 1

            let busyText =
                if activeCount > 0 then
                    spinnerGlyph tick
                    + " BUSY ("
                    + activeCount.ToString (CultureInfo.InvariantCulture)
                    + ")"
                else
                    "● IDLE"

            let cpuText =
                match tel.CpuPercent with
                | ValueSome pct ->
                    "CPU "
                    + pct.ToString ("0.0", CultureInfo.InvariantCulture)
                    + "%"
                | ValueNone -> "CPU --"

            let memText = "MEM " + tel.MemoryLabel

            if bp = Wide then
                let wdBudget = max 16 (w - 64)
                let wdElided = SystemTelemetrySampler.ElidePath wdBudget tel.WorkDir
                let row1 =
                    " "
                    + busyText
                    + " │ "
                    + cpuText
                    + " │ "
                    + memText
                    + " │ "
                    + wdElided
                    + " │ "
                    + tel.OsRid
                    + " · "
                    + tel.VersionLabel

                let hints =
                    if String.IsNullOrEmpty notice then
                        " Alt+1..4 Tabs  Ctrl+R Run  Ctrl+E Explain  Ctrl+T Theme  Ctrl+Q Quit  (Ctrl+Tab leaves 4 Terminal; Esc never quits)"
                    else
                        " " + notice

                Node.setText (elideSingleLine w row1) statusRow1Text
                Node.setText (elideSingleLine w hints) statusRow2Text
                Node.setStyle
                    [ Css.height (Css.cells 1); Css.width (Css.flex 1); Css.color theme.CanvasFg; Css.backgroundColor theme.SurfaceAltBg ]
                    statusRow1Text
                Node.setStyle
                    [ Css.height (Css.cells 1); Css.width (Css.flex 1); Css.color theme.Muted; Css.backgroundColor theme.CanvasBg ]
                    statusRow2Text
                Node.setStyle [ Css.direction Column; Css.height (Css.cells 2); Css.width (Css.flex 1) ] statusBar
                Node.setChildren [| statusRow1Text; statusRow2Text |] statusBar
            elif bp = Compact then
                let wdBudget = max 8 (w - 46)
                let wdElided = SystemTelemetrySampler.ElidePath wdBudget tel.WorkDir
                let compactLine =
                    " "
                    + busyText
                    + " │ "
                    + cpuText
                    + " · "
                    + memText
                    + " │ "
                    + wdElided
                Node.setText (elideSingleLine (max 10 (w - 9)) compactLine) compactStatusText
                Node.setStyle [ Css.height (Css.cells 1); Css.color theme.CanvasFg; Css.backgroundColor theme.SurfaceAltBg ] compactStatusText
                Node.setStyle [ Css.width (Css.flex 1); Css.height (Css.cells 1); Css.backgroundColor theme.SurfaceAltBg ] compactStatusSpacer
                Node.setStyle [ Css.height (Css.cells 1); Css.color theme.Accent; Css.backgroundColor theme.SurfaceAltBg ] sysPillBtn
                Node.setStyle
                    [ Css.direction Row; Css.height (Css.cells 1); Css.width (Css.flex 1); Css.backgroundColor theme.SurfaceAltBg ]
                    compactStatusRow
                Node.setStyle [ Css.direction Column; Css.height (Css.cells 1); Css.width (Css.flex 1) ] statusBar
                Node.setChildren [| compactStatusRow |] statusBar
            else
                Node.setChildren [||] statusBar)

        // 6. Ultra-Small Centered Notice (< 50 x 12)
        let ultraLine1 = Dsl.label ""
        let ultraLine2 = Dsl.label ""
        let ultraLine3 = Dsl.label "Ctrl+Q: Quit"

        let ultraSmallView =
            Node.create
                [ Css.direction Column; Css.width (Css.flex 1); Css.height (Css.flex 1); Css.justify Center; Css.align Center ]
                [| ultraLine1; ultraLine2; ultraLine3 |]

        createEffect (fun () ->
            let struct (w, h) = vm.Viewport.Value
            let runs = vm.Runs.Value
            let theme = vm.ActiveTheme.Value

            let mutable activeCnt = 0

            for i = 0 to runs.Length - 1 do
                if runs[i].IsRunning then
                    activeCnt <- activeCnt + 1

            Node.setText
                (vm.CliName
                 + " ("
                 + w.ToString (CultureInfo.InvariantCulture)
                 + "x"
                 + h.ToString (CultureInfo.InvariantCulture)
                 + ")")
                ultraLine1
            Node.setText
                ("Runs: "
                 + activeCnt.ToString (CultureInfo.InvariantCulture)
                 + " active")
                ultraLine2
            Node.setStyle [ Css.color theme.Bright; Css.attributes Attributes.Bold ] ultraLine1
            Node.setStyle [ Css.color theme.Accent ] ultraLine2
            Node.setStyle [ Css.color theme.Muted ] ultraLine3
            Node.setStyle
                [ Css.direction Column
                  Css.width (Css.flex 1)
                  Css.height (Css.flex 1)
                  Css.justify Center
                  Css.align Center
                  Css.backgroundColor theme.CanvasBg
                  Css.color theme.CanvasFg ]
                ultraSmallView)

        // Assemble primary workspace body
        let workspaceBody = Node.create [ Css.direction Column; Css.width (Css.flex 1); Css.height (Css.flex 1) ] [||]

        createEffect (fun () ->
            let bp = breakpointMemo.Value
            let theme = vm.ActiveTheme.Value

            Node.setStyle
                [ Css.direction Column
                  Css.width (Css.flex 1)
                  Css.height (Css.flex 1)
                  Css.backgroundColor theme.CanvasBg
                  Css.color theme.CanvasFg ]
                workspaceBody

            Node.setStyle
                [ Css.direction Row; Css.width (Css.flex 1); Css.height (Css.flex 1); Css.gap 1; Css.backgroundColor theme.CanvasBg ]
                mainRow

            match bp with
            | UltraSmall -> Node.setChildren [| ultraSmallView |] workspaceBody
            | Compact -> Node.setChildren [| topBar; compactDrawersContainer; mainRow; statusBar |] workspaceBody
            | Wide -> Node.setChildren [| topBar; mainRow; statusBar |] workspaceBody)

        // 7. Popups & Modals
        // 7A. Theme Switcher Popup
        let themePopupTitle = Dsl.label "Select Theme (Enter / Esc)"
        let themeRows =
            Array.init vm.Themes.Length (fun idx ->
                let candidate = vm.Themes[idx]
                Widgets.button [ Css.height (Css.cells 1); Css.width (Css.flex 1) ] "" (fun () -> vm.OnSelectTheme candidate))

        let themePopup =
            Node.create
                [ Css.direction Column; Css.border Rounded; Css.paddingXY 1 0; Css.minWidth 28; Css.visible false ]
                (Array.append [| themePopupTitle |] themeRows)
            |> Popup.atNode themeBtn
            |> Popup.onOutsidePress (fun () -> vm.ThemePopupOpen.Value <- false)

        createEffect (fun () ->
            let opened = vm.ThemePopupOpen.Value
            let cursor = vm.ThemePopupCursor.Value
            let curTheme = vm.ActiveTheme.Value

            if not opened then
                Node.setStyle [ Css.visible false ] themePopup
            else
                Node.setStyle [ Css.color curTheme.Accent; Css.attributes Attributes.Bold ] themePopupTitle

                for idx = 0 to vm.Themes.Length - 1 do
                    let item = vm.Themes[idx]
                    let activeMark =
                        if String.Equals (item.Id, curTheme.Id, StringComparison.OrdinalIgnoreCase) then
                            "● "
                        else
                            "  "
                    Node.setText (activeMark + item.Name) themeRows[idx]

                    if idx = cursor then
                        Node.setStyle
                            (Css.height (Css.cells 1)
                             :: Css.width (Css.flex 1)
                             :: highlightDeclarations curTheme)
                            themeRows[idx]
                    else
                        Node.setStyle
                            [ Css.height (Css.cells 1); Css.width (Css.flex 1); Css.color curTheme.CanvasFg; Css.backgroundColor curTheme.PopupBg ]
                            themeRows[idx]

                Node.setStyle
                    [ Css.direction Column
                      Css.border Rounded
                      Css.paddingXY 1 0
                      Css.minWidth 28
                      Css.visible true
                      Css.color curTheme.CanvasFg
                      Css.backgroundColor curTheme.PopupBg ]
                    themePopup)

        // 7B. Compact [▴ Sys] Details Popup
        let sysTitle = Dsl.label "System & Session Details"
        let sysWdLine = Dsl.label ""
        let sysOsLine = Dsl.label ""
        let sysThemeLine = Dsl.label ""
        let sysSockLine = Dsl.label ""
        let sysKeysLine = Dsl.label "Keys: Alt+1..4 Tabs | Ctrl+R Run | Ctrl+T Theme | Ctrl+Q Quit"

        let sysPopup =
            Node.create
                [ Css.direction Column; Css.border Rounded; Css.paddingXY 1 0; Css.minWidth 44; Css.visible false ]
                [| sysTitle; sysWdLine; sysOsLine; sysThemeLine; sysSockLine; sysKeysLine |]
            |> Popup.atNode sysPillBtn
            |> Popup.onOutsidePress (fun () -> vm.SysPopupOpen.Value <- false)

        createEffect (fun () ->
            let opened = vm.SysPopupOpen.Value
            let tel = vm.Telemetry.Value
            let theme = vm.ActiveTheme.Value

            if not opened then
                Node.setStyle [ Css.visible false ] sysPopup
            else
                Node.setText ("WorkDir: " + tel.WorkDir) sysWdLine
                Node.setText
                    ("OS/RID:  "
                     + tel.OsRid
                     + "  Version: "
                     + tel.VersionLabel)
                    sysOsLine
                Node.setText ("Theme:   " + theme.Name + " (" + theme.Id + ")") sysThemeLine
                Node.setText ("Socket:  " + vm.SocketPathDisplay) sysSockLine

                Node.setStyle [ Css.color theme.Accent; Css.attributes Attributes.Bold ] sysTitle
                Node.setStyle [ Css.color theme.CanvasFg ] sysWdLine
                Node.setStyle [ Css.color theme.CanvasFg ] sysOsLine
                Node.setStyle [ Css.color theme.CanvasFg ] sysThemeLine
                Node.setStyle [ Css.color theme.Muted ] sysSockLine
                Node.setStyle [ Css.color theme.Muted ] sysKeysLine
                Node.setStyle
                    [ Css.direction Column
                      Css.border Rounded
                      Css.paddingXY 1 0
                      Css.minWidth 44
                      Css.visible true
                      Css.color theme.CanvasFg
                      Css.backgroundColor theme.PopupBg ]
                    sysPopup)

        // 7C. Confirm Quit Modal (when ActiveRunCount > 0)
        let quitTitle = Dsl.label ""
        let quitBody = Dsl.label "Cancel active runs and exit TUI?"
        let confirmQuitBtn =
            Widgets.button [ Css.height (Css.cells 1) ] " [Enter / Ctrl+Q: Cancel Runs & Quit] " (fun () -> vm.OnConfirmQuit ())
        let stayBtn = Widgets.button [ Css.height (Css.cells 1) ] " [Esc: Stay] " (fun () -> vm.OnCancelQuit ())
        let quitBtnsRow = Node.create [ Css.direction Row; Css.height (Css.cells 1); Css.gap 2 ] [| confirmQuitBtn; stayBtn |]

        let confirmQuitCard =
            Node.create [ Css.direction Column; Css.border Double; Css.paddingXY 2 1; Css.gap 1 ] [| quitTitle; quitBody; quitBtnsRow |]

        let confirmQuitOverlay =
            Node.create
                [ Css.direction Column
                  Css.width (Css.flex 1)
                  Css.height (Css.flex 1)
                  Css.justify Center
                  Css.align Center
                  Css.visible false ]
                [| confirmQuitCard |]

        createEffect (fun () ->
            let shown = vm.ConfirmQuitOpen.Value
            let runs = vm.Runs.Value
            let theme = vm.ActiveTheme.Value

            if not shown then
                Node.setStyle [ Css.visible false ] confirmQuitOverlay
            else
                let mutable activeCnt = 0

                for i = 0 to runs.Length - 1 do
                    if runs[i].IsRunning then
                        activeCnt <- activeCnt + 1

                Node.setText
                    ("Active Runs in Progress ("
                     + activeCnt.ToString (CultureInfo.InvariantCulture)
                     + ")")
                    quitTitle
                Node.setStyle [ Css.color theme.Warning; Css.attributes Attributes.Bold ] quitTitle
                Node.setStyle [ Css.color theme.CanvasFg ] quitBody
                Node.setStyle
                    [ Css.height (Css.cells 1)
                      Css.color theme.Danger
                      Css.attributes Attributes.Bold
                      Css.backgroundColor theme.SurfaceAltBg ]
                    confirmQuitBtn
                Node.setStyle
                    (Css.height (Css.cells 1)
                     :: highlightDeclarations theme)
                    stayBtn
                Node.setStyle
                    [ Css.direction Column
                      Css.border Double
                      Css.paddingXY 2 1
                      Css.gap 1
                      Css.color theme.CanvasFg
                      Css.backgroundColor theme.PopupBg ]
                    confirmQuitCard
                Node.setStyle
                    [ Css.direction Column
                      Css.width (Css.flex 1)
                      Css.height (Css.flex 1)
                      Css.justify Center
                      Css.align Center
                      Css.visible true ]
                    confirmQuitOverlay)

        // Root PopupHost
        let rootHost = Popup.host workspaceBody [| themePopup; sysPopup; confirmQuitOverlay |]
        handles.RootNode <- Some rootHost

        createEffect (fun () ->
            let dynPopups = fieldPopupsSig.Value
            let theme = vm.ActiveTheme.Value
            let allChildren = Array.zeroCreate<Node>(1 + dynPopups.Length + 3)
            allChildren[0] <- workspaceBody

            for i = 0 to dynPopups.Length - 1 do
                allChildren[1 + i] <- dynPopups[i]

            allChildren[1 + dynPopups.Length] <- themePopup
            allChildren[2 + dynPopups.Length] <- sysPopup
            allChildren[3 + dynPopups.Length] <- confirmQuitOverlay
            Node.setChildren allChildren rootHost
            Node.setStyle
                [ Css.direction Overlay
                  Css.width (Css.flex 1)
                  Css.height (Css.flex 1)
                  Css.backgroundColor theme.CanvasBg
                  Css.color theme.CanvasFg ]
                rootHost)

        rootHost, handles
