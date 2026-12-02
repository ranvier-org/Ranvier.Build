namespace Ranvier.Build

open System
open System.Buffers
open System.Buffers.Binary
open System.Collections.Concurrent
open System.Collections.Generic
open System.IO
open System.IO.Hashing
open System.Text
open System.Threading
open System.Threading.Tasks
open Ranvier.Persistence
open Ranvier.Wire
open Ranvier.Wire.Thoth.Json.Core

/// Specifies a root directory and deterministic glob patterns for persistent file-stamp hashing.
type FileStampSpec =
    {
        /// Root directory against which relative <c>Include</c> and <c>Exclude</c> globs are evaluated.
        Root: string
        /// Glob patterns (<c>**</c>, <c>*</c>, <c>?</c>) selecting files under <c>Root</c>.
        Include: string list
        /// Glob patterns (<c>**</c>, <c>*</c>, <c>?</c>) excluding matched files under <c>Root</c>.
        Exclude: string list
    }

module internal FileStamp =
    // Ensure Ranvier.Dag's internal OpTag tables initialize in deterministic order in every process.
    do
        ignore Ranvier.Dag.StructuralPrimitives.nullDigest
        ignore (Ranvier.Dag.Hasher.unit.Hash ())

    [<Literal>]
    let KindStage = 1uy

    [<Literal>]
    let KindProduce = 2uy

    let private utf8 = UTF8Encoding (false)
    let private stampDomainHeader = utf8.GetBytes ("ranvier-build-stamp-v1\u0000")
    let private fileSetDomainHeader = utf8.GetBytes ("ranvier-build-fileset-v1\u0000")
    let private derivedDomainHeader = utf8.GetBytes ("ranvier-build-derived-v1\u0000")

    let validateKey (paramName: string) (key: string) : unit =
        if isNull key then
            raise (ArgumentNullException (paramName))

        if String.IsNullOrWhiteSpace key then
            raise (ArgumentException ("Cache key must not be empty or whitespace.", paramName))

    let validateSpec (paramName: string) (spec: FileStampSpec) : unit =
        if isNull (box spec) then
            raise (ArgumentNullException (paramName))

        if isNull spec.Root then
            raise (ArgumentNullException ($"{paramName}.Root"))

        if String.IsNullOrWhiteSpace spec.Root then
            raise (ArgumentException ("FileStampSpec.Root must not be empty or whitespace.", paramName))

        if isNull (box spec.Include) then
            raise (ArgumentNullException ($"{paramName}.Include"))

        for pat in spec.Include do
            if isNull pat then
                raise (ArgumentNullException ($"{paramName}.Include", "Include glob list cannot contain null patterns."))

        if isNull (box spec.Exclude) then
            raise (ArgumentNullException ($"{paramName}.Exclude"))

        for pat in spec.Exclude do
            if isNull pat then
                raise (ArgumentNullException ($"{paramName}.Exclude", "Exclude glob list cannot contain null patterns."))

    let normalizePatternSegments (raw: string) : string[] =
        let mutable s = raw.Replace('\\', '/').Trim()

        while s.StartsWith ("./", StringComparison.Ordinal) do
            s <- s.Substring (2)

        s <- s.Trim ('/')

        if s.Length = 0 then
            Array.empty
        else
            let parts = s.Split ('/', StringSplitOptions.RemoveEmptyEntries)
            let collapsed = ResizeArray<string>(parts.Length)

            for part in parts do
                if
                    part = "**"
                    && collapsed.Count > 0
                    && collapsed[collapsed.Count - 1] = "**"
                then
                    ()
                elif part = "." then
                    ()
                else
                    collapsed.Add (part)

            collapsed.ToArray ()

    let matchSegment (pat: ReadOnlySpan<char>) (seg: ReadOnlySpan<char>) : bool =
        let mutable pi = 0
        let mutable si = 0
        let mutable starIdx = -1
        let mutable matchIdx = 0
        let mutable possible = true

        while si < seg.Length && possible do
            if
                pi < pat.Length
                && (pat[pi] = '?' || pat[pi] = seg[si])
            then
                pi <- pi + 1
                si <- si + 1
            elif pi < pat.Length && pat[pi] = '*' then
                starIdx <- pi
                matchIdx <- si
                pi <- pi + 1
            elif starIdx >= 0 then
                pi <- starIdx + 1
                matchIdx <- matchIdx + 1
                si <- matchIdx
            else
                possible <- false

        if not possible then
            false
        else
            while pi < pat.Length && pat[pi] = '*' do
                pi <- pi + 1

            pi = pat.Length

    let matchSegments (patSegs: string[]) (pathSegs: string[]) : bool =
        if patSegs.Length = 0 then
            false
        else
            let n = pathSegs.Length
            let reachable = Array.zeroCreate<bool>(n + 1)
            reachable[0] <- true

            for pIdx = 0 to patSegs.Length - 1 do
                let pSeg = patSegs[pIdx]

                if pSeg = "**" then
                    for j = 1 to n do
                        if reachable[j - 1] then
                            reachable[j] <- true
                else
                    let pSpan = pSeg.AsSpan ()

                    for j = n downto 1 do
                        reachable[j] <-
                            reachable[j - 1]
                            && matchSegment pSpan (pathSegs[j - 1].AsSpan())

                    reachable[0] <- false

            reachable[n]

    let private compilePatterns (patterns: string list) : string[][] =
        let acc = ResizeArray<string[]>()

        for raw in patterns do
            let segs = normalizePatternSegments raw

            if segs.Length > 0 then
                acc.Add (segs)

        acc.ToArray ()

    let private compileSubtreeExcludes (excludePatterns: string[][]) : string[][] =
        let acc = ResizeArray<string[]>()

        for segs in excludePatterns do
            if segs.Length >= 2 && segs[segs.Length - 1] = "**" then
                acc.Add (segs[0 .. segs.Length - 2])

        acc.ToArray ()

    let private matchesAny (patterns: string[][]) (pathSegs: string[]) : bool =
        let mutable i = 0
        let mutable hit = false

        while i < patterns.Length && not hit do
            if matchSegments patterns[i] pathSegs then
                hit <- true

            i <- i + 1

        hit

    let private hashFileContent (fullPath: string) : Ranvier.Dag.Hash =
        let hasher = XxHash128 ()
        let buffer = ArrayPool<byte>.Shared.Rent(16384)

        try
            use stream =
                new FileStream (fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite ||| FileShare.Delete, 16384, FileOptions.SequentialScan)

            let mutable reading = true

            while reading do
                let count = stream.Read (buffer, 0, buffer.Length)

                if count <= 0 then
                    reading <- false
                else
                    hasher.Append (ReadOnlySpan<byte>(buffer, 0, count))

            let outBytes: byte[] = Array.zeroCreate 16

            hasher.GetCurrentHash (Span<byte>(outBytes))
            |> ignore

            let lo = BinaryPrimitives.ReadUInt64LittleEndian (ReadOnlySpan<byte>(outBytes, 0, 8))

            let hi = BinaryPrimitives.ReadUInt64LittleEndian (ReadOnlySpan<byte>(outBytes, 8, 8))

            Ranvier.Dag.Hash (lo, hi)
        finally
            ArrayPool<byte>.Shared.Return(buffer)

    let private appendInt32 (hasher: XxHash128) (value: int) : unit =
        let buf: byte[] = Array.zeroCreate 4
        BinaryPrimitives.WriteInt32LittleEndian (Span<byte>(buf), value)
        hasher.Append (ReadOnlySpan<byte>(buf))

    let private appendString (hasher: XxHash128) (value: string) : unit =
        let text = if isNull value then "" else value
        let bytes = utf8.GetBytes (text)
        appendInt32 hasher bytes.Length
        hasher.Append (ReadOnlySpan<byte>(bytes))

    let private appendDagHash (hasher: XxHash128) (h: Ranvier.Dag.Hash) : unit =
        let buf: byte[] = Array.zeroCreate 16
        BinaryPrimitives.WriteUInt64LittleEndian (Span<byte>(buf, 0, 8), h.Lo)
        BinaryPrimitives.WriteUInt64LittleEndian (Span<byte>(buf, 8, 8), h.Hi)
        hasher.Append (ReadOnlySpan<byte>(buf))

    let private finalizeDagHash (hasher: XxHash128) : Ranvier.Dag.Hash =
        let outBytes: byte[] = Array.zeroCreate 16

        hasher.GetCurrentHash (Span<byte>(outBytes))
        |> ignore

        let lo = BinaryPrimitives.ReadUInt64LittleEndian (ReadOnlySpan<byte>(outBytes, 0, 8))

        let hi = BinaryPrimitives.ReadUInt64LittleEndian (ReadOnlySpan<byte>(outBytes, 8, 8))

        Ranvier.Dag.Hash (lo, hi)

    let computeFilesDigest (baseWorkDir: string) (spec: FileStampSpec) : struct (string * Ranvier.Dag.Hash)[] =
        let effectiveBase =
            if String.IsNullOrWhiteSpace baseWorkDir then
                Directory.GetCurrentDirectory ()
            else
                baseWorkDir

        let resolvedRoot =
            if Path.IsPathFullyQualified spec.Root then
                Path.GetFullPath (spec.Root)
            else
                Path.GetFullPath (spec.Root, effectiveBase)

        let fullRoot = Path.TrimEndingDirectorySeparator (resolvedRoot)

        if not (Directory.Exists fullRoot) then
            Array.empty
        else
            let includePatterns = compilePatterns spec.Include

            if includePatterns.Length = 0 then
                Array.empty
            else
                let excludePatterns = compilePatterns spec.Exclude
                let subtreeExcludes = compileSubtreeExcludes excludePatterns

                let enumOpts =
                    EnumerationOptions (IgnoreInaccessible = true, RecurseSubdirectories = false, AttributesToSkip = FileAttributes.ReparsePoint)

                let matched = ResizeArray<struct (string * string)>()
                let stack = Stack<DirectoryInfo>()
                stack.Push (DirectoryInfo (fullRoot))

                while stack.Count > 0 do
                    let currentDir = stack.Pop ()
                    let mutable entries: IEnumerable<FileSystemInfo> = Seq.empty

                    try
                        entries <- currentDir.EnumerateFileSystemInfos ("*", enumOpts)
                    with _ ->
                        entries <- Seq.empty

                    for entry in entries do
                        let isReparse =
                            (entry.Attributes &&& FileAttributes.ReparsePoint)
                            <> enum<FileAttributes> 0
                            || not (isNull entry.LinkTarget)

                        if not isReparse then
                            let relPath = Path.GetRelativePath(fullRoot, entry.FullName).Replace('\\', '/')
                            let segs = relPath.Split ('/', StringSplitOptions.RemoveEmptyEntries)

                            match entry with
                            | :? DirectoryInfo as subDir ->
                                if
                                    segs.Length > 0
                                    && not (matchesAny subtreeExcludes segs)
                                then
                                    stack.Push (subDir)
                            | :? FileInfo as fileInfo ->
                                if
                                    segs.Length > 0
                                    && matchesAny includePatterns segs
                                    && not (matchesAny excludePatterns segs)
                                then
                                    matched.Add (struct (relPath, fileInfo.FullName))
                            | _ -> ()

                if matched.Count = 0 then
                    Array.empty
                else
                    let arr = matched.ToArray ()

                    Array.Sort (
                        arr,
                        Comparison<struct (string * string)>(fun (struct (leftRel, _)) (struct (rightRel, _)) ->
                            String.CompareOrdinal (leftRel, rightRel))
                    )

                    let digests = Array.zeroCreate<struct (string * Ranvier.Dag.Hash)> arr.Length

                    for i = 0 to arr.Length - 1 do
                        let struct (relPath, fullPath) = arr[i]
                        digests[i] <- struct (relPath, hashFileContent fullPath)

                    digests

    let computeFileSetHash (files: struct (string * Ranvier.Dag.Hash)[]) : Ranvier.Dag.Hash =
        let hasher = XxHash128 ()
        hasher.Append (ReadOnlySpan<byte>(fileSetDomainHeader))
        appendInt32 hasher files.Length

        for i = 0 to files.Length - 1 do
            let struct (relPath, contentHash) = files[i]
            appendString hasher relPath
            appendDagHash hasher contentHash

        finalizeDagHash hasher

    let collectLeafSymbolDigests (snapshot: Ranvier.Dag.Snapshot) (symbols: RegisteredSymbol list) : struct (bool * string * Ranvier.Dag.Hash)[] =
        if List.isEmpty symbols then
            Array.empty
        else
            let raw = ResizeArray<struct (bool * string * Ranvier.Dag.Hash)>()
            let seen = HashSet<System.CommandLine.Symbol>(HashIdentity.Reference)

            for sym in symbols do
                if seen.Add (sym.Symbol) then
                    let digest =
                        match sym.TryGetSnapshotHash (snapshot) with
                        | ValueSome h -> h
                        | ValueNone -> Ranvier.Dag.Hash.zero

                    let name = if isNull sym.Symbol.Name then "" else sym.Symbol.Name
                    raw.Add (struct (sym.IsArgument, name, digest))

            let arr = raw.ToArray ()

            Array.Sort (
                arr,
                Comparison<struct (bool * string * Ranvier.Dag.Hash)>(fun (struct (aArg, aName, _)) (struct (bArg, bName, _)) ->
                    let byKind = aArg.CompareTo (bArg)

                    if byKind <> 0 then
                        byKind
                    else
                        String.CompareOrdinal (aName, bName))
            )

            arr

    let computeDerivedProducerStableHash
        (producerName: string)
        (leafSymbols: struct (bool * string * Ranvier.Dag.Hash)[])
        (upstreamProducers: struct (string * Ranvier.Dag.Hash)[])
        : Ranvier.Dag.Hash =
        let hasher = XxHash128 ()
        hasher.Append (ReadOnlySpan<byte>(derivedDomainHeader))
        appendString hasher producerName
        appendInt32 hasher leafSymbols.Length

        for i = 0 to leafSymbols.Length - 1 do
            let struct (isArg, symName, symHash) = leafSymbols[i]
            hasher.Append (ReadOnlySpan<byte>([| if isArg then 1uy else 0uy |]))
            appendString hasher symName
            appendDagHash hasher symHash

        appendInt32 hasher upstreamProducers.Length

        for i = 0 to upstreamProducers.Length - 1 do
            let struct (upName, upHash) = upstreamProducers[i]
            appendString hasher upName
            appendDagHash hasher upHash

        finalizeDagHash hasher

    let computeStampHex
        (kindTag: byte)
        (key: string)
        (files: struct (string * Ranvier.Dag.Hash)[])
        (leafSymbols: struct (bool * string * Ranvier.Dag.Hash)[])
        (upstreamProducers: struct (string * Ranvier.Dag.Hash)[])
        : string =
        let hasher = XxHash128 ()
        hasher.Append (ReadOnlySpan<byte>(stampDomainHeader))
        hasher.Append (ReadOnlySpan<byte>([| kindTag |]))
        appendString hasher key
        appendInt32 hasher files.Length

        for i = 0 to files.Length - 1 do
            let struct (relPath, contentHash) = files[i]
            appendString hasher relPath
            appendDagHash hasher contentHash

        appendInt32 hasher leafSymbols.Length

        for i = 0 to leafSymbols.Length - 1 do
            let struct (isArg, symName, symHash) = leafSymbols[i]
            hasher.Append (ReadOnlySpan<byte>([| if isArg then 1uy else 0uy |]))
            appendString hasher symName
            appendDagHash hasher symHash

        appendInt32 hasher upstreamProducers.Length

        for i = 0 to upstreamProducers.Length - 1 do
            let struct (upName, upHash) = upstreamProducers[i]
            appendString hasher upName
            appendDagHash hasher upHash

        let outBytes: byte[] = Array.zeroCreate 16

        hasher.GetCurrentHash (Span<byte>(outBytes))
        |> ignore

        Convert.ToHexStringLower (ReadOnlySpan<byte>(outBytes))

type internal CachedStampEntry = { Stamp: string; Payload: string }

module private DiskCacheStoreShared =
    let pathComparer =
        if OperatingSystem.IsWindows () then
            StringComparer.OrdinalIgnoreCase
        else
            StringComparer.Ordinal

    let dirGates = ConcurrentDictionary<string, SemaphoreSlim>(pathComparer)

    let normalizeDir (cacheDir: string) : string =
        Path.TrimEndingDirectorySeparator (Path.GetFullPath (cacheDir))

    let getGate (normalizedDir: string) : SemaphoreSlim =
        dirGates.GetOrAdd (normalizedDir, fun _ -> new SemaphoreSlim (1, 1))

    let entryWireCodec: WireCodec<CachedStampEntry> =
        objectCodec {
            let! stamp = Codec.field "stamp" _.Stamp Codec.string
            and! payload = Codec.field "payload" _.Payload Codec.string
            return { Stamp = stamp; Payload = payload }
        }
        |> WireCodec.ofCodec

    let unitPayload: string = (WireCodec.ofCodec Codec.unit).Encode()

    let private formatWireError (err: WireError) : string =
        match err with
        | WireError.Syntax msg -> $"Syntax: {msg}"
        | WireError.Limit msg -> $"Limit: {msg}"
        | WireError.Shape msg -> $"Shape: {msg}"

    let entryPersistCodec: PersistCodec<CachedStampEntry> =
        PersistCodec.ofJournal
            { Name = "ranvier.build.disk-stamp"
              Version = 1
              Encode = entryWireCodec.Encode
              Decode =
                fun text ->
                    match entryWireCodec.Decode text with
                    | Ok v -> Ok v
                    | Error err -> Error (formatWireError err) }

[<Sealed>]
type internal DiskCacheStore(cacheDir: string) =
    let normalizedDir = DiskCacheStoreShared.normalizeDir cacheDir
    let gate = DiskCacheStoreShared.getGate normalizedDir
    let store = FileStateStore (normalizedDir) :> IStateStore

    static let sharedStores = ConcurrentDictionary<string, DiskCacheStore>(DiskCacheStoreShared.pathComparer)

    static member UnitPayload: string = DiskCacheStoreShared.unitPayload

    static member StageStoreKey(key: string) : string =
        $"stage:{key}"

    static member ProduceStoreKey(key: string) : string =
        $"produce:{key}"

    static member GetOrCreateShared(cacheDir: string) : DiskCacheStore =
        let normalized = DiskCacheStoreShared.normalizeDir cacheDir
        sharedStores.GetOrAdd (normalized, fun dir -> DiskCacheStore (dir))

    member _.CacheDir: string = normalizedDir

    member _.TryLoadEntryAsync(storeKey: string) : Task<CachedStampEntry voption> =
        if not (Directory.Exists normalizedDir) then
            Task.FromResult ValueNone
        else
            task {
                do! gate.WaitAsync ()

                try
                    try
                        if not (Directory.Exists normalizedDir) then
                            return ValueNone
                        else
                            let! records = store.LoadMany [ storeKey ]

                            match records with
                            | [ record ] ->
                                match PersistCodec.restore DiskCacheStoreShared.entryPersistCodec record with
                                | Ok entry -> return ValueSome entry
                                | Error _ -> return ValueNone
                            | _ -> return ValueNone
                    with
                    | :? InvalidDataException
                    | :? IOException -> return ValueNone
                finally
                    gate.Release () |> ignore
            }

    member this.TryLoadMatchingPayloadAsync(storeKey: string, expectedStamp: string) : Task<string voption> =
        task {
            let! entryOpt = this.TryLoadEntryAsync (storeKey)

            match entryOpt with
            | ValueSome entry when String.Equals (entry.Stamp, expectedStamp, StringComparison.Ordinal) -> return ValueSome entry.Payload
            | _ -> return ValueNone
        }

    member _.SaveEntryAsync(storeKey: string, stamp: string, payload: string) : Task =
        task {
            do! gate.WaitAsync ()

            try
                let record = PersistCodec.encode DiskCacheStoreShared.entryPersistCodec storeKey { Stamp = stamp; Payload = payload }

                do! store.SaveMany [ record ]
            finally
                gate.Release () |> ignore
        }
        :> Task
