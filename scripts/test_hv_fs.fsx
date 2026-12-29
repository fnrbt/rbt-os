#load "../os/rbo.fs"
#load "../os/managed_link.fs"
#load "../lib/storage/VfsScope.fs"
#load "../services/storage/block_lease.fs"
#load "../services/storage/block_pool.fs"
#load "../user/packages/packages.fs"
#load "../services/virtualization/hv_fs.fs"
#load "../user/linux/NixStore.fs"

open System
open System.Text
open HvFs

let mutable private passCount = 0
let mutable private failCount = 0

let private assertTrue (label: string) (cond: bool) =
    if cond then
        passCount <- passCount + 1
    else
        failCount <- failCount + 1
        printfn "FAIL: %s" label

let private assertEq<'T when 'T : equality> (label: string) (expected: 'T) (actual: 'T) =
    if expected = actual then
        passCount <- passCount + 1
    else
        failCount <- failCount + 1
        printfn "FAIL: %s (expected=%A actual=%A)" label expected actual

// Wire helpers for constructing test requests and decoding replies
let private putU16 (buf: byte[]) (off: int) (v: uint32) =
    buf.[off] <- byte (v &&& 0xFFu)
    buf.[off + 1] <- byte ((v >>> 8) &&& 0xFFu)

let private putU32 (buf: byte[]) (off: int) (v: uint32) =
    buf.[off] <- byte (v &&& 0xFFu)
    buf.[off + 1] <- byte ((v >>> 8) &&& 0xFFu)
    buf.[off + 2] <- byte ((v >>> 16) &&& 0xFFu)
    buf.[off + 3] <- byte ((v >>> 24) &&& 0xFFu)

let private putU64 (buf: byte[]) (off: int) (v: uint64) =
    putU32 buf off (uint32 (v &&& 0xFFFFFFFFUL))
    putU32 buf (off + 4) (uint32 (v >>> 32))

let private getU16 (buf: byte[]) (off: int) : uint32 =
    uint32 buf.[off] ||| (uint32 buf.[off + 1] <<< 8)

let private getU32 (buf: byte[]) (off: int) : uint32 =
    uint32 buf.[off]
    ||| (uint32 buf.[off + 1] <<< 8)
    ||| (uint32 buf.[off + 2] <<< 16)
    ||| (uint32 buf.[off + 3] <<< 24)

let private getI32 (buf: byte[]) (off: int) : int =
    int (getU32 buf off)

let private getU64 (buf: byte[]) (off: int) : uint64 =
    uint64 (getU32 buf off) ||| (uint64 (getU32 buf (off + 4)) <<< 32)

let mutable private nextUnique = 100UL
let private allocUnique () =
    let u = nextUnique
    nextUnique <- u + 1UL
    u

let private makeReq (opcode: uint32) (nodeId: uint64) (payload: byte[]) : uint64 * byte[] =
    let u = allocUnique ()
    let total = FUSE_IN_HEADER_SIZE + payload.Length
    let hdr = encodeInHeader {
        Len = uint32 total
        Opcode = opcode
        Unique = u
        NodeId = nodeId
        Uid = 1000u
        Gid = 1000u
        Pid = 42u
        Padding = 0u
    }
    let frame = Array.zeroCreate<byte> total
    Array.blit hdr 0 frame 0 FUSE_IN_HEADER_SIZE
    if payload.Length > 0 then
        Array.blit payload 0 frame FUSE_IN_HEADER_SIZE payload.Length
    u, frame

let private cstr (s: string) : byte[] =
    let b = Encoding.ASCII.GetBytes s
    let out = Array.zeroCreate<byte> (b.Length + 1)
    Array.blit b 0 out 0 b.Length
    out

let private expectReply (mount: Mount) (label: string) (unique: uint64) (req: byte[]) : int * byte[] =
    match dispatch mount req with
    | None ->
        failCount <- failCount + 1
        printfn "FAIL: %s (unexpected None reply)" label
        (-9999, [||])
    | Some resp ->
        match tryDecodeOutHeader resp with
        | None ->
            failCount <- failCount + 1
            printfn "FAIL: %s (invalid out header, len=%d)" label resp.Length
            (-9999, [||])
        | Some h ->
            assertEq (label + ".len") (uint32 resp.Length) h.Len
            assertEq (label + ".unique") unique h.Unique
            let body =
                if resp.Length > FUSE_OUT_HEADER_SIZE then
                    Array.sub resp FUSE_OUT_HEADER_SIZE (resp.Length - FUSE_OUT_HEADER_SIZE)
                else
                    [||]
            (h.Error, body)

let private reqInit major minor maxRa =
    let p = Array.zeroCreate<byte> 64
    putU32 p 0 major
    putU32 p 4 minor
    putU32 p 8 maxRa
    makeReq FUSE_INIT 0UL p

let private reqLookup dirId (name: string) =
    makeReq FUSE_LOOKUP dirId (cstr name)

let private reqLookupRaw dirId (rawName: byte[]) =
    makeReq FUSE_LOOKUP dirId rawName

let private reqGetattr nodeId =
    let p = Array.zeroCreate<byte> 16
    makeReq FUSE_GETATTR nodeId p

let private reqMkdir dirId (name: string) =
    let nb = cstr name
    let p = Array.zeroCreate<byte> (8 + nb.Length)
    putU32 p 0 0o755u
    Array.blit nb 0 p 8 nb.Length
    makeReq FUSE_MKDIR dirId p

let private reqUnlink dirId (name: string) =
    makeReq FUSE_UNLINK dirId (cstr name)

let private reqRmdir dirId (name: string) =
    makeReq FUSE_RMDIR dirId (cstr name)

let private reqRename oldDirId newDirId (oldName: string) (newName: string) =
    let ob = cstr oldName
    let nb = cstr newName
    let p = Array.zeroCreate<byte> (8 + ob.Length + nb.Length)
    putU64 p 0 newDirId
    Array.blit ob 0 p 8 ob.Length
    Array.blit nb 0 p (8 + ob.Length) nb.Length
    makeReq FUSE_RENAME oldDirId p

let private reqOpen nodeId (flags: uint32) =
    let p = Array.zeroCreate<byte> 8
    putU32 p 0 flags
    makeReq FUSE_OPEN nodeId p

let private reqCreate dirId (name: string) (flags: uint32) =
    let nb = cstr name
    let p = Array.zeroCreate<byte> (16 + nb.Length)
    putU32 p 0 flags
    putU32 p 4 0o100644u
    Array.blit nb 0 p 16 nb.Length
    makeReq FUSE_CREATE dirId p

let private reqRead nodeId fh (offset: uint64) (size: uint32) =
    let p = Array.zeroCreate<byte> 40
    putU64 p 0 fh
    putU64 p 8 offset
    putU32 p 16 size
    makeReq FUSE_READ nodeId p

let private reqWrite nodeId fh (offset: uint64) (data: byte[]) =
    let p = Array.zeroCreate<byte> (40 + data.Length)
    putU64 p 0 fh
    putU64 p 8 offset
    putU32 p 16 (uint32 data.Length)
    Array.blit data 0 p 40 data.Length
    makeReq FUSE_WRITE nodeId p

let private reqOpenDir nodeId =
    let p = Array.zeroCreate<byte> 8
    makeReq FUSE_OPENDIR nodeId p

let private reqReadDir nodeId fh (offset: uint64) (size: uint32) =
    let p = Array.zeroCreate<byte> 40
    putU64 p 0 fh
    putU64 p 8 offset
    putU32 p 16 size
    makeReq FUSE_READDIR nodeId p

let private reqRelease nodeId fh =
    let p = Array.zeroCreate<byte> 24
    putU64 p 0 fh
    makeReq FUSE_RELEASE nodeId p

let private reqReleaseDir nodeId fh =
    let p = Array.zeroCreate<byte> 24
    putU64 p 0 fh
    makeReq FUSE_RELEASEDIR nodeId p

let private reqFlush nodeId fh =
    let p = Array.zeroCreate<byte> 24
    putU64 p 0 fh
    makeReq FUSE_FLUSH nodeId p

let private reqStatfs () =
    makeReq FUSE_STATFS FUSE_ROOT_ID [||]

let private reqForget nodeId (nlookup: uint64) =
    let p = Array.zeroCreate<byte> 8
    putU64 p 0 nlookup
    makeReq FUSE_FORGET nodeId p

let private parseDirents (body: byte[]) : (uint64 * uint64 * uint32 * string) list =
    let mutable pos = 0
    let acc = ResizeArray<uint64 * uint64 * uint32 * string>()
    while pos + 24 <= body.Length do
        let ino = getU64 body pos
        let off = getU64 body (pos + 8)
        let namelen = int (getU32 body (pos + 16))
        let dtype = getU32 body (pos + 20)
        assertTrue "dirent bounds" (pos + 24 + namelen <= body.Length)
        let name = Encoding.ASCII.GetString(body, pos + 24, namelen)
        let recLen = (24 + namelen + 7) &&& ~~~7
        assertTrue "dirent 8-byte aligned" (recLen % 8 = 0)
        acc.Add (ino, off, dtype, name)
        pos <- pos + recLen
    assertEq "dirent exact consume" body.Length pos
    List.ofSeq acc

let private O_RDONLY = 0u
let private O_WRONLY = 1u
let private O_RDWR = 2u
let private O_TRUNC = 0x200u
let private O_APPEND = 0x400u
let private DT_DIR = 4u
let private DT_REG = 8u

// ============================================================================
// 1. Device config encoding tests
// ============================================================================
let testConfig () =
    assertEq "VIRTIO_ID_FS" 26 VIRTIO_ID_FS
    let cfg = encodeFsConfig "rbt-share" 2u
    assertEq "cfg.len" 40 cfg.Length
    assertEq "cfg.tag" "rbt-share" (Encoding.UTF8.GetString(cfg, 0, 9))
    for i = 9 to 35 do
        assertEq (sprintf "cfg.pad.%d" i) 0uy cfg.[i]
    assertEq "cfg.nqueues" 2u (getU32 cfg 36)

    // Exact 36-byte ASCII tag
    let tag36 = String('a', 36)
    let cfg36 = encodeFsConfig tag36 1u
    assertEq "cfg36.len" 40 cfg36.Length
    assertEq "cfg36.tag" tag36 (Encoding.UTF8.GetString(cfg36, 0, 36))

    // Empty tag allowed
    let cfg0 = encodeFsConfig "" 4u
    assertEq "cfg0.nqueues" 4u (getU32 cfg0 36)

    // Multibyte UTF-8 tag (18 x 'é' = 36 bytes ok, 19 x 'é' = 38 bytes rejected)
    let utf8_36 = String('\u00E9', 18)
    assertTrue "utf8 36B ok" (tryEncodeFsConfig utf8_36 1u).IsSome
    let utf8_38 = String('\u00E9', 19)
    assertTrue "utf8 38B rejected" (tryEncodeFsConfig utf8_38 1u).IsNone

    // Reject >36B, NUL, control chars, DEL, surrogate
    assertTrue "37B tag rejected" (tryEncodeFsConfig (String('x', 37)) 1u).IsNone
    assertTrue "NUL tag rejected" (tryEncodeFsConfig "ab\x00cd" 1u).IsNone
    assertTrue "LF tag rejected" (tryEncodeFsConfig "ab\ncd" 1u).IsNone
    assertTrue "CTRL tag rejected" (tryEncodeFsConfig "ab\x1Fcd" 1u).IsNone
    assertTrue "DEL tag rejected" (tryEncodeFsConfig "ab\x7Fcd" 1u).IsNone
    assertTrue "surrogate rejected" (tryEncodeFsConfig (String([| 'a'; char 0xD800; 'b' |])) 1u).IsNone

// ============================================================================
// 2. Wire header codec & bounds tests
// ============================================================================
let testHeadersAndBounds () =
    let hdr : FuseInHeader = {
        Len = 56u
        Opcode = FUSE_READ
        Unique = 0x123456789ABCDEF0UL
        NodeId = 7UL
        Uid = 1001u
        Gid = 1002u
        Pid = 99u
        Padding = 0u
    }
    let enc = encodeInHeader hdr
    assertEq "inHdr.len" 40 enc.Length
    assertEq "inHdr.roundtrip" (Some hdr) (tryDecodeInHeader enc)
    assertEq "inHdr.short" None (tryDecodeInHeader (Array.zeroCreate<byte> 39))

    let outHdr = encodeOutHeader 144u ENOENT 0xCAFEBABEUL
    assertEq "outHdr.len" 16 outHdr.Length
    match tryDecodeOutHeader outHdr with
    | Some h ->
        assertEq "outHdr.size" 144u h.Len
        assertEq "outHdr.err" ENOENT h.Error
        assertEq "outHdr.unique" 0xCAFEBABEUL h.Unique
    | None -> assertTrue "outHdr decode" false

    let prov = VfsScope.createMemProvider ()
    let grant =
        match VfsScope.issueRootGrant prov 1L "" VfsScope.ReadWrite 4096L 32 with
        | VfsScope.Ok g -> g
        | VfsScope.Err e -> failwithf "grant failed: %A" e
    let m = createVfsScopeMount grant

    // Truncated request (<40B)
    match dispatch m (Array.zeroCreate<byte> 12) with
    | Some resp ->
        let h = (tryDecodeOutHeader resp).Value
        assertEq "trunc.err" EINVAL h.Error
    | None -> assertTrue "trunc reply" false

    // Forged header Len > buffer length (including 0xFFFFFFFFu)
    let forged = Array.copy enc
    putU32 forged 0 0xFFFFFFFFu
    let (eForged, _) = expectReply m "forged.len" hdr.Unique forged
    assertEq "forged.err" EINVAL eForged

    // Forged header Len < 40
    let tiny = Array.copy enc
    putU32 tiny 0 16u
    let (eTiny, _) = expectReply m "tiny.len" hdr.Unique tiny
    assertEq "tiny.err" EINVAL eTiny

    // Forged header Len > maxRequestBytes
    let huge = Array.zeroCreate<byte> (maxRequestBytes + 1)
    putU32 huge 0 (uint32 huge.Length)
    putU32 huge 4 FUSE_STATFS
    putU64 huge 8 777UL
    let (eHuge, _) = expectReply m "huge.len" 777UL huge
    assertEq "huge.err" EINVAL eHuge

    // Unknown opcode -> -ENOSYS
    let (uUnk, rUnk) = makeReq 999u FUSE_ROOT_ID [||]
    let (eUnk, _) = expectReply m "unknown.op" uUnk rUnk
    assertEq "unknown.op.err" ENOSYS eUnk

// ============================================================================
// 3. Full VfsScopeMount lifecycle
// ============================================================================
let testVfsScopeLifecycle () =
    let prov = VfsScope.createMemProvider ()
    let grant =
        match VfsScope.issueRootGrant prov 1L "" VfsScope.ReadWrite 1048576L 128 with
        | VfsScope.Ok g -> g
        | VfsScope.Err e -> failwithf "grant failed: %A" e
    let m = createVfsScopeMount grant
    assertEq "initial.init" false (isInitialized m)
    assertEq "initial.nodes" 1 (liveNodeCount m)
    assertEq "initial.handles" 0 (liveHandleCount m)

    // INIT: reject major < 7
    let (uBadInit, rBadInit) = reqInit 6u 10u 65536u
    let (eBadInit, _) = expectReply m "init.major6" uBadInit rBadInit
    assertEq "init.major6.err" EINVAL eBadInit

    // INIT: negotiate 7.31 (clamping client 7.45 -> 7.31, maxRa -> 65536)
    let (uInit, rInit) = reqInit 7u 45u 131072u
    let (eInit, bInit) = expectReply m "init.ok" uInit rInit
    assertEq "init.err" 0 eInit
    assertEq "init.out.len" 64 bInit.Length
    assertEq "init.major" 7u (getU32 bInit 0)
    assertEq "init.minor" FUSE_KERNEL_MINOR_VERSION (getU32 bInit 4)
    assertEq "init.maxRa" (uint32 maxIoBytes) (getU32 bInit 8)
    assertEq "init.maxWrite" (uint32 maxIoBytes) (getU32 bInit 20)
    assertEq "isInitialized" true (isInitialized m)

    // LOOKUP missing -> ENOENT
    let (uL0, rL0) = reqLookup FUSE_ROOT_ID "missing.txt"
    let (eL0, _) = expectReply m "lookup.missing" uL0 rL0
    assertEq "lookup.missing.err" ENOENT eL0

    // CREATE "hello.txt" with O_RDWR
    let (uC, rC) = reqCreate FUSE_ROOT_ID "hello.txt" O_RDWR
    let (eC, bC) = expectReply m "create.hello" uC rC
    assertEq "create.err" 0 eC
    assertEq "create.body.len" 144 bC.Length
    let helloIno = getU64 bC 0
    let helloFh = getU64 bC 128
    assertTrue "create.ino > 1" (helloIno > 1UL)
    assertTrue "create.fh > 0" (helloFh > 0UL)
    assertEq "create.handles" 1 (liveHandleCount m)

    // WRITE "hello " at offset 0
    let part1 = Encoding.ASCII.GetBytes "hello "
    let (uW1, rW1) = reqWrite helloIno helloFh 0UL part1
    let (eW1, bW1) = expectReply m "write.part1" uW1 rW1
    assertEq "write.part1.err" 0 eW1
    assertEq "write.part1.n" (uint32 part1.Length) (getU32 bW1 0)

    // WRITE "world!" at offset 6
    let part2 = Encoding.ASCII.GetBytes "world!"
    let (uW2, rW2) = reqWrite helloIno helloFh 6UL part2
    let (eW2, bW2) = expectReply m "write.part2" uW2 rW2
    assertEq "write.part2.err" 0 eW2
    assertEq "write.part2.n" (uint32 part2.Length) (getU32 bW2 0)

    // FLUSH
    let (uFl, rFl) = reqFlush helloIno helloFh
    let (eFl, _) = expectReply m "flush" uFl rFl
    assertEq "flush.err" 0 eFl
    let syncIn = Array.zeroCreate<byte> 16
    putU64 syncIn 0 helloFh
    let uSync, rSync = makeReq FUSE_FSYNC helloIno syncIn
    assertEq "fsync.file" 0 (fst (expectReply m "fsync.file" uSync rSync))
    let uDirSync, rDirSync = makeReq FUSE_FSYNCDIR helloIno syncIn
    assertEq "fsync.wrong.type" EBADF (fst (expectReply m "fsync.wrong.type" uDirSync rDirSync))

    // RELEASE
    let (uRel, rRel) = reqRelease helloIno helloFh
    let (eRel, _) = expectReply m "release" uRel rRel
    assertEq "release.err" 0 eRel
    assertEq "release.handles" 0 (liveHandleCount m)

    // Operations on closed handle -> EBADF
    let (uBadR, rBadR) = reqRead helloIno helloFh 0UL 16u
    let (eBadR, _) = expectReply m "read.closed" uBadR rBadR
    assertEq "read.closed.err" EBADF eBadR

    // GETATTR on hello.txt
    let (uGa, rGa) = reqGetattr helloIno
    let (eGa, bGa) = expectReply m "getattr.hello" uGa rGa
    assertEq "getattr.err" 0 eGa
    assertEq "getattr.body.len" 104 bGa.Length
    assertEq "getattr.ino" helloIno (getU64 bGa 16)
    assertEq "getattr.size" 12UL (getU64 bGa 24)
    assertEq "getattr.mode" (0o100644u) (getU32 bGa (16 + 60))

    // OPEN O_RDONLY + READ full + slice + EOF
    let (uOp, rOp) = reqOpen helloIno O_RDONLY
    let (eOp, bOp) = expectReply m "open.ro" uOp rOp
    assertEq "open.ro.err" 0 eOp
    let roFh = getU64 bOp 0

    let (uRd, rRd) = reqRead helloIno roFh 0UL 64u
    let (eRd, bRd) = expectReply m "read.full" uRd rRd
    assertEq "read.full.err" 0 eRd
    assertEq "read.full.data" "hello world!" (Encoding.ASCII.GetString bRd)

    let (uRd2, rRd2) = reqRead helloIno roFh 6UL 5u
    let (eRd2, bRd2) = expectReply m "read.slice" uRd2 rRd2
    assertEq "read.slice.err" 0 eRd2
    assertEq "read.slice.data" "world" (Encoding.ASCII.GetString bRd2)

    let (uRd3, rRd3) = reqRead helloIno roFh 100UL 16u
    let (eRd3, bRd3) = expectReply m "read.eof" uRd3 rRd3
    assertEq "read.eof.err" 0 eRd3
    assertEq "read.eof.len" 0 bRd3.Length

    // WRITE on O_RDONLY handle -> EBADF
    let (uWrRo, rWrRo) = reqWrite helloIno roFh 0UL [| 65uy |]
    let (eWrRo, _) = expectReply m "write.ro_fh" uWrRo rWrRo
    assertEq "write.ro_fh.err" EBADF eWrRo

    // Overflow & >65536 read checks
    let (uOv, rOv) = reqRead helloIno roFh (UInt64.MaxValue - 2UL) 8u
    let (eOv, _) = expectReply m "read.overflow" uOv rOv
    assertEq "read.overflow.err" EINVAL eOv

    let (uBigR, rBigR) = reqRead helloIno roFh 0UL (uint32 (maxIoBytes + 1))
    let (eBigR, _) = expectReply m "read.too_big" uBigR rBigR
    assertEq "read.too_big.err" EINVAL eBigR

    let (uRelRo, rRelRo) = reqRelease helloIno roFh
    assertEq "release.ro" 0 (fst (expectReply m "release.ro" uRelRo rRelRo))

    // MKDIR "sub"
    let (uMk, rMk) = reqMkdir FUSE_ROOT_ID "sub"
    let (eMk, bMk) = expectReply m "mkdir.sub" uMk rMk
    assertEq "mkdir.err" 0 eMk
    let subIno = getU64 bMk 0
    assertEq "mkdir.mode" 0o040755u (getU32 bMk (40 + 60))

    // OPENDIR + READDIR (full + paginated) + RELEASEDIR
    let (uOd, rOd) = reqOpenDir FUSE_ROOT_ID
    let (eOd, bOd) = expectReply m "opendir.root" uOd rOd
    assertEq "opendir.err" 0 eOd
    let dirFh = getU64 bOd 0

    let (uRdd, rRdd) = reqReadDir FUSE_ROOT_ID dirFh 0UL 4096u
    let (eRdd, bRdd) = expectReply m "readdir.root" uRdd rRdd
    assertEq "readdir.err" 0 eRdd
    let ents = parseDirents bRdd
    let namesAndTypes = ents |> List.map (fun (_, _, t, n) -> (n, t)) |> List.sortBy fst
    assertEq "readdir.entries" [ (".", DT_DIR); ("..", DT_DIR); ("hello.txt", DT_REG); ("sub", DT_DIR) ] namesAndTypes

    // Paginated READDIR: skip offset 2 (skip "." and "..")
    let (uRdd2, rRdd2) = reqReadDir FUSE_ROOT_ID dirFh 2UL 4096u
    let (eRdd2, bRdd2) = expectReply m "readdir.page" uRdd2 rRdd2
    assertEq "readdir.page.err" 0 eRdd2
    let pageNames = parseDirents bRdd2 |> List.map (fun (_, _, _, n) -> n) |> List.sort
    assertEq "readdir.page.names" [ "hello.txt"; "sub" ] pageNames

    let (uRld, rRld) = reqReleaseDir FUSE_ROOT_ID dirFh
    assertEq "releasedir.err" 0 (fst (expectReply m "releasedir" uRld rRld))

    // RENAME "hello.txt" -> "sub/moved.txt"
    let (uRen, rRen) = reqRename FUSE_ROOT_ID subIno "hello.txt" "moved.txt"
    assertEq "rename.err" 0 (fst (expectReply m "rename" uRen rRen))

    let (uOld, rOld) = reqLookup FUSE_ROOT_ID "hello.txt"
    assertEq "rename.old.gone" ENOENT (fst (expectReply m "rename.old" uOld rOld))

    let (uNew, rNew) = reqLookup subIno "moved.txt"
    let (eNew, bNew) = expectReply m "rename.new" uNew rNew
    assertEq "rename.new.err" 0 eNew
    assertEq "rename.new.same_ino" helloIno (getU64 bNew 0)
    assertEq "rename.new.size" 12UL (getU64 bNew (40 + 8))

    // UNLINK dir -> EISDIR, RMDIR file -> ENOTDIR, RMDIR non-empty -> ENOTEMPTY
    let (uUnDir, rUnDir) = reqUnlink FUSE_ROOT_ID "sub"
    assertEq "unlink.dir" EISDIR (fst (expectReply m "unlink.dir" uUnDir rUnDir))
    let (uRmFile, rRmFile) = reqRmdir subIno "moved.txt"
    assertEq "rmdir.file" ENOTDIR (fst (expectReply m "rmdir.file" uRmFile rRmFile))
    let (uRmNe, rRmNe) = reqRmdir FUSE_ROOT_ID "sub"
    assertEq "rmdir.nonempty" ENOTEMPTY (fst (expectReply m "rmdir.nonempty" uRmNe rRmNe))

    // UNLINK moved.txt then RMDIR sub
    let (uUl, rUl) = reqUnlink subIno "moved.txt"
    assertEq "unlink.ok" 0 (fst (expectReply m "unlink.ok" uUl rUl))
    let (uRm, rRm) = reqRmdir FUSE_ROOT_ID "sub"
    assertEq "rmdir.ok" 0 (fst (expectReply m "rmdir.ok" uRm rRm))

    // STATFS
    let (uSf, rSf) = reqStatfs ()
    let (eSf, bSf) = expectReply m "statfs" uSf rSf
    assertEq "statfs.err" 0 eSf
    assertEq "statfs.len" 80 bSf.Length
    assertEq "statfs.bsize" 4096u (getU32 bSf 40)
    assertEq "statfs.namelen" 255u (getU32 bSf 44)
    assertTrue "statfs.blocks > 0" (getU64 bSf 0 > 0UL)

    // Max 65536-byte WRITE & READ roundtrip
    let (uBigC, rBigC) = reqCreate FUSE_ROOT_ID "big.bin" O_RDWR
    let (eBigC, bBigC) = expectReply m "big.create" uBigC rBigC
    assertEq "big.create.err" 0 eBigC
    let bigIno = getU64 bBigC 0
    let bigFh = getU64 bBigC 128
    let payload64k = Array.init maxIoBytes (fun i -> byte ((i * 37) &&& 0xFF))
    let (uBigW, rBigW) = reqWrite bigIno bigFh 0UL payload64k
    let (eBigW, bBigW) = expectReply m "big.write" uBigW rBigW
    assertEq "big.write.err" 0 eBigW
    assertEq "big.write.n" (uint32 maxIoBytes) (getU32 bBigW 0)
    let (uBigRd, rBigRd) = reqRead bigIno bigFh 0UL (uint32 maxIoBytes)
    let (eBigRd, bBigRd) = expectReply m "big.read" uBigRd rBigRd
    assertEq "big.read.err" 0 eBigRd
    assertEq "big.read.match" payload64k bBigRd
    let (uBigRel, rBigRel) = reqRelease bigIno bigFh
    assertEq "big.release" 0 (fst (expectReply m "big.release" uBigRel rBigRel))

    // FORGET returns None and frees node slot (root nodeid 1 stays pinned)
    let nodesBeforeForget = liveNodeCount m
    let (_, rF1) = reqForget bigIno 1UL
    assertEq "forget.noreply" None (dispatch m rF1)
    assertEq "forget.freed" (nodesBeforeForget - 1) (liveNodeCount m)

    let (_, rFRoot) = reqForget FUSE_ROOT_ID 100UL
    assertEq "forget.root.noreply" None (dispatch m rFRoot)
    assertEq "forget.root.kept" 1 (liveNodeCount m)

// ============================================================================
// 4. Security: path traversal, RO grant, live revoke, quotas, table limits
// ============================================================================
let testSecurityAndLimits () =
    let prov = VfsScope.createMemProvider ()
    let rwGrant =
        match VfsScope.issueRootGrant prov 1L "" VfsScope.ReadWrite 4096L 64 with
        | VfsScope.Ok g -> g
        | VfsScope.Err e -> failwithf "rwGrant: %A" e
    let m = createVfsScopeMount rwGrant

    // Traversal & malformed names
    for bad in [ ".."; "/etc"; "a/b"; "a\\b" ] do
        let (u, r) = reqLookup FUSE_ROOT_ID bad
        assertEq (sprintf "bad.eacces.%s" bad) EACCES (fst (expectReply m bad u r))

    for bad in [ "."; ""; "a\nb"; "a\x01b"; "a\x7Fb" ] do
        let (u, r) = reqLookup FUSE_ROOT_ID bad
        assertEq (sprintf "bad.einval.%d" bad.Length) EINVAL (fst (expectReply m "bad.einval" u r))

    let (uLong, rLong) = reqLookup FUSE_ROOT_ID (String('z', 256))
    assertEq "bad.nametoolong" ENAMETOOLONG (fst (expectReply m "bad.long" uLong rLong))

    let (uNoNul, rNoNul) = reqLookupRaw FUSE_ROOT_ID (Encoding.ASCII.GetBytes "no-nul")
    assertEq "bad.nonul" EINVAL (fst (expectReply m "bad.nonul" uNoNul rNoNul))

    // Seed a file under RW grant, then test RO narrowed grant
    let (uC, rC) = reqCreate FUSE_ROOT_ID "note.txt" O_RDWR
    let (_, bC) = expectReply m "seed.create" uC rC
    let noteIno = getU64 bC 0
    let noteFh = getU64 bC 128
    let (uW, rW) = reqWrite noteIno noteFh 0UL (Encoding.ASCII.GetBytes "abc")
    assertEq "seed.write" 0 (fst (expectReply m "seed.write" uW rW))
    let (uRl, rRl) = reqRelease noteIno noteFh
    assertEq "seed.rel" 0 (fst (expectReply m "seed.rel" uRl rRl))

    let roGrant =
        match VfsScope.narrow rwGrant 2L "" VfsScope.ReadOnly 4096L 64 with
        | VfsScope.Ok g -> g
        | VfsScope.Err e -> failwithf "roGrant: %A" e
    let mRo = createVfsScopeMount roGrant
    let (uRoL, rRoL) = reqLookup FUSE_ROOT_ID "note.txt"
    let (eRoL, bRoL) = expectReply mRo "ro.lookup" uRoL rRoL
    assertEq "ro.lookup.err" 0 eRoL
    let roNoteIno = getU64 bRoL 0
    assertEq "ro.mode" 0o100444u (getU32 bRoL (40 + 60))

    let (uRoO, rRoO) = reqOpen roNoteIno O_RDONLY
    let (eRoO, bRoO) = expectReply mRo "ro.open.rdonly" uRoO rRoO
    assertEq "ro.open.rdonly.err" 0 eRoO
    let roReadFh = getU64 bRoO 0
    let (uRoR, rRoR) = reqRead roNoteIno roReadFh 0UL 16u
    let (eRoR, bRoR) = expectReply mRo "ro.read" uRoR rRoR
    assertEq "ro.read.err" 0 eRoR
    assertEq "ro.read.data" "abc" (Encoding.ASCII.GetString bRoR)

    for fl in [ O_WRONLY; O_RDWR; O_TRUNC; O_APPEND ] do
        let (u, r) = reqOpen roNoteIno fl
        assertEq (sprintf "ro.open.flag.%x" fl) EROFS (fst (expectReply mRo "ro.open.w" u r))

    let (u1, r1) = reqCreate FUSE_ROOT_ID "x" O_RDWR
    assertEq "ro.create" EROFS (fst (expectReply mRo "ro.create" u1 r1))
    let (u2, r2) = reqWrite roNoteIno roReadFh 0UL [| 1uy |]
    assertEq "ro.write" EROFS (fst (expectReply mRo "ro.write" u2 r2))
    let (u3, r3) = reqMkdir FUSE_ROOT_ID "d"
    assertEq "ro.mkdir" EROFS (fst (expectReply mRo "ro.mkdir" u3 r3))
    let (u4, r4) = reqUnlink FUSE_ROOT_ID "note.txt"
    assertEq "ro.unlink" EROFS (fst (expectReply mRo "ro.unlink" u4 r4))
    let (u5, r5) = reqRmdir FUSE_ROOT_ID "d"
    assertEq "ro.rmdir" EROFS (fst (expectReply mRo "ro.rmdir" u5 r5))
    let (u6, r6) = reqRename FUSE_ROOT_ID FUSE_ROOT_ID "note.txt" "note2.txt"
    assertEq "ro.rename" EROFS (fst (expectReply mRo "ro.rename" u6 r6))

    // Live revoke immediately returns -ESTALE (even for already-open handles)
    VfsScope.revoke roGrant
    let (uRv1, rRv1) = reqRead roNoteIno roReadFh 0UL 16u
    assertEq "revoke.read" ESTALE (fst (expectReply mRo "revoke.read" uRv1 rRv1))
    let (uRv2, rRv2) = reqLookup FUSE_ROOT_ID "note.txt"
    assertEq "revoke.lookup" ESTALE (fst (expectReply mRo "revoke.lookup" uRv2 rRv2))
    let (uRv3, rRv3) = reqGetattr FUSE_ROOT_ID
    assertEq "revoke.getattr" ESTALE (fst (expectReply mRo "revoke.getattr" uRv3 rRv3))
    let (uRv4, rRv4) = reqStatfs ()
    assertEq "revoke.statfs" ESTALE (fst (expectReply mRo "revoke.statfs" uRv4 rRv4))

    // Byte quota & entry quota -> -ENOSPC
    let qProv = VfsScope.createMemProvider ()
    let qGrant =
        match VfsScope.issueRootGrant qProv 1L "" VfsScope.ReadWrite 10L 2 with
        | VfsScope.Ok g -> g
        | VfsScope.Err e -> failwithf "qGrant: %A" e
    let mQ = createVfsScopeMount qGrant
    let (uqC1, rqC1) = reqCreate FUSE_ROOT_ID "f1" O_RDWR
    let (_, bq1) = expectReply mQ "q.c1" uqC1 rqC1
    let qIno1 = getU64 bq1 0
    let qFh1 = getU64 bq1 128
    let (uqW1, rqW1) = reqWrite qIno1 qFh1 0UL (Array.zeroCreate<byte> 10)
    assertEq "q.write.exact" 0 (fst (expectReply mQ "q.w1" uqW1 rqW1))
    let (uqW2, rqW2) = reqWrite qIno1 qFh1 10UL [| 1uy |]
    assertEq "q.write.over" ENOSPC (fst (expectReply mQ "q.w2" uqW2 rqW2))
    let (uqC2, rqC2) = reqCreate FUSE_ROOT_ID "f2" O_RDWR
    assertEq "q.c2.ok" 0 (fst (expectReply mQ "q.c2" uqC2 rqC2))
    let (uqC3, rqC3) = reqCreate FUSE_ROOT_ID "f3" O_RDWR
    assertEq "q.c3.entry_limit" ENOSPC (fst (expectReply mQ "q.c3" uqC3 rqC3))

    // File handle limit (64) -> -ENOSPC, then RELEASE frees a slot
    let hProv = VfsScope.createMemProvider ()
    let hGrant =
        match VfsScope.issueRootGrant hProv 1L "" VfsScope.ReadWrite 1024L 16 with
        | VfsScope.Ok g -> g
        | VfsScope.Err e -> failwithf "hGrant: %A" e
    let mH = createVfsScopeMount hGrant
    let (uhC, rhC) = reqCreate FUSE_ROOT_ID "h.txt" O_RDONLY
    let (_, bhC) = expectReply mH "h.create" uhC rhC
    let hIno = getU64 bhC 0
    let firstFh = getU64 bhC 128
    for i = 2 to maxHandles do
        let (u, r) = reqOpen hIno O_RDONLY
        assertEq (sprintf "h.open.%d" i) 0 (fst (expectReply mH "h.open" u r))
    assertEq "h.live" maxHandles (liveHandleCount mH)
    let (uhOver, rhOver) = reqOpen hIno O_RDONLY
    assertEq "h.over" ENOSPC (fst (expectReply mH "h.over" uhOver rhOver))
    let (uhRel, rhRel) = reqRelease hIno firstFh
    assertEq "h.rel" 0 (fst (expectReply mH "h.rel" uhRel rhRel))
    let (uhRetry, rhRetry) = reqOpen hIno O_RDONLY
    assertEq "h.retry" 0 (fst (expectReply mH "h.retry" uhRetry rhRetry))

    // Inode table limit (256) -> -ENOSPC, then FORGET frees a slot
    let nProv = VfsScope.createMemProvider ()
    let nGrant =
        match VfsScope.issueRootGrant nProv 1L "" VfsScope.ReadWrite 65536L 512 with
        | VfsScope.Ok g -> g
        | VfsScope.Err e -> failwithf "nGrant: %A" e
    let mN = createVfsScopeMount nGrant
    let mutable lastIno = 0UL
    for i = 1 to (maxNodes - 1) do
        let (u, r) = reqMkdir FUSE_ROOT_ID (sprintf "d%d" i)
        let (e, b) = expectReply mN "n.mkdir" u r
        assertEq (sprintf "n.mkdir.%d" i) 0 e
        lastIno <- getU64 b 0
    assertEq "n.live.full" maxNodes (liveNodeCount mN)
    let (unOver, rnOver) = reqMkdir FUSE_ROOT_ID "overflow"
    assertEq "n.over" ENOSPC (fst (expectReply mN "n.over" unOver rnOver))
    let (_, rnF) = reqForget lastIno 1UL
    assertEq "n.forget" None (dispatch mN rnF)
    assertEq "n.live.after" (maxNodes - 1) (liveNodeCount mN)

// ============================================================================
// 5. ClosureRoMount tests (Packages/1 -> /nix/store)
// ============================================================================
let testClosureRoMount () =
    // Reject invalid allowlists
    assertTrue "closure.reject.traversal" (tryCreateClosureRoMount [| closureEntryBytes "../secret" [| 1uy |] |]).IsNone
    assertTrue "closure.reject.abs" (tryCreateClosureRoMount [| closureEntryBytes "/nix/store/a" [| 1uy |] |]).IsNone
    assertTrue "closure.reject.dup" (tryCreateClosureRoMount [| closureEntryBytes "pkg/a" [| 1uy |]; closureEntryBytes "pkg/a" [| 2uy |] |]).IsNone
    assertTrue "closure.reject.collide" (tryCreateClosureRoMount [| closureEntryBytes "pkg/a" [| 1uy |]; closureEntryBytes "pkg/a/b" [| 2uy |] |]).IsNone
    assertTrue "closure.reject.negsize" (tryCreateClosureRoMount [| closureEntryReader "pkg/a" -1L (fun () -> Some [||]) |]).IsNone

    let gccBytes = Encoding.ASCII.GetBytes "#!/bin/sh\necho gcc-14\n"
    let crtBytes = [| 0x7Fuy; 0x45uy; 0x4Cuy; 0x46uy; 0x02uy; 0x01uy |]
    let helloBytes = Encoding.ASCII.GetBytes "hello-from-reader"
    let m =
        createClosureRoMount [|
            closureEntryBytes "abc123-gcc-14/bin/gcc" gccBytes
            closureEntryBytes "abc123-gcc-14/lib/crt1.o" crtBytes
            closureEntryReader "xyz789-hello/bin/hello" (int64 helloBytes.Length) (fun () -> Some helloBytes)
            closureEntryReader "bad-pkg/bin/fail" 4L (fun () -> None)
        |]

    // Root READDIR returns ONLY the granted top-level store dirs
    let (uOd, rOd) = reqOpenDir FUSE_ROOT_ID
    let (eOd, bOd) = expectReply m "cl.opendir.root" uOd rOd
    assertEq "cl.opendir.root.err" 0 eOd
    let rootFh = getU64 bOd 0
    let (uRd, rRd) = reqReadDir FUSE_ROOT_ID rootFh 0UL 4096u
    let (eRd, bRd) = expectReply m "cl.readdir.root" uRd rRd
    assertEq "cl.readdir.root.err" 0 eRd
    let rootNames = parseDirents bRd |> List.map (fun (_, _, _, n) -> n) |> List.sort
    assertEq "cl.readdir.root.names" [ "."; ".."; "abc123-gcc-14"; "bad-pkg"; "xyz789-hello" ] rootNames

    // Ungranted paths are invisible (-ENOENT)
    let (uMiss1, rMiss1) = reqLookup FUSE_ROOT_ID "other-pkg"
    assertEq "cl.miss.root" ENOENT (fst (expectReply m "cl.miss.root" uMiss1 rMiss1))

    // Walk abc123-gcc-14 -> bin -> gcc
    let (uGccDir, rGccDir) = reqLookup FUSE_ROOT_ID "abc123-gcc-14"
    let (eGccDir, bGccDir) = expectReply m "cl.lookup.gccdir" uGccDir rGccDir
    assertEq "cl.gccdir.err" 0 eGccDir
    let gccDirIno = getU64 bGccDir 0
    assertEq "cl.gccdir.mode" 0o040555u (getU32 bGccDir (40 + 60))

    let (uBin, rBin) = reqLookup gccDirIno "bin"
    let (eBin, bBin) = expectReply m "cl.lookup.bin" uBin rBin
    assertEq "cl.bin.err" 0 eBin
    let binIno = getU64 bBin 0

    let (uBinMiss, rBinMiss) = reqLookup binIno "secret"
    assertEq "cl.bin.secret" ENOENT (fst (expectReply m "cl.bin.secret" uBinMiss rBinMiss))

    // READDIR on bin lists only "gcc" (plus "." and "..")
    let (uBinOd, rBinOd) = reqOpenDir binIno
    let (_, bBinOd) = expectReply m "cl.bin.opendir" uBinOd rBinOd
    let binFh = getU64 bBinOd 0
    let (uBinRd, rBinRd) = reqReadDir binIno binFh 0UL 4096u
    let (_, bBinRd) = expectReply m "cl.bin.readdir" uBinRd rBinRd
    assertEq "cl.bin.names" [ "."; ".."; "gcc" ] (parseDirents bBinRd |> List.map (fun (_, _, _, n) -> n) |> List.sort)

    let (uGcc, rGcc) = reqLookup binIno "gcc"
    let (eGcc, bGcc) = expectReply m "cl.lookup.gcc" uGcc rGcc
    assertEq "cl.gcc.err" 0 eGcc
    let gccIno = getU64 bGcc 0
    assertEq "cl.gcc.mode" 0o100444u (getU32 bGcc (40 + 60))
    assertEq "cl.gcc.size" (uint64 gccBytes.Length) (getU64 bGcc (40 + 8))

    // OPEN O_RDONLY + READ gcc
    let (uOp, rOp) = reqOpen gccIno O_RDONLY
    let (eOp, bOp) = expectReply m "cl.open.gcc" uOp rOp
    assertEq "cl.open.gcc.err" 0 eOp
    let gccFh = getU64 bOp 0
    let (uReadGcc, rReadGcc) = reqRead gccIno gccFh 0UL 256u
    let (eReadGcc, bReadGcc) = expectReply m "cl.read.gcc" uReadGcc rReadGcc
    assertEq "cl.read.gcc.err" 0 eReadGcc
    assertEq "cl.read.gcc.bytes" gccBytes bReadGcc

    // Reader callback entry works too
    let (uH1, rH1) = reqLookup FUSE_ROOT_ID "xyz789-hello"
    let h1Ino = getU64 (snd (expectReply m "cl.h1" uH1 rH1)) 0
    let (uH2, rH2) = reqLookup h1Ino "bin"
    let h2Ino = getU64 (snd (expectReply m "cl.h2" uH2 rH2)) 0
    let (uH3, rH3) = reqLookup h2Ino "hello"
    let h3Ino = getU64 (snd (expectReply m "cl.h3" uH3 rH3)) 0
    let (uHO, rHO) = reqOpen h3Ino O_RDONLY
    let hFh = getU64 (snd (expectReply m "cl.ho" uHO rHO)) 0
    let (uHR, rHR) = reqRead h3Ino hFh 6UL 11u
    let (eHR, bHR) = expectReply m "cl.hr" uHR rHR
    assertEq "cl.reader.err" 0 eHR
    assertEq "cl.reader.slice" "from-reader" (Encoding.ASCII.GetString bHR)

    // Failing reader callback returns -EIO
    let (uB1, rB1) = reqLookup FUSE_ROOT_ID "bad-pkg"
    let b1Ino = getU64 (snd (expectReply m "cl.b1" uB1 rB1)) 0
    let (uB2, rB2) = reqLookup b1Ino "bin"
    let b2Ino = getU64 (snd (expectReply m "cl.b2" uB2 rB2)) 0
    let (uB3, rB3) = reqLookup b2Ino "fail"
    let b3Ino = getU64 (snd (expectReply m "cl.b3" uB3 rB3)) 0
    let (uBO, rBO) = reqOpen b3Ino O_RDONLY
    let bFh = getU64 (snd (expectReply m "cl.bo" uBO rBO)) 0
    let (uBR, rBR) = reqRead b3Ino bFh 0UL 4u
    assertEq "cl.reader.eio" EIO (fst (expectReply m "cl.br" uBR rBR))

    // Every mutating op & write-open fails closed with -EROFS
    for fl in [ O_WRONLY; O_RDWR; O_TRUNC; O_APPEND ] do
        let (u, r) = reqOpen gccIno fl
        assertEq (sprintf "cl.open.w.%x" fl) EROFS (fst (expectReply m "cl.open.w" u r))

    let (uw, rw) = reqWrite gccIno gccFh 0UL [| 99uy |]
    assertEq "cl.write" EROFS (fst (expectReply m "cl.write" uw rw))
    let (uc, rc) = reqCreate binIno "evil" O_RDWR
    assertEq "cl.create" EROFS (fst (expectReply m "cl.create" uc rc))
    let (um, rm) = reqMkdir FUSE_ROOT_ID "newdir"
    assertEq "cl.mkdir" EROFS (fst (expectReply m "cl.mkdir" um rm))
    let (uu, ru) = reqUnlink binIno "gcc"
    assertEq "cl.unlink" EROFS (fst (expectReply m "cl.unlink" uu ru))
    let (urd, rrd) = reqRmdir gccDirIno "bin"
    assertEq "cl.rmdir" EROFS (fst (expectReply m "cl.rmdir" urd rrd))
    let (urn, rrn) = reqRename binIno binIno "gcc" "gcc2"
    assertEq "cl.rename" EROFS (fst (expectReply m "cl.rename" urn rrn))

    // STATFS reports read-only (bfree = 0, ffree = 0)
    let (uSf, rSf) = reqStatfs ()
    let (eSf, bSf) = expectReply m "cl.statfs" uSf rSf
    assertEq "cl.statfs.err" 0 eSf
    assertEq "cl.statfs.bfree" 0UL (getU64 bSf 8)
    assertEq "cl.statfs.ffree" 0UL (getU64 bSf 32)

let testDefaultNixStoreMount () =
    let m =
        NixStore.exportClosure () |> Option.get
        |> Array.map (fun (path, bytes) -> closureEntryBytes path bytes)
        |> createClosureRoMount
    let (uI, rI) = reqInit 7u 31u 65536u
    let (eI, _) = expectReply m "nix.init" uI rI
    assertEq "nix.init.err" 0 eI

    // Lookup /nix/store/rbt-demo/hello.txt
    let (uD, rD) = reqLookup FUSE_ROOT_ID "rbt-demo"
    let (eD, bD) = expectReply m "nix.lookup.dir" uD rD
    assertEq "nix.lookup.dir.err" 0 eD
    let dirNode = getU64 bD 0

    let (uF, rF) = reqLookup dirNode "hello.txt"
    let (eF, bF) = expectReply m "nix.lookup.hello" uF rF
    assertEq "nix.lookup.hello.err" 0 eF
    let helloNode = getU64 bF 0

    // Open RO and read exact bytes
    let (uO, rO) = reqOpen helloNode 0u
    let (eO, bO) = expectReply m "nix.open.hello" uO rO
    assertEq "nix.open.hello.err" 0 eO
    let fh = getU64 bO 0

    let (uR, rR) = reqRead helloNode fh 0UL 4096u
    let (eR, bR) = expectReply m "nix.read.hello" uR rR
    assertEq "nix.read.hello.err" 0 eR
    assertEq "nix.read.hello.content" "Hello from rbt-os Packages/1 nixstore closure!\n" (Encoding.ASCII.GetString bR)

    // Lookup coreutils closure README
    let (uC, rC) = reqLookup FUSE_ROOT_ID "0core0001rbt00000000000000000000-coreutils-9.5"
    let (eC, bC) = expectReply m "nix.lookup.core" uC rC
    assertEq "nix.lookup.core.err" 0 eC
    let coreNode = getU64 bC 0
    let (uCR, rCR) = reqLookup coreNode "README"
    let (eCR, bCR) = expectReply m "nix.lookup.core.readme" uCR rCR
    assertEq "nix.lookup.core.readme.err" 0 eCR
    let readmeNode = getU64 bCR 0
    let (uCO, rCO) = reqOpen readmeNode 0u
    let (eCO, bCO) = expectReply m "nix.open.core.readme" uCO rCO
    assertEq "nix.open.core.readme.err" 0 eCO
    let (uCRd, rCRd) = reqRead readmeNode (getU64 bCO 0) 0UL 4096u
    let (eCRd, bCRd) = expectReply m "nix.read.core.readme" uCRd rCRd
    assertEq "nix.read.core.readme.err" 0 eCRd
    assertEq "nix.read.core.readme.content" "rbt-os core-cli closure (read-only virtiofs)\n" (Encoding.ASCII.GetString bCRd)

    // Writes fail closed with EROFS
    let (uW, rW) = reqOpen helloNode 1u
    let (eW, _) = expectReply m "nix.open.wr.erofs" uW rW
    assertEq "nix.open.wr.erofs" EROFS eW

    let (uCr, rCr) = reqCreate dirNode "write-should-fail.txt" 0x241u
    let (eCr, _) = expectReply m "nix.create.erofs" uCr rCr
    assertEq "nix.create.erofs" EROFS eCr

    let (uMk, rMk) = reqMkdir FUSE_ROOT_ID "evil"
    let (eMk, _) = expectReply m "nix.mkdir.erofs" uMk rMk
    assertEq "nix.mkdir.erofs" EROFS eMk

    // Traversal rejected
    let (uTr, rTr) = reqLookup FUSE_ROOT_ID ".."
    let (eTr, _) = expectReply m "nix.lookup.dotdot" uTr rTr
    assertEq "nix.lookup.dotdot" EACCES eTr

testConfig ()
testHeadersAndBounds ()
testVfsScopeLifecycle ()
testSecurityAndLimits ()
testClosureRoMount ()
testDefaultNixStoreMount ()

printfn "test_hv_fs: %d passed, %d failed" passCount failCount
if failCount > 0 then exit 1
