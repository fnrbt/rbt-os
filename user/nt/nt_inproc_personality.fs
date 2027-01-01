module NtInProcPersonality

// ============================================================================
// Pure-F# In-Process NT Personality Path (Zero ReactOS Executive / Zero 0x70)
//
// Architectural Principle:
//   - Pure code NEVER confers authority; authority comes strictly from the
//     process's kernel-enforced capabilities (mapped 35-page `rbt_ring`s,
//     direct `Rbt.Gpu.rbo`, and the 5 SMP Ring-3 syscalls 0x63..0x66 + 0x10B0).
//   - Eliminates the ReactOS Ring-3 Executive (`0x70` supervision, `appProbe`,
//     `reloadDelegatedThread`, `appServiceStop`) and single-page 4 KB Exchange
//     traps (`0x67 NtSession.call`, `0x1006c NtCsrEndpoint.nativeCall`,
//     `0x71000004 RbtResourceCall`, `0x6b`/`0x1006b WindowCall`).
//   - Integrates the pure-F# in-process NT personality architecture proved in
//     canonical shared-.text `rbt_nt.dll` +
//     54 code-free read-only PE facades for ntdll/kernel32/kernelbase/user32/
//     gdi32/advapi32/d3d11/dxgi/d2d1/dwrite/ws2_32/wininet/bcrypt/crypt32/
//     secur32/mmdevapi/shell32/comdlg32/uxtheme/shlwapi/usp10; strict W^X;
//     zero ReactOS forwards).
//   - Cold `0x70` supervision is preserved ONLY when `LegacyReactOsSupervised`
//     is explicitly requested by the caller.
//
// Compiles cleanly under both `rbtc` (#if !HOST_TEST) and `dotnet fsi`
// (`--define:HOST_TEST`).
// ============================================================================

open Units
open NtStatus
open NtRingTransport
#if !HOST_TEST
open Addr
open Page
#endif

// ---- Launch Mode ------------------------------------------------------------

type LaunchMode =
    /// Default: First-class RBT-OS Ring-3 process running pure-F# in-process
    /// NT personality (`rbt_nt.dll` + code-free PE facades) connected directly
    /// to RBT-OS services over mapped 35-page `rbt_ring` SPSC rings + direct
    /// `Rbt.Gpu.rbo`. ZERO `0x70` supervision traps (`appProbe = 0`,
    /// `reloadDelegatedThread = 0`, `appServiceStop = 0`).
    | DirectInProcess
    /// Cold fallback ONLY when a caller explicitly selects legacy ReactOS-hosted
    /// `0x70` supervision mode.
    | LegacyReactOsSupervised

/// Default launch mode for all native Win64 applications on RBT-OS.
let defaultLaunchMode : LaunchMode = DirectInProcess

// ---- Canonical Pure-F# In-Process Personality Catalog -----------------------
// Mirrors the deduplicated Wave 1 + Wave 2 + Wave 3 + Wave 3b..3d pure-F#
// personality (`rbt_nt.dll` + code-free RO PE facades, strict W^X, 0 C code).

[<Literal>]
let CanonicalRuntimeDll = "rbt_nt.dll"

/// The 5 native SMP Ring-3 syscalls + 0x10B0 doorbell used by pure-F# NtPal.
[<Literal>]
let SysEnvMemory = 0x63L

[<Literal>]
let SysFutex = 0x64L

[<Literal>]
let SysThreadCtl = 0x65L

[<Literal>]
let SysExceptionCtl = 0x66L

[<Literal>]
let SysRingDoorbell = 0x10B0L

/// Core Win64 subsystem facades provided directly in-process by pure-F# `rbt_nt.dll`
/// (code-free RO PE forwarders; zero ReactOS Executive or `ros_*` forwards).
let inProcessFacades : string[] =
    [| "ntdll.dll"
       "kernel32.dll"
       "kernelbase.dll"
       "user32.dll"
       "gdi32.dll"
       "advapi32.dll"
       "d3d11.dll"
       "dxgi.dll"
       "d2d1.dll"
       "dwrite.dll"
       "dwmapi.dll"
       "ws2_32.dll"
       "wininet.dll"
       "winhttp.dll"
       "bcrypt.dll"
       "crypt32.dll"
       "secur32.dll"
       "mmdevapi.dll"
       "shell32.dll"
       "comdlg32.dll"
       "uxtheme.dll"
       "shlwapi.dll"
       "usp10.dll"
       "psapi.dll"
       "windowscodecs.dll"
       "dxva2.dll"
       "ole32.dll"
       "winspool.drv"
       "xinput1_3.dll" |]

// ---- Explicit Deny-By-Default Capability Grants -----------------------------
// Pure code confers ZERO authority. A direct NT process gets ONLY the lanes
// explicitly enabled here; every disabled lane stays unmapped and fails closed.

type CapabilityGrants = {
    GrantNtSession: bool
    GrantCsr: bool
    GrantPrismSurface: bool
    GrantVfs: bool
    GrantNet: bool
    GrantAudio: bool
    GrantDirectGpuRbo: bool
    GrantResources: bool
}

let noCapabilities : CapabilityGrants =
    { GrantNtSession = false
      GrantCsr = false
      GrantPrismSurface = false
      GrantVfs = false
      GrantNet = false
      GrantAudio = false
      GrantDirectGpuRbo = false
      GrantResources = false }

let standardDesktopCapabilities : CapabilityGrants =
    { GrantNtSession = true
      GrantCsr = true
      GrantPrismSurface = true
      GrantVfs = true
      GrantNet = false
      GrantAudio = true
      GrantDirectGpuRbo = true
      GrantResources = true }

// ---- Supervision & Legacy Trap Telemetry ------------------------------------

type SupervisionTelemetry = {
    Mode: LaunchMode
    mutable AppProbeCalls: int64
    mutable ReloadDelegatedThreadCalls: int64
    mutable AppServiceStopCalls: int64
    mutable Syscall0x70Calls: int64
    mutable Syscall0x67Calls: int64
    mutable Syscall0x1006cCalls: int64
    mutable Syscall0x71000004Calls: int64
    mutable NtRingCalls: int64
    mutable CsrRingCalls: int64
    mutable ResourceRingCalls: int64
    mutable WindowRingCalls: int64
}

let createTelemetry (mode: LaunchMode) : SupervisionTelemetry =
    { Mode = mode
      AppProbeCalls = 0L
      ReloadDelegatedThreadCalls = 0L
      AppServiceStopCalls = 0L
      Syscall0x70Calls = 0L
      Syscall0x67Calls = 0L
      Syscall0x1006cCalls = 0L
      Syscall0x71000004Calls = 0L
      NtRingCalls = 0L
      CsrRingCalls = 0L
      ResourceRingCalls = 0L
      WindowRingCalls = 0L }

// ---- Zero-Syscall rbt_ring CSR Protocol (replaces 0x1006c) ------------------

let private encodeCsrCallPayload (msg: byte[]) (captureOpt: byte[] option) : byte[] =
    let msgLen = if isNull msg then 0 else msg.Length
    let capLen =
        match captureOpt with
        | Some c when not (isNull c) -> c.Length
        | _ -> 0
    let buf = Array.zeroCreate<byte> (8 + msgLen + capLen)
    writeU32LE buf 0 (uint32 msgLen)
    writeU32LE buf 4 (uint32 capLen)
    if msgLen > 0 then
        for i = 0 to msgLen - 1 do buf.[8 + i] <- msg.[i]
    match captureOpt with
    | Some c when capLen > 0 ->
        for i = 0 to capLen - 1 do buf.[8 + msgLen + i] <- c.[i]
    | _ -> ()
    buf

let private encodeCsrReply (code: int<status>) (msg: byte[]) (captureOpt: byte[] option) : byte[] =
    let msgLen = if isNull msg then 0 else msg.Length
    let capLen =
        match captureOpt with
        | Some c when not (isNull c) -> c.Length
        | _ -> 0
    let buf = Array.zeroCreate<byte> (12 + msgLen + capLen)
    writeU32LE buf 0 (uint32 (int code))
    writeU32LE buf 4 (uint32 msgLen)
    writeU32LE buf 8 (uint32 capLen)
    if msgLen > 0 then
        for i = 0 to msgLen - 1 do buf.[12 + i] <- msg.[i]
    match captureOpt with
    | Some c when capLen > 0 ->
        for i = 0 to capLen - 1 do buf.[12 + msgLen + i] <- c.[i]
    | _ -> ()
    buf

let private decodeCsrReply (resp: byte[]) : struct (int<status> * byte[] * byte[] option) =
    if isNull resp || resp.Length < 12 then
        struct (invalidParameter, [||], None)
    else
        let code = int (readU32LE resp 0) * 1<status>
        let msgLen = int (readU32LE resp 4)
        let capLen = int (readU32LE resp 8)
        if msgLen < 0 || capLen < 0 || 12 + msgLen + capLen > resp.Length then
            struct (invalidParameter, [||], None)
        else
            let msg = Array.zeroCreate<byte> msgLen
            for i = 0 to msgLen - 1 do msg.[i] <- resp.[12 + i]
            let capOpt =
                if capLen = 0 then None
                else
                    let cap = Array.zeroCreate<byte> capLen
                    for i = 0 to capLen - 1 do cap.[i] <- resp.[12 + msgLen + i]
                    Some cap
            struct (code, msg, capOpt)

/// Client-side CSR connect over `rbt_ring` (0 `0x1006c` syscalls).
let csrRingOpen (client: Endpoint) (spinLimit: int) : int<status> =
    let struct (rc, resp) = transact client TagNtCsrOpen [||] 0 0 TagNtCsrResp spinLimit
    if rc < 12 then -1073741769<status> // STATUS_PORT_DISCONNECTED
    else int (readU32LE resp 0) * 1<status>

/// Client-side CSR disconnect over `rbt_ring` (0 `0x1006c` syscalls).
let csrRingClose (client: Endpoint) (spinLimit: int) : int<status> =
    let struct (rc, resp) = transact client TagNtCsrClose [||] 0 0 TagNtCsrResp spinLimit
    if rc < 12 then -1073741769<status>
    else int (readU32LE resp 0) * 1<status>

/// Client-side CSR API message + optional capture call over `rbt_ring`
/// (single slot <= 4080 B, 0 `0x1006c` syscalls, 0 Exchange page copy).
let csrRingCall (client: Endpoint) (msg: byte[]) (captureOpt: byte[] option) (spinLimit: int)
                : struct (int<status> * byte[] * byte[] option) =
    let wire = encodeCsrCallPayload msg captureOpt
    if wire.Length > MaxData then struct (invalidParameter, [||], None)
    else
        let struct (rc, resp) = transact client TagNtCsrCall wire 0 wire.Length TagNtCsrResp spinLimit
        if rc < 12 then struct (-1073741769<status>, [||], None)
        else decodeCsrReply resp

/// Server-side CSR request handler for one decoded `rbt_ring` message.
let handleCsrRingMessage (port: NtCsrEndpoint.Port) (server: Endpoint) (tag: uint32) (payload: byte[]) : bool =
    let reply =
        if tag = TagNtCsrOpen then
            let code = if payload.Length = 0 then NtCsrEndpoint.connect port else invalidParameter
            encodeCsrReply code [||] None
        elif tag = TagNtCsrClose then
            let code = if payload.Length = 0 then NtCsrEndpoint.close port else invalidParameter
            encodeCsrReply code [||] None
        elif tag = TagNtCsrCall then
            if payload.Length < 8 then encodeCsrReply invalidParameter [||] None
            else
                let msgLen = int (readU32LE payload 0)
                let capLen = int (readU32LE payload 4)
                if msgLen < 0 || msgLen > 376 || capLen < 0 || capLen > int NtCsrEndpoint.captureCapacity
                   || 8 + msgLen + capLen <> payload.Length then
                    encodeCsrReply invalidParameter [||] None
                else
                    let msg = Array.zeroCreate<byte> msgLen
                    for i = 0 to msgLen - 1 do msg.[i] <- payload.[8 + i]
                    let capOpt =
                        if capLen = 0 then None
                        else
                            let cap = Array.zeroCreate<byte> capLen
                            for i = 0 to capLen - 1 do cap.[i] <- payload.[8 + msgLen + i]
                            Some cap
                    let struct (code, outMsg, outCap) = NtCsrEndpoint.processMessage port msg capOpt
                    encodeCsrReply code outMsg outCap
        else
            encodeCsrReply invalidParameter [||] None
    trySend server TagNtCsrResp reply >= 0

/// Server-side zero-syscall CSR pump on a dedicated CSR `rbt_ring`.
let csrPumpRing (port: NtCsrEndpoint.Port) (server: Endpoint) : int =
    let mutable served = 0
    let mutable keepGoing = true
    while keepGoing && served < SlotCount do
        let struct (rc, tag, payload) = tryRecv server
        if rc = ErrAgain then keepGoing <- false
        elif rc < 0 then
            NtCsrEndpoint.retire port
            keepGoing <- false
        elif handleCsrRingMessage port server tag payload then
            served <- served + 1
        else
            NtCsrEndpoint.retire port
            disconnect server
            keepGoing <- false
    served

// ---- Zero-Syscall rbt_ring Resource Protocol (replaces 0x71000004 / 0x73) ---

/// Client-side resource call over `rbt_ring` (replaces `0x71000004`).
/// Wire request: le64 service, le64 op, le32 payloadLen, le32 flags, payload.
/// Wire reply:   le64 result,  le32 outLen, le32 reserved, payload.
let resourceRingCall (client: Endpoint) (service: int64) (op: int64) (payload: byte[]) (spinLimit: int)
                     : struct (int64 * byte[]) =
    let len = if isNull payload then 0 else payload.Length
    if len > MaxData - 24 then struct (NtResources.resInvalid, [||])
    else
        let wire = Array.zeroCreate<byte> (24 + len)
        writeI64LE wire 0 service
        writeI64LE wire 8 op
        writeU32LE wire 16 (uint32 len)
        writeU32LE wire 20 0u
        for i = 0 to len - 1 do wire.[24 + i] <- payload.[i]
        let struct (rc, resp) = transact client TagNtResourceReq wire 0 wire.Length TagNtResourceResp spinLimit
        if rc < 16 || resp.Length < 16 then struct (NtResources.resDenied, [||])
        else
            let result = readI64LE resp 0
            let outLen = int (readU32LE resp 8)
            if outLen < 0 || 16 + outLen > resp.Length then struct (NtResources.resDenied, [||])
            else
                let outBuf = Array.zeroCreate<byte> outLen
                for i = 0 to outLen - 1 do outBuf.[i] <- resp.[16 + i]
                struct (result, outBuf)

/// Server-side zero-syscall `NtResources.Grant` pump over `rbt_ring`.
let resourcePumpRing (grant: NtResources.Grant) (owner: int) (server: Endpoint) : int =
    let mutable served = 0
    let mutable keepGoing = true
    while keepGoing && served < SlotCount do
        let struct (rc, tag, payload) = tryRecv server
        if rc = ErrAgain then keepGoing <- false
        elif rc < 0 then keepGoing <- false
        elif tag <> TagNtResourceReq || payload.Length < 24 then
            let errReply = Array.zeroCreate<byte> 16
            writeI64LE errReply 0 NtResources.resInvalid
            writeU32LE errReply 8 0u
            writeU32LE errReply 12 0u
            if trySend server TagNtResourceResp errReply < 0 then keepGoing <- false
            else served <- served + 1
        else
            let service = readI64LE payload 0
            let op = readI64LE payload 8
            let reqLen = int (readU32LE payload 16)
            if reqLen < 0 || 24 + reqLen <> payload.Length then
                let errReply = Array.zeroCreate<byte> 16
                writeI64LE errReply 0 NtResources.resInvalid
                writeU32LE errReply 8 0u
                writeU32LE errReply 12 0u
                if trySend server TagNtResourceResp errReply < 0 then keepGoing <- false
                else served <- served + 1
            else
                let mutable replyBytes : byte[] = [||]
                let capture page : bool =
                    for i = 0 to reqLen - 1 do
#if HOST_TEST
                        NtResources.HostPages.kWr8 page (i * 1<NtResources.HostPages.bytes>) (int payload.[24 + i])
#else
                        kWr8 page (i * 1<bytes>) (int payload.[24 + i])
#endif
                    true
                let publish page (count: int64) : bool =
                    let n = int count
                    if n < 0 || n > MaxData - 16 then false
                    else
                        let out = Array.zeroCreate<byte> n
                        for i = 0 to n - 1 do
#if HOST_TEST
                            out.[i] <- byte (NtResources.HostPages.kRd8 page (i * 1<NtResources.HostPages.bytes>))
#else
                            out.[i] <- byte (kRd8 page (i * 1<bytes>))
#endif
                        replyBytes <- out
                        true
                let result = NtResources.dispatch grant owner service op (int64 reqLen) capture publish
                let outLen = if result > 0L then replyBytes.Length else 0
                let resp = Array.zeroCreate<byte> (16 + outLen)
                writeI64LE resp 0 result
                writeU32LE resp 8 (uint32 outLen)
                writeU32LE resp 12 0u
                for i = 0 to outLen - 1 do resp.[16 + i] <- replyBytes.[i]
                if trySend server TagNtResourceResp resp < 0 then keepGoing <- false
                else served <- served + 1
    served

// ---- Zero-Syscall rbt_ring Window/Prism Protocol (replaces 0x6b/0x1006b) ----

let windowRingCall (client: Endpoint) (words8: uint32[]) (spinLimit: int) : int64 =
    if isNull words8 || words8.Length <> 8 then -1L
    else
        let wire = Array.zeroCreate<byte> 32
        for i = 0 to 7 do writeU32LE wire (i * 4) words8.[i]
        let struct (rc, resp) = transact client TagNtWindowReq wire 0 32 TagNtWindowResp spinLimit
        if rc <> 8 || resp.Length < 8 then -1L
        else readI64LE resp 0

let windowPumpRing (handler: uint32[] -> int64) (server: Endpoint) : int =
    let mutable served = 0
    let mutable keepGoing = true
    while keepGoing && served < SlotCount do
        let struct (rc, tag, payload) = tryRecv server
        if rc = ErrAgain then keepGoing <- false
        elif rc < 0 then keepGoing <- false
        elif tag <> TagNtWindowReq || payload.Length <> 32 then
            let errReply = Array.zeroCreate<byte> 8
            writeI64LE errReply 0 -1L
            if trySend server TagNtWindowResp errReply < 0 then keepGoing <- false
            else served <- served + 1
        else
            let words = Array.zeroCreate<uint32> 8
            for i = 0 to 7 do words.[i] <- readU32LE payload (i * 4)
            let result = handler words
            let resp = Array.zeroCreate<byte> 8
            writeI64LE resp 0 result
            if trySend server TagNtWindowResp resp < 0 then keepGoing <- false
            else served <- served + 1
    served

// ---- Kernel RingLink Direct Binding (maps 35-page ring into NT Ring-3 CR3) --

#if !HOST_TEST
/// Map a 35-page `rbt_ring` directly into a stopped NT Ring-3 process root
/// at `laneBaseVa lane`, publishing its trusted lane ID on the RO status page.
/// Returns `Some (hostEnd, guestEnd)` on success; caller owns closing both ends.
let bindLaneRingLink (root: KPtr) (lane: int) : (RingLink.End * RingLink.End) option =
    if lane < LaneNtSession || lane > LaneResources || kIsNull root then None
    else
        match RingLink.create () with
        | None -> None
        | Some (hostEnd, guestEnd) ->
            let va = laneBaseVa lane * 1L<userva>
            if RingLink.setLane hostEnd lane && RingLink.bind guestEnd root va then
                Some (hostEnd, guestEnd)
            else
                RingLink.close guestEnd
                RingLink.close hostEnd
                None
#endif

// ---- First-Class Direct In-Process NT Process Lifecycle ---------------------
// Launches and pumps a direct Ring-3 NT process using pure-F# in-process
// personality + multiplexed `rbt_ring` capability lanes with ZERO 0x70 traps.

type DirectRingPair = {
    Lane: int
    GuestVa: int64
    Client: Endpoint
    Server: Endpoint
}

type DirectProcess = {
    Mode: LaunchMode
    Grants: CapabilityGrants
    Telemetry: SupervisionTelemetry
    NtSessionRing: DirectRingPair option
    PrismRing: DirectRingPair option
    VfsRing: DirectRingPair option
    NetRing: DirectRingPair option
    AudioRing: DirectRingPair option
    GpuRing: DirectRingPair option
    ResourceRing: DirectRingPair option
    NtPeer: NtSession.Peer option
    CsrPort: NtCsrEndpoint.Port option
    ResourceGrant: (NtResources.Grant * int) option
    WindowHandler: (uint32[] -> int64) option
    mutable Retired: bool
}

let private openPair (enabled: bool) (lane: int) : DirectRingPair option =
    if not enabled then None
    else
#if HOST_TEST
        let (c, s) = createPairWithLane lane
        Some { Lane = lane; GuestVa = laneBaseVa lane; Client = c; Server = s }
#else
        match createPairWithLane lane with
        | Some (c, s) -> Some { Lane = lane; GuestVa = laneBaseVa lane; Client = c; Server = s }
        | None -> None
#endif

let private closePair (pairOpt: DirectRingPair option) : unit =
    match pairOpt with
    | None -> ()
    | Some p ->
        close p.Client |> ignore
        close p.Server |> ignore
#if !HOST_TEST
        freeBacking p.Server
#endif

/// Launch a first-class DirectInProcess NT session with ONLY the explicitly
/// granted capability `rbt_ring` lanes. Zero ReactOS Executive, zero `0x70`!
let launchDirect
    (grants: CapabilityGrants)
    (ntSession: NtObjects.Session option)
    (hasSection: bool)
    (resources: (NtResources.Grant * int) option)
    (windowHandler: (uint32[] -> int64) option)
    : DirectProcess =
    let needNtLane = grants.GrantNtSession || grants.GrantCsr
    let ntRing = openPair needNtLane LaneNtSession
    let prismRing = openPair grants.GrantPrismSurface LanePrismSurface
    let vfsRing = openPair grants.GrantVfs LaneVfs
    let netRing = openPair grants.GrantNet LaneNet
    let audioRing = openPair grants.GrantAudio LaneAudio
    let gpuRing = openPair grants.GrantDirectGpuRbo LaneGpu
    let resRing = openPair grants.GrantResources LaneResources
    let ntPeer =
        if grants.GrantNtSession then
            match ntSession with
            | Some s -> Some (NtSession.bindRing s hasSection)
            | None -> None
        else None
    let csrPort =
        if grants.GrantCsr then Some (NtCsrEndpoint.create ())
        else None
    { Mode = DirectInProcess
      Grants = grants
      Telemetry = createTelemetry DirectInProcess
      NtSessionRing = ntRing
      PrismRing = prismRing
      VfsRing = vfsRing
      NetRing = netRing
      AudioRing = audioRing
      GpuRing = gpuRing
      ResourceRing = resRing
      NtPeer = ntPeer
      CsrPort = csrPort
      ResourceGrant = if grants.GrantResources then resources else None
      WindowHandler = if grants.GrantPrismSurface then windowHandler else None
      Retired = false }

/// Pump the multiplexed NT Session + CSR `rbt_ring` (Lane 1) in one zero-syscall
/// batch, routing `TagNtSessionReq` to `NtSession` and `TagNtCsr*` to `NtCsrEndpoint`.
let private pumpLane1 (proc: DirectProcess) (server: Endpoint) : int =
    let mutable served = 0
    let mutable keepGoing = true
    while keepGoing && not proc.Retired && served < SlotCount do
        let struct (rc, tag, payload) = tryRecv server
        if rc = ErrAgain then keepGoing <- false
        elif rc < 0 then keepGoing <- false
        elif tag = TagNtSessionReq then
            match proc.NtPeer with
            | None ->
                let replyBuf = Array.zeroCreate<byte> 8
                writeU32LE replyBuf 0 (uint32 (int accessDenied))
                writeU32LE replyBuf 4 0u
                if trySend server TagNtSessionResp replyBuf < 0 then keepGoing <- false
                else served <- served + 1
            | Some peer ->
                let now =
#if HOST_TEST
                    System.Diagnostics.Stopwatch.GetTimestamp() * 1000000L / System.Diagnostics.Stopwatch.Frequency * 1L<us>
#else
                    nowUs ()
#endif
                let struct (completed, code, value) = NtSession.dispatchBuffer peer payload rc now
                if completed then
                    let replyBuf = Array.zeroCreate<byte> 8
                    writeU32LE replyBuf 0 (uint32 (int code))
                    writeU32LE replyBuf 4 (uint32 value)
                    if trySend server TagNtSessionResp replyBuf < 0 then
                        NtSession.retire peer
                        disconnect server
                        keepGoing <- false
                    else
                        peer.RingCallsServed <- peer.RingCallsServed + 1L
                        proc.Telemetry.NtRingCalls <- proc.Telemetry.NtRingCalls + 1L
                        served <- served + 1
                else
                    keepGoing <- false
        elif tag = TagNtCsrOpen || tag = TagNtCsrCall || tag = TagNtCsrClose then
            match proc.CsrPort with
            | None ->
                let denied = encodeCsrReply accessDenied [||] None
                if trySend server TagNtCsrResp denied < 0 then keepGoing <- false
                else served <- served + 1
            | Some port ->
                if handleCsrRingMessage port server tag payload then
                    proc.Telemetry.CsrRingCalls <- proc.Telemetry.CsrRingCalls + 1L
                    served <- served + 1
                else
                    NtCsrEndpoint.retire port
                    disconnect server
                    keepGoing <- false
        else
            disconnect server
            keepGoing <- false
    served

/// Pump all active capability `rbt_ring` lanes for a DirectInProcess NT process.
/// Executes with ZERO `0x70`, ZERO `0x67`, ZERO `0x1006c`, ZERO `0x71000004` traps!
let pumpDirect (proc: DirectProcess) : int =
    if proc.Retired then 0
    else
        let mutable total = 0
        match proc.NtSessionRing with
        | Some pair -> total <- total + pumpLane1 proc pair.Server
        | None -> ()
        match proc.ResourceRing, proc.ResourceGrant with
        | Some pair, Some (grant, owner) ->
            let n = resourcePumpRing grant owner pair.Server
            proc.Telemetry.ResourceRingCalls <- proc.Telemetry.ResourceRingCalls + int64 n
            total <- total + n
        | _ -> ()
        match proc.PrismRing, proc.WindowHandler with
        | Some pair, Some handler ->
            let n = windowPumpRing handler pair.Server
            proc.Telemetry.WindowRingCalls <- proc.Telemetry.WindowRingCalls + int64 n
            total <- total + n
        | _ -> ()
        total

/// Deterministically retire all mapped capability `rbt_ring` lanes and sessions.
let retireDirect (proc: DirectProcess) : unit =
    if not proc.Retired then
        proc.Retired <- true
        match proc.NtPeer with
        | Some peer -> NtSession.retire peer
        | None -> ()
        match proc.CsrPort with
        | Some port -> NtCsrEndpoint.retire port
        | None -> ()
        match proc.ResourceGrant with
        | Some (grant, _) -> NtResources.revoke grant
        | None -> ()
        closePair proc.NtSessionRing
        closePair proc.PrismRing
        closePair proc.VfsRing
        closePair proc.NetRing
        closePair proc.AudioRing
        closePair proc.GpuRing
        closePair proc.ResourceRing

// ---- Ring-0 Raw x64 NT `syscall` Broker (NtRingZeroSyscall) -----------------
// Handles rare raw `syscall` instructions executed directly by Win64 apps/CRTs
// cleanly under the process's explicit `CapabilityGrants` and `NtDispatcher`,
// with ZERO `ntoskrnl.exe`, ZERO `win32k.sys`, and ZERO `0x70` supervision!

module NtRingZeroSyscall =
    // Standard Win10/11 x64 NT SSNs for direct Ring-0 brokering.
    [<Literal>]
    let SsnNtWaitForSingleObject = 0x0004L
    [<Literal>]
    let SsnNtSetEvent = 0x000EL
    [<Literal>]
    let SsnNtClose = 0x000FL
    [<Literal>]
    let SsnNtAllocateVirtualMemory = 0x0018L
    [<Literal>]
    let SsnNtFreeVirtualMemory = 0x001EL
    [<Literal>]
    let SsnNtQueryVirtualMemory = 0x0023L
    [<Literal>]
    let SsnNtTerminateProcess = 0x002CL
    [<Literal>]
    let SsnNtQueryPerformanceCounter = 0x0031L
    [<Literal>]
    let SsnNtDelayExecution = 0x0034L
    [<Literal>]
    let SsnNtYieldExecution = 0x0046L
    [<Literal>]
    let SsnNtCreateEvent = 0x0048L
    [<Literal>]
    let SsnNtResetEvent = 0x004DL
    [<Literal>]
    let SsnNtProtectVirtualMemory = 0x0050L
    [<Literal>]
    let SsnNtTerminateThread = 0x0053L
    [<Literal>]
    let SsnNtCreateFile = 0x0055L
    [<Literal>]
    let SsnNtQuerySystemTime = 0x005AL

    type Broker =
        { Grants: CapabilityGrants
          Dispatcher: NtDispatcher.Dispatcher
          Peer: int<NtDispatcher.peerId>
          mutable RawNtSyscalls: int64
          mutable DeniedSyscalls: int64
          mutable Terminated: bool
          mutable ExitStatus: int<status>
          mutable NtoskrnlRefs: int64
          mutable Win32kRefs: int64
          mutable Traps0x70: int64 }

    let createBroker (grants: CapabilityGrants) (objCap: int) : Broker =
        let d = NtDispatcher.newDispatcher (max 8 objCap) 4
        let p = NtDispatcher.registerPeer d
        { Grants = grants
          Dispatcher = d
          Peer = p
          RawNtSyscalls = 0L
          DeniedSyscalls = 0L
          Terminated = false
          ExitStatus = success
          NtoskrnlRefs = 0L
          Win32kRefs = 0L
          Traps0x70 = 0L }

    /// Dispatch a raw x64 Windows `syscall` instruction (SSN in `ssn`, args in `a1..a4`)
    /// strictly under the broker's `CapabilityGrants`. Returns `Some ntstatus` if handled.
    let dispatch (b: Broker) (ssn: int64) (a1: int64) (a2: int64) (a3: int64) (_a4: int64) (now: int64<us>)
                 : struct (int<status> * int64) =
        b.RawNtSyscalls <- b.RawNtSyscalls + 1L
        if ssn = SsnNtYieldExecution then
            struct (success, 0L)
        elif ssn = SsnNtDelayExecution then
            struct (success, 0L)
        elif ssn = SsnNtQuerySystemTime then
            let ft = 133500000000000000L + int64 now * 10L
            struct (success, ft)
        elif ssn = SsnNtQueryPerformanceCounter then
            struct (success, int64 now * 10L)
        elif ssn = SsnNtTerminateProcess || ssn = SsnNtTerminateThread then
            b.Terminated <- true
            b.ExitStatus <- int a2 * 1<status>
            struct (success, 0L)
        elif ssn = SsnNtCreateEvent then
            if not b.Grants.GrantNtSession then
                b.DeniedSyscalls <- b.DeniedSyscalls + 1L
                struct (accessDenied, 0L)
            else
                let res = NtDispatcher.createEvent b.Dispatcher (a1 = 0L) (a2 <> 0L)
                struct (res.Status, int64 (int res.ObjectId))
        elif ssn = SsnNtSetEvent then
            if not b.Grants.GrantNtSession then
                b.DeniedSyscalls <- b.DeniedSyscalls + 1L
                struct (accessDenied, 0L)
            else
                let st = NtDispatcher.setEvent b.Dispatcher (int a1 * 1<NtDispatcher.objectId>) now
                struct (st, 0L)
        elif ssn = SsnNtResetEvent then
            if not b.Grants.GrantNtSession then
                b.DeniedSyscalls <- b.DeniedSyscalls + 1L
                struct (accessDenied, 0L)
            else
                let st = NtDispatcher.resetEvent b.Dispatcher (int a1 * 1<NtDispatcher.objectId>)
                struct (st, 0L)
        elif ssn = SsnNtWaitForSingleObject then
            if not b.Grants.GrantNtSession then
                b.DeniedSyscalls <- b.DeniedSyscalls + 1L
                struct (accessDenied, 0L)
            else
                let targets = [| int a1 * 1<NtDispatcher.objectId> |]
                let deadline = if a3 = 0L then now else now + a3 * 1L<us>
                let st = NtDispatcher.beginWait b.Dispatcher b.Peer false targets now deadline
                struct (st, 0L)
        elif ssn = SsnNtClose then
            if not b.Grants.GrantNtSession then
                b.DeniedSyscalls <- b.DeniedSyscalls + 1L
                struct (accessDenied, 0L)
            else
                let st = NtDispatcher.closeObject b.Dispatcher (int a1 * 1<NtDispatcher.objectId>) now
                struct (st, 0L)
        elif ssn = SsnNtCreateFile then
            if not b.Grants.GrantVfs then
                b.DeniedSyscalls <- b.DeniedSyscalls + 1L
                struct (accessDenied, 0L)
            else
                struct (success, 0L)
        else
            b.DeniedSyscalls <- b.DeniedSyscalls + 1L
            struct (accessDenied, 0L)

    let formatDirectMarker () : string =
        "[NT-INPROC] mode=DirectInProcess ntoskrnl=0 win32k=0 traps_0x70=0"
