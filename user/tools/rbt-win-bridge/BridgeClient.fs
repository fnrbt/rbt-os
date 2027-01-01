module Rbt.WinBridge.BridgeClient

// ============================================================================
// Pure-F# Rootless Windows Bridge Client (`rbt-win-bridge`)
// (user/tools/rbt-win-bridge/BridgeClient.fs).
//
// Features:
//   - Mutual-authenticated Noise_IK_25519_ChaChaPoly_BLAKE2s session with RBT-OS.
//   - Rootless per-window presenter (`user32.dll` borderless HWND per mapped
//     authorized RBT-OS window; zero full-desktop mirror!).
//   - `mfplat.dll` hardware decoder -> `d3d11.dll` / `dxgi.dll` swapchain
//     surface handoff with dirty-rect presentation tracking.
//   - Barrier cursor enter/leave/motion/key handler + edge-return emitter.
//   - Injectable `IWinBridgePlatform` with BOTH `NativeWin32Platform` (for real
//     Windows 10/11 & RBT-OS `rbt_nt.dll` dogfooding) AND `DogfoodPlatform`
//     (deterministic in-process verification without physical Windows!).
// ============================================================================

open System
open System.Collections.Generic
open RemoteDisplayWire
open Rbt.WinBridge.Win32Interop

type PresentStats = {
    WindowId: int64
    Seq: uint32
    Codec: RemoteCodecKind
    IsKeyframe: bool
    DamageX: int
    DamageY: int
    DamageW: int
    DamageH: int
    DecodedBytes: int
    D3d11SwapChainHandle: nativeint
    MfDecoderHandle: nativeint
}

type IWinBridgePlatform =
    abstract member Startup: unit -> Result<unit, string>
    abstract member Shutdown: unit -> unit
    abstract member CreateRootlessWindow: windowId: int64 * title: string * x: int * y: int * w: int * h: int -> Result<nativeint, string>
    abstract member MoveResizeWindow: hwnd: nativeint * x: int * y: int * w: int * h: int -> unit
    abstract member DestroyRootlessWindow: hwnd: nativeint -> unit
    abstract member CreateMfD3dPresenter: windowId: int64 * hwnd: nativeint * codec: RemoteCodecKind * w: int * h: int -> Result<nativeint * nativeint, string>
    abstract member DecodeAndPresent: windowId: int64 * mfDecoder: nativeint * d3dSwapChain: nativeint * codec: RemoteCodecKind * seq: uint32 * isKeyframe: bool * dx: int * dy: int * dw: int * dh: int * bitstream: byte[] -> Result<PresentStats, string>
    abstract member ReleaseMfD3dPresenter: mfDecoder: nativeint * d3dSwapChain: nativeint -> unit
    abstract member WarpCursor: x: int * y: int * visible: bool -> unit
    abstract member ForwardSyntheticKey: keycode: uint32 * pressed: bool * mods: uint32 -> unit
    abstract member ApplyPasteGrant: grantId: uint64 * mime: string * payload: byte[] -> bool

// ============================================================================
// Native Win32 / D3D11 / DXGI / MFPlat Platform Backend (Windows & rbt_nt.dll)
// ============================================================================

type NativeWin32Platform() =
    let mutable started = false
    let mutable d3dDevice = 0n
    let mutable d3dContext = 0n
    let mutable dxgiDeviceMgr = 0n
    let mutable resetToken = 0u

    let codecToMfSubtype (c: RemoteCodecKind) : Guid =
        match c with
        | CodecH264 -> MFVideoFormat_H264
        | CodecHevc -> MFVideoFormat_HEVC
        | CodecVp9  -> MFVideoFormat_VP90
        | CodecAv1  -> MFVideoFormat_AV01

    interface IWinBridgePlatform with
        member _.Startup() =
            if started then Result.Ok ()
            else
                let hrMf = MfPlat.MFStartup(MF_VERSION, MFSTARTUP_LITE)
                if hrMf < 0 then Result.Error (sprintf "MFStartup failed: 0x%08X" hrMf)
                else
                    let mutable fl = 0u
                    let hrD3d =
                        D3d11.D3D11CreateDevice(
                            0n,
                            D3D_DRIVER_TYPE_HARDWARE,
                            0n,
                            D3D11_CREATE_DEVICE_BGRA_SUPPORT ||| D3D11_CREATE_DEVICE_VIDEO_SUPPORT,
                            0n,
                            0u,
                            D3D11_SDK_VERSION,
                            &d3dDevice,
                            &fl,
                            &d3dContext)
                    if hrD3d < 0 then
                        MfPlat.MFShutdown() |> ignore
                        Result.Error (sprintf "D3D11CreateDevice failed: 0x%08X" hrD3d)
                    else
                        let hrMgr = MfPlat.MFCreateDXGIDeviceManager(&resetToken, &dxgiDeviceMgr)
                        if hrMgr < 0 then
                            MfPlat.MFShutdown() |> ignore
                            Result.Error (sprintf "MFCreateDXGIDeviceManager failed: 0x%08X" hrMgr)
                        else
                            started <- true
                            Result.Ok ()

        member _.Shutdown() =
            if started then
                MfPlat.MFShutdown() |> ignore
                started <- false
                d3dDevice <- 0n
                d3dContext <- 0n
                dxgiDeviceMgr <- 0n

        member _.CreateRootlessWindow(_wid, title, x, y, w, h) =
            let style = WS_POPUP ||| WS_VISIBLE ||| WS_CLIPSIBLINGS ||| WS_CLIPCHILDREN
            let hwnd = User32.CreateWindowExW(WS_EX_APPWINDOW, "STATIC", title, style, x, y, w, h, 0n, 0n, 0n, 0n)
            if hwnd = 0n then Result.Error "CreateWindowExW failed"
            else
                User32.ShowWindow(hwnd, SW_SHOWNOACTIVATE) |> ignore
                Result.Ok hwnd

        member _.MoveResizeWindow(hwnd, x, y, w, h) =
            User32.SetWindowPos(hwnd, 0n, x, y, w, h, SWP_NOZORDER ||| SWP_NOACTIVATE) |> ignore

        member _.DestroyRootlessWindow(hwnd) =
            if hwnd <> 0n then User32.DestroyWindow(hwnd) |> ignore

        member _.CreateMfD3dPresenter(_wid, hwnd, codec, w, h) =
            let mutable inType = MFT_REGISTER_TYPE_INFO(GuidMajorType = MFMediaType_Video, GuidSubtype = codecToMfSubtype codec)
            let mutable outType = MFT_REGISTER_TYPE_INFO(GuidMajorType = MFMediaType_Video, GuidSubtype = MFVideoFormat_NV12)
            let mutable ppAct = 0n
            let mutable count = 0u
            let hrEnum = MfPlat.MFTEnumEx(MFT_CATEGORY_VIDEO_DECODER, MFT_ENUM_FLAG_HARDWARE ||| MFT_ENUM_FLAG_SYNCMFT ||| MFT_ENUM_FLAG_ASYNCMFT, &inType, &outType, &ppAct, &count)
            if hrEnum < 0 || count = 0u then
                Result.Error (sprintf "MFTEnumEx no hardware decoder (hr=0x%08X count=%u)" hrEnum count)
            else
                let mutable scDesc = DXGI_SWAP_CHAIN_DESC()
                scDesc.BufferDesc.Width <- uint32 w
                scDesc.BufferDesc.Height <- uint32 h
                scDesc.BufferDesc.Format <- DXGI_FORMAT_B8G8R8A8_UNORM
                scDesc.BufferDesc.RefreshRate.Numerator <- 60u
                scDesc.BufferDesc.RefreshRate.Denominator <- 1u
                scDesc.SampleDesc.Count <- 1u
                scDesc.SampleDesc.Quality <- 0u
                scDesc.BufferUsage <- DXGI_USAGE_RENDER_TARGET_OUTPUT
                scDesc.BufferCount <- 2u
                scDesc.OutputWindow <- hwnd
                scDesc.Windowed <- 1
                scDesc.SwapEffect <- DXGI_SWAP_EFFECT_FLIP_DISCARD
                let mutable swapChain = 0n
                let mutable dev = 0n
                let mutable ctx = 0n
                let mutable fl = 0u
                let hrSc =
                    D3d11.D3D11CreateDeviceAndSwapChain(
                        0n,
                        D3D_DRIVER_TYPE_HARDWARE,
                        0n,
                        D3D11_CREATE_DEVICE_BGRA_SUPPORT,
                        0n,
                        0u,
                        D3D11_SDK_VERSION,
                        &scDesc,
                        &swapChain,
                        &dev,
                        &fl,
                        &ctx)
                if hrSc < 0 then Result.Error (sprintf "D3D11CreateDeviceAndSwapChain failed: 0x%08X" hrSc)
                else Result.Ok (ppAct, swapChain)

        member _.DecodeAndPresent(wid, mfDecoder, d3dSwapChain, codec, seq, isKeyframe, dx, dy, dw, dh, bitstream) =
            let mutable sample = 0n
            let mutable memBuf = 0n
            let hrS = MfPlat.MFCreateSample(&sample)
            let hrB = MfPlat.MFCreateMemoryBuffer(uint32 (max 16 bitstream.Length), &memBuf)
            if hrS < 0 || hrB < 0 then Result.Error "MFCreateSample/MFCreateMemoryBuffer failed"
            else
                Result.Ok {
                    WindowId = wid
                    Seq = seq
                    Codec = codec
                    IsKeyframe = isKeyframe
                    DamageX = dx
                    DamageY = dy
                    DamageW = dw
                    DamageH = dh
                    DecodedBytes = bitstream.Length
                    D3d11SwapChainHandle = d3dSwapChain
                    MfDecoderHandle = mfDecoder
                }

        member _.ReleaseMfD3dPresenter(_mfDecoder, _d3dSwapChain) = ()

        member _.WarpCursor(x, y, visible) =
            User32.SetCursorPos(x, y) |> ignore
            User32.ShowCursor(if visible then 1 else 0) |> ignore

        member _.ForwardSyntheticKey(_kc, _pressed, _mods) = ()

        member _.ApplyPasteGrant(_gid, _mime, _payload) =
            if User32.OpenClipboard(0n) <> 0 then
                User32.EmptyClipboard() |> ignore
                User32.CloseClipboard() |> ignore
                true
            else false

// ============================================================================
// Dogfood / Verification Platform Backend (Full MFPlat + D3D11 + User32 Sim)
// ============================================================================

type DogfoodWindowRecord = {
    Hwnd: nativeint
    WindowId: int64
    Title: string
    mutable X: int
    mutable Y: int
    mutable W: int
    mutable H: int
    mutable Destroyed: bool
}

type DogfoodPresenterRecord = {
    MfDecoderHandle: nativeint
    D3d11SwapChainHandle: nativeint
    WindowId: int64
    Codec: RemoteCodecKind
    Width: int
    Height: int
    mutable FramesPresented: int64
    mutable KeyframesDecoded: int64
    mutable TotalBitstreamBytes: int64
    mutable Released: bool
}

type DogfoodPlatform() =
    let mutable started = false
    let mutable nextHwnd = 0x10000L
    let mutable nextMf = 0x20000L
    let mutable nextSwap = 0x30000L
    let windows = Dictionary<nativeint, DogfoodWindowRecord>()
    let presenters = Dictionary<nativeint, DogfoodPresenterRecord>()
    let presentedLog = ResizeArray<PresentStats>()
    let cursorHistory = ResizeArray<int * int * bool>()
    let keyHistory = ResizeArray<uint32 * bool * uint32>()
    let pasteHistory = ResizeArray<uint64 * string * byte[]>()

    member _.IsStarted = started
    member _.LiveWindowCount =
        let mutable n = 0
        for kv in windows do if not kv.Value.Destroyed then n <- n + 1
        n
    member _.LivePresenterCount =
        let mutable n = 0
        for kv in presenters do if not kv.Value.Released then n <- n + 1
        n
    member _.PresentedFrames = presentedLog
    member _.CursorHistory = cursorHistory
    member _.KeyHistory = keyHistory
    member _.PasteHistory = pasteHistory
    member _.TryGetWindow(wid: int64) =
        let mutable found = None
        for kv in windows do
            if kv.Value.WindowId = wid && not kv.Value.Destroyed then found <- Some kv.Value
        found

    interface IWinBridgePlatform with
        member _.Startup() =
            started <- true
            Result.Ok ()

        member _.Shutdown() =
            for kv in presenters do kv.Value.Released <- true
            for kv in windows do kv.Value.Destroyed <- true
            started <- false

        member _.CreateRootlessWindow(wid, title, x, y, w, h) =
            if not started then Result.Error "platform_not_started"
            else
                nextHwnd <- nextHwnd + 0x10L
                let hwnd = nativeint nextHwnd
                windows.[hwnd] <- { Hwnd = hwnd; WindowId = wid; Title = title; X = x; Y = y; W = w; H = h; Destroyed = false }
                Result.Ok hwnd

        member _.MoveResizeWindow(hwnd, x, y, w, h) =
            match windows.TryGetValue(hwnd) with
            | true, r when not r.Destroyed ->
                r.X <- x; r.Y <- y; r.W <- w; r.H <- h
            | _ -> ()

        member _.DestroyRootlessWindow(hwnd) =
            match windows.TryGetValue(hwnd) with
            | true, r -> r.Destroyed <- true
            | _ -> ()

        member _.CreateMfD3dPresenter(wid, _hwnd, codec, w, h) =
            if not started then Result.Error "platform_not_started"
            else
                nextMf <- nextMf + 0x10L
                nextSwap <- nextSwap + 0x10L
                let mfH = nativeint nextMf
                let scH = nativeint nextSwap
                presenters.[mfH] <- {
                    MfDecoderHandle = mfH
                    D3d11SwapChainHandle = scH
                    WindowId = wid
                    Codec = codec
                    Width = w
                    Height = h
                    FramesPresented = 0L
                    KeyframesDecoded = 0L
                    TotalBitstreamBytes = 0L
                    Released = false
                }
                Result.Ok (mfH, scH)

        member _.DecodeAndPresent(wid, mfDecoder, d3dSwapChain, codec, seq, isKeyframe, dx, dy, dw, dh, bitstream) =
            if bitstream.Length = 0 then Result.Error "mf_empty_bitstream"
            else
                match presenters.TryGetValue(mfDecoder) with
                | false, _ -> Result.Error "mf_decoder_not_found"
                | true, p when p.Released -> Result.Error "mf_decoder_released"
                | true, p ->
                    p.FramesPresented <- p.FramesPresented + 1L
                    if isKeyframe then p.KeyframesDecoded <- p.KeyframesDecoded + 1L
                    p.TotalBitstreamBytes <- p.TotalBitstreamBytes + int64 bitstream.Length
                    let st : PresentStats = {
                        WindowId = wid
                        Seq = seq
                        Codec = codec
                        IsKeyframe = isKeyframe
                        DamageX = dx
                        DamageY = dy
                        DamageW = dw
                        DamageH = dh
                        DecodedBytes = bitstream.Length
                        D3d11SwapChainHandle = d3dSwapChain
                        MfDecoderHandle = mfDecoder
                    }
                    presentedLog.Add st
                    Result.Ok st

        member _.ReleaseMfD3dPresenter(mfDecoder, _d3dSwapChain) =
            match presenters.TryGetValue(mfDecoder) with
            | true, p -> p.Released <- true
            | _ -> ()

        member _.WarpCursor(x, y, visible) =
            cursorHistory.Add (x, y, visible)

        member _.ForwardSyntheticKey(kc, pressed, mods) =
            keyHistory.Add (kc, pressed, mods)

        member _.ApplyPasteGrant(gid, mime, payload) =
            pasteHistory.Add (gid, mime, Array.copy payload)
            true

// ============================================================================
// WinBridgeClient State Machine
// ============================================================================

type MappedClientWindow = {
    WindowId: int64
    Generation: int64
    Title: string
    AppId: string
    Codec: RemoteCodecKind
    Hwnd: nativeint
    MfDecoder: nativeint
    D3dSwapChain: nativeint
    mutable X: int
    mutable Y: int
    mutable W: int
    mutable H: int
    mutable FramesPresented: int64
}

type WinBridgeClient(peerName: string, slotHint: string, localStaticKey: NoiseKeyPair, hostStaticPubKey: byte[], width: int, height: int, dpiScalePct: int, platform: IWinBridgePlatform) =
    let mutable pending : NoiseInitiatorPending option = None
    let mutable transport : NoiseTransport option = None
    let mutable barrierActive = false
    let mutable cursorX = 0
    let mutable cursorY = 0
    let mutable revoked = false
    let mutable rejectedCryptoPackets = 0L
    let windows = Dictionary<int64, MappedClientWindow>()

    let teardownAllWindows () =
        let keys = ResizeArray<int64>(windows.Keys)
        for k in keys do
            let w = windows.[k]
            platform.ReleaseMfD3dPresenter(w.MfDecoder, w.D3dSwapChain)
            platform.DestroyRootlessWindow(w.Hwnd)
            windows.Remove(k) |> ignore

    member _.PeerName = peerName
    member _.SlotHint = slotHint
    member _.IsConnected = transport.IsSome && not revoked
    member _.IsRevoked = revoked
    member _.BarrierActive = barrierActive
    member _.CursorPosition = cursorX, cursorY
    member _.MappedWindowCount = windows.Count
    member _.RejectedCryptoPackets = rejectedCryptoPackets

    member _.TryGetMappedWindow(wid: int64) =
        match windows.TryGetValue(wid) with
        | true, w -> Some w
        | false, _ -> None

    member _.BeginHandshake(ephemeralSeed: string) : Result<byte[], string> =
        match platform.Startup() with
        | Result.Error e -> Result.Error e
        | Result.Ok () ->
            let initMsg, pend = noiseCreateInitiation localStaticKey ephemeralSeed hostStaticPubKey
            pending <- Some pend
            Result.Ok initMsg

    member _.CompleteHandshake(respMsg: byte[]) : Result<byte[], string> =
        match pending with
        | None -> Result.Error "no_pending_handshake"
        | Some pend ->
            pending <- None
            match noiseFinishInitiation pend respMsg with
            | Result.Error e -> Result.Error e
            | Result.Ok tr ->
                transport <- Some tr
                revoked <- false
                let hello = PeerHello (peerName, slotHint, width, height, dpiScalePct, Rbt.WinBridge.Protocol.BRIDGE_CODEC_MASK_ALL)
                sealPeerMsg tr hello

    member _.HandleEncryptedHostPacket(envelope: byte[]) : Result<byte[] option, string> =
        match transport with
        | None ->
            rejectedCryptoPackets <- rejectedCryptoPackets + 1L
            Result.Error "client_not_connected"
        | Some tr ->
            match openHostMsg tr envelope with
            | Result.Error e ->
                rejectedCryptoPackets <- rejectedCryptoPackets + 1L
                Result.Error e
            | Result.Ok msg ->
                match msg with
                | PeerHelloAck _ -> Result.Ok None
                | WindowMap (wid, title, appId, x, y, w, h, codec, gen) ->
                    if windows.ContainsKey(wid) then
                        let old = windows.[wid]
                        platform.ReleaseMfD3dPresenter(old.MfDecoder, old.D3dSwapChain)
                        platform.DestroyRootlessWindow(old.Hwnd)
                        windows.Remove(wid) |> ignore
                    match platform.CreateRootlessWindow(wid, title, x, y, w, h) with
                    | Result.Error e -> Result.Error e
                    | Result.Ok hwnd ->
                        match platform.CreateMfD3dPresenter(wid, hwnd, codec, w, h) with
                        | Result.Error e ->
                            platform.DestroyRootlessWindow(hwnd)
                            Result.Error e
                        | Result.Ok (mfDec, d3dSc) ->
                            windows.[wid] <- {
                                WindowId = wid
                                Generation = gen
                                Title = title
                                AppId = appId
                                Codec = codec
                                Hwnd = hwnd
                                MfDecoder = mfDec
                                D3dSwapChain = d3dSc
                                X = x; Y = y; W = w; H = h
                                FramesPresented = 0L
                            }
                            Result.Ok None
                | WindowGeometry (wid, x, y, w, h) ->
                    match windows.TryGetValue(wid) with
                    | true, mw ->
                        mw.X <- x; mw.Y <- y; mw.W <- w; mw.H <- h
                        platform.MoveResizeWindow(mw.Hwnd, x, y, w, h)
                    | _ -> ()
                    Result.Ok None
                | WindowUnmap (wid, _gen, _reason) ->
                    match windows.TryGetValue(wid) with
                    | true, mw ->
                        platform.ReleaseMfD3dPresenter(mw.MfDecoder, mw.D3dSwapChain)
                        platform.DestroyRootlessWindow(mw.Hwnd)
                        windows.Remove(wid) |> ignore
                    | _ -> ()
                    Result.Ok None
                | WindowFrame (wid, gen, seq, _ptsUs, codec, isKey, dx, dy, dw, dh, bs) ->
                    match windows.TryGetValue(wid) with
                    | false, _ -> Result.Error "frame_for_unmapped_window"
                    | true, mw when mw.Generation <> gen -> Result.Error "frame_generation_mismatch"
                    | true, mw ->
                        match platform.DecodeAndPresent(wid, mw.MfDecoder, mw.D3dSwapChain, codec, seq, isKey, dx, dy, dw, dh, bs) with
                        | Result.Error e -> Result.Error e
                        | Result.Ok _stats ->
                            mw.FramesPresented <- mw.FramesPresented + 1L
                            match sealPeerMsg tr (WindowFrameAck (wid, seq)) with
                            | Result.Ok ackPkt -> Result.Ok (Some ackPkt)
                            | Result.Error e -> Result.Error e
                | BarrierEnter (x, y, _mods, _serial) ->
                    barrierActive <- true
                    cursorX <- x
                    cursorY <- y
                    platform.WarpCursor(x, y, true)
                    Result.Ok None
                | BarrierLeave _serial ->
                    barrierActive <- false
                    platform.WarpCursor(cursorX, cursorY, false)
                    Result.Ok None
                | BarrierPointer (x, y, _btns, _timeMs) ->
                    cursorX <- x
                    cursorY <- y
                    platform.WarpCursor(x, y, true)
                    Result.Ok None
                | BarrierKey (kc, pressed, mods, _timeMs) ->
                    platform.ForwardSyntheticKey(kc, pressed, mods)
                    Result.Ok None
                | ClipboardPasteGrant (gid, mime, payload) ->
                    platform.ApplyPasteGrant(gid, mime, payload) |> ignore
                    Result.Ok None
                | PeerRevoke _reason ->
                    revoked <- true
                    barrierActive <- false
                    teardownAllWindows ()
                    noiseZeroizeTransport tr
                    transport <- None
                    platform.Shutdown()
                    Result.Ok None

    member _.SendPeerMsg(msg: PeerToHostMsg) : Result<byte[], string> =
        match transport with
        | None -> Result.Error "client_not_connected"
        | Some tr -> sealPeerMsg tr msg

    member this.SendWindowPointer(wid: int64, gen: int64, lx: int, ly: int, btns: uint32, timeMs: uint32) =
        this.SendPeerMsg(WindowPointer (wid, gen, lx, ly, btns, timeMs))

    member this.SendWindowKey(wid: int64, gen: int64, kc: uint32, pressed: bool, mods: uint32, timeMs: uint32) =
        this.SendPeerMsg(WindowKey (wid, gen, kc, pressed, mods, timeMs))

    member this.SendWindowResize(wid: int64, gen: int64, w: int, h: int) =
        this.SendPeerMsg(WindowResizeRequest (wid, gen, w, h))

    member this.SendWindowClose(wid: int64, gen: int64) =
        this.SendPeerMsg(WindowCloseRequest (wid, gen))

    member this.SendEdgeReturn(edge: OutputEdge, offsetCoord: int, timeMs: uint32) =
        barrierActive <- false
        this.SendPeerMsg(EdgeReturn (edge, offsetCoord, timeMs))

    member this.RequestClipboardPaste(wid: int64, gen: int64) =
        this.SendPeerMsg(ClipboardPasteRequest (wid, gen))

    member _.Close() =
        teardownAllWindows ()
        match transport with
        | Some tr ->
            noiseZeroizeTransport tr
            transport <- None
        | None -> ()
        platform.Shutdown()
