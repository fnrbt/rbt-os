// Scoped VM grants: LinuxExchange.route, as HvManager calls it, handing real Powerbox and
// Paste clients to real portal sessions over RCT1 frames. In one process: no VM, socket or shim.
// Run: dotnet fsi --define:HOST_TEST --exec scripts/test_vm_grants.fsx
#load "../lib/storage/VfsScope.fs"
#load "../lib/protocols/Powerbox.fs"
#load "../services/storage/PowerboxService.fs"
#load "../lib/protocols/Paste.fs"
#load "../services/storage/PasteService.fs"
#load "../user/linux/LinuxCompartments.fs"
#load "../lib/wayland/wire.fs"
#load "../services/virtualization/hv_vsock.fs"
#load "../user/linux/LinuxPaste.fs"
#load "../user/linux/LinuxPortal.fs"
#load "../lib/protocols/LinuxExchange.fs"

open System
open System.Text

let check label cond = if not cond then failwithf "FAIL [%s]" label
let same (a: obj) (b: obj) = Object.ReferenceEquals (a, b)

let scoped label result =
    match result with
    | VfsScope.Ok value -> value
    | VfsScope.Err e -> failwithf "FAIL [%s]: %A" label e

let some label value =
    match value with
    | Some v -> v
    | None -> failwithf "FAIL [%s]: nothing there" label

// ---------- Trusted host ----------

// Every VM, source, path and focus target has the same name, so none can tell VMs apart.
let label = "Linux"
let path = "doc"

type Host =
    { Grant: VfsScope.Grant
      Desktop: PowerboxService.Desktop
      Files: Powerbox.Client
      Binding: PasteService.Binding
      Paste: Paste.Client }

let newHost seat (text: string) =
    let provider = VfsScope.createMemProvider ()
    let grant = scoped "root grant" (VfsScope.issueRootGrant provider 1L "" VfsScope.ReadWrite 4096L 8)
    scoped "seed" (VfsScope.write grant path (Encoding.ASCII.GetBytes text))
    let desktop = PowerboxService.create [| label, grant |]
    let binding = PasteService.connect seat label
    { Grant = grant; Desktop = desktop; Files = PowerboxService.connect desktop label
      Binding = binding; Paste = PasteService.client binding }

let newSeat () = PasteService.create (fun () -> 1000L)
let focus host = PasteService.focus host.Binding label

let portalProfile: LinuxExchange.Profile =
    { OptedIn = true; Target = "editor"; Machine = "editor"; Component = true
      Appliance = false; Presentation = ""; Session = true; X11 = false
      GpuMode = 800 ||| (600 <<< 16); Transport = true; Managed = false
      MaxBoots = 1; Repeats = 1; Agent = false }
let agentProfile = { portalProfile with X11 = true; Agent = true }
let windowProfile = { portalProfile with GpuMode = 0 }

/// Stands for the graphics port, which the policy only passes on.
let graphics = obj ()

let supervisor (client: Paste.Client) : LinuxExchange.Agent<Paste.Client> =
    { ExplicitPaste = true; Server = Some client }

/// Every scoped mode, with the paste endpoints it needs from a host.
let modes host =
    [ "gpu", portalProfile, Some host.Paste, None
      "gpu agent", agentProfile, None, Some (supervisor host.Paste)
      "window", windowProfile, Some host.Paste, None ]

/// Give an accepted route's vsock endpoints to a portal, as the vsock worker does.
let launch profile (files: Powerbox.Client option) (paste: Paste.Client option) agent =
    LinuxExchange.route profile (Some graphics) files paste agent
    |> Option.map (fun route ->
        let clipboard =
            route.PastePort
            |> Option.map (fun client -> (fun () -> LinuxPaste.openStream client), (fun () -> Paste.close client))
        LinuxPortal.createSession (Some route.Documents) clipboard, route.Agent)

let launchPortal host =
    launch portalProfile (Some host.Files) (Some host.Paste) None |> some "portal launch" |> fst

// ---------- Guest ----------

let OPEN = HvVsock.RCT1_PORTAL_FILE_OPEN
let GET = HvVsock.RCT1_PORTAL_CLIPBOARD_GET
let SET = HvVsock.RCT1_PORTAL_CLIPBOARD_SET
let POLL = """{"op":"poll"}"""
let READ = """{"op":"read","offset":"0","count":"64"}"""
let filePending = true, """{"state":"pending"}"""
let pastePending = true, """{"pending":"1"}"""
let refusal code = false, sprintf "{\"error\":\"%s\"}" code
let denied = refusal "clipboard_denied"
let unsupported = refusal "unsupported"
let hex (text: string) = (Convert.ToHexString (Encoding.ASCII.GetBytes text)).ToLowerInvariant ()
let contents text = true, sprintf "{\"data\":\"%s\"}" (hex text)
let mimeAndHex text = sprintf "\"mime\":\"text/plain;charset=utf-8\",\"hex\":\"%s\"" (hex text)
let pasted text = true, "{" + mimeAndHex text + "}"

/// Send one request on a stream slot and return its only reply.
let ask session slot kind (json: string) =
    let decoder = HvVsock.createRct1Decoder 65536
    let replies = ResizeArray<HvVsock.Rct1Frame> ()
    let receive (bytes: byte[]) =
        match HvVsock.rct1Feed decoder bytes 0 bytes.Length with
        | Ok frames -> replies.AddRange frames
        | Error e -> failwithf "FAIL [reply framing]: %s" e
    let request = (HvVsock.rct1EncodeText kind json).Value
    let live = LinuxPortal.feedSlot session slot request 0 request.Length receive
    check "one reply per request" (live && replies.Count = 1)
    replies.[0].MsgType = HvVsock.RCT1_RESP_OK, Encoding.ASCII.GetString replies.[0].Payload

let expect name session slot kind json reply =
    let actual = ask session slot kind json
    if actual <> reply then failwithf "FAIL [%s]: %A" name actual

let copy session slot text =
    ask session slot SET ("{" + mimeAndHex text + ",\"sensitive\":\"0\"}")

let chooseFile host =
    let prompt = PowerboxService.next host.Desktop |> some "document prompt"
    scoped "choose" (PowerboxService.choose prompt 0 path false)

let approvePaste seat =
    let prompt = PasteService.next seat |> some "paste prompt"
    check "paste approved" (PasteService.choose prompt (PasteService.rows prompt false).[0])

// ---------- Tests ----------

let testProfiles () =
    let host = newHost (newSeat ()) "document"
    let excluded: (string * (LinuxExchange.Profile -> LinuxExchange.Profile)) list =
        [ "not opted in", (fun p -> { p with OptedIn = false })
          "other machine", (fun p -> { p with Machine = "viewer" })
          "other target", (fun p -> { p with Target = "viewer" })
          "target prefix", (fun p -> { p with Machine = p.Target + "-2" })
          "unnamed", (fun p -> { p with Target = ""; Machine = "" })
          "system or ephemeral", (fun p -> { p with Component = false })
          "appliance", (fun p -> { p with Appliance = true })
          "presentation", (fun p -> { p with Presentation = "app" })
          "managed", (fun p -> { p with Managed = true })
          "no session", (fun p -> { p with Session = false })
          "malformed display", (fun p -> { p with GpuMode = -1 })
          "X11 and agent unpaired", (fun p -> { p with X11 = not p.X11 })
          "agent and X11 unpaired", (fun p -> { p with Agent = not p.Agent })
          "no transport", (fun p -> { p with Transport = false })
          "no boot limit", (fun p -> { p with MaxBoots = 0 })
          "second boot", (fun p -> { p with MaxBoots = 2 })
          "repeated", (fun p -> { p with Repeats = 2 }) ]
    for mode, profile, paste, agent in modes host do
        for name, change in excluded do
            check (mode + ": " + name) (launch (change profile) (Some host.Files) paste agent).IsNone
        let missing: obj option = None
        check (mode + ": no graphics port") (LinuxExchange.route profile missing (Some host.Files) paste agent).IsNone
        // The same endpoints are accepted without the change, so each change alone was refused.
        check (mode + ": eligible") (LinuxExchange.route profile (Some graphics) (Some host.Files) paste agent).IsSome

/// Try every combination of endpoints. Only the listed ones may launch, and the same
/// clients must still be unused after all the refusals.
let testEndpoints () =
    let seat = newSeat ()
    let host = newHost seat "document"
    let agents =
        [ "none", None
          "unbound", Some { supervisor host.Paste with Server = None }
          "implicit", Some { supervisor host.Paste with ExplicitPaste = false }
          "bound", Some (supervisor host.Paste) ]
    let gpu = portalProfile.GpuMode
    let accepted =
        [ for gpuMode in [ -1; 0; gpu ] do
            for port in [ None; Some graphics ] do
                for runsAgent in [ false; true ] do
                    for x11 in [ false; true ] do
                        for files in [ None; Some host.Files ] do
                            for paste in [ None; Some host.Paste ] do
                                for name, agent in agents do
                                    let profile = { portalProfile with GpuMode = gpuMode; Agent = runsAgent; X11 = x11 }
                                    match LinuxExchange.route profile port files paste agent with
                                    | None -> ()
                                    | Some route ->
                                        check "supplied documents" (same route.Documents host.Files)
                                        for client in Option.toList route.PastePort @ Option.toList route.Agent do
                                            check "supplied paste endpoint" (same client host.Paste)
                                        check "one paste route" (route.PastePort.IsSome <> route.Agent.IsSome)
                                        check "paste route follows the agent" (route.Agent.IsSome = runsAgent)
                                        // The mode alone picks the port's one consumer and the guest's listeners.
                                        let shown, usesGpu, expected =
                                            match route.Display with
                                            | LinuxExchange.Display.Gpu p -> p, true, [| 5001u |]
                                            | LinuxExchange.Display.Window p -> p, false, [| 5000u; 5001u |]
                                        check "supplied graphics" (same shown graphics)
                                        check "display follows the mode" (usesGpu = (gpuMode > 0))
                                        let ports =
                                            LinuxExchange.listenPorts HvVsock.VSOCK_PORT_WAYLAND HvVsock.VSOCK_PORT_PORTAL
                                                route.Display
                                        check "exact listeners" (ports = expected)
                                        yield gpuMode, port.IsSome, runsAgent, x11, files.IsSome, paste.IsSome, name ]
    check "accepted combinations"
        (accepted = [ 0, true, false, false, true, true, "none"
                      gpu, true, false, false, true, true, "none"
                      gpu, true, true, true, true, false, "bound" ])
    check "routing asked for nothing"
        ((PowerboxService.next host.Desktop).IsNone && (PasteService.next seat).IsNone)

    // The agent's VM gets documents, but clipboard text only through its supervisor.
    let portal, server = launch agentProfile (Some host.Files) None (Some (supervisor host.Paste)) |> some "agent launch"
    focus host
    expect "portal clipboard with an agent" portal 0 GET "{}" unsupported
    check "no prompt from the portal" (PasteService.next seat).IsNone
    check "supervisor may ask" (Paste.request (some "supervisor" server)).IsSome
    expect "agent VM document" portal 1 OPEN "{}" filePending
    chooseFile host
    expect "agent VM document" portal 1 OPEN POLL (true, """{"state":"document"}""")
    expect "agent VM document" portal 1 OPEN READ (contents "document")

let testIsolation () =
    let seat = newSeat ()
    let a = newHost seat "document A"
    let b = newHost seat "document B"
    let vmA, vmB = launchPortal a, launchPortal b

    // Each document request reaches only its own desktop, and each choice only its own VM.
    expect "A asks" vmA 0 OPEN "{}" filePending
    check "B's desktop sees nothing" (PowerboxService.next b.Desktop).IsNone
    expect "B asks" vmB 0 OPEN "{}" filePending
    chooseFile a
    expect "A chosen" vmA 0 OPEN POLL (true, """{"state":"document"}""")
    expect "B still waiting" vmB 0 OPEN POLL filePending
    chooseFile b
    expect "B chosen" vmB 0 OPEN POLL (true, """{"state":"document"}""")
    expect "A reads" vmA 0 OPEN READ (contents "document A")
    expect "B reads" vmB 0 OPEN READ (contents "document B")

    // Only the focused VM's binding can use the clipboard, whatever its label.
    focus a
    check "focused copy" (fst (copy vmA 1 "clip A"))
    check "unfocused copy" (copy vmB 1 "clip B" = denied)
    expect "unfocused paste" vmB 2 GET "{}" denied
    check "unfocused VM opens no prompt" (PasteService.next seat).IsNone

    // Moving focus kills an approved paste for good, even once focus returns.
    expect "A pastes" vmA 2 GET "{}" pastePending
    approvePaste seat
    focus b
    expect "B pastes" vmB 3 GET "{}" pastePending
    expect "A lost focus" vmA 2 GET POLL denied
    expect "B undecided" vmB 3 GET POLL pastePending
    approvePaste seat
    expect "B's own approval" vmB 3 GET POLL (pasted "clip A")
    focus a
    expect "A stays denied" vmA 2 GET POLL denied

    // Revoking one VM's document leaves the other's alone.
    VfsScope.revoke b.Grant
    expect "revoked read" vmB 0 OPEN READ (refusal "revoked")
    expect "other VM still reads" vmA 0 OPEN READ (contents "document A")

let testLifetime () =
    let seat = newSeat ()
    let old = newHost seat "old"
    let other = newHost seat "other"
    let vm, vmOther = launchPortal old, launchPortal other

    // Closing the stream withdraws its request, and a reused slot inherits nothing.
    expect "ask" vm 0 OPEN "{}" filePending
    let prompt = PowerboxService.next old.Desktop |> some "document prompt"
    LinuxPortal.closeSlot vm 0
    check "closed prompt" (PowerboxService.choose prompt 0 path false = VfsScope.Err VfsScope.Closed)
    expect "reused slot" vm 0 OPEN "{}" unsupported

    focus old
    check "copy" (fst (copy vm 1 "text"))
    expect "paste" vm 2 GET "{}" pastePending
    let prompt = PasteService.next seat |> some "paste prompt"
    let row = (PasteService.rows prompt false).[0]
    LinuxPortal.reset vm
    check "reset prompt" (not (PasteService.choose prompt row))

    // A relaunch with the same names is a new generation; the old one gains nothing.
    let renewed = newHost seat "new"
    let vmNew = launchPortal renewed
    focus renewed
    focus old // disconnected, so focus stays where it was
    for slot, kind in [ 3, OPEN; 4, GET ] do
        expect "old generation" vm slot kind "{}" unsupported
    check "old paste client" (Paste.request old.Paste).IsNone
    match Powerbox.request old.Files Powerbox.OpenDocument with
    | VfsScope.Err VfsScope.Closed -> ()
    | _ -> failwith "FAIL [old document client]"
    expect "new generation pastes" vmNew 0 GET "{}" pastePending
    approvePaste seat
    expect "new generation pastes" vmNew 0 GET POLL (pasted "text")
    expect "new generation document" vmNew 1 OPEN "{}" filePending

    // Nothing above disturbed the VM next to it.
    focus other
    expect "other VM pastes" vmOther 0 GET "{}" pastePending
    expect "other VM document" vmOther 1 OPEN "{}" filePending

/// In every mode, tearing the session down ends its requests, and its binding stays
/// dead once a relaunch with the same names has focus.
let testTeardown () =
    for index in 0 .. 2 do
        let seat = newSeat ()
        let start host =
            let mode, profile, paste, agent = (modes host).[index]
            let portal, server = launch profile (Some host.Files) paste agent |> some (mode + " launch")
            mode, portal, server
        let old = newHost seat "old"
        let mode, portal, server = start old
        focus old
        check (mode + ": copy") (Paste.offer old.Paste false (Encoding.ASCII.GetBytes "text"))
        expect (mode + ": document") portal 0 OPEN "{}" filePending
        match server with
        | Some client -> check (mode + ": supervisor paste") (Paste.request client).IsSome
        | None -> expect (mode + ": portal paste") portal 1 GET "{}" pastePending
        let document = PowerboxService.next old.Desktop |> some "document prompt"
        let paste = PasteService.next seat |> some "paste prompt"
        let row = (PasteService.rows paste false).[0]

        // The vsock worker resets the portal; the supervisor closes an agent's client.
        LinuxPortal.reset portal
        Option.iter Paste.close server
        check (mode + ": stale document prompt")
            (PowerboxService.choose document 0 path false = VfsScope.Err VfsScope.Closed)
        check (mode + ": stale paste prompt") (not (PasteService.choose paste row))

        let renewed = newHost seat "new"
        let _, portalNew, serverNew = start renewed
        focus renewed
        focus old // a stale binding cannot take focus back
        check (mode + ": stale copy") (not (Paste.offer old.Paste false (Encoding.ASCII.GetBytes "stale")))
        check (mode + ": stale paste") (Paste.request old.Paste).IsNone
        match Powerbox.request old.Files Powerbox.OpenDocument with
        | VfsScope.Err VfsScope.Closed -> ()
        | _ -> failwithf "FAIL [%s: stale document client]" mode
        match serverNew with
        | Some client -> check (mode + ": new supervisor paste") (Paste.request client).IsSome
        | None -> expect (mode + ": new portal paste") portalNew 1 GET "{}" pastePending
        expect (mode + ": new document") portalNew 0 OPEN "{}" filePending

for name, test in
    [ "profiles", testProfiles
      "endpoints", testEndpoints
      "isolation", testIsolation
      "lifetime", testLifetime
      "teardown", testTeardown ] do
    test ()
    printfn "ok: %s" name

printfn "VM grants: PASS"
