namespace Ranvier.Build

open System

/// Severity level of a structured build or CLI diagnostic annotation.
[<RequireQualifiedAccess>]
type AnnotationSeverity =
    /// Informational diagnostic note (<c>::notice</c> in GitHub Actions).
    | Notice
    /// Non-fatal warning diagnostic (<c>::warning</c> in GitHub Actions).
    | Warning
    /// Error diagnostic (<c>::error</c> in GitHub Actions).
    | Error

/// Structured diagnostic message with optional source file span and title metadata.
type Annotation =
    {
        /// Diagnostic severity level.
        Severity: AnnotationSeverity
        /// Primary diagnostic text.
        Message: string
        /// Optional short diagnostic heading.
        Title: string voption
        /// Optional source file path associated with the diagnostic.
        File: string voption
        /// Optional 1-based starting line number.
        Line: int voption
        /// Optional 1-based ending line number.
        EndLine: int voption
        /// Optional 1-based starting column number.
        Column: int voption
        /// Optional 1-based ending column number.
        EndColumn: int voption
    }

/// Constructors and fluent modifiers for <see cref="T:Ranvier.Build.Annotation"/> values.
module Annotation =
    /// Creates an annotation with the specified severity and message and no source location metadata.
    let create (severity: AnnotationSeverity) (message: string) : Annotation =
        if isNull message then
            raise (ArgumentNullException (nameof message))

        { Severity = severity
          Message = message
          Title = ValueNone
          File = ValueNone
          Line = ValueNone
          EndLine = ValueNone
          Column = ValueNone
          EndColumn = ValueNone }

    /// Creates an informational <see cref="F:Ranvier.Build.AnnotationSeverity.Notice"/> annotation.
    let notice (message: string) : Annotation =
        create AnnotationSeverity.Notice message

    /// Creates a <see cref="F:Ranvier.Build.AnnotationSeverity.Warning"/> annotation.
    let warning (message: string) : Annotation =
        create AnnotationSeverity.Warning message

    /// Creates an <see cref="F:Ranvier.Build.AnnotationSeverity.Error"/> annotation.
    let error (message: string) : Annotation =
        create AnnotationSeverity.Error message

    /// Attaches a non-whitespace title to an annotation, or clears it when blank.
    let withTitle (title: string) (annotation: Annotation) : Annotation =
        if isNull title then
            raise (ArgumentNullException (nameof title))

        let resolved =
            if String.IsNullOrWhiteSpace title then
                ValueNone
            else
                ValueSome title

        { annotation with Title = resolved }

    /// Attaches a non-whitespace source file path to an annotation, or clears it when blank.
    let withFile (file: string) (annotation: Annotation) : Annotation =
        if isNull file then
            raise (ArgumentNullException (nameof file))

        let resolved =
            if String.IsNullOrWhiteSpace file then
                ValueNone
            else
                ValueSome file

        { annotation with File = resolved }

    /// Attaches a 1-based starting line number to an annotation.
    let withLine (line: int) (annotation: Annotation) : Annotation =
        { annotation with Line = ValueSome line }

    /// Attaches a 1-based ending line number to an annotation.
    let withEndLine (endLine: int) (annotation: Annotation) : Annotation =
        { annotation with EndLine = ValueSome endLine }

    /// Attaches a 1-based starting column number to an annotation.
    let withColumn (column: int) (annotation: Annotation) : Annotation =
        { annotation with Column = ValueSome column }

    /// Attaches a 1-based ending column number to an annotation.
    let withEndColumn (endColumn: int) (annotation: Annotation) : Annotation =
        { annotation with EndColumn = ValueSome endColumn }

/// Captured exit code and decoded UTF-8 standard output and standard error text from a completed child process.
type ProcCapture =
    {
        /// Process exit status code returned by the operating system.
        ExitCode: int
        /// Decoded UTF-8 standard output content.
        Stdout: string
        /// Decoded UTF-8 standard error content.
        Stderr: string
    }

/// Structured classification of why a subprocess, step, or stage failed.
type FailureKind =
    /// Child process exited with a code outside its accepted exit-code list.
    | ExitCode of cmd: string * code: int * capture: ProcCapture voption
    /// Child process failed to launch (for example missing executable or invalid working directory).
    | StartFailed of cmd: string * message: string
    /// Command, step, or stage exceeded its configured execution time budget.
    | TimedOut of label: string * budget: TimeSpan
    /// Child process succeeded, but decoding its output through a <see cref="T:Ranvier.Wire.WireCodec`1"/> failed.
    | DecodeError of cmd: string * message: string * rawStdout: string
    /// Step explicitly failed via <c>Proc.fail</c> or a user validation error.
    | Reported of message: string
    /// An unhandled synchronous or asynchronous exception escaped step execution.
    | ExceptionRaised of exn
