namespace Ranvier.Build.Tui

open System
open System.Collections.Generic
open System.Globalization
open System.Text
open Ranvier.Build
open Ranvier.Build.Wire
open Ranvier.Terminal.View

/// Typed UI control model backing one editable CLI option or positional argument in <see cref="T:Ranvier.Build.Tui.CommandFormStore"/>.
type FieldControlModel =
    /// Boolean checkbox state paired with its schema default.
    | BoolToggle of current: bool * defaultVal: bool
    /// Single-selection choice state with optional <c>(unset)</c> support when neither required nor defaulted.
    | SingleChoice of choices: string array * unsetAllowed: bool * selected: string option * defaultVal: string option
    /// Multi-selection choice set paired with its default selection set.
    | MultiChoice of choices: string array * selected: Set<string> * defaultVal: Set<string>
    /// Single-token text or numeric editor state with live validation feedback.
    | ScalarInput of kind: InputValueKind * text: string * isSet: bool * defaultVal: string option * validationError: string option
    /// Multi-token list editor preserving discrete argument boundaries without shell splitting.
    | TokenList of items: string list * defaultItems: string list
    /// Masked secret editor tracking environment/configured default availability without exposing secret text.
    | SecretInput of hasEnvDefault: bool * overrideValue: string option

/// Schema metadata and current <see cref="T:Ranvier.Build.Tui.FieldControlModel"/> for one form entry on a command.
type FormField =
    {
        /// Stable per-command field identifier passed to <see cref="M:Ranvier.Build.Tui.CommandFormStore.UpdateField"/> and <see cref="M:Ranvier.Build.Tui.CommandFormStore.ClearField"/>.
        Key: string
        /// Primary option flag (for example <c>"--configuration"</c>) or positional argument name.
        FlagOrName: string
        /// Additional option aliases excluding <c>FlagOrName</c>.
        Aliases: string list
        /// <c>true</c> when backed by a positional <see cref="T:Ranvier.Build.Wire.ArgumentSchema"/>; <c>false</c> for an <see cref="T:Ranvier.Build.Wire.OptionSchema"/>.
        IsPositional: bool
        /// <c>true</c> when an explicit value is required on invocation.
        Required: bool
        /// <c>true</c> when values are masked as <c>***</c> in command previews and redacted in logs.
        Sensitive: bool
        /// Short human-readable type badge (for example <c>"flag"</c>, <c>"int"</c>, <c>"choice"</c>, or <c>"secret"</c>).
        TypeBadge: string
        /// Optional help description from the CLI schema.
        Description: string option
        /// Current typed control state for this field.
        Control: FieldControlModel
    }

/// Result of synthesizing an executable argv vector and secret-redacted display preview from a command's form state.
type SynthesizedCommand =
    {
        /// Subcommand path tokens leading to the target command (empty when targeting a standalone root command).
        CommandPath: string list
        /// Discrete argv tokens ready for <c>CliApp.Invoke</c> or <c>CliApp.Explain</c>.
        ExecutionArgs: string[]
        /// Human-readable command-line preview with whitespace tokens quoted and sensitive overrides masked as <c>***</c>.
        DisplayPreview: string
        /// Count of form fields currently differing from their schema defaults.
        ModifiedCount: int
        /// Validation errors keyed by <c>FlagOrName</c> blocking invalid command dispatch.
        ValidationErrors: (string * string) list
    }

module private FormHelpers =
    let private tuiManagedOptionNames =
        HashSet<string>([| "--schema"; "--explain"; "--json"; "--help"; "-h"; "-?"; "/?"; "/h"; "--version" |], StringComparer.Ordinal)

    let isTuiManagedBuiltInOption (opt: OptionSchema) : bool =
        tuiManagedOptionNames.Contains (opt.Name)

    let parseBoolDefault (defOpt: string option) : bool =
        match defOpt with
        | Some raw when String.Equals (raw.Trim (), "true", StringComparison.OrdinalIgnoreCase) -> true
        | _ -> false

    let splitCommaListDefault (defOpt: string option) : string list =
        match defOpt with
        | None -> []
        | Some raw when String.IsNullOrEmpty raw -> []
        | Some raw ->
            let parts = raw.Split ([| ", " |], StringSplitOptions.None)
            let acc = ResizeArray<string>(parts.Length)

            for i = 0 to parts.Length - 1 do
                if not (String.IsNullOrEmpty parts[i]) then
                    acc.Add (parts[i])

            List.ofSeq acc

    let rec formatTypeBadge (isSensitive: bool) (isMultiple: bool) (kind: InputValueKind) : string =
        if isSensitive then
            "secret"
        else
            match kind with
            | InputValueKind.Boolean -> if isMultiple then "bool[]" else "flag"
            | InputValueKind.String -> if isMultiple then "string[]" else "string"
            | InputValueKind.Integer -> if isMultiple then "int[]" else "int"
            | InputValueKind.Number -> if isMultiple then "float[]" else "float"
            | InputValueKind.File -> if isMultiple then "file[]" else "file"
            | InputValueKind.Directory -> if isMultiple then "dir[]" else "dir"
            | InputValueKind.Choice _ -> if isMultiple then "choice[]" else "choice"
            | InputValueKind.ValueList (InputValueKind.Choice _) -> "choice[]"
            | InputValueKind.ValueList inner -> formatTypeBadge false true inner
            | InputValueKind.Custom label -> if isMultiple then label + "[]" else label

    let validateScalarText (flagOrName: string) (kind: InputValueKind) (text: string) : string option =
        match kind with
        | InputValueKind.Integer ->
            let mutable parsed = 0L

            if Int64.TryParse (text, NumberStyles.Integer, CultureInfo.InvariantCulture, &parsed) then
                None
            else
                Some (
                    "Expected an integer value for '"
                    + flagOrName
                    + "'."
                )
        | InputValueKind.Number ->
            let mutable parsed = 0.0

            if
                Double.TryParse (text, NumberStyles.Float, CultureInfo.InvariantCulture, &parsed)
                && Double.IsFinite parsed
            then
                None
            else
                Some (
                    "Expected a numeric value for '"
                    + flagOrName
                    + "'."
                )
        | InputValueKind.File
        | InputValueKind.Directory ->
            if String.IsNullOrWhiteSpace text then
                Some ("Path for '" + flagOrName + "' must not be empty.")
            elif text.IndexOf ('\000') >= 0 then
                Some (
                    "Path for '"
                    + flagOrName
                    + "' contains invalid characters."
                )
            else
                None
        | InputValueKind.Boolean ->
            let trimmed = text.Trim ()

            if
                String.Equals (trimmed, "true", StringComparison.OrdinalIgnoreCase)
                || String.Equals (trimmed, "false", StringComparison.OrdinalIgnoreCase)
            then
                None
            else
                Some (
                    "Expected 'true' or 'false' for '"
                    + flagOrName
                    + "'."
                )
        | InputValueKind.String
        | InputValueKind.Choice _
        | InputValueKind.ValueList _
        | InputValueKind.Custom _ -> None

    let normalizeScalarControl
        (isRequired: bool)
        (flagOrName: string)
        (kind: InputValueKind)
        (text: string)
        (isSet: bool)
        (defaultVal: string option)
        : FieldControlModel =
        let safeText = if isNull text then "" else text

        match defaultVal with
        | Some dv when not isRequired && not isSet ->
            let errOpt = validateScalarText flagOrName kind dv
            ScalarInput (kind, dv, true, Some dv, errOpt)
        | _ ->
            let effectiveIsSet =
                if
                    not isRequired
                    && defaultVal.IsNone
                    && String.IsNullOrEmpty safeText
                    && (match kind with
                        | InputValueKind.Integer
                        | InputValueKind.Number
                        | InputValueKind.File
                        | InputValueKind.Directory -> true
                        | _ -> false)
                then
                    false
                else
                    isSet

            let normalizedText =
                if
                    not effectiveIsSet
                    && not isRequired
                    && defaultVal.IsNone
                then
                    ""
                else
                    safeText

            let errOpt =
                if not effectiveIsSet then
                    None
                else
                    validateScalarText flagOrName kind normalizedText

            ScalarInput (kind, normalizedText, effectiveIsSet, defaultVal, errOpt)

    let normalizeControl (field: FormField) (candidate: FieldControlModel) : FieldControlModel =
        match candidate with
        | ScalarInput (kind, text, isSet, defaultVal, _) -> normalizeScalarControl field.Required field.FlagOrName kind text isSet defaultVal
        | SecretInput (_, overrideOpt) ->
            let schemaHasEnv =
                match field.Control with
                | SecretInput (hasEnv, _) -> hasEnv
                | _ -> false

            let normalizedOverride =
                match overrideOpt with
                | Some v when not (String.IsNullOrEmpty v) -> Some v
                | _ -> None

            SecretInput (schemaHasEnv, normalizedOverride)
        | BoolToggle (cur, _) ->
            let defVal =
                match field.Control with
                | BoolToggle (_, dv) -> dv
                | _ -> false

            BoolToggle (cur, defVal)
        | SingleChoice (_, _, selected, _) ->
            match field.Control with
            | SingleChoice (choices, unsetAllowed, _, defVal) ->
                let normalizedSelected =
                    match selected with
                    | None when unsetAllowed -> None
                    | None -> defVal
                    | Some s -> Some s

                SingleChoice (choices, unsetAllowed, normalizedSelected, defVal)
            | _ -> candidate
        | MultiChoice (_, selected, _) ->
            match field.Control with
            | MultiChoice (choices, _, defSet) -> MultiChoice (choices, selected, defSet)
            | _ -> candidate
        | TokenList (items, _) ->
            let cleanItems = [ for item in items -> if isNull item then "" else item ]

            match field.Control with
            | TokenList (_, defItems) -> TokenList (cleanItems, defItems)
            | _ -> TokenList (cleanItems, [])

    let createInitialControl
        (flagOrName: string)
        (kind: InputValueKind)
        (schemaChoices: string list)
        (isRequired: bool)
        (isMultiple: bool)
        (isSensitive: bool)
        (defaultValue: string option)
        : FieldControlModel =
        if isSensitive then
            let hasEnvDefault =
                match defaultValue with
                | Some d when not (String.IsNullOrWhiteSpace d) -> true
                | _ -> false

            SecretInput (hasEnvDefault, None)
        else
            match kind with
            | InputValueKind.Boolean when not isMultiple ->
                let defBool = parseBoolDefault defaultValue
                BoolToggle (defBool, defBool)

            | InputValueKind.ValueList (InputValueKind.Choice kindChoices) ->
                let choices =
                    if kindChoices.Length > 0 then
                        Array.copy kindChoices
                    else
                        List.toArray schemaChoices

                let defSet = splitCommaListDefault defaultValue |> Set.ofList
                MultiChoice (choices, defSet, defSet)

            | InputValueKind.Choice kindChoices when isMultiple ->
                let choices =
                    if kindChoices.Length > 0 then
                        Array.copy kindChoices
                    else
                        List.toArray schemaChoices

                let defSet = splitCommaListDefault defaultValue |> Set.ofList
                MultiChoice (choices, defSet, defSet)

            | InputValueKind.Choice kindChoices ->
                let choices =
                    if kindChoices.Length > 0 then
                        Array.copy kindChoices
                    else
                        List.toArray schemaChoices

                let defOpt =
                    match defaultValue with
                    | Some d when not (String.IsNullOrEmpty d) -> Some d
                    | _ -> None

                let unsetAllowed = not isRequired && defOpt.IsNone
                SingleChoice (choices, unsetAllowed, defOpt, defOpt)

            | InputValueKind.ValueList _ ->
                let defItems = splitCommaListDefault defaultValue
                TokenList (defItems, defItems)

            | _ when isMultiple ->
                let defItems = splitCommaListDefault defaultValue
                TokenList (defItems, defItems)

            | scalarKind ->
                match defaultValue with
                | Some dv -> normalizeScalarControl isRequired flagOrName scalarKind dv true (Some dv)
                | None -> normalizeScalarControl isRequired flagOrName scalarKind "" false None

    let clearControl (field: FormField) : FieldControlModel =
        match field.Control with
        | ScalarInput (kind, _, _, defaultVal, _) ->
            if field.Required then
                field.Control
            else
                match defaultVal with
                | Some dv -> normalizeScalarControl false field.FlagOrName kind dv true (Some dv)
                | None -> ScalarInput (kind, "", false, None, None)
        | SingleChoice (choices, unsetAllowed, _, defaultVal) ->
            if unsetAllowed then
                SingleChoice (choices, true, None, defaultVal)
            elif not field.Required then
                SingleChoice (choices, false, defaultVal, defaultVal)
            else
                field.Control
        | SecretInput (hasEnvDefault, _) ->
            if not field.Required || hasEnvDefault then
                SecretInput (hasEnvDefault, None)
            else
                field.Control
        | MultiChoice (choices, _, defaultVal) ->
            if field.Required then
                field.Control
            else
                MultiChoice (choices, Set.empty, defaultVal)
        | TokenList (_, defaultItems) ->
            if field.Required then
                field.Control
            else
                TokenList ([], defaultItems)
        | BoolToggle (_, defaultVal) ->
            if field.Required then
                field.Control
            else
                BoolToggle (defaultVal, defaultVal)

    let isFieldModified (control: FieldControlModel) : bool =
        match control with
        | BoolToggle (current, defaultVal) -> current <> defaultVal
        | SingleChoice (_, _, selected, defaultVal) -> selected <> defaultVal
        | MultiChoice (_, selected, defaultVal) -> selected <> defaultVal
        | ScalarInput (_, text, isSet, defaultVal, _) ->
            match defaultVal with
            | None -> isSet
            | Some dv ->
                not isSet
                || not (String.Equals (text, dv, StringComparison.Ordinal))
        | TokenList (items, defaultItems) -> items <> defaultItems
        | SecretInput (_, overrideValue) -> overrideValue.IsSome

    let collectFieldValidationErrors (tokenElemKindOpt: InputValueKind voption) (field: FormField) : (string * string) list =
        match field.Control with
        | BoolToggle _ -> []
        | SingleChoice (choices, _, selected, _) ->
            match selected with
            | None when field.Required ->
                [ (field.FlagOrName,
                   "Required choice missing for '"
                   + field.FlagOrName
                   + "'.") ]
            | Some v when
                choices.Length > 0
                && not (Array.exists (fun c -> String.Equals (c, v, StringComparison.OrdinalIgnoreCase)) choices)
                ->
                [ (field.FlagOrName,
                   "Invalid choice '"
                   + v
                   + "' for '"
                   + field.FlagOrName
                   + "'.") ]
            | _ -> []
        | MultiChoice (choices, selected, _) ->
            if field.Required && Set.isEmpty selected then
                [ (field.FlagOrName,
                   "At least one choice is required for '"
                   + field.FlagOrName
                   + "'.") ]
            else
                let invalid =
                    [ for v in selected do
                          if
                              choices.Length > 0
                              && not (Array.exists (fun c -> String.Equals (c, v, StringComparison.OrdinalIgnoreCase)) choices)
                          then
                              (field.FlagOrName,
                               "Invalid choice '"
                               + v
                               + "' for '"
                               + field.FlagOrName
                               + "'.") ]

                invalid
        | ScalarInput (_, _, isSet, _, validationError) ->
            match validationError with
            | Some err -> [ (field.FlagOrName, err) ]
            | None ->
                if field.Required && not isSet then
                    [ (field.FlagOrName,
                       "Required value missing for '"
                       + field.FlagOrName
                       + "'.") ]
                else
                    []
        | TokenList (items, _) ->
            if field.Required && items.IsEmpty then
                [ (field.FlagOrName,
                   "At least one value is required for '"
                   + field.FlagOrName
                   + "'.") ]
            else
                match tokenElemKindOpt with
                | ValueNone -> []
                | ValueSome elemKind ->
                    [ for item in items do
                          match validateScalarText field.FlagOrName elemKind item with
                          | Some err -> (field.FlagOrName, err)
                          | None -> () ]
        | SecretInput (hasEnvDefault, overrideValue) ->
            if
                field.Required
                && not hasEnvDefault
                && overrideValue.IsNone
            then
                [ (field.FlagOrName,
                   "Required secret missing for '"
                   + field.FlagOrName
                   + "'.") ]
            else
                []

    let orderMultiChoices (choices: string array) (selected: Set<string>) : string list =
        if Set.isEmpty selected then
            []
        else
            let acc = ResizeArray<string>(selected.Count)
            let visited = HashSet<string>(StringComparer.Ordinal)

            for i = 0 to choices.Length - 1 do
                let c = choices[i]

                if selected.Contains c && visited.Add c then
                    acc.Add (c)

            for extra in selected do
                if visited.Add extra then
                    acc.Add (extra)

            List.ofSeq acc

    let quotePreviewToken (isSecretMask: bool) (tok: string) : string =
        if isSecretMask then
            "***"
        elif String.IsNullOrEmpty tok then
            "\"\""
        else
            let mutable needsQuotes = false

            for i = 0 to tok.Length - 1 do
                let ch = tok[i]

                if Char.IsWhiteSpace ch || ch = '"' || ch = '\'' then
                    needsQuotes <- true

            if not needsQuotes then
                tok
            else
                let sb = StringBuilder (tok.Length + 4)
                sb.Append ('"') |> ignore

                for i = 0 to tok.Length - 1 do
                    let ch = tok[i]

                    if ch = '"' then
                        sb.Append ("\\\"") |> ignore
                    else
                        sb.Append (ch) |> ignore

                sb.Append ('"') |> ignore
                sb.ToString ()

    let quoteInlineFlagAssignment (flagName: string) (rhs: string) : string =
        let quotedRhs = quotePreviewToken false rhs
        flagName + "=" + quotedRhs

    let buildInitialFields (inheritedRecursive: OptionSchema list) (cmd: CommandSchema) : FormField array =
        let usedKeys = HashSet<string>(StringComparer.Ordinal)
        let fields = ResizeArray<FormField>()

        for arg in cmd.Arguments do
            if not arg.Hidden then
                let key =
                    if usedKeys.Add arg.Name then
                        arg.Name
                    else
                        let fallback = "arg:" + arg.Name
                        usedKeys.Add fallback |> ignore
                        fallback

                let ctrl = createInitialControl arg.Name arg.ValueKind arg.Choices arg.Required arg.Multiple arg.Sensitive arg.DefaultValue

                fields.Add (
                    { Key = key
                      FlagOrName = arg.Name
                      Aliases = []
                      IsPositional = true
                      Required = arg.Required
                      Sensitive = arg.Sensitive
                      TypeBadge = formatTypeBadge arg.Sensitive arg.Multiple arg.ValueKind
                      Description = arg.Description
                      Control = ctrl }
                )

        // Merge ancestor Recursive = true options not already present on cmd.Options
        let seenOptionNames = HashSet<string>(StringComparer.Ordinal)

        for opt in cmd.Options do
            seenOptionNames.Add opt.Name |> ignore

        let allOptions = ResizeArray<OptionSchema>(inheritedRecursive.Length + cmd.Options.Length)

        for ancOpt in inheritedRecursive do
            if
                not (seenOptionNames.Contains ancOpt.Name)
                && seenOptionNames.Add ancOpt.Name
            then
                allOptions.Add (ancOpt)

        for opt in cmd.Options do
            allOptions.Add (opt)

        for opt in allOptions do
            if
                not opt.Hidden
                && not (isTuiManagedBuiltInOption opt)
            then
                let key =
                    if usedKeys.Add opt.Name then
                        opt.Name
                    else
                        let fallback = "opt:" + opt.Name
                        usedKeys.Add fallback |> ignore
                        fallback

                let ctrl = createInitialControl opt.Name opt.ValueKind opt.Choices opt.Required false opt.Sensitive opt.DefaultValue

                fields.Add (
                    { Key = key
                      FlagOrName = opt.Name
                      Aliases = opt.Aliases
                      IsPositional = false
                      Required = opt.Required
                      Sensitive = opt.Sensitive
                      TypeBadge = formatTypeBadge opt.Sensitive false opt.ValueKind
                      Description = opt.Description
                      Control = ctrl }
                )

        fields.ToArray ()

    type CommandEntry =
        { Key: string
          CommandPath: string list
          Schema: CommandSchema
          InheritedRecursive: OptionSchema list
          Children: CommandEntry array }

    let tryFindTokenListElementKind (entry: CommandEntry) (field: FormField) : InputValueKind voption =
        if field.IsPositional then
            let mutable found = ValueNone

            for arg in entry.Schema.Arguments do
                if
                    found.IsNone
                    && String.Equals (arg.Name, field.FlagOrName, StringComparison.Ordinal)
                then
                    match arg.ValueKind with
                    | InputValueKind.ValueList inner -> found <- ValueSome inner
                    | other when arg.Multiple -> found <- ValueSome other
                    | _ -> ()

            found
        else
            let mutable found = ValueNone

            for opt in entry.Schema.Options do
                if
                    found.IsNone
                    && String.Equals (opt.Name, field.FlagOrName, StringComparison.Ordinal)
                then
                    match opt.ValueKind with
                    | InputValueKind.ValueList inner -> found <- ValueSome inner
                    | _ -> ()

            for opt in entry.InheritedRecursive do
                if
                    found.IsNone
                    && String.Equals (opt.Name, field.FlagOrName, StringComparison.Ordinal)
                then
                    match opt.ValueKind with
                    | InputValueKind.ValueList inner -> found <- ValueSome inner
                    | _ -> ()

            found

    let buildCommandTree (rootSchema: CommandSchema) (excludedNames: Set<string>) : CommandEntry array =
        let rootRecOptions =
            [ for opt in rootSchema.Options do
                  if
                      opt.Recursive
                      && not opt.Hidden
                      && not (isTuiManagedBuiltInOption opt)
                  then
                      opt ]

        let rec buildNode
            (isTopLevel: bool)
            (parentKey: string)
            (parentPath: string list)
            (inheritedRec: OptionSchema list)
            (schema: CommandSchema)
            : CommandEntry option =
            let key =
                if String.IsNullOrEmpty parentKey then
                    schema.Name
                else
                    parentKey + "/" + schema.Name

            if
                excludedNames.Contains key
                || (isTopLevel && excludedNames.Contains schema.Name)
            then
                None
            else
                let cmdPath = parentPath @ [ schema.Name ]

                let nextRec =
                    let seen = HashSet<string>(StringComparer.Ordinal)
                    let merged = ResizeArray<OptionSchema>()

                    for o in inheritedRec do
                        if seen.Add o.Name then
                            merged.Add o

                    for o in schema.Options do
                        if
                            o.Recursive
                            && not o.Hidden
                            && not (isTuiManagedBuiltInOption o)
                            && seen.Add o.Name
                        then
                            merged.Add o

                    List.ofSeq merged

                let children =
                    [| for sub in schema.Subcommands do
                           match buildNode false key cmdPath nextRec sub with
                           | Some child -> child
                           | None -> () |]

                Some { Key = key; CommandPath = cmdPath; Schema = schema; InheritedRecursive = inheritedRec; Children = children }

        let visibleSubs =
            [| for sub in rootSchema.Subcommands do
                   match buildNode true "" [] rootRecOptions sub with
                   | Some entry -> entry
                   | None -> () |]

        if visibleSubs.Length > 0 then
            visibleSubs
        else
            match rootSchema.Kind with
            | CommandKind.Action
            | CommandKind.Stages ->
                let rootKey =
                    if String.IsNullOrWhiteSpace rootSchema.Name then
                        "default"
                    else
                        rootSchema.Name

                if excludedNames.Contains rootKey then
                    [||]
                else
                    [| { Key = rootKey; CommandPath = []; Schema = rootSchema; InheritedRecursive = []; Children = [||] } |]
            | CommandKind.Group -> [||]

/// Stateful schema-driven store managing command tree navigation, typed form controls, live validation, and secret-safe argv synthesis.
[<Sealed>]
type CommandFormStore(rootSchema: CommandSchema, excludedCommandNames: Set<string>) =
    do
        if isNull (box rootSchema) then
            raise (ArgumentNullException (nameof rootSchema))

    let excluded =
        if isNull (box excludedCommandNames) then
            Set.empty
        else
            excludedCommandNames

    let gate = obj ()
    let rootEntries = FormHelpers.buildCommandTree rootSchema excluded
    let entriesByKey = Dictionary<string, FormHelpers.CommandEntry>(StringComparer.Ordinal)
    let fieldsByKey = Dictionary<string, FormField array>(StringComparer.Ordinal)

    let defaultSelectionKey =
        let mutable firstRunnable: string option = None

        let rec register (entry: FormHelpers.CommandEntry) =
            entriesByKey[entry.Key] <- entry
            fieldsByKey[entry.Key] <- FormHelpers.buildInitialFields entry.InheritedRecursive entry.Schema

            if firstRunnable.IsNone then
                match entry.Schema.Kind with
                | CommandKind.Action
                | CommandKind.Stages -> firstRunnable <- Some entry.Key
                | CommandKind.Group -> ()

            for child in entry.Children do
                register child

        for entry in rootEntries do
            register entry

        firstRunnable

    let rec toTreeItem (entry: FormHelpers.CommandEntry) : TreeItem =
        { Key = entry.Key; Label = entry.Schema.Name; Children = entry.Children |> Array.map toTreeItem }

    let unfilteredTree = rootEntries |> Array.map toTreeItem

    let rec filterEntry (query: string) (entry: FormHelpers.CommandEntry) : TreeItem option =
        let selfMatches =
            entry.Schema.Name.Contains (query, StringComparison.OrdinalIgnoreCase)
            || entry.Key.Contains (query, StringComparison.OrdinalIgnoreCase)
            || (entry.Schema.Aliases
                |> List.exists (fun a -> a.Contains (query, StringComparison.OrdinalIgnoreCase)))

        let filteredChildren =
            [| for child in entry.Children do
                   match filterEntry query child with
                   | Some item -> item
                   | None -> () |]

        if filteredChildren.Length > 0 then
            Some { Key = entry.Key; Label = entry.Schema.Name; Children = filteredChildren }
        elif selfMatches then
            Some (toTreeItem entry)
        else
            None

    /// Key of the first runnable (<c>Action</c> or <c>Stages</c>) command in pre-order traversal, or <c>None</c> when none exist.
    member _.DefaultSelectionKey: string option = defaultSelectionKey

    /// Builds the visible <see cref="T:Ranvier.Terminal.View.TreeItem"/> hierarchy, retaining matching commands and their ancestor groups when <c>searchQuery</c> is non-empty.
    member _.VisibleTree(searchQuery: string) : TreeItem array =
        if
            isNull searchQuery
            || String.IsNullOrWhiteSpace searchQuery
        then
            Array.copy unfilteredTree
        else
            let trimmed = searchQuery.Trim ()

            [| for entry in rootEntries do
                   match filterEntry trimmed entry with
                   | Some item -> item
                   | None -> () |]

    /// Resolves a command's subcommand path and <see cref="T:Ranvier.Build.Wire.CommandSchema"/> by tree key.
    member _.TryGetCommand(key: string) : (string list * CommandSchema) option =
        if String.IsNullOrEmpty key then
            None
        else
            let mutable hit = Unchecked.defaultof<FormHelpers.CommandEntry>

            if entriesByKey.TryGetValue (key, &hit) then
                Some (hit.CommandPath, hit.Schema)
            else
                None

    /// Returns a snapshot of the editable <see cref="T:Ranvier.Build.Tui.FormField"/> array for <c>commandKey</c>.
    member _.GetFields(commandKey: string) : FormField array =
        if String.IsNullOrEmpty commandKey then
            [||]
        else
            lock gate (fun () ->
                let mutable arr = Unchecked.defaultof<FormField array>

                if fieldsByKey.TryGetValue (commandKey, &arr) then
                    Array.copy arr
                else
                    [||])

    /// Applies <c>updater</c> to the control matching <c>fieldKey</c> on <c>commandKey</c> and refreshes live validation state.
    member _.UpdateField (commandKey: string) (fieldKey: string) (updater: FieldControlModel -> FieldControlModel) : unit =
        if isNull (box updater) then
            raise (ArgumentNullException (nameof updater))

        if
            not (String.IsNullOrEmpty commandKey)
            && not (String.IsNullOrEmpty fieldKey)
        then
            lock gate (fun () ->
                let mutable arr = Unchecked.defaultof<FormField array>

                if fieldsByKey.TryGetValue (commandKey, &arr) then
                    let idxOpt =
                        arr
                        |> Array.tryFindIndex (fun f ->
                            String.Equals (f.Key, fieldKey, StringComparison.Ordinal)
                            || String.Equals (f.FlagOrName, fieldKey, StringComparison.Ordinal))

                    match idxOpt with
                    | Some idx ->
                        let currentField = arr[idx]
                        let updatedCtrl = FormHelpers.normalizeControl currentField (updater currentField.Control)
                        let copy = Array.copy arr
                        copy[idx] <- { currentField with Control = updatedCtrl }
                        fieldsByKey[commandKey] <- copy
                    | None -> ())

    /// Clears/unsets an optional field on <c>commandKey</c> (<c>Ctrl+U</c> semantics).
    member _.ClearField (commandKey: string) (fieldKey: string) : unit =
        if
            not (String.IsNullOrEmpty commandKey)
            && not (String.IsNullOrEmpty fieldKey)
        then
            lock gate (fun () ->
                let mutable arr = Unchecked.defaultof<FormField array>

                if fieldsByKey.TryGetValue (commandKey, &arr) then
                    let idxOpt =
                        arr
                        |> Array.tryFindIndex (fun f ->
                            String.Equals (f.Key, fieldKey, StringComparison.Ordinal)
                            || String.Equals (f.FlagOrName, fieldKey, StringComparison.Ordinal))

                    match idxOpt with
                    | Some idx ->
                        let currentField = arr[idx]
                        let cleared = FormHelpers.clearControl currentField
                        let copy = Array.copy arr
                        copy[idx] <- { currentField with Control = cleared }
                        fieldsByKey[commandKey] <- copy
                    | None -> ())

    /// Resets all fields on <c>commandKey</c> back to their initial schema defaults (<c>Ctrl+D</c> semantics).
    member _.ResetCommand(commandKey: string) : unit =
        if not (String.IsNullOrEmpty commandKey) then
            lock gate (fun () ->
                let mutable entry = Unchecked.defaultof<FormHelpers.CommandEntry>

                if entriesByKey.TryGetValue (commandKey, &entry) then
                    fieldsByKey[commandKey] <- FormHelpers.buildInitialFields entry.InheritedRecursive entry.Schema)

    /// Synthesizes discrete execution argv tokens, a secret-masked command preview, modified field count, and validation errors for <c>commandKey</c>.
    member _.Synthesize (cliName: string) (commandKey: string) : SynthesizedCommand =
        let cleanCli =
            if
                isNull cliName
                || String.IsNullOrWhiteSpace cliName
            then
                ""
            else
                cliName.Trim ()

        let entryAndFieldsOpt =
            if String.IsNullOrEmpty commandKey then
                None
            else
                lock gate (fun () ->
                    let mutable entry = Unchecked.defaultof<FormHelpers.CommandEntry>
                    let mutable fields = Unchecked.defaultof<FormField array>

                    if
                        entriesByKey.TryGetValue (commandKey, &entry)
                        && fieldsByKey.TryGetValue (commandKey, &fields)
                    then
                        Some (entry, Array.copy fields)
                    else
                        None)

        match entryAndFieldsOpt with
        | None ->
            let label =
                if String.IsNullOrEmpty commandKey then
                    "<none>"
                else
                    commandKey

            { CommandPath = []
              ExecutionArgs = [||]
              DisplayPreview = cleanCli
              ModifiedCount = 0
              ValidationErrors = [ (label, "Unknown command '" + label + "'.") ] }
        | Some (entry, fields) ->
            let execArgs = ResizeArray<string>()
            let previewParts = ResizeArray<string>()

            if not (String.IsNullOrEmpty cleanCli) then
                previewParts.Add (FormHelpers.quotePreviewToken false cleanCli)

            for seg in entry.CommandPath do
                execArgs.Add (seg)
                previewParts.Add (FormHelpers.quotePreviewToken false seg)

            let mutable modifiedCount = 0
            let validationErrors = ResizeArray<string * string>()

            if entry.Schema.Kind = CommandKind.Group then
                validationErrors.Add (
                    (entry.Schema.Name,
                     "Command group '"
                     + entry.Schema.Name
                     + "' requires a subcommand.")
                )

            let positionalFields = ResizeArray<FormField>()
            let optionFields = ResizeArray<FormField>()

            for i = 0 to fields.Length - 1 do
                let f = fields[i]

                if FormHelpers.isFieldModified f.Control then
                    modifiedCount <- modifiedCount + 1

                let elemKindOpt = FormHelpers.tryFindTokenListElementKind entry f

                for err in FormHelpers.collectFieldValidationErrors elemKindOpt f do
                    validationErrors.Add (err)

                if f.IsPositional then
                    positionalFields.Add (f)
                else
                    optionFields.Add (f)

            let mutable emittedZeroOrMoreOption = false

            // 1. Emit active option flags and values
            for i = 0 to optionFields.Count - 1 do
                let f = optionFields[i]
                let modified = FormHelpers.isFieldModified f.Control

                match f.Control with
                | BoolToggle (current, defaultVal) ->
                    if current <> defaultVal || f.Required then
                        if current && not f.Required && not defaultVal then
                            execArgs.Add (f.FlagOrName)
                            previewParts.Add (f.FlagOrName)
                        elif current then
                            execArgs.Add (f.FlagOrName)
                            previewParts.Add (f.FlagOrName)
                        else
                            execArgs.Add (f.FlagOrName)
                            execArgs.Add ("false")
                            previewParts.Add (f.FlagOrName)
                            previewParts.Add ("false")

                | SingleChoice (_, _, selected, _) ->
                    match selected with
                    | Some v when modified || f.Required ->
                        if v.StartsWith ("-", StringComparison.Ordinal) then
                            execArgs.Add (f.FlagOrName + "=" + v)
                            previewParts.Add (FormHelpers.quoteInlineFlagAssignment f.FlagOrName v)
                        else
                            execArgs.Add (f.FlagOrName)
                            execArgs.Add (v)
                            previewParts.Add (f.FlagOrName)
                            previewParts.Add (FormHelpers.quotePreviewToken false v)
                    | _ -> ()

                | MultiChoice (choices, selected, _) ->
                    if modified || f.Required then
                        let ordered = FormHelpers.orderMultiChoices choices selected
                        emittedZeroOrMoreOption <- true

                        if ordered.IsEmpty then
                            execArgs.Add (f.FlagOrName)
                            previewParts.Add (f.FlagOrName)
                        else
                            for item in ordered do
                                if not (String.IsNullOrEmpty item) && item[0] = '-' then
                                    execArgs.Add (f.FlagOrName + "=" + item)
                                    previewParts.Add (FormHelpers.quoteInlineFlagAssignment f.FlagOrName item)
                                else
                                    execArgs.Add (f.FlagOrName)
                                    execArgs.Add (item)
                                    previewParts.Add (f.FlagOrName)
                                    previewParts.Add (FormHelpers.quotePreviewToken false item)

                | ScalarInput (_, text, isSet, _, _) ->
                    if isSet && (modified || f.Required) then
                        if text.StartsWith ("-", StringComparison.Ordinal) then
                            execArgs.Add (f.FlagOrName + "=" + text)
                            previewParts.Add (FormHelpers.quoteInlineFlagAssignment f.FlagOrName text)
                        else
                            execArgs.Add (f.FlagOrName)
                            execArgs.Add (text)
                            previewParts.Add (f.FlagOrName)
                            previewParts.Add (FormHelpers.quotePreviewToken false text)

                | TokenList (items, _) ->
                    if modified || f.Required then
                        emittedZeroOrMoreOption <- true

                        if items.IsEmpty then
                            execArgs.Add (f.FlagOrName)
                            previewParts.Add (f.FlagOrName)
                        else
                            for item in items do
                                if not (String.IsNullOrEmpty item) && item[0] = '-' then
                                    execArgs.Add (f.FlagOrName + "=" + item)
                                    previewParts.Add (FormHelpers.quoteInlineFlagAssignment f.FlagOrName item)
                                else
                                    execArgs.Add (f.FlagOrName)
                                    execArgs.Add (item)
                                    previewParts.Add (f.FlagOrName)
                                    previewParts.Add (FormHelpers.quotePreviewToken false item)

                | SecretInput (_, overrideValue) ->
                    // Never emit masked "***" from env default into ExecutionArgs; only emit explicit overrideValue!
                    match overrideValue with
                    | Some realSecret ->
                        if realSecret.StartsWith ("-", StringComparison.Ordinal) then
                            execArgs.Add (f.FlagOrName + "=" + realSecret)
                            previewParts.Add (f.FlagOrName + "=***")
                        else
                            execArgs.Add (f.FlagOrName)
                            execArgs.Add (realSecret)
                            previewParts.Add (f.FlagOrName)
                            previewParts.Add (FormHelpers.quotePreviewToken true "***")
                    | None -> ()

            // 2. Determine last positional index that needs explicit emission so earlier positional slots preserve alignment
            let mutable lastActivePosIdx = -1

            for i = 0 to positionalFields.Count - 1 do
                let pf = positionalFields[i]
                let modified = FormHelpers.isFieldModified pf.Control

                let needsEmit =
                    match pf.Control with
                    | SecretInput (_, overrideVal) -> overrideVal.IsSome
                    | ScalarInput (_, _, isSet, _, _) -> isSet && (modified || pf.Required)
                    | SingleChoice (_, _, selected, _) -> selected.IsSome && (modified || pf.Required)
                    | MultiChoice (_, selected, _) ->
                        (not (Set.isEmpty selected))
                        && (modified || pf.Required)
                    | TokenList (items, _) -> (not items.IsEmpty) && (modified || pf.Required)
                    | BoolToggle _ -> modified || pf.Required

                if needsEmit then
                    lastActivePosIdx <- i

            if lastActivePosIdx >= 0 then
                let posExec = ResizeArray<string>()
                let posPreview = ResizeArray<string>()

                for i = 0 to lastActivePosIdx do
                    let pf = positionalFields[i]
                    let countBefore = posExec.Count

                    match pf.Control with
                    | SecretInput (_, overrideVal) ->
                        match overrideVal with
                        | Some realSecret ->
                            posExec.Add (realSecret)
                            posPreview.Add (FormHelpers.quotePreviewToken true "***")
                        | None -> ()
                    | ScalarInput (_, text, isSet, defaultVal, _) ->
                        if isSet then
                            posExec.Add (text)
                            posPreview.Add (FormHelpers.quotePreviewToken false text)
                        else
                            match defaultVal with
                            | Some dv ->
                                posExec.Add (dv)
                                posPreview.Add (FormHelpers.quotePreviewToken false dv)
                            | None -> ()
                    | SingleChoice (_, _, selected, defaultVal) ->
                        match selected |> Option.orElse defaultVal with
                        | Some v ->
                            posExec.Add (v)
                            posPreview.Add (FormHelpers.quotePreviewToken false v)
                        | None -> ()
                    | MultiChoice (choices, selected, _) ->
                        for item in FormHelpers.orderMultiChoices choices selected do
                            posExec.Add (item)
                            posPreview.Add (FormHelpers.quotePreviewToken false item)
                    | TokenList (items, _) ->
                        for item in items do
                            posExec.Add (item)
                            posPreview.Add (FormHelpers.quotePreviewToken false item)
                    | BoolToggle (current, _) ->
                        let v = if current then "true" else "false"
                        posExec.Add (v)
                        posPreview.Add (v)

                    if
                        i < lastActivePosIdx
                        && posExec.Count = countBefore
                    then
                        let mutable alreadyReported = false

                        for j = 0 to validationErrors.Count - 1 do
                            let existingKey, _ = validationErrors[j]

                            if String.Equals (existingKey, pf.FlagOrName, StringComparison.Ordinal) then
                                alreadyReported <- true

                        if not alreadyReported then
                            validationErrors.Add (
                                (pf.FlagOrName,
                                 "Positional argument '"
                                 + pf.FlagOrName
                                 + "' must be provided explicitly before specifying subsequent positional arguments.")
                            )

                if posExec.Count > 0 then
                    let mutable anyDashPositional = false

                    for i = 0 to posExec.Count - 1 do
                        let tok = posExec[i]

                        if not (String.IsNullOrEmpty tok) && tok[0] = '-' then
                            anyDashPositional <- true

                    if emittedZeroOrMoreOption || anyDashPositional then
                        execArgs.Add ("--")
                        previewParts.Add ("--")

                    for i = 0 to posExec.Count - 1 do
                        execArgs.Add (posExec[i])
                        previewParts.Add (posPreview[i])

            { CommandPath = entry.CommandPath
              ExecutionArgs = execArgs.ToArray ()
              DisplayPreview = String.Join (" ", previewParts)
              ModifiedCount = modifiedCount
              ValidationErrors = List.ofSeq validationErrors }
