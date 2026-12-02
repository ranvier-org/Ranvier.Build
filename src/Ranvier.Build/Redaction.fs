namespace Ranvier.Build

open System
open System.Collections.Generic
open System.Text

/// Wraps a sensitive scalar value so command formatters and redactors mask it as <c>***</c>.
[<Struct>]
type Secret =
    internal
    | Secret of string

    member internal this.Value =
        let (Secret value) = this
        value

[<Sealed>]
type private SecretLengthComparer() =
    static let instance: IComparer<string> = SecretLengthComparer () :> IComparer<string>
    static member Instance = instance

    interface IComparer<string> with
        member _.Compare(left: string | null, right: string | null) =
            let a = if isNull left then "" else left
            let b = if isNull right then "" else right
            let byLength = b.Length.CompareTo (a.Length)

            if byLength <> 0 then
                byLength
            else
                String.CompareOrdinal (a, b)

/// Invocation-scoped secret registry that masks sensitive substrings longest-first.
[<Sealed>]
type Redactor() =
    let gate = obj ()
    let secrets = HashSet<string>(StringComparer.Ordinal)
    let mutable cachedSnapshot: string[] voption = ValueNone

    let getSortedSnapshot () : string[] =
        lock gate (fun () ->
            match cachedSnapshot with
            | ValueSome arr -> arr
            | ValueNone ->
                let arr = Array.zeroCreate<string> secrets.Count
                secrets.CopyTo (arr)
                Array.Sort<string>(arr, SecretLengthComparer.Instance)
                cachedSnapshot <- ValueSome arr
                arr)

    /// Registers a single secret value when it is non-null and contains non-whitespace characters.
    member _.Register(value: string) : unit =
        if not (String.IsNullOrWhiteSpace value) then
            lock gate (fun () ->
                if secrets.Add (value) then
                    cachedSnapshot <- ValueNone)

    /// Registers multiple secret values, ignoring null, empty, and whitespace-only strings.
    member _.RegisterMany(values: seq<string>) : unit =
        if not (isNull (box values)) then
            lock gate (fun () ->
                let mutable added = false

                for value in values do
                    if
                        not (String.IsNullOrWhiteSpace value)
                        && secrets.Add (value)
                    then
                        added <- true

                if added then
                    cachedSnapshot <- ValueNone)

    /// Returns a longest-first copy of the currently registered secrets.
    member _.Snapshot() : string[] =
        let arr = getSortedSnapshot ()
        if arr.Length = 0 then Array.empty else Array.copy arr

    /// Replaces all occurrences of registered secrets in the input text with <c>***</c>, matching longest secrets first.
    member _.Mask(text: string) : string =
        if String.IsNullOrEmpty text then
            if isNull text then "" else text
        else
            let arr = getSortedSnapshot ()

            if arr.Length = 0 then
                text
            else
                let mutable firstHit = -1
                let mutable probeIdx = 0

                while probeIdx < arr.Length && firstHit < 0 do
                    if
                        text.IndexOf (arr[probeIdx], StringComparison.Ordinal)
                        >= 0
                    then
                        firstHit <- probeIdx

                    probeIdx <- probeIdx + 1

                if firstHit < 0 then
                    text
                else
                    let starts = ResizeArray<int>(4)
                    let lengths = ResizeArray<int>(4)

                    let overlapsExisting (candStart: int) (candEnd: int) =
                        let mutable i = 0
                        let mutable hit = false

                        while i < starts.Count && not hit do
                            let s = starts[i]
                            let e = s + lengths[i]

                            if candStart < e && s < candEnd then
                                hit <- true

                            i <- i + 1

                        hit

                    for sIdx = firstHit to arr.Length - 1 do
                        let secret = arr[sIdx]
                        let secretLen = secret.Length
                        let mutable searchFrom = 0

                        while searchFrom <= text.Length - secretLen do
                            let found = text.IndexOf (secret, searchFrom, StringComparison.Ordinal)

                            if found < 0 then
                                searchFrom <- text.Length + 1
                            else
                                let foundEnd = found + secretLen

                                if not (overlapsExisting found foundEnd) then
                                    starts.Add (found)
                                    lengths.Add (secretLen)
                                    searchFrom <- foundEnd
                                else
                                    searchFrom <- found + 1

                    let count = starts.Count

                    if count = 0 then
                        text
                    else
                        let startArr = starts.ToArray ()
                        let lenArr = lengths.ToArray ()
                        Array.Sort (startArr, lenArr)

                        let sb = StringBuilder (text.Length)
                        let mutable cursor = 0

                        for i = 0 to count - 1 do
                            let s = startArr[i]
                            let l = lenArr[i]

                            if s > cursor then
                                sb.Append (text, cursor, s - cursor) |> ignore

                            sb.Append ("***") |> ignore
                            cursor <- s + l

                        if cursor < text.Length then
                            sb.Append (text, cursor, text.Length - cursor)
                            |> ignore

                        sb.ToString ()
