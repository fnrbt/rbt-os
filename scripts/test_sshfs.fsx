#load "../lib/storage/VfsScope.fs"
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
    Sftp.Fstat (24u, handle4)
]

for p in packets do
    let enc = expectOk (sprintf "encode %A" p) (Sftp.encodePacket p)
    let dec = expectOk (sprintf "decode %A" p) (Sftp.decodePacket enc)
    assertEq (sprintf "roundtrip %A" p) p dec

// NAME filenames must decode exactly; the generic decoder's '?' fallback could
// alias another file.
let nameEntry (filename: string) : Sftp.NameEntry =
    { Filename = filename; Longname = "long"; Attrs = sampleAttrs }

// Encode a real one-entry NAME, then overwrite its filename bytes with raw.
// Filename bytes start after type, id, count, and length: 1 + 4 + 4 + 4.
let namePayloadWithRaw (raw: byte[]) : byte[] =
    let enc = expectOk "encode raw name" (Sftp.encodePacket (Sftp.Name (1u, [| nameEntry (String('a', raw.Length)) |])))
    Array.blit raw 0 enc 13 raw.Length
    enc

let malformedNames = [
    "invalid byte", [| 0x61uy; 0xFFuy; 0x62uy |]
    "lone continuation", [| 0x80uy |]
    "truncated at end", [| 0x61uy; 0xC3uy |]
    "lead before real '?'", [| 0xC3uy; 0x3Fuy |]
    "real '?' then invalid", [| 0x3Fuy; 0xFFuy |]
    "3-byte lead around real '?'", [| 0xE2uy; 0x3Fuy; 0x83uy |]
    "overlong slash", [| 0xC0uy; 0xAFuy |]
    "overlong '?'", [| 0xC0uy; 0xBFuy |]
    "surrogate", [| 0xEDuy; 0xA0uy; 0x80uy |]
    "above U+10FFFF", [| 0xF4uy; 0x90uy; 0x80uy; 0x80uy |]
]
for (label, raw) in malformedNames do
    assertEq ("malformed filename " + label)
        (Error "SFTP filename is not valid UTF-8")
        (Sftp.decodePacket (namePayloadWithRaw raw))

for name in [ ""; "?"; "a?b??"; "caf\u00e9"; "\u2603?\u00e9"; "\U0001D11E?.txt"; "\uFFFD" ] do
    let pkt = Sftp.Name (1u, [| nameEntry name; nameEntry "next" |])
    let enc = expectOk (sprintf "encode filename %A" name) (Sftp.encodePacket pkt)
    assertEq (sprintf "exact filename %A" name) pkt (expectOk (sprintf "decode filename %A" name) (Sftp.decodePacket enc))

// Only the filename is strict: a malformed display longname still decodes lossily.
let badLongname = expectOk "encode longname" (Sftp.encodePacket (Sftp.Name (1u, [| nameEntry "a" |])))
badLongname.[18] <- 0xFFuy // 13 + filename "a" + longname length
assertEq "lossy longname kept"
    (Sftp.Name (1u, [| { nameEntry "a" with Longname = "?ong" } |]))
    (expectOk "decode longname" (Sftp.decodePacket badLongname))

// Oversized handle rejected on encode and decode.
let bigHandle = Array.zeroCreate<byte> (Sftp.maxHandleBytes + 1)
expectErr "encode oversized handle" (Sftp.encodePacket (Sftp.Close (1u, bigHandle)))
expectErr "decode oversized handle" (Sftp.decodePacket (Array.concat [ [| Sftp.SSH_FXP_HANDLE |]; [| 0uy; 0uy; 0uy; 1uy |]; [| 0uy; 0uy; 1uy; 1uy |]; bigHandle ]))

// FSTAT is type 8, request id, then a length-prefixed handle bounded like CLOSE.
assertEq "fstat wire bytes"
    [| 8uy; 0uy; 0uy; 0uy; 24uy; 0uy; 0uy; 0uy; 4uy; 0xDEuy; 0xADuy; 0xBEuy; 0xEFuy |]
    (expectOk "encode fstat" (Sftp.encodePacket (Sftp.Fstat (24u, handle4))))
let maxFstat = Sftp.Fstat (1u, Array.zeroCreate<byte> Sftp.maxHandleBytes)
assertEq "fstat max handle" maxFstat (expectOk "decode max fstat" (Sftp.decodePacket (expectOk "encode max fstat" (Sftp.encodePacket maxFstat))))
expectErr "encode oversized fstat handle" (Sftp.encodePacket (Sftp.Fstat (1u, bigHandle)))
expectErr "decode oversized fstat handle" (Sftp.decodePacket (Array.concat [ [| Sftp.SSH_FXP_FSTAT |]; [| 0uy; 0uy; 0uy; 1uy |]; [| 0uy; 0uy; 1uy; 1uy |]; bigHandle ]))
expectErr "decode truncated fstat handle" (Sftp.decodePacket [| Sftp.SSH_FXP_FSTAT; 0uy; 0uy; 0uy; 1uy; 0uy; 0uy; 0uy; 4uy; 1uy |])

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
assertTrue "mismatch closes client" mismatchClient.Closed

// Client whose server sends VERSION, then the given bytes, then EOF.
// Also returns the stream close count and every buffer passed to Send.
let scriptedClient (label: string) (replies: byte[]) =
    let closes = ref 0
    let sent = ResizeArray<byte[]>()
    let inner = staticRecvStream (Array.append v3Frame replies)
    let stream : Sftp.SftpStream = {
        Send = fun buf off len ->
            sent.Add (Array.sub buf off len)
            inner.Send buf off len
        Recv = inner.Recv
        Close = fun () -> closes.Value <- closes.Value + 1
    }
    let client = expectOk (label + " init") (Sftp.init stream)
    client, closes, sent

let replyFrame (pkt: Sftp.Packet) : byte[] =
    frameBytes (expectOk "encode reply" (Sftp.encodePacket pkt))

let statusFrame (id: uint32) (code: uint32) : byte[] =
    replyFrame (Sftp.Status (id, { Code = code; Message = "already exists"; Language = "" }))

let expectRejected label (code: uint32) (res: Sftp.ExclusiveOpenResult) =
    match res with
    | Sftp.ExclusiveRejected st when st.Code = code -> passed <- passed + 1
    | other -> failwithf "FAIL [%s]: expected rejection %d, got %A" label code other

let expectUncertain label (res: Sftp.ExclusiveOpenResult) =
    match res with
    | Sftp.ExclusiveUncertain _ -> passed <- passed + 1
    | other -> failwithf "FAIL [%s]: expected uncertain, got %A" label other

let expectNotSent label (res: Sftp.ExclusiveOpenResult) =
    match res with
    | Sftp.ExclusiveNotSent _ -> passed <- passed + 1
    | other -> failwithf "FAIL [%s]: expected not sent, got %A" label other

let expectOpened label (res: Sftp.ExclusiveOpenResult) : byte[] =
    match res with
    | Sftp.ExclusiveOpened handle ->
        passed <- passed + 1
        handle
    | other -> failwithf "FAIL [%s]: expected handle, got %A" label other

// Broken replies close the transport exactly once and block later requests.
let brokenReplies = [
    "no reply", [||]
    "partial header", [| 0uy; 0uy |]
    "partial body", [| 0uy; 0uy; 0uy; 9uy; Sftp.SSH_FXP_HANDLE |]
    "bad frame length", [| 0uy; 0uy; 0uy; 0uy |]
    "malformed packet", frameBytes [| Sftp.SSH_FXP_HANDLE; 0uy |]
    "unknown packet type", frameBytes [| 250uy; 0uy; 0uy; 0uy; 1uy |]
    "request packet as reply", replyFrame (Sftp.Stat (1u, "/x"))
    "wrong id", replyFrame (Sftp.Handle (2u, handle4))
]
for (label, reply) in brokenReplies do
    let c, closes, sent = scriptedClient label reply
    expectErr (label + " fstat") (Sftp.fstat c handle4)
    assertTrue (label + " closed") c.Closed
    expectErr (label + " later fstat") (Sftp.fstat c handle4)
    Sftp.closeClient c
    assertEq (label + " stream closed once") 1 closes.Value
    assertEq (label + " nothing sent after close") 2 sent.Count

    let xc, xcloses, xsent = scriptedClient (label + " exclusive") reply
    expectUncertain (label + " exclusive") (Sftp.openExclusive xc "/work/x" Sftp.emptyAttrs)
    expectNotSent (label + " exclusive after close") (Sftp.openExclusive xc "/work/x" Sftp.emptyAttrs)
    assertEq (label + " exclusive closed once") 1 xcloses.Value
    assertEq (label + " exclusive sent once") 2 xsent.Count

// A failed or partial send is uncertain and closes the transport.
let mutable sendCalls = 0
let sendFailInner = staticRecvStream v3Frame
let sendFailStream : Sftp.SftpStream = {
    Send = fun _ _ _ ->
        sendCalls <- sendCalls + 1
        sendCalls = 1
    Recv = sendFailInner.Recv
    Close = sendFailInner.Close
}
let sendFailClient = expectOk "send-fail init" (Sftp.init sendFailStream)
expectUncertain "exclusive send failure" (Sftp.openExclusive sendFailClient "/work/x" Sftp.emptyAttrs)
assertTrue "send failure closes client" sendFailClient.Closed

// Exclusive open sends exactly one OPEN with WRITE | CREAT | EXCL.
let exClient, _, exSent = scriptedClient "exclusive ok" (replyFrame (Sftp.Handle (1u, handle4)))
assertEq "exclusive handle" handle4 (expectOpened "exclusive ok" (Sftp.openExclusive exClient "/work/x" Sftp.emptyAttrs))
assertEq "exclusive sends one request" 2 exSent.Count
assertEq "exclusive request"
    (Sftp.Open (1u, "/work/x", 0x2Au, Sftp.emptyAttrs))
    (expectOk "decode exclusive request" (Sftp.decodePacket (Array.sub exSent.[1] 4 (exSent.[1].Length - 4))))

for code in [ Sftp.SSH_FX_NO_SUCH_FILE; Sftp.SSH_FX_PERMISSION_DENIED; Sftp.SSH_FX_FAILURE; Sftp.SSH_FX_OP_UNSUPPORTED ] do
    let label = sprintf "exclusive status %d" code
    let c, closes, _ = scriptedClient label (statusFrame 1u code)
    expectRejected label code (Sftp.openExclusive c "/work/x" Sftp.emptyAttrs)
    assertEq (label + " keeps transport") 0 closes.Value

for (code, expectedCloses) in [ Sftp.SSH_FX_OK, 0; Sftp.SSH_FX_EOF, 0; Sftp.SSH_FX_BAD_MESSAGE, 0; Sftp.SSH_FX_NO_CONNECTION, 1; Sftp.SSH_FX_CONNECTION_LOST, 1; 99u, 0 ] do
    let label = sprintf "exclusive status %d" code
    let c, closes, _ = scriptedClient label (statusFrame 1u code)
    expectUncertain label (Sftp.openExclusive c "/work/x" Sftp.emptyAttrs)
    assertEq (label + " closes") expectedCloses closes.Value

let wrongKindClient, _, _ = scriptedClient "exclusive wrong kind" (replyFrame (Sftp.Data (1u, [| 1uy |])))
expectUncertain "exclusive wrong reply kind" (Sftp.openExclusive wrongKindClient "/work/x" Sftp.emptyAttrs)

// A request that cannot be encoded never touches the transport.
let longPathClient, longPathCloses, longPathSent = scriptedClient "exclusive long path" [||]
expectNotSent "exclusive oversized path" (Sftp.openExclusive longPathClient (String('a', Sftp.maxPacketBytes)) Sftp.emptyAttrs)
assertEq "oversized path not sent" 1 longPathSent.Count
assertEq "oversized path keeps transport" 0 longPathCloses.Value

// readChunk enforces the requested length and separates empty DATA from EOF.
let readReply (label: string) (reply: byte[]) (len: uint32) =
    let c, _, _ = scriptedClient label reply
    Sftp.readChunk c handle4 0UL len
let dataFrame (n: int) = replyFrame (Sftp.Data (1u, fill n 7uy))
assertEq "read exact" 4 (expectOk "read exact" (readReply "read exact" (dataFrame 4) 4u)).Length
assertEq "read short" 2 (expectOk "read short" (readReply "read short" (dataFrame 2) 4u)).Length
expectErr "read oversized DATA" (readReply "read oversized" (dataFrame 5) 4u)
expectErr "read DATA above chunk cap" (readReply "read above cap" (dataFrame (Sftp.maxReadChunk + 1)) 100000u)
expectErr "read empty DATA" (readReply "read empty" (dataFrame 0) 4u)
assertEq "read zero requested" 0 (expectOk "read zero" (readReply "read zero" (dataFrame 0) 0u)).Length
expectErr "read zero oversized" (readReply "read zero oversized" (dataFrame 1) 0u)
assertEq "read EOF" 0 (expectOk "read EOF" (readReply "read EOF" (statusFrame 1u Sftp.SSH_FX_EOF) 4u)).Length
expectErr "read failure status" (readReply "read failure" (statusFrame 1u Sftp.SSH_FX_FAILURE) 4u)

// readAll and listDir report a failed CLOSE.
let openEofClose (closeCode: uint32) =
    Array.concat [ replyFrame (Sftp.Handle (1u, handle4)); statusFrame 2u Sftp.SSH_FX_EOF; statusFrame 3u closeCode ]
let readCloseOk, _, _ = scriptedClient "readAll close ok" (openEofClose Sftp.SSH_FX_OK)
assertEq "readAll close ok" 0 (expectOk "readAll close ok" (Sftp.readAll readCloseOk "/x" 10L)).Length
let readCloseBad, _, _ = scriptedClient "readAll close error" (openEofClose Sftp.SSH_FX_FAILURE)
expectErr "readAll close error" (Sftp.readAll readCloseBad "/x" 10L)
let listCloseOk, _, _ = scriptedClient "listDir close ok" (openEofClose Sftp.SSH_FX_OK)
assertEq "listDir close ok" 0 (expectOk "listDir close ok" (Sftp.listDir listCloseOk "/x")).Length
let listCloseBad, _, _ = scriptedClient "listDir close error" (openEofClose Sftp.SSH_FX_FAILURE)
expectErr "listDir close error" (Sftp.listDir listCloseBad "/x")

// Only SSH_FX_EOF ends a directory: an empty NAME batch is an error, not a
// silently truncated listing. The directory handle is still closed.
let emptyBatchError : Result<Sftp.NameEntry[], string> = Error "SFTP server returned empty name batch without EOF"
let emptyBatch, _, _ = scriptedClient "readDir empty batch" (replyFrame (Sftp.Name (1u, [||])))
assertEq "readDir empty batch" emptyBatchError (Sftp.readDir emptyBatch handle4)
let readDirEof, _, _ = scriptedClient "readDir EOF" (statusFrame 1u Sftp.SSH_FX_EOF)
assertEq "readDir EOF" 0 (expectOk "readDir EOF" (Sftp.readDir readDirEof handle4)).Length

let emptyMidReplies = [
    replyFrame (Sftp.Handle (1u, handle4))
    replyFrame (Sftp.Name (2u, [| nameEntry "first" |]))
    replyFrame (Sftp.Name (3u, [||]))
    statusFrame 4u Sftp.SSH_FX_OK
]
let emptyMidList, emptyMidCloses, emptyMidSent = scriptedClient "listDir empty batch" (Array.concat emptyMidReplies)
assertEq "listDir empty batch" emptyBatchError (Sftp.listDir emptyMidList "/x")
assertEq "listDir empty batch closes handle" 5 emptyMidSent.Count
assertEq "listDir empty batch keeps transport" 0 emptyMidCloses.Value

// A malformed filename is a malformed reply, so it also drops the transport.
let badNameClient, badNameCloses, _ = scriptedClient "readDir malformed filename" (frameBytes (namePayloadWithRaw [| 0x61uy; 0xFFuy |]))
expectErr "readDir malformed filename" (Sftp.readDir badNameClient handle4)
assertEq "malformed filename closes transport" 1 badNameCloses.Value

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

// An open file handle follows its file across rename, path rebind, and unlink.
let fileHandle = expectOk "open a" (Sftp.openFile rawClient "/work/a" (Sftp.SSH_FXF_READ ||| Sftp.SSH_FXF_WRITE ||| Sftp.SSH_FXF_CREAT) Sftp.emptyAttrs)
expectOk "write a" (Sftp.writeChunk rawClient fileHandle 0UL (bytes "first") 0 5)
expectOk "rename a to b" (Sftp.rename rawClient "/work/a" "/work/b")
expectOk "rebind a" (Sftp.writeAll rawClient "/work/a" (bytes "replacement"))
let renamedAttrs = expectOk "fstat renamed" (Sftp.fstat rawClient fileHandle)
assertTrue "fstat is file" (Sftp.isFile renamedAttrs)
assertEq "fstat follows original" 5UL renamedAttrs.Size
expectOk "write through old handle" (Sftp.writeChunk rawClient fileHandle 5UL (bytes "+more") 0 5)
assertEq "handle reads original" "first+more" (text (expectOk "read handle" (Sftp.readChunk rawClient fileHandle 0UL 100u)))
assertEq "b has original" "first+more" (text (expectOk "read b" (Sftp.readAll rawClient "/work/b" 100L)))
assertEq "a has replacement" "replacement" (text (expectOk "read a" (Sftp.readAll rawClient "/work/a" 100L)))
expectOk "unlink b" (Sftp.remove rawClient "/work/b")
assertEq "fstat after unlink" 10UL (expectOk "fstat unlinked" (Sftp.fstat rawClient fileHandle)).Size
expectOk "close file handle" (Sftp.closeHandle rawClient fileHandle)
expectErr "fstat closed handle" (Sftp.fstat rawClient fileHandle)
assertTrue "status error keeps client open" (not rawClient.Closed)

// Directory handles keep their identity too.
expectOk "mkdir d1" (Sftp.mkdir rawClient "/work/d1" Sftp.emptyAttrs)
expectOk "write d1/inside" (Sftp.writeAll rawClient "/work/d1/inside" (bytes "x"))
let dirHandle = expectOk "opendir d1" (Sftp.openDir rawClient "/work/d1")
expectOk "rename d1 to d2" (Sftp.rename rawClient "/work/d1" "/work/d2")
expectOk "rebind d1" (Sftp.mkdir rawClient "/work/d1" Sftp.emptyAttrs)
assertTrue "fstat directory" (Sftp.isDir (expectOk "fstat dir" (Sftp.fstat rawClient dirHandle)))
let dirBatch = expectOk "readdir renamed" (Sftp.readDir rawClient dirHandle)
assertTrue "dir handle follows original" (dirBatch |> Array.exists (fun e -> e.Filename = "inside"))
expectOk "close dir handle" (Sftp.closeHandle rawClient dirHandle)

// Exclusive create never touches an existing file.
expectRejected "exclusive existing" Sftp.SSH_FX_FAILURE (Sftp.openExclusive rawClient "/work/a" Sftp.emptyAttrs)
assertEq "existing not truncated" "replacement" (text (expectOk "reread a" (Sftp.readAll rawClient "/work/a" 100L)))
expectRejected "exclusive missing parent" Sftp.SSH_FX_NO_SUCH_FILE (Sftp.openExclusive rawClient "/work/none/x" Sftp.emptyAttrs)
let newHandle = expectOpened "exclusive new" (Sftp.openExclusive rawClient "/work/new" Sftp.emptyAttrs)
expectOk "exclusive write" (Sftp.writeChunk rawClient newHandle 0UL (bytes "export") 0 6)
assertEq "exclusive fstat" 6UL (expectOk "exclusive fstat" (Sftp.fstat rawClient newHandle)).Size
expectOk "exclusive close" (Sftp.closeHandle rawClient newHandle)
expectRejected "exclusive again" Sftp.SSH_FX_FAILURE (Sftp.openExclusive rawClient "/work/new" Sftp.emptyAttrs)
assertEq "exclusive content kept" "export" (text (expectOk "read new" (Sftp.readAll rawClient "/work/new" 100L)))

Sftp.closeClient rawClient
expectErr "closed client rejects stat" (Sftp.stat rawClient "/work")

// Connection lost after the server processed the OPEN: the outcome is uncertain,
// and here the file really was created.
let lostServer = SshFs.createLoopbackStream ()
let mutable linkDown = false
let lostStream : Sftp.SftpStream = {
    Send = lostServer.Send
    Recv = fun buf off len -> if linkDown then 0 else lostServer.Recv buf off len
    Close = fun () -> ()
}
let lostClient = expectOk "lost init" (Sftp.init lostStream)
linkDown <- true
expectUncertain "exclusive reply lost" (Sftp.openExclusive lostClient "/work/lost" Sftp.emptyAttrs)
assertTrue "lost reply closes client" lostClient.Closed
let undelivered = Array.zeroCreate<byte> 4096
assertTrue "server had replied" (lostServer.Recv undelivered 0 undelivered.Length > 0)
let recheckClient = expectOk "recheck init" (Sftp.init lostServer)
assertEq "file was created" 0UL (expectOk "recheck stat" (Sftp.stat recheckClient "/work/lost")).Size
Sftp.closeClient recheckClient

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
