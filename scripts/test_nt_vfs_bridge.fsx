#load "../os/vfs_scope.fs"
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

let seg56 = String.replicate 56 "a"
assertEq "56-byte seg ok" seg56 (expectScopeOk "seg56" (normalizeNtPath seg56))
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
    String.replicate 57 "x"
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
let prov2 = VfsScope.createProvider memFs2.Store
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

// ============================================================================
// 3. Capability enforcement: RO grant, quota exceeded, immediate revocation
// ============================================================================
let memFs3 = MemFs()
memFs3.SeedDir [| "cap" |]
let prov3 = VfsScope.createProvider memFs3.Store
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

printfn "PASS: NtVfsBridge (%d assertions)" passed
