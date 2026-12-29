// Scoped document access over SSHFS, against the in-memory SFTP v3 server:
//   dotnet fsi --define:HOST_TEST scripts/test_sshfs_documents.fsx
//
// Export only creates direct children of the trusted session root "/". SFTP v3
// cannot prove that a remote subdirectory was not replaced, so nothing exports
// below one. Opening and importing work at any depth.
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

/// Compare contents without printing them.
let sameBytes label (expected: byte[]) (actual: byte[]) =
    assertEq (label + " length") expected.Length actual.Length
    let difference = Seq.zip expected actual |> Seq.tryFindIndex (fun (a, b) -> a <> b)
    assertEq (label + " first difference") None difference

// F# Result, as returned by Sftp and SshFs.
let expectOk label (res: Result<'a, string>) : 'a =
    match res with
    | Ok v ->
        passed <- passed + 1
        v
    | Error e -> failwithf "FAIL [%s]: expected Ok, got Error %s" label e

// VfsScope.ScopeResult. VfsScope stays unopened: its Ok would shadow Result's.
let granted label (res: VfsScope.ScopeResult<'a>) : 'a =
    match res with
    | VfsScope.Ok v ->
        passed <- passed + 1
        v
    | VfsScope.Err e -> failwithf "FAIL [%s]: expected Ok, got Err %A" label e

let refusal label (res: VfsScope.ScopeResult<'a>) : VfsScope.ScopeError =
    match res with
    | VfsScope.Ok _ -> failwithf "FAIL [%s]: expected a refusal" label
    | VfsScope.Err e ->
        passed <- passed + 1
        e

let refused label res = refusal label res |> ignore
let refusedWith label expected res = assertEq label expected (refusal label res)

let bind f res =
    match res with
    | VfsScope.Ok v -> f v
    | VfsScope.Err e -> VfsScope.Err e

let pattern n seed = Array.init n (fun i -> byte ((i * 37 + seed) &&& 0xFF))

// ============================================================================
// A client connection observed packet by packet. Every request still reaches
// the real loopback server; hooks may act around it, alter it or lose its reply.
// ============================================================================
type Wire = {
    /// Every request the client tried to send, including on a dead transport.
    Requests: ResizeArray<Sftp.Packet>
    /// Path and server handle of each successful file OPEN.
    Opened: ResizeArray<string * byte[]>
    mutable Before: Sftp.Packet -> Sftp.Packet
    /// Runs once the server has acted, before the client sees the reply.
    mutable After: Sftp.Packet -> unit
    /// The server acts, but the connection drops instead of delivering the reply.
    mutable Lose: Sftp.Packet -> bool
    mutable Down: bool
}

let observe (server: Sftp.SftpStream) (wire: Wire) : Sftp.SftpStream =
    let mutable reply : byte[] = [||]
    let mutable pos = 0
    {
        Send = fun buf off len ->
            assertEq "one whole frame per Send" (len - 4) (int (Sftp.readU32 buf off))
            let request = expectOk "decode request" (Sftp.decodePacket (Array.sub buf (off + 4) (len - 4)))
            wire.Requests.Add request
            if wire.Down then false
            else
                expectOk "forward request" (Sftp.sendPacket server (wire.Before request))
                let payload = expectOk "server reply" (Sftp.readFrame server)
                match request, Sftp.decodePacket payload with
                | Sftp.Open (_, path, _, _), Ok (Sftp.Handle (_, handle)) -> wire.Opened.Add (path, handle)
                | _ -> ()
                wire.After request
                if wire.Lose request then wire.Down <- true
                else
                    let header = Array.zeroCreate<byte> 4
                    Sftp.writeU32 header 0 (uint32 payload.Length)
                    reply <- Array.append header payload
                    pos <- 0
                true
        Recv = fun buf off len ->
            if wire.Down then 0
            else
                // Deliver in fragments, so that no reply arrives in one piece.
                let n = min 1021 (min len (reply.Length - pos))
                Array.blit reply pos buf off n
                pos <- pos + n
                n
        Close = fun () -> wire.Down <- true
    }

type Session = {
    Wire: Wire
    /// Another connection to the same server: setup, inspection, remote activity.
    Peer: Sftp.Client
    Client: Sftp.Client
    Root: SshFs.Mount
    Work: SshFs.Mount
}

let connectWith maxBytes readOnly =
    let server = SshFs.createLoopbackStream ()
    let peer = expectOk "peer init" (Sftp.init server)
    let wire = {
        Requests = ResizeArray ()
        Opened = ResizeArray ()
        Before = fun packet -> packet
        After = fun _ -> ()
        Lose = fun _ -> false
        Down = false
    }
    let client = expectOk "client init" (Sftp.init (observe server wire))
    let root = expectOk "server-rooted mount" (SshFs.mountServerRooted maxBytes readOnly client)
    let work = expectOk "work subdir" (SshFs.attenuateSubdir "work" root)
    { Wire = wire; Peer = peer; Client = client; Root = root; Work = work }

let connect () = connectWith 1000000L false

// The peer acts on absolute server paths.
let putAt s path data = expectOk ("put " + path) (Sftp.writeAll s.Peer path data)
let getAt s path = expectOk ("get " + path) (Sftp.readAll s.Peer path 1000000L)
let mkdirAt s path = expectOk ("mkdir " + path) (Sftp.mkdir s.Peer path Sftp.emptyAttrs)
let absent label s path =
    match Sftp.stat s.Peer path with
    | Ok _ -> failwithf "FAIL [%s]: %s exists" label path
    | Error _ -> passed <- passed + 1

let put s name data = putAt s ("/work/" + name) data

/// Narrow a mount without moving its root.
let quotaView maxBytes mount = expectOk "quota view" (SshFs.attenuateQuota maxBytes mount)

let isCreate packet =
    match packet with
    | Sftp.Open (_, _, flags, _) -> (flags &&& Sftp.SSH_FXF_CREAT) <> 0u
    | _ -> false

let isOpen packet = match packet with Sftp.Open _ -> true | _ -> false
let isRead packet = match packet with Sftp.Read _ -> true | _ -> false
let isWrite packet = match packet with Sftp.Write _ -> true | _ -> false

/// CLOSE of a file handle; directory handles from quota walks do not count.
let isFileClose wire packet =
    match packet with
    | Sftp.Close (_, handle) -> wire.Opened.Exists (fun (_, opened) -> opened = handle)
    | _ -> false

let isMutation packet =
    match packet with
    | Sftp.Open (_, _, flags, _) -> flags <> Sftp.SSH_FXF_READ
    | Sftp.Write _ | Sftp.Remove _ | Sftp.Mkdir _ | Sftp.Rmdir _ | Sftp.Rename _ -> true
    | _ -> false

let count wire matches = wire.Requests |> Seq.filter matches |> Seq.length

/// Exactly one file was opened, and its handle was closed exactly once.
let closedOnce label wire =
    assertEq (label + ": one file OPEN") 1 wire.Opened.Count
    assertEq (label + ": one file CLOSE") 1 (count wire (isFileClose wire))

/// Matches only the nth packet accepted by `matches`.
let nth n matches =
    let mutable seen = 0
    fun (packet: Sftp.Packet) ->
        if matches packet then
            seen <- seen + 1
            seen = n
        else false

let holder = 7L

let provide label mount = granted label (SshFs.documentProvider mount)

let grantWith rights byteQuota entryQuota mount =
    granted "issue grant" (VfsScope.issueRootGrant (provide "document provider" mount) holder "" rights byteQuota entryQuota)

let grantOn mount = grantWith VfsScope.ReadWrite Int64.MaxValue Int32.MaxValue mount

let openFile label grant path = granted label (VfsScope.openFile grant holder path)
let saveTarget label grant path = granted label (VfsScope.openSaveTarget grant holder path VfsScope.CreateOnly)

/// Run a whole save, stopping at the first refusal.
let saveAs mode grant path (edits: (VfsScope.Draft -> VfsScope.ScopeResult<unit>) list) =
    VfsScope.openSaveTarget grant holder path mode
    |> bind VfsScope.beginSave
    |> bind (fun draft ->
        edits
        |> List.fold (fun res edit -> bind (fun () -> edit draft) res) (VfsScope.Ok ())
        |> bind (fun () -> VfsScope.commitDraft draft))

let save grant path data =
    saveAs VfsScope.CreateOnly grant path [ fun draft -> VfsScope.writeDraft draft 0L data ]

// ============================================================================
// 1. Only a server-confined session provides documents
// ============================================================================
do
    let s = connect ()
    for root in [ "/work"; "/" ] do
        let plain = expectOk "plain mount" (SshFs.mount root 1000000L false s.Client)
        refused ("plain mount " + root) (SshFs.documentProvider plain)
        refused ("read-only plain mount " + root) (SshFs.documentProvider (expectOk "ro" (SshFs.attenuateReadOnly plain)))
        refused ("plain subdir " + root) (SshFs.documentProvider (expectOk "sub" (SshFs.attenuateSubdir "" plain)))
    let view = expectOk "view" (SshFs.attenuateReadOnly s.Work)
    provide "trusted view" view |> ignore
    SshFs.revoke view
    refused "revoked view" (SshFs.documentProvider view)

// ============================================================================
// 2. Capabilities, unsupported operations and path containment
// ============================================================================
let checkProvider label (mountOf: Session -> SshFs.Mount) dir createOffered =
    let s = connect ()
    let original = pattern 100 1
    putAt s (dir + "a.txt") original
    mkdirAt s (dir + "docs")
    let grant = grantOn (mountOf s)

    for path in [ "a.txt"; "new.txt" ] do
        let caps = granted "capabilities" (VfsScope.documentCapabilities grant path)
        assertTrue (path + ": no remote document") (not caps.ReadDocument && not caps.EditDocument)
        assertTrue (path + ": no remote replace") (not caps.ReplaceTarget)
    let existing = granted "file capabilities" (VfsScope.documentCapabilities grant "a.txt")
    assertTrue "open and import offered" (existing.OpenFile && existing.ImportBlob)
    let fresh = granted "new capabilities" (VfsScope.documentCapabilities grant "new.txt")
    assertEq (label + ": create offered") createOffered fresh.CreateTarget

    for rights in [ VfsScope.ReadOnly; VfsScope.ReadWrite ] do
        refusedWith "remote document" VfsScope.Unsupported (VfsScope.openDocument grant holder "a.txt" rights)
    refusedWith "remote replace" VfsScope.Unsupported
        (saveAs VfsScope.ReplaceExisting grant "a.txt" [ fun draft -> VfsScope.writeDraft draft 0L [| 1uy |] ])

    refused "write existing" (VfsScope.write grant "a.txt" [| 1uy |])
    refused "write new" (VfsScope.write grant "new.txt" [| 1uy |])
    refused "write range" (VfsScope.writeRange grant "a.txt" 0L [| 1uy |])
    refused "truncate" (VfsScope.truncate grant "a.txt" 0L)
    refused "delete" (VfsScope.delete grant "a.txt")
    refused "mkdir" (VfsScope.mkdir grant "newdir")
    refused "rename" (VfsScope.rename grant "a.txt" "b.txt")
    refused "rename replace" (VfsScope.renameReplace grant "a.txt" "b.txt")

    for path in [ ""; ".."; "../secret.txt"; "docs/../../secret.txt"; "/secret.txt"; "..\\secret.txt"; "a\000b" ] do
        let label = sprintf "path %A" path
        refusedWith (label + " open") VfsScope.InvalidPath (VfsScope.openFile grant holder path)
        refusedWith (label + " import") VfsScope.InvalidPath (VfsScope.importBlob grant holder path 1000)
        refusedWith (label + " save") VfsScope.InvalidPath (save grant path [| 1uy |])
    refused "open directory" (VfsScope.openFile grant holder "docs")
    refused "import directory" (VfsScope.importBlob grant holder "docs" 1000)
    refused "open missing" (VfsScope.openFile grant holder "missing")
    let docs = granted "narrow" (VfsScope.narrow grant 8L "docs" VfsScope.ReadWrite Int64.MaxValue Int32.MaxValue)
    refused "narrowed grant cannot see its parent's files" (VfsScope.openFile docs 8L "a.txt")

    assertEq (label + ": nothing above mutated the server") 0 (count s.Wire isMutation)
    sameBytes (label + ": file intact") original (getAt s (dir + "a.txt"))

checkProvider "session root" (fun s -> s.Root) "/" true
checkProvider "work subdir" (fun s -> s.Work) "/work/" false

// A read-only restriction at any level still reads, and never exports.
do
    let check label s dir grant =
        putAt s (dir + "a.txt") [| 1uy; 2uy |]
        let caps = granted label (VfsScope.documentCapabilities grant "new.txt")
        assertTrue (label + ": create not offered") (not caps.CreateTarget)
        refused (label + ": export") (save grant "new.txt" [| 3uy |])
        let file = openFile label grant "a.txt"
        sameBytes label [| 1uy; 2uy |] (granted label (VfsScope.readOpenFile file 0L 10))
        VfsScope.closeOpenFile file
        assertEq (label + ": no mutation") 0 (count s.Wire isMutation)

    // At the session root, where read-only is the only reason to refuse.
    let session = connectWith 1000000L true
    check "read-only session" session "/" (grantOn session.Root)
    check "read-only session, work" session "/work/" (grantOn session.Work)
    let s = connect ()
    let view = expectOk "read-only ancestor" (SshFs.attenuateReadOnly s.Root)
    check "read-only ancestor" s "/" (grantOn (quotaView 1000000L view))
    check "read-only ancestor, work" s "/work/" (grantOn (expectOk "work below it" (SshFs.attenuateSubdir "work" view)))
    let s = connect ()
    for label, mount, dir in [ "read-only grant", s.Root, "/"; "read-only grant, work", s.Work, "/work/" ] do
        let grant = grantWith VfsScope.ReadOnly Int64.MaxValue Int32.MaxValue mount
        check label s dir grant
        refusedWith (label + " denial") VfsScope.Denied (save grant "new.txt" [| 3uy |])

// No route to a subdirectory exports into it, though all of them read from it.
do
    let narrowed (s: Session) =
        granted "narrow work" (VfsScope.narrow (grantOn s.Root) holder "work" VfsScope.ReadWrite Int64.MaxValue Int32.MaxValue)
    let issued (s: Session) =
        granted "issue at work"
            (VfsScope.issueRootGrant (provide "root provider" s.Root) holder "work" VfsScope.ReadWrite Int64.MaxValue Int32.MaxValue)
    let routes : (string * (Session -> VfsScope.Grant) * string) list = [
        "root grant", (fun s -> grantOn s.Root), "work/"
        "root grant, dotted", (fun s -> grantOn s.Root), "./work/./"
        "root grant, nested", (fun s -> grantOn s.Root), "work/docs/"
        "work mount", (fun s -> grantOn s.Work), ""
        "work mount, nested", (fun s -> grantOn s.Work), "docs/"
        "quota view of work", (fun s -> grantOn (quotaView 500000L s.Work)), ""
        "narrowed grant", narrowed, ""
        "grant issued at work", issued, ""
    ]
    for label, grantFor, prefix in routes do
        let s = connect ()
        let data = pattern 5000 11
        mkdirAt s "/work/docs"
        for dir in [ "/work/"; "/work/docs/" ] do putAt s (dir + "a.txt") data
        let grant = grantFor s

        for name in [ "x"; "a.txt" ] do
            let label = label + " " + name
            let caps = granted label (VfsScope.documentCapabilities grant (prefix + name))
            assertTrue (label + ": only open and import") (caps.OpenFile && caps.ImportBlob && not caps.CreateTarget)
            refusedWith (label + ": no target") VfsScope.Unsupported
                (VfsScope.openSaveTarget grant holder (prefix + name) VfsScope.CreateOnly)
            refusedWith (label + ": no export") VfsScope.Unsupported (save grant (prefix + name) [| 1uy |])
        assertEq (label + ": no mutation") 0 (count s.Wire isMutation)
        for dir in [ "/work/"; "/work/docs/" ] do
            absent label s (dir + "x")
            sameBytes (label + ": existing file intact") data (getAt s (dir + "a.txt"))

        let file = openFile label grant (prefix + "a.txt")
        sameBytes (label + ": open") data (granted label (VfsScope.readOpenFile file 0L 10000))
        VfsScope.closeOpenFile file
        let blob = granted label (VfsScope.importBlob grant holder (prefix + "a.txt") data.Length)
        sameBytes (label + ": import") data (granted label (VfsScope.readBlob blob 0L 10000))
        VfsScope.closeBlob blob

    // The same root grant that refuses work/x creates x beside it.
    let s = connect ()
    let grant = grantOn s.Root
    refusedWith "work/x" VfsScope.Unsupported (save grant "work/x" [| 1uy |])
    granted "x" (save grant "x" [| 2uy |])
    sameBytes "x at the root" [| 2uy |] (getAt s "/x")
    absent "work/x" s "/work/x"

// Only the session root can be pinned, for as long as its authority lasts.
do
    let ends : (string * (Session -> SshFs.Mount -> VfsScope.Grant -> unit)) list = [
        "mount revoked", (fun _ mount _ -> SshFs.revoke mount)
        "session mount revoked", (fun s _ _ -> SshFs.revoke s.Root)
        "grant revoked", (fun _ _ grant -> VfsScope.revoke grant)
        "session closed", (fun s _ _ -> Sftp.closeClient s.Client)
    ]
    for label, finish in ends do
        for viewed in [ false; true ] do
            let s = connect ()
            let mount = if viewed then quotaView 500000L s.Root else s.Root
            let grant = grantOn mount
            let standing : unit -> bool = granted label (VfsScope.captureDirectory grant "")
            let requests = s.Wire.Requests.Count
            assertTrue (label + ": root stands") (standing ())
            assertTrue (label + ": root still stands") (standing ())
            finish s mount grant
            assertTrue (label + ": root no longer stands") (not (standing ()))
            assertEq (label + ": checking is local") requests s.Wire.Requests.Count
            refusedWith (label + ": no new capture") VfsScope.Revoked (VfsScope.captureDirectory grant "")

    let s = connect ()
    mkdirAt s "/work/docs"
    let root = grantOn s.Root
    let narrowed = granted "narrow work" (VfsScope.narrow root holder "work" VfsScope.ReadWrite Int64.MaxValue Int32.MaxValue)
    for label, grant, path in [ "root grant, work", root, "work"
                                "root grant, work/docs", root, "work/docs"
                                "narrowed grant", narrowed, ""
                                "work mount", grantOn s.Work, ""
                                "work mount, docs", grantOn s.Work, "docs" ] do
        refusedWith ("capture " + label) VfsScope.Unsupported (VfsScope.captureDirectory grant path)

// ============================================================================
// 3. Open files: ranges, live object identity, independent sessions
// ============================================================================
do
    let s = connect ()
    let data = pattern 70000 13
    put s "big.bin" data
    let file = openFile "open big" (grantOn s.Work) "big.bin"
    let read offset len = granted "read big" (VfsScope.readOpenFile file offset len)
    let checkRanges label =
        sameBytes (label + " whole, clamped") data (read 0L 100000)
        sameBytes (label + " across chunks") data.[30000 .. 69998] (read 30000L 39999)
        sameBytes (label + " tail") data.[69990 ..] (read 69990L 100)
        sameBytes (label + " at EOF") [||] (read 70000L 10)
        sameBytes (label + " empty") [||] (read 5L 0)
    checkRanges "full replies"
    // An SFTP server may return less than was asked for.
    s.Wire.Before <- fun packet ->
        match packet with
        | Sftp.Read (id, handle, offset, len) -> Sftp.Read (id, handle, offset, min len 1000u)
        | _ -> packet
    checkRanges "short replies"
    refusedWith "negative offset" VfsScope.InvalidRange (VfsScope.readOpenFile file -1L 1)
    refusedWith "negative length" VfsScope.InvalidRange (VfsScope.readOpenFile file 0L -1)
    assertEq "size" 70000L (granted "size" (VfsScope.openFileSize file))
    VfsScope.closeOpenFile file
    VfsScope.closeOpenFile file
    closedOnce "repeated close" s.Wire
    refusedWith "read after close" VfsScope.Closed (VfsScope.readOpenFile file 0L 1)
    refusedWith "size after close" VfsScope.Closed (VfsScope.openFileSize file)

do
    let s = connect ()
    put s "live.txt" (pattern 50 1)
    let file = openFile "open live" (grantOn s.Work) "live.txt"
    expectOk "remote rename" (Sftp.rename s.Peer "/work/live.txt" "/work/moved.txt")
    put s "live.txt" (pattern 9 2)
    // Rewritten in place under its new name, so still the opened object.
    let changed = pattern 80 3
    put s "moved.txt" changed
    assertEq "size follows the object" 80L (granted "live size" (VfsScope.openFileSize file))
    sameBytes "bytes follow the object" changed (granted "live read" (VfsScope.readOpenFile file 0L 1000))
    assertEq "never reopened" 1 (count s.Wire isOpen)
    VfsScope.closeOpenFile file
    closedOnce "renamed file" s.Wire

do
    let a, b = connect (), connect ()
    put a "same.txt" (pattern 40 1)
    put b "same.txt" (pattern 40 2)
    let grantA, grantB = grantOn a.Work, grantOn b.Work
    let fileA, fileB = openFile "open a" grantA "same.txt", openFile "open b" grantB "same.txt"
    sameBytes "session a" (pattern 40 1) (granted "read a" (VfsScope.readOpenFile fileA 0L 100))
    sameBytes "session b" (pattern 40 2) (granted "read b" (VfsScope.readOpenFile fileB 0L 100))
    SshFs.revoke a.Root
    refusedWith "session a revoked" VfsScope.Revoked (VfsScope.readOpenFile fileA 0L 100)
    sameBytes "session b unaffected" (pattern 40 2) (granted "read b again" (VfsScope.readOpenFile fileB 0L 100))
    granted "session b still exports" (save (grantOn b.Root) "new.txt" [| 1uy |])
    sameBytes "session b export" [| 1uy |] (getAt b "/new.txt")

// ============================================================================
// 4. Import: a bounded, stable local copy
// ============================================================================
do
    let s = connect ()
    let data = pattern 70000 21
    put s "in.bin" data
    let blob = granted "import at exact limit" (VfsScope.importBlob (grantOn s.Work) holder "in.bin" data.Length)
    closedOnce "import" s.Wire
    put s "in.bin" [| 0uy |]
    expectOk "remote remove" (Sftp.remove s.Peer "/work/in.bin")
    let requests = s.Wire.Requests.Count
    assertEq "blob size" 70000L (granted "blob size" (VfsScope.blobSize blob))
    sameBytes "blob bytes" data (granted "blob read" (VfsScope.readBlob blob 0L 100000))
    sameBytes "blob range" data.[32760 .. 32779] (granted "blob range" (VfsScope.readBlob blob 32760L 20))
    sameBytes "blob EOF" [||] (granted "blob EOF" (VfsScope.readBlob blob 70000L 1))
    refusedWith "blob negative offset" VfsScope.InvalidRange (VfsScope.readBlob blob -1L 1)
    VfsScope.closeBlob blob
    VfsScope.closeBlob blob
    refusedWith "closed blob" VfsScope.Closed (VfsScope.readBlob blob 0L 1)
    assertEq "blob use is local" requests s.Wire.Requests.Count

// An imported copy is local and stable, but its authority ends with the session.
let closeSession (s: Session) = Sftp.closeClient s.Client
let loseConnection (s: Session) =
    s.Wire.Lose <- fun _ -> true
    match Sftp.stat s.Client "/" with
    | Ok _ -> failwith "FAIL [connection lost]: reply arrived"
    | Error _ -> ()

for label, drop in [ "client closed", closeSession; "connection lost", loseConnection ] do
    let s = connect ()
    let data = pattern 70000 23
    put s "in.bin" data
    let grant = grantOn s.Work
    let blob = granted label (VfsScope.importBlob grant holder "in.bin" data.Length)
    let file = openFile label grant "in.bin"
    put s "in.bin" [| 0uy |]
    let before = s.Wire.Requests.Count
    assertEq (label + ": blob size") 70000L (granted label (VfsScope.blobSize blob))
    sameBytes (label + ": blob bytes") data (granted label (VfsScope.readBlob blob 0L 100000))
    assertEq (label + ": blob use is local") before s.Wire.Requests.Count
    drop s
    assertTrue (label + ": session dead") (s.Client.Closed && not (SshFs.isLive s.Work))
    let after = s.Wire.Requests.Count
    refusedWith (label + ": stale blob size") VfsScope.Revoked (VfsScope.blobSize blob)
    refusedWith (label + ": stale blob read") VfsScope.Revoked (VfsScope.readBlob blob 0L 100000)
    VfsScope.closeBlob blob
    refusedWith (label + ": closed stale blob") VfsScope.Revoked (VfsScope.readBlob blob 0L 1)
    assertEq (label + ": refusals are local") after s.Wire.Requests.Count
    refusedWith (label + ": live file dies") VfsScope.Revoked (VfsScope.readOpenFile file 0L 1)
    refusedWith (label + ": no new import") VfsScope.Revoked (VfsScope.importBlob grant holder "in.bin" data.Length)

do
    let s = connect ()
    put s "in.bin" (pattern 70000 21)
    refused "import over limit" (VfsScope.importBlob (grantOn s.Work) holder "in.bin" 69999)
    // Refusing on size before opening is equally valid.
    assertEq "over limit: handles closed" s.Wire.Opened.Count (count s.Wire (isFileClose s.Wire))

// Interrupted reads fail as a whole and still release the server handle.
do
    let attempt label arrange operation =
        let s = connect ()
        put s "in.bin" (pattern 70000 5)
        let grant = grantOn s.Work
        arrange s grant
        operation label grant
        closedOnce label s.Wire
        s

    let import label grant = refused label (VfsScope.importBlob grant holder "in.bin" 100000)
    let openOnly label grant = refused label (VfsScope.openFile grant holder "in.bin")
    let after (trigger: Sftp.Packet -> bool) action s = s.Wire.After <- fun packet -> if trigger packet then action ()

    for name, operation in [ "open", openOnly; "import", import ] do
        attempt (name + ": grant revoked during OPEN")
            (fun s grant -> after isOpen (fun () -> VfsScope.revoke grant) s) operation |> ignore
        attempt (name + ": mount revoked during OPEN")
            (fun s _ -> after isOpen (fun () -> SshFs.revoke s.Work) s) operation |> ignore

    attempt "import: grant revoked between chunks"
        (fun s grant -> after (nth 1 isRead) (fun () -> VfsScope.revoke grant) s) import |> ignore
    let s =
        attempt "import: mount revoked between chunks"
            (fun s _ -> after (nth 1 isRead) (fun () -> SshFs.revoke s.Root) s) import
    assertEq "no READ on a revoked mount" 1 (count s.Wire isRead)

    let failSecondRead s _ =
        let second = nth 2 isRead
        s.Wire.Before <- fun packet ->
            match packet with
            // The server rejects an unknown handle with an ordinary failure status.
            | Sftp.Read (id, _, offset, len) when second packet -> Sftp.Read (id, [| 0xFFuy |], offset, len)
            | _ -> packet
    let s = attempt "import: server error between chunks" failSecondRead import
    assertTrue "a failed read keeps the session" (SshFs.isLive s.Work)

// ============================================================================
// 5. Revocation reaches everything already issued, and is permanent
// ============================================================================
do
    let check label revoke reissue =
        let s = connect ()
        putAt s "/a.txt" (pattern 30 1)
        let mount = quotaView 500000L s.Root
        let provider = provide label mount
        let issue p = VfsScope.issueRootGrant p holder "" VfsScope.ReadWrite Int64.MaxValue Int32.MaxValue
        let parent = granted label (issue provider)
        let child = granted label (VfsScope.narrow parent holder "" VfsScope.ReadWrite Int64.MaxValue Int32.MaxValue)
        let file = openFile label child "a.txt"
        let unused = saveTarget label child "unused.txt"
        let draft = granted label (VfsScope.beginSave (saveTarget label child "draft.txt"))
        granted label (VfsScope.writeDraft draft 0L [| 1uy |])

        let assertDead stage =
            let label = label + " " + stage
            assertTrue (label + ": child dead") (not (VfsScope.isLive child))
            refusedWith (label + ": read") VfsScope.Revoked (VfsScope.readOpenFile file 0L 10)
            refusedWith (label + ": size") VfsScope.Revoked (VfsScope.openFileSize file)
            refusedWith (label + ": open") VfsScope.Revoked (VfsScope.openFile child holder "a.txt")
            refusedWith (label + ": import") VfsScope.Revoked (VfsScope.importBlob child holder "a.txt" 100)
        revoke mount parent
        assertDead "after revoke"
        refusedWith (label + ": begin save") VfsScope.Revoked (VfsScope.beginSave unused)
        refusedWith (label + ": commit") VfsScope.Revoked (VfsScope.commitDraft draft)
        assertEq (label + ": nothing created") 0 (count s.Wire isCreate)
        VfsScope.closeOpenFile file
        VfsScope.closeOpenFile file
        closedOnce label s.Wire

        let fresh = granted (label + ": fresh grant") (issue (reissue s provider))
        let freshFile = openFile label fresh "a.txt"
        sameBytes (label + ": fresh read") (pattern 30 1) (granted label (VfsScope.readOpenFile freshFile 0L 100))
        assertTrue (label + ": parent stays dead") (not (VfsScope.isLive parent))
        refused (label + ": closed file stays dead") (VfsScope.readOpenFile file 0L 10)
        refusedWith (label + ": old child stays dead") VfsScope.Revoked (VfsScope.openFile child holder "a.txt")

    check "grant" (fun _ parent -> VfsScope.revoke parent) (fun _ provider -> provider)
    check "mount" (fun mount _ -> SshFs.revoke mount) (fun s provider ->
        refusedWith "provider of a revoked mount" VfsScope.Revoked
            (VfsScope.issueRootGrant provider holder "" VfsScope.ReadOnly 0L 0)
        provide "new view" (quotaView 500000L s.Root))

// The same holds for a file opened below a subdirectory mount.
do
    let s = connect ()
    put s "a.txt" (pattern 30 1)
    let provider = provide "work provider" s.Work
    let grant = grantOn s.Work
    let file = openFile "work file" grant "a.txt"
    SshFs.revoke s.Work
    refusedWith "work revoked: read" VfsScope.Revoked (VfsScope.readOpenFile file 0L 10)
    refusedWith "work revoked: open" VfsScope.Revoked (VfsScope.openFile grant holder "a.txt")
    refusedWith "work revoked: import" VfsScope.Revoked (VfsScope.importBlob grant holder "a.txt" 100)
    refusedWith "work revoked: provider" VfsScope.Revoked
        (VfsScope.issueRootGrant provider holder "" VfsScope.ReadOnly 0L 0)
    VfsScope.closeOpenFile file
    closedOnce "work revoked" s.Wire
    let fresh = grantOn (expectOk "new work view" (SshFs.attenuateSubdir "work" s.Root))
    let freshFile = openFile "new work view" fresh "a.txt"
    sameBytes "new work view" (pattern 30 1) (granted "new work view" (VfsScope.readOpenFile freshFile 0L 100))
    refusedWith "old work grant stays dead" VfsScope.Revoked (VfsScope.openFile grant holder "a.txt")

// ============================================================================
// 6. Export creates a new file, once, with exactly the drafted bytes
// ============================================================================
do
    let s = connect ()
    let grant = grantOn s.Root
    let target = saveTarget "sparse target" grant "sparse.bin"
    let draft = granted "sparse draft" (VfsScope.beginSave target)
    let late, early = pattern 35000 7, pattern 100 9
    granted "late range" (VfsScope.writeDraft draft 40000L late)
    granted "early range" (VfsScope.writeDraft draft 5000L early)
    granted "trailing zeros" (VfsScope.truncateDraft draft 80000L)
    assertEq "private until commit" 0 (count s.Wire isMutation)
    granted "sparse commit" (VfsScope.commitDraft draft)

    let expected = Array.zeroCreate<byte> 80000
    Array.blit early 0 expected 5000 early.Length
    Array.blit late 0 expected 40000 late.Length
    sameBytes "sparse contents" expected (getAt s "/sparse.bin")
    closedOnce "sparse export" s.Wire

    refused "commit again" (VfsScope.commitDraft draft)
    refused "save again" (VfsScope.beginSave target)
    let exclusive = Sftp.SSH_FXF_WRITE ||| Sftp.SSH_FXF_CREAT ||| Sftp.SSH_FXF_EXCL
    let mutations = s.Wire.Requests |> Seq.filter isMutation |> Seq.filter (isWrite >> not) |> Seq.toList
    match mutations with
    | [ Sftp.Open (_, path, flags, _) ] ->
        assertEq "created in place" "/sparse.bin" path
        assertEq "exclusive create flags" exclusive flags
    | _ -> failwithf "FAIL [sparse export]: %d mutations besides WRITE" mutations.Length

    granted "shrink then extend"
        (saveAs VfsScope.CreateOnly grant "cut.bin" [
            fun draft -> VfsScope.writeDraft draft 0L (pattern 100 4)
            fun draft -> VfsScope.truncateDraft draft 50L
            fun draft -> VfsScope.truncateDraft draft 60L
        ])
    sameBytes "cut bytes do not return" (Array.append (pattern 50 4) (Array.zeroCreate 10)) (getAt s "/cut.bin")
    granted "empty export" (saveAs VfsScope.CreateOnly grant "empty.bin" [])
    sameBytes "empty contents" [||] (getAt s "/empty.bin")

// An existing file wins, whether it was there first or appears just before OPEN.
for racing in [ false; true ] do
    let label = if racing then "racing file" else "existing file"
    let s = connect ()
    let theirs, ours = pattern 64 1, pattern 64 2
    if racing then
        s.Wire.Before <- fun packet ->
            if isCreate packet then putAt s "/taken.bin" theirs
            packet
    else putAt s "/taken.bin" theirs
    let grant = grantOn s.Root
    // SFTP v3 cannot say "already exists", but a plain refusal is not uncertain.
    assertTrue (label + ": definite refusal") (refusal label (save grant "taken.bin" ours) <> VfsScope.Uncertain)
    sameBytes label theirs (getAt s "/taken.bin")
    assertEq (label + ": nothing written") 0 (count s.Wire isWrite)
    assertTrue (label + ": at most one attempt") (count s.Wire isCreate <= 1)
    s.Wire.Before <- fun packet -> packet
    granted (label + ": session still exports") (save grant "free.bin" ours)
    sameBytes (label + ": other name") ours (getAt s "/free.bin")

// ============================================================================
// 7. Quotas at every level are checked before anything is created
// ============================================================================
do
    // In use below "/": 30 bytes in used.bin, 30 in work/nested.bin and the 10 of
    // the seeded secret.txt. With the seeded work directory that is four entries.
    let usedBytes, usedEntries = 70L, 4
    let prepareWith maxBytes =
        let s = connectWith maxBytes false
        assertEq "seeded secret" 10 (getAt s "/secret.txt").Length
        putAt s "/used.bin" (pattern 30 1)
        put s "nested.bin" (pattern 30 1)
        s
    let child parent bytes entries =
        granted "narrow" (VfsScope.narrow parent holder "" VfsScope.ReadWrite bytes entries)
    let unlimited, anyEntries = Int64.MaxValue, Int32.MaxValue

    // Room for exactly 40 more bytes, set by one level or inherited from above.
    let limit = usedBytes + 40L
    let byteLimits : (string * int64 * (Session -> VfsScope.Grant)) list = [
        "session bytes", limit, (fun s -> grantOn s.Root)
        "session bytes, below a view", limit, (fun s -> grantOn (quotaView limit s.Root))
        "mount bytes", 1000000L, (fun s -> grantOn (quotaView limit s.Root))
        "parent mount bytes", 1000000L, (fun s -> grantOn (quotaView limit (quotaView limit s.Root)))
        "grant bytes", 1000000L, (fun s -> grantWith VfsScope.ReadWrite limit anyEntries s.Root)
        "parent grant bytes", 1000000L, (fun s -> child (grantWith VfsScope.ReadWrite limit anyEntries s.Root) limit anyEntries)
        "child grant bytes", 1000000L, (fun s -> child (grantOn s.Root) limit anyEntries)
    ]
    for label, sessionBytes, grantFor in byteLimits do
        let s = prepareWith sessionBytes
        let grant = grantFor s
        refusedWith label VfsScope.QuotaExceeded (save grant "over.bin" (pattern 41 2))
        assertEq (label + ": nothing created") 0 (count s.Wire isCreate)
        granted (label + ": exact fit") (save grant "fits.bin" (pattern 40 2))
        sameBytes label (pattern 40 2) (getAt s "/fits.bin")
        refusedWith (label + ": now full") VfsScope.QuotaExceeded (save grant "more.bin" [| 1uy |])
        assertEq (label + ": one created") 1 (count s.Wire isCreate)

    let entryLimits : (string * (Session -> int -> VfsScope.Grant)) list = [
        "grant entries", (fun s n -> grantWith VfsScope.ReadWrite unlimited n s.Root)
        "parent grant entries", (fun s n -> child (grantWith VfsScope.ReadWrite unlimited n s.Root) unlimited n)
        "child grant entries", (fun s n -> child (grantOn s.Root) unlimited n)
    ]
    for label, grantFor in entryLimits do
        let s = prepareWith 1000000L
        refusedWith label VfsScope.EntryLimitExceeded (save (grantFor s usedEntries) "one.bin" [| 1uy |])
        assertEq (label + ": nothing created") 0 (count s.Wire isCreate)
        let grant = grantFor s (usedEntries + 1)
        granted (label + ": exact fit") (save grant "one.bin" [| 1uy |])
        refusedWith (label + ": now full") VfsScope.EntryLimitExceeded (save grant "two.bin" [| 1uy |])
        assertEq (label + ": one created") 1 (count s.Wire isCreate)

// ============================================================================
// 8. Interrupted exports are uncertain, terminal and never retried
// ============================================================================
let interrupted label arrange =
    let s = connect ()
    let grant = grantOn s.Root
    let target = saveTarget label grant "out.bin"
    let draft = granted label (VfsScope.beginSave target)
    granted label (VfsScope.writeDraft draft 0L (pattern 100000 3))
    arrange s grant
    refusedWith label VfsScope.Uncertain (VfsScope.commitDraft draft)

    let requests = s.Wire.Requests.Count
    refused (label + ": commit again") (VfsScope.commitDraft draft)
    refused (label + ": save again") (VfsScope.beginSave target)
    VfsScope.abortDraft draft
    VfsScope.closeSaveTarget target
    assertEq (label + ": no retry or late cleanup") requests s.Wire.Requests.Count
    assertEq (label + ": one create") 1 (count s.Wire isCreate)
    // The server did act, which is why the outcome cannot be a plain failure.
    expectOk (label + ": file exists") (Sftp.stat s.Peer "/out.bin") |> ignore
    s, grant

for name, revoke in [ "grant", (fun _ grant -> VfsScope.revoke grant)
                      "mount", (fun s _ -> SshFs.revoke s.Root) ] do
    let label = name + " revoked between chunks"
    let s, _ =
        interrupted label (fun s grant ->
            let first = nth 1 isWrite
            s.Wire.After <- fun packet -> if first packet then revoke s grant)
    assertEq (label + ": no further WRITE") 1 (count s.Wire isWrite)
    closedOnce label s.Wire

for name, lost, writes in [ "OPEN", (fun _ packet -> isCreate packet), Some 0
                            "WRITE", (fun _ packet -> isWrite packet), Some 1
                            "CLOSE", isFileClose, None ] do
    let label = "lost " + name + " reply"
    let s, grant = interrupted label (fun s _ -> s.Wire.Lose <- lost s.Wire)
    assertTrue (label + ": session dead") (s.Client.Closed && not (SshFs.isLive s.Root) && not (VfsScope.isLive grant))
    refusedWith (label + ": grant dead") VfsScope.Revoked (VfsScope.openFile grant holder "out.bin")
    match writes with
    | Some expected -> assertEq (label + ": WRITE count") expected (count s.Wire isWrite)
    | None ->
        closedOnce label s.Wire
        sameBytes (label + ": server has it all") (pattern 100000 3) (getAt s "/out.bin")
    assertTrue (label + ": at most one CLOSE") (count s.Wire (isFileClose s.Wire) <= 1)

printfn "PASS: SSHFS documents (%d assertions)" passed
