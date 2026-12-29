// Powerbox file access over a real SFTP session, from app request to remote bytes.
// Run: dotnet fsi --define:HOST_TEST --exec scripts/test_sshfs_powerbox.fsx
#load "../lib/storage/VfsScope.fs"
#load "../lib/protocols/Powerbox.fs"
#load "../services/storage/PowerboxService.fs"
#load "../user/ssh_term/Sftp.fs"
#load "../user/ssh_term/SshFs.fs"

// VfsScope stays unopened: bare Ok/Error are Result, VfsScope.Ok/Err are ScopeResult.
let check label cond = if not cond then failwithf "FAIL [%s]" label

let remote label result =
    match result with
    | Ok value -> value
    | Error e -> failwithf "FAIL [%s]: %s" label e

let scoped label result =
    match result with
    | VfsScope.Ok value -> value
    | VfsScope.Err e -> failwithf "FAIL [%s]: %A" label e

let isErr result =
    match result with
    | VfsScope.Err _ -> true
    | VfsScope.Ok _ -> false

/// The application: sees only its client and the objects delivered to it.
module App =
    let readLive file =
        let size = scoped "live size" (VfsScope.openFileSize file)
        scoped "live read" (VfsScope.readOpenFile file 0L (int size)) |> Sftp.utf8Decode

    let blobBytes blob =
        let size = scoped "blob size" (VfsScope.blobSize blob)
        scoped "blob read" (VfsScope.readBlob blob 0L (int size))

    /// Fill the target, and return how the commit went.
    let export blob target =
        let draft = scoped "begin save" (VfsScope.beginSave target)
        scoped "write draft" (VfsScope.writeDraft draft 0L (blobBytes blob))
        VfsScope.commitDraft draft

// The trusted owner connects to two servers. The desktop gets only /work of the
// first, and the root of the second: SFTP can only export directly below a root.
let connect () =
    let session = remote "sftp init" (Sftp.init (SshFs.createLoopbackStream ()))
    session, remote "mount server" (SshFs.mountServerRooted 65536L false session)

let session, server = connect ()
let work = remote "attenuate" (SshFs.attenuateSubdir "work" server)
let exportSession, exports = connect ()

let ownerWrite path (text: string) = remote "owner write" (SshFs.writeFile work path (Sftp.utf8Encode text))
let ownerRead mount path = remote "owner read" (SshFs.readFile mount path) |> Sftp.utf8Decode

ownerWrite "notes.txt" "first draft"

let grantOn mount =
    let provider = scoped "document provider" (SshFs.documentProvider mount)
    scoped "root grant" (VfsScope.issueRootGrant provider 1L "" VfsScope.ReadWrite 65536L 16)

let labels = [| "Remote work"; "Remote exports" |]
let fromWork, toExports = 0, 1 // chooser indexes
let desktop = PowerboxService.create [| labels.[fromWork], grantOn work; labels.[toExports], grantOn exports |]
let client = PowerboxService.connect desktop "notes-app"

/// One round trip: the app asks and waits, the user decides, the app collects.
let ask kind decide =
    let ticket = scoped "request" (Powerbox.request client kind)
    match Powerbox.poll ticket with
    | Powerbox.Pending -> ()
    | other -> failwithf "FAIL [%A before a decision]: %A" kind other
    match PowerboxService.next desktop with
    | None -> failwithf "FAIL [%A]: no prompt" kind
    | Some prompt ->
        check "prompt requester" (PowerboxService.requester prompt = "notes-app")
        check "prompt kind" (PowerboxService.kind prompt = kind)
        check "prompt sources" (PowerboxService.sources prompt = labels)
        decide prompt
    Powerbox.poll ticket

let choose source path prompt = scoped "choose" (PowerboxService.choose prompt source path false)

let chooseListed prompt =
    let entries = scoped "chooser list" (PowerboxService.list prompt fromWork "")
    check "chooser lists only work" (entries |> Array.map (fun e -> e.Name) = [| "notes.txt" |])
    let caps = scoped "capabilities" (PowerboxService.capabilities prompt fromWork "notes.txt")
    check "open and import offered" (caps.OpenFile && caps.ImportBlob)
    check "no document or replace support" (not (caps.ReadDocument || caps.EditDocument || caps.ReplaceTarget))
    choose fromWork "notes.txt" prompt

let file =
    match ask Powerbox.OpenFile chooseListed with
    | Powerbox.Granted (Powerbox.SelectedFile file) -> file
    | other -> failwithf "FAIL [open file]: %A" other

let blob =
    match ask Powerbox.Import chooseListed with
    | Powerbox.Granted (Powerbox.Imported blob) -> blob
    | other -> failwithf "FAIL [import]: %A" other

// A same-size remote edit reaches the live file but not the imported copy.
check "live file before edit" (App.readLive file = "first draft")
ownerWrite "notes.txt" "final draft"
check "live file follows edit" (App.readLive file = "final draft")
check "import is immutable" (Sftp.utf8Decode (App.blobBytes blob) = "first draft")

// Plain SFTP cannot back documents, replacement, or delegated folders, not even at
// a session root. Every loopback server is seeded with secret.txt there.
for source, existing in [ fromWork, "notes.txt"; toExports, "secret.txt" ] do
    for kind, path in [ Powerbox.OpenDocument, existing; Powerbox.EditDocument, existing; Powerbox.OpenFolder, "" ] do
        match ask kind (fun prompt -> PowerboxService.choose prompt source path false |> ignore) with
        | Powerbox.Failed _ -> ()
        | other -> failwithf "FAIL [%A must be refused]: %A" kind other

    let declineReplacement prompt =
        check "replacement refused" (isErr (PowerboxService.previewReplacement prompt source existing))
        PowerboxService.dismiss prompt

    match ask Powerbox.SaveAs declineReplacement with
    | Powerbox.Granted _ -> failwith "FAIL [replacement]: target granted"
    | _ -> ()

// The narrowed source offers no export, and choosing it anyway creates nothing.
let insistOnWork prompt =
    let caps = scoped "work capabilities" (PowerboxService.capabilities prompt fromWork "exported.txt")
    check "no export below work" (not caps.CreateTarget)
    PowerboxService.choose prompt fromWork "exported.txt" false |> ignore

match ask Powerbox.SaveAs insistOnWork with
| Powerbox.Failed VfsScope.Unsupported -> ()
| other -> failwithf "FAIL [export below work]: %A" other
let workNames = remote "owner list" (SshFs.listDir work "") |> Array.map (fun e -> e.Name)
check "work unchanged" (workNames = [| "notes.txt" |])

// The user names the destination; the app only fills the target it receives.
let saveTo path =
    let confirm prompt =
        let caps = scoped "export capabilities" (PowerboxService.capabilities prompt toExports path)
        check "create-only export offered" (caps.CreateTarget && not caps.ReplaceTarget)
        choose toExports path prompt
    match ask Powerbox.SaveAs confirm with
    | Powerbox.Granted (Powerbox.SelectedTarget target) -> App.export blob target
    | other -> failwithf "FAIL [save as]: %A" other

scoped "export" (saveTo "exported.txt")
check "export reached the server" (ownerRead exports "exported.txt" = "first draft")
check "export left the source alone" (ownerRead work "notes.txt" = "final draft")

// A name that turns out to be taken is refused at commit, and never overwritten.
check "existing file refused" (isErr (saveTo "secret.txt"))
check "existing file intact" (ownerRead exports "secret.txt" = "TOP-SECRET")

// Disconnecting the app ends its access, not the owner's.
Powerbox.close client
check "disconnect revokes file" (isErr (VfsScope.readOpenFile file 0L 1))
check "disconnect revokes import" (isErr (VfsScope.readBlob blob 0L 1))
ownerWrite "notes.txt" "owner still writes"
check "owner unaffected" (ownerRead work "notes.txt" = "owner still writes")
check "export owner unaffected" (ownerRead exports "exported.txt" = "first draft")

PowerboxService.shutdown desktop
Sftp.closeClient session
Sftp.closeClient exportSession
printfn "SSHFS powerbox: PASS"
