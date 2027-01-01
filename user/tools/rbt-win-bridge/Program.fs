module Rbt.WinBridge.Program

// ============================================================================
// 100% Pure-F# Windows Companion CLI (`rbt-win-bridge`)
// (user/tools/rbt-win-bridge/Program.fs).
//
// Modes:
//   --self-test      In-process mutual-Noise + dogfood mfplat/d3d11 self-test
//   --connect H:P    Connect over TCP to RBT-OS RemoteWinBridge host
// ============================================================================

open System
open System.Net.Sockets
open RemoteDisplayWire
open Rbt.WinBridge.Protocol
open Rbt.WinBridge.BridgeClient

let private runSelfTest () : int =
    let hostKey = noiseKeyPairFromSeed "self-test-rbt-host"
    let clientKey = noiseKeyPairFromSeed "self-test-win-client"
    let dogfood = DogfoodPlatform()
    let client = WinBridgeClient("win-pc", "DP-1", clientKey, hostKey.PublicKey, 1920, 1080, 100, dogfood)

    match client.BeginHandshake("st-1") with
    | Result.Error e ->
        eprintfn "FAIL: BeginHandshake: %s" e
        1
    | Result.Ok initMsg ->
        match noiseRespondToInitiation hostKey "st-r1" (fun pk -> ctEquals pk clientKey.PublicKey) initMsg with
        | Result.Error e ->
            eprintfn "FAIL: Host Noise respond: %s" e
            1
        | Result.Ok (respMsg, hostTr) ->
            match client.CompleteHandshake(respMsg) with
            | Result.Error e ->
                eprintfn "FAIL: CompleteHandshake: %s" e
                1
            | Result.Ok helloEnv ->
                match openPeerMsg hostTr helloEnv with
                | Result.Error e ->
                    eprintfn "FAIL: openPeerMsg(Hello): %s" e
                    1
                | Result.Ok (PeerHello (name, slot, w, h, _, _)) ->
                    let mapEnv =
                        match sealHostMsg hostTr (WindowMap (1L, "RBT Terminal", "rbt.term", 1960, 40, 800, 600, CodecH264, 1L)) with
                        | Result.Ok b -> b
                        | Result.Error e -> failwith e
                    let frameBytes = [| 0uy; 0uy; 0uy; 1uy; 0x67uy; 0x64uy; 0x00uy; 0x28uy; 0x00uy; 0x00uy; 0x00uy; 0x01uy; 0x65uy; 0x88uy |]
                    let frmEnv =
                        match sealHostMsg hostTr (WindowFrame (1L, 1L, 1u, 16666UL, CodecH264, true, 0, 0, 800, 600, frameBytes)) with
                        | Result.Ok b -> b
                        | Result.Error e -> failwith e
                    let enterEnv =
                        match sealHostMsg hostTr (BarrierEnter (10, 540, 0u, 1u)) with
                        | Result.Ok b -> b
                        | Result.Error e -> failwith e
                    let revEnv =
                        match sealHostMsg hostTr (PeerRevoke 1us) with
                        | Result.Ok b -> b
                        | Result.Error e -> failwith e

                    match client.HandleEncryptedHostPacket(mapEnv),
                          client.HandleEncryptedHostPacket(frmEnv),
                          client.HandleEncryptedHostPacket(enterEnv) with
                    | Result.Ok None, Result.Ok (Some ackEnv), Result.Ok None ->
                        match openPeerMsg hostTr ackEnv with
                        | Result.Ok (WindowFrameAck (1L, 1u)) ->
                            let liveBefore = dogfood.LiveWindowCount, dogfood.LivePresenterCount, dogfood.PresentedFrames.Count
                            match client.HandleEncryptedHostPacket(revEnv) with
                            | Result.Ok None when client.IsRevoked && dogfood.LiveWindowCount = 0 && dogfood.LivePresenterCount = 0 ->
                                printfn "PASS: rbt-win-bridge self-test (peer=%s slot=%s %dx%d liveBefore=%A liveAfter=(0,0))"
                                    name slot w h liveBefore
                                0
                            | other ->
                                eprintfn "FAIL: PeerRevoke cleanup: %A" other
                                1
                        | other ->
                            eprintfn "FAIL: WindowFrameAck decode: %A" other
                            1
                    | r1, r2, r3 ->
                        eprintfn "FAIL: Host packets: %A %A %A" r1 r2 r3
                        1
                | other ->
                    eprintfn "FAIL: Expected PeerHello, got %A" other
                    1

let private runTcpConnect (endpoint: string) (peerId: string) (slotHint: string) (hostSeed: string) (clientSeed: string) (useDogfood: bool) : int =
    let parts = endpoint.Split(':')
    if parts.Length <> 2 then
        eprintfn "Expected host:port, got %s" endpoint
        2
    else
        let host = parts.[0]
        let port = Int32.Parse(parts.[1])
        let hostKey = noiseKeyPairFromSeed hostSeed
        let clientKey = noiseKeyPairFromSeed clientSeed
        let platform : IWinBridgePlatform =
            if useDogfood then DogfoodPlatform() :> IWinBridgePlatform
            else NativeWin32Platform() :> IWinBridgePlatform
        let client = WinBridgeClient(peerId, slotHint, clientKey, hostKey.PublicKey, 1920, 1080, 100, platform)
        use tcp = new TcpClient(host, port)
        use stream = tcp.GetStream()
        match client.BeginHandshake(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString()) with
        | Result.Error e ->
            eprintfn "Handshake init error: %s" e
            1
        | Result.Ok initMsg ->
            writeStreamFrame stream FRAME_KIND_NOISE_INIT initMsg
            match tryReadStreamFrame stream with
            | Result.Error e ->
                eprintfn "Handshake response read error: %s" e
                1
            | Result.Ok (kind, respMsg) when kind = FRAME_KIND_NOISE_RESP ->
                match client.CompleteHandshake(respMsg) with
                | Result.Error e ->
                    eprintfn "Handshake verify failed: %s" e
                    1
                | Result.Ok helloEnv ->
                    writeStreamFrame stream FRAME_KIND_RDB_ENVELOPE helloEnv
                    let mutable running = true
                    while running && client.IsConnected do
                        match tryReadStreamFrame stream with
                        | Result.Error _ -> running <- false
                        | Result.Ok (k, env) when k = FRAME_KIND_RDB_ENVELOPE ->
                            match client.HandleEncryptedHostPacket(env) with
                            | Result.Ok (Some replyEnv) -> writeStreamFrame stream FRAME_KIND_RDB_ENVELOPE replyEnv
                            | Result.Ok None -> ()
                            | Result.Error _ -> running <- false
                        | Result.Ok _ -> ()
                    client.Close()
                    0
            | Result.Ok (k, _) ->
                eprintfn "Unexpected handshake frame kind: %uy" k
                1

[<EntryPoint>]
let main (argv: string[]) : int =
    if argv.Length = 0 || Array.exists (fun a -> a = "--self-test") argv then
        runSelfTest ()
    elif Array.exists (fun a -> a = "--help" || a = "-h") argv then
        printfn "rbt-win-bridge — 100%% Pure-F# Rootless Virtual Display & Barrier Companion"
        printfn "Usage:"
        printfn "  rbt-win-bridge --self-test"
        printfn "  rbt-win-bridge --connect <host:port> [--peer-id <id>] [--slot-hint <DP-1>] [--dogfood]"
        0
    else
        let mutable connectEp = ""
        let mutable peerId = "win-pc"
        let mutable slotHint = "DP-1"
        let mutable dogfood = false
        let mutable i = 0
        while i < argv.Length do
            match argv.[i] with
            | "--connect" when i + 1 < argv.Length -> connectEp <- argv.[i + 1]; i <- i + 2
            | "--peer-id" when i + 1 < argv.Length -> peerId <- argv.[i + 1]; i <- i + 2
            | "--slot-hint" when i + 1 < argv.Length -> slotHint <- argv.[i + 1]; i <- i + 2
            | "--dogfood" -> dogfood <- true; i <- i + 1
            | _ -> i <- i + 1
        if String.IsNullOrWhiteSpace(connectEp) then
            runSelfTest ()
        else
            runTcpConnect connectEp peerId slotHint "rbt-host-default" ("rbt-peer-" + peerId) dogfood
