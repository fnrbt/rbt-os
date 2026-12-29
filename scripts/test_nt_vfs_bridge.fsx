#load "../lib/storage/VfsScope.fs"
#load "../user/nt/nt_vfs_bridge.fs"

open System
open VfsScope
open NtVfsBridge

// ============================================================================
// In-memory transactional BackingStore (matches JFS atomic whole-file ops)
// ============================================================================
type MemNode =
    | MemDir of children: (string * MemNode) list ref
    | MemFile of data: byte[] ref

type MemFs() =
    let root = MemDir (ref [])
    let mutable writeCalls = 0
    let mutable deleteCalls = 0
    let mutable mkdirCalls = 0
    let mutable failNextWrite = false

    let lookup (segs: string[]) =
        let mutable cur = Some root
        let mutable i = 0
        while i < segs.Length && cur.IsSome do
            match cur.Value with
            | MemDir cs ->
                cur <- cs.Value |> List.tryFind (fun (k, _) -> k = segs.[i]) |> Option.map snd
            | MemFile _ ->
                cur <- None
            i <- i + 1
        cur

    let lookupParent (segs: string[]) =
        if segs.Length = 0 then None
        else
            let parentSegs = Array.sub segs 0 (segs.Length - 1)
            let name = segs.[segs.Length - 1]
            match lookup parentSegs with
            | Some (MemDir cs) -> Some (cs, name)
            | _ -> None

    member _.WriteCalls = writeCalls
    member _.DeleteCalls = deleteCalls
    member _.MkdirCalls = mkdirCalls
    member _.SetFailNextWrite(v: bool) = failNextWrite <- v
    member _.ResetCounters() =
        writeCalls <- 0
        deleteCalls <- 0
        mkdirCalls <- 0

    member _.SeedDir(segs: string[]) =
        let mutable cur = root
        for seg in segs do
            match cur with
            | MemDir cs ->
                match cs.Value |> List.tryFind (fun (k, _) -> k = seg) with
                | Some (_, MemDir sub) -> cur <- MemDir sub
                | Some (_, MemFile _) -> failwithf "SeedDir collision with file: %s" seg
                | None ->
                    let sub = MemDir (ref [])
                    cs.Value <- (seg, sub) :: cs.Value
                    cur <- sub
            | MemFile _ -> failwith "SeedDir parent is file"

    member _.Store : BackingStore =
        { Stat = fun segs ->
            match lookup segs with
            | None -> VfsScope.Err NotFound
            | Some (MemDir _) -> VfsScope.Ok { Kind = Dir; Size = 0L }
            | Some (MemFile d) -> VfsScope.Ok { Kind = File; Size = int64 d.Value.Length }
          List = fun segs ->
            match lookup segs with
            | None -> VfsScope.Err NotFound
            | Some (MemFile _) -> VfsScope.Err NotDirectory
            | Some (MemDir cs) ->
                let entries =
                    cs.Value
                    |> List.sortBy fst
                    |> List.map (fun (name, node) ->
                        match node with
                        | MemDir _ -> { Name = name; Kind = Dir; Size = 0L }
                        | MemFile d -> { Name = name; Kind = File; Size = int64 d.Value.Length })
                    |> Array.ofList
                VfsScope.Ok entries
          ReadFile = fun segs ->
            match lookup segs with
            | None -> VfsScope.Err NotFound
            | Some (MemDir _) -> VfsScope.Err IsDirectory
            | Some (MemFile d) -> VfsScope.Ok (Array.copy d.Value)
          WriteFile = fun segs data ->
            writeCalls <- writeCalls + 1
            if failNextWrite then
                failNextWrite <- false
                VfsScope.Err BackendError
            else
                match lookupParent segs with
                | None -> VfsScope.Err NotFound
                | Some (cs, name) ->
                    match cs.Value |> List.tryFind (fun (k, _) -> k = name) with
                    | Some (_, MemDir _) -> VfsScope.Err IsDirectory
                    | Some (_, MemFile d) ->
                        d.Value <- Array.copy data
                        VfsScope.Ok ()
                    | None ->
                        cs.Value <- (name, MemFile (ref (Array.copy data))) :: cs.Value
                        VfsScope.Ok ()
          Delete = fun segs ->
            deleteCalls <- deleteCalls + 1
            match lookupParent segs with
            | None -> VfsScope.Err NotFound
            | Some (cs, name) ->
                match cs.Value |> List.tryFind (fun (k, _) -> k = name) with
                | None -> VfsScope.Err NotFound
                | Some (_, MemDir sub) when sub.Value.Length > 0 -> VfsScope.Err NotEmpty
                | Some _ ->
                    cs.Value <- cs.Value |> List.filter (fun (k, _) -> k <> name)
                    VfsScope.Ok ()
          Mkdir = fun segs ->
            mkdirCalls <- mkdirCalls + 1
            match lookupParent segs with
            | None -> VfsScope.Err NotFound
            | Some (cs, name) ->
                match cs.Value |> List.tryFind (fun (k, _) -> k = name) with
                | Some _ -> VfsScope.Err AlreadyExists
                | None ->
                    cs.Value <- (name, MemDir (ref [])) :: cs.Value
                    VfsScope.Ok () }

    // Native range hooks. Mutations share WriteFile's counter and one-shot fault.
    member _.ReadRange (segs: string[]) (offset: int64) (len: int) : ScopeResult<byte[]> =
        match lookup segs with
        | None -> VfsScope.Err NotFound
        | Some (MemDir _) -> VfsScope.Err IsDirectory
        | Some (MemFile d) ->
            let size = int64 d.Value.Length
            if offset < 0L || len < 0 || offset > size then VfsScope.Err BackendError
            else VfsScope.Ok (Array.sub d.Value (int offset) (int (min (int64 len) (size - offset))))

    member _.WriteRange (segs: string[]) (offset: int64) (data: byte[]) : ScopeResult<int> =
        writeCalls <- writeCalls + 1
        if failNextWrite then
            failNextWrite <- false
            VfsScope.Err BackendError
        else
            match lookup segs with
            | None -> VfsScope.Err NotFound
            | Some (MemDir _) -> VfsScope.Err IsDirectory
            | Some (MemFile d) ->
                if offset < 0L || offset > int64 (Int32.MaxValue - data.Length) then
                    VfsScope.Err BackendError
                else
                    let finish = int offset + data.Length
                    if data.Length > 0 && finish > d.Value.Length then
                        let grown = Array.zeroCreate<byte> finish
                        Array.blit d.Value 0 grown 0 d.Value.Length
                        d.Value <- grown
                    if data.Length > 0 then
                        Array.blit data 0 d.Value (int offset) data.Length
                    VfsScope.Ok data.Length

    member _.Truncate (segs: string[]) (newSize: int64) : ScopeResult<unit> =
        writeCalls <- writeCalls + 1
        if failNextWrite then
            failNextWrite <- false
            VfsScope.Err BackendError
        else
            match lookup segs with
            | None -> VfsScope.Err NotFound
            | Some (MemDir _) -> VfsScope.Err IsDirectory
            | Some (MemFile d) ->
                if newSize < 0L || newSize > int64 Int32.MaxValue then VfsScope.Err BackendError
                else
                    let next = Array.zeroCreate<byte> (int newSize)
                    Array.blit d.Value 0 next 0 (min d.Value.Length next.Length)
                    d.Value <- next
                    VfsScope.Ok ()

    member this.RangeProvider : Provider =
        VfsScope.createRangeProvider
            this.Store
            (fun segs offset len -> this.ReadRange segs offset len)
            (fun segs offset data -> this.WriteRange segs offset data)
            (fun segs size -> this.Truncate segs size)

// ============================================================================
// Assertion helpers
// ============================================================================
let mutable passed = 0

let assertEq label expected actual =
    if expected <> actual then
        failwithf "FAIL [%s]: expected %A, got %A" label expected actual
    passed <- passed + 1

let assertTrue label cond =
    if not cond then
        failwithf "FAIL [%s]: condition was false" label
    passed <- passed + 1

let expectScopeOk label res =
    match res with
    | VfsScope.Ok v -> passed <- passed + 1; v
    | VfsScope.Err e -> failwithf "FAIL [%s]: expected Ok, got Err %A" label e

let expectScopeErr label expectedErr res =
    match res with
    | VfsScope.Ok v -> failwithf "FAIL [%s]: expected Err %A, got Ok %A" label expectedErr v
    | VfsScope.Err e ->
        if e <> expectedErr then
            failwithf "FAIL [%s]: expected Err %A, got Err %A" label expectedErr e
        passed <- passed + 1

let expectNtOk label res =
    match res with
    | NtOk v -> passed <- passed + 1; v
    | NtErr e -> failwithf "FAIL [%s]: expected NtOk, got NtErr %A" label e

let expectNtErr label expectedErr res =
    match res with
    | NtOk v -> failwithf "FAIL [%s]: expected NtErr %A, got NtOk %A" label expectedErr v
    | NtErr e ->
        if e <> expectedErr then
            failwithf "FAIL [%s]: expected NtErr %A, got NtErr %A" label expectedErr e
        passed <- passed + 1

let ascii (s: string) = System.Text.Encoding.ASCII.GetBytes(s)
let text (b: byte[]) = System.Text.Encoding.ASCII.GetString(b)
let fill (n: int) (b: byte) = Array.create n b

// ============================================================================
// 1. NT path normalization tests
// ============================================================================
assertEq "empty" "" (expectScopeOk "empty" (normalizeNtPath ""))
assertEq "dot" "" (expectScopeOk "dot" (normalizeNtPath "."))
assertEq "dot/dot" "" (expectScopeOk "dot/dot" (normalizeNtPath ".\\."))
assertEq "backslashes" "Windows/System32/config/SYSTEM"
    (expectScopeOk "backslashes" (normalizeNtPath @"Windows\System32\config\SYSTEM"))
assertEq "mixed slashes and dots" "a/b/c.txt"
    (expectScopeOk "mixed" (normalizeNtPath @".\a/.\b\.\c.txt"))
assertEq "trailing dot segment normalizes" "a/b"
    (expectScopeOk "trailing dot seg" (normalizeNtPath @"a\b\."))
assertEq "nt prefix stripped" "Users/hive.dat"
    (expectScopeOk "nt prefix" (normalizeNtPath @"\??\Users\hive.dat"))
assertEq "nt prefix with dot" "Users/hive.dat"
    (expectScopeOk "nt prefix dot" (normalizeNtPath @"\??\.\Users\.\hive.dat"))

let longSeg = String.replicate 255 "a"
assertEq "255-byte seg ok" longSeg (expectScopeOk "long segment" (normalizeNtPath longSeg))
let depth32 = Array.create 32 "d" |> String.concat @"\"
assertEq "depth 32 ok" (Array.create 32 "d" |> String.concat "/")
    (expectScopeOk "depth32" (normalizeNtPath depth32))

let rejectedNtPaths = [
    // Drive letters (plain and with \??\)
    @"C:\Windows\System32"
    "c:/bar"
    "D:relative.txt"
    "Z:"
    @"\??\C:\Windows\win.ini"
    @"\??\c:/bar"
    // UNC and extended-length prefixes
    @"\\server\share\file"
    "//server/share/file"
    @"\\?\C:\foo"
    @"\??\\server\share"
    @"\??\//server/share"
    @"\??\UNC\server\share"
    @"\??\unc/server/share"
    // Bare prefix and leading slash escapes
    @"\??\"
    @"\??\/etc/passwd"
    @"\Windows\System32"
    "/etc/passwd"
    @"\"
    "/"
    // Alternate data streams / colons
    "a.txt:stream"
    @"sub\a.txt:$DATA"
    "foo:bar"
    ":stream"
    // Traversal
    ".."
    @"..\secret"
    "../secret"
    @"a\..\b"
    "a/../b"
    @"sub\..\..\other"
    @"\??\..\secret"
    // Consecutive and trailing separators
    "a//b"
    @"a\\b"
    @"a\/b"
    @"a/\b"
    "a/"
    @"a\"
    // Wildcards, reserved NT chars, control chars, NUL, DEL
    "a*.txt"
    "a?.txt"
    "a<b"
    "a>b"
    "a\"b"
    "a|b"
    "a\000b"
    "hello\000.txt"
    "a\nb"
    "a\rb"
    "a\tb"
    "a\x7fb"
    // Trailing space / trailing dot on segment names
    "foo "
    "foo."
    @"a\bar.\baz"
    @"a\bar \baz"
    "..."
    // Limits
    String.replicate 256 "x"
    Array.create 33 "d" |> String.concat @"\"
    // Non-NT slash prefix
    "/??/foo"
]

for p in rejectedNtPaths do
    expectScopeErr (sprintf "reject NT path %A" p) InvalidPath (normalizeNtPath p)

// ============================================================================
// 2. Full file/dir CRUD through NtVfsSession
// ============================================================================
let memFs = MemFs()
memFs.SeedDir [| "ntroot" |]
memFs.SeedDir [| "other" |]
let prov = VfsScope.createProvider memFs.Store
let rwGrant = expectScopeOk "issue rwGrant" (VfsScope.issueRootGrant prov 101L "ntroot" ReadWrite 4096L 128)
let otherGrant = expectScopeOk "issue otherGrant" (VfsScope.issueRootGrant prov 102L "other" ReadWrite 4096L 16)
expectScopeOk "seed secret in other" (VfsScope.write otherGrant "secret.txt" (ascii "TOP-SECRET"))

let sess = expectNtOk "createSession" (createSession rwGrant)
assertEq "initial open handles" 0 (openHandleCount sess)

// Empty/root path rejected for file/dir mutations, allowed for stat/listDir.
expectNtErr "openFile empty" InvalidNtPath (openFile sess "" OpenRead)
expectNtErr "openFile dot" InvalidNtPath (openFile sess "." OpenRead)
expectNtErr "mkdir empty" InvalidNtPath (mkdir sess "")
expectNtErr "delete empty" InvalidNtPath (deletePath sess "")
expectNtErr "readFile empty" InvalidNtPath (readFile sess "")
expectNtErr "writeFile empty" InvalidNtPath (writeFile sess "" [||])
let rootStat = expectNtOk "stat root" (stat sess "")
assertEq "rootStat kind" Dir rootStat.Kind
let _ = expectNtOk "list root" (listDir sess ".")

// Escape attempts through NtVfsSession never touch otherGrant.
expectNtErr "session reject drive letter" InvalidNtPath (readFile sess @"C:\other\secret.txt")
expectNtErr "session reject traversal" InvalidNtPath (readFile sess @"..\other\secret.txt")
expectNtErr "session reject unc" InvalidNtPath (readFile sess @"\\host\other\secret.txt")
expectNtErr "session reject ads" InvalidNtPath (writeFile sess "hive.dat:ads" (ascii "x"))
assertEq "other untouched" "TOP-SECRET" (text (expectScopeOk "verify other" (VfsScope.read otherGrant "secret.txt")))

// mkdir, writeAt, flush, readAt with offsets & sparse gap
let memFs2 = MemFs()
memFs2.SeedDir [| "nt" |]
let prov2 = memFs2.RangeProvider
let g2 = expectScopeOk "issue g2" (VfsScope.issueRootGrant prov2 201L "nt" ReadWrite 4096L 128)
let s = expectNtOk "create s" (createSession g2)

expectNtOk "mkdir System32" (mkdir s "System32")
expectNtOk "mkdir System32\\config" (mkdir s @"System32\config")
let hW = expectNtOk "open write trunc" (openFile s @"\??\System32\config\SYSTEM" OpenWriteTruncate)
assertEq "open count 1" 1 (openHandleCount s)
expectNtErr "OpenWriteTruncate denies readAt" (Scope Denied) (readAt s hW 0L 4)
assertEq "writeAt hello" 5 (expectNtOk "writeAt hello" (writeAt s hW 0L (ascii "hello")))
assertEq "writeAt world at 7" 5 (expectNtOk "writeAt sparse" (writeAt s hW 7L (ascii "world")))
expectNtOk "flush hW" (flush s hW)
expectNtOk "close hW" (closeFile s hW)
assertEq "open count 0" 0 (openHandleCount s)

let hR = expectNtOk "open read" (openFile s @"System32\config\SYSTEM" OpenRead)
expectNtErr "OpenRead denies writeAt" (Scope Denied) (writeAt s hR 0L (ascii "no"))
expectNtErr "OpenRead denies truncate" (Scope Denied) (truncate s hR 0L)
let part1 = expectNtOk "readAt 0..5" (readAt s hR 0L 5)
assertEq "part1" "hello" (text part1)
let gap = expectNtOk "readAt gap" (readAt s hR 5L 2)
assertEq "gap zero-filled" [| 0uy; 0uy |] gap
let part2 = expectNtOk "readAt 7..10" (readAt s hR 7L 10)
assertEq "part2 clamped at EOF" "world" (text part2)
let atEof = expectNtOk "readAt EOF" (readAt s hR 12L 5)
assertEq "atEof empty" 0 atEof.Length
expectNtErr "readAt past EOF" OffsetOutOfRange (readAt s hR 13L 1)
expectNtErr "readAt negative offset" OffsetOutOfRange (readAt s hR -1L 1)
expectNtErr "readAt negative len" OffsetOutOfRange (readAt s hR 0L -1)
expectNtOk "close hR" (closeFile s hR)

// Closed handle and invalid handle rejection
expectNtErr "read closed handle" HandleClosed (readAt s hR 0L 1)
expectNtErr "close twice" HandleClosed (closeFile s hR)
expectNtErr "invalid handle 0" InvalidHandle (readAt s 0 0L 1)
expectNtErr "invalid handle -5" InvalidHandle (readAt s -5 0L 1)
expectNtErr "invalid handle 999" InvalidHandle (readAt s 999 0L 1)
expectNtErr "invalid never-opened" InvalidHandle (readAt s ((1 <<< 8) ||| 60) 0L 1)

// OpenReadWrite: overwrite grow & shrink via truncate
let hRW = expectNtOk "open rw" (openFile s @"System32\config\SYSTEM" OpenReadWrite)
expectNtOk "rw overwrite middle" (writeAt s hRW 5L (ascii "--"))
assertEq "rw read full" "hello--world" (text (expectNtOk "rw readAt" (readAt s hRW 0L 64)))
expectNtOk "rw shrink to 5" (truncate s hRW 5L)
assertEq "rw stat shrunk" 5L (expectNtOk "stat shrunk" (stat s @"System32\config\SYSTEM")).Size
expectNtOk "rw grow to 9" (truncate s hRW 9L)
let grown = expectNtOk "rw read grown" (readAt s hRW 0L 20)
assertEq "rw grown bytes" [| byte 'h'; byte 'e'; byte 'l'; byte 'l'; byte 'o'; 0uy; 0uy; 0uy; 0uy |] grown
expectNtOk "close hRW" (closeFile s hRW)

// Whole-file helpers (writeFile grow/shrink/0-byte, readFile)
expectNtOk "writeFile 10" (writeFile s @"System32\boot.ini" (ascii "0123456789"))
assertEq "readFile 10" "0123456789" (text (expectNtOk "readFile 10" (readFile s @"System32\boot.ini")))
expectNtOk "writeFile shrink 3" (writeFile s @"System32\boot.ini" (ascii "abc"))
assertEq "readFile 3" "abc" (text (expectNtOk "readFile 3" (readFile s @"System32\boot.ini")))
expectNtOk "writeFile 0" (writeFile s @"System32\boot.ini" [||])
assertEq "stat 0" 0L (expectNtOk "stat 0" (stat s @"System32\boot.ini")).Size

// listDir and deletePath (NotEmpty then delete file then delete dir)
let entries = expectNtOk "list System32" (listDir s "System32")
assertEq "System32 entry count" 2 entries.Length
expectNtErr "delete non-empty dir" (Scope NotEmpty) (deletePath s @"System32\config")
expectNtOk "delete SYSTEM" (deletePath s @"System32\config\SYSTEM")
expectNtOk "delete empty config dir" (deletePath s @"System32\config")
expectNtOk "delete boot.ini" (deletePath s @"System32\boot.ini")

// Handle exhaustion (64 handles) and slot reuse + stale handle rejection
expectNtOk "writeFile slotfile" (writeFile s "slot.txt" (ascii "ok"))
let handles = Array.zeroCreate<int> maxHandles
for i = 0 to maxHandles - 1 do
    handles.[i] <- expectNtOk (sprintf "open #%d" i) (openFile s "slot.txt" OpenRead)
assertEq "open count 64" maxHandles (openHandleCount s)
expectNtErr "65th handle fails" TooManyHandles (openFile s "slot.txt" OpenRead)
// Closing 1 frees a slot; reusing it invalidates the old handle ID.
let freedOld = handles.[0]
expectNtOk "close #0" (closeFile s freedOld)
let reopened = expectNtOk "reopen slot" (openFile s "slot.txt" OpenRead)
assertTrue "distinct generation on reused slot" (reopened <> freedOld)
expectNtErr "stale old handle rejected" HandleClosed (readAt s freedOld 0L 2)
assertEq "reopened reads ok" "ok" (text (expectNtOk "read reopened" (readAt s reopened 0L 2)))
expectNtOk "close reopened" (closeFile s reopened)
for i = 1 to maxHandles - 1 do
    expectNtOk (sprintf "close #%d" i) (closeFile s handles.[i])
assertEq "open count back to 0" 0 (openHandleCount s)

// Failed open does not leak a handle slot.
expectNtErr "open missing" (Scope NotFound) (openFile s "missing.txt" OpenRead)
expectNtErr "open dir" (Scope IsDirectory) (openFile s "System32" OpenRead)
assertEq "no leak after failed opens" 0 (openHandleCount s)

// closeSession tears down open handles cleanly.
let hLive = expectNtOk "open before closeSession" (openFile s "slot.txt" OpenRead)
closeSession s
assertEq "open count 0 after closeSession" 0 (openHandleCount s)
expectNtErr "read after closeSession" HandleClosed (readAt s hLive 0L 1)
expectNtErr "stat after closeSession" (Scope Revoked) (stat s "")

// Without a truncate hook, truncate falls back to a whole-file replace.
let rewriteFs = MemFs()
let rewriteProv =
    VfsScope.createProviderWithReadRange rewriteFs.Store
        (fun segs offset len -> rewriteFs.ReadRange segs offset len)
let rewriteGrant = expectScopeOk "issue rewriteGrant" (VfsScope.issueRootGrant rewriteProv 202L "" ReadWrite 64L 4)
expectScopeOk "seed rewrite file" (VfsScope.write rewriteGrant "a.txt" (ascii "abcdef"))
let rewriteSess = expectNtOk "create rewriteSess" (createSession rewriteGrant)
let hRewrite = expectNtOk "open rewrite file" (openFile rewriteSess "a.txt" OpenReadWrite)
rewriteFs.ResetCounters()
expectNtOk "rewrite shrink" (truncate rewriteSess hRewrite 3L)
expectNtOk "rewrite grow" (truncate rewriteSess hRewrite 5L)
assertEq "rewrite uses whole-file writes" 2 rewriteFs.WriteCalls
expectNtErr "rewrite over quota" (Scope QuotaExceeded) (truncate rewriteSess hRewrite 65L)
rewriteFs.SetFailNextWrite true
expectNtErr "rewrite backend err" (Scope BackendError) (truncate rewriteSess hRewrite 1L)
assertEq "rewrite contents" [| byte 'a'; byte 'b'; byte 'c'; 0uy; 0uy |]
    (expectNtOk "read rewrite file" (readAt rewriteSess hRewrite 0L 64))
closeSession rewriteSess

// ============================================================================
// 3. Capability enforcement: RO grant, quota exceeded, immediate revocation
// ============================================================================
let memFs3 = MemFs()
memFs3.SeedDir [| "cap" |]
let prov3 = memFs3.RangeProvider
let capRw = expectScopeOk "issue capRw" (VfsScope.issueRootGrant prov3 301L "cap" ReadWrite 64L 2)
let capRo = expectScopeOk "narrow capRo" (VfsScope.narrow capRw 302L "" ReadOnly 64L 2)
expectScopeOk "seed cap file" (VfsScope.write capRw "base.txt" (fill 40 0x41uy))

let sRo = expectNtOk "create sRo" (createSession capRo)
assertEq "sRo read ok" 40 (expectNtOk "sRo readFile" (readFile sRo "base.txt")).Length
memFs3.ResetCounters()
expectNtErr "sRo deny writeFile" (Scope Denied) (writeFile sRo "x.txt" (ascii "no"))
expectNtErr "sRo deny OpenWriteTruncate" (Scope Denied) (openFile sRo "base.txt" OpenWriteTruncate)
expectNtErr "sRo deny OpenReadWrite" (Scope Denied) (openFile sRo "base.txt" OpenReadWrite)
expectNtErr "sRo deny mkdir" (Scope Denied) (mkdir sRo "sub")
expectNtErr "sRo deny deletePath" (Scope Denied) (deletePath sRo "base.txt")
assertEq "sRo zero backend writes" 0 memFs3.WriteCalls
assertEq "sRo zero backend mkdirs" 0 memFs3.MkdirCalls
assertEq "sRo zero backend deletes" 0 memFs3.DeleteCalls

// Quota enforcement (byte & entry limits) leaves prior state untouched.
let sRw = expectNtOk "create sRw" (createSession capRw)
let hQ = expectNtOk "open base rw" (openFile sRw "base.txt" OpenReadWrite)
// 40 / 64 bytes used; growing to 65 bytes fails cleanly.
expectNtErr "writeAt over quota" (Scope QuotaExceeded) (writeAt sRw hQ 40L (fill 25 0x42uy))
assertEq "handle data untouched after quota err" 40 (expectNtOk "readAt after quota err" (readAt sRw hQ 0L 100)).Length
assertEq "store untouched after quota err" 40L (expectNtOk "stat after quota err" (stat sRw "base.txt")).Size
expectNtErr "truncate over quota" (Scope QuotaExceeded) (truncate sRw hQ 65L)
expectNtOk "writeAt exact quota 64" (writeAt sRw hQ 40L (fill 24 0x43uy)) |> ignore
expectNtOk "writeFile second entry 0B" (writeFile sRw "second.txt" [||])
// Now 2/2 entries used; new file or mkdir fails EntryLimitExceeded.
expectNtErr "entry limit writeFile" (Scope EntryLimitExceeded) (writeFile sRw "third.txt" [||])
expectNtErr "entry limit openFile trunc" (Scope EntryLimitExceeded) (openFile sRw "third.txt" OpenWriteTruncate)
expectNtErr "entry limit mkdir" (Scope EntryLimitExceeded) (mkdir sRw "dir3")
// Backend failure propagates without corrupting handle buffer.
memFs3.SetFailNextWrite true
expectNtErr "backend err on truncate" (Scope BackendError) (truncate sRw hQ 10L)
assertEq "handle still 64B after backend err" 64 (expectNtOk "readAt after backend err" (readAt sRw hQ 0L 100)).Length

// Revoking the VfsScope.Grant immediately cuts off open handles and all new ops.
VfsScope.revoke capRw
memFs3.ResetCounters()
expectNtErr "revoked readAt" (Scope Revoked) (readAt sRw hQ 0L 1)
expectNtErr "revoked writeAt" (Scope Revoked) (writeAt sRw hQ 0L (ascii "x"))
expectNtErr "revoked truncate" (Scope Revoked) (truncate sRw hQ 1L)
expectNtErr "revoked flush" (Scope Revoked) (flush sRw hQ)
expectNtErr "revoked closeFile" (Scope Revoked) (closeFile sRw hQ)
expectNtErr "revoked stat" (Scope Revoked) (stat sRw "")
expectNtErr "revoked listDir" (Scope Revoked) (listDir sRw "")
expectNtErr "revoked openFile" (Scope Revoked) (openFile sRw "base.txt" OpenRead)
expectNtErr "revoked readFile" (Scope Revoked) (readFile sRw "base.txt")
expectNtErr "revoked writeFile" (Scope Revoked) (writeFile sRw "base.txt" [||])
expectNtErr "revoked mkdir" (Scope Revoked) (mkdir sRw "sub")
expectNtErr "revoked deletePath" (Scope Revoked) (deletePath sRw "base.txt")
expectNtErr "revoked createSession" (Scope Revoked) (createSession capRw)
// Narrowed child sRo is also immediately revoked.
expectNtErr "cascaded revoked child readFile" (Scope Revoked) (readFile sRo "base.txt")
assertEq "revoked zero backend writes" 0 memFs3.WriteCalls
assertEq "revoked zero backend mkdirs" 0 memFs3.MkdirCalls
assertEq "revoked zero backend deletes" 0 memFs3.DeleteCalls

// ============================================================================
// 3b. Case-insensitive resolution, ambiguity, invalid listings, creation races
// ============================================================================
let caseFs = MemFs()
caseFs.SeedDir [| "game"; "Content"; "Paks"; "Win64" |]
caseFs.SeedDir [| "outside" |]
let caseProv = caseFs.RangeProvider
let caseGrant = expectScopeOk "issue caseGrant" (VfsScope.issueRootGrant caseProv 401L "game" ReadWrite 4096L 64)
let caseRo = expectScopeOk "narrow caseRo" (VfsScope.narrow caseGrant 402L "" ReadOnly 4096L 64)
expectScopeOk "seed Base.Pak" (VfsScope.write caseGrant "Content/Paks/Win64/Base.Pak" (ascii "pakdata"))
let cs = expectNtOk "create cs" (createSession caseGrant)

assertEq "nested case readFile" "pakdata"
    (text (expectNtOk "nested case readFile" (readFile cs @"\??\CONTENT\paks\WIN64\base.PAK")))
assertEq "nested case stat" 7L (expectNtOk "nested case stat" (stat cs @"content\PAKS\win64\BASE.pak")).Size
let caseList = expectNtOk "nested case list" (listDir cs @"content\paks\win64")
assertEq "listing keeps stored spelling" "Base.Pak" caseList.[0].Name
let hCase = expectNtOk "nested case open" (openFile cs @"cOnTeNt\pAkS\wIn64\bAsE.pAk" OpenReadWrite)
assertEq "case handle write" 3 (expectNtOk "case handle write" (writeAt cs hCase 0L (ascii "PAK")))
assertEq "case handle hit stored file" "PAKdata"
    (text (expectScopeOk "stored after case write" (VfsScope.read caseGrant "Content/Paks/Win64/Base.Pak")))
expectNtOk "close hCase" (closeFile cs hCase)

// Replacing through another spelling keeps the stored one and adds no sibling.
expectNtOk "case writeFile" (writeFile cs @"CONTENT\PAKS\WIN64\BASE.PAK" (ascii "v2"))
let caseList2 = expectNtOk "list after case writeFile" (listDir cs @"Content\Paks\Win64")
assertEq "no case-variant sibling" [| "Base.Pak" |] (caseList2 |> Array.map (fun e -> e.Name))
expectNtErr "mkdir case-variant" (Scope AlreadyExists) (mkdir cs "CONTENT")

// A new leaf keeps its requested spelling under the stored parent spelling.
expectNtOk "create new leaf" (writeFile cs @"content\paks\NewSave.Dat" (ascii "s"))
assertEq "new leaf spelling" "s"
    (text (expectScopeOk "stored new leaf" (VfsScope.read caseGrant "Content/Paks/NewSave.Dat")))
expectNtOk "mkdir under case parent" (mkdir cs @"CONTENT\Movies")
assertEq "stored mkdir" Dir (expectScopeOk "stat Movies" (VfsScope.stat caseGrant "Content/Movies")).Kind
let hNew = expectNtOk "rw creates leaf" (openFile cs @"content\movies\Intro.bik" OpenReadWrite)
expectNtOk "close hNew" (closeFile cs hNew)
expectNtOk "case delete" (deletePath cs @"CONTENT\MOVIES\INTRO.BIK")
expectScopeErr "deleted by stored name" NotFound (VfsScope.stat caseGrant "Content/Movies/Intro.bik")

// Only the leaf may be new, only for creating operations, and never outside.
caseFs.ResetCounters()
expectNtErr "missing parent write" (Scope NotFound) (writeFile cs @"nodir\a.txt" (ascii "x"))
expectNtErr "missing parent open" (Scope NotFound) (openFile cs @"nodir\a.txt" OpenWriteTruncate)
expectNtErr "missing leaf read" (Scope NotFound) (openFile cs @"content\nope.bin" OpenRead)
expectNtErr "missing leaf delete" (Scope NotFound) (deletePath cs @"content\nope.bin")
expectNtErr "file as parent" (Scope NotDirectory) (writeFile cs @"content\paks\newsave.dat\x" (ascii "x"))
expectNtErr "sibling of root unreachable" (Scope NotFound) (listDir cs "outside")
expectNtErr "traversal rejected" InvalidNtPath (readFile cs @"content\..\..\outside")
let csRo = expectNtOk "create csRo" (createSession caseRo)
assertEq "ro case read" "v2" (text (expectNtOk "ro case read" (readFile csRo @"content\paks\win64\base.pak")))
expectNtErr "ro case write" (Scope Denied) (writeFile csRo @"content\paks\win64\base.pak" (ascii "x"))
expectNtErr "ro denied before lookup" (Scope Denied) (writeFile csRo @"nodir\a.txt" (ascii "x"))
expectNtErr "ro case delete" (Scope Denied) (deletePath csRo @"content\paks\win64\base.pak")
assertEq "rejected ops never write" 0 caseFs.WriteCalls
assertEq "rejected ops never delete" 0 caseFs.DeleteCalls

// Ambiguity fails closed for leaves and parents, even for an exact spelling.
caseFs.SeedDir [| "game"; "Mods" |]
caseFs.SeedDir [| "game"; "mods" |]
expectScopeOk "seed Mods/a" (VfsScope.write caseGrant "Mods/a.txt" (ascii "a"))
expectScopeOk "seed cfg" (VfsScope.write caseGrant "Content/Cfg.ini" (ascii "1"))
expectScopeOk "seed CFG" (VfsScope.write caseGrant "Content/CFG.INI" (ascii "2"))
caseFs.ResetCounters()
for p in [ @"content\cfg.ini"; @"Content\Cfg.ini"; @"Mods\a.txt" ] do
    expectNtErr ("ambiguous read " + p) (Scope InvalidPath) (readFile cs p)
    expectNtErr ("ambiguous stat " + p) (Scope InvalidPath) (stat cs p)
    expectNtErr ("ambiguous open " + p) (Scope InvalidPath) (openFile cs p OpenRead)
    expectNtErr ("ambiguous trunc " + p) (Scope InvalidPath) (openFile cs p OpenWriteTruncate)
    expectNtErr ("ambiguous write " + p) (Scope InvalidPath) (writeFile cs p (ascii "x"))
    expectNtErr ("ambiguous delete " + p) (Scope InvalidPath) (deletePath cs p)
expectNtErr "ambiguous mkdir" (Scope InvalidPath) (mkdir cs "MODS")
assertEq "ambiguity never writes" 0 caseFs.WriteCalls
assertEq "ambiguity never deletes" 0 caseFs.DeleteCalls
assertEq "no handles leaked" 0 (openHandleCount cs)

// A listing name that is not a single valid component poisons its directory.
for bad in [ ""; "."; ".."; "../outside"; @"a\b"; "a\000b"; "a\x7f"; String.replicate 256 "n" ] do
    let badFs = MemFs()
    badFs.SeedDir [| "g" |]
    let inner = badFs.Store
    let badStore : BackingStore =
        { inner with
            List = fun segs ->
                match inner.List segs with
                | VfsScope.Ok entries ->
                    let extra : DirEntry = { Name = bad; Kind = File; Size = 0L }
                    VfsScope.Ok (Array.append entries [| extra |])
                | VfsScope.Err e -> VfsScope.Err e }
    let badGrant =
        expectScopeOk "issue badGrant"
            (VfsScope.issueRootGrant (VfsScope.createProvider badStore) 403L "g" ReadWrite 4096L 64)
    expectScopeOk "seed ok.txt" (VfsScope.write badGrant "ok.txt" (ascii "ok"))
    badFs.ResetCounters()
    let badSess = expectNtOk "create badSess" (createSession badGrant)
    let label = sprintf "invalid listing name %A" bad
    expectNtErr (label + " read") (Scope BackendError) (readFile badSess "ok.txt")
    expectNtErr (label + " list") (Scope BackendError) (listDir badSess "")
    expectNtErr (label + " create") (Scope BackendError) (writeFile badSess "new.txt" (ascii "x"))
    assertEq (label + " no writes") 0 badFs.WriteCalls

// A case variant that appears while a leaf is being created is detected.
let raceFs = MemFs()
raceFs.SeedDir [| "g" |]
let raceInner = raceFs.Store
let raceStore : BackingStore =
    { raceInner with
        WriteFile = fun segs data ->
            match raceInner.WriteFile segs data with
            | VfsScope.Ok () -> raceInner.WriteFile [| "g"; "SAVE.DAT" |] (ascii "other")
            | VfsScope.Err e -> VfsScope.Err e }
let raceGrant =
    expectScopeOk "issue raceGrant"
        (VfsScope.issueRootGrant (VfsScope.createProvider raceStore) 404L "g" ReadWrite 4096L 64)
let raceSess = expectNtOk "create raceSess" (createSession raceGrant)
expectNtErr "raced create" (Scope InvalidPath) (openFile raceSess "save.dat" OpenReadWrite)
assertEq "raced create leaks no handle" 0 (openHandleCount raceSess)
assertEq "racing file untouched" "other"
    (text (expectScopeOk "read racing file" (VfsScope.read raceGrant "SAVE.DAT")))

// ============================================================================
// 3c. Files over 4 GiB: whole-file reads always fail, range reads work
// ============================================================================
let bigInitial = 5L * 1024L * 1024L * 1024L + 123L
let mutable bigSize = bigInitial
let mutable bigSalt = 0L
let mutable wholeReads = 0
let mutable rangeReads = 0
let mutable bigWrites = 0
let bigBytes (offset: int64) (len: int) =
    Array.init len (fun i -> byte ((offset + int64 i + bigSalt) % 251L))
let bigStore : BackingStore =
    { Stat = fun segs ->
        match segs with
        | [||] | [| "Data" |] -> VfsScope.Ok { Kind = Dir; Size = 0L }
        | [| "Data"; "Huge.pak" |] -> VfsScope.Ok { Kind = File; Size = bigSize }
        | _ -> VfsScope.Err NotFound
      List = fun segs ->
        match segs with
        | [||] -> VfsScope.Ok [| { Name = "Data"; Kind = Dir; Size = 0L } |]
        | [| "Data" |] -> VfsScope.Ok [| { Name = "Huge.pak"; Kind = File; Size = bigSize } |]
        | _ -> VfsScope.Err NotFound
      ReadFile = fun _ ->
        wholeReads <- wholeReads + 1
        VfsScope.Err BackendError
      WriteFile = fun _ _ ->
        bigWrites <- bigWrites + 1
        VfsScope.Err BackendError
      Delete = fun _ -> VfsScope.Err BackendError
      Mkdir = fun _ -> VfsScope.Err BackendError }
let bigRange (_: string[]) (offset: int64) (len: int) : ScopeResult<byte[]> =
    rangeReads <- rangeReads + 1
    if offset < 0L || offset > bigSize then VfsScope.Err BackendError
    else VfsScope.Ok (bigBytes offset (int (min (int64 len) (bigSize - offset))))
let bigGrant =
    expectScopeOk "issue bigGrant"
        (VfsScope.issueRootGrant (VfsScope.createProviderWithReadRange bigStore bigRange) 501L "" ReadWrite 0x7FFFFFFFFFFFL 64)
let bigSess = expectNtOk "create bigSess" (createSession bigGrant)
let hBig = expectNtOk "open huge" (openFile bigSess @"DATA\huge.PAK" OpenRead)
assertEq "open reads no contents" 0 (wholeReads + rangeReads)
assertEq "huge stat" bigInitial (expectNtOk "huge stat" (stat bigSess @"data\HUGE.pak")).Size
for off in [ 0L; 0x7FFFFFF8L; 0xFFFFFFF8L; 0x100000001L ] do
    assertEq (sprintf "huge read at %d" off) (bigBytes off 16)
        (expectNtOk (sprintf "huge read at %d" off) (readAt bigSess hBig off 16))
assertEq "huge tail clamped" (bigBytes (bigInitial - 5L) 5)
    (expectNtOk "huge tail" (readAt bigSess hBig (bigInitial - 5L) 64))
assertEq "huge at EOF" 0 (expectNtOk "huge at EOF" (readAt bigSess hBig bigInitial 16)).Length
expectNtErr "huge past EOF" OffsetOutOfRange (readAt bigSess hBig (bigInitial + 1L) 1)
// The open handle follows the current contents and size.
bigSalt <- 7L
assertEq "huge sees new contents" (bigBytes 0x100000001L 8)
    (expectNtOk "huge new contents" (readAt bigSess hBig 0x100000001L 8))
bigSize <- 100L
expectNtErr "huge after shrink" OffsetOutOfRange (readAt bigSess hBig 101L 1)
bigSize <- bigInitial
expectNtOk "close huge" (closeFile bigSess hBig)
// Without a range-write hook, writes to files over the size cap are refused.
let hBigRw = expectNtOk "open huge rw" (openFile bigSess @"data\huge.pak" OpenReadWrite)
expectNtErr "huge write needs range hook" OffsetOutOfRange (writeAt bigSess hBigRw 0L (ascii "x"))
expectNtErr "write past cap" OffsetOutOfRange (writeAt bigSess hBigRw (int64 maxFileSize) (ascii "x"))
expectNtErr "truncate past cap" OffsetOutOfRange (truncate bigSess hBigRw (int64 maxFileSize + 1L))
assertEq "huge file never read whole" 0 wholeReads
assertEq "huge file never written" 0 bigWrites

// ============================================================================
// 3d. Range-write provider: no whole-file I/O, real flush, short writes
// ============================================================================
let struct (durInner, durRename, durTruncate, durRange) = VfsScope.memStoreWithHooks ()
let mutable durWholeReads = 0
let mutable durWholeWrites = 0
let mutable durFlushes = 0
let mutable durFlushOk = true
let mutable durTruncateOk = true
let mutable durMaxWrite = Int32.MaxValue
let durStore : BackingStore =
    { durInner with
        ReadFile = fun _ ->
            durWholeReads <- durWholeReads + 1
            VfsScope.Err BackendError
        WriteFile = fun segs data ->
            if data.Length > 0 then durWholeWrites <- durWholeWrites + 1
            durInner.WriteFile segs data }
let durTruncateHook (segs: string[]) (size: int64) : ScopeResult<unit> =
    if durTruncateOk then durTruncate segs size else VfsScope.Err BackendError
let durWriteRange (segs: string[]) (offset: int64) (data: byte[]) : ScopeResult<int> =
    match durInner.ReadFile segs with
    | VfsScope.Err e -> VfsScope.Err e
    | VfsScope.Ok old ->
        let take = min data.Length durMaxWrite
        let next = Array.zeroCreate<byte> (max old.Length (int offset + take))
        Array.blit old 0 next 0 old.Length
        Array.blit data 0 next (int offset) take
        match durInner.WriteFile segs next with
        | VfsScope.Ok () -> VfsScope.Ok take
        | VfsScope.Err e -> VfsScope.Err e
let durFlush () =
    durFlushes <- durFlushes + 1
    durFlushOk
let durProv = VfsScope.createDurableProvider durStore durRename durTruncateHook durRange durWriteRange durRename durFlush
let durGrant = expectScopeOk "issue durGrant" (VfsScope.issueRootGrant durProv 601L "" ReadWrite 4096L 64)
let durSess = expectNtOk "create durSess" (createSession durGrant)
let hDur = expectNtOk "open durable" (openFile durSess "Save.dat" OpenReadWrite)
assertEq "durable write" 6 (expectNtOk "durable write" (writeAt durSess hDur 0L (ascii "abcdef")))
let hDurR = expectNtOk "open second handle" (openFile durSess "SAVE.DAT" OpenRead)
assertEq "durable overwrite" 2 (expectNtOk "durable overwrite" (writeAt durSess hDur 2L (ascii "XY")))
assertEq "second handle sees write" "abXYef" (text (expectNtOk "second handle read" (readAt durSess hDurR 0L 64)))
expectNtOk "durable truncate" (truncate durSess hDur 3L)
assertEq "second handle sees truncate" "abX" (text (expectNtOk "read truncated" (readAt durSess hDurR 0L 64)))
durTruncateOk <- false
expectNtErr "durable truncate failure is final" (Scope BackendError) (truncate durSess hDur 1L)
durMaxWrite <- 2
assertEq "short write count" 2 (expectNtOk "short write" (writeAt durSess hDur 0L (ascii "1234")))
expectNtOk "flush durable" (flush durSess hDur)
assertEq "flush reached provider" 1 durFlushes
expectNtOk "flush read handle" (flush durSess hDurR)
assertEq "read handle needs no flush" 1 durFlushes
durFlushOk <- false
expectNtErr "flush failure reported" (Scope BackendError) (flush durSess hDur)
assertEq "durable no whole reads" 0 durWholeReads
assertEq "durable no whole writes" 0 durWholeWrites

// ============================================================================
// 4. 512-byte sector adapter over 4 KiB block backend
// ============================================================================
let numBlocks = 4
let backing = Array.init (numBlocks * blockBytes) (fun i -> byte ((i * 7 + 3) &&& 0xFF))
let mutable flushCount = 0
let mutable failRead = false
let mutable failWrite = false
let mutable failFlush = false
let mutable write4kCalls = 0

let read4k (blk: int64) (dst: byte[]) (off: int) : bool =
    if failRead || blk < 0L || blk >= int64 numBlocks || off < 0 || off > dst.Length - blockBytes then false
    else
        Array.blit backing (int blk * blockBytes) dst off blockBytes
        true

let write4k (blk: int64) (src: byte[]) (off: int) : bool =
    write4kCalls <- write4kCalls + 1
    if failWrite || blk < 0L || blk >= int64 numBlocks || off < 0 || off > src.Length - blockBytes then false
    else
        Array.blit src off backing (int blk * blockBytes) blockBytes
        true

let flushBlk () : bool =
    flushCount <- flushCount + 1
    not failFlush

let disk = diskFromBlockOps (int64 numBlocks) read4k write4k flushBlk
assertEq "sector count" (int64 (numBlocks * 8)) disk.SectorCount

// Snapshot initial backing to verify unaligned single-sector writes preserve 7 siblings.
let origBacking = Array.copy backing

let pat3 = Array.init ntSectorBytes (fun i -> byte (0xA0 + (i &&& 0x1F)))
let pat7 = Array.init ntSectorBytes (fun i -> byte (0xC0 + (i &&& 0x1F)))
let pat9 = Array.init ntSectorBytes (fun i -> byte (0xE0 + (i &&& 0x1F)))

// Write with non-zero src offset into sector 3 (block 0), sector 7 (block 0), sector 9 (block 1).
let srcWrap = Array.zeroCreate<byte> (ntSectorBytes + 16)
Array.blit pat3 0 srcWrap 11 ntSectorBytes
assertTrue "write sector 3" (disk.WriteSector 3L srcWrap 11)
assertTrue "write sector 7" (disk.WriteSector 7L pat7 0)
assertTrue "write sector 9" (disk.WriteSector 9L pat9 0)

let dstWrap = Array.zeroCreate<byte> (ntSectorBytes + 16)
for lba in 0 .. (numBlocks * 8 - 1) do
    assertTrue (sprintf "read sector %d" lba) (disk.ReadSector (int64 lba) dstWrap 5)
    let got = Array.sub dstWrap 5 ntSectorBytes
    let expected =
        match lba with
        | 3 -> pat3
        | 7 -> pat7
        | 9 -> pat9
        | _ -> Array.sub origBacking (lba * ntSectorBytes) ntSectorBytes
    assertEq (sprintf "sector %d exact bytes" lba) expected got

// Bounds checks
let small = Array.zeroCreate<byte> 511
let exact = Array.zeroCreate<byte> 512
assertTrue "neg lba read" (not (disk.ReadSector -1L exact 0))
assertTrue "oob lba read" (not (disk.ReadSector disk.SectorCount exact 0))
assertTrue "neg lba write" (not (disk.WriteSector -1L exact 0))
assertTrue "oob lba write" (not (disk.WriteSector disk.SectorCount exact 0))
assertTrue "short dst" (not (disk.ReadSector 0L small 0))
assertTrue "short src" (not (disk.WriteSector 0L small 0))
assertTrue "neg dst off" (not (disk.ReadSector 0L exact -1))
assertTrue "neg src off" (not (disk.WriteSector 0L exact -1))
assertTrue "dst off overflow" (not (disk.ReadSector 0L exact 1))
assertTrue "src off overflow" (not (disk.WriteSector 0L exact 1))

// Backend read failure aborts write without issuing write4k.
write4kCalls <- 0
failRead <- true
assertTrue "write fails when read4k fails" (not (disk.WriteSector 0L exact 0))
assertEq "no write4k on read failure" 0 write4kCalls
failRead <- false

// Backend write failure propagates.
failWrite <- true
assertTrue "write propagates write4k failure" (not (disk.WriteSector 0L exact 0))
failWrite <- false

// Flush propagation
assertTrue "flush ok" (disk.Flush())
assertEq "flush count 1" 1 flushCount
failFlush <- true
assertTrue "flush fail propagates" (not (disk.Flush()))
assertEq "flush count 2" 2 flushCount
failFlush <- false

// Degenerate zero/negative block count
let emptyDisk = diskFromBlockOps 0L read4k write4k flushBlk
assertEq "empty disk sectors" 0L emptyDisk.SectorCount
assertTrue "empty disk read false" (not (emptyDisk.ReadSector 0L exact 0))
assertTrue "empty disk write false" (not (emptyDisk.WriteSector 0L exact 0))
assertTrue "empty disk flush false" (not (emptyDisk.Flush()))

// ============================================================================
// 5. Disk/media request validation (the predicates NtServices dispatches on)
// ============================================================================
let maxInstall = 0x7fffffffL

for (capacity, expected) in
    [ Int64.MinValue, false; -1L, false; 0L, false; 1L, true
      maxInstall - 1L, true; maxInstall, true; maxInstall + 1L, false
      0x100000001L, false; Int64.MaxValue, false ] do
    assertEq (sprintf "install capacity %d" capacity) expected (installCapacityOk capacity)

for (capacity, expected) in
    [ Int64.MinValue, false; -1L, false; 0L, false; 1L, true
      262143L, true; 262144L, true; 262145L, false
      0x100000001L, false; Int64.MaxValue, false ] do
    assertEq (sprintf "profile capacity %d" capacity) expected (profileCapacityOk capacity)

for (payload, expected) in
    [ Int32.MinValue, 0; -1, 0; 0, 1; 1, 2; 7, 8; 8, 0; 0x100, 0; 0xfffff, 0; Int32.MaxValue, 0 ] do
    assertEq (sprintf "install count %d" payload) expected (installCount payload)

for (capacity, first, count, expected) in
    [ // Count bounds
      100L, 0L, Int32.MinValue, false
      100L, 0L, -1, false
      100L, 0L, 0, false
      100L, 0L, 1, true
      100L, 0L, 8, true
      100L, 0L, 9, false
      100L, 0L, Int32.MaxValue, false
      // First sector and end of media
      100L, -1L, 1, false
      100L, -8L, 8, false
      100L, 99L, 1, true
      100L, 100L, 1, false
      100L, 92L, 8, true
      100L, 93L, 8, false
      // Media shorter than the read
      1L, 0L, 1, true
      1L, 0L, 2, false
      7L, 0L, 8, false
      8L, 0L, 8, true
      // Largest media, u32 LBAs read as negative or wide, and overflow
      maxInstall, maxInstall - 1L, 1, true
      maxInstall, maxInstall, 1, false
      maxInstall, maxInstall - 8L, 8, true
      maxInstall, maxInstall - 7L, 8, false
      maxInstall, 0x80000000L, 1, false
      maxInstall, 0xffffffffL, 8, false
      maxInstall, int64 Int32.MinValue, 1, false
      maxInstall, Int64.MaxValue, 8, false
      maxInstall, Int64.MinValue, 8, false
      // Invalid capacity is never readable
      0L, 0L, 1, false; -1L, 0L, 1, false
      maxInstall + 1L, 0L, 1, false
      Int64.MaxValue, 0L, 1, false
      Int64.MinValue, 0L, 8, false ] do
    assertEq (sprintf "install range cap=%d first=%d count=%d" capacity first count)
        expected (installRangeOk capacity first count)

for (capacity, lba, expected) in
    [ 1L, 0, true
      1L, 1, false
      100L, -1, false
      100L, Int32.MinValue, false
      100L, 99, true
      100L, 100, false
      262144L, 262143, true
      262144L, 262144, false
      262144L, 0xfffff, false
      262144L, Int32.MaxValue, false
      262145L, 0, false
      0L, 0, false; -1L, 0, false
      Int64.MaxValue, 0, false ] do
    assertEq (sprintf "profile lba cap=%d lba=%d" capacity lba) expected (profileLbaOk capacity lba)

// Every namespace and selector, including words with the sign bit set, has at
// most one owner, and the payload never changes it.
for ns in 0 .. 255 do
    for selector in 0 .. 15 do
        let expected =
            (ns = 0x3d && selector <= 4,
             ns = 0x37 && selector <= 4,
             ns = 0x3d && selector >= 5 && selector <= 9)
        for payload in [ 0; 1; 7; 8; 0x3ffff; 0x40000; 0xfffff ] do
            let word = (ns <<< 24) ||| (selector <<< 20) ||| payload
            assertEq (sprintf "owner of word 0x%08x" word) expected
                (isDiskWord word, isHiveWord word, isMediaWord word)

// Malformed media payloads stay media requests, so cannot reach disk or hive.
for word in [ 0x3d500008; 0x3d5fffff; 0x3d640000; 0x3d7fffff; 0x3d800001; 0x3d900002; 0x3d9fffff ] do
    assertTrue (sprintf "malformed media 0x%08x" word)
        (isMediaWord word && not (isDiskWord word) && not (isHiveWord word))
// Selector 2 (write) outside the two host namespaces has no owner.
for word in [ 0x00200000; 0x36200000; 0x38200000; 0x3c200000; 0x3e200000; 0x7f200000; 0xbd200000; 0xb7200000; -1 ] do
    assertTrue (sprintf "unowned word 0x%08x" word)
        (not (isDiskWord word || isHiveWord word || isMediaWord word))

printfn "PASS: NtVfsBridge (%d assertions)" passed
