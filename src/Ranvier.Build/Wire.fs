namespace Ranvier.Build

/// Static classification of a CLI <c>Command</c>'s execution shape.
type CommandKind =
    /// Command group mounting nested subcommands and requiring a subcommand on invocation.
    | Group
    /// Plain CLI action command executing a direct handler without build stage chrome.
    | Action
    /// Structured build pipeline command executing one or more <c>Stage</c> workflows.
    | Stages

namespace Ranvier.Build.Wire

open System
open System.Collections.Generic
open System.CommandLine
open System.IO
open System.Text
open System.Text.Json
open System.Threading
open Ranvier.Build
open Ranvier.Wire
open Ranvier.Wire.Thoth.Json.Core

/// Serializable schema descriptor for one CLI option on a command.
type OptionSchema =
    {
        /// Primary CLI flag name (for example <c>"--configuration"</c>).
        Name: string
        /// Additional flag aliases excluding <c>Name</c>.
        Aliases: string list
        /// Optional human-readable help description.
        Description: string option
        /// Schema value classification of this option.
        ValueKind: InputValueKind
        /// <c>true</c> when the option must be supplied explicitly on the command line.
        Required: bool
        /// <c>true</c> when the option is inherited recursively by subcommands.
        Recursive: bool
        /// <c>true</c> when hidden from standard <c>--help</c> output.
        Hidden: bool
        /// <c>true</c> when values are registered in the invocation <c>Redactor</c> and masked as <c>***</c>.
        Sensitive: bool
        /// Optional formatted default value preview (masked as <c>"***"</c> when <c>Sensitive</c> is <c>true</c>).
        DefaultValue: string option
        /// Allowed token choices when constrained by <c>choices</c> or <c>manyChoices</c>.
        Choices: string list
    }

/// Serializable schema descriptor for one positional CLI argument on a command.
type ArgumentSchema =
    {
        /// Positional argument name.
        Name: string
        /// Optional human-readable help description.
        Description: string option
        /// Schema value classification of this argument.
        ValueKind: InputValueKind
        /// <c>true</c> when at least one token is required and no default factory is configured.
        Required: bool
        /// <c>true</c> when the argument accepts more than one positional token.
        Multiple: bool
        /// <c>true</c> when hidden from standard <c>--help</c> output.
        Hidden: bool
        /// <c>true</c> when values are registered in the invocation <c>Redactor</c> and masked as <c>***</c>.
        Sensitive: bool
        /// Optional formatted default value preview (masked as <c>"***"</c> when <c>Sensitive</c> is <c>true</c>).
        DefaultValue: string option
        /// Allowed token choices when constrained by <c>Arg.choices</c>.
        Choices: string list
    }

/// Recursive serializable schema descriptor for a CLI command and its subcommands.
type CommandSchema =
    {
        /// Command name.
        Name: string
        /// Optional human-readable command description.
        Description: string option
        /// Command aliases excluding <c>Name</c>.
        Aliases: string list
        /// Static command execution classification (<c>"group"</c>, <c>"action"</c>, or <c>"stages"</c>).
        Kind: CommandKind
        /// CLI options registered on this command.
        Options: OptionSchema list
        /// Positional CLI arguments registered on this command.
        Arguments: ArgumentSchema list
        /// Declared top-level stage names when <c>Kind</c> is <c>Stages</c>.
        Stages: string list
        /// <c>true</c> when any stage or producer under this command uses persistent disk caching.
        HasDiskCache: bool
        /// Nested child subcommands when <c>Kind</c> is <c>Group</c> (or subcommands are attached).
        Subcommands: CommandSchema list
    }

/// Top-level <c>--schema</c> JSON document (<c>FormatVersion = 1</c>).
type SchemaDoc =
    {
        /// Schema wire format version (<c>1</c>).
        FormatVersion: int
        /// Root or target command schema tree.
        Command: CommandSchema
    }

/// Non-mutating cache readiness state reported during <c>--explain</c>.
[<RequireQualifiedAccess>]
type CacheState =
    /// Stage or producer does not use persistent disk caching and has no warm in-memory entry.
    | Uncached
    /// Validated hit already resident in <c>BuildHost.DagEngine</c> memory.
    | WarmMemory
    /// Matching persistent stamp and payload verified in <c>Ranvier.Persistence.FileStateStore</c>.
    | WarmDisk
    /// Cache entry is absent, bypassed, or invalidated and must be computed on execution.
    | ComputeRequired

/// Resolved CLI input binding entry inside an <c>ExplainDoc</c>.
type BoundInputDoc =
    {
        /// Option or argument symbol name.
        Name: string
        /// <c>true</c> for a positional argument; <c>false</c> for an option.
        IsArgument: bool
        /// <c>true</c> when the symbol is marked sensitive.
        IsSensitive: bool
        /// Formatted resolved value (masked as <c>"***"</c> when <c>IsSensitive</c> is <c>true</c>).
        Value: string option
    }

/// Dry-run explanation entry for one <c>Produce</c> rule in topological dependency order.
type ProducerExplainDoc =
    {
        /// Display name of the producer rule.
        Name: string
        /// Direct upstream producer names required by this producer.
        Requires: string list
        /// <c>true</c> when defined via <c>produceFirewall</c>.
        IsFirewall: bool
        /// <c>true</c> when persistent disk caching is enabled on this producer or its dependencies.
        HasDiskCache: bool
        /// Non-mutating cache state observed during <c>--explain</c>.
        CacheState: CacheState
    }

/// Recursive dry-run explanation entry for one <c>Stage</c> and its nested child stages.
type StageExplainDoc =
    {
        /// Display name of the stage.
        Name: string
        /// Optional stage description.
        Description: string option
        /// Non-mutating cache state observed during <c>--explain</c>.
        CacheState: CacheState
        /// Skip reason when a guard or condition skips this stage; <c>None</c> when active.
        SkippedReason: string option
        /// Direct upstream producer names bound by this stage.
        DependsOnProducers: string list
        /// Cold upstream producer names preventing static body expansion during <c>--explain</c>.
        UnexpandedProducers: string list
        /// Redacted static command lines discovered for this stage.
        Commands: string list
        /// <c>true</c> when command discovery stopped at a dynamic monadic <c>Proc</c> bind.
        CommandsTruncated: bool
        /// Configured <c>parallel'</c> concurrency (<c>Some 0</c> = processor count, <c>None</c> = sequential).
        Parallelism: int option
        /// <c>true</c> when <c>continueOnFailure</c> is active on this stage.
        ContinueOnFailure: bool
        /// Explanations of nested child stages in declaration order.
        Nested: StageExplainDoc list
    }

/// Top-level <c>--explain --json</c> document (<c>FormatVersion = 1</c>).
type ExplainDoc =
    {
        /// Explain wire format version (<c>1</c>).
        FormatVersion: int
        /// Target command name.
        CommandName: string
        /// Optional target command description.
        Description: string option
        /// Target command execution kind.
        CommandKind: CommandKind
        /// Available subcommand names when <c>CommandKind</c> is <c>Group</c>.
        Subcommands: string list
        /// Bound CLI input previews (with sensitive values masked).
        Inputs: BoundInputDoc list
        /// Required <c>Produce</c> rules and their non-mutating cache states.
        Producers: ProducerExplainDoc list
        /// Resolved stage tree explanation.
        Stages: StageExplainDoc list
    }

/// Full multi-line redacted process output capture attached to an exit-code failure in <c>RunReportDoc</c>.
type ProcCaptureDoc =
    {
        /// Process exit status code.
        ExitCode: int
        /// Full redacted UTF-8 standard output text (preserving all lines).
        Stdout: string
        /// Full redacted UTF-8 standard error text (preserving all lines).
        Stderr: string
    }

/// Structured redacted failure payload inside a <c>FailureDoc</c>.
[<RequireQualifiedAccess>]
type FailureDetail =
    /// Subprocess exited with an unaccepted status code, retaining any captured multi-line output.
    | ExitCode of cmd: string * exitCode: int * capture: ProcCaptureDoc option
    /// Subprocess failed to launch.
    | StartFailed of cmd: string * message: string
    /// Command, step, or stage exceeded its configured execution time budget.
    | TimedOut of label: string * budgetMs: float
    /// Subprocess output failed <c>WireCodec</c> decoding.
    | DecodeError of cmd: string * message: string * rawStdout: string
    /// Explicit failure reported via <c>Proc.fail</c> or <c>failIfSkipped</c>.
    | Reported of message: string
    /// Unhandled exception message captured from a step or stage.
    | Exception of message: string

/// Redacted failure record attributed to a stage inside <c>RunReportDoc</c>.
type FailureDoc =
    {
        /// Name of the stage where the failure was recorded.
        Stage: string
        /// <c>true</c> when the failure propagated to fail its parent scope; <c>false</c> under <c>continueOnFailure</c>.
        Propagates: bool
        /// Structured redacted failure classification and multi-line evidence.
        Detail: FailureDetail
    }

/// Recursive execution report for a single stage scope inside <c>RunReportDoc</c>.
type StageReportDoc =
    {
        /// Stage display name.
        Name: string
        /// Terminal stage outcome (with any skip reason redacted).
        Outcome: StageOutcome
        /// <c>true</c> when failures in this stage propagate upward.
        Propagates: bool
        /// Wall-clock stage duration in milliseconds.
        ElapsedMs: float
        /// Redacted failures recorded directly on this stage scope.
        Failures: FailureDoc list
        /// Reports of nested child stages in execution order.
        Nested: StageReportDoc list
    }

/// Top-level <c>--json</c> and <c>--report</c> execution report document (<c>FormatVersion = 1</c>).
type RunReportDoc =
    {
        /// Run report wire format version (<c>1</c>).
        FormatVersion: int
        /// Process exit code (<c>0</c>, <c>1</c>, <c>2</c>, <c>130</c>, or custom action code).
        ExitCode: int
        /// Overall terminal invocation outcome.
        Outcome: StageOutcome
        /// Total wall-clock invocation duration in milliseconds.
        ElapsedMs: float
        /// Hierarchical per-stage execution reports.
        Stages: StageReportDoc list
        /// Flattened list of all stage failures recorded across the invocation.
        Failures: FailureDoc list
    }

module internal WirePrimitives =
    let private validateFormatVersion (expected: int) (getActual: 'T -> int) (docName: string) (decoder: Decoder<'T>) : Decoder<'T> =
        decoder
        |> Decode.andThen (fun doc ->
            let actual = getActual doc

            if actual = expected then
                Decode.succeed doc
            else
                Decode.fail (
                    "Unsupported "
                    + docName
                    + " formatVersion "
                    + actual.ToString (System.Globalization.CultureInfo.InvariantCulture)
                    + " (expected "
                    + expected.ToString (System.Globalization.CultureInfo.InvariantCulture)
                    + ")."
                ))

    let private onTagVariantDecoder (cases: (string * Decoder<'T>) list) : Decoder<'T> =
        let decoderMap = Map.ofList cases

        Decode.keys
        |> Decode.andThen (fun keys ->
            match keys with
            | [ tag ] ->
                match Map.tryFind tag decoderMap with
                | Some innerDecoder -> Decode.field tag innerDecoder
                | None -> Decode.fail ("Unrecognized variant tag \"" + tag + "\".")
            | other ->
                let found =
                    other
                    |> List.map (fun k -> "\"" + k + "\"")
                    |> String.concat ", "

                Decode.fail (
                    "Expected exactly one object key but found: "
                    + found
                ))

    let private onTagCase (tag: string) (encoded: IEncodable) : IEncodable =
        Encode.object [ tag, encoded ]

    let commandKindCodec: Codec<CommandKind> =
        let encode =
            function
            | CommandKind.Group -> Encode.string "group"
            | CommandKind.Action -> Encode.string "action"
            | CommandKind.Stages -> Encode.string "stages"

        let decodeString =
            Decode.string
            |> Decode.andThen (function
                | "group" -> Decode.succeed CommandKind.Group
                | "action" -> Decode.succeed CommandKind.Action
                | "stages" -> Decode.succeed CommandKind.Stages
                | unknown -> Decode.fail $"Unrecognized CommandKind '{unknown}'.")

        let variantFallback =
            onTagVariantDecoder
                [ "group",
                  Decode.unit
                  |> Decode.map (fun () -> CommandKind.Group)
                  "action",
                  Decode.unit
                  |> Decode.map (fun () -> CommandKind.Action)
                  "stages",
                  Decode.unit
                  |> Decode.map (fun () -> CommandKind.Stages) ]

        Codec.create encode (Decode.oneOf [ decodeString; variantFallback ])

    let cacheStateCodec: Codec<CacheState> =
        let encode =
            function
            | CacheState.Uncached -> Encode.string "uncached"
            | CacheState.WarmMemory -> Encode.string "warmMemory"
            | CacheState.WarmDisk -> Encode.string "warmDisk"
            | CacheState.ComputeRequired -> Encode.string "computeRequired"

        let decodeString =
            Decode.string
            |> Decode.andThen (function
                | "uncached" -> Decode.succeed CacheState.Uncached
                | "warmMemory" -> Decode.succeed CacheState.WarmMemory
                | "warmDisk" -> Decode.succeed CacheState.WarmDisk
                | "computeRequired" -> Decode.succeed CacheState.ComputeRequired
                | unknown -> Decode.fail $"Unrecognized CacheState '{unknown}'.")

        let variantFallback =
            onTagVariantDecoder
                [ "uncached",
                  Decode.unit
                  |> Decode.map (fun () -> CacheState.Uncached)
                  "warmMemory",
                  Decode.unit
                  |> Decode.map (fun () -> CacheState.WarmMemory)
                  "warmDisk",
                  Decode.unit
                  |> Decode.map (fun () -> CacheState.WarmDisk)
                  "computeRequired",
                  Decode.unit
                  |> Decode.map (fun () -> CacheState.ComputeRequired) ]

        Codec.create encode (Decode.oneOf [ decodeString; variantFallback ])

    let inputValueKindCodec: Codec<InputValueKind> =
        Codec.fix (fun self ->
            let encode =
                function
                | InputValueKind.Boolean -> onTagCase "boolean" Encode.nil
                | InputValueKind.String -> onTagCase "string" Encode.nil
                | InputValueKind.Integer -> onTagCase "integer" Encode.nil
                | InputValueKind.Number -> onTagCase "number" Encode.nil
                | InputValueKind.File -> onTagCase "file" Encode.nil
                | InputValueKind.Directory -> onTagCase "directory" Encode.nil
                | InputValueKind.Choice items -> onTagCase "choice" (Encode.array (Array.map Encode.string items))
                | InputValueKind.ValueList inner -> onTagCase "list" (self.Encoder inner)
                | InputValueKind.Custom label -> onTagCase "custom" (Encode.string label)

            let decode =
                onTagVariantDecoder
                    [ "boolean",
                      Decode.unit
                      |> Decode.map (fun () -> InputValueKind.Boolean)
                      "string",
                      Decode.unit
                      |> Decode.map (fun () -> InputValueKind.String)
                      "integer",
                      Decode.unit
                      |> Decode.map (fun () -> InputValueKind.Integer)
                      "number",
                      Decode.unit
                      |> Decode.map (fun () -> InputValueKind.Number)
                      "file",
                      Decode.unit
                      |> Decode.map (fun () -> InputValueKind.File)
                      "directory",
                      Decode.unit
                      |> Decode.map (fun () -> InputValueKind.Directory)
                      "choice",
                      Decode.array Decode.string
                      |> Decode.map InputValueKind.Choice
                      "list",
                      self.Decoder
                      |> Decode.map InputValueKind.ValueList
                      "custom", Decode.string |> Decode.map InputValueKind.Custom ]

            Codec.create encode decode)

    let cacheHitSourceCodec: Codec<CacheHitSource> =
        let encode =
            function
            | MemoryCache -> onTagCase "memory" Encode.nil
            | DiskCache -> onTagCase "disk" Encode.nil

        let decode =
            onTagVariantDecoder
                [ "memory", Decode.unit |> Decode.map (fun () -> MemoryCache); "disk", Decode.unit |> Decode.map (fun () -> DiskCache) ]

        Codec.create encode decode

    let stageOutcomeCodec: Codec<StageOutcome> =
        let voptionStringCodec =
            Codec.lossyOption Codec.string
            |> Codec.map
                (function
                | Some s -> ValueSome s
                | None -> ValueNone)
                (function
                 | ValueSome s -> Some s
                 | ValueNone -> None)

        let encode =
            function
            | Succeeded -> onTagCase "succeeded" Encode.nil
            | Cached src -> onTagCase "cached" (cacheHitSourceCodec.Encoder src)
            | Skipped reason -> onTagCase "skipped" (voptionStringCodec.Encoder reason)
            | Failed -> onTagCase "failed" Encode.nil
            | Cancelled -> onTagCase "cancelled" Encode.nil

        let decode =
            onTagVariantDecoder
                [ "succeeded", Decode.unit |> Decode.map (fun () -> Succeeded)
                  "cached", cacheHitSourceCodec.Decoder |> Decode.map Cached
                  "skipped", voptionStringCodec.Decoder |> Decode.map Skipped
                  "failed", Decode.unit |> Decode.map (fun () -> Failed)
                  "cancelled", Decode.unit |> Decode.map (fun () -> Cancelled) ]

        Codec.create encode decode

    let private encodeStringList (xs: string list) : IEncodable =
        Encode.list [ for x in xs -> Encode.string x ]

    let optionSchemaInnerCodec: Codec<OptionSchema> =
        let encode (v: OptionSchema) =
            Encode.object
                [ "name", Encode.string v.Name
                  "aliases", encodeStringList v.Aliases
                  match v.Description with
                  | Some d -> "description", Encode.string d
                  | None -> ()
                  "valueKind", inputValueKindCodec.Encoder v.ValueKind
                  "required", Encode.bool v.Required
                  "recursive", Encode.bool v.Recursive
                  "hidden", Encode.bool v.Hidden
                  "sensitive", Encode.bool v.Sensitive
                  match v.DefaultValue with
                  | Some dv -> "defaultValue", Encode.string dv
                  | None -> ()
                  "choices", encodeStringList v.Choices ]

        let decode =
            Decode.object (fun get ->
                { Name = get.Required.Field "name" Decode.string
                  Aliases = get.Required.Field "aliases" (Decode.list Decode.string)
                  Description = get.Optional.Field "description" Decode.string
                  ValueKind = get.Required.Field "valueKind" inputValueKindCodec.Decoder
                  Required = get.Required.Field "required" Decode.bool
                  Recursive = get.Required.Field "recursive" Decode.bool
                  Hidden = get.Required.Field "hidden" Decode.bool
                  Sensitive = get.Required.Field "sensitive" Decode.bool
                  DefaultValue = get.Optional.Field "defaultValue" Decode.string
                  Choices = get.Required.Field "choices" (Decode.list Decode.string) })

        Codec.create encode decode

    let argumentSchemaInnerCodec: Codec<ArgumentSchema> =
        let encode (v: ArgumentSchema) =
            Encode.object
                [ "name", Encode.string v.Name
                  match v.Description with
                  | Some d -> "description", Encode.string d
                  | None -> ()
                  "valueKind", inputValueKindCodec.Encoder v.ValueKind
                  "required", Encode.bool v.Required
                  "multiple", Encode.bool v.Multiple
                  "hidden", Encode.bool v.Hidden
                  "sensitive", Encode.bool v.Sensitive
                  match v.DefaultValue with
                  | Some dv -> "defaultValue", Encode.string dv
                  | None -> ()
                  "choices", encodeStringList v.Choices ]

        let decode =
            Decode.object (fun get ->
                { Name = get.Required.Field "name" Decode.string
                  Description = get.Optional.Field "description" Decode.string
                  ValueKind = get.Required.Field "valueKind" inputValueKindCodec.Decoder
                  Required = get.Required.Field "required" Decode.bool
                  Multiple = get.Required.Field "multiple" Decode.bool
                  Hidden = get.Required.Field "hidden" Decode.bool
                  Sensitive = get.Required.Field "sensitive" Decode.bool
                  DefaultValue = get.Optional.Field "defaultValue" Decode.string
                  Choices = get.Required.Field "choices" (Decode.list Decode.string) })

        Codec.create encode decode

    let commandSchemaInnerCodec: Codec<CommandSchema> =
        Codec.fix (fun self ->
            let encode (v: CommandSchema) =
                Encode.object
                    [ "name", Encode.string v.Name
                      match v.Description with
                      | Some d -> "description", Encode.string d
                      | None -> ()
                      "aliases", encodeStringList v.Aliases
                      "kind", commandKindCodec.Encoder v.Kind
                      "options", Encode.list [ for o in v.Options -> optionSchemaInnerCodec.Encoder o ]
                      "arguments", Encode.list [ for a in v.Arguments -> argumentSchemaInnerCodec.Encoder a ]
                      "stages", encodeStringList v.Stages
                      "hasDiskCache", Encode.bool v.HasDiskCache
                      "subcommands", Encode.list [ for s in v.Subcommands -> self.Encoder s ] ]

            let decode =
                Decode.object (fun get ->
                    { Name = get.Required.Field "name" Decode.string
                      Description = get.Optional.Field "description" Decode.string
                      Aliases = get.Required.Field "aliases" (Decode.list Decode.string)
                      Kind = get.Required.Field "kind" commandKindCodec.Decoder
                      Options = get.Required.Field "options" (Decode.list optionSchemaInnerCodec.Decoder)
                      Arguments = get.Required.Field "arguments" (Decode.list argumentSchemaInnerCodec.Decoder)
                      Stages = get.Required.Field "stages" (Decode.list Decode.string)
                      HasDiskCache = get.Required.Field "hasDiskCache" Decode.bool
                      Subcommands = get.Required.Field "subcommands" (Decode.list self.Decoder) })

            Codec.create encode decode)

    let schemaDocInnerCodec: Codec<SchemaDoc> =
        let encode (v: SchemaDoc) =
            Encode.object [ "formatVersion", Encode.int v.FormatVersion; "command", commandSchemaInnerCodec.Encoder v.Command ]

        let decode =
            Decode.object (fun get ->
                { FormatVersion = get.Required.Field "formatVersion" Decode.int
                  Command = get.Required.Field "command" commandSchemaInnerCodec.Decoder })
            |> validateFormatVersion 1 _.FormatVersion "SchemaDoc"

        Codec.create encode decode

    let boundInputInnerCodec: Codec<BoundInputDoc> =
        let encode (v: BoundInputDoc) =
            Encode.object
                [ "name", Encode.string v.Name
                  "isArgument", Encode.bool v.IsArgument
                  "isSensitive", Encode.bool v.IsSensitive
                  match v.Value with
                  | Some vl -> "value", Encode.string vl
                  | None -> () ]

        let decode =
            Decode.object (fun get ->
                { Name = get.Required.Field "name" Decode.string
                  IsArgument = get.Required.Field "isArgument" Decode.bool
                  IsSensitive = get.Required.Field "isSensitive" Decode.bool
                  Value = get.Optional.Field "value" Decode.string })

        Codec.create encode decode

    let producerExplainInnerCodec: Codec<ProducerExplainDoc> =
        let encode (v: ProducerExplainDoc) =
            Encode.object
                [ "name", Encode.string v.Name
                  "requires", encodeStringList v.Requires
                  "isFirewall", Encode.bool v.IsFirewall
                  "hasDiskCache", Encode.bool v.HasDiskCache
                  "cacheState", cacheStateCodec.Encoder v.CacheState ]

        let decode =
            Decode.object (fun get ->
                { Name = get.Required.Field "name" Decode.string
                  Requires = get.Required.Field "requires" (Decode.list Decode.string)
                  IsFirewall = get.Required.Field "isFirewall" Decode.bool
                  HasDiskCache = get.Required.Field "hasDiskCache" Decode.bool
                  CacheState = get.Required.Field "cacheState" cacheStateCodec.Decoder })

        Codec.create encode decode

    let stageExplainInnerCodec: Codec<StageExplainDoc> =
        Codec.fix (fun self ->
            let encode (v: StageExplainDoc) =
                Encode.object
                    [ "name", Encode.string v.Name
                      match v.Description with
                      | Some d -> "description", Encode.string d
                      | None -> ()
                      "cacheState", cacheStateCodec.Encoder v.CacheState
                      match v.SkippedReason with
                      | Some r -> "skippedReason", Encode.string r
                      | None -> ()
                      "dependsOnProducers", encodeStringList v.DependsOnProducers
                      "unexpandedProducers", encodeStringList v.UnexpandedProducers
                      "commands", encodeStringList v.Commands
                      "commandsTruncated", Encode.bool v.CommandsTruncated
                      match v.Parallelism with
                      | Some p -> "parallelism", Encode.int p
                      | None -> ()
                      "continueOnFailure", Encode.bool v.ContinueOnFailure
                      "nested", Encode.list [ for n in v.Nested -> self.Encoder n ] ]

            let decode =
                Decode.object (fun get ->
                    { Name = get.Required.Field "name" Decode.string
                      Description = get.Optional.Field "description" Decode.string
                      CacheState = get.Required.Field "cacheState" cacheStateCodec.Decoder
                      SkippedReason = get.Optional.Field "skippedReason" Decode.string
                      DependsOnProducers = get.Required.Field "dependsOnProducers" (Decode.list Decode.string)
                      UnexpandedProducers = get.Required.Field "unexpandedProducers" (Decode.list Decode.string)
                      Commands = get.Required.Field "commands" (Decode.list Decode.string)
                      CommandsTruncated = get.Required.Field "commandsTruncated" Decode.bool
                      Parallelism = get.Optional.Field "parallelism" Decode.int
                      ContinueOnFailure = get.Required.Field "continueOnFailure" Decode.bool
                      Nested = get.Required.Field "nested" (Decode.list self.Decoder) })

            Codec.create encode decode)

    let explainDocInnerCodec: Codec<ExplainDoc> =
        let encode (v: ExplainDoc) =
            Encode.object
                [ "formatVersion", Encode.int v.FormatVersion
                  "commandName", Encode.string v.CommandName
                  match v.Description with
                  | Some d -> "description", Encode.string d
                  | None -> ()
                  "commandKind", commandKindCodec.Encoder v.CommandKind
                  "subcommands", encodeStringList v.Subcommands
                  "inputs", Encode.list [ for i in v.Inputs -> boundInputInnerCodec.Encoder i ]
                  "producers", Encode.list [ for p in v.Producers -> producerExplainInnerCodec.Encoder p ]
                  "stages", Encode.list [ for s in v.Stages -> stageExplainInnerCodec.Encoder s ] ]

        let decode =
            Decode.object (fun get ->
                { FormatVersion = get.Required.Field "formatVersion" Decode.int
                  CommandName = get.Required.Field "commandName" Decode.string
                  Description = get.Optional.Field "description" Decode.string
                  CommandKind = get.Required.Field "commandKind" commandKindCodec.Decoder
                  Subcommands = get.Required.Field "subcommands" (Decode.list Decode.string)
                  Inputs = get.Required.Field "inputs" (Decode.list boundInputInnerCodec.Decoder)
                  Producers = get.Required.Field "producers" (Decode.list producerExplainInnerCodec.Decoder)
                  Stages = get.Required.Field "stages" (Decode.list stageExplainInnerCodec.Decoder) })
            |> validateFormatVersion 1 _.FormatVersion "ExplainDoc"

        Codec.create encode decode

    let procCaptureInnerCodec: Codec<ProcCaptureDoc> =
        let encode (v: ProcCaptureDoc) =
            Encode.object [ "exitCode", Encode.int v.ExitCode; "stdout", Encode.string v.Stdout; "stderr", Encode.string v.Stderr ]

        let decode =
            Decode.object (fun get ->
                { ExitCode = get.Required.Field "exitCode" Decode.int
                  Stdout = get.Required.Field "stdout" Decode.string
                  Stderr = get.Required.Field "stderr" Decode.string })

        Codec.create encode decode

    let failureDetailInnerCodec: Codec<FailureDetail> =
        let encode =
            function
            | FailureDetail.ExitCode (c, code, cap) ->
                onTagCase
                    "exitCode"
                    (Encode.object
                        [ "cmd", Encode.string c
                          "exitCode", Encode.int code
                          match cap with
                          | Some cp -> "capture", procCaptureInnerCodec.Encoder cp
                          | None -> () ])
            | FailureDetail.StartFailed (c, msg) -> onTagCase "startFailed" (Encode.object [ "cmd", Encode.string c; "message", Encode.string msg ])
            | FailureDetail.TimedOut (lbl, ms) -> onTagCase "timedOut" (Encode.object [ "label", Encode.string lbl; "budgetMs", Encode.float ms ])
            | FailureDetail.DecodeError (c, msg, raw) ->
                onTagCase "decodeError" (Encode.object [ "cmd", Encode.string c; "message", Encode.string msg; "rawStdout", Encode.string raw ])
            | FailureDetail.Reported msg -> onTagCase "reported" (Encode.string msg)
            | FailureDetail.Exception msg -> onTagCase "exception" (Encode.string msg)

        let decode =
            onTagVariantDecoder
                [ "exitCode",
                  Decode.object (fun get ->
                      FailureDetail.ExitCode (
                          get.Required.Field "cmd" Decode.string,
                          get.Required.Field "exitCode" Decode.int,
                          get.Optional.Field "capture" procCaptureInnerCodec.Decoder
                      ))
                  "startFailed",
                  Decode.object (fun get ->
                      FailureDetail.StartFailed (get.Required.Field "cmd" Decode.string, get.Required.Field "message" Decode.string))
                  "timedOut",
                  Decode.object (fun get ->
                      FailureDetail.TimedOut (get.Required.Field "label" Decode.string, get.Required.Field "budgetMs" Decode.float))
                  "decodeError",
                  Decode.object (fun get ->
                      FailureDetail.DecodeError (
                          get.Required.Field "cmd" Decode.string,
                          get.Required.Field "message" Decode.string,
                          get.Required.Field "rawStdout" Decode.string
                      ))
                  "reported", Decode.string |> Decode.map FailureDetail.Reported
                  "exception",
                  Decode.string
                  |> Decode.map FailureDetail.Exception ]

        Codec.create encode decode

    let failureDocInnerCodec: Codec<FailureDoc> =
        let encode (v: FailureDoc) =
            Encode.object
                [ "stage", Encode.string v.Stage
                  "propagates", Encode.bool v.Propagates
                  "detail", failureDetailInnerCodec.Encoder v.Detail ]

        let decode =
            Decode.object (fun get ->
                { Stage = get.Required.Field "stage" Decode.string
                  Propagates = get.Required.Field "propagates" Decode.bool
                  Detail = get.Required.Field "detail" failureDetailInnerCodec.Decoder })

        Codec.create encode decode

    let stageReportInnerCodec: Codec<StageReportDoc> =
        Codec.fix (fun self ->
            let encode (v: StageReportDoc) =
                Encode.object
                    [ "name", Encode.string v.Name
                      "outcome", stageOutcomeCodec.Encoder v.Outcome
                      "propagates", Encode.bool v.Propagates
                      "elapsedMs", Encode.float v.ElapsedMs
                      "failures", Encode.list [ for f in v.Failures -> failureDocInnerCodec.Encoder f ]
                      "nested", Encode.list [ for n in v.Nested -> self.Encoder n ] ]

            let decode =
                Decode.object (fun get ->
                    { Name = get.Required.Field "name" Decode.string
                      Outcome = get.Required.Field "outcome" stageOutcomeCodec.Decoder
                      Propagates = get.Required.Field "propagates" Decode.bool
                      ElapsedMs = get.Required.Field "elapsedMs" Decode.float
                      Failures = get.Required.Field "failures" (Decode.list failureDocInnerCodec.Decoder)
                      Nested = get.Required.Field "nested" (Decode.list self.Decoder) })

            Codec.create encode decode)

    let runReportDocInnerCodec: Codec<RunReportDoc> =
        let encode (v: RunReportDoc) =
            Encode.object
                [ "formatVersion", Encode.int v.FormatVersion
                  "exitCode", Encode.int v.ExitCode
                  "outcome", stageOutcomeCodec.Encoder v.Outcome
                  "elapsedMs", Encode.float v.ElapsedMs
                  "stages", Encode.list [ for s in v.Stages -> stageReportInnerCodec.Encoder s ]
                  "failures", Encode.list [ for f in v.Failures -> failureDocInnerCodec.Encoder f ] ]

        let decode =
            Decode.object (fun get ->
                { FormatVersion = get.Required.Field "formatVersion" Decode.int
                  ExitCode = get.Required.Field "exitCode" Decode.int
                  Outcome = get.Required.Field "outcome" stageOutcomeCodec.Decoder
                  ElapsedMs = get.Required.Field "elapsedMs" Decode.float
                  Stages = get.Required.Field "stages" (Decode.list stageReportInnerCodec.Decoder)
                  Failures = get.Required.Field "failures" (Decode.list failureDocInnerCodec.Decoder) })
            |> validateFormatVersion 1 _.FormatVersion "RunReportDoc"

        Codec.create encode decode

/// Helpers and wire codec for <c>OptionSchema</c>.
[<RequireQualifiedAccess>]
module OptionSchema =
    /// Bidirectional <c>WireCodec</c> for <c>OptionSchema</c>.
    let codec: WireCodec<OptionSchema> = WireCodec.ofCodec WirePrimitives.optionSchemaInnerCodec

    /// Extracts an <c>OptionSchema</c> from a <c>RegisteredSymbol</c> when it wraps a <c>System.CommandLine.Option</c>, masking non-blank sensitive defaults as <c>"***"</c>.
    let ofRegisteredSymbol (symbol: RegisteredSymbol) : OptionSchema option =
        match symbol.Symbol with
        | :? Option as opt ->
            let aliases =
                [ for a in opt.Aliases do
                      if not (String.Equals (a, opt.Name, StringComparison.Ordinal)) then
                          a ]

            let desc =
                if String.IsNullOrEmpty opt.Description then
                    None
                else
                    Some opt.Description

            let defVal =
                match symbol.DefaultPreview () with
                | ValueSome d -> Some d
                | ValueNone -> None

            Some
                { Name = opt.Name
                  Aliases = aliases
                  Description = desc
                  ValueKind = symbol.Kind
                  Required = opt.Required
                  Recursive = opt.Recursive
                  Hidden = opt.Hidden
                  Sensitive = symbol.IsSensitive
                  DefaultValue = defVal
                  Choices = List.ofArray symbol.Choices }
        | _ -> None

/// Helpers and wire codec for <c>ArgumentSchema</c>.
[<RequireQualifiedAccess>]
module ArgumentSchema =
    /// Bidirectional <c>WireCodec</c> for <c>ArgumentSchema</c>.
    let codec: WireCodec<ArgumentSchema> = WireCodec.ofCodec WirePrimitives.argumentSchemaInnerCodec

    /// Extracts an <c>ArgumentSchema</c> from a <c>RegisteredSymbol</c> when it wraps a <c>System.CommandLine.Argument</c>, masking non-blank sensitive defaults as <c>"***"</c>.
    let ofRegisteredSymbol (symbol: RegisteredSymbol) : ArgumentSchema option =
        match symbol.Symbol with
        | :? Argument as arg ->
            let desc =
                if String.IsNullOrEmpty arg.Description then
                    None
                else
                    Some arg.Description

            let defVal =
                match symbol.DefaultPreview () with
                | ValueSome d -> Some d
                | ValueNone -> None

            let isRequired =
                arg.Arity.MinimumNumberOfValues > 0
                && not arg.HasDefaultValue

            let isMultiple = arg.Arity.MaximumNumberOfValues > 1

            Some
                { Name = arg.Name
                  Description = desc
                  ValueKind = symbol.Kind
                  Required = isRequired
                  Multiple = isMultiple
                  Hidden = arg.Hidden
                  Sensitive = symbol.IsSensitive
                  DefaultValue = defVal
                  Choices = List.ofArray symbol.Choices }
        | _ -> None

/// Helpers and wire codec for <c>CommandSchema</c>.
[<RequireQualifiedAccess>]
module CommandSchema =
    /// Bidirectional <c>WireCodec</c> for <c>CommandSchema</c>.
    let codec: WireCodec<CommandSchema> = WireCodec.ofCodec WirePrimitives.commandSchemaInnerCodec

/// Constructors and wire codec for <c>SchemaDoc</c>.
[<RequireQualifiedAccess>]
module SchemaDoc =
    /// Current schema document wire format version (<c>1</c>).
    [<Literal>]
    let CurrentFormatVersion = 1

    /// Wraps a <c>CommandSchema</c> in a version-1 <c>SchemaDoc</c>.
    let create (command: CommandSchema) : SchemaDoc =
        { FormatVersion = CurrentFormatVersion; Command = command }

    /// Bidirectional <c>WireCodec</c> for <c>SchemaDoc</c>.
    let codec: WireCodec<SchemaDoc> = WireCodec.ofCodec WirePrimitives.schemaDocInnerCodec

/// Wire codec for <c>CacheState</c>.
[<RequireQualifiedAccess; CompilationRepresentation(CompilationRepresentationFlags.ModuleSuffix)>]
module CacheState =
    /// Bidirectional <c>WireCodec</c> for <c>CacheState</c>.
    let codec: WireCodec<CacheState> = WireCodec.ofCodec WirePrimitives.cacheStateCodec

/// Constructors and wire codec for <c>ExplainDoc</c>.
[<RequireQualifiedAccess>]
module ExplainDoc =
    /// Current explain document wire format version (<c>1</c>).
    [<Literal>]
    let CurrentFormatVersion = 1

    /// Constructs a version-1 <c>ExplainDoc</c> for a command explanation.
    let create
        (commandName: string)
        (description: string option)
        (commandKind: CommandKind)
        (subcommands: string list)
        (inputs: BoundInputDoc list)
        (producers: ProducerExplainDoc list)
        (stages: StageExplainDoc list)
        : ExplainDoc =
        { FormatVersion = CurrentFormatVersion
          CommandName = commandName
          Description = description
          CommandKind = commandKind
          Subcommands = subcommands
          Inputs = inputs
          Producers = producers
          Stages = stages }

    /// Bidirectional <c>WireCodec</c> for <c>ExplainDoc</c>.
    let codec: WireCodec<ExplainDoc> = WireCodec.ofCodec WirePrimitives.explainDocInnerCodec

/// Conversion helpers for <c>ProcCaptureDoc</c>.
[<RequireQualifiedAccess>]
module ProcCaptureDoc =
    /// Converts a <c>ProcCapture</c> to a <c>ProcCaptureDoc</c>, masking all registered secrets across full multi-line <c>Stdout</c> and <c>Stderr</c>.
    let ofCapture (redactor: Redactor) (capture: ProcCapture) : ProcCaptureDoc =
        if isNull (box redactor) then
            raise (ArgumentNullException (nameof redactor))

        { ExitCode = capture.ExitCode; Stdout = redactor.Mask (capture.Stdout); Stderr = redactor.Mask (capture.Stderr) }

/// Conversion helpers for <c>FailureDetail</c>.
[<RequireQualifiedAccess; CompilationRepresentation(CompilationRepresentationFlags.ModuleSuffix)>]
module FailureDetail =
    /// Converts a runtime <c>FailureKind</c> into a redacted <c>FailureDetail</c> preserving full multi-line process captures.
    let ofFailureKind (redactor: Redactor) (failure: FailureKind) : FailureDetail =
        if isNull (box redactor) then
            raise (ArgumentNullException (nameof redactor))

        match failure with
        | FailureKind.ExitCode (cmdText, code, captureOpt) ->
            let maskedCapture =
                match captureOpt with
                | ValueSome cap -> Some (ProcCaptureDoc.ofCapture redactor cap)
                | ValueNone -> None

            FailureDetail.ExitCode (redactor.Mask (cmdText), code, maskedCapture)
        | FailureKind.StartFailed (cmdText, msg) -> FailureDetail.StartFailed (redactor.Mask (cmdText), redactor.Mask (msg))
        | FailureKind.TimedOut (lbl, budget) -> FailureDetail.TimedOut (redactor.Mask (lbl), budget.TotalMilliseconds)
        | FailureKind.DecodeError (cmdText, msg, rawStdout) ->
            FailureDetail.DecodeError (redactor.Mask (cmdText), redactor.Mask (msg), redactor.Mask (rawStdout))
        | FailureKind.Reported msg -> FailureDetail.Reported (redactor.Mask (msg))
        | FailureKind.ExceptionRaised ex ->
            let rawMsg =
                if isNull ex || isNull ex.Message then
                    "Unhandled exception"
                else
                    ex.Message

            FailureDetail.Exception (redactor.Mask (rawMsg))

/// Conversion helpers and wire codec for <c>FailureDoc</c>.
[<RequireQualifiedAccess>]
module FailureDoc =
    /// Bidirectional <c>WireCodec</c> for <c>FailureDoc</c>.
    let codec: WireCodec<FailureDoc> = WireCodec.ofCodec WirePrimitives.failureDocInnerCodec

    /// Converts a runtime <c>FailureKind</c> on a stage into a redacted <c>FailureDoc</c>.
    let ofFailureKind (redactor: Redactor) (stageName: string) (propagates: bool) (failure: FailureKind) : FailureDoc =
        if isNull (box redactor) then
            raise (ArgumentNullException (nameof redactor))

        { Stage = redactor.Mask (stageName); Propagates = propagates; Detail = FailureDetail.ofFailureKind redactor failure }

/// Conversion helpers and wire codec for <c>StageReportDoc</c>.
[<RequireQualifiedAccess>]
module StageReportDoc =
    /// Bidirectional <c>WireCodec</c> for <c>StageReportDoc</c>.
    let codec: WireCodec<StageReportDoc> = WireCodec.ofCodec WirePrimitives.stageReportInnerCodec

    /// Recursively converts a <c>ScopeReport</c> tree into a redacted <c>StageReportDoc</c>.
    let rec ofScopeReport (redactor: Redactor) (report: ScopeReport) : StageReportDoc =
        if isNull (box redactor) then
            raise (ArgumentNullException (nameof redactor))

        let maskedOutcome =
            match report.Outcome with
            | Skipped (ValueSome reason) -> Skipped (ValueSome (redactor.Mask (reason)))
            | other -> other

        let directFailures =
            report.Failures
            |> List.map (FailureDoc.ofFailureKind redactor report.Name report.Propagates)

        let nestedDocs = report.Nested |> List.map (ofScopeReport redactor)

        { Name = redactor.Mask (report.Name)
          Outcome = maskedOutcome
          Propagates = report.Propagates
          ElapsedMs = report.Elapsed.TotalMilliseconds
          Failures = directFailures
          Nested = nestedDocs }

/// Constructors, conversion helpers, and wire codec for <c>RunReportDoc</c>.
[<RequireQualifiedAccess>]
module RunReportDoc =
    /// Current run report document wire format version (<c>1</c>).
    [<Literal>]
    let CurrentFormatVersion = 1

    /// Bidirectional <c>WireCodec</c> for <c>RunReportDoc</c>.
    let codec: WireCodec<RunReportDoc> = WireCodec.ofCodec WirePrimitives.runReportDocInnerCodec

    let rec private collectFailures (acc: ResizeArray<FailureDoc>) (stageDoc: StageReportDoc) : unit =
        for f in stageDoc.Failures do
            acc.Add (f)

        for child in stageDoc.Nested do
            collectFailures acc child

    /// Builds a redacted <c>RunReportDoc</c> from completed stage execution results, preserving full multi-line failure captures.
    let fromExecution (exitCode: int) (outcome: StageOutcome) (elapsed: TimeSpan) (reports: ScopeReport list) (redactor: Redactor) : RunReportDoc =
        if isNull (box redactor) then
            raise (ArgumentNullException (nameof redactor))

        let maskedOutcome =
            match outcome with
            | Skipped (ValueSome reason) -> Skipped (ValueSome (redactor.Mask (reason)))
            | other -> other

        let stageDocs =
            reports
            |> List.map (StageReportDoc.ofScopeReport redactor)

        let flatFailures = ResizeArray<FailureDoc>()

        for stgDoc in stageDocs do
            collectFailures flatFailures stgDoc

        { FormatVersion = CurrentFormatVersion
          ExitCode = exitCode
          Outcome = maskedOutcome
          ElapsedMs = elapsed.TotalMilliseconds
          Stages = stageDocs
          Failures = List.ofSeq flatFailures }

/// Reflection-free JSON formatting helpers over <c>Ranvier.Wire.WireCodec&lt;'T&gt;</c>.
[<RequireQualifiedAccess>]
module WireJson =
    let private utf8 = UTF8Encoding (false)

    /// Re-formats a valid JSON string with 2-space indentation and LF (<c>\n</c>) line endings without reflection.
    let formatIndented (compactJson: string) : string =
        if isNull compactJson then
            raise (ArgumentNullException (nameof compactJson))

        use doc = JsonDocument.Parse (compactJson)
        use ms = new MemoryStream ()
        let writerOpts = JsonWriterOptions (Indented = true, NewLine = "\n")

        do
            use writer = new Utf8JsonWriter (ms, writerOpts)
            doc.WriteTo (writer)
            writer.Flush ()

        utf8.GetString (ms.GetBuffer (), 0, int ms.Length)

    /// Encodes a value with a <c>WireCodec&lt;'T&gt;</c> and formats the resulting JSON with 2-space LF indentation.
    let encodeIndented (codec: WireCodec<'T>) (value: 'T) : string =
        if isNull (box codec) then
            raise (ArgumentNullException (nameof codec))

        formatIndented (codec.Encode value)

namespace Ranvier.Build

open System
open System.CommandLine
open System.IO
open System.Threading
open Ranvier.Build.Wire

/// Non-mutating cache readiness inspection helpers for <c>--explain</c> and diagnostics.
[<RequireQualifiedAccess>]
module Cache =
    let private normalizeBaseDir (baseWorkDir: string) : string =
        if String.IsNullOrWhiteSpace baseWorkDir then
            Directory.GetCurrentDirectory ()
        else
            Path.GetFullPath (baseWorkDir)

    let private parseSymbolsOnly (symbols: RegisteredSymbol list) (args: seq<string>) : ParseResult =
        let deduped = Input.unionSymbols [ symbols ]
        let rootCmd = RootCommand ("ranvier-cache-inspect")

        for sym in deduped do
            match sym.Symbol with
            | :? Option as opt -> rootCmd.Options.Add (opt)
            | :? Argument as arg -> rootCmd.Arguments.Add (arg)
            | _ -> ()

        let pr = rootCmd.Parse (Seq.toArray args)

        if pr.Errors.Count > 0 then
            let msgs = [ for e in pr.Errors -> e.Message ]
            let joined = String.Join ("; ", msgs)
            raise (ArgumentException ($"CLI parse error: {joined}", nameof args))

        pr

    let internal inspectProducerWithCacheDir
        (host: BuildHost)
        (effectiveCacheDir: string option)
        (baseWorkDir: string)
        (bypassDiskCache: bool)
        (snapshot: Ranvier.Dag.Snapshot)
        (session: Ranvier.Dag.Session)
        (producer: IProduceInfo)
        : CacheState =
        if isNull (box host) then
            raise (ArgumentNullException (nameof host))

        if isNull (box snapshot) then
            raise (ArgumentNullException (nameof snapshot))

        if isNull (box session) then
            raise (ArgumentNullException (nameof session))

        if isNull (box producer) then
            raise (ArgumentNullException (nameof producer))

        let resolvedWorkDir = normalizeBaseDir baseWorkDir

        let normalizedCacheDir =
            match effectiveCacheDir with
            | Some dir when not (String.IsNullOrWhiteSpace dir) ->
                let store = host.GetOrCreateCacheStore (dir)
                Some store.CacheDir
            | _ -> host.CacheDir

        match box producer with
        | :? IProduceInternal as pi ->
            let struct (_, isWarmMem, isWarmDisk) =
                pi.TryInspectWithoutRunningAsync(resolvedWorkDir, normalizedCacheDir, bypassDiskCache, snapshot, session).GetAwaiter().GetResult()

            if isWarmMem then CacheState.WarmMemory
            elif isWarmDisk then CacheState.WarmDisk
            else CacheState.ComputeRequired
        | _ -> CacheState.ComputeRequired

    /// Inspects the non-mutating <c>CacheState</c> of a <c>Produce</c> rule against an active <c>Snapshot</c> and <c>Session</c> without executing any producer body or mutating disk.
    let inspectProducerWithSession
        (host: BuildHost)
        (baseWorkDir: string)
        (bypassDiskCache: bool)
        (snapshot: Ranvier.Dag.Snapshot)
        (session: Ranvier.Dag.Session)
        (producer: IProduceInfo)
        : CacheState =
        inspectProducerWithCacheDir host None baseWorkDir bypassDiskCache snapshot session producer

    let internal inspectStageWithCacheDir
        (host: BuildHost)
        (effectiveCacheDir: string option)
        (baseWorkDir: string)
        (bypassDiskCache: bool)
        (parseResult: ParseResult)
        (redactor: Redactor)
        (snapshot: Ranvier.Dag.Snapshot)
        (session: Ranvier.Dag.Session)
        (stage: #Stage)
        : CacheState =
        if isNull (box host) then
            raise (ArgumentNullException (nameof host))

        if isNull (box parseResult) then
            raise (ArgumentNullException (nameof parseResult))

        if isNull (box redactor) then
            raise (ArgumentNullException (nameof redactor))

        if isNull (box snapshot) then
            raise (ArgumentNullException (nameof snapshot))

        if isNull (box session) then
            raise (ArgumentNullException (nameof session))

        if isNull (box stage) then
            raise (ArgumentNullException (nameof stage))

        let resolvedBaseWorkDir = normalizeBaseDir baseWorkDir

        let normalizedCacheDir =
            match effectiveCacheDir with
            | Some dir when not (String.IsNullOrWhiteSpace dir) ->
                let store = host.GetOrCreateCacheStore (dir)
                Some store.CacheDir
            | _ -> host.CacheDir

        match StagePlanHelpers.resolveInspectTarget parseResult redactor (stage :> Stage) with
        | ValueNone -> CacheState.Uncached
        | ValueSome selectedStage ->
            match selectedStage.DiskCache with
            | ValueNone -> CacheState.Uncached
            | ValueSome diskCache ->
                let effectiveWorkDir =
                    (StagePlanHelpers.resolveLeadingWorkDirAsync
                        resolvedBaseWorkDir
                        normalizedCacheDir
                        bypassDiskCache
                        snapshot
                        session
                        parseResult
                        redactor
                        selectedStage)
                        .GetAwaiter()
                        .GetResult()

                let isWarmDisk =
                    diskCache
                        .InspectWarmDiskWithoutRunningAsync(
                            resolvedBaseWorkDir,
                            effectiveWorkDir,
                            normalizedCacheDir,
                            bypassDiskCache,
                            snapshot,
                            session,
                            selectedStage.Symbols,
                            selectedStage.Producers
                        )
                        .GetAwaiter()
                        .GetResult()

                if isWarmDisk then
                    CacheState.WarmDisk
                else
                    CacheState.ComputeRequired

    /// Inspects the non-mutating <c>CacheState</c> of a <c>Stage</c> against an active <c>ParseResult</c>, <c>Redactor</c>, <c>Snapshot</c>, and <c>Session</c> without executing any step, producer body, or disk write.
    let inspectStageWithSession
        (host: BuildHost)
        (baseWorkDir: string)
        (bypassDiskCache: bool)
        (parseResult: ParseResult)
        (redactor: Redactor)
        (snapshot: Ranvier.Dag.Snapshot)
        (session: Ranvier.Dag.Session)
        (stage: #Stage)
        : CacheState =
        inspectStageWithCacheDir host None baseWorkDir bypassDiskCache parseResult redactor snapshot session stage

    /// Inspects the non-mutating <c>CacheState</c> of a <c>Produce</c> rule for the given CLI arguments without executing any producer body or mutating disk.
    let inspectProducer (host: BuildHost) (baseWorkDir: string) (bypassDiskCache: bool) (args: seq<string>) (producer: IProduceInfo) : CacheState =
        if isNull (box host) then
            raise (ArgumentNullException (nameof host))

        if isNull (box args) then
            raise (ArgumentNullException (nameof args))

        if isNull (box producer) then
            raise (ArgumentNullException (nameof producer))

        let resolvedWorkDir = normalizeBaseDir baseWorkDir
        let pr = parseSymbolsOnly producer.Symbols args
        let redactor = Redactor ()

        let _, snapshot, session =
            InvocationRuntimeRegistry.buildSnapshotAndSessionOnly
                host.DagEngine
                producer.Symbols
                [ producer ]
                pr
                redactor
                resolvedWorkDir
                bypassDiskCache
                CancellationToken.None

        inspectProducerWithSession host resolvedWorkDir bypassDiskCache snapshot session producer

    /// Inspects the non-mutating <c>CacheState</c> of a <c>Stage</c> for the given CLI arguments without executing any step, producer body, or disk write.
    let inspectStage (host: BuildHost) (baseWorkDir: string) (bypassDiskCache: bool) (args: seq<string>) (stage: #Stage) : CacheState =
        if isNull (box host) then
            raise (ArgumentNullException (nameof host))

        if isNull (box args) then
            raise (ArgumentNullException (nameof args))

        if isNull (box stage) then
            raise (ArgumentNullException (nameof stage))

        let s = stage :> Stage

        if not s.HasDiskCache && s.DiskCache.IsNone then
            CacheState.Uncached
        else
            let resolvedWorkDir = normalizeBaseDir baseWorkDir
            let pr = parseSymbolsOnly s.Symbols args
            let redactor = Redactor ()

            let _, snapshot, session =
                InvocationRuntimeRegistry.buildSnapshotAndSessionOnly
                    host.DagEngine
                    s.Symbols
                    s.Producers
                    pr
                    redactor
                    resolvedWorkDir
                    bypassDiskCache
                    CancellationToken.None

            inspectStageWithSession host resolvedWorkDir bypassDiskCache pr redactor snapshot session s
