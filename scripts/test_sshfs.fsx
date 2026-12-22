#load "../user/ssh_term/Sftp.fs"
#load "../user/ssh_term/SshFs.fs"

open System

let mutable passed = 0

let assertTrue label cond =
    if not cond then failwithf "FAIL [%s]: condition was false" label
    passed <- passed + 1

let assertEq label expected actual =
    if expected <> actual then
        failwithf "FAIL [%s]: expected %A, got %A" label expected actual
    passed <- passed + 1

let expectOk label res =
    match res with
    | Ok v ->
        passed <- passed + 1
        v
    | Error e -> failwithf "FAIL [%s]: expected Ok, got Error %A" label e

let expectErr label res =
    match res with
    | Ok v -> failwithf "FAIL [%s]: expected Error, got Ok %A" label v
    | Error _ -> passed <- passed + 1

let bytes (s: string) = Sftp.utf8Encode s
let text (b: byte[]) = Sftp.utf8Decode b
let fill (n: int) (v: byte) = Array.create n v

// Wrap an SftpStream so Recv returns at most `maxPerRead` bytes per call.
let dripStream (inner: Sftp.SftpStream) (maxPerRead: int) : Sftp.SftpStream =
    {
        Send = inner.Send
        Recv = fun buf off len ->
            let cap = if len < maxPerRead then len else maxPerRead
            inner.Recv buf off cap
        Close = inner.Close
    }

// Static fake stream returning predetermined bytes for framing/protocol error tests.
let staticRecvStream (data: byte[]) : Sftp.SftpStream =
    let mutable pos = 0
    {
        Send = fun _ _ _ -> true
        Recv = fun buf off len ->
            let avail = data.Length - pos
            if avail <= 0 then 0
            else
                let n = if len < avail then len else avail
                Array.blit data pos buf off n
                pos <- pos + n
                n
        Close = fun () -> ()
    }

let frameBytes (payload: byte[]) : byte[] =
    let out = Array.zeroCreate<byte> (4 + payload.Length)
    Sftp.writeU32 out 0 (uint32 payload.Length)
    Array.blit payload 0 out 4 payload.Length
    out

// ============================================================================
// 1. UTF-8 encode/decode round-trip (no System.String(char[]))
// ============================================================================
for s in [ ""; "hello"; "a/b/c.txt"; " !\"#$%&'()*+,-./0123456789:;<=>?@AZ[\\]^_`az{|}~"; "line1\nline2\ttab"; "caf\u00e9"; "\u00e0\u00e8\u2603" ] do
    let enc = Sftp.utf8Encode s
    let dec = Sftp.utf8Decode enc
    assertEq (sprintf "utf8 roundtrip %A" s) s dec

// Invalid / overlong UTF-8 produces replacement '?' without throwing or decoding as ASCII.
assertEq "utf8 invalid lead" "?" (Sftp.utf8Decode [| 0xFFuy |])
assertEq "utf8 truncated 2-byte" "?" (Sftp.utf8Decode [| 0xC3uy |])
assertEq "utf8 overlong 2-byte" "?" (Sftp.utf8Decode [| 0xC0uy; 0xAFuy |])
assertEq "utf8 overlong 3-byte" "?" (Sftp.utf8Decode [| 0xE0uy; 0x80uy; 0xAFuy |])
assertEq "utf8 overlong 4-byte" "?" (Sftp.utf8Decode [| 0xF0uy; 0x80uy; 0x80uy; 0xAFuy |])

// Integer formatting helpers
assertEq "u32ToDec 0" "0" (Sftp.u32ToDec 0u)
assertEq "u32ToDec max" "4294967295" (Sftp.u32ToDec UInt32.MaxValue)
assertEq "i64ToDec 0" "0" (Sftp.i64ToDec 0L)
assertEq "i64ToDec neg" "-12345" (Sftp.i64ToDec -12345L)
assertEq "i64ToDec min" "-9223372036854775808" (Sftp.i64ToDec Int64.MinValue)

// ============================================================================
// 2. SFTP v3 wire codec round-trip for every packet type
// ============================================================================
let sampleAttrs : Sftp.FileAttrs = {
    Flags = Sftp.SSH_FILEXFER_ATTR_SIZE ||| Sftp.SSH_FILEXFER_ATTR_UIDGID ||| Sftp.SSH_FILEXFER_ATTR_PERMISSIONS ||| Sftp.SSH_FILEXFER_ATTR_ACMODTIME
    Size = 0x123456789ABCDEF0UL
    Uid = 1000u
    Gid = 1001u
    Permissions = Sftp.S_IFREG ||| 0x1A4u
    Atime = 1700000100u
    Mtime = 1700000200u
}

let handle4 = [| 0xDEuy; 0xADuy; 0xBEuy; 0xEFuy |]
let packets : Sftp.Packet list = [
    Sftp.Init 3u
    Sftp.Version 3u
    Sftp.Open (7u, "/work/file.txt", Sftp.SSH_FXF_READ ||| Sftp.SSH_FXF_WRITE ||| Sftp.SSH_FXF_CREAT, sampleAttrs)
    Sftp.Close (8u, handle4)
    Sftp.Read (9u, handle4, 4096UL, 16384u)
    Sftp.Write (10u, handle4, 8192UL, [| 1uy; 2uy; 3uy; 4uy; 5uy |])
    Sftp.Lstat (11u, "/work/link")
    Sftp.Stat (12u, "/work/file.txt")
    Sftp.OpenDir (13u, "/work")
    Sftp.ReadDir (14u, handle4)
    Sftp.Remove (15u, "/work/old.txt")
    Sftp.Mkdir (16u, "/work/newdir", Sftp.emptyAttrs)
    Sftp.Rmdir (17u, "/work/olddir")
    Sftp.Rename (18u, "/work/a", "/work/b")
    Sftp.Status (19u, { Code = Sftp.SSH_FX_PERMISSION_DENIED; Message = "nope"; Language = "en" })
    Sftp.Handle (20u, handle4)
    Sftp.Data (21u, [| 0xAAuy; 0xBBuy; 0xCCuy |])
    Sftp.Name (22u, [| { Filename = "a.txt"; Longname = "-rw-r--r-- a.txt"; Attrs = sampleAttrs } |])
    Sftp.Attrs (23u, sampleAttrs)
]

for p in packets do
    let enc = expectOk (sprintf "encode %A" p) (Sftp.encodePacket p)
    let dec = expectOk (sprintf "decode %A" p) (Sftp.decodePacket enc)
    assertEq (sprintf "roundtrip %A" p) p dec

// Oversized handle rejected on encode and decode.
let bigHandle = Array.zeroCreate<byte> (Sftp.maxHandleBytes + 1)
expectErr "encode oversized handle" (Sftp.encodePacket (Sftp.Close (1u, bigHandle)))
expectErr "decode oversized handle" (Sftp.decodePacket (Array.concat [ [| Sftp.SSH_FXP_HANDLE |]; [| 0uy; 0uy; 0uy; 1uy |]; [| 0uy; 0uy; 1uy; 1uy |]; bigHandle ]))

// Decode rejects empty, truncated, and unknown packet types.
expectErr "decode empty" (Sftp.decodePacket [||])
expectErr "decode truncated init" (Sftp.decodePacket [| Sftp.SSH_FXP_INIT; 0uy; 0uy |])
expectErr "decode unknown type" (Sftp.decodePacket [| 250uy; 0uy; 0uy; 0uy; 1uy |])

// SSH_FXP_VERSION with extension pairs skips cleanly.
let versionWithExt =
    let w = Array.zeroCreate<byte> (1 + 4 + 4 + 3 + 4 + 1)
    w.[0] <- Sftp.SSH_FXP_VERSION
    Sftp.writeU32 w 1 3u
    Sftp.writeU32 w 5 3u
    w.[9] <- byte 'e'; w.[10] <- byte 'x'; w.[11] <- byte 't'
    Sftp.writeU32 w 12 1u
    w.[16] <- byte '1'
    w
assertEq "decode version with extension" (Sftp.Version 3u) (expectOk "version ext" (Sftp.decodePacket versionWithExt))

// ============================================================================
// 3. Framing bounds, version check, and strict request-id matching
// ============================================================================
// Length = 0 rejected.
expectErr "frame len 0" (Sftp.readFrame (staticRecvStream [| 0uy; 0uy; 0uy; 0uy |]))
// Length > maxPacketBytes rejected without huge allocation.
let overFrame = Array.zeroCreate<byte> 4
Sftp.writeU32 overFrame 0 (uint32 Sftp.maxPacketBytes + 1u)
expectErr "frame oversized" (Sftp.readFrame (staticRecvStream overFrame))
// Truncated frame body rejected.
expectErr "frame truncated" (Sftp.readFrame (staticRecvStream [| 0uy; 0uy; 0uy; 10uy; 1uy; 2uy |]))

// Server version < 3 rejected on init.
let oldVerFrame = frameBytes (expectOk "enc v2" (Sftp.encodePacket (Sftp.Version 2u)))
expectErr "init rejects v2" (Sftp.init (staticRecvStream oldVerFrame))

// Request-id mismatch rejected strictly.
let v3Frame = frameBytes (expectOk "enc v3" (Sftp.encodePacket (Sftp.Version 3u)))
let wrongIdReply = frameBytes (expectOk "enc bad id" (Sftp.encodePacket (Sftp.Attrs (999u, sampleAttrs))))
let mismatchStream = staticRecvStream (Array.concat [ v3Frame; wrongIdReply ])
let mismatchClient = expectOk "init mismatch client" (Sftp.init mismatchStream)
expectErr "stat rejects mismatched request-id" (Sftp.stat mismatchClient "/work")

// ============================================================================
// 4. Raw Sftp.Client round-trip with 1-byte drip Recv and >32 KiB file
// ============================================================================
let rawStream = dripStream (SshFs.createLoopbackStream ()) 3
let rawClient = expectOk "raw init" (Sftp.init rawStream)
assertEq "server version" 3u rawClient.ServerVersion

expectOk "raw mkdir" (Sftp.mkdir rawClient "/work/rawdir" Sftp.emptyAttrs)
let bigData = Array.init 70000 (fun i -> byte ((i * 37 + 13) &&& 0xFF))
expectOk "raw writeAll 70KB" (Sftp.writeAll rawClient "/work/rawdir/big.bin" bigData)
let bigRead = expectOk "raw readAll 70KB" (Sftp.readAll rawClient "/work/rawdir/big.bin" 100000L)
assertEq "raw 70KB length" bigData.Length bigRead.Length
assertTrue "raw 70KB content exact" (bigData = bigRead)

let bigStat = expectOk "raw stat 70KB" (Sftp.stat rawClient "/work/rawdir/big.bin")
assertTrue "raw stat is file" (Sftp.isFile bigStat)
assertEq "raw stat size" 70000L (int64 bigStat.Size)

let bigLstat = expectOk "raw lstat 70KB" (Sftp.lstat rawClient "/work/rawdir/big.bin")
assertEq "raw lstat size" 70000L (int64 bigLstat.Size)

// readAll enforces maxBytes strictly.
expectErr "raw readAll exceeds maxBytes" (Sftp.readAll rawClient "/work/rawdir/big.bin" 69999L)

// listDir includes raw entries including "." and "..".
let rawEntries = expectOk "raw listDir" (Sftp.listDir rawClient "/work/rawdir")
assertTrue "raw listDir has big.bin" (rawEntries |> Array.exists (fun e -> e.Filename = "big.bin"))
assertTrue "raw listDir has dot" (rawEntries |> Array.exists (fun e -> e.Filename = "."))

expectOk "raw rename" (Sftp.rename rawClient "/work/rawdir/big.bin" "/work/rawdir/big2.bin")
expectErr "raw old name gone" (Sftp.stat rawClient "/work/rawdir/big.bin")
expectOk "raw remove" (Sftp.remove rawClient "/work/rawdir/big2.bin")
expectOk "raw rmdir" (Sftp.rmdir rawClient "/work/rawdir")
Sftp.closeClient rawClient
expectErr "closed client rejects stat" (Sftp.stat rawClient "/work")

// ============================================================================
// 5. SshFs.mount root canonicalization and validation
// ============================================================================
let fsClient = expectOk "fs init" (Sftp.init (SshFs.createLoopbackStream ()))
expectErr "mount relative root rejected" (SshFs.mount "work" 1024L false fsClient)
expectErr "mount .. root rejected" (SshFs.mount "/work/.." 1024L false fsClient)
expectErr "mount backslash root rejected" (SshFs.mount "/work\\sub" 1024L false fsClient)
expectErr "mount NUL root rejected" (SshFs.mount "/work\000" 1024L false fsClient)
expectErr "mount negative maxBytes rejected" (SshFs.mount "/work" -1L false fsClient)
expectErr "mount missing root rejected" (SshFs.mount "/nope" 1024L false fsClient)
expectErr "mount file root rejected" (SshFs.mount "/secret.txt" 1024L false fsClient)

let rootMount = expectOk "mount /work//./" (SshFs.mount "/work//./" 1024L false fsClient)
assertEq "canonical root" "/work" (SshFs.mountRoot rootMount)
assertTrue "root live" (SshFs.isLive rootMount)
assertTrue "root writable" (not (SshFs.isReadOnly rootMount))
assertEq "root maxBytes" 1024L (SshFs.effectiveMaxBytes rootMount)

expectOk "mkdir docs" (SshFs.mkdir rootMount "docs")
expectOk "mkdir empty" (SshFs.mkdir rootMount "empty")
expectOk "write hello" (SshFs.writeFile rootMount "hello.txt" (bytes "alpha"))
expectOk "write via ./docs/./note.txt" (SshFs.writeFile rootMount "./docs/./note.txt" (bytes "note-body"))
assertEq "read hello" "alpha" (text (expectOk "read hello" (SshFs.readFile rootMount "hello.txt")))
assertEq "read normalized note" "note-body" (text (expectOk "read note" (SshFs.readFile rootMount "docs/note.txt")))

let entries = expectOk "listDir root" (SshFs.listDir rootMount "")
assertEq "listDir excludes . and .." 3 entries.Length
assertEq "listDir[0]" "docs" entries.[0].Name
assertEq "listDir[1]" "empty" entries.[1].Name
assertEq "listDir[2]" "hello.txt" entries.[2].Name

// ============================================================================
// 6. Strict path containment / escape rejection
// ============================================================================
let badPaths = [
    ".."
    "../"
    "../secret.txt"
    "docs/../../secret.txt"
    "docs/../hello.txt"
    "docs/.."
    "/"
    "/secret.txt"
    "/work/hello.txt"
    "a\\b"
    "..\\secret.txt"
    "docs\\..\\hello.txt"
    "docs/file\\x"
    "docs/"
    "docs//note.txt"
    "//docs"
    "a\000b"
    "hello\000.txt"
    "a\nb"
    "a\tb"
    "a\127b"
    String.replicate 256 "x"
]

for p in badPaths do
    expectErr (sprintf "read reject %A" p) (SshFs.readFile rootMount p)
    expectErr (sprintf "write reject %A" p) (SshFs.writeFile rootMount p (bytes "x"))
    expectErr (sprintf "mkdir reject %A" p) (SshFs.mkdir rootMount p)
    expectErr (sprintf "remove reject %A" p) (SshFs.remove rootMount p)
    expectErr (sprintf "list reject %A" p) (SshFs.listDir rootMount p)
    expectErr (sprintf "stat reject %A" p) (SshFs.stat rootMount p)
    expectErr (sprintf "rename src reject %A" p) (SshFs.rename rootMount p "ok.txt")
    expectErr (sprintf "rename dst reject %A" p) (SshFs.rename rootMount "hello.txt" p)
    expectErr (sprintf "subdir reject %A" p) (SshFs.attenuateSubdir p rootMount)

// Depth > 32 rejected.
let deep33 = Array.create 33 "d" |> String.concat "/"
expectErr "depth 33 rejected" (SshFs.readFile rootMount deep33)

// "" and "." allowed for listDir/stat, rejected for file/mutation ops.
for alias in [ ""; "." ] do
    let _ = expectOk (sprintf "list root %A" alias) (SshFs.listDir rootMount alias)
    assertTrue (sprintf "stat root dir %A" alias) (expectOk (sprintf "stat root %A" alias) (SshFs.stat rootMount alias)).IsDir
    expectErr (sprintf "read root %A" alias) (SshFs.readFile rootMount alias)
    expectErr (sprintf "write root %A" alias) (SshFs.writeFile rootMount alias (bytes "x"))
    expectErr (sprintf "mkdir root %A" alias) (SshFs.mkdir rootMount alias)
    expectErr (sprintf "remove root %A" alias) (SshFs.remove rootMount alias)

// ============================================================================
// 7. Monotonic attenuation: attenuateReadOnly, attenuateSubdir, attenuateQuota
// ============================================================================
let ro = expectOk "attenuateReadOnly" (SshFs.attenuateReadOnly rootMount)
assertTrue "ro isReadOnly" (SshFs.isReadOnly ro)
assertEq "ro reads hello" "alpha" (text (expectOk "ro read hello" (SshFs.readFile ro "hello.txt")))
let _ = expectOk "ro list" (SshFs.listDir ro "")
let _ = expectOk "ro stat" (SshFs.stat ro "hello.txt")
expectErr "ro deny new write" (SshFs.writeFile ro "new.txt" (bytes "no"))
expectErr "ro deny overwrite" (SshFs.writeFile ro "hello.txt" (bytes "no"))
expectErr "ro deny mkdir" (SshFs.mkdir ro "newdir")
expectErr "ro deny remove" (SshFs.remove ro "hello.txt")
expectErr "ro deny rename" (SshFs.rename ro "hello.txt" "h2.txt")
assertEq "hello untouched after ro denials" "alpha" (text (expectOk "verify hello" (SshFs.readFile rootMount "hello.txt")))

// Subdir derived from read-only inherits read-only (monotonic!).
let roDocs = expectOk "ro attenuateSubdir docs" (SshFs.attenuateSubdir "docs" ro)
assertTrue "roDocs inherits readOnly" (SshFs.isReadOnly roDocs)
assertEq "roDocs root" "/work/docs" (SshFs.mountRoot roDocs)
assertEq "roDocs read note" "note-body" (text (expectOk "roDocs read" (SshFs.readFile roDocs "note.txt")))
expectErr "roDocs deny write" (SshFs.writeFile roDocs "x.txt" (bytes "no"))
expectErr "roDocs cannot read parent hello" (SshFs.readFile roDocs "hello.txt")
expectErr "roDocs cannot escape .." (SshFs.readFile roDocs "../hello.txt")

// Subdir must exist and be a directory.
expectErr "subdir missing" (SshFs.attenuateSubdir "missing" rootMount)
expectErr "subdir file" (SshFs.attenuateSubdir "hello.txt" rootMount)

// Quota attenuation is strictly monotonic.
expectErr "quota negative" (SshFs.attenuateQuota -1L rootMount)
expectErr "quota escalation" (SshFs.attenuateQuota 1025L rootMount)
let roQuota = expectOk "quota narrow on ro" (SshFs.attenuateQuota 512L ro)
assertEq "roQuota cap" 512L (SshFs.effectiveMaxBytes roQuota)
assertTrue "roQuota stays readOnly" (SshFs.isReadOnly roQuota)
expectErr "roQuota cannot escalate back" (SshFs.attenuateQuota 600L roQuota)

// ============================================================================
// 8. Byte quota enforcement (single dir, overwrite, shrink, parent chain)
// ============================================================================
expectOk "mkdir qdir" (SshFs.mkdir rootMount "qdir")
expectOk "mkdir qdir/child" (SshFs.mkdir rootMount "qdir/child")
let qRoot = expectOk "mount qdir 100B" (SshFs.mount "/work/qdir" 100L false fsClient)

expectOk "q write f1 60" (SshFs.writeFile qRoot "f1" (fill 60 0x41uy))
expectOk "q write f2 40 (exact 100)" (SshFs.writeFile qRoot "f2" (fill 40 0x42uy))
expectErr "q new +1 fails" (SshFs.writeFile qRoot "f3" [| 0x43uy |])
expectErr "q f3 absent" (SshFs.stat qRoot "f3")
expectErr "q overwrite +1 fails" (SshFs.writeFile qRoot "f1" (fill 61 0x58uy))
assertEq "q f1 intact len" 60 (expectOk "q read f1" (SshFs.readFile qRoot "f1")).Length
assertEq "q f1 intact byte" 0x41uy (expectOk "q read f1 b" (SshFs.readFile qRoot "f1")).[0]

// Same-size overwrite succeeds.
expectOk "q overwrite same size" (SshFs.writeFile qRoot "f1" (fill 60 0x44uy))
assertEq "q f1 updated byte" 0x44uy (expectOk "q read f1 upd" (SshFs.readFile qRoot "f1")).[0]

// Shrink 60 -> 20 frees 40 bytes.
expectOk "q shrink f1 to 20" (SshFs.writeFile qRoot "f1" (fill 20 0x45uy))
assertEq "q f1 shrunk size" 20L (expectOk "q stat f1" (SshFs.stat qRoot "f1")).Size

// Child with 60B quota inside parent (currently 60/100 used): 40B succeeds, 41B fails parent!
let qChild = expectOk "q narrow child 60B" (qRoot |> SshFs.attenuateSubdir "child" |> Result.bind (SshFs.attenuateQuota 60L))
expectOk "q child write 40 (parent=100)" (SshFs.writeFile qChild "c1" (fill 40 0x46uy))
expectErr "q child write 41 fails parent" (SshFs.writeFile qChild "c2" [| 0x47uy |])
expectErr "q child c2 absent" (SshFs.stat qChild "c2")

// ============================================================================
// 9. Generation-safe revoke cascade (siblings and parents unaffected)
// ============================================================================
let sibA = expectOk "sibA subdir docs" (SshFs.attenuateSubdir "docs" rootMount)
let sibACopy = sibA // retain stale copy before revoke
let sibAChild = expectOk "sibAChild ro" (SshFs.attenuateReadOnly sibA)
let sibB = expectOk "sibB subdir empty" (SshFs.attenuateSubdir "empty" rootMount)

// Revoking child does not disturb parent or sibling.
let tempChild = expectOk "tempChild" (SshFs.attenuateReadOnly sibA)
SshFs.revoke tempChild
assertTrue "tempChild revoked" (not (SshFs.isLive tempChild))
expectErr "tempChild denied" (SshFs.listDir tempChild "")
assertTrue "sibA still live" (SshFs.isLive sibA)
assertTrue "sibAChild still live" (SshFs.isLive sibAChild)

// Revoking sibA invalidates sibA, its stale copy, AND sibAChild, but NOT rootMount or sibB.
SshFs.revoke sibA
assertTrue "sibA revoked" (not (SshFs.isLive sibA))
assertTrue "sibACopy revoked" (not (SshFs.isLive sibACopy))
assertTrue "sibAChild cascade revoked" (not (SshFs.isLive sibAChild))
assertTrue "rootMount still live" (SshFs.isLive rootMount)
assertTrue "sibB still live" (SshFs.isLive sibB)

expectErr "revoked listDir" (SshFs.listDir sibACopy "")
expectErr "revoked stat" (SshFs.stat sibACopy "note.txt")
expectErr "revoked readFile" (SshFs.readFile sibACopy "note.txt")
expectErr "revoked writeFile" (SshFs.writeFile sibACopy "x.txt" (bytes "no"))
expectErr "revoked mkdir" (SshFs.mkdir sibACopy "d")
expectErr "revoked remove" (SshFs.remove sibACopy "note.txt")
expectErr "revoked rename" (SshFs.rename sibACopy "note.txt" "n2.txt")
expectErr "revoked attenuateReadOnly" (SshFs.attenuateReadOnly sibACopy)
expectErr "revoked attenuateSubdir" (SshFs.attenuateSubdir "" sibACopy)
expectErr "revoked attenuateQuota" (SshFs.attenuateQuota 10L sibACopy)
expectErr "cascade revoked readFile" (SshFs.readFile sibAChild "note.txt")

// Sibling B remains fully functional.
expectOk "sibB write" (SshFs.writeFile sibB "alive.txt" (bytes "still-alive"))
assertEq "sibB read" "still-alive" (text (expectOk "sibB read" (SshFs.readFile sibB "alive.txt")))
expectOk "sibB rename" (SshFs.rename sibB "alive.txt" "alive2.txt")
expectOk "sibB remove file" (SshFs.remove sibB "alive2.txt")
expectOk "root remove empty dir" (SshFs.remove rootMount "empty")

Sftp.closeClient fsClient
assertTrue "closed client marks root dead" (not (SshFs.isLive rootMount))

// ============================================================================
// 10. Offline bootProbe ()
// ============================================================================
let probeMsg = expectOk "bootProbe" (SshFs.bootProbe ())
assertTrue "bootProbe PASS message" (probeMsg.Contains("PASS"))

printfn "PASS: SFTP v3 + SSHFS (%d assertions) | %s" passed probeMsg
