/// Pure-F# Windows Winsock 2 (ws2_32.dll) provider inside rbt_nt.dll.
///
/// Architecture:
/// - Zero C production code: all 93 ws2_32.dll exports are UnmanagedCallersOnly F#
///   functions in rbt_nt.dll, published behind a code-free ws2_32.dll PE forwarder facade.
/// - Absorbs user/win/winsock/Provider.fs directly: eliminates ReactOS ws2_32.dll,
///   ws2help.dll, rbttcp.dll, provider.c, and registry.c's WinSock2\Protocol_Catalog9 hack.
/// - Bulk caller send/recv/WSASend/WSARecv buffers NEVER enter rbt_nt.dll's moving F# GC heap:
///   caller raw native pointers are passed directly to the capability-enforced transport
///   (RbtTcpCall / injectable transport hook) in MaxTransfer (1460 B) chunks.
/// - Thread-local WSAGetLastError / WSASetLastError alias kernel32!GetLastError / SetLastError.
/// - Fail-closed by default: rejects raw sockets, UDP, IPv6, ambient DNS lookups, and
///   ungranted peers (WSAEACCES when no transport grant permits the destination).
module NtWs2_32

open System.Runtime.InteropServices

type CompilerIntrinsicAttribute(name: string) =
    inherit System.Attribute()

// ---- raw memory & hook intrinsics -------------------------------------------

[<CompilerIntrinsic("ptr_read8")>]
let private ptrRead8 (addr: int64) : int = failwith "intrinsic"

[<CompilerIntrinsic("ptr_read16")>]
let private ptrRead16 (addr: int64) : int = failwith "intrinsic"

[<CompilerIntrinsic("ptr_read32")>]
let private ptrRead32 (addr: int64) : int = failwith "intrinsic"

[<CompilerIntrinsic("ptr_read64")>]
let private ptrRead64 (addr: int64) : int64 = failwith "intrinsic"

[<CompilerIntrinsic("ptr_write8")>]
let private ptrWrite8 (addr: int64) (value: int) : unit = failwith "intrinsic"

[<CompilerIntrinsic("ptr_write16")>]
let private ptrWrite16 (addr: int64) (value: int) : unit = failwith "intrinsic"

[<CompilerIntrinsic("ptr_write32")>]
let private ptrWrite32 (addr: int64) (value: int) : unit = failwith "intrinsic"

[<CompilerIntrinsic("ptr_write64")>]
let private ptrWrite64 (addr: int64) (value: int64) : unit = failwith "intrinsic"

[<CompilerIntrinsic("call_raw4")>]
let private callRaw4 (fn: int64) (a: int64) (b: int64) (c: int64) (d: int64) : int64 = failwith "intrinsic"

let mutable private tcpHookFn : int64 = 0L

// ---- kernel32 Win32 primitives ----------------------------------------------

[<CompilerIntrinsic("win64:GetProcessHeap")>]
let private winGetProcessHeap () : int64 = failwith "intrinsic"

[<CompilerIntrinsic("win64:HeapAlloc")>]
let private winHeapAlloc (heap: int64) (flags: int64) (bytes: int64) : int64 = failwith "intrinsic"

[<CompilerIntrinsic("win64:HeapFree")>]
let private winHeapFree (heap: int64) (flags: int64) (ptr: int64) : int64 = failwith "intrinsic"

[<CompilerIntrinsic("win64:GetLastError")>]
let private winGetLastError () : int64 = failwith "intrinsic"

[<CompilerIntrinsic("win64:SetLastError")>]
let private winSetLastError (err: int64) : unit = failwith "intrinsic"

[<CompilerIntrinsic("win64:GetTickCount")>]
let private winGetTickCount () : int64 = failwith "intrinsic"

[<CompilerIntrinsic("win64:CreateEventW")>]
let private winCreateEventW (sa: int64) (manualReset: int64) (initialState: int64) (name: int64) : int64 = failwith "intrinsic"

[<CompilerIntrinsic("win64:SetEvent")>]
let private winSetEvent (h: int64) : int64 = failwith "intrinsic"

[<CompilerIntrinsic("win64:ResetEvent")>]
let private winResetEvent (h: int64) : int64 = failwith "intrinsic"

[<CompilerIntrinsic("win64:CloseHandle")>]
let private winCloseHandle (h: int64) : int64 = failwith "intrinsic"

[<CompilerIntrinsic("win64:WaitForSingleObject")>]
let private winWaitForSingleObject (h: int64) (ms: int64) : int64 = failwith "intrinsic"

[<CompilerIntrinsic("win64:WaitForMultipleObjectsEx")>]
let private winWaitForMultipleObjectsEx (count: int64) (handles: int64) (waitAll: int64) (ms: int64) (alertable: int64) : int64 = failwith "intrinsic"

// ---- constants --------------------------------------------------------------

[<Literal>]
let private Low32 = 0xFFFFFFFFL
[<Literal>]
let private HeapZeroMemory = 0x00000008L
[<Literal>]
let private SocketError = -1L
[<Literal>]
let private InvalidSocket = -1L
[<Literal>]
let private MaxInt = 0x7FFFFFFFL

// Transport ops (TcpGrant.fs / RbtTcpCall 0x71000003 contract)
[<Literal>]
let private OpConnect = 1L
[<Literal>]
let private OpSend = 2L
[<Literal>]
let private OpRecv = 3L
[<Literal>]
let private OpPoll = 4L
[<Literal>]
let private OpClose = 5L
[<Literal>]
let private MaxTransfer = 1460L

[<Literal>]
let private PollBitRead = 1L
[<Literal>]
let private PollBitWrite = 4L
[<Literal>]
let private PollBitEnded = 48L // PollHangup (16) | PollInvalid (32)

// WSA error codes (positive)
[<Literal>]
let private WsaNotEnoughMemory = 8L
[<Literal>]
let private WsaEIntr = 10004L
[<Literal>]
let private WsaEAcces = 10013L
[<Literal>]
let private WsaEFault = 10014L
[<Literal>]
let private WsaEInval = 10022L
[<Literal>]
let private WsaEMFile = 10024L
[<Literal>]
let private WsaEWouldBlock = 10035L
[<Literal>]
let private WsaEInProgress = 10036L
[<Literal>]
let private WsaEAlready = 10037L
[<Literal>]
let private WsaENotSock = 10038L
[<Literal>]
let private WsaENoProtoOpt = 10042L
[<Literal>]
let private WsaEProtoNoSupport = 10043L
[<Literal>]
let private WsaESocktNoSupport = 10044L
[<Literal>]
let private WsaEOpNotSupp = 10045L
[<Literal>]
let private WsaEAfNoSupport = 10047L
[<Literal>]
let private WsaEAddrNotAvail = 10049L
[<Literal>]
let private WsaENoBufs = 10055L
[<Literal>]
let private WsaEIsConn = 10056L
[<Literal>]
let private WsaENotConn = 10057L
[<Literal>]
let private WsaEShutdown = 10058L
[<Literal>]
let private WsaETimedOut = 10060L
[<Literal>]
let private WsaVerNotSupported = 10092L
[<Literal>]
let private WsaNotInitialised = 10093L
[<Literal>]
let private WsaSyscallFailure = 10107L
[<Literal>]
let private WsaTypeNotFound = 10109L
[<Literal>]
let private WsaHostNotFound = 11001L
[<Literal>]
let private WsaNoData = 11004L

// Protocol / socket constants
[<Literal>]
let private AfUnspec = 0L
[<Literal>]
let private AfInet = 2L
[<Literal>]
let private SockStream = 1L
[<Literal>]
let private IpProtoTcp = 6L
[<Literal>]
let private SolSocket = 0xFFFFL
[<Literal>]
let private SoKeepAlive = 0x0008L
[<Literal>]
let private SoSndTimeo = 0x1005L
[<Literal>]
let private SoRcvTimeo = 0x1006L
[<Literal>]
let private SoError = 0x1007L
[<Literal>]
let private SoType = 0x1008L
[<Literal>]
let private SoProtocolInfoA = 0x2004L
[<Literal>]
let private SoProtocolInfoW = 0x2005L
[<Literal>]
let private TcpNoDelay = 1L
[<Literal>]
let private FionBio = 0x8004667EL
[<Literal>]
let private FionRead = 0x4004667FL
[<Literal>]
let private CatalogEntryId = 1001L
[<Literal>]
let private ProtoInfoABytes = 372L
[<Literal>]
let private ProtoInfoWBytes = 628L

// WSAPoll flags (Win64)
[<Literal>]
let private PollRdNorm = 0x0100L
[<Literal>]
let private PollRdBand = 0x0200L
[<Literal>]
let private PollIn = 0x0300L
[<Literal>]
let private PollWrNorm = 0x0010L
[<Literal>]
let private PollOut = 0x0010L
[<Literal>]
let private PollErr = 0x0001L
[<Literal>]
let private PollHup = 0x0002L
[<Literal>]
let private PollNval = 0x0004L

// getaddrinfo / getnameinfo flags
[<Literal>]
let private AiPassive = 0x00000001L
[<Literal>]
let private AiCanonName = 0x00000002L
[<Literal>]
let private AiNumericServ = 0x00000008L
[<Literal>]
let private NiNameReqd = 0x04L

// Socket states & flags
[<Literal>]
let private StateIdle = 0
[<Literal>]
let private StateConnecting = 1
[<Literal>]
let private StateConnected = 2
[<Literal>]
let private StateFailed = 3

[<Literal>]
let private FlagClosing = 1
[<Literal>]
let private FlagNonBlocking = 2
[<Literal>]
let private FlagShutRecv = 4
[<Literal>]
let private FlagShutSend = 8
[<Literal>]
let private FlagRetired = 16
[<Literal>]
let private FlagNoDelay = 32
[<Literal>]
let private FlagKeepAlive = 64

[<Literal>]
let private SlotCount = 64
[<Literal>]
let private MaxBuffers = 1024L
[<Literal>]
let private DefaultWaitMs = 120000L

// ---- low-level memory & scalar helpers --------------------------------------

let private u32 (v: int64) : int64 = v &&& Low32
let private s32 (v: int64) : int64 = ((v &&& Low32) ^^^ 0x80000000L) - 0x80000000L
let private u16 (v: int64) : int64 = v &&& 0xFFFFL
let private rdU8 (addr: int64) : int64 = int64 (ptrRead8 addr) &&& 0xFFL
let private rdU16 (addr: int64) : int64 = int64 (ptrRead16 addr) &&& 0xFFFFL
let private rdU32 (addr: int64) : int64 = int64 (ptrRead32 addr) &&& Low32
let private rdS32 (addr: int64) : int64 = s32 (int64 (ptrRead32 addr))

let private zeroMem (addr: int64) (len: int64) : unit =
    let mutable i = 0L
    while i + 8L <= len do
        ptrWrite64 (addr + i) 0L
        i <- i + 8L
    while i < len do
        ptrWrite8 (addr + i) 0
        i <- i + 1L

let private allocNative (bytes: int64) : int64 =
    let h = winGetProcessHeap ()
    if h = 0L then 0L else winHeapAlloc h HeapZeroMemory bytes

let private freeNative (ptr: int64) : unit =
    if ptr <> 0L then
        let h = winGetProcessHeap ()
        if h <> 0L then
            let _ = winHeapFree h 0L ptr
            ()

let private setErr (err: int64) : unit =
    winSetLastError (if err < 0L then -err else err)

let private failSocket (err: int64) : int64 =
    setErr err
    SocketError

let private failHandle (err: int64) : int64 =
    setErr err
    InvalidSocket

let private failNull (err: int64) : int64 =
    setErr err
    0L

let private finishNeg (res: int64) : int64 =
    if res < 0L then failSocket (-res) else res

let private failureCode (res: int64) : int64 =
    if res <= -10004L && res >= -11999L then res else -WsaSyscallFailure

let private ticksNow () : int64 = winGetTickCount () &&& Low32

let private elapsedSince (started: int64) : int64 = (ticksNow () - started) &&& Low32

// ---- static native buffers (lazy non-moving heap, zero GC pressure) ---------

// Static buffer for inet_ntoa (16 B) + getprotobyname/number "tcp" protoent (48 B)
let mutable private staticBufPtr = 0L

let private getStaticBuf () : int64 =
    if staticBufPtr <> 0L then staticBufPtr
    else
        let p = allocNative 64L
        if p = 0L then 0L
        elif staticBufPtr <> 0L then
            freeNative p
            staticBufPtr
        else
            // +0..15: inet_ntoa string
            // +16..39: struct protoent { p_name (+16), p_aliases (+24), p_proto (+32) }
            // +40..47: null alias pointer array
            // +48..55: "tcp\0"
            ptrWrite8 (p + 48L) (int 't')
            ptrWrite8 (p + 49L) (int 'c')
            ptrWrite8 (p + 50L) (int 'p')
            ptrWrite8 (p + 51L) 0
            ptrWrite64 (p + 40L) 0L
            ptrWrite64 (p + 16L) (p + 48L)
            ptrWrite64 (p + 24L) (p + 40L)
            ptrWrite16 (p + 32L) 6
            staticBufPtr <- p
            p

// ---- capability-gated transport seam ----------------------------------------

/// Private rbt_nt.dll hook (not exported on ws2_32.dll): installs the RbtTcpCall
/// transport function `int64 (*fn)(int64 op, void *buf, int64 len, int64 token)`.
/// When unset (0), all connect calls fail closed with -WSAEACCES.
[<UnmanagedCallersOnly(EntryPoint = "rbt_ws2_set_transport_hook")>]
let rbtWs2SetTransportHook (hookFn: int64) : int64 =
    tcpHookFn <- hookFn
    0L

let private rawTcpCall (op: int64) (buf: int64) (len: int64) (token: int64) : int64 =
    let hook = tcpHookFn
    if hook = 0L then -WsaEAcces
    else callRaw4 hook op buf len token

let private closeToken (token: int64) : unit =
    if token > 0L then
        let _ = rawTcpCall OpClose 0L 0L token
        ()

// ---- typed F# socket table on rbt_nt.dll's unified managed heap -------------

type private SocketSlot =
    { SlotIndex: int
      mutable Handle: int64
      mutable Refs: int
      mutable EventHandle: int64
      mutable Token: int64
      mutable Users: int
      mutable State: int
      mutable Flags: int
      mutable ConnectError: int64
      mutable Peer: int64          // low 32 = IPv4 net-order, bits 32..47 = port net-order
      mutable RecvTimeout: int64
      mutable SendTimeout: int64
      mutable RecvError: int64
      mutable SendError: int64 }

let private emptySlot (idx: int) : SocketSlot =
    { SlotIndex = idx; Handle = 0L; Refs = 0; EventHandle = 0L; Token = 0L; Users = 0
      State = StateIdle; Flags = 0; ConnectError = 0L; Peer = 0L
      RecvTimeout = 0L; SendTimeout = 0L; RecvError = 0L; SendError = 0L }

let private slots : SocketSlot[] = Array.init SlotCount emptySlot
let mutable private startupCount = 0
let mutable private nextHandleGen = 0x200L

let private hasFlag (s: SocketSlot) (f: int) : bool = (s.Flags &&& f) <> 0
let private setFlag (s: SocketSlot) (f: int) : unit = s.Flags <- s.Flags ||| f
let private clearFlag (s: SocketSlot) (f: int) : unit = s.Flags <- s.Flags &&& ~~~f

let private takeRetired (s: SocketSlot) : int64 =
    if hasFlag s FlagRetired && s.Users = 0 then
        let tok = s.Token
        s.Token <- 0L
        tok
    else 0L

/// Pin an open socket by handle. Returns None if invalid or closing.
let private pinSlot (handle: int64) : SocketSlot option =
    if handle <= 0L || handle = InvalidSocket then None
    else
        let idx = int (handle &&& 0x3FL)
        let s = slots.[idx]
        if s.Refs > 0 && s.Handle = handle && not (hasFlag s FlagClosing) then
            s.Refs <- s.Refs + 1
            Some s
        else None

let private unpinSlot (s: SocketSlot) : unit =
    s.Refs <- s.Refs - 1
    if s.Refs = 0 then
        let ev = s.EventHandle
        s.Handle <- 0L
        s.EventHandle <- 0L
        s.Token <- 0L
        s.Users <- 0
        s.State <- StateIdle
        s.Flags <- 0
        s.ConnectError <- 0L
        s.Peer <- 0L
        s.RecvTimeout <- 0L
        s.SendTimeout <- 0L
        s.RecvError <- 0L
        s.SendError <- 0L
        if ev <> 0L then
            let _ = winCloseHandle ev
            ()

let private closePinned (s: SocketSlot) : int64 =
    if hasFlag s FlagClosing then -WsaENotSock
    else
        setFlag s (FlagClosing ||| FlagRetired)
        s.Refs <- s.Refs - 1
        let tok = takeRetired s
        let ev = s.EventHandle
        if ev <> 0L then
            let _ = winSetEvent ev
            ()
        closeToken tok
        0L

let private callOnSlot (s: SocketSlot) (op: int64) (buf: int64) (len: int64) : int64 =
    let tok = if hasFlag s FlagRetired then 0L else s.Token
    if tok <= 0L then -WsaENotConn
    else
        s.Users <- s.Users + 1
        let res = rawTcpCall op buf len tok
        s.Users <- s.Users - 1
        let retired = takeRetired s
        closeToken retired
        res

let private checkDir (s: SocketSlot) (shutFlag: int) : int64 =
    if hasFlag s FlagClosing then -WsaEIntr
    elif s.State <> StateConnected then -WsaENotConn
    elif hasFlag s shutFlag then -WsaEShutdown
    else
        let err = if shutFlag = FlagShutRecv then s.RecvError else s.SendError
        if err <> 0L then err else 0L

let private breakOff (s: SocketSlot) (shutFlag: int) (err: int64) : unit =
    if shutFlag = FlagShutRecv && s.RecvError = 0L then s.RecvError <- err
    if s.SendError = 0L then s.SendError <- err

let private pauseSlot (s: SocketSlot) (shutFlag: int) (started: int64) (limit: int64) : int64 =
    let waited = elapsedSince started
    if waited >= limit then -WsaETimedOut
    else
        let step = if waited < 20L then 1L elif waited < 200L then 4L else 10L
        let left = limit - waited
        let waitMs = if step < left then step else left
        let ev = s.EventHandle
        if ev <> 0L then
            let _ = winWaitForSingleObject ev waitMs
            ()
        checkDir s shutFlag

// ---- string / IPv4 / port parsing & formatting (zero GC allocation) ---------

let private writeAsciiZ (dst: int64) (maxBytes: int64) (text: string) : unit =
    let n = text.Length
    let limit = if int64 n < maxBytes - 1L then n else int (maxBytes - 1L)
    let mutable i = 0
    while i < limit do
        ptrWrite8 (dst + int64 i) (int text.[i])
        i <- i + 1
    ptrWrite8 (dst + int64 limit) 0

let private writeWideZ (dst: int64) (maxChars: int64) (text: string) : unit =
    let n = text.Length
    let limit = if int64 n < maxChars - 1L then n else int (maxChars - 1L)
    let mutable i = 0
    while i < limit do
        ptrWrite16 (dst + int64 (i * 2)) (int text.[i])
        i <- i + 1
    ptrWrite16 (dst + int64 (limit * 2)) 0

let private asciiEqIgnoreCase (ptr: int64) (target: string) : bool =
    if ptr = 0L then false
    else
        let n = target.Length
        let mutable i = 0
        let mutable ok = true
        while ok && i < n do
            let c = int (rdU8 (ptr + int64 i))
            let cu = if c >= 97 && c <= 122 then c - 32 else c
            let t = int target.[i]
            let tu = if t >= 97 && t <= 122 then t - 32 else t
            if cu <> tu then ok <- false
            i <- i + 1
        ok && rdU8 (ptr + int64 n) = 0L

let private wideEqIgnoreCase (ptr: int64) (target: string) : bool =
    if ptr = 0L then false
    else
        let n = target.Length
        let mutable i = 0
        let mutable ok = true
        while ok && i < n do
            let c = int (rdU16 (ptr + int64 (i * 2)))
            let cu = if c >= 97 && c <= 122 then c - 32 else c
            let t = int target.[i]
            let tu = if t >= 97 && t <= 122 then t - 32 else t
            if cu <> tu then ok <- false
            i <- i + 1
        ok && rdU16 (ptr + int64 (n * 2)) = 0L

/// Read a decimal integer from ASCII (stride=1) or UTF-16LE (stride=2).
/// Returns value ||| (digits <<< 32), or -1L on failure.
let private readDec (ptr: int64) (stride: int64) (at: int64) (maxDigits: int64) (maxVal: int64) : int64 =
    let rd i = if stride = 1L then rdU8 (ptr + i) else rdU16 (ptr + i * 2L)
    let mutable value = 0L
    let mutable count = 0L
    let mutable c = rd at
    while count <= maxDigits && c >= 0x30L && c <= 0x39L do
        value <- value * 10L + (c - 0x30L)
        count <- count + 1L
        c <- rd (at + count)
    if count = 0L || count > maxDigits || value > maxVal then -1L
    else value ||| (count <<< 32)

/// Parse strict dotted-quad IPv4 ("a.b.c.d") from ASCII (stride=1) or UTF-16LE (stride=2).
/// Returns network-order 32-bit IPv4 (0..0xFFFFFFFFL), or -1L if invalid.
/// If allowPort is true, also parses optional ":port" -> returns ip ||| (hostPort <<< 32) ||| (1L <<< 48) on ok, -1L on error.
let private parseIpv4 (ptr: int64) (stride: int64) (allowPort: bool) : int64 =
    if ptr = 0L then -1L
    else
        let rd i = if stride = 1L then rdU8 (ptr + i) else rdU16 (ptr + i * 2L)
        let mutable ok = true
        let mutable at = 0L
        let mutable part = 0L
        let mutable ip = 0L
        while ok && part < 4L do
            if part > 0L then
                if rd at <> 0x2EL then ok <- false
                at <- at + 1L
            if ok then
                let r = readDec ptr stride at 3L 255L
                if r < 0L then ok <- false
                else
                    let digits = r >>> 32
                    let v = r &&& 0xFFL
                    // Reject leading zeros on multi-digit octets for strict inet_pton compliance
                    if digits > 1L && rd at = 0x30L then ok <- false
                    else
                        ip <- ip ||| (v <<< int (part * 8L))
                        at <- at + digits
            part <- part + 1L
        let mutable port = 0L
        if ok && allowPort && rd at = 0x3AL then
            let r = readDec ptr stride (at + 1L) 5L 65535L
            if r < 0L then ok <- false
            else
                port <- r &&& 0xFFFFL
                at <- at + 1L + (r >>> 32)
        if not ok || rd at <> 0L then -1L
        elif allowPort then ip ||| (port <<< 32) ||| (1L <<< 48)
        else ip

/// Write decimal uint into ASCII (stride=1) or UTF-16LE (stride=2) buffer, returning new char index.
let private putDec (buf: int64) (stride: int64) (start: int64) (value: int64) : int64 =
    let wr i ch =
        if stride = 1L then ptrWrite8 (buf + i) ch
        else ptrWrite16 (buf + i * 2L) ch
    let mutable finish = start + 1L
    let mutable rest = value / 10L
    while rest > 0L do
        finish <- finish + 1L
        rest <- rest / 10L
    let mutable at = finish
    rest <- value
    while at > start do
        at <- at - 1L
        wr at (0x30 + int (rest % 10L))
        rest <- rest / 10L
    finish

/// Format network-order 32-bit IPv4 + optional host-order port (if port > 0) into buffer.
/// Returns char count INCLUDING NUL terminator, or -1L if buffer too small.
let private formatIpv4 (ipNet: int64) (portHost: int64) (buf: int64) (maxChars: int64) (stride: int64) : int64 =
    let wr i ch =
        if stride = 1L then ptrWrite8 (buf + i) ch
        else ptrWrite16 (buf + i * 2L) ch
    // Compute exact length first
    let decLen v =
        if v >= 10000L then 5L elif v >= 1000L then 4L elif v >= 100L then 3L elif v >= 10L then 2L else 1L
    let b0 = ipNet &&& 0xFFL
    let b1 = (ipNet >>> 8) &&& 0xFFL
    let b2 = (ipNet >>> 16) &&& 0xFFL
    let b3 = (ipNet >>> 24) &&& 0xFFL
    let baseLen = decLen b0 + 1L + decLen b1 + 1L + decLen b2 + 1L + decLen b3
    let total = baseLen + (if portHost > 0L then 1L + decLen portHost else 0L) + 1L
    if buf = 0L || maxChars < total then -total
    else
        let mutable at = putDec buf stride 0L b0
        wr at 0x2E; at <- putDec buf stride (at + 1L) b1
        wr at 0x2E; at <- putDec buf stride (at + 1L) b2
        wr at 0x2E; at <- putDec buf stride (at + 1L) b3
        if portHost > 0L then
            wr at 0x3A; at <- putDec buf stride (at + 1L) portHost
        wr at 0
        total

let private writeSockaddrIn (dst: int64) (ipNet: int64) (portNet: int64) : unit =
    ptrWrite16 dst 2
    ptrWrite16 (dst + 2L) (int (portNet &&& 0xFFFFL))
    ptrWrite32 (dst + 4L) (int (ipNet &&& Low32))
    ptrWrite64 (dst + 8L) 0L

let private fillProtocolInfo (dst: int64) (wide: bool) : unit =
    let total = if wide then ProtoInfoWBytes else ProtoInfoABytes
    zeroMem dst total
    ptrWrite32 dst 6                           // XP1_GUARANTEED_DELIVERY | XP1_GUARANTEED_ORDER
    ptrWrite32 (dst + 16L) 8                   // PFL_MATCHES_PROTOCOL_ZERO
    // GUID {7c1d5e92-3b0f-4a68-9d47-52b1c0e8f6a3}
    ptrWrite32 (dst + 20L) 0x7c1d5e92
    ptrWrite16 (dst + 24L) 0x3b0f
    ptrWrite16 (dst + 26L) 0x4a68
    ptrWrite64 (dst + 28L) 0xa3f6e8c0b152479dL
    ptrWrite32 (dst + 36L) (int CatalogEntryId)
    ptrWrite32 (dst + 40L) 1                   // BASE_PROTOCOL
    ptrWrite32 (dst + 72L) 2                   // iVersion
    ptrWrite32 (dst + 76L) 2                   // AF_INET
    ptrWrite32 (dst + 80L) 16                  // iMaxSockAddr
    ptrWrite32 (dst + 84L) 16                  // iMinSockAddr
    ptrWrite32 (dst + 88L) 1                   // SOCK_STREAM
    ptrWrite32 (dst + 92L) 6                   // IPPROTO_TCP
    if wide then writeWideZ (dst + 116L) 256L "RBT TCP/IPv4"
    else writeAsciiZ (dst + 116L) 256L "RBT TCP/IPv4"

// ---- byte-order helpers -----------------------------------------------------

let private swap16 (v: int64) : int64 =
    let x = v &&& 0xFFFFL
    ((x &&& 0xFFL) <<< 8) ||| (x >>> 8)

let private swap32 (v: int64) : int64 =
    let x = v &&& Low32
    ((x &&& 0xFFL) <<< 24)
    ||| ((x &&& 0xFF00L) <<< 8)
    ||| ((x >>> 8) &&& 0xFF00L)
    ||| (x >>> 24)

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_htons")>]
let wsHtons (v: int64) : int64 = swap16 v

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_ntohs")>]
let wsNtohs (v: int64) : int64 = swap16 v

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_htonl")>]
let wsHtonl (v: int64) : int64 = swap32 v

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_ntohl")>]
let wsNtohl (v: int64) : int64 = swap32 v

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_WSAHtons")>]
let wsaHtons (s: int64) (hostshort: int64) (lpnetshort: int64) : int64 =
    if startupCount = 0 then failSocket WsaNotInitialised
    elif lpnetshort = 0L then failSocket WsaEFault
    else
        match pinSlot s with
        | None -> failSocket WsaENotSock
        | Some slot ->
            unpinSlot slot
            ptrWrite16 lpnetshort (int (swap16 hostshort))
            0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_WSANtohs")>]
let wsaNtohs (s: int64) (netshort: int64) (lphostshort: int64) : int64 =
    wsaHtons s netshort lphostshort

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_WSAHtonl")>]
let wsaHtonl (s: int64) (hostlong: int64) (lpnetlong: int64) : int64 =
    if startupCount = 0 then failSocket WsaNotInitialised
    elif lpnetlong = 0L then failSocket WsaEFault
    else
        match pinSlot s with
        | None -> failSocket WsaENotSock
        | Some slot ->
            unpinSlot slot
            ptrWrite32 lpnetlong (int (swap32 hostlong))
            0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_WSANtohl")>]
let wsaNtohl (s: int64) (netlong: int64) (lphostlong: int64) : int64 =
    wsaHtonl s netlong lphostlong

// ---- error & lifecycle exports ----------------------------------------------

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_WSAGetLastError")>]
let wsaGetLastError () : int64 = winGetLastError () &&& Low32

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_WSASetLastError")>]
let wsaSetLastError (err: int64) : int64 =
    winSetLastError (u32 err)
    0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_WSAStartup")>]
let wsaStartup (wVersionRequested: int64) (lpWSAData: int64) : int64 =
    if lpWSAData = 0L then WsaEFault
    else
        let reqMajor = wVersionRequested &&& 0xFFL
        let reqMinor = (wVersionRequested >>> 8) &&& 0xFFL
        if reqMajor < 1L then WsaVerNotSupported
        else
            let negVer =
                if reqMajor > 2L then 0x0202L
                elif reqMajor = 2L then
                    let m = if reqMinor > 2L then 2L else reqMinor
                    (m <<< 8) ||| 2L
                elif reqMinor >= 1L then 0x0101L
                else 0x0001L
            zeroMem lpWSAData 408L
            ptrWrite16 lpWSAData (int negVer)
            ptrWrite16 (lpWSAData + 2L) 0x0202
            ptrWrite16 (lpWSAData + 4L) SlotCount
            ptrWrite16 (lpWSAData + 6L) 0
            ptrWrite64 (lpWSAData + 8L) 0L
            writeAsciiZ (lpWSAData + 16L) 257L "RBT Winsock 2.2"
            writeAsciiZ (lpWSAData + 273L) 129L "Running"
            startupCount <- startupCount + 1
            0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_WSACleanup")>]
let wsaCleanup () : int64 =
    if startupCount = 0 then failSocket WsaNotInitialised
    else
        startupCount <- startupCount - 1
        if startupCount = 0 then
            let mutable i = 0
            while i < SlotCount do
                let s = slots.[i]
                if s.Refs > 0 && not (hasFlag s FlagClosing) then
                    s.Refs <- s.Refs + 1
                    let _ = closePinned s
                    unpinSlot s
                i <- i + 1
        0L

// ---- socket creation, close & shutdown --------------------------------------

let private createSocketCore (af: int64) (sockType: int64) (protocol: int64) (lpProtocolInfo: int64) (flags: int64) : int64 =
    if startupCount = 0 then failHandle WsaNotInitialised
    else
        let family =
            let f = s32 af
            if f = 0L || f = -1L then
                if lpProtocolInfo <> 0L then rdS32 (lpProtocolInfo + 76L) else AfInet
            else f
        let kind =
            let t = s32 sockType
            if t = 0L || t = -1L then
                if lpProtocolInfo <> 0L then rdS32 (lpProtocolInfo + 88L) else SockStream
            else t
        let proto =
            let p = s32 protocol
            if p = 0L || p = -1L then
                if lpProtocolInfo <> 0L then rdS32 (lpProtocolInfo + 92L) else IpProtoTcp
            else p
        if family <> AfInet then failHandle WsaEAfNoSupport
        elif kind <> SockStream then failHandle WsaESocktNoSupport
        elif proto <> IpProtoTcp then failHandle WsaEProtoNoSupport
        elif (u32 flags &&& 0xFFFFFF7EL) <> 0L then failHandle WsaEInval
        else
            let mutable freeIdx = -1
            let mutable i = 0
            while i < SlotCount && freeIdx < 0 do
                if slots.[i].Refs = 0 then freeIdx <- i
                i <- i + 1
            if freeIdx < 0 then failHandle WsaEMFile
            else
                let slot = slots.[freeIdx]
                let gen = nextHandleGen
                nextHandleGen <- gen + 1L
                let handle = (gen <<< 8) ||| int64 freeIdx
                slot.Handle <- handle
                slot.Refs <- 2 // socket's own + our temporary pin
                slot.EventHandle <- 0L
                slot.Token <- 0L
                slot.Users <- 0
                slot.State <- StateIdle
                slot.Flags <- 0
                slot.ConnectError <- 0L
                slot.Peer <- 0L
                slot.RecvTimeout <- 0L
                slot.SendTimeout <- 0L
                slot.RecvError <- 0L
                slot.SendError <- 0L
                let ev = winCreateEventW 0L 1L 0L 0L
                if ev = 0L then
                    let _ = closePinned slot
                    unpinSlot slot
                    failHandle WsaENoBufs
                else
                    slot.EventHandle <- ev
                    let closed = hasFlag slot FlagClosing
                    unpinSlot slot
                    if closed then failHandle WsaNotInitialised else handle

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_socket")>]
let wsSocket (af: int64) (sockType: int64) (protocol: int64) : int64 =
    createSocketCore af sockType protocol 0L 1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_WSASocketA")>]
let wsaSocketA (af: int64) (sockType: int64) (protocol: int64) (lpProtocolInfo: int64) (g: int64) (dwFlags: int64) : int64 =
    if u32 g <> 0L then failHandle WsaEInval
    else createSocketCore af sockType protocol lpProtocolInfo dwFlags

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_WSASocketW")>]
let wsaSocketW (af: int64) (sockType: int64) (protocol: int64) (lpProtocolInfo: int64) (g: int64) (dwFlags: int64) : int64 =
    if u32 g <> 0L then failHandle WsaEInval
    else createSocketCore af sockType protocol lpProtocolInfo dwFlags

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_closesocket")>]
let wsCloseSocket (s: int64) : int64 =
    if startupCount = 0 then failSocket WsaNotInitialised
    else
        match pinSlot s with
        | None -> failSocket WsaENotSock
        | Some slot ->
            let res = closePinned slot
            unpinSlot slot
            finishNeg res

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_shutdown")>]
let wsShutdown (s: int64) (how: int64) : int64 =
    if startupCount = 0 then failSocket WsaNotInitialised
    else
        let h = s32 how
        match pinSlot s with
        | None -> failSocket WsaENotSock
        | Some slot ->
            let res =
                if h < 0L || h > 2L then -WsaEInval
                elif hasFlag slot FlagClosing then -WsaENotSock
                elif slot.State <> StateConnected then -WsaENotConn
                elif h = 1L then -WsaEOpNotSupp
                else
                    setFlag slot (if h = 0L then FlagShutRecv else FlagShutRecv ||| FlagShutSend ||| FlagRetired)
                    0L
            let retired = takeRetired slot
            closeToken retired
            unpinSlot slot
            finishNeg res

// ---- connect ----------------------------------------------------------------

let private connectCore (s: int64) (name: int64) (namelen: int64) (hasExtra: bool) : int64 =
    if startupCount = 0 then failSocket WsaNotInitialised
    else
        match pinSlot s with
        | None -> failSocket WsaENotSock
        | Some slot ->
            let len = s32 namelen
            let res =
                if name = 0L || len < 16L then -WsaEFault
                elif hasExtra then -WsaEOpNotSupp
                elif rdU16 name <> AfInet then -WsaEAfNoSupport
                else
                    let ipNet = rdU32 (name + 4L)
                    let portNet = rdU16 (name + 2L)
                    if ipNet = 0L || portNet = 0L then -WsaEAddrNotAvail
                    elif hasFlag slot FlagClosing then -WsaENotSock
                    elif slot.State = StateConnecting then -WsaEAlready
                    elif slot.State = StateConnected then -WsaEIsConn
                    elif hasFlag slot FlagNonBlocking then -WsaEOpNotSupp
                    else
                        let frame = allocNative 16L
                        if frame = 0L then -WsaENoBufs
                        else
                            ptrWrite32 frame (int ipNet)
                            ptrWrite16 (frame + 4L) (int portNet)
                            let peerPacked = ipNet ||| (portNet <<< 32)
                            slot.State <- StateConnecting
                            slot.ConnectError <- 0L
                            let r = rawTcpCall OpConnect frame 6L 0L
                            freeNative frame
                            let err =
                                if r > 0L then 0L
                                else
                                    let f = failureCode r
                                    if f = -WsaEWouldBlock || f = -WsaEInProgress || f = -WsaEAlready then -WsaENoBufs else f
                            if err = 0L then
                                slot.Token <- r
                                slot.State <- StateConnected
                                slot.Peer <- peerPacked
                            else
                                slot.State <- StateFailed
                                slot.ConnectError <- -err
                            let closed = hasFlag slot FlagClosing
                            let retired = takeRetired slot
                            closeToken retired
                            if closed then -WsaEIntr else err
            unpinSlot slot
            finishNeg res

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_connect")>]
let wsConnect (s: int64) (name: int64) (namelen: int64) : int64 =
    connectCore s name namelen false

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_WSAConnect")>]
let wsaConnect (s: int64) (name: int64) (namelen: int64) (lpCallerData: int64) (lpCalleeData: int64)
               (lpSQOS: int64) (lpGQOS: int64) : int64 =
    connectCore s name namelen (lpCallerData <> 0L || lpCalleeData <> 0L || lpSQOS <> 0L || lpGQOS <> 0L)

// ---- send / recv / WSASend / WSARecv (zero bulk GC heap copies!) ------------

/// Streams directly between caller's raw native pointer `bufPtr` (length `totalLen`) and transport.
let private transferSingle (slot: SocketSlot) (op: int64) (shutFlag: int)
                           (bufPtr: int64) (totalLen: int64) : int64 =
    if totalLen < 0L then -WsaEInval
    elif totalLen > 0L && bufPtr = 0L then -WsaEFault
    else
        let ready = checkDir slot shutFlag
        if ready < 0L || totalLen = 0L then ready
        else
            let own = if op = OpRecv then slot.RecvTimeout else slot.SendTimeout
            let limit = if own = 0L then DefaultWaitMs else own
            let blocking = not (hasFlag slot FlagNonBlocking)
            let mutable started = ticksNow ()
            let mutable moved = 0L
            let mutable err = 0L
            let mutable go = true
            while go && moved < totalLen do
                let left = totalLen - moved
                let want = if left < MaxTransfer then left else MaxTransfer
                let r = callOnSlot slot op (bufPtr + moved) want
                if r > 0L && r <= want then
                    moved <- moved + r
                    started <- ticksNow ()
                    if op = OpRecv && r < want then go <- false
                elif r = 0L && op = OpRecv then go <- false
                elif r = 0L || r = -WsaEWouldBlock then
                    if op = OpRecv && moved > 0L then go <- false
                    elif not blocking then
                        err <- -WsaEWouldBlock
                        go <- false
                    else
                        err <- pauseSlot slot shutFlag started limit
                        if err <> 0L then go <- false
                else
                    err <- checkDir slot shutFlag
                    if err = 0L then
                        err <- failureCode r
                        breakOff slot shutFlag err
                    go <- false
            if moved > 0L then moved else err

/// Streams directly across caller's raw WSABUF array (zero GC copies).
let private transferWsaBufs (slot: SocketSlot) (op: int64) (shutFlag: int)
                            (buffers: int64) (count: int64) : int64 =
    if buffers = 0L then -WsaEFault
    elif count < 1L || count > MaxBuffers then -WsaEInval
    else
        let mutable total = 0L
        let mutable idx = 0L
        while total >= 0L && idx < count do
            let blen = rdU32 (buffers + idx * 16L)
            if blen > 0L && ptrRead64 (buffers + idx * 16L + 8L) = 0L then total <- -WsaEFault
            else
                total <- total + blen
                if total > MaxInt then total <- -WsaEInval
            idx <- idx + 1L
        if total < 0L then total
        else
            let ready = checkDir slot shutFlag
            if ready < 0L || total = 0L then ready
            else
                let own = if op = OpRecv then slot.RecvTimeout else slot.SendTimeout
                let limit = if own = 0L then DefaultWaitMs else own
                let blocking = not (hasFlag slot FlagNonBlocking)
                let mutable started = ticksNow ()
                let mutable moved = 0L
                let mutable err = 0L
                let mutable i = 0L
                let mutable off = 0L
                let mutable go = true
                while go && i < count do
                    let blen = rdU32 (buffers + i * 16L)
                    if off >= blen then
                        i <- i + 1L
                        off <- 0L
                    else
                        let left = blen - off
                        let want = if left < MaxTransfer then left else MaxTransfer
                        let ptr = ptrRead64 (buffers + i * 16L + 8L)
                        let r = callOnSlot slot op (ptr + off) want
                        if r > 0L && r <= want then
                            moved <- moved + r
                            off <- off + r
                            started <- ticksNow ()
                            if op = OpRecv && r < want then go <- false
                        elif r = 0L && op = OpRecv then go <- false
                        elif r = 0L || r = -WsaEWouldBlock then
                            if op = OpRecv && moved > 0L then go <- false
                            elif not blocking then
                                err <- -WsaEWouldBlock
                                go <- false
                            else
                                err <- pauseSlot slot shutFlag started limit
                                if err <> 0L then go <- false
                        else
                            err <- checkDir slot shutFlag
                            if err = 0L then
                                err <- failureCode r
                                breakOff slot shutFlag err
                            go <- false
                if moved > 0L then moved else err

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_send")>]
let wsSend (s: int64) (buf: int64) (len: int64) (flags: int64) : int64 =
    if startupCount = 0 then failSocket WsaNotInitialised
    elif s32 flags <> 0L then failSocket WsaEOpNotSupp
    else
        match pinSlot s with
        | None -> failSocket WsaENotSock
        | Some slot ->
            let r = transferSingle slot OpSend FlagShutSend buf (s32 len)
            unpinSlot slot
            finishNeg r

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_sendto")>]
let wsSendTo (s: int64) (buf: int64) (len: int64) (flags: int64) (_to: int64) (_tolen: int64) : int64 =
    wsSend s buf len flags

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_recv")>]
let wsRecv (s: int64) (buf: int64) (len: int64) (flags: int64) : int64 =
    if startupCount = 0 then failSocket WsaNotInitialised
    elif s32 flags <> 0L then failSocket WsaEOpNotSupp
    else
        match pinSlot s with
        | None -> failSocket WsaENotSock
        | Some slot ->
            let r = transferSingle slot OpRecv FlagShutRecv buf (s32 len)
            unpinSlot slot
            finishNeg r

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_recvfrom")>]
let wsRecvFrom (s: int64) (buf: int64) (len: int64) (flags: int64) (_from: int64) (_fromlen: int64) : int64 =
    wsRecv s buf len flags

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_WSASend")>]
let wsaSend (s: int64) (lpBuffers: int64) (dwBufferCount: int64) (lpNumberOfBytesSent: int64)
            (dwFlags: int64) (lpOverlapped: int64) (lpCompletionRoutine: int64) : int64 =
    if startupCount = 0 then failSocket WsaNotInitialised
    else
        match pinSlot s with
        | None -> failSocket WsaENotSock
        | Some slot ->
            let r =
                if lpOverlapped <> 0L || lpCompletionRoutine <> 0L || u32 dwFlags <> 0L then -WsaEOpNotSupp
                elif lpNumberOfBytesSent = 0L then -WsaEFault
                else
                    let moved = transferWsaBufs slot OpSend FlagShutSend lpBuffers (u32 dwBufferCount)
                    ptrWrite32 lpNumberOfBytesSent (if moved < 0L then 0 else int moved)
                    if moved < 0L then moved else 0L
            unpinSlot slot
            finishNeg r

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_WSASendTo")>]
let wsaSendTo (s: int64) (lpBuffers: int64) (dwBufferCount: int64) (lpNumberOfBytesSent: int64)
              (dwFlags: int64) (_lpTo: int64) (_iToLen: int64) (lpOverlapped: int64) (lpCompletionRoutine: int64) : int64 =
    wsaSend s lpBuffers dwBufferCount lpNumberOfBytesSent dwFlags lpOverlapped lpCompletionRoutine

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_WSARecv")>]
let wsaRecv (s: int64) (lpBuffers: int64) (dwBufferCount: int64) (lpNumberOfBytesRecvd: int64)
            (lpFlags: int64) (lpOverlapped: int64) (lpCompletionRoutine: int64) : int64 =
    if startupCount = 0 then failSocket WsaNotInitialised
    else
        match pinSlot s with
        | None -> failSocket WsaENotSock
        | Some slot ->
            let r =
                if lpOverlapped <> 0L || lpCompletionRoutine <> 0L then -WsaEOpNotSupp
                elif lpNumberOfBytesRecvd = 0L || lpFlags = 0L then -WsaEFault
                elif rdU32 lpFlags <> 0L then -WsaEOpNotSupp
                else
                    let moved = transferWsaBufs slot OpRecv FlagShutRecv lpBuffers (u32 dwBufferCount)
                    ptrWrite32 lpNumberOfBytesRecvd (if moved < 0L then 0 else int moved)
                    if moved < 0L then moved else 0L
            unpinSlot slot
            finishNeg r

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_WSARecvFrom")>]
let wsaRecvFrom (s: int64) (lpBuffers: int64) (dwBufferCount: int64) (lpNumberOfBytesRecvd: int64)
                (lpFlags: int64) (_lpFrom: int64) (_lpFromlen: int64) (lpOverlapped: int64) (lpCompletionRoutine: int64) : int64 =
    wsaRecv s lpBuffers dwBufferCount lpNumberOfBytesRecvd lpFlags lpOverlapped lpCompletionRoutine

// ---- select, __WSAFDIsSet, WSAPoll ------------------------------------------

let private readinessOf (slot: SocketSlot) : int64 =
    let polled = callOnSlot slot OpPoll 0L 0L
    if hasFlag slot FlagClosing then -WsaENotSock
    elif slot.State = StateFailed then 4L
    elif slot.State <> StateConnected then 0L
    else
        let p = if polled = -WsaEWouldBlock then 0L else polled
        let ended = p < 0L || (p &&& PollBitEnded) <> 0L
        let readable = ended || hasFlag slot FlagShutRecv || slot.RecvError <> 0L || (p &&& PollBitRead) <> 0L
        let writable = ended || hasFlag slot FlagShutSend || slot.SendError <> 0L || (p &&& PollBitWrite) <> 0L
        let hupBit = if ended then 8L else 0L
        (if readable then 1L else 0L) ||| (if writable then 2L else 0L) ||| hupBit

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt___WSAFDIsSet")>]
let wsaFdIsSet (fd: int64) (set: int64) : int64 =
    if set = 0L then 0L
    else
        let count = rdU32 set
        let mutable i = 0L
        let mutable found = 0L
        while found = 0L && i < count do
            if ptrRead64 (set + 8L + i * 8L) = fd then found <- 1L
            i <- i + 1L
        found

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_select")>]
let wsSelect (_nfds: int64) (readfds: int64) (writefds: int64) (exceptfds: int64) (timeout: int64) : int64 =
    if startupCount = 0 then failSocket WsaNotInitialised
    else
        let rc = if readfds = 0L then 0L else rdU32 readfds
        let wc = if writefds = 0L then 0L else rdU32 writefds
        let ec = if exceptfds = 0L then 0L else rdU32 exceptfds
        let limit =
            if timeout = 0L then DefaultWaitMs
            else
                let sec = rdS32 timeout
                let usec = rdS32 (timeout + 4L)
                if sec < 0L || usec < 0L then -WsaEInval
                else
                    let total = sec * 1000L + (usec + 999L) / 1000L
                    if total > MaxInt then MaxInt else total
        if limit < 0L then failSocket (-limit)
        elif rc + wc + ec = 0L then failSocket WsaEInval
        elif rc > int64 SlotCount || wc > int64 SlotCount || ec > int64 SlotCount then failSocket WsaEInval
        else
            let rPins : SocketSlot option[] = Array.create (int rc) None
            let wPins : SocketSlot option[] = Array.create (int wc) None
            let ePins : SocketSlot option[] = Array.create (int ec) None
            let mutable ok = true
            let mutable i = 0
            while ok && i < int rc do
                let p = pinSlot (ptrRead64 (readfds + 8L + int64 i * 8L))
                rPins.[i] <- p
                if p.IsNone then ok <- false
                i <- i + 1
            i <- 0
            while ok && i < int wc do
                let p = pinSlot (ptrRead64 (writefds + 8L + int64 i * 8L))
                wPins.[i] <- p
                if p.IsNone then ok <- false
                i <- i + 1
            i <- 0
            while ok && i < int ec do
                let p = pinSlot (ptrRead64 (exceptfds + 8L + int64 i * 8L))
                ePins.[i] <- p
                if p.IsNone then ok <- false
                i <- i + 1

            let unwrapSlot (o: SocketSlot option) : SocketSlot =
                match o with
                | Some s -> s
                | None -> slots.[0]
            let mutable res = if ok then 0L else -WsaENotSock
            if ok then
                let firstSlot =
                    if rc > 0L then unwrapSlot rPins.[0]
                    elif wc > 0L then unwrapSlot wPins.[0]
                    else unwrapSlot ePins.[0]
                let started = ticksNow ()
                let mutable rMask = 0L
                let mutable wMask = 0L
                let mutable eMask = 0L
                let mutable go = true
                while go do
                    rMask <- 0L; wMask <- 0L; eMask <- 0L; res <- 0L
                    let mutable k = 0
                    while res >= 0L && k < int rc do
                        let st = readinessOf (unwrapSlot rPins.[k])
                        if st < 0L then res <- st
                        elif (st &&& 1L) <> 0L then
                            rMask <- rMask ||| (1L <<< k)
                            res <- res + 1L
                        k <- k + 1
                    k <- 0
                    while res >= 0L && k < int wc do
                        let st = readinessOf (unwrapSlot wPins.[k])
                        if st < 0L then res <- st
                        elif (st &&& 2L) <> 0L then
                            wMask <- wMask ||| (1L <<< k)
                            res <- res + 1L
                        k <- k + 1
                    k <- 0
                    while res >= 0L && k < int ec do
                        let st = readinessOf (unwrapSlot ePins.[k])
                        if st < 0L then res <- st
                        elif (st &&& 4L) <> 0L then
                            eMask <- eMask ||| (1L <<< k)
                            res <- res + 1L
                        k <- k + 1
                    let waited = elapsedSince started
                    if res <> 0L || waited >= limit then go <- false
                    else
                        let step = if waited < 20L then 1L elif waited < 200L then 4L else 10L
                        let left = limit - waited
                        let ev = firstSlot.EventHandle
                        if ev <> 0L then
                            let _ = winWaitForSingleObject ev (if step < left then step else left)
                            ()
                if res = 0L && timeout = 0L then res <- -WsaETimedOut
                if res >= 0L then
                    let filterSet (setPtr: int64) (cnt: int) (mask: int64) =
                        if setPtr <> 0L then
                            let mutable kept = 0
                            let mutable j = 0
                            while j < cnt do
                                if (mask &&& (1L <<< j)) <> 0L then
                                    ptrWrite64 (setPtr + 8L + int64 kept * 8L) (ptrRead64 (setPtr + 8L + int64 j * 8L))
                                    kept <- kept + 1
                                j <- j + 1
                            ptrWrite32 setPtr kept
                    filterSet readfds (int rc) rMask
                    filterSet writefds (int wc) wMask
                    filterSet exceptfds (int ec) eMask

            for k = 0 to int rc - 1 do
                match rPins.[k] with Some p -> unpinSlot p | None -> ()
            for k = 0 to int wc - 1 do
                match wPins.[k] with Some p -> unpinSlot p | None -> ()
            for k = 0 to int ec - 1 do
                match ePins.[k] with Some p -> unpinSlot p | None -> ()
            finishNeg res

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_WSAPoll")>]
let wsaPoll (fdArray: int64) (fds: int64) (timeout: int64) : int64 =
    if startupCount = 0 then failSocket WsaNotInitialised
    else
        let count = u32 fds
        let ms = s32 timeout
        if fdArray = 0L || count = 0L || count > int64 SlotCount then failSocket WsaEInval
        else
            let limit = if ms < 0L then DefaultWaitMs else ms
            let started = ticksNow ()
            let mutable ready = 0L
            let mutable go = true
            while go do
                ready <- 0L
                let mutable i = 0L
                while i < count do
                    let entry = fdArray + i * 16L
                    let sock = ptrRead64 entry
                    let events = rdU16 (entry + 8L)
                    let mutable revents = 0L
                    if sock <> InvalidSocket && sock >= 0L then
                        match pinSlot sock with
                        | None -> revents <- PollNval
                        | Some slot ->
                            let st = readinessOf slot
                            unpinSlot slot
                            if st < 0L then revents <- PollNval
                            else
                                if (events &&& PollIn) <> 0L && (st &&& 1L) <> 0L then revents <- revents ||| PollRdNorm
                                if (events &&& PollOut) <> 0L && (st &&& 2L) <> 0L then revents <- revents ||| PollWrNorm
                                if (st &&& 4L) <> 0L then revents <- revents ||| PollErr
                                if (st &&& 8L) <> 0L then revents <- revents ||| PollHup
                    ptrWrite16 (entry + 10L) (int revents)
                    if revents <> 0L then ready <- ready + 1L
                    i <- i + 1L
                let waited = elapsedSince started
                if ready > 0L || waited >= limit then go <- false
                else
                    let step = if waited < 20L then 1L elif waited < 200L then 4L else 10L
                    let left = limit - waited
                    // Sleep briefly using the first valid pinned socket's event if any
                    let mutable waitedEv = false
                    let mutable j = 0L
                    while not waitedEv && j < count do
                        match pinSlot (ptrRead64 (fdArray + j * 16L)) with
                        | Some sl ->
                            if sl.EventHandle <> 0L then
                                let _ = winWaitForSingleObject sl.EventHandle (if step < left then step else left)
                                waitedEv <- true
                            unpinSlot sl
                        | None -> ()
                        j <- j + 1L
                    if not waitedEv then go <- false
            ready

// ---- ioctlsocket, WSAIoctl, getsockopt, setsockopt, getpeername -------------

let private ioctlCore (s: int64) (cmd: int64) (inBuf: int64) (inLen: int64) (outBuf: int64) (outLen: int64) (bytesRet: int64) : int64 =
    if startupCount = 0 then failSocket WsaNotInitialised
    else
        match pinSlot s with
        | None -> failSocket WsaENotSock
        | Some slot ->
            let code = u32 cmd
            let res =
                if code = FionBio then
                    if inBuf = 0L || inLen < 4L then -WsaEFault
                    else
                        let on = rdU32 inBuf <> 0L
                        if on then setFlag slot FlagNonBlocking else clearFlag slot FlagNonBlocking
                        if bytesRet <> 0L then ptrWrite32 bytesRet 0
                        0L
                elif code = FionRead then
                    if outBuf = 0L || outLen < 4L then -WsaEFault
                    else
                        let st = readinessOf slot
                        let avail = if st > 0L && (st &&& 1L) <> 0L then 1 else 0
                        ptrWrite32 outBuf avail
                        if bytesRet <> 0L then ptrWrite32 bytesRet 4
                        0L
                else -WsaEOpNotSupp
            unpinSlot slot
            finishNeg res

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_ioctlsocket")>]
let wsIoctlSocket (s: int64) (cmd: int64) (argp: int64) : int64 =
    ioctlCore s cmd argp 4L argp 4L 0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_WSAIoctl")>]
let wsaIoctl (s: int64) (dwIoControlCode: int64) (lpvInBuffer: int64) (cbInBuffer: int64)
             (lpvOutBuffer: int64) (cbOutBuffer: int64) (lpcbBytesReturned: int64)
             (lpOverlapped: int64) (lpCompletionRoutine: int64) : int64 =
    if lpOverlapped <> 0L || lpCompletionRoutine <> 0L then failSocket WsaEOpNotSupp
    elif lpcbBytesReturned = 0L then failSocket WsaEFault
    else ioctlCore s dwIoControlCode lpvInBuffer (u32 cbInBuffer) lpvOutBuffer (u32 cbOutBuffer) lpcbBytesReturned

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_getsockopt")>]
let wsGetSockOpt (s: int64) (level: int64) (optname: int64) (optval: int64) (optlen: int64) : int64 =
    if startupCount = 0 then failSocket WsaNotInitialised
    else
        match pinSlot s with
        | None -> failSocket WsaENotSock
        | Some slot ->
            let lv = s32 level
            let opt = s32 optname
            let res =
                if optval = 0L || optlen = 0L then -WsaEFault
                else
                    let room = rdS32 optlen
                    let retInt v =
                        if room < 4L then -WsaEFault
                        else
                            ptrWrite32 optval (int v)
                            ptrWrite32 optlen 4
                            0L
                    if lv = SolSocket then
                        if opt = SoError then
                            if room < 4L then -WsaEFault
                            else
                                let e = slot.ConnectError
                                slot.ConnectError <- 0L
                                retInt e
                        elif opt = SoType then retInt SockStream
                        elif opt = SoRcvTimeo then retInt slot.RecvTimeout
                        elif opt = SoSndTimeo then retInt slot.SendTimeout
                        elif opt = SoKeepAlive then retInt (if hasFlag slot FlagKeepAlive then 1L else 0L)
                        elif opt = SoProtocolInfoA then
                            ptrWrite32 optlen (int ProtoInfoABytes)
                            if room < ProtoInfoABytes then -WsaEFault
                            else fillProtocolInfo optval false; 0L
                        elif opt = SoProtocolInfoW then
                            ptrWrite32 optlen (int ProtoInfoWBytes)
                            if room < ProtoInfoWBytes then -WsaEFault
                            else fillProtocolInfo optval true; 0L
                        else -WsaENoProtoOpt
                    elif lv = IpProtoTcp && opt = TcpNoDelay then
                        retInt (if hasFlag slot FlagNoDelay then 1L else 0L)
                    else -WsaENoProtoOpt
            unpinSlot slot
            finishNeg res

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_setsockopt")>]
let wsSetSockOpt (s: int64) (level: int64) (optname: int64) (optval: int64) (optlen: int64) : int64 =
    if startupCount = 0 then failSocket WsaNotInitialised
    else
        match pinSlot s with
        | None -> failSocket WsaENotSock
        | Some slot ->
            let lv = s32 level
            let opt = s32 optname
            let len = s32 optlen
            let res =
                if optval = 0L || len < 4L then -WsaEFault
                elif lv = SolSocket then
                    if opt = SoRcvTimeo then slot.RecvTimeout <- rdU32 optval; 0L
                    elif opt = SoSndTimeo then slot.SendTimeout <- rdU32 optval; 0L
                    elif opt = SoKeepAlive then
                        if rdU32 optval <> 0L then setFlag slot FlagKeepAlive else clearFlag slot FlagKeepAlive
                        0L
                    else -WsaENoProtoOpt
                elif lv = IpProtoTcp && opt = TcpNoDelay then
                    if rdU32 optval <> 0L then setFlag slot FlagNoDelay else clearFlag slot FlagNoDelay
                    0L
                else -WsaENoProtoOpt
            unpinSlot slot
            finishNeg res

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_getpeername")>]
let wsGetPeerName (s: int64) (name: int64) (namelen: int64) : int64 =
    if startupCount = 0 then failSocket WsaNotInitialised
    else
        match pinSlot s with
        | None -> failSocket WsaENotSock
        | Some slot ->
            let res =
                if name = 0L || namelen = 0L || rdS32 namelen < 16L then -WsaEFault
                elif slot.State <> StateConnected then -WsaENotConn
                else
                    writeSockaddrIn name (slot.Peer &&& Low32) ((slot.Peer >>> 32) &&& 0xFFFFL)
                    ptrWrite32 namelen 16
                    0L
            unpinSlot slot
            finishNeg res

// ---- address text & protocol enumeration ------------------------------------

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_inet_addr")>]
let wsInetAddr (cp: int64) : int64 =
    let ip = parseIpv4 cp 1L false
    if ip < 0L then Low32 else ip

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_inet_ntoa")>]
let wsInetNtoa (inAddr: int64) : int64 =
    let buf = getStaticBuf ()
    if buf = 0L then 0L
    else
        let _ = formatIpv4 (inAddr &&& Low32) 0L buf 16L 1L
        buf

let private inetPtonCore (family: int64) (src: int64) (dst: int64) (stride: int64) : int64 =
    if src = 0L || dst = 0L then failSocket WsaEFault
    elif s32 family <> AfInet then failSocket WsaEAfNoSupport
    else
        let ip = parseIpv4 src stride false
        if ip < 0L then 0L
        else
            ptrWrite32 dst (int ip)
            1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_inet_pton")>]
let wsInetPton (family: int64) (src: int64) (dst: int64) : int64 =
    inetPtonCore family src dst 1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_InetPtonW")>]
let wsInetPtonW (family: int64) (src: int64) (dst: int64) : int64 =
    inetPtonCore family src dst 2L

let private inetNtopCore (family: int64) (pAddr: int64) (dst: int64) (bufSize: int64) (stride: int64) : int64 =
    if pAddr = 0L || dst = 0L then failNull WsaEFault
    elif s32 family <> AfInet then failNull WsaEAfNoSupport
    else
        let n = formatIpv4 (rdU32 pAddr) 0L dst bufSize stride
        if n < 0L then failNull WsaEInval else dst

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_inet_ntop")>]
let wsInetNtop (family: int64) (pAddr: int64) (dst: int64) (bufSize: int64) : int64 =
    inetNtopCore family pAddr dst bufSize 1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_InetNtopW")>]
let wsInetNtopW (family: int64) (pAddr: int64) (dst: int64) (bufSize: int64) : int64 =
    inetNtopCore family pAddr dst bufSize 2L

let private wsaAddrToStrCore (addr: int64) (addrLen: int64) (strBuf: int64) (strLenPtr: int64) (stride: int64) : int64 =
    if startupCount = 0 then failSocket WsaNotInitialised
    elif addr = 0L || strBuf = 0L || strLenPtr = 0L then failSocket WsaEFault
    elif u32 addrLen < 16L || rdU16 addr <> AfInet then failSocket WsaEInval
    else
        let ipNet = rdU32 (addr + 4L)
        let portHost = swap16 (rdU16 (addr + 2L))
        let room = rdU32 strLenPtr
        let res = formatIpv4 ipNet portHost strBuf room stride
        if res < 0L then
            ptrWrite32 strLenPtr (int (-res))
            failSocket WsaEFault
        else
            ptrWrite32 strLenPtr (int res)
            0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_WSAAddressToStringA")>]
let wsaAddressToStringA (addr: int64) (addrLen: int64) (_protoInfo: int64) (strBuf: int64) (strLenPtr: int64) : int64 =
    wsaAddrToStrCore addr addrLen strBuf strLenPtr 1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_WSAAddressToStringW")>]
let wsaAddressToStringW (addr: int64) (addrLen: int64) (_protoInfo: int64) (strBuf: int64) (strLenPtr: int64) : int64 =
    wsaAddrToStrCore addr addrLen strBuf strLenPtr 2L

let private wsaStrToAddrCore (strPtr: int64) (family: int64) (addr: int64) (addrLenPtr: int64) (stride: int64) : int64 =
    if startupCount = 0 then failSocket WsaNotInitialised
    elif strPtr = 0L || addr = 0L || addrLenPtr = 0L then failSocket WsaEFault
    elif s32 family <> AfInet then failSocket WsaEInval
    elif rdS32 addrLenPtr < 16L then
        ptrWrite32 addrLenPtr 16
        failSocket WsaEFault
    else
        let parsed = parseIpv4 strPtr stride true
        if parsed < 0L then failSocket WsaEInval
        else
            let ipNet = parsed &&& Low32
            let portHost = (parsed >>> 32) &&& 0xFFFFL
            writeSockaddrIn addr ipNet (swap16 portHost)
            ptrWrite32 addrLenPtr 16
            0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_WSAStringToAddressA")>]
let wsaStringToAddressA (strPtr: int64) (family: int64) (_protoInfo: int64) (addr: int64) (addrLenPtr: int64) : int64 =
    wsaStrToAddrCore strPtr family addr addrLenPtr 1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_WSAStringToAddressW")>]
let wsaStringToAddressW (strPtr: int64) (family: int64) (_protoInfo: int64) (addr: int64) (addrLenPtr: int64) : int64 =
    wsaStrToAddrCore strPtr family addr addrLenPtr 2L

let private enumProtocolsCore (lpiProtocols: int64) (lpProtocolBuffer: int64) (lpdwBufferLength: int64) (wide: bool) : int64 =
    if startupCount = 0 then failSocket WsaNotInitialised
    elif lpdwBufferLength = 0L then failSocket WsaEFault
    else
        let mutable wantTcp = true
        if lpiProtocols <> 0L then
            wantTcp <- false
            let mutable i = 0L
            let mutable p = rdS32 lpiProtocols
            while p <> 0L && i < 64L do
                if p = IpProtoTcp then wantTcp <- true
                i <- i + 1L
                p <- rdS32 (lpiProtocols + i * 4L)
        if not wantTcp then 0L
        else
            let need = if wide then ProtoInfoWBytes else ProtoInfoABytes
            let room = rdU32 lpdwBufferLength
            ptrWrite32 lpdwBufferLength (int need)
            if lpProtocolBuffer = 0L || room < need then failSocket WsaENoBufs
            else
                fillProtocolInfo lpProtocolBuffer wide
                1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_WSAEnumProtocolsA")>]
let wsaEnumProtocolsA (lpiProtocols: int64) (lpProtocolBuffer: int64) (lpdwBufferLength: int64) : int64 =
    enumProtocolsCore lpiProtocols lpProtocolBuffer lpdwBufferLength false

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_WSAEnumProtocolsW")>]
let wsaEnumProtocolsW (lpiProtocols: int64) (lpProtocolBuffer: int64) (lpdwBufferLength: int64) : int64 =
    enumProtocolsCore lpiProtocols lpProtocolBuffer lpdwBufferLength true

// ---- WSA event helpers ------------------------------------------------------

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_WSACreateEvent")>]
let wsaCreateEvent () : int64 =
    winCreateEventW 0L 1L 0L 0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_WSACloseEvent")>]
let wsaCloseEvent (hEvent: int64) : int64 =
    winCloseHandle hEvent

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_WSASetEvent")>]
let wsaSetEvent (hEvent: int64) : int64 =
    winSetEvent hEvent

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_WSAResetEvent")>]
let wsaResetEvent (hEvent: int64) : int64 =
    winResetEvent hEvent

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_WSAWaitForMultipleEvents")>]
let wsaWaitForMultipleEvents (cEvents: int64) (lphEvents: int64) (fWaitAll: int64) (dwTimeout: int64) (fAlertable: int64) : int64 =
    winWaitForMultipleObjectsEx (u32 cEvents) lphEvents (u32 fWaitAll) (u32 dwTimeout) (u32 fAlertable)

// ---- Tier 2: numeric getaddrinfo/getnameinfo/gethostname (fail-closed DNS) --

let private parseServicePort (svc: int64) (stride: int64) (numericOnly: bool) : int64 =
    if svc = 0L then 0L
    else
        let first = if stride = 1L then rdU8 svc else rdU16 svc
        if first = 0L then 0L
        else
            let r = readDec svc stride 0L 5L 65535L
            if r >= 0L then
                let digits = r >>> 32
                let term = if stride = 1L then rdU8 (svc + digits) else rdU16 (svc + digits * 2L)
                if term = 0L then r &&& 0xFFFFL else -1L
            elif numericOnly then -1L
            elif (stride = 1L && asciiEqIgnoreCase svc "http") || (stride = 2L && wideEqIgnoreCase svc "http") then 80L
            elif (stride = 1L && asciiEqIgnoreCase svc "https") || (stride = 2L && wideEqIgnoreCase svc "https") then 443L
            else -1L

let private getAddrInfoCore (node: int64) (service: int64) (hints: int64) (ppResult: int64) (stride: int64) : int64 =
    let retErr e =
        setErr e
        e
    if startupCount = 0 then retErr WsaNotInitialised
    elif ppResult = 0L then retErr WsaEFault
    else
        ptrWrite64 ppResult 0L
        let flags = if hints <> 0L then rdU32 hints else 0L
        let fam = if hints <> 0L then rdS32 (hints + 4L) else AfUnspec
        let stype = if hints <> 0L then rdS32 (hints + 8L) else 0L
        let proto = if hints <> 0L then rdS32 (hints + 12L) else 0L
        if fam <> AfUnspec && fam <> AfInet then retErr WsaEAfNoSupport
        elif stype <> 0L && stype <> SockStream then retErr WsaESocktNoSupport
        elif proto <> 0L && proto <> IpProtoTcp then retErr WsaEProtoNoSupport
        elif node = 0L && service = 0L then retErr WsaHostNotFound
        else
            let portHost = parseServicePort service stride ((flags &&& AiNumericServ) <> 0L)
            if portHost < 0L then retErr WsaTypeNotFound
            else
                let nodeEmpty =
                    node = 0L || (if stride = 1L then rdU8 node = 0L else rdU16 node = 0L)
                let ipNet =
                    if nodeEmpty then
                        if (flags &&& AiPassive) <> 0L then 0L else 0x0100007FL // 127.0.0.1
                    else
                        parseIpv4 node stride false
                if ipNet < 0L then
                    // Fail closed: no ambient DNS resolution.
                    retErr WsaHostNotFound
                else
                    // Single non-moving HeapAlloc block: ADDRINFO (48) + sockaddr_in (16) + canonname (32) = 96 B
                    let blk = allocNative 96L
                    if blk = 0L then retErr WsaNotEnoughMemory
                    else
                        let sa = blk + 48L
                        writeSockaddrIn sa ipNet (swap16 portHost)
                        ptrWrite32 blk 0
                        ptrWrite32 (blk + 4L) (int AfInet)
                        ptrWrite32 (blk + 8L) (int SockStream)
                        ptrWrite32 (blk + 12L) (int IpProtoTcp)
                        ptrWrite64 (blk + 16L) 16L
                        if (flags &&& AiCanonName) <> 0L then
                            let cn = blk + 64L
                            let _ = formatIpv4 ipNet 0L cn 16L stride
                            ptrWrite64 (blk + 24L) cn
                        else
                            ptrWrite64 (blk + 24L) 0L
                        ptrWrite64 (blk + 32L) sa
                        ptrWrite64 (blk + 40L) 0L
                        ptrWrite64 ppResult blk
                        0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_getaddrinfo")>]
let wsGetAddrInfo (node: int64) (service: int64) (hints: int64) (ppResult: int64) : int64 =
    getAddrInfoCore node service hints ppResult 1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetAddrInfoW")>]
let wsGetAddrInfoW (node: int64) (service: int64) (hints: int64) (ppResult: int64) : int64 =
    getAddrInfoCore node service hints ppResult 2L

let private freeAddrInfoCore (ai: int64) : int64 =
    let mutable cur = ai
    while cur <> 0L do
        let next = ptrRead64 (cur + 40L)
        freeNative cur
        cur <- next
    0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_freeaddrinfo")>]
let wsFreeAddrInfo (ai: int64) : int64 = freeAddrInfoCore ai

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_FreeAddrInfoW")>]
let wsFreeAddrInfoW (ai: int64) : int64 = freeAddrInfoCore ai

let private getNameInfoCore (sa: int64) (salen: int64) (host: int64) (hostlen: int64)
                            (serv: int64) (servlen: int64) (flags: int64) (stride: int64) : int64 =
    let retErr e =
        setErr e
        e
    if startupCount = 0 then retErr WsaNotInitialised
    elif sa = 0L || s32 salen < 16L then retErr WsaEFault
    elif rdU16 sa <> AfInet then retErr WsaEAfNoSupport
    elif (u32 flags &&& NiNameReqd) <> 0L then retErr WsaHostNotFound
    else
        let mutable err = 0L
        if host <> 0L && u32 hostlen > 0L then
            let n = formatIpv4 (rdU32 (sa + 4L)) 0L host (u32 hostlen) stride
            if n < 0L then err <- WsaEFault
        if err = 0L && serv <> 0L && u32 servlen > 0L then
            let portHost = swap16 (rdU16 (sa + 2L))
            let decLen v =
                if v >= 10000L then 5L elif v >= 1000L then 4L elif v >= 100L then 3L elif v >= 10L then 2L else 1L
            let need = decLen portHost + 1L
            if u32 servlen < need then err <- WsaEFault
            else
                let endPos = putDec serv stride 0L portHost
                if stride = 1L then ptrWrite8 (serv + endPos) 0 else ptrWrite16 (serv + endPos * 2L) 0
        if err <> 0L then retErr err else 0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_getnameinfo")>]
let wsGetNameInfo (sa: int64) (salen: int64) (host: int64) (hostlen: int64)
                  (serv: int64) (servlen: int64) (flags: int64) : int64 =
    getNameInfoCore sa salen host hostlen serv servlen flags 1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetNameInfoW")>]
let wsGetNameInfoW (sa: int64) (salen: int64) (host: int64) (hostlen: int64)
                   (serv: int64) (servlen: int64) (flags: int64) : int64 =
    getNameInfoCore sa salen host hostlen serv servlen flags 2L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_gethostname")>]
let wsGetHostName (name: int64) (namelen: int64) : int64 =
    if startupCount = 0 then failSocket WsaNotInitialised
    elif name = 0L || s32 namelen < 7L then failSocket WsaEFault
    else
        writeAsciiZ name (s32 namelen) "rbt-nt"
        0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetHostNameW")>]
let wsGetHostNameW (name: int64) (namelen: int64) : int64 =
    if startupCount = 0 then failSocket WsaNotInitialised
    elif name = 0L || s32 namelen < 7L then failSocket WsaEFault
    else
        writeWideZ name (s32 namelen) "rbt-nt"
        0L

// ---- Tier 3: fail-closed stubs & Winsock 1.1 compatibility ------------------

let private unsupportedSocket (s: int64) : int64 =
    if startupCount = 0 then failSocket WsaNotInitialised
    else
        match pinSlot s with
        | None -> failSocket WsaENotSock
        | Some slot ->
            unpinSlot slot
            failSocket WsaEOpNotSupp

let private unsupportedHandle (s: int64) : int64 =
    let _ = unsupportedSocket s
    InvalidSocket

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_accept")>]
let wsAccept (s: int64) (_addr: int64) (_addrlen: int64) : int64 = unsupportedHandle s

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_bind")>]
let wsBind (s: int64) (_addr: int64) (_namelen: int64) : int64 = unsupportedSocket s

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_getsockname")>]
let wsGetSockName (s: int64) (_name: int64) (_namelen: int64) : int64 = unsupportedSocket s

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_listen")>]
let wsListen (s: int64) (_backlog: int64) : int64 = unsupportedSocket s

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_WSAAccept")>]
let wsaAccept (s: int64) (_addr: int64) (_addrlen: int64) (_lpfnCond: int64) (_dwCb: int64) : int64 = unsupportedHandle s

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_WSADuplicateSocketA")>]
let wsaDuplicateSocketA (s: int64) (_pid: int64) (_info: int64) : int64 = unsupportedSocket s

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_WSADuplicateSocketW")>]
let wsaDuplicateSocketW (s: int64) (_pid: int64) (_info: int64) : int64 = unsupportedSocket s

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_WSAEnumNetworkEvents")>]
let wsaEnumNetworkEvents (s: int64) (_ev: int64) (_netEvents: int64) : int64 = unsupportedSocket s

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_WSAEventSelect")>]
let wsaEventSelect (s: int64) (_ev: int64) (_mask: int64) : int64 = unsupportedSocket s

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_WSAGetOverlappedResult")>]
let wsaGetOverlappedResult (s: int64) (_ov: int64) (_xfer: int64) (_wait: int64) (_flags: int64) : int64 =
    let _ = unsupportedSocket s
    0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_WSAGetQOSByName")>]
let wsaGetQosByName (s: int64) (_name: int64) (_qos: int64) : int64 =
    let _ = unsupportedSocket s
    0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_WSAJoinLeaf")>]
let wsaJoinLeaf (s: int64) (_name: int64) (_namelen: int64) (_cd: int64) (_ce: int64)
                (_sqos: int64) (_gqos: int64) (_flags: int64) : int64 = unsupportedHandle s

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_WSARecvDisconnect")>]
let wsaRecvDisconnect (s: int64) (_data: int64) : int64 = unsupportedSocket s

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_WSASendDisconnect")>]
let wsaSendDisconnect (s: int64) (_data: int64) : int64 = unsupportedSocket s

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_WSASendMsg")>]
let wsaSendMsg (s: int64) (_msg: int64) (_flags: int64) (_sent: int64) (_ov: int64) (_cr: int64) : int64 = unsupportedSocket s

// Legacy Winsock 1.1 database & async hooks (fail closed)

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_gethostbyaddr")>]
let wsGetHostByAddr (_addr: int64) (_len: int64) (_t: int64) : int64 =
    if startupCount = 0 then failNull WsaNotInitialised else failNull WsaHostNotFound

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_gethostbyname")>]
let wsGetHostByName (_name: int64) : int64 =
    if startupCount = 0 then failNull WsaNotInitialised else failNull WsaHostNotFound

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_getprotobyname")>]
let wsGetProtoByName (name: int64) : int64 =
    if startupCount = 0 then failNull WsaNotInitialised
    elif asciiEqIgnoreCase name "tcp" then
        let p = getStaticBuf ()
        if p = 0L then failNull WsaNotEnoughMemory else p + 16L
    else failNull WsaNoData

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_getprotobynumber")>]
let wsGetProtoByNumber (number: int64) : int64 =
    if startupCount = 0 then failNull WsaNotInitialised
    elif s32 number = IpProtoTcp then
        let p = getStaticBuf ()
        if p = 0L then failNull WsaNotEnoughMemory else p + 16L
    else failNull WsaNoData

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_getservbyname")>]
let wsGetServByName (_name: int64) (_proto: int64) : int64 =
    if startupCount = 0 then failNull WsaNotInitialised else failNull WsaNoData

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_getservbyport")>]
let wsGetServByPort (_port: int64) (_proto: int64) : int64 =
    if startupCount = 0 then failNull WsaNotInitialised else failNull WsaNoData

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_WSAAsyncSelect")>]
let wsaAsyncSelect (s: int64) (_hwnd: int64) (_msg: int64) (_evt: int64) : int64 = unsupportedSocket s

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_WSAAsyncGetHostByAddr")>]
let wsaAsyncGetHostByAddr (_h: int64) (_m: int64) (_a: int64) (_l: int64) (_t: int64) (_b: int64) (_bl: int64) : int64 =
    failNull WsaEOpNotSupp

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_WSAAsyncGetHostByName")>]
let wsaAsyncGetHostByName (_h: int64) (_m: int64) (_n: int64) (_b: int64) (_bl: int64) : int64 =
    failNull WsaEOpNotSupp

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_WSAAsyncGetProtoByNumber")>]
let wsaAsyncGetProtoByNumber (_h: int64) (_m: int64) (_n: int64) (_b: int64) (_bl: int64) : int64 =
    failNull WsaEOpNotSupp

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_WSAAsyncGetProtoByName")>]
let wsaAsyncGetProtoByName (_h: int64) (_m: int64) (_n: int64) (_b: int64) (_bl: int64) : int64 =
    failNull WsaEOpNotSupp

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_WSAAsyncGetServByPort")>]
let wsaAsyncGetServByPort (_h: int64) (_m: int64) (_p: int64) (_pr: int64) (_b: int64) (_bl: int64) : int64 =
    failNull WsaEOpNotSupp

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_WSAAsyncGetServByName")>]
let wsaAsyncGetServByName (_h: int64) (_m: int64) (_n: int64) (_pr: int64) (_b: int64) (_bl: int64) : int64 =
    failNull WsaEOpNotSupp

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_WSACancelAsyncRequest")>]
let wsaCancelAsyncRequest (_hTask: int64) : int64 = failSocket WsaEOpNotSupp

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_WSASetBlockingHook")>]
let wsaSetBlockingHook (_lpBlockFunc: int64) : int64 = failNull WsaEOpNotSupp

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_WSAUnhookBlockingHook")>]
let wsaUnhookBlockingHook () : int64 = failSocket WsaEOpNotSupp

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_WSACancelBlockingCall")>]
let wsaCancelBlockingCall () : int64 = failSocket WsaEOpNotSupp

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_WSAIsBlocking")>]
let wsaIsBlocking () : int64 = 0L
