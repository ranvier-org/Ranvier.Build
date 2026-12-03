namespace Ranvier.Build

open System
open System.Collections.Generic
open System.CommandLine
open System.CommandLine.Completions
open System.CommandLine.Parsing
open System.Globalization
open System.IO
open System.Runtime.CompilerServices
open System.Threading

/// Classifies the schema value shape of a registered CLI option or positional argument.
type InputValueKind =
    /// Boolean flag (<c>true</c> or <c>false</c>).
    | Boolean
    /// Free-form UTF-16 string value.
    | String
    /// Signed 32-bit or 64-bit integer value.
    | Integer
    /// IEEE 754 floating-point number value.
    | Number
    /// File system file path (<see cref="T:System.IO.FileInfo"/>).
    | File
    /// File system directory path (<see cref="T:System.IO.DirectoryInfo"/>).
    | Directory
    /// Closed enumeration of allowed string tokens.
    | Choice of choices: string[]
    /// Multi-value list of elements sharing an inner <see cref="T:Ranvier.Build.InputValueKind"/>.
    | ValueList of inner: InputValueKind
    /// Custom parsed value identified by human-readable type label.
    | Custom of name: string

type internal LeafSnapshotMeta =
    { Durability: Ranvier.Dag.InputDurability
      TryGetHash: Ranvier.Dag.Snapshot -> Ranvier.Dag.Hash voption
      DemandHash: unit -> Ranvier.Dag.Computed<Ranvier.Dag.Hash> }

[<Sealed>]
type private SymbolRefComparer() =
    static let instance: IEqualityComparer<Symbol> = SymbolRefComparer () :> IEqualityComparer<Symbol>

    static member Instance = instance

    interface IEqualityComparer<Symbol> with
        member _.Equals(left: Symbol | null, right: Symbol | null) =
            obj.ReferenceEquals (left, right)

        member _.GetHashCode(sym: Symbol) =
            RuntimeHelpers.GetHashCode (sym)

module internal LeafSnapshotRegistry =
    let private table = ConditionalWeakTable<Symbol, LeafSnapshotMeta>()
    let mutable private nextId = 0L

    let allocKeyName (prefix: string) (symbolName: string) : string =
        let id = Interlocked.Increment (&nextId)
        prefix
        + "#"
        + id.ToString (System.Globalization.CultureInfo.InvariantCulture)
        + ":"
        + symbolName

    let register (symbol: Symbol) (meta: LeafSnapshotMeta) : unit =
        table.AddOrUpdate (symbol, meta)

    let tryFind (symbol: Symbol) : LeafSnapshotMeta voption =
        match table.TryGetValue (symbol) with
        | true, meta -> ValueSome meta
        | _ -> ValueNone

/// Metadata and snapshot-binding descriptor for one leaf <see cref="T:System.CommandLine.Symbol"/> harvested from an <see cref="T:Ranvier.Build.Input`1"/>.
type RegisteredSymbol =
    {
        /// Underlying <c>System.CommandLine</c> option or argument registered on a command.
        Symbol: Symbol
        /// Schema value classification for <c>--schema</c> and help inspection.
        Kind: InputValueKind
        /// <c>true</c> when the symbol is a positional <c>Argument</c>; <c>false</c> when it is an <c>Option</c>.
        IsArgument: bool
        /// <c>true</c> when resolved values must be masked as <c>***</c> and registered in the invocation <see cref="T:Ranvier.Build.Redactor"/>.
        IsSensitive: bool
        /// Lazily computes the formatted default value for <c>--schema</c> and <c>--explain</c>, masking non-blank sensitive defaults as <c>***</c>.
        DefaultPreview: unit -> string voption
        /// Allowed token choices when constrained by <c>choices</c> or <c>manyChoices</c>, or an empty array otherwise.
        Choices: string[]
        /// Reads the resolved leaf value from a <see cref="T:System.CommandLine.ParseResult"/>, registers secrets when sensitive, and stages the leaf value into <see cref="T:Ranvier.Dag.SnapshotBuilder"/>.
        PopulateSnapshot: ParseResult -> Redactor -> Ranvier.Dag.SnapshotBuilder -> unit
    }

    /// Durability tier registered for this leaf symbol in <see cref="T:Ranvier.Dag.Snapshot"/> (<see cref="F:Ranvier.Dag.InputDurability.High"/> by default).
    member this.Durability: Ranvier.Dag.InputDurability =
        match LeafSnapshotRegistry.tryFind this.Symbol with
        | ValueSome meta -> meta.Durability
        | ValueNone -> Ranvier.Dag.InputDurability.High

    /// Looks up the 128-bit content hash staged for this leaf symbol in the given <see cref="T:Ranvier.Dag.Snapshot"/>, if present.
    member this.TryGetSnapshotHash(snapshot: Ranvier.Dag.Snapshot) : Ranvier.Dag.Hash voption =
        if isNull (box snapshot) then
            raise (ArgumentNullException (nameof snapshot))

        match LeafSnapshotRegistry.tryFind this.Symbol with
        | ValueSome meta -> meta.TryGetHash snapshot
        | ValueNone -> ValueNone

    /// Demands this leaf symbol's entry inside a <see cref="T:Ranvier.Dag.Computed`1"/> rule body, recording a dependency edge and returning its observed digest.
    member this.DemandSnapshotHash() : Ranvier.Dag.Computed<Ranvier.Dag.Hash> =
        match LeafSnapshotRegistry.tryFind this.Symbol with
        | ValueSome meta -> meta.DemandHash ()
        | ValueNone -> Ranvier.Dag.Computed.ret (Ranvier.Dag.Hasher.unit.Hash ())

/// Applicative CLI input reader backed by zero or more leaf <see cref="T:Ranvier.Build.RegisteredSymbol"/>s.
[<AbstractClass>]
type Input<'T> internal () =
    /// Ordered, deduplicated leaf CLI symbols required by this input.
    abstract Symbols: RegisteredSymbol list
    /// Resolves the typed value from a <see cref="T:System.CommandLine.ParseResult"/> and registers any sensitive leaf values in the invocation <see cref="T:Ranvier.Build.Redactor"/>.
    abstract Read: ParseResult * Redactor -> 'T

module internal AmbientEnvReader =
    let private slot = AsyncLocal<(string -> string option) voption>()

    let read (key: string) : string option =
        match slot.Value with
        | ValueSome reader -> reader key
        | ValueNone ->
            Environment.GetEnvironmentVariable key
            |> Option.ofObj

    let withReader (readerOpt: (string -> string option) option) (work: unit -> 'T) : 'T =
        match readerOpt with
        | None -> work ()
        | Some reader ->
            let previous = slot.Value
            slot.Value <- ValueSome reader

            try
                work ()
            finally
                slot.Value <- previous

module internal InputInternal =
    type BuiltLeaf<'Sym, 'T> = { Meta: LeafSnapshotMeta; Populate: 'Sym -> ParseResult -> 'T -> Ranvier.Dag.SnapshotBuilder -> unit }

    type DefaultConfig<'T> =
        | NoDefault
        | ExplicitDefault of compute: (unit -> 'T) * preview: (unit -> string voption)
        | ImplicitFallback of compute: (unit -> 'T) * preview: (unit -> string voption)

    type OptSpec<'T> =
        { Name: string
          RawSource: Option<'T> voption
          ModifiedFromRaw: bool
          Kind: InputValueKind
          Choices: string[]
          Aliases: string list
          Description: string voption
          HelpName: string voption
          ArityOverride: ArgumentArity voption
          AllowMultiplePerToken: bool
          NeedsValueOrFlag: bool
          ExplicitlyRequired: bool
          Recursive: bool
          Hidden: bool
          IsSensitive: bool
          Durability: Ranvier.Dag.InputDurability
          CustomParser: Func<ArgumentResult, 'T> voption
          CompletionItems: CompletionItem[] voption
          Default: DefaultConfig<'T>
          FormatValuePreview: 'T -> string voption
          RegisterSecret: Symbol -> ParseResult -> Redactor -> 'T -> unit
          Validators: ('T -> Result<unit, string>) list
          MakeLeaf: string -> Ranvier.Dag.InputDurability -> BuiltLeaf<Option<'T>, 'T> }

    type ArgSpec<'T> =
        { Name: string
          RawSource: Argument<'T> voption
          ModifiedFromRaw: bool
          Kind: InputValueKind
          Choices: string[]
          Description: string voption
          HelpName: string voption
          ArityOverride: ArgumentArity voption
          AcceptLegalPaths: bool
          Hidden: bool
          IsSensitive: bool
          Durability: Ranvier.Dag.InputDurability
          CustomParser: Func<ArgumentResult, 'T> voption
          CompletionItems: CompletionItem[] voption
          Default: DefaultConfig<'T>
          FormatValuePreview: 'T -> string voption
          RegisterSecret: Symbol -> ParseResult -> Redactor -> 'T -> unit
          Validators: ('T -> Result<unit, string>) list
          MakeLeaf: string -> Ranvier.Dag.InputDurability -> BuiltLeaf<Argument<'T>, 'T> }

    let requireNonEmptyName (paramName: string) (name: string) : unit =
        if isNull name then
            raise (ArgumentNullException (paramName))

        if String.IsNullOrWhiteSpace name then
            raise (ArgumentException ("Symbol name must not be empty or whitespace.", paramName))

    let maskPreview (isSensitive: bool) (rawOpt: string voption) : string voption =
        match rawOpt with
        | ValueNone -> ValueNone
        | ValueSome text ->
            if isSensitive then
                if String.IsNullOrWhiteSpace text then
                    ValueNone
                else
                    ValueSome "***"
            else
                ValueSome text

    let formatBoxedPreview (value: 'T) : string voption =
        match box value with
        | null -> ValueNone
        | :? string as s -> ValueSome s
        | :? bool as b -> ValueSome (if b then "true" else "false")
        | :? FileSystemInfo as fsi -> ValueSome (fsi.ToString ())
        | :? IFormattable as fmt -> ValueSome (fmt.ToString (null, CultureInfo.InvariantCulture))
        | _ -> ValueSome "<default>"

    let registerTokensOrBoxed (sym: Symbol) (pr: ParseResult) (redactor: Redactor) (value: 'T) : unit =
        match box value with
        | null -> ()
        | :? string as s -> redactor.Register (s)
        | :? IEnumerable<string> as xs -> redactor.RegisterMany (xs)
        | :? FileSystemInfo as fsi -> redactor.Register (fsi.FullName)
        | _ -> ()

        let sr = pr.GetResult (sym)

        if not (isNull sr) && sr.Tokens.Count > 0 then
            for tok in sr.Tokens do
                redactor.Register (tok.Value)

    let directLeaf<'Sym, 'T> (hasher: Ranvier.Dag.IHasher<'T>) : string -> Ranvier.Dag.InputDurability -> BuiltLeaf<'Sym, 'T> =
        fun keyName durability ->
            let snapInput = Ranvier.Dag.Input.defineWithDurability durability keyName hasher

            let meta =
                { Durability = durability
                  TryGetHash =
                    fun snap ->
                        match snap.TryFind snapInput with
                        | ValueSome h -> ValueSome h.Hash
                        | ValueNone -> ValueNone
                  DemandHash =
                    fun () ->
                        Ranvier.Dag.Demand.input snapInput.Key
                        |> Ranvier.Dag.Computed.map (fun nr -> nr.Hash) }

            { Meta = meta; Populate = fun _sym _pr value builder -> builder.Set (snapInput, value) }

    let projectedLeaf<'Sym, 'T, 'Leaf>
        (project: 'Sym -> ParseResult -> 'T -> 'Leaf)
        (hasher: Ranvier.Dag.IHasher<'Leaf>)
        : string -> Ranvier.Dag.InputDurability -> BuiltLeaf<'Sym, 'T> =
        fun keyName durability ->
            let snapInput = Ranvier.Dag.Input.defineWithDurability durability keyName hasher

            let meta =
                { Durability = durability
                  TryGetHash =
                    fun snap ->
                        match snap.TryFind snapInput with
                        | ValueSome h -> ValueSome h.Hash
                        | ValueNone -> ValueNone
                  DemandHash =
                    fun () ->
                        Ranvier.Dag.Demand.input snapInput.Key
                        |> Ranvier.Dag.Computed.map (fun nr -> nr.Hash) }

            { Meta = meta; Populate = fun sym pr value builder -> builder.Set (snapInput, project sym pr value) }

    let prepareChoices (paramName: string) (choices: seq<string * 'T>) : (string * 'T)[] * string[] * CompletionItem[] =
        if isNull (box choices) then
            raise (ArgumentNullException (paramName))

        let arr = Seq.toArray choices

        if arr.Length = 0 then
            raise (ArgumentException ("Choices sequence must contain at least one entry.", paramName))

        let keys = Array.zeroCreate<string> arr.Length
        let completions = Array.zeroCreate<CompletionItem> arr.Length

        for i = 0 to arr.Length - 1 do
            let k, _ = arr[i]

            if isNull k || String.IsNullOrWhiteSpace k then
                raise (ArgumentException ("Choice key must not be null, empty, or whitespace.", paramName))

            keys[i] <- k
            completions[i] <- CompletionItem (k)

        arr, keys, completions

    let tryMatchChoice (items: (string * 'T)[]) (comparison: StringComparison) (raw: string) : struct (string * 'T) voption =
        let mutable i = 0
        let mutable hit = ValueNone

        while i < items.Length && hit.IsNone do
            let key, value = items[i]

            if String.Equals (key, raw, comparison) then
                hit <- ValueSome (struct (key, value))

            i <- i + 1

        hit

    let tryFindKeyByValue (items: (string * 'T)[]) (target: 'T) : string voption =
        let boxedTarget = box target
        let mutable i = 0
        let mutable hit = ValueNone

        while i < items.Length && hit.IsNone do
            let key, candidate = items[i]

            if Object.Equals (box candidate, boxedTarget) then
                hit <- ValueSome key

            i <- i + 1

        hit

    let formatChoicesError (keys: string[]) (raw: string) : string =
        let quoted = keys |> Array.map (fun k -> $"'{k}'")
        let allowed = String.Join (", ", quoted)
        $"Argument '{raw}' is not recognized. Must be one of: {allowed}."

    let singleTokenParser (label: string) (parseOne: ArgumentResult -> string -> 'T) : Func<ArgumentResult, 'T> =
        Func<ArgumentResult, 'T>(fun ar ->
            if ar.Tokens.Count = 0 then
                if ar.Implicit && ar.Argument.HasDefaultValue then
                    unbox<'T>(ar.Argument.GetDefaultValue ())
                else
                    ar.AddError ($"Required argument missing for '{label}'.")
                    Unchecked.defaultof<'T>
            else
                parseOne ar ar.Tokens[0].Value)

    let buildOptionFromSpec (spec: OptSpec<'T>) : Option<'T> * RegisteredSymbol =
        let opt =
            match spec.RawSource with
            | ValueSome raw when not spec.ModifiedFromRaw -> raw
            | ValueSome raw ->
                let cloned = Option<'T>(raw.Name)

                for a in raw.Aliases do
                    if
                        a <> cloned.Name
                        && not (cloned.Aliases.Contains a)
                    then
                        cloned.Aliases.Add (a)

                if not (isNull raw.Description) then
                    cloned.Description <- raw.Description

                if not (isNull raw.HelpName) then
                    cloned.HelpName <- raw.HelpName

                cloned.Arity <- raw.Arity
                cloned.AllowMultipleArgumentsPerToken <- raw.AllowMultipleArgumentsPerToken
                cloned.Required <- raw.Required
                cloned.Recursive <- raw.Recursive
                cloned.Hidden <- raw.Hidden

                if not (isNull raw.CustomParser) then
                    cloned.CustomParser <- raw.CustomParser

                if not (isNull raw.DefaultValueFactory) then
                    cloned.DefaultValueFactory <- raw.DefaultValueFactory

                for cs in raw.CompletionSources do
                    cloned.CompletionSources.Add (cs)

                for v in raw.Validators do
                    cloned.Validators.Add (v)

                cloned
            | ValueNone -> Option<'T>(spec.Name)

        if spec.RawSource.IsNone || spec.ModifiedFromRaw then
            for a in spec.Aliases do
                if a <> opt.Name && not (opt.Aliases.Contains a) then
                    opt.Aliases.Add (a)

            match spec.Description with
            | ValueSome d -> opt.Description <- d
            | ValueNone -> ()

            match spec.HelpName with
            | ValueSome h -> opt.HelpName <- h
            | ValueNone -> ()

            match spec.ArityOverride with
            | ValueSome arity -> opt.Arity <- arity
            | ValueNone -> ()

            if spec.AllowMultiplePerToken then
                opt.AllowMultipleArgumentsPerToken <- true

            if
                spec.Kind = InputValueKind.File
                || spec.Kind = InputValueKind.Directory
            then
                opt.AcceptLegalFilePathsOnly () |> ignore

            match spec.CustomParser with
            | ValueSome parser -> opt.CustomParser <- parser
            | ValueNone -> ()

            match spec.CompletionItems with
            | ValueSome items ->
                opt.CompletionSources.Add (Func<CompletionContext, IEnumerable<CompletionItem>>(fun _ -> items :> IEnumerable<CompletionItem>))
            | ValueNone -> ()

            match spec.Default with
            | NoDefault ->
                if spec.ExplicitlyRequired then
                    opt.DefaultValueFactory <- null
                    opt.Required <- true
                elif spec.NeedsValueOrFlag then
                    opt.Required <- true
            | ExplicitDefault (compute, _)
            | ImplicitFallback (compute, _) ->
                opt.DefaultValueFactory <-
                    match spec.CustomParser with
                    | ValueSome parser when opt.Arity = ArgumentArity.ZeroOrMore ->
                        Func<ArgumentResult, 'T>(fun ar ->
                            match ar.Parent with
                            | :? OptionResult as orRes when not orRes.Implicit && ar.Tokens.Count = 0 -> parser.Invoke (ar)
                            | _ -> compute ())
                    | _ -> Func<ArgumentResult, 'T>(fun _ -> compute ())

                opt.Required <- spec.ExplicitlyRequired

            if spec.Recursive then
                opt.Recursive <- true

            if spec.Hidden then
                opt.Hidden <- true

            for validator in spec.Validators do
                opt.Validators.Add (
                    Action<OptionResult>(fun orRes ->
                        try
                            if
                                Seq.isEmpty orRes.Errors
                                && (orRes.Implicit
                                    || orRes.Tokens.Count
                                       >= opt.Arity.MinimumNumberOfValues)
                            then
                                let parsedVal = orRes.GetValue (opt)

                                if Seq.isEmpty orRes.Errors then
                                    match validator parsedVal with
                                    | Ok () -> ()
                                    | Error msg -> orRes.AddError (msg)
                        with :? InvalidOperationException when not (Seq.isEmpty orRes.Errors) ->
                            ())
                )

        let keyName = LeafSnapshotRegistry.allocKeyName "opt" opt.Name
        let leaf = spec.MakeLeaf keyName spec.Durability
        LeafSnapshotRegistry.register (opt :> Symbol) leaf.Meta

        let defaultPreview () : string voption =
            match spec.Default with
            | ExplicitDefault (_, preview)
            | ImplicitFallback (_, preview) -> maskPreview spec.IsSensitive (preview ())
            | NoDefault ->
                match spec.RawSource with
                | ValueSome raw when raw.HasDefaultValue ->
                    let rawDefault = raw.GetDefaultValue ()

                    let textOpt =
                        if isNull rawDefault then
                            ValueNone
                        else
                            spec.FormatValuePreview (unbox<'T> rawDefault)

                    maskPreview spec.IsSensitive textOpt
                | _ -> ValueNone

        let populate (pr: ParseResult) (redactor: Redactor) (builder: Ranvier.Dag.SnapshotBuilder) : unit =
            if pr.Errors.Count = 0 then
                let value = pr.GetValue (opt)

                if spec.IsSensitive then
                    spec.RegisterSecret (opt :> Symbol) pr redactor value

                leaf.Populate opt pr value builder

        let regSym =
            { Symbol = opt :> Symbol
              Kind = spec.Kind
              IsArgument = false
              IsSensitive = spec.IsSensitive
              DefaultPreview = defaultPreview
              Choices = spec.Choices
              PopulateSnapshot = populate }

        opt, regSym

    let buildArgumentFromSpec (spec: ArgSpec<'T>) : Argument<'T> * RegisteredSymbol =
        let arg =
            match spec.RawSource with
            | ValueSome raw when not spec.ModifiedFromRaw -> raw
            | ValueSome raw ->
                let cloned = Argument<'T>(raw.Name)

                if not (isNull raw.Description) then
                    cloned.Description <- raw.Description

                if not (isNull raw.HelpName) then
                    cloned.HelpName <- raw.HelpName

                cloned.Hidden <- raw.Hidden

                if not (isNull raw.CustomParser) then
                    cloned.CustomParser <- raw.CustomParser

                if not (isNull raw.DefaultValueFactory) then
                    cloned.DefaultValueFactory <- raw.DefaultValueFactory

                for cs in raw.CompletionSources do
                    cloned.CompletionSources.Add (cs)

                for v in raw.Validators do
                    cloned.Validators.Add (v)

                cloned
            | ValueNone -> Argument<'T>(spec.Name)

        if spec.RawSource.IsNone || spec.ModifiedFromRaw then
            match spec.Description with
            | ValueSome d -> arg.Description <- d
            | ValueNone -> ()

            match spec.HelpName with
            | ValueSome h -> arg.HelpName <- h
            | ValueNone -> ()

            match spec.Default with
            | NoDefault ->
                match spec.ArityOverride with
                | ValueSome arity -> arg.Arity <- arity
                | ValueNone ->
                    match spec.RawSource with
                    | ValueSome raw -> arg.Arity <- raw.Arity
                    | ValueNone -> ()
            | ExplicitDefault (compute, _)
            | ImplicitFallback (compute, _) ->
                arg.DefaultValueFactory <- Func<ArgumentResult, 'T>(fun _ -> compute ())

                match spec.ArityOverride with
                | ValueSome arity when arity = ArgumentArity.ExactlyOne -> arg.Arity <- ArgumentArity.ZeroOrOne
                | ValueSome arity -> arg.Arity <- arity
                | ValueNone ->
                    match spec.RawSource with
                    | ValueSome raw when raw.Arity <> ArgumentArity.ExactlyOne -> arg.Arity <- raw.Arity
                    | _ -> ()

            if spec.AcceptLegalPaths then
                ArgumentValidation.AcceptLegalFilePathsOnly (arg)
                |> ignore

            match spec.CustomParser with
            | ValueSome parser -> arg.CustomParser <- parser
            | ValueNone -> ()

            match spec.CompletionItems with
            | ValueSome items ->
                arg.CompletionSources.Add (Func<CompletionContext, IEnumerable<CompletionItem>>(fun _ -> items :> IEnumerable<CompletionItem>))
            | ValueNone -> ()

            if spec.Hidden then
                arg.Hidden <- true

            for validator in spec.Validators do
                arg.Validators.Add (
                    Action<ArgumentResult>(fun arRes ->
                        try
                            if
                                Seq.isEmpty arRes.Errors
                                && (arRes.Implicit
                                    || arRes.Tokens.Count
                                       >= arg.Arity.MinimumNumberOfValues)
                            then
                                let parsedVal = arRes.GetValue (arg)

                                if Seq.isEmpty arRes.Errors then
                                    match validator parsedVal with
                                    | Ok () -> ()
                                    | Error msg -> arRes.AddError (msg)
                        with :? InvalidOperationException when not (Seq.isEmpty arRes.Errors) ->
                            ())
                )

        let keyName = LeafSnapshotRegistry.allocKeyName "arg" arg.Name
        let leaf = spec.MakeLeaf keyName spec.Durability
        LeafSnapshotRegistry.register (arg :> Symbol) leaf.Meta

        let defaultPreview () : string voption =
            match spec.Default with
            | ExplicitDefault (_, preview)
            | ImplicitFallback (_, preview) -> maskPreview spec.IsSensitive (preview ())
            | NoDefault ->
                match spec.RawSource with
                | ValueSome raw when raw.HasDefaultValue ->
                    let rawDefault = raw.GetDefaultValue ()

                    let textOpt =
                        if isNull rawDefault then
                            ValueNone
                        else
                            spec.FormatValuePreview (unbox<'T> rawDefault)

                    maskPreview spec.IsSensitive textOpt
                | _ -> ValueNone

        let populate (pr: ParseResult) (redactor: Redactor) (builder: Ranvier.Dag.SnapshotBuilder) : unit =
            if pr.Errors.Count = 0 then
                let value = pr.GetValue (arg)

                if spec.IsSensitive then
                    spec.RegisterSecret (arg :> Symbol) pr redactor value

                leaf.Populate arg pr value builder

        let regSym =
            { Symbol = arg :> Symbol
              Kind = spec.Kind
              IsArgument = true
              IsSensitive = spec.IsSensitive
              DefaultPreview = defaultPreview
              Choices = spec.Choices
              PopulateSnapshot = populate }

        arg, regSym

    let baseOptSpec
        (name: string)
        (kind: InputValueKind)
        (needsValueOrFlag: bool)
        (formatPreview: 'T -> string voption)
        (registerSecret: Symbol -> ParseResult -> Redactor -> 'T -> unit)
        (makeLeaf: string -> Ranvier.Dag.InputDurability -> BuiltLeaf<Option<'T>, 'T>)
        : OptSpec<'T> =
        requireNonEmptyName "name" name

        { Name = name
          RawSource = ValueNone
          ModifiedFromRaw = false
          Kind = kind
          Choices = Array.empty
          Aliases = []
          Description = ValueNone
          HelpName = ValueNone
          ArityOverride = ValueNone
          AllowMultiplePerToken = false
          NeedsValueOrFlag = needsValueOrFlag
          ExplicitlyRequired = false
          Recursive = false
          Hidden = false
          IsSensitive = false
          Durability = Ranvier.Dag.InputDurability.High
          CustomParser = ValueNone
          CompletionItems = ValueNone
          Default = NoDefault
          FormatValuePreview = formatPreview
          RegisterSecret = registerSecret
          Validators = []
          MakeLeaf = makeLeaf }

    let baseArgSpec
        (name: string)
        (kind: InputValueKind)
        (formatPreview: 'T -> string voption)
        (registerSecret: Symbol -> ParseResult -> Redactor -> 'T -> unit)
        (makeLeaf: string -> Ranvier.Dag.InputDurability -> BuiltLeaf<Argument<'T>, 'T>)
        : ArgSpec<'T> =
        requireNonEmptyName "name" name

        { Name = name
          RawSource = ValueNone
          ModifiedFromRaw = false
          Kind = kind
          Choices = Array.empty
          Description = ValueNone
          HelpName = ValueNone
          ArityOverride = ValueNone
          AcceptLegalPaths = false
          Hidden = false
          IsSensitive = false
          Durability = Ranvier.Dag.InputDurability.High
          CustomParser = ValueNone
          CompletionItems = ValueNone
          Default = NoDefault
          FormatValuePreview = formatPreview
          RegisterSecret = registerSecret
          Validators = []
          MakeLeaf = makeLeaf }

/// Typed CLI option reader backed by a single <see cref="T:System.CommandLine.Option`1"/> and a <see cref="T:Ranvier.Dag.SnapshotInput`1"/> leaf binding.
[<Sealed>]
type Opt<'T> internal (spec: InputInternal.OptSpec<'T>) =
    inherit Input<'T>()

    let option, regSymbol = InputInternal.buildOptionFromSpec spec
    let symbols = [ regSymbol ]

    member internal _.Spec = spec

    /// Registered metadata and snapshot descriptor for this option.
    member _.Symbol: RegisteredSymbol = regSymbol

    /// Underlying <see cref="T:System.CommandLine.Option`1"/> instance registered on commands.
    member _.Option: Option<'T> = option

    /// Durability tier assigned to this option's <see cref="T:Ranvier.Dag.Snapshot"/> leaf entry.
    member _.Durability: Ranvier.Dag.InputDurability = spec.Durability

    override _.Symbols = symbols

    override _.Read(parseResult: ParseResult, redactor: Redactor) : 'T =
        if isNull (box parseResult) then
            raise (ArgumentNullException (nameof parseResult))

        if isNull (box redactor) then
            raise (ArgumentNullException (nameof redactor))

        let value = parseResult.GetValue (option)

        if spec.IsSensitive then
            spec.RegisterSecret (option :> Symbol) parseResult redactor value

        value

/// Typed CLI positional argument reader backed by a single <see cref="T:System.CommandLine.Argument`1"/> and a <see cref="T:Ranvier.Dag.SnapshotInput`1"/> leaf binding.
[<Sealed>]
type Arg<'T> internal (spec: InputInternal.ArgSpec<'T>) =
    inherit Input<'T>()

    let argument, regSymbol = InputInternal.buildArgumentFromSpec spec
    let symbols = [ regSymbol ]

    member internal _.Spec = spec

    /// Registered metadata and snapshot descriptor for this positional argument.
    member _.Symbol: RegisteredSymbol = regSymbol

    /// Underlying <see cref="T:System.CommandLine.Argument`1"/> instance registered on commands.
    member _.Argument: Argument<'T> = argument

    /// Durability tier assigned to this argument's <see cref="T:Ranvier.Dag.Snapshot"/> leaf entry.
    member _.Durability: Ranvier.Dag.InputDurability = spec.Durability

    override _.Symbols = symbols

    override _.Read(parseResult: ParseResult, redactor: Redactor) : 'T =
        if isNull (box parseResult) then
            raise (ArgumentNullException (nameof parseResult))

        if isNull (box redactor) then
            raise (ArgumentNullException (nameof redactor))

        let value = parseResult.GetValue (argument)

        if spec.IsSensitive then
            spec.RegisterSecret (argument :> Symbol) parseResult redactor value

        value

/// Reflection-free constructors and modifiers for typed CLI <see cref="T:Ranvier.Build.Opt`1"/> options.
[<AbstractClass; Sealed; RequireQualifiedAccess>]
type Opt =
    /// Creates a boolean flag option defaulting to <c>false</c>.
    static member flag(name: string) : Opt<bool> =
        let spec =
            InputInternal.baseOptSpec
                name
                InputValueKind.Boolean
                false
                (fun b -> ValueSome (if b then "true" else "false"))
                (fun _ _ _ _ -> ())
                (InputInternal.directLeaf Ranvier.Dag.Hasher.bool)

        Opt<bool>({ spec with Default = InputInternal.ImplicitFallback ((fun () -> false), (fun () -> ValueSome "false")) })

    /// Creates a required-or-defaulted UTF-16 string option.
    static member string(name: string) : Opt<string> =
        let spec =
            InputInternal.baseOptSpec
                name
                InputValueKind.String
                true
                (fun s -> if isNull s then ValueNone else ValueSome s)
                (fun _ _ red s -> red.Register (s))
                (InputInternal.directLeaf Ranvier.Dag.Hasher.string)

        Opt<string>(
            { spec with
                ArityOverride = ValueSome ArgumentArity.ExactlyOne
                CustomParser = ValueSome (InputInternal.singleTokenParser name (fun _ raw -> raw)) }
        )

    /// Creates an optional UTF-16 string option defaulting to <c>None</c> when omitted.
    static member stringOption(name: string) : Opt<string option> =
        let spec =
            InputInternal.baseOptSpec
                name
                InputValueKind.String
                false
                (fun opt ->
                    match opt with
                    | Some s when not (String.IsNullOrWhiteSpace s) -> ValueSome s
                    | _ -> ValueNone)
                (fun _ _ red opt ->
                    match opt with
                    | Some s -> red.Register (s)
                    | None -> ())
                (InputInternal.directLeaf (Ranvier.Dag.Hasher.option Ranvier.Dag.Hasher.string))

        Opt<string option>(
            { spec with
                ArityOverride = ValueSome ArgumentArity.ExactlyOne
                CustomParser =
                    ValueSome (
                        Func<ArgumentResult, string option>(fun ar ->
                            if ar.Tokens.Count = 0 then
                                None
                            else
                                Some ar.Tokens[0].Value)
                    )
                Default = InputInternal.ImplicitFallback ((fun () -> None), (fun () -> ValueNone)) }
        )

    /// Creates a multi-value string list option accepting multiple tokens per flag and repeated flags, defaulting to <c>[]</c>.
    static member strings(name: string) : Opt<string list> =
        let spec =
            InputInternal.baseOptSpec
                name
                (InputValueKind.ValueList InputValueKind.String)
                false
                (fun (xs: string list) -> ValueSome (String.Join (", ", xs :> seq<string>)))
                (fun _ _ red (xs: string list) -> red.RegisterMany (xs))
                (InputInternal.directLeaf (Ranvier.Dag.Hasher.list Ranvier.Dag.Hasher.string))

        Opt<string list>(
            { spec with
                ArityOverride = ValueSome ArgumentArity.ZeroOrMore
                AllowMultiplePerToken = true
                CustomParser = ValueSome (Func<ArgumentResult, string list>(fun ar -> [ for tok in ar.Tokens -> tok.Value ]))
                Default = InputInternal.ImplicitFallback ((fun () -> []), (fun () -> ValueNone)) }
        )

    /// Creates a required-or-defaulted 32-bit signed integer option parsed under invariant culture.
    static member int(name: string) : Opt<int> =
        let spec =
            InputInternal.baseOptSpec
                name
                InputValueKind.Integer
                true
                (fun (n: int) -> ValueSome (n.ToString (CultureInfo.InvariantCulture)))
                (fun _ _ _ _ -> ())
                (InputInternal.directLeaf Ranvier.Dag.Hasher.int)

        Opt<int>(
            { spec with
                ArityOverride = ValueSome ArgumentArity.ExactlyOne
                CustomParser =
                    ValueSome (
                        InputInternal.singleTokenParser name (fun ar raw ->
                            let mutable parsed = 0

                            if Int32.TryParse (raw, NumberStyles.Integer, CultureInfo.InvariantCulture, &parsed) then
                                parsed
                            else
                                ar.AddError ($"Cannot parse argument '{raw}' for option '{name}' as a 32-bit integer.")
                                0)
                    ) }
        )

    /// Creates an optional 32-bit signed integer option defaulting to <c>None</c> when omitted.
    static member intOption(name: string) : Opt<int option> =
        let spec =
            InputInternal.baseOptSpec
                name
                InputValueKind.Integer
                false
                (fun (opt: int option) ->
                    match opt with
                    | Some n -> ValueSome (n.ToString (CultureInfo.InvariantCulture))
                    | None -> ValueNone)
                (fun _ _ _ _ -> ())
                (InputInternal.directLeaf (Ranvier.Dag.Hasher.option Ranvier.Dag.Hasher.int))

        Opt<int option>(
            { spec with
                ArityOverride = ValueSome ArgumentArity.ExactlyOne
                CustomParser =
                    ValueSome (
                        Func<ArgumentResult, int option>(fun ar ->
                            if ar.Tokens.Count = 0 then
                                None
                            else
                                let raw = ar.Tokens[0].Value
                                let mutable parsed = 0

                                if Int32.TryParse (raw, NumberStyles.Integer, CultureInfo.InvariantCulture, &parsed) then
                                    Some parsed
                                else
                                    ar.AddError ($"Cannot parse argument '{raw}' for option '{name}' as a 32-bit integer.")

                                    None)
                    )
                Default = InputInternal.ImplicitFallback ((fun () -> None), (fun () -> ValueNone)) }
        )

    /// Creates a required-or-defaulted 64-bit signed integer option parsed under invariant culture.
    static member int64(name: string) : Opt<int64> =
        let spec =
            InputInternal.baseOptSpec
                name
                InputValueKind.Integer
                true
                (fun (n: int64) -> ValueSome (n.ToString (CultureInfo.InvariantCulture)))
                (fun _ _ _ _ -> ())
                (InputInternal.directLeaf Ranvier.Dag.Hasher.int64)

        Opt<int64>(
            { spec with
                ArityOverride = ValueSome ArgumentArity.ExactlyOne
                CustomParser =
                    ValueSome (
                        InputInternal.singleTokenParser name (fun ar raw ->
                            let mutable parsed = 0L

                            if Int64.TryParse (raw, NumberStyles.Integer, CultureInfo.InvariantCulture, &parsed) then
                                parsed
                            else
                                ar.AddError ($"Cannot parse argument '{raw}' for option '{name}' as a 64-bit integer.")
                                0L)
                    ) }
        )

    /// Creates a required-or-defaulted double-precision floating-point option parsed under invariant culture.
    static member float(name: string) : Opt<float> =
        let spec =
            InputInternal.baseOptSpec
                name
                InputValueKind.Number
                true
                (fun (x: float) -> ValueSome (x.ToString ("G", CultureInfo.InvariantCulture)))
                (fun _ _ _ _ -> ())
                (InputInternal.directLeaf Ranvier.Dag.Hasher.double)

        Opt<float>(
            { spec with
                ArityOverride = ValueSome ArgumentArity.ExactlyOne
                CustomParser =
                    ValueSome (
                        InputInternal.singleTokenParser name (fun ar raw ->
                            let mutable parsed = 0.0

                            if Double.TryParse (raw, NumberStyles.Float, CultureInfo.InvariantCulture, &parsed) then
                                parsed
                            else
                                ar.AddError ($"Cannot parse argument '{raw}' for option '{name}' as a floating-point number.")

                                0.0)
                    ) }
        )

    /// Creates a required-or-defaulted file path option producing a <see cref="T:System.IO.FileInfo"/>.
    static member file(name: string) : Opt<FileInfo> =
        let spec =
            InputInternal.baseOptSpec
                name
                InputValueKind.File
                true
                (fun (f: FileInfo) ->
                    if isNull (box f) then
                        ValueNone
                    else
                        ValueSome (f.ToString ()))
                (fun _ _ red (f: FileInfo) ->
                    if not (isNull (box f)) then
                        red.Register (f.FullName))
                (InputInternal.projectedLeaf (fun _ _ (f: FileInfo) -> if isNull (box f) then null else f.FullName) Ranvier.Dag.Hasher.string)

        Opt<FileInfo>(
            { spec with
                ArityOverride = ValueSome ArgumentArity.ExactlyOne
                CustomParser =
                    ValueSome (
                        InputInternal.singleTokenParser name (fun ar raw ->
                            if String.IsNullOrWhiteSpace raw then
                                ar.AddError ($"File path for option '{name}' must not be empty.")
                                Unchecked.defaultof<FileInfo>
                            else
                                try
                                    FileInfo (raw)
                                with ex ->
                                    ar.AddError ($"Invalid file path '{raw}' for option '{name}': {ex.Message}")
                                    Unchecked.defaultof<FileInfo>)
                    ) }
        )

    /// Creates a required-or-defaulted directory path option producing a <see cref="T:System.IO.DirectoryInfo"/>.
    static member dir(name: string) : Opt<DirectoryInfo> =
        let spec =
            InputInternal.baseOptSpec
                name
                InputValueKind.Directory
                true
                (fun (d: DirectoryInfo) ->
                    if isNull (box d) then
                        ValueNone
                    else
                        ValueSome (d.ToString ()))
                (fun _ _ red (d: DirectoryInfo) ->
                    if not (isNull (box d)) then
                        red.Register (d.FullName))
                (InputInternal.projectedLeaf (fun _ _ (d: DirectoryInfo) -> if isNull (box d) then null else d.FullName) Ranvier.Dag.Hasher.string)

        Opt<DirectoryInfo>(
            { spec with
                ArityOverride = ValueSome ArgumentArity.ExactlyOne
                CustomParser =
                    ValueSome (
                        InputInternal.singleTokenParser name (fun ar raw ->
                            if String.IsNullOrWhiteSpace raw then
                                ar.AddError ($"Directory path for option '{name}' must not be empty.")
                                Unchecked.defaultof<DirectoryInfo>
                            else
                                try
                                    DirectoryInfo (raw)
                                with ex ->
                                    ar.AddError ($"Invalid directory path '{raw}' for option '{name}': {ex.Message}")
                                    Unchecked.defaultof<DirectoryInfo>)
                    ) }
        )

    static member private createChoices (comparison: StringComparison) (name: string) (choices: seq<string * 'T>) : Opt<'T> =
        let itemsArr, keysArr, completions = InputInternal.prepareChoices (nameof choices) choices

        let formatChoicePreview (value: 'T) : string voption =
            match InputInternal.tryFindKeyByValue itemsArr value with
            | ValueSome key -> ValueSome key
            | ValueNone -> InputInternal.formatBoxedPreview value

        let projectChoice (opt: Option<'T>) (pr: ParseResult) (value: 'T) : string option =
            let sr = pr.GetResult (opt :> Symbol)

            if not (isNull sr) && sr.Tokens.Count > 0 then
                let raw = sr.Tokens[0].Value

                match InputInternal.tryMatchChoice itemsArr comparison raw with
                | ValueSome (struct (canonicalKey, _)) -> Some canonicalKey
                | ValueNone -> Some raw
            else
                match InputInternal.tryFindKeyByValue itemsArr value with
                | ValueSome canonicalKey -> Some canonicalKey
                | ValueNone -> None

        let spec =
            InputInternal.baseOptSpec
                name
                (InputValueKind.Choice keysArr)
                true
                formatChoicePreview
                InputInternal.registerTokensOrBoxed
                (InputInternal.projectedLeaf projectChoice (Ranvier.Dag.Hasher.option Ranvier.Dag.Hasher.string))

        Opt<'T>(
            { spec with
                Choices = keysArr
                ArityOverride = ValueSome ArgumentArity.ExactlyOne
                CompletionItems = ValueSome completions
                CustomParser =
                    ValueSome (
                        InputInternal.singleTokenParser name (fun ar raw ->
                            match InputInternal.tryMatchChoice itemsArr comparison raw with
                            | ValueSome (struct (_, matched)) -> matched
                            | ValueNone ->
                                ar.AddError (InputInternal.formatChoicesError keysArr raw)
                                Unchecked.defaultof<'T>)
                    ) }
        )

    /// Creates an option restricted ordinally to a closed table of string tokens mapped to typed values.
    static member choices (name: string) (choices: seq<string * 'T>) : Opt<'T> =
        Opt.createChoices StringComparison.Ordinal name choices

    /// Creates an option restricted case-insensitively to a closed table of string tokens mapped to typed values.
    static member choicesIgnoreCase (name: string) (choices: seq<string * 'T>) : Opt<'T> =
        Opt.createChoices StringComparison.OrdinalIgnoreCase name choices

    /// Creates a multi-value option mapping zero or more choice tokens (across single or repeated flags) into a typed list.
    static member manyChoices (name: string) (choices: seq<string * 'T>) : Opt<'T list> =
        let itemsArr, keysArr, completions = InputInternal.prepareChoices (nameof choices) choices

        let formatListPreview (values: 'T list) : string voption =
            let mapped =
                [| for v in values ->
                       match InputInternal.tryFindKeyByValue itemsArr v with
                       | ValueSome k -> k
                       | ValueNone -> "<item>" |]

            ValueSome (String.Join (", ", mapped))

        let projectChoiceList (opt: Option<'T list>) (pr: ParseResult) (values: 'T list) : string list =
            let sr = pr.GetResult (opt :> Symbol)

            if not (isNull sr) && sr.Tokens.Count > 0 then
                [ for tok in sr.Tokens ->
                      match InputInternal.tryMatchChoice itemsArr StringComparison.Ordinal tok.Value with
                      | ValueSome (struct (canonicalKey, _)) -> canonicalKey
                      | ValueNone -> tok.Value ]
            else
                [ for v in values ->
                      match InputInternal.tryFindKeyByValue itemsArr v with
                      | ValueSome canonicalKey -> canonicalKey
                      | ValueNone -> "" ]

        let spec =
            InputInternal.baseOptSpec
                name
                (InputValueKind.ValueList (InputValueKind.Choice keysArr))
                false
                formatListPreview
                InputInternal.registerTokensOrBoxed
                (InputInternal.projectedLeaf projectChoiceList (Ranvier.Dag.Hasher.list Ranvier.Dag.Hasher.string))

        Opt<'T list>(
            { spec with
                Choices = keysArr
                ArityOverride = ValueSome ArgumentArity.ZeroOrMore
                AllowMultiplePerToken = true
                CompletionItems = ValueSome completions
                CustomParser =
                    ValueSome (
                        Func<ArgumentResult, 'T list>(fun ar ->
                            let acc = ResizeArray<'T>(ar.Tokens.Count)

                            for tok in ar.Tokens do
                                match InputInternal.tryMatchChoice itemsArr StringComparison.Ordinal tok.Value with
                                | ValueSome (struct (_, matched)) -> acc.Add (matched)
                                | ValueNone -> ar.AddError (InputInternal.formatChoicesError keysArr tok.Value)

                            List.ofSeq acc)
                    )
                Default = InputInternal.ImplicitFallback ((fun () -> []), (fun () -> ValueNone)) }
        )

    /// Creates a custom-parsed option with explicit schema type label and <c>Result</c>-based parser function.
    static member parse (name: string) (typeName: string) (tryParse: string -> Result<'T, string>) : Opt<'T> =
        InputInternal.requireNonEmptyName (nameof typeName) typeName

        if isNull (box tryParse) then
            raise (ArgumentNullException (nameof tryParse))

        let projectRawToken (opt: Option<'T>) (pr: ParseResult) (_value: 'T) : string option =
            let sr = pr.GetResult (opt :> Symbol)

            if not (isNull sr) && sr.Tokens.Count > 0 then
                Some sr.Tokens[0].Value
            else
                None

        let spec =
            InputInternal.baseOptSpec
                name
                (InputValueKind.Custom typeName)
                true
                InputInternal.formatBoxedPreview
                InputInternal.registerTokensOrBoxed
                (InputInternal.projectedLeaf projectRawToken (Ranvier.Dag.Hasher.option Ranvier.Dag.Hasher.string))

        Opt<'T>(
            { spec with
                HelpName = ValueSome typeName
                ArityOverride = ValueSome ArgumentArity.ExactlyOne
                CustomParser =
                    ValueSome (
                        InputInternal.singleTokenParser name (fun ar raw ->
                            match tryParse raw with
                            | Ok parsed -> parsed
                            | Error msg ->
                                ar.AddError (msg)
                                Unchecked.defaultof<'T>)
                    ) }
        )

    /// Wraps a caller-constructed <see cref="T:System.CommandLine.Option`1"/> with explicit schema classification and <see cref="T:Ranvier.Dag.IHasher`1"/> policy.
    static member raw (kind: InputValueKind) (hasher: Ranvier.Dag.IHasher<'T>) (option: Option<'T>) : Opt<'T> =
        if isNull (box hasher) then
            raise (ArgumentNullException (nameof hasher))

        if isNull (box option) then
            raise (ArgumentNullException (nameof option))

        let spec =
            InputInternal.baseOptSpec
                option.Name
                kind
                false
                InputInternal.formatBoxedPreview
                InputInternal.registerTokensOrBoxed
                (InputInternal.directLeaf (Ranvier.Dag.Hasher.nullable hasher))

        Opt<'T>({ spec with RawSource = ValueSome option; ModifiedFromRaw = false })

    /// Adds a single short or long alias (for example, <c>"-q"</c>) to an option.
    static member alias (alias: string) (opt: Opt<'T>) : Opt<'T> =
        InputInternal.requireNonEmptyName (nameof alias) alias

        if isNull (box opt) then
            raise (ArgumentNullException (nameof opt))

        let s = opt.Spec

        Opt<'T>({ s with ModifiedFromRaw = true; Aliases = s.Aliases @ [ alias ] })

    /// Adds multiple short or long aliases to an option.
    static member aliases (aliases: seq<string>) (opt: Opt<'T>) : Opt<'T> =
        if isNull (box aliases) then
            raise (ArgumentNullException (nameof aliases))

        if isNull (box opt) then
            raise (ArgumentNullException (nameof opt))

        let extra = ResizeArray<string>()

        for a in aliases do
            InputInternal.requireNonEmptyName (nameof aliases) a
            extra.Add (a)

        let s = opt.Spec

        Opt<'T>({ s with ModifiedFromRaw = true; Aliases = s.Aliases @ List.ofSeq extra })

    /// Sets the help and schema description text of an option.
    static member description (text: string) (opt: Opt<'T>) : Opt<'T> =
        if isNull text then
            raise (ArgumentNullException (nameof text))

        if isNull (box opt) then
            raise (ArgumentNullException (nameof opt))

        let s = opt.Spec

        Opt<'T>({ s with ModifiedFromRaw = true; Description = ValueSome text })

    /// Sets the placeholder value label rendered in help output for an option.
    static member helpName (name: string) (opt: Opt<'T>) : Opt<'T> =
        InputInternal.requireNonEmptyName (nameof name) name

        if isNull (box opt) then
            raise (ArgumentNullException (nameof opt))

        let s = opt.Spec

        Opt<'T>({ s with ModifiedFromRaw = true; HelpName = ValueSome name })

    /// Configures a fallback default value used whenever the option is omitted on the command line.
    static member def (value: 'T) (opt: Opt<'T>) : Opt<'T> =
        if isNull (box opt) then
            raise (ArgumentNullException (nameof opt))

        let s = opt.Spec

        Opt<'T>(
            { s with
                ModifiedFromRaw = true
                ExplicitlyRequired = false
                Default = InputInternal.ExplicitDefault ((fun () -> value), (fun () -> s.FormatValuePreview value)) }
        )

    /// Lazily resolves a fallback default for an optional string option from a custom environment reader on each parse.
    static member defFromEnv(envReader: string -> string option) : string -> Opt<string option> -> Opt<string option> =
        if isNull (box envReader) then
            raise (ArgumentNullException (nameof envReader))

        fun (envVar: string) (opt: Opt<string option>) ->
            InputInternal.requireNonEmptyName (nameof envVar) envVar

            if isNull (box opt) then
                raise (ArgumentNullException (nameof opt))

            let readNormalized () : string option =
                match envReader envVar with
                | Some v when not (String.IsNullOrWhiteSpace v) -> Some v
                | _ -> None

            let preview () : string voption =
                match readNormalized () with
                | Some v -> ValueSome v
                | None -> ValueNone

            let s = opt.Spec

            Opt<string option>(
                { s with
                    ModifiedFromRaw = true
                    ExplicitlyRequired = false
                    Default = InputInternal.ExplicitDefault (readNormalized, preview) }
            )

    /// Lazily resolves a fallback default for an optional string option from a process environment variable on each parse.
    static member defFromEnv(envVar: string) : Opt<string option> -> Opt<string option> =
        InputInternal.requireNonEmptyName (nameof envVar) envVar
        Opt.defFromEnv AmbientEnvReader.read envVar

    /// Marks an option as explicitly required on the command line even if a default was configured.
    static member required(opt: Opt<'T>) : Opt<'T> =
        if isNull (box opt) then
            raise (ArgumentNullException (nameof opt))

        let s = opt.Spec

        Opt<'T>({ s with ModifiedFromRaw = true; ExplicitlyRequired = true; Default = InputInternal.NoDefault })

    /// Marks an option recursive so subcommands inherit it from an ancestor command.
    static member recursive(opt: Opt<'T>) : Opt<'T> =
        if isNull (box opt) then
            raise (ArgumentNullException (nameof opt))

        let s = opt.Spec

        Opt<'T>({ s with ModifiedFromRaw = true; Recursive = true })

    /// Hides an option from standard CLI help output.
    static member hidden(opt: Opt<'T>) : Opt<'T> =
        if isNull (box opt) then
            raise (ArgumentNullException (nameof opt))

        let s = opt.Spec

        Opt<'T>({ s with ModifiedFromRaw = true; Hidden = true })

    /// Marks an option sensitive so non-blank values register in the invocation <see cref="T:Ranvier.Build.Redactor"/> and defaults mask as <c>***</c>.
    static member sensitive(opt: Opt<'T>) : Opt<'T> =
        if isNull (box opt) then
            raise (ArgumentNullException (nameof opt))

        let s = opt.Spec

        Opt<'T>({ s with ModifiedFromRaw = true; IsSensitive = true })

    /// Sets the <see cref="T:Ranvier.Dag.InputDurability"/> tier used when staging this option into a <see cref="T:Ranvier.Dag.Snapshot"/>.
    static member durability (durability: Ranvier.Dag.InputDurability) (opt: Opt<'T>) : Opt<'T> =
        if isNull (box opt) then
            raise (ArgumentNullException (nameof opt))

        let s = opt.Spec

        Opt<'T>({ s with ModifiedFromRaw = true; Durability = durability })

    /// Appends a typed validation rule checked during <c>System.CommandLine</c> parsing when conversion succeeds.
    static member validate (validator: 'T -> Result<unit, string>) (opt: Opt<'T>) : Opt<'T> =
        if isNull (box validator) then
            raise (ArgumentNullException (nameof validator))

        if isNull (box opt) then
            raise (ArgumentNullException (nameof opt))

        let s = opt.Spec

        Opt<'T>({ s with ModifiedFromRaw = true; Validators = s.Validators @ [ validator ] })

/// Reflection-free constructors and modifiers for typed CLI positional <see cref="T:Ranvier.Build.Arg`1"/> arguments.
[<RequireQualifiedAccess>]
module Arg =
    /// Creates a required-or-defaulted positional UTF-16 string argument.
    let string (name: string) : Arg<string> =
        let spec =
            InputInternal.baseArgSpec
                name
                InputValueKind.String
                (fun s -> if isNull s then ValueNone else ValueSome s)
                (fun _ _ red s -> red.Register (s))
                (InputInternal.directLeaf Ranvier.Dag.Hasher.string)

        Arg<string>(
            { spec with
                ArityOverride = ValueSome ArgumentArity.ExactlyOne
                CustomParser = ValueSome (InputInternal.singleTokenParser name (fun _ raw -> raw)) }
        )

    /// Creates an optional positional UTF-16 string argument defaulting to <c>None</c> when omitted.
    let stringOption (name: string) : Arg<string option> =
        let spec =
            InputInternal.baseArgSpec
                name
                InputValueKind.String
                (fun opt ->
                    match opt with
                    | Some s when not (String.IsNullOrWhiteSpace s) -> ValueSome s
                    | _ -> ValueNone)
                (fun _ _ red opt ->
                    match opt with
                    | Some s -> red.Register (s)
                    | None -> ())
                (InputInternal.directLeaf (Ranvier.Dag.Hasher.option Ranvier.Dag.Hasher.string))

        Arg<string option>(
            { spec with
                ArityOverride = ValueSome ArgumentArity.ZeroOrOne
                CustomParser =
                    ValueSome (
                        Func<ArgumentResult, string option>(fun ar ->
                            if ar.Tokens.Count = 0 then
                                None
                            else
                                Some ar.Tokens[0].Value)
                    )
                Default = InputInternal.ImplicitFallback ((fun () -> None), (fun () -> ValueNone)) }
        )

    /// Creates a zero-or-more positional string list argument defaulting to <c>[]</c>.
    let strings (name: string) : Arg<string list> =
        let spec =
            InputInternal.baseArgSpec
                name
                (InputValueKind.ValueList InputValueKind.String)
                (fun (xs: string list) -> ValueSome (String.Join (", ", xs :> seq<string>)))
                (fun _ _ red (xs: string list) -> red.RegisterMany (xs))
                (InputInternal.directLeaf (Ranvier.Dag.Hasher.list Ranvier.Dag.Hasher.string))

        Arg<string list>(
            { spec with
                ArityOverride = ValueSome ArgumentArity.ZeroOrMore
                CustomParser = ValueSome (Func<ArgumentResult, string list>(fun ar -> [ for tok in ar.Tokens -> tok.Value ]))
                Default = InputInternal.ImplicitFallback ((fun () -> []), (fun () -> ValueNone)) }
        )

    /// Creates a required-or-defaulted positional 32-bit signed integer argument parsed under invariant culture.
    let int (name: string) : Arg<int> =
        let spec =
            InputInternal.baseArgSpec
                name
                InputValueKind.Integer
                (fun (n: int) -> ValueSome (n.ToString (CultureInfo.InvariantCulture)))
                (fun _ _ _ _ -> ())
                (InputInternal.directLeaf Ranvier.Dag.Hasher.int)

        Arg<int>(
            { spec with
                ArityOverride = ValueSome ArgumentArity.ExactlyOne
                CustomParser =
                    ValueSome (
                        InputInternal.singleTokenParser name (fun ar raw ->
                            let mutable parsed = 0

                            if Int32.TryParse (raw, NumberStyles.Integer, CultureInfo.InvariantCulture, &parsed) then
                                parsed
                            else
                                ar.AddError ($"Cannot parse argument '{raw}' for '{name}' as a 32-bit integer.")
                                0)
                    ) }
        )

    /// Creates a required-or-defaulted positional file path argument producing a <see cref="T:System.IO.FileInfo"/>.
    let file (name: string) : Arg<FileInfo> =
        let spec =
            InputInternal.baseArgSpec
                name
                InputValueKind.File
                (fun (f: FileInfo) ->
                    if isNull (box f) then
                        ValueNone
                    else
                        ValueSome (f.ToString ()))
                (fun _ _ red (f: FileInfo) ->
                    if not (isNull (box f)) then
                        red.Register (f.FullName))
                (InputInternal.projectedLeaf (fun _ _ (f: FileInfo) -> if isNull (box f) then null else f.FullName) Ranvier.Dag.Hasher.string)

        Arg<FileInfo>(
            { spec with
                ArityOverride = ValueSome ArgumentArity.ExactlyOne
                AcceptLegalPaths = true
                CustomParser =
                    ValueSome (
                        InputInternal.singleTokenParser name (fun ar raw ->
                            if String.IsNullOrWhiteSpace raw then
                                ar.AddError ($"File path for argument '{name}' must not be empty.")
                                Unchecked.defaultof<FileInfo>
                            else
                                try
                                    FileInfo (raw)
                                with ex ->
                                    ar.AddError ($"Invalid file path '{raw}' for argument '{name}': {ex.Message}")
                                    Unchecked.defaultof<FileInfo>)
                    ) }
        )

    /// Creates a required-or-defaulted positional directory path argument producing a <see cref="T:System.IO.DirectoryInfo"/>.
    let dir (name: string) : Arg<DirectoryInfo> =
        let spec =
            InputInternal.baseArgSpec
                name
                InputValueKind.Directory
                (fun (d: DirectoryInfo) ->
                    if isNull (box d) then
                        ValueNone
                    else
                        ValueSome (d.ToString ()))
                (fun _ _ red (d: DirectoryInfo) ->
                    if not (isNull (box d)) then
                        red.Register (d.FullName))
                (InputInternal.projectedLeaf (fun _ _ (d: DirectoryInfo) -> if isNull (box d) then null else d.FullName) Ranvier.Dag.Hasher.string)

        Arg<DirectoryInfo>(
            { spec with
                ArityOverride = ValueSome ArgumentArity.ExactlyOne
                AcceptLegalPaths = true
                CustomParser =
                    ValueSome (
                        InputInternal.singleTokenParser name (fun ar raw ->
                            if String.IsNullOrWhiteSpace raw then
                                ar.AddError ($"Directory path for argument '{name}' must not be empty.")
                                Unchecked.defaultof<DirectoryInfo>
                            else
                                try
                                    DirectoryInfo (raw)
                                with ex ->
                                    ar.AddError ($"Invalid directory path '{raw}' for argument '{name}': {ex.Message}")
                                    Unchecked.defaultof<DirectoryInfo>)
                    ) }
        )

    /// Creates a positional argument restricted ordinally to a closed table of string tokens mapped to typed values.
    let choices (name: string) (choices: seq<string * 'T>) : Arg<'T> =
        let itemsArr, keysArr, completions = InputInternal.prepareChoices (nameof choices) choices

        let formatChoicePreview (value: 'T) : string voption =
            match InputInternal.tryFindKeyByValue itemsArr value with
            | ValueSome key -> ValueSome key
            | ValueNone -> InputInternal.formatBoxedPreview value

        let projectChoice (arg: Argument<'T>) (pr: ParseResult) (value: 'T) : string option =
            let sr = pr.GetResult (arg :> Symbol)

            if not (isNull sr) && sr.Tokens.Count > 0 then
                let raw = sr.Tokens[0].Value

                match InputInternal.tryMatchChoice itemsArr StringComparison.Ordinal raw with
                | ValueSome (struct (canonicalKey, _)) -> Some canonicalKey
                | ValueNone -> Some raw
            else
                match InputInternal.tryFindKeyByValue itemsArr value with
                | ValueSome canonicalKey -> Some canonicalKey
                | ValueNone -> None

        let spec =
            InputInternal.baseArgSpec
                name
                (InputValueKind.Choice keysArr)
                formatChoicePreview
                InputInternal.registerTokensOrBoxed
                (InputInternal.projectedLeaf projectChoice (Ranvier.Dag.Hasher.option Ranvier.Dag.Hasher.string))

        Arg<'T>(
            { spec with
                Choices = keysArr
                ArityOverride = ValueSome ArgumentArity.ExactlyOne
                CompletionItems = ValueSome completions
                CustomParser =
                    ValueSome (
                        InputInternal.singleTokenParser name (fun ar raw ->
                            match InputInternal.tryMatchChoice itemsArr StringComparison.Ordinal raw with
                            | ValueSome (struct (_, matched)) -> matched
                            | ValueNone ->
                                ar.AddError (InputInternal.formatChoicesError keysArr raw)
                                Unchecked.defaultof<'T>)
                    ) }
        )

    /// Creates a custom-parsed positional argument with explicit schema type label and <c>Result</c>-based parser function.
    let parse (name: string) (typeName: string) (tryParse: string -> Result<'T, string>) : Arg<'T> =
        InputInternal.requireNonEmptyName (nameof typeName) typeName

        if isNull (box tryParse) then
            raise (ArgumentNullException (nameof tryParse))

        let projectRawToken (arg: Argument<'T>) (pr: ParseResult) (_value: 'T) : string option =
            let sr = pr.GetResult (arg :> Symbol)

            if not (isNull sr) && sr.Tokens.Count > 0 then
                Some sr.Tokens[0].Value
            else
                None

        let spec =
            InputInternal.baseArgSpec
                name
                (InputValueKind.Custom typeName)
                InputInternal.formatBoxedPreview
                InputInternal.registerTokensOrBoxed
                (InputInternal.projectedLeaf projectRawToken (Ranvier.Dag.Hasher.option Ranvier.Dag.Hasher.string))

        Arg<'T>(
            { spec with
                HelpName = ValueSome typeName
                ArityOverride = ValueSome ArgumentArity.ExactlyOne
                CustomParser =
                    ValueSome (
                        InputInternal.singleTokenParser name (fun ar raw ->
                            match tryParse raw with
                            | Ok parsed -> parsed
                            | Error msg ->
                                ar.AddError (msg)
                                Unchecked.defaultof<'T>)
                    ) }
        )

    /// Wraps a caller-constructed <see cref="T:System.CommandLine.Argument`1"/> with explicit schema classification and <see cref="T:Ranvier.Dag.IHasher`1"/> policy.
    let raw (kind: InputValueKind) (hasher: Ranvier.Dag.IHasher<'T>) (argument: Argument<'T>) : Arg<'T> =
        if isNull (box hasher) then
            raise (ArgumentNullException (nameof hasher))

        if isNull (box argument) then
            raise (ArgumentNullException (nameof argument))

        let spec =
            InputInternal.baseArgSpec
                argument.Name
                kind
                InputInternal.formatBoxedPreview
                InputInternal.registerTokensOrBoxed
                (InputInternal.directLeaf (Ranvier.Dag.Hasher.nullable hasher))

        Arg<'T>({ spec with RawSource = ValueSome argument; ModifiedFromRaw = false })

    /// Sets the help and schema description text of a positional argument.
    let description (text: string) (arg: Arg<'T>) : Arg<'T> =
        if isNull text then
            raise (ArgumentNullException (nameof text))

        if isNull (box arg) then
            raise (ArgumentNullException (nameof arg))

        let s = arg.Spec

        Arg<'T>({ s with ModifiedFromRaw = true; Description = ValueSome text })

    /// Configures a fallback default value used when the positional argument is omitted.
    let def (value: 'T) (arg: Arg<'T>) : Arg<'T> =
        if isNull (box arg) then
            raise (ArgumentNullException (nameof arg))

        let s = arg.Spec

        Arg<'T>(
            { s with
                ModifiedFromRaw = true
                Default = InputInternal.ExplicitDefault ((fun () -> value), (fun () -> s.FormatValuePreview value)) }
        )

    /// Marks a positional argument sensitive so non-blank values register in the invocation <see cref="T:Ranvier.Build.Redactor"/> and defaults mask as <c>***</c>.
    let sensitive (arg: Arg<'T>) : Arg<'T> =
        if isNull (box arg) then
            raise (ArgumentNullException (nameof arg))

        let s = arg.Spec

        Arg<'T>({ s with ModifiedFromRaw = true; IsSensitive = true })

    /// Hides a positional argument from standard CLI help output.
    let hidden (arg: Arg<'T>) : Arg<'T> =
        if isNull (box arg) then
            raise (ArgumentNullException (nameof arg))

        let s = arg.Spec

        Arg<'T>({ s with ModifiedFromRaw = true; Hidden = true })

    /// Sets the <see cref="T:Ranvier.Dag.InputDurability"/> tier used when staging this positional argument into a <see cref="T:Ranvier.Dag.Snapshot"/>.
    let durability (durability: Ranvier.Dag.InputDurability) (arg: Arg<'T>) : Arg<'T> =
        if isNull (box arg) then
            raise (ArgumentNullException (nameof arg))

        let s = arg.Spec

        Arg<'T>({ s with ModifiedFromRaw = true; Durability = durability })

    /// Appends a typed validation rule checked during <c>System.CommandLine</c> parsing when conversion succeeds.
    let validate (validator: 'T -> Result<unit, string>) (arg: Arg<'T>) : Arg<'T> =
        if isNull (box validator) then
            raise (ArgumentNullException (nameof validator))

        if isNull (box arg) then
            raise (ArgumentNullException (nameof arg))

        let s = arg.Spec

        Arg<'T>({ s with ModifiedFromRaw = true; Validators = s.Validators @ [ validator ] })

[<Sealed>]
type private PureInput<'T>(value: 'T) =
    inherit Input<'T>()
    override _.Symbols = []

    override _.Read(parseResult, redactor) =
        if isNull (box parseResult) then
            raise (ArgumentNullException (nameof parseResult))

        if isNull (box redactor) then
            raise (ArgumentNullException (nameof redactor))

        value

[<Sealed>]
type private ComputedInput<'T>(symbols: RegisteredSymbol list, compute: ParseResult -> Redactor -> 'T) =
    inherit Input<'T>()
    override _.Symbols = symbols

    override _.Read(parseResult, redactor) =
        if isNull (box parseResult) then
            raise (ArgumentNullException (nameof parseResult))

        if isNull (box redactor) then
            raise (ArgumentNullException (nameof redactor))

        compute parseResult redactor

/// Applicative combinators, symbol deduplication, and <see cref="T:Ranvier.Dag.Snapshot"/> builders over <see cref="T:Ranvier.Build.Input`1"/>.
[<RequireQualifiedAccess>]
module Input =
    /// Merges multiple symbol lists into one list deduplicated by underlying <see cref="T:System.CommandLine.Symbol"/> reference identity in first-seen order.
    let unionSymbols (symbolLists: seq<RegisteredSymbol list>) : RegisteredSymbol list =
        if isNull (box symbolLists) then
            raise (ArgumentNullException (nameof symbolLists))

        let seen = HashSet<Symbol>(SymbolRefComparer.Instance)
        let acc = ResizeArray<RegisteredSymbol>()

        for group in symbolLists do
            for sym in group do
                if seen.Add (sym.Symbol) then
                    acc.Add (sym)

        List.ofSeq acc

    /// Lifts a pure constant value into an <see cref="T:Ranvier.Build.Input`1"/> with zero CLI symbols.
    let ret (value: 'T) : Input<'T> =
        PureInput<'T>(value) :> Input<'T>

    /// Projects the value of an <see cref="T:Ranvier.Build.Input`1"/> without requiring an <see cref="T:Ranvier.Dag.IHasher`1"/> on the target type.
    let map (mapping: 'T -> 'U) (source: #Input<'T>) : Input<'U> =
        if isNull (box mapping) then
            raise (ArgumentNullException (nameof mapping))

        if isNull (box source) then
            raise (ArgumentNullException (nameof source))

        let inner = source :> Input<'T>
        ComputedInput<'U>(inner.Symbols, fun pr red -> mapping (inner.Read (pr, red))) :> Input<'U>

    /// Combines two <see cref="T:Ranvier.Build.Input`1"/> readers applicatively with a binary projection function.
    let map2 (mapping: 'A -> 'B -> 'C) (first: #Input<'A>) (second: #Input<'B>) : Input<'C> =
        if isNull (box mapping) then
            raise (ArgumentNullException (nameof mapping))

        if isNull (box first) then
            raise (ArgumentNullException (nameof first))

        if isNull (box second) then
            raise (ArgumentNullException (nameof second))

        let a = first :> Input<'A>
        let b = second :> Input<'B>
        let merged = unionSymbols [ a.Symbols; b.Symbols ]

        ComputedInput<'C>(
            merged,
            fun pr red ->
                let va = a.Read (pr, red)
                let vb = b.Read (pr, red)
                mapping va vb
        )
        :> Input<'C>

    /// Combines three <see cref="T:Ranvier.Build.Input`1"/> readers applicatively with a ternary projection function.
    let map3 (mapping: 'A -> 'B -> 'C -> 'D) (first: #Input<'A>) (second: #Input<'B>) (third: #Input<'C>) : Input<'D> =
        if isNull (box mapping) then
            raise (ArgumentNullException (nameof mapping))

        if isNull (box first) then
            raise (ArgumentNullException (nameof first))

        if isNull (box second) then
            raise (ArgumentNullException (nameof second))

        if isNull (box third) then
            raise (ArgumentNullException (nameof third))

        let a = first :> Input<'A>
        let b = second :> Input<'B>
        let c = third :> Input<'C>
        let merged = unionSymbols [ a.Symbols; b.Symbols; c.Symbols ]

        ComputedInput<'D>(
            merged,
            fun pr red ->
                let va = a.Read (pr, red)
                let vb = b.Read (pr, red)
                let vc = c.Read (pr, red)
                mapping va vb vc
        )
        :> Input<'D>

    /// Pairs two <see cref="T:Ranvier.Build.Input`1"/> readers into a tuple input, deduplicating shared leaf symbols.
    let zip (first: #Input<'A>) (second: #Input<'B>) : Input<'A * 'B> =
        map2 (fun a b -> a, b) first second

    /// Evaluates a sequence of <see cref="T:Ranvier.Build.Input`1"/> readers in order, collecting their resolved values into a list.
    let sequence (inputs: seq<#Input<'T>>) : Input<'T list> =
        if isNull (box inputs) then
            raise (ArgumentNullException (nameof inputs))

        let items = [| for item in inputs -> item :> Input<'T> |]

        if items.Length = 0 then
            ret []
        else
            let merged = unionSymbols (items |> Array.map (fun i -> i.Symbols))

            ComputedInput<'T list>(merged, fun pr red -> [ for item in items -> item.Read (pr, red) ]) :> Input<'T list>

    /// Maps each element of a sequence to an <see cref="T:Ranvier.Build.Input`1"/> and collects all resolved values into a list.
    let traverse (mapping: 'A -> #Input<'B>) (items: seq<'A>) : Input<'B list> =
        if isNull (box mapping) then
            raise (ArgumentNullException (nameof mapping))

        if isNull (box items) then
            raise (ArgumentNullException (nameof items))

        let mapped = [| for x in items -> (mapping x) :> Input<'B> |]
        sequence mapped

    /// Populates an immutable <see cref="T:Ranvier.Dag.Snapshot"/> from all unique leaf symbols against a <see cref="T:System.CommandLine.ParseResult"/> and invocation <see cref="T:Ranvier.Build.Redactor"/>.
    let buildSnapshot (symbols: RegisteredSymbol list) (parseResult: ParseResult) (redactor: Redactor) : Ranvier.Dag.Snapshot =
        if isNull (box parseResult) then
            raise (ArgumentNullException (nameof parseResult))

        if isNull (box redactor) then
            raise (ArgumentNullException (nameof redactor))

        let builder = Ranvier.Dag.SnapshotBuilder ()
        let seen = HashSet<Symbol>(SymbolRefComparer.Instance)

        for sym in symbols do
            if seen.Add (sym.Symbol) then
                sym.PopulateSnapshot parseResult redactor builder

        builder.ToSnapshot ()

/// Applicative computation expression builder for composing <see cref="T:Ranvier.Build.Input`1"/> bundles via <c>let! ... and! ... return ...</c>.
[<Sealed>]
type InputBuilder() =
    /// Wraps a pure value in an <see cref="T:Ranvier.Build.Input`1"/>.
    member _.Return(value: 'T) : Input<'T> =
        Input.ret value

    /// Returns an existing <see cref="T:Ranvier.Build.Input`1"/> (including <see cref="T:Ranvier.Build.Opt`1"/> and <see cref="T:Ranvier.Build.Arg`1"/>) directly.
    member _.ReturnFrom(source: #Input<'T>) : Input<'T> =
        if isNull (box source) then
            raise (ArgumentNullException (nameof source))

        source :> Input<'T>

    /// Projects a bound <see cref="T:Ranvier.Build.Input`1"/> value into the returned expression.
    member _.BindReturn(source: #Input<'A>, mapping: 'A -> 'B) : Input<'B> =
        Input.map mapping source

    /// Merges two independent <see cref="T:Ranvier.Build.Input`1"/> sources bound with <c>let! ... and! ...</c>.
    member _.MergeSources(left: #Input<'A>, right: #Input<'B>) : Input<'A * 'B> =
        Input.zip left right

/// Provides the <c>input { ... }</c> applicative computation expression instance.
[<AutoOpen>]
module InputBuilderSyntax =
    /// Builds composite <see cref="T:Ranvier.Build.Input`1"/> readers using applicative <c>let! ... and! ... return ...</c> syntax.
    let input = InputBuilder ()
