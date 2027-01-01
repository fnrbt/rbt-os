/// Pure-F# Modern Windows Audio (WASAPI `mmdevapi.dll`) + MMCSS (`avrt.dll`) + Win10 Gamepad (`xinput1_4.dll`)
/// for RBT-OS `rbt_nt.dll`.
///
/// Architectural guarantees:
/// 1. 100% pure F# compiled directly by pinned `rbtc` into `rbt_nt.dll` behind code-free PE forwarder facades
///    (`mmdevapi.dll`, `avrt.dll`, `xinput1_4.dll`) — zero C production code.
/// 2. Real Win64 COM vtables (`IClassFactory`, `IMMDeviceEnumerator`, `IMMDeviceCollection`, `IMMDevice`,
///    `IPropertyStore`, `IAudioClient`, `IAudioRenderClient`, `ISimpleAudioVolume`) in non-moving VirtualAlloc
///    memory using `nativeFunctionPointer` + `[<NativeCallable>]`.
/// 3. Off-heap `EnvBuf.BufRef` PCM ring buffers: `IAudioRenderClient::GetBuffer` returns a permanently stable
///    off-heap `nativeint` with ZERO moving-GC copies of PCM audio and cleaner-first + deterministic release.
/// 4. Strict capability gating: `eCapture` (`GetDefaultAudioEndpoint`, `EnumAudioEndpoints`, `GetDevice`,
///    `XInputGetAudioDeviceIds`) returns `E_ACCESSDENIED` / omits capture devices unless capture grant is
///    explicitly enabled (zero ambient microphone snooping!).
module Rbt.Nt.Wasapi

open System
open System.Runtime.InteropServices
open EnvironmentBuffers

// ---- Platform & Intrinsic Bindings (rbtc RBT_NT vs Hosted .NET FSI) ---------

#if RBT_NT

type private CompilerIntrinsicAttribute(name: string) =
    inherit System.Attribute()

type private NativeCallableAttribute() =
    inherit System.Attribute()

[<CompilerIntrinsic("nativeFunctionPointer")>]
let private nativeFnPtr (fn: 'a) : int64 = failwith "intrinsic"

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

[<CompilerIntrinsic("call_raw5")>]
let private callRaw5 (fn: int64) (a0: int64) (a1: int64) (a2: int64) (a3: int64) (a4: int64) : int64 =
    failwith "intrinsic"

[<CompilerIntrinsic("win64:VirtualAlloc")>]
let private winVirtualAlloc (addr: int64) (size: int64) (allocType: int64) (prot: int64) : int64 =
    failwith "intrinsic"

[<CompilerIntrinsic("win64:CoTaskMemAlloc")>]
let private winCoTaskMemAlloc (bytes: int64) : int64 = failwith "intrinsic"

[<CompilerIntrinsic("win64:SetLastError")>]
let private winSetLastError (code: int64) : unit = failwith "intrinsic"

[<CompilerIntrinsic("win64:SetEvent")>]
let private winSetEvent (hEvent: int64) : int64 = failwith "intrinsic"

/// Exact IEEE-754 binary32 encoding for non-negative finite float32 values in [0.0f, 1.0f].
let private float32ToBits (f: float32) : int =
    if f <= 0.0f then 0
    else
        let mutable d = float f
        let mutable exp = 127
        while d >= 2.0 && exp < 254 do
            d <- d * 0.5
            exp <- exp + 1
        while d < 1.0 && exp > 1 do
            d <- d * 2.0
            exp <- exp - 1
        if d < 1.0 then
            // Subnormal
            let frac = int (d * 8388608.0 + 0.5)
            frac &&& 0x7FFFFF
        else
            let frac = int ((d - 1.0) * 8388608.0 + 0.5)
            if frac >= 0x800000 then ((exp + 1) <<< 23)
            else (exp <<< 23) ||| (frac &&& 0x7FFFFF)

#else

type private NativeCallableAttribute() =
    inherit System.Attribute()

let private nativeFnPtr (_fn: 'a) : int64 = 0L

let private ptrRead8 (addr: int64) : int = int (Marshal.ReadByte(nativeint addr))
let private ptrRead16 (addr: int64) : int = int (uint16 (Marshal.ReadInt16(nativeint addr)))
let private ptrRead32 (addr: int64) : int = Marshal.ReadInt32(nativeint addr)
let private ptrRead64 (addr: int64) : int64 = Marshal.ReadInt64(nativeint addr)
let private ptrWrite8 (addr: int64) (value: int) : unit = Marshal.WriteByte(nativeint addr, byte (value &&& 0xFF))
let private ptrWrite16 (addr: int64) (value: int) : unit = Marshal.WriteInt16(nativeint addr, int16 (value &&& 0xFFFF))
let private ptrWrite32 (addr: int64) (value: int) : unit = Marshal.WriteInt32(nativeint addr, value)
let private ptrWrite64 (addr: int64) (value: int64) : unit = Marshal.WriteInt64(nativeint addr, value)

let private callRaw5 (_fn: int64) (_a0: int64) (_a1: int64) (_a2: int64) (_a3: int64) (_a4: int64) : int64 = 0L

let private winVirtualAlloc (_addr: int64) (size: int64) (_allocType: int64) (_prot: int64) : int64 =
    if size <= 0L then 0L
    else
        let p = int64 (Marshal.AllocHGlobal(nativeint size))
        let mutable i = 0L
        while i + 8L <= size do
            ptrWrite64 (p + i) 0L
            i <- i + 8L
        while i < size do
            ptrWrite8 (p + i) 0
            i <- i + 1L
        p

let private winCoTaskMemAlloc (bytes: int64) : int64 =
    winVirtualAlloc 0L (if bytes <= 0L then 16L else bytes) 0x3000L 4L

let mutable private hostLastError = 0L
let private winSetLastError (code: int64) : unit = hostLastError <- code
let private winSetEvent (_hEvent: int64) : int64 = 1L

let private float32ToBits (f: float32) : int = BitConverter.SingleToInt32Bits(f)
let private bitsToFloat32 (bits: int) : float32 = BitConverter.Int32BitsToSingle(bits)

#endif

// ---- Constants: HRESULTs, WASAPI, AVRT, XInput ------------------------------

let [<Literal>] S_OK = 0
let [<Literal>] S_FALSE = 1
let [<Literal>] E_NOTIMPL = -2147467263               // 0x80004001
let [<Literal>] E_NOINTERFACE = -2147467262           // 0x80004002
let [<Literal>] E_POINTER = -2147467261               // 0x80004003
let [<Literal>] E_FAIL = -2147467259                  // 0x80004005
let [<Literal>] E_ACCESSDENIED = -2147024891          // 0x80070005
let [<Literal>] E_OUTOFMEMORY = -2147024882           // 0x8007000E
let [<Literal>] E_INVALIDARG = -2147024809            // 0x80070057
let [<Literal>] E_NOTFOUND = -2147023728              // 0x80070490
let [<Literal>] CLASS_E_NOAGGREGATION = -2147221232   // 0x80040110
let [<Literal>] CLASS_E_CLASSNOTAVAILABLE = -2147221231 // 0x80040111
let [<Literal>] STG_E_ACCESSDENIED = -2147287035      // 0x80030005

// AUDCLNT_E_* = 0x88890000 | code
let [<Literal>] AUDCLNT_E_NOT_INITIALIZED = -2004287487       // 0x88890001
let [<Literal>] AUDCLNT_E_ALREADY_INITIALIZED = -2004287486   // 0x88890002
let [<Literal>] AUDCLNT_E_WRONG_ENDPOINT_TYPE = -2004287485   // 0x88890003
let [<Literal>] AUDCLNT_E_NOT_STOPPED = -2004287483           // 0x88890005
let [<Literal>] AUDCLNT_E_BUFFER_TOO_LARGE = -2004287482      // 0x88890006
let [<Literal>] AUDCLNT_E_OUT_OF_ORDER = -2004287481          // 0x88890007
let [<Literal>] AUDCLNT_E_UNSUPPORTED_FORMAT = -2004287480    // 0x88890008
let [<Literal>] AUDCLNT_E_INVALID_SIZE = -2004287479          // 0x88890009
let [<Literal>] AUDCLNT_E_BUFFER_OPERATION_PENDING = -2004287477 // 0x8889000B

let [<Literal>] EDataFlow_eRender = 0
let [<Literal>] EDataFlow_eCapture = 1
let [<Literal>] EDataFlow_eAll = 2

let [<Literal>] DEVICE_STATE_ACTIVE = 1
let [<Literal>] AUDCLNT_SHAREMODE_SHARED = 0
let [<Literal>] AUDCLNT_SHAREMODE_EXCLUSIVE = 1
let [<Literal>] AUDCLNT_BUFFERFLAGS_SILENT = 2

let [<Literal>] WAVE_FORMAT_PCM = 1
let [<Literal>] WAVE_FORMAT_IEEE_FLOAT = 3
let [<Literal>] WAVE_FORMAT_EXTENSIBLE = 0xFFFE

let [<Literal>] VT_EMPTY = 0
let [<Literal>] VT_LPWSTR = 31

// Win32 error codes for AVRT / XInput
let [<Literal>] ERROR_SUCCESS = 0
let [<Literal>] ERROR_INVALID_HANDLE = 6
let [<Literal>] ERROR_INVALID_PARAMETER = 87
let [<Literal>] ERROR_INSUFFICIENT_BUFFER = 122
let [<Literal>] ERROR_BAD_ARGUMENTS = 160
let [<Literal>] ERROR_DEVICE_NOT_CONNECTED = 1167
let [<Literal>] ERROR_EMPTY = 4306

let [<Literal>] XINPUT_DEVTYPE_GAMEPAD = 1
let [<Literal>] XINPUT_DEVSUBTYPE_GAMEPAD = 1
let [<Literal>] BATTERY_TYPE_DISCONNECTED = 0
let [<Literal>] BATTERY_TYPE_WIRED = 1
let [<Literal>] BATTERY_LEVEL_FULL = 3

// ---- GUID & UTF-16 Helpers --------------------------------------------------

let private makeGuid (d1: uint32) (d2: uint16) (d3: uint16)
                     (b0: byte) (b1: byte) (b2: byte) (b3: byte)
                     (b4: byte) (b5: byte) (b6: byte) (b7: byte) : int64 * int64 =
    let lo =
        (int64 d1 &&& 0xFFFFFFFFL)
        ||| ((int64 d2 &&& 0xFFFFL) <<< 32)
        ||| ((int64 d3 &&& 0xFFFFL) <<< 48)
    let hi =
        (int64 b0 &&& 0xFFL)
        ||| ((int64 b1 &&& 0xFFL) <<< 8)
        ||| ((int64 b2 &&& 0xFFL) <<< 16)
        ||| ((int64 b3 &&& 0xFFL) <<< 24)
        ||| ((int64 b4 &&& 0xFFL) <<< 32)
        ||| ((int64 b5 &&& 0xFFL) <<< 40)
        ||| ((int64 b6 &&& 0xFFL) <<< 48)
        ||| ((int64 b7 &&& 0xFFL) <<< 56)
    (lo, hi)

let private guidEq (addr: int64) (g: int64 * int64) : bool =
    if addr = 0L then false
    else
        let lo, hi = g
        ptrRead64 addr = lo && ptrRead64 (addr + 8L) = hi

let private writeGuid (addr: int64) (g: int64 * int64) : unit =
    if addr <> 0L then
        let lo, hi = g
        ptrWrite64 addr lo
        ptrWrite64 (addr + 8L) hi

let private readU8 (a: int64) : int = ptrRead8 a &&& 0xFF
let private readU16 (a: int64) : int = ptrRead16 a &&& 0xFFFF

let private readWideStr (ptr: int64) (maxChars: int) : string =
    if ptr = 0L then ""
    else
        let mutable len = 0
        while len < maxChars && readU16 (ptr + int64 len * 2L) <> 0 do
            len <- len + 1
        let chars = Array.zeroCreate<char> len
        let mutable i = 0
        while i < len do
            chars.[i] <- char (readU16 (ptr + int64 i * 2L))
            i <- i + 1
        String(chars)

let private readAnsiStr (ptr: int64) (maxChars: int) : string =
    if ptr = 0L then ""
    else
        let mutable len = 0
        while len < maxChars && readU8 (ptr + int64 len) <> 0 do
            len <- len + 1
        let chars = Array.zeroCreate<char> len
        let mutable i = 0
        while i < len do
            chars.[i] <- char (readU8 (ptr + int64 i))
            i <- i + 1
        String(chars)

let private writeWideStr (dst: int64) (capChars: int) (s: string) : int =
    if dst = 0L || capChars <= 0 then 0
    else
        let n = if s.Length < capChars - 1 then s.Length else capChars - 1
        let mutable i = 0
        while i < n do
            ptrWrite16 (dst + int64 i * 2L) (int s.[i])
            i <- i + 1
        ptrWrite16 (dst + int64 n * 2L) 0
        n

let private allocCoTaskWide (s: string) : int64 =
    let bytes = int64 (s.Length + 1) * 2L
    let p = winCoTaskMemAlloc bytes
    if p <> 0L then
        let mutable i = 0
        while i < s.Length do
            ptrWrite16 (p + int64 i * 2L) (int s.[i])
            i <- i + 1
        ptrWrite16 (p + int64 s.Length * 2L) 0
    p

// ---- Standard COM & WASAPI GUIDs (exact Windows 10 x64 values) --------------

let IID_IUnknown = makeGuid 0x00000000u 0x0000us 0x0000us 0xc0uy 0x00uy 0x00uy 0x00uy 0x00uy 0x00uy 0x00uy 0x46uy
let IID_IClassFactory = makeGuid 0x00000001u 0x0000us 0x0000us 0xc0uy 0x00uy 0x00uy 0x00uy 0x00uy 0x00uy 0x00uy 0x46uy

let CLSID_MMDeviceEnumerator = makeGuid 0xbcde0395u 0xe52fus 0x467cus 0x8euy 0x3duy 0xc4uy 0x57uy 0x92uy 0x91uy 0x69uy 0x2euy
let IID_IMMDeviceEnumerator = makeGuid 0xa95664d2u 0x9614us 0x4f35us 0xa7uy 0x46uy 0xdeuy 0x8duy 0xb6uy 0x36uy 0x17uy 0xe6uy
let IID_IMMDeviceCollection = makeGuid 0x0bd7a1beu 0x7a1aus 0x44dbus 0x83uy 0x97uy 0xccuy 0x53uy 0x92uy 0x38uy 0x7buy 0x5euy
let IID_IMMDevice = makeGuid 0xd666063fu 0x1587us 0x4e43us 0x81uy 0xf1uy 0xb9uy 0x48uy 0xe8uy 0x07uy 0x36uy 0x3fuy
let IID_IPropertyStore = makeGuid 0x886d8eebu 0x8cf2us 0x4446us 0x8duy 0x02uy 0xcduy 0xbauy 0x1duy 0xbduy 0xcfuy 0x99uy
let IID_IAudioClient = makeGuid 0x1cb9ad4cu 0xdbfaus 0x4c32us 0xb1uy 0x78uy 0xc2uy 0xf5uy 0x68uy 0xa7uy 0x03uy 0xb2uy
let IID_IAudioRenderClient = makeGuid 0xf294acfcu 0x3146us 0x4483us 0xa7uy 0xbfuy 0xaduy 0xdcuy 0xa7uy 0xc2uy 0x60uy 0xe2uy
let IID_ISimpleAudioVolume = makeGuid 0x87ce5498u 0x68d6us 0x44e5us 0x92uy 0x15uy 0x6duy 0xa4uy 0x7euy 0xf8uy 0x83uy 0xd8uy

// KSDATAFORMAT_SUBTYPE_PCM & KSDATAFORMAT_SUBTYPE_IEEE_FLOAT
let KSDATAFORMAT_SUBTYPE_PCM = makeGuid 0x00000001u 0x0000us 0x0010us 0x80uy 0x00uy 0x00uy 0xaauy 0x00uy 0x38uy 0x9buy 0x71uy
let KSDATAFORMAT_SUBTYPE_IEEE_FLOAT = makeGuid 0x00000003u 0x0000us 0x0010us 0x80uy 0x00uy 0x00uy 0xaauy 0x00uy 0x38uy 0x9buy 0x71uy

// PKEY_Device_FriendlyName: {A45C254E-DF1C-4EFD-8020-67D146A850E0}, pid 14
// PKEY_Device_DeviceDesc:   {A45C254E-DF1C-4EFD-8020-67D146A850E0}, pid 2
let PKEY_Device_FmtId = makeGuid 0xa45c254eu 0xdf1cus 0x4efdus 0x80uy 0x20uy 0x67uy 0xd1uy 0x46uy 0xa8uy 0x50uy 0xe0uy
let [<Literal>] PID_Device_DeviceDesc = 2
let [<Literal>] PID_Device_FriendlyName = 14

let [<Literal>] RenderEndpointId = "{0.0.0.00000000}.{rbt-render-0}"
let [<Literal>] CaptureEndpointId = "{0.0.1.00000000}.{rbt-capture-0}"

// ---- Capability Grants & Sink Hooks -----------------------------------------

// By default: render stream is granted; ambient microphone capture (eCapture) is DENIED!
let mutable private grantRender = true
let mutable private grantCapture = false

// Native C callback: void (*sink)(int64 pcmPtr, int64 frames, int64 sampleRate, int64 channels, int64 bitsPerSample)
let mutable private nativeSinkFn = 0L
// Managed F# callback (for FSI / host tests): (pcmAddr, frames, sampleRate, channels, bitsPerSample) -> unit
let mutable private managedSinkFn : (int64 -> int -> int -> int -> int -> unit) option = None

// Built-in diagnostics counters for sink verification
let mutable private totalSinkFrames = 0L
let mutable private totalSinkCalls = 0L

let setRenderGrant (allowed: bool) : unit = grantRender <- allowed
let setCaptureGrant (allowed: bool) : unit = grantCapture <- allowed
let isCaptureGranted () : bool = grantCapture
let setManagedRenderSink (fn: (int64 -> int -> int -> int -> int -> unit) option) : unit = managedSinkFn <- fn
let getSinkTotalFrames () : int64 = totalSinkFrames
let getSinkTotalCalls () : int64 = totalSinkCalls

let resetSinkStats () : unit =
    totalSinkFrames <- 0L
    totalSinkCalls <- 0L

// ---- Non-moving COM Header Slab (24 bytes per live COM object) --------------
// +0: lpVtbl, +8: slotId (1-based), +16: kind

let [<Literal>] private ComHdrSize = 24L
let [<Literal>] private MaxComHeaders = 2048

let mutable private comSlabBase = 0L
let mutable private comSlabNext = 0
let mutable private comFreeStack : int64[] = [||]
let mutable private comFreeTop = 0

let private allocComHeader (vtbl: int64) (slotId: int) (kind: int) : int64 =
    let ptr =
        if comFreeTop > 0 then
            comFreeTop <- comFreeTop - 1
            comFreeStack.[comFreeTop]
        else
            if comSlabBase = 0L then
                comSlabBase <- winVirtualAlloc 0L (int64 MaxComHeaders * ComHdrSize) 0x3000L 4L
            if comSlabBase = 0L || comSlabNext >= MaxComHeaders then 0L
            else
                let p = comSlabBase + int64 comSlabNext * ComHdrSize
                comSlabNext <- comSlabNext + 1
                p
    if ptr <> 0L then
        ptrWrite64 ptr vtbl
        ptrWrite64 (ptr + 8L) (int64 slotId)
        ptrWrite64 (ptr + 16L) (int64 kind)
    ptr

let private freeComHeader (ptr: int64) : unit =
    if ptr <> 0L then
        ptrWrite64 ptr 0L
        ptrWrite64 (ptr + 8L) 0L
        ptrWrite64 (ptr + 16L) 0L
        if comFreeTop >= comFreeStack.Length then
            let newCap = if comFreeStack.Length < 64 then 128 else comFreeStack.Length * 2
            let grown = Array.zeroCreate<int64> newCap
            let mutable i = 0
            while i < comFreeStack.Length do
                grown.[i] <- comFreeStack.[i]
                i <- i + 1
            comFreeStack <- grown
        comFreeStack.[comFreeTop] <- ptr
        comFreeTop <- comFreeTop + 1

let private headerSlot (self: int64) : int =
    if self = 0L then 0 else int (ptrRead64 (self + 8L))

// ---- Managed COM Object Table -----------------------------------------------

type private EndpointInfo =
    { Id: string
      FriendlyName: string
      DeviceDesc: string
      DataFlow: int }

type private AudioClientState =
    { Endpoint: EndpointInfo
      mutable Initialized: bool
      mutable Running: bool
      mutable SampleRate: int
      mutable Channels: int
      mutable BitsPerSample: int
      mutable BlockAlign: int
      mutable IsFloat: bool
      mutable BufferFrames: int
      mutable RingBuf: BufRef option
      mutable RingCapacityFrames: int
      mutable WritePos: int
      mutable ReadPos: int
      mutable PendingFrames: int
      mutable Locked: bool
      mutable LockedPtr: int64
      mutable LockedStartFrame: int
      mutable LockedFrames: int
      mutable TotalWritten: int64
      mutable EventHandle: int64
      mutable Volume: float32
      mutable Muted: bool }

type private ComPayload =
    | ObjClassFactory
    | ObjEnumerator
    | ObjCollection of EndpointInfo[]
    | ObjDevice of EndpointInfo
    | ObjPropStore of EndpointInfo
    | ObjAudioClient of AudioClientState
    | ObjRenderClient of AudioClientState * int // (state, retained client COM ptr)
    | ObjSimpleVolume of AudioClientState * int // (state, retained client COM ptr)

type private ComEntry =
    { mutable Active: bool
      mutable RefCount: int
      mutable Ptr: int64
      mutable Payload: ComPayload }

let mutable private comEntries : ComEntry[] = [||]
let mutable private comEntryCount = 0
let mutable private liveComObjects = 0

let private allocEntry (vtbl: int64) (kind: int) (payload: ComPayload) : int64 =
    let mutable idx = -1
    let mutable i = 0
    while i < comEntryCount && idx < 0 do
        if not comEntries.[i].Active then idx <- i
        i <- i + 1
    if idx < 0 then
        if comEntryCount >= comEntries.Length then
            let newCap = if comEntries.Length < 32 then 64 else comEntries.Length * 2
            let grown = Array.zeroCreate<ComEntry> newCap
            let mutable j = 0
            while j < comEntries.Length do
                grown.[j] <- comEntries.[j]
                j <- j + 1
            comEntries <- grown
        idx <- comEntryCount
        comEntryCount <- comEntryCount + 1
    let slotId = idx + 1
    let ptr = allocComHeader vtbl slotId kind
    if ptr = 0L then 0L
    else
        comEntries.[idx] <- { Active = true; RefCount = 1; Ptr = ptr; Payload = payload }
        liveComObjects <- liveComObjects + 1
        ptr

let private getEntry (self: int64) : ComEntry option =
    let slot = headerSlot self
    if slot <= 0 || slot > comEntryCount then None
    else
        let e = comEntries.[slot - 1]
        if e.Active && e.Ptr = self then Some e else None

let private addRefSlot (slot: int) : int =
    if slot <= 0 || slot > comEntryCount then 0
    else
        let e = comEntries.[slot - 1]
        if e.Active then
            e.RefCount <- e.RefCount + 1
            e.RefCount
        else 0

let rec private releaseSlot (slot: int) : int =
    if slot <= 0 || slot > comEntryCount then 0
    else
        let e = comEntries.[slot - 1]
        if not e.Active then 0
        else
            let rem = e.RefCount - 1
            e.RefCount <- rem
            if rem > 0 then rem
            else
                let ptr = e.Ptr
                let payload = e.Payload
                e.Active <- false
                e.Ptr <- 0L
                liveComObjects <- liveComObjects - 1
                freeComHeader ptr
                match payload with
                | ObjAudioClient st ->
                    // Deterministic off-heap EnvBuf release (cleaner also backs this up if leaked).
                    match st.RingBuf with
                    | Some b ->
                        st.RingBuf <- None
                        EnvironmentBuffers.release b
                    | None -> ()
                | ObjRenderClient (_, parentSlot) ->
                    releaseSlot parentSlot |> ignore
                | ObjSimpleVolume (_, parentSlot) ->
                    releaseSlot parentSlot |> ignore
                | _ -> ()
                0

// ---- Vtable Pointers (populated lazily on first use) ------------------------

let mutable private vtblClassFactory = 0L
let mutable private vtblEnumerator = 0L
let mutable private vtblCollection = 0L
let mutable private vtblDevice = 0L
let mutable private vtblPropStore = 0L
let mutable private vtblAudioClient = 0L
let mutable private vtblRenderClient = 0L
let mutable private vtblSimpleVolume = 0L

// ---- Helper: Format Validation & Mix Format ---------------------------------

let private writeMixFormatAt (dst: int64) : unit =
    // WAVEFORMATEXTENSIBLE (40 bytes): 48000 Hz, 2ch, 32-bit IEEE Float
    ptrWrite16 (dst + 0L) WAVE_FORMAT_EXTENSIBLE // wFormatTag = 0xFFFE
    ptrWrite16 (dst + 2L) 2                      // nChannels = 2
    ptrWrite32 (dst + 4L) 48000                  // nSamplesPerSec = 48000
    ptrWrite32 (dst + 8L) 384000                 // nAvgBytesPerSec = 48000 * 8
    ptrWrite16 (dst + 12L) 8                     // nBlockAlign = 8
    ptrWrite16 (dst + 14L) 32                    // wBitsPerSample = 32
    ptrWrite16 (dst + 16L) 22                    // cbSize = 22
    ptrWrite16 (dst + 18L) 32                    // wValidBitsPerSample = 32
    ptrWrite32 (dst + 20L) 3                     // dwChannelMask = SPEAKER_FRONT_LEFT | SPEAKER_FRONT_RIGHT
    writeGuid (dst + 24L) KSDATAFORMAT_SUBTYPE_IEEE_FLOAT

/// Validate a caller WAVEFORMATEX / WAVEFORMATEXTENSIBLE pointer.
/// Returns Some (sampleRate, channels, bitsPerSample, blockAlign, isFloat) if supported.
let private parseSupportedFormat (pFmt: int64) : (int * int * int * int * bool) option =
    if pFmt = 0L then None
    else
        let tag = readU16 (pFmt + 0L)
        let channels = readU16 (pFmt + 2L)
        let rate = ptrRead32 (pFmt + 4L)
        let blockAlign = readU16 (pFmt + 12L)
        let bits = readU16 (pFmt + 14L)
        let cbSize = readU16 (pFmt + 16L)
        let rateOk = (rate = 48000 || rate = 44100)
        let chOk = (channels = 1 || channels = 2)
        if not (rateOk && chOk) then None
        elif tag = WAVE_FORMAT_PCM && bits = 16 && blockAlign = channels * 2 then
            Some (rate, channels, 16, blockAlign, false)
        elif tag = WAVE_FORMAT_IEEE_FLOAT && bits = 32 && blockAlign = channels * 4 then
            Some (rate, channels, 32, blockAlign, true)
        elif tag = WAVE_FORMAT_EXTENSIBLE && cbSize >= 22 then
            let subAddr = pFmt + 24L
            if guidEq subAddr KSDATAFORMAT_SUBTYPE_IEEE_FLOAT && bits = 32 && blockAlign = channels * 4 then
                Some (rate, channels, 32, blockAlign, true)
            elif guidEq subAddr KSDATAFORMAT_SUBTYPE_PCM && bits = 16 && blockAlign = channels * 2 then
                Some (rate, channels, 16, blockAlign, false)
            else None
        else None

// ---- Sink Delivery Helper (zero-copy directly from off-heap EnvBuf!) --------

let private deliverToSink (st: AudioClientState) (startFrame: int) (frames: int) : unit =
    if frames > 0 then
        match st.RingBuf with
        | None -> ()
        | Some buf ->
            let baseAddr = EnvironmentBuffers.addr buf
            if baseAddr <> 0L then
                let pcmPtr = baseAddr + int64 startFrame * int64 st.BlockAlign
                totalSinkFrames <- totalSinkFrames + int64 frames
                totalSinkCalls <- totalSinkCalls + 1L
                if nativeSinkFn <> 0L then
                    callRaw5 nativeSinkFn pcmPtr (int64 frames) (int64 st.SampleRate) (int64 st.Channels) (int64 st.BitsPerSample) |> ignore
                match managedSinkFn with
                | Some fn -> fn pcmPtr frames st.SampleRate st.Channels st.BitsPerSample
                | None -> ()

let private flushPendingToSink (st: AudioClientState) : unit =
    if st.PendingFrames > 0 then
        let count = st.PendingFrames
        let start = st.ReadPos
        deliverToSink st start count
        st.ReadPos <- (st.ReadPos + count) % st.BufferFrames
        st.PendingFrames <- 0
        if st.ReadPos = st.WritePos then
            st.ReadPos <- 0
            st.WritePos <- 0
        if st.EventHandle <> 0L then
            winSetEvent st.EventHandle |> ignore

// ---- Shared IUnknown COM Methods --------------------------------------------

[<NativeCallable>]
let private comAddRef (self: int64) : int =
    addRefSlot (headerSlot self)

[<NativeCallable>]
let private comRelease (self: int64) : int =
    releaseSlot (headerSlot self)

[<NativeCallable>]
let private comQueryInterface (self: int64) (riid: int64) (ppv: int64) : int =
    if ppv = 0L then E_POINTER
    else
        ptrWrite64 ppv 0L
        if riid = 0L then E_INVALIDARG
        else
            match getEntry self with
            | None -> E_NOINTERFACE
            | Some e ->
                let ok =
                    if guidEq riid IID_IUnknown then true
                    else
                        match e.Payload with
                        | ObjClassFactory -> guidEq riid IID_IClassFactory
                        | ObjEnumerator -> guidEq riid IID_IMMDeviceEnumerator
                        | ObjCollection _ -> guidEq riid IID_IMMDeviceCollection
                        | ObjDevice _ -> guidEq riid IID_IMMDevice
                        | ObjPropStore _ -> guidEq riid IID_IPropertyStore
                        | ObjAudioClient _ -> guidEq riid IID_IAudioClient
                        | ObjRenderClient _ -> guidEq riid IID_IAudioRenderClient
                        | ObjSimpleVolume _ -> guidEq riid IID_ISimpleAudioVolume
                if ok then
                    e.RefCount <- e.RefCount + 1
                    ptrWrite64 ppv self
                    S_OK
                else E_NOINTERFACE

// ---- IClassFactory Methods --------------------------------------------------

[<NativeCallable>]
let private cfCreateInstance (_self: int64) (pUnkOuter: int64) (riid: int64) (ppv: int64) : int =
    if ppv = 0L then E_POINTER
    else
        ptrWrite64 ppv 0L
        if pUnkOuter <> 0L then CLASS_E_NOAGGREGATION
        elif riid = 0L then E_INVALIDARG
        elif guidEq riid IID_IMMDeviceEnumerator || guidEq riid IID_IUnknown then
            let obj = allocEntry vtblEnumerator 2 ObjEnumerator
            if obj = 0L then E_OUTOFMEMORY
            else
                ptrWrite64 ppv obj
                S_OK
        else E_NOINTERFACE

[<NativeCallable>]
let private cfLockServer (_self: int64) (_fLock: int) : int = S_OK

// ---- Endpoint Helpers -------------------------------------------------------

let private renderEndpoint () : EndpointInfo =
    { Id = RenderEndpointId
      FriendlyName = "RBT-OS Audio Render"
      DeviceDesc = "RBT-OS Capability Audio Output"
      DataFlow = EDataFlow_eRender }

let private captureEndpoint () : EndpointInfo =
    { Id = CaptureEndpointId
      FriendlyName = "RBT-OS Audio Capture"
      DeviceDesc = "RBT-OS Capability Microphone Input"
      DataFlow = EDataFlow_eCapture }

// ---- IMMDeviceEnumerator Methods --------------------------------------------

[<NativeCallable>]
let private enumEnumAudioEndpoints (_self: int64) (dataFlow: int) (dwStateMask: int) (ppDevices: int64) : int =
    if ppDevices = 0L then E_POINTER
    else
        ptrWrite64 ppDevices 0L
        if dataFlow = EDataFlow_eCapture && not grantCapture then
            E_ACCESSDENIED
        elif dataFlow = EDataFlow_eRender && not grantRender then
            E_ACCESSDENIED
        elif dataFlow <> EDataFlow_eRender && dataFlow <> EDataFlow_eCapture && dataFlow <> EDataFlow_eAll then
            E_INVALIDARG
        else
            let wantActive = (dwStateMask &&& DEVICE_STATE_ACTIVE) <> 0
            let items =
                if not wantActive then [||]
                elif dataFlow = EDataFlow_eRender then [| renderEndpoint () |]
                elif dataFlow = EDataFlow_eCapture then [| captureEndpoint () |]
                else
                    // eAll: expose ONLY granted streams (never leak ungranted microphone!)
                    if grantRender && grantCapture then [| renderEndpoint (); captureEndpoint () |]
                    elif grantRender then [| renderEndpoint () |]
                    elif grantCapture then [| captureEndpoint () |]
                    else [||]
            let col = allocEntry vtblCollection 3 (ObjCollection items)
            if col = 0L then E_OUTOFMEMORY
            else
                ptrWrite64 ppDevices col
                S_OK

[<NativeCallable>]
let private enumGetDefaultAudioEndpoint (_self: int64) (dataFlow: int) (role: int) (ppEndpoint: int64) : int =
    if ppEndpoint = 0L then E_POINTER
    else
        ptrWrite64 ppEndpoint 0L
        if role < 0 || role > 2 then E_INVALIDARG
        elif dataFlow = EDataFlow_eCapture then
            // STRICT CAPABILITY GATE: refuse ambient microphone capture unless explicitly granted!
            if not grantCapture then E_ACCESSDENIED
            else
                let dev = allocEntry vtblDevice 4 (ObjDevice (captureEndpoint ()))
                if dev = 0L then E_OUTOFMEMORY
                else ptrWrite64 ppEndpoint dev; S_OK
        elif dataFlow = EDataFlow_eRender then
            if not grantRender then E_ACCESSDENIED
            else
                let dev = allocEntry vtblDevice 4 (ObjDevice (renderEndpoint ()))
                if dev = 0L then E_OUTOFMEMORY
                else ptrWrite64 ppEndpoint dev; S_OK
        else E_INVALIDARG

[<NativeCallable>]
let private enumGetDevice (_self: int64) (pwstrId: int64) (ppDevice: int64) : int =
    if ppDevice = 0L then E_POINTER
    else
        ptrWrite64 ppDevice 0L
        if pwstrId = 0L then E_INVALIDARG
        else
            let id = readWideStr pwstrId 256
            if id = RenderEndpointId then
                if not grantRender then E_ACCESSDENIED
                else
                    let dev = allocEntry vtblDevice 4 (ObjDevice (renderEndpoint ()))
                    if dev = 0L then E_OUTOFMEMORY else ptrWrite64 ppDevice dev; S_OK
            elif id = CaptureEndpointId then
                if not grantCapture then E_ACCESSDENIED
                else
                    let dev = allocEntry vtblDevice 4 (ObjDevice (captureEndpoint ()))
                    if dev = 0L then E_OUTOFMEMORY else ptrWrite64 ppDevice dev; S_OK
            else E_NOTFOUND

[<NativeCallable>]
let private enumRegisterNotification (_self: int64) (pClient: int64) : int =
    if pClient = 0L then E_POINTER else S_OK

[<NativeCallable>]
let private enumUnregisterNotification (_self: int64) (pClient: int64) : int =
    if pClient = 0L then E_POINTER else S_OK

// ---- IMMDeviceCollection Methods --------------------------------------------

[<NativeCallable>]
let private colGetCount (self: int64) (pcDevices: int64) : int =
    if pcDevices = 0L then E_POINTER
    else
        match getEntry self with
        | Some { Payload = ObjCollection items } ->
            ptrWrite32 pcDevices items.Length
            S_OK
        | _ -> E_FAIL

[<NativeCallable>]
let private colItem (self: int64) (nDevice: int) (ppDevice: int64) : int =
    if ppDevice = 0L then E_POINTER
    else
        ptrWrite64 ppDevice 0L
        match getEntry self with
        | Some { Payload = ObjCollection items } ->
            if nDevice < 0 || nDevice >= items.Length then E_INVALIDARG
            else
                let dev = allocEntry vtblDevice 4 (ObjDevice items.[nDevice])
                if dev = 0L then E_OUTOFMEMORY
                else ptrWrite64 ppDevice dev; S_OK
        | _ -> E_FAIL

// ---- IMMDevice Methods ------------------------------------------------------

[<NativeCallable>]
let private devActivate (self: int64) (iid: int64) (_dwClsCtx: int) (_pParams: int64) (ppv: int64) : int =
    if ppv = 0L then E_POINTER
    else
        ptrWrite64 ppv 0L
        if iid = 0L then E_INVALIDARG
        else
            match getEntry self with
            | Some { Payload = ObjDevice ep } ->
                if guidEq iid IID_IAudioClient then
                    let st =
                        { Endpoint = ep
                          Initialized = false
                          Running = false
                          SampleRate = 48000
                          Channels = 2
                          BitsPerSample = 32
                          BlockAlign = 8
                          IsFloat = true
                          BufferFrames = 0
                          RingBuf = None
                          RingCapacityFrames = 0
                          WritePos = 0
                          ReadPos = 0
                          PendingFrames = 0
                          Locked = false
                          LockedPtr = 0L
                          LockedStartFrame = 0
                          LockedFrames = 0
                          TotalWritten = 0L
                          EventHandle = 0L
                          Volume = 1.0f
                          Muted = false }
                    let cli = allocEntry vtblAudioClient 6 (ObjAudioClient st)
                    if cli = 0L then E_OUTOFMEMORY
                    else ptrWrite64 ppv cli; S_OK
                else E_NOINTERFACE
            | _ -> E_FAIL

[<NativeCallable>]
let private devOpenPropertyStore (self: int64) (_stgmAccess: int) (ppProps: int64) : int =
    if ppProps = 0L then E_POINTER
    else
        ptrWrite64 ppProps 0L
        match getEntry self with
        | Some { Payload = ObjDevice ep } ->
            let ps = allocEntry vtblPropStore 5 (ObjPropStore ep)
            if ps = 0L then E_OUTOFMEMORY
            else ptrWrite64 ppProps ps; S_OK
        | _ -> E_FAIL

[<NativeCallable>]
let private devGetId (self: int64) (ppstrId: int64) : int =
    if ppstrId = 0L then E_POINTER
    else
        ptrWrite64 ppstrId 0L
        match getEntry self with
        | Some { Payload = ObjDevice ep } ->
            let p = allocCoTaskWide ep.Id
            if p = 0L then E_OUTOFMEMORY
            else ptrWrite64 ppstrId p; S_OK
        | _ -> E_FAIL

[<NativeCallable>]
let private devGetState (self: int64) (pdwState: int64) : int =
    if pdwState = 0L then E_POINTER
    else
        match getEntry self with
        | Some { Payload = ObjDevice _ } ->
            ptrWrite32 pdwState DEVICE_STATE_ACTIVE
            S_OK
        | _ -> E_FAIL

// ---- IPropertyStore Methods -------------------------------------------------

[<NativeCallable>]
let private psGetCount (self: int64) (cProps: int64) : int =
    if cProps = 0L then E_POINTER
    else
        match getEntry self with
        | Some { Payload = ObjPropStore _ } ->
            ptrWrite32 cProps 2
            S_OK
        | _ -> E_FAIL

[<NativeCallable>]
let private psGetAt (self: int64) (iProp: int) (pkey: int64) : int =
    if pkey = 0L then E_POINTER
    else
        match getEntry self with
        | Some { Payload = ObjPropStore _ } ->
            if iProp = 0 then
                writeGuid pkey PKEY_Device_FmtId
                ptrWrite32 (pkey + 16L) PID_Device_FriendlyName
                S_OK
            elif iProp = 1 then
                writeGuid pkey PKEY_Device_FmtId
                ptrWrite32 (pkey + 16L) PID_Device_DeviceDesc
                S_OK
            else E_INVALIDARG
        | _ -> E_FAIL

[<NativeCallable>]
let private psGetValue (self: int64) (key: int64) (pv: int64) : int =
    if key = 0L || pv = 0L then E_POINTER
    else
        // Zero 24-byte PROPVARIANT first
        ptrWrite64 pv 0L
        ptrWrite64 (pv + 8L) 0L
        ptrWrite64 (pv + 16L) 0L
        match getEntry self with
        | Some { Payload = ObjPropStore ep } ->
            if guidEq key PKEY_Device_FmtId then
                let pid = ptrRead32 (key + 16L)
                if pid = PID_Device_FriendlyName then
                    let p = allocCoTaskWide ep.FriendlyName
                    if p = 0L then E_OUTOFMEMORY
                    else
                        ptrWrite16 pv VT_LPWSTR
                        ptrWrite64 (pv + 8L) p
                        S_OK
                elif pid = PID_Device_DeviceDesc then
                    let p = allocCoTaskWide ep.DeviceDesc
                    if p = 0L then E_OUTOFMEMORY
                    else
                        ptrWrite16 pv VT_LPWSTR
                        ptrWrite64 (pv + 8L) p
                        S_OK
                else S_OK // VT_EMPTY
            else S_OK // VT_EMPTY for unknown properties per IPropertyStore spec
        | _ -> E_FAIL

[<NativeCallable>]
let private psSetValue (_self: int64) (_key: int64) (_pv: int64) : int = STG_E_ACCESSDENIED

[<NativeCallable>]
let private psCommit (_self: int64) : int = S_OK

// ---- IAudioClient Methods ---------------------------------------------------

[<NativeCallable>]
let private acInitialize (self: int64) (shareMode: int) (_streamFlags: int) (hnsBufferDuration: int64)
                         (_hnsPeriodicity: int64) (pFormat: int64) (_audioSessionGuid: int64) : int =
    match getEntry self with
    | Some { Payload = ObjAudioClient st } ->
        if st.Initialized then AUDCLNT_E_ALREADY_INITIALIZED
        elif shareMode <> AUDCLNT_SHAREMODE_SHARED && shareMode <> AUDCLNT_SHAREMODE_EXCLUSIVE then E_INVALIDARG
        elif pFormat = 0L then E_POINTER
        else
            match parseSupportedFormat pFormat with
            | None -> AUDCLNT_E_UNSUPPORTED_FORMAT
            | Some (rate, ch, bits, align, isFloat) ->
                // Default 100ms if caller passes 0; convert 100ns units to frames
                let hns = if hnsBufferDuration <= 0L then 1000000L else hnsBufferDuration
                let rawFrames = (hns * int64 rate + 9999999L) / 10000000L
                let frames =
                    if rawFrames < 480L then 480
                    elif rawFrames > 192000L then 192000
                    else int rawFrames
                // Allocate 2x bufferFrames off-heap via EnvBuf so any contiguous GetBuffer slice
                // up to bufferFrames never splits across wrap boundaries!
                let allocFrames = frames * 2
                let bytes = int64 allocFrames * int64 align
                match EnvironmentBuffers.allocRaw bytes with
                | None -> E_OUTOFMEMORY
                | Some buf ->
                    st.SampleRate <- rate
                    st.Channels <- ch
                    st.BitsPerSample <- bits
                    st.BlockAlign <- align
                    st.IsFloat <- isFloat
                    st.BufferFrames <- frames
                    st.RingCapacityFrames <- allocFrames
                    st.RingBuf <- Some buf
                    st.WritePos <- 0
                    st.ReadPos <- 0
                    st.PendingFrames <- 0
                    st.Locked <- false
                    st.TotalWritten <- 0L
                    st.Initialized <- true
                    S_OK
    | _ -> E_FAIL

[<NativeCallable>]
let private acGetBufferSize (self: int64) (pNumBufferFrames: int64) : int =
    if pNumBufferFrames = 0L then E_POINTER
    else
        match getEntry self with
        | Some { Payload = ObjAudioClient st } ->
            if not st.Initialized then AUDCLNT_E_NOT_INITIALIZED
            else
                ptrWrite32 pNumBufferFrames st.BufferFrames
                S_OK
        | _ -> E_FAIL

[<NativeCallable>]
let private acGetStreamLatency (self: int64) (phnsLatency: int64) : int =
    if phnsLatency = 0L then E_POINTER
    else
        match getEntry self with
        | Some { Payload = ObjAudioClient st } ->
            if not st.Initialized then AUDCLNT_E_NOT_INITIALIZED
            else
                ptrWrite64 phnsLatency 100000L // 10ms
                S_OK
        | _ -> E_FAIL

[<NativeCallable>]
let private acGetCurrentPadding (self: int64) (pNumPaddingFrames: int64) : int =
    if pNumPaddingFrames = 0L then E_POINTER
    else
        match getEntry self with
        | Some { Payload = ObjAudioClient st } ->
            if not st.Initialized then AUDCLNT_E_NOT_INITIALIZED
            else
                ptrWrite32 pNumPaddingFrames st.PendingFrames
                S_OK
        | _ -> E_FAIL

[<NativeCallable>]
let private acIsFormatSupported (self: int64) (shareMode: int) (pFormat: int64) (ppClosestMatch: int64) : int =
    if ppClosestMatch <> 0L then ptrWrite64 ppClosestMatch 0L
    if pFormat = 0L then E_POINTER
    elif shareMode <> AUDCLNT_SHAREMODE_SHARED && shareMode <> AUDCLNT_SHAREMODE_EXCLUSIVE then E_INVALIDARG
    else
        match getEntry self with
        | Some { Payload = ObjAudioClient _ } ->
            match parseSupportedFormat pFormat with
            | Some _ -> S_OK
            | None ->
                if shareMode = AUDCLNT_SHAREMODE_SHARED && ppClosestMatch <> 0L then
                    let p = winCoTaskMemAlloc 40L
                    if p = 0L then E_OUTOFMEMORY
                    else
                        writeMixFormatAt p
                        ptrWrite64 ppClosestMatch p
                        S_FALSE
                else AUDCLNT_E_UNSUPPORTED_FORMAT
        | _ -> E_FAIL

[<NativeCallable>]
let private acGetMixFormat (self: int64) (ppDeviceFormat: int64) : int =
    if ppDeviceFormat = 0L then E_POINTER
    else
        ptrWrite64 ppDeviceFormat 0L
        match getEntry self with
        | Some { Payload = ObjAudioClient _ } ->
            let p = winCoTaskMemAlloc 40L
            if p = 0L then E_OUTOFMEMORY
            else
                writeMixFormatAt p
                ptrWrite64 ppDeviceFormat p
                S_OK
        | _ -> E_FAIL

[<NativeCallable>]
let private acGetDevicePeriod (self: int64) (phnsDefault: int64) (phnsMin: int64) : int =
    if phnsDefault = 0L && phnsMin = 0L then E_POINTER
    else
        match getEntry self with
        | Some { Payload = ObjAudioClient _ } ->
            if phnsDefault <> 0L then ptrWrite64 phnsDefault 100000L // 10ms
            if phnsMin <> 0L then ptrWrite64 phnsMin 30000L          // 3ms
            S_OK
        | _ -> E_FAIL

[<NativeCallable>]
let private acStart (self: int64) : int =
    match getEntry self with
    | Some { Payload = ObjAudioClient st } ->
        if not st.Initialized then AUDCLNT_E_NOT_INITIALIZED
        else
            st.Running <- true
            // Flush any pre-rolled frames already submitted before Start() directly to the sink!
            flushPendingToSink st
            S_OK
    | _ -> E_FAIL

[<NativeCallable>]
let private acStop (self: int64) : int =
    match getEntry self with
    | Some { Payload = ObjAudioClient st } ->
        if not st.Initialized then AUDCLNT_E_NOT_INITIALIZED
        else
            st.Running <- false
            S_OK
    | _ -> E_FAIL

[<NativeCallable>]
let private acReset (self: int64) : int =
    match getEntry self with
    | Some { Payload = ObjAudioClient st } ->
        if not st.Initialized then AUDCLNT_E_NOT_INITIALIZED
        elif st.Running then AUDCLNT_E_NOT_STOPPED
        elif st.Locked then AUDCLNT_E_BUFFER_OPERATION_PENDING
        else
            st.WritePos <- 0
            st.ReadPos <- 0
            st.PendingFrames <- 0
            st.TotalWritten <- 0L
            S_OK
    | _ -> E_FAIL

[<NativeCallable>]
let private acSetEventHandle (self: int64) (hEvent: int64) : int =
    if hEvent = 0L then E_INVALIDARG
    else
        match getEntry self with
        | Some { Payload = ObjAudioClient st } ->
            if not st.Initialized then AUDCLNT_E_NOT_INITIALIZED
            else
                st.EventHandle <- hEvent
                S_OK
        | _ -> E_FAIL

[<NativeCallable>]
let private acGetService (self: int64) (riid: int64) (ppv: int64) : int =
    if ppv = 0L then E_POINTER
    else
        ptrWrite64 ppv 0L
        if riid = 0L then E_INVALIDARG
        else
            let parentSlot = headerSlot self
            match getEntry self with
            | Some { Payload = ObjAudioClient st } ->
                if not st.Initialized then AUDCLNT_E_NOT_INITIALIZED
                elif guidEq riid IID_IAudioRenderClient then
                    if st.Endpoint.DataFlow <> EDataFlow_eRender then AUDCLNT_E_WRONG_ENDPOINT_TYPE
                    else
                        addRefSlot parentSlot |> ignore
                        let rc = allocEntry vtblRenderClient 7 (ObjRenderClient (st, parentSlot))
                        if rc = 0L then
                            releaseSlot parentSlot |> ignore
                            E_OUTOFMEMORY
                        else
                            ptrWrite64 ppv rc
                            S_OK
                elif guidEq riid IID_ISimpleAudioVolume then
                    addRefSlot parentSlot |> ignore
                    let sv = allocEntry vtblSimpleVolume 8 (ObjSimpleVolume (st, parentSlot))
                    if sv = 0L then
                        releaseSlot parentSlot |> ignore
                        E_OUTOFMEMORY
                    else
                        ptrWrite64 ppv sv
                        S_OK
                else E_NOINTERFACE
            | _ -> E_FAIL

// ---- IAudioRenderClient Methods (Zero-Copy Off-Heap EnvBuf!) ----------------

[<NativeCallable>]
let private rcGetBuffer (self: int64) (numFramesRequested: int) (ppData: int64) : int =
    if ppData = 0L then E_POINTER
    else
        ptrWrite64 ppData 0L
        match getEntry self with
        | Some { Payload = ObjRenderClient (st, _) } ->
            if not st.Initialized then AUDCLNT_E_NOT_INITIALIZED
            elif st.Locked then AUDCLNT_E_OUT_OF_ORDER
            elif numFramesRequested < 0 || numFramesRequested > st.BufferFrames - st.PendingFrames then
                AUDCLNT_E_BUFFER_TOO_LARGE
            else
                match st.RingBuf with
                | None -> E_FAIL
                | Some buf ->
                    let baseAddr = EnvironmentBuffers.addr buf
                    if baseAddr = 0L then E_FAIL
                    else
                        // Ensure contiguous slice within [0 .. RingCapacityFrames)
                        let startFrame =
                            if st.WritePos + numFramesRequested > st.RingCapacityFrames then
                                if st.PendingFrames = 0 then
                                    st.WritePos <- 0
                                    st.ReadPos <- 0
                                    0
                                else
                                    st.WritePos
                            else st.WritePos
                        if startFrame + numFramesRequested > st.RingCapacityFrames then
                            AUDCLNT_E_BUFFER_TOO_LARGE
                        else
                            let ptr = baseAddr + int64 startFrame * int64 st.BlockAlign
                            st.Locked <- true
                            st.LockedPtr <- ptr
                            st.LockedStartFrame <- startFrame
                            st.LockedFrames <- numFramesRequested
                            ptrWrite64 ppData ptr
                            S_OK
        | _ -> E_FAIL

[<NativeCallable>]
let private rcReleaseBuffer (self: int64) (numFramesWritten: int) (dwFlags: int) : int =
    match getEntry self with
    | Some { Payload = ObjRenderClient (st, _) } ->
        if not st.Initialized then AUDCLNT_E_NOT_INITIALIZED
        elif not st.Locked then AUDCLNT_E_OUT_OF_ORDER
        elif numFramesWritten < 0 || numFramesWritten > st.LockedFrames then AUDCLNT_E_INVALID_SIZE
        else
            let startFrame = st.LockedStartFrame
            st.Locked <- false
            st.LockedPtr <- 0L
            st.LockedFrames <- 0
            if numFramesWritten > 0 then
                if (dwFlags &&& AUDCLNT_BUFFERFLAGS_SILENT) <> 0 then
                    match st.RingBuf with
                    | Some buf ->
                        let byteOff = int64 startFrame * int64 st.BlockAlign
                        let byteLen = int64 numFramesWritten * int64 st.BlockAlign
                        EnvironmentBuffers.fillBytes buf byteOff byteLen 0uy |> ignore
                    | None -> ()
                st.TotalWritten <- st.TotalWritten + int64 numFramesWritten
                st.WritePos <- startFrame + numFramesWritten
                st.PendingFrames <- st.PendingFrames + numFramesWritten
                if st.Running then
                    flushPendingToSink st
            S_OK
    | _ -> E_FAIL

// ---- ISimpleAudioVolume Methods ---------------------------------------------

[<NativeCallable>]
let private svSetMasterVolume (self: int64) (fLevel: float32) (_eventCtx: int64) : int =
    match getEntry self with
    | Some { Payload = ObjSimpleVolume (st, _) } ->
        if not (fLevel >= 0.0f && fLevel <= 1.0f) then E_INVALIDARG
        else
            st.Volume <- fLevel
            S_OK
    | _ -> E_FAIL

[<NativeCallable>]
let private svGetMasterVolume (self: int64) (pfLevel: int64) : int =
    if pfLevel = 0L then E_POINTER
    else
        match getEntry self with
        | Some { Payload = ObjSimpleVolume (st, _) } ->
            ptrWrite32 pfLevel (float32ToBits st.Volume)
            S_OK
        | _ -> E_FAIL

[<NativeCallable>]
let private svSetMute (self: int64) (bMute: int) (_eventCtx: int64) : int =
    match getEntry self with
    | Some { Payload = ObjSimpleVolume (st, _) } ->
        st.Muted <- (bMute <> 0)
        S_OK
    | _ -> E_FAIL

[<NativeCallable>]
let private svGetMute (self: int64) (pbMute: int64) : int =
    if pbMute = 0L then E_POINTER
    else
        match getEntry self with
        | Some { Payload = ObjSimpleVolume (st, _) } ->
            ptrWrite32 pbMute (if st.Muted then 1 else 0)
            S_OK
        | _ -> E_FAIL

// ---- Vtable Initialization (Non-moving VirtualAlloc page) -------------------

let private setSlot (vtbl: int64) (idx: int) (fn: int64) : unit =
    ptrWrite64 (vtbl + int64 idx * 8L) fn

let ensureWasapiVtables () : unit =
    if vtblClassFactory = 0L then
        let page = winVirtualAlloc 0L 4096L 0x3000L 4L
        if page <> 0L then
            let qi = nativeFnPtr comQueryInterface
            let ar = nativeFnPtr comAddRef
            let rl = nativeFnPtr comRelease

            // 1. IClassFactory (5 slots = 40 bytes) at +0
            let vcf = page + 0L
            setSlot vcf 0 qi; setSlot vcf 1 ar; setSlot vcf 2 rl
            setSlot vcf 3 (nativeFnPtr cfCreateInstance)
            setSlot vcf 4 (nativeFnPtr cfLockServer)
            vtblClassFactory <- vcf

            // 2. IMMDeviceEnumerator (8 slots = 64 bytes) at +64
            let ven = page + 64L
            setSlot ven 0 qi; setSlot ven 1 ar; setSlot ven 2 rl
            setSlot ven 3 (nativeFnPtr enumEnumAudioEndpoints)
            setSlot ven 4 (nativeFnPtr enumGetDefaultAudioEndpoint)
            setSlot ven 5 (nativeFnPtr enumGetDevice)
            setSlot ven 6 (nativeFnPtr enumRegisterNotification)
            setSlot ven 7 (nativeFnPtr enumUnregisterNotification)
            vtblEnumerator <- ven

            // 3. IMMDeviceCollection (5 slots = 40 bytes) at +144
            let vcol = page + 144L
            setSlot vcol 0 qi; setSlot vcol 1 ar; setSlot vcol 2 rl
            setSlot vcol 3 (nativeFnPtr colGetCount)
            setSlot vcol 4 (nativeFnPtr colItem)
            vtblCollection <- vcol

            // 4. IMMDevice (7 slots = 56 bytes) at +208
            let vdev = page + 208L
            setSlot vdev 0 qi; setSlot vdev 1 ar; setSlot vdev 2 rl
            setSlot vdev 3 (nativeFnPtr devActivate)
            setSlot vdev 4 (nativeFnPtr devOpenPropertyStore)
            setSlot vdev 5 (nativeFnPtr devGetId)
            setSlot vdev 6 (nativeFnPtr devGetState)
            vtblDevice <- vdev

            // 5. IPropertyStore (8 slots = 64 bytes) at +288
            let vps = page + 288L
            setSlot vps 0 qi; setSlot vps 1 ar; setSlot vps 2 rl
            setSlot vps 3 (nativeFnPtr psGetCount)
            setSlot vps 4 (nativeFnPtr psGetAt)
            setSlot vps 5 (nativeFnPtr psGetValue)
            setSlot vps 6 (nativeFnPtr psSetValue)
            setSlot vps 7 (nativeFnPtr psCommit)
            vtblPropStore <- vps

            // 6. IAudioClient (15 slots = 120 bytes) at +368
            let vac = page + 368L
            setSlot vac 0 qi; setSlot vac 1 ar; setSlot vac 2 rl
            setSlot vac 3 (nativeFnPtr acInitialize)
            setSlot vac 4 (nativeFnPtr acGetBufferSize)
            setSlot vac 5 (nativeFnPtr acGetStreamLatency)
            setSlot vac 6 (nativeFnPtr acGetCurrentPadding)
            setSlot vac 7 (nativeFnPtr acIsFormatSupported)
            setSlot vac 8 (nativeFnPtr acGetMixFormat)
            setSlot vac 9 (nativeFnPtr acGetDevicePeriod)
            setSlot vac 10 (nativeFnPtr acStart)
            setSlot vac 11 (nativeFnPtr acStop)
            setSlot vac 12 (nativeFnPtr acReset)
            setSlot vac 13 (nativeFnPtr acSetEventHandle)
            setSlot vac 14 (nativeFnPtr acGetService)
            vtblAudioClient <- vac

            // 7. IAudioRenderClient (5 slots = 40 bytes) at +512
            let vrc = page + 512L
            setSlot vrc 0 qi; setSlot vrc 1 ar; setSlot vrc 2 rl
            setSlot vrc 3 (nativeFnPtr rcGetBuffer)
            setSlot vrc 4 (nativeFnPtr rcReleaseBuffer)
            vtblRenderClient <- vrc

            // 8. ISimpleAudioVolume (7 slots = 56 bytes) at +576
            let vsv = page + 576L
            setSlot vsv 0 qi; setSlot vsv 1 ar; setSlot vsv 2 rl
            setSlot vsv 3 (nativeFnPtr svSetMasterVolume)
            setSlot vsv 4 (nativeFnPtr svGetMasterVolume)
            setSlot vsv 5 (nativeFnPtr svSetMute)
            setSlot vsv 6 (nativeFnPtr svGetMute)
            vtblSimpleVolume <- vsv

// ---- mmdevapi.dll COM Class Object Entrypoints (dispatched by ComDispatch) --

let mmdevapiDllGetClassObject (rclsid: int64) (riid: int64) (ppv: int64) : int =
    if ppv = 0L then E_POINTER
    else
        ptrWrite64 ppv 0L
        if rclsid = 0L || riid = 0L then E_INVALIDARG
        elif not (guidEq rclsid CLSID_MMDeviceEnumerator) then CLASS_E_CLASSNOTAVAILABLE
        elif not (guidEq riid IID_IClassFactory || guidEq riid IID_IUnknown) then E_NOINTERFACE
        else
            ensureWasapiVtables ()
            let cf = allocEntry vtblClassFactory 1 ObjClassFactory
            if cf = 0L then E_OUTOFMEMORY
            else
                ptrWrite64 ppv cf
                S_OK

let mmdevapiDllCanUnloadNow () : int =
    if liveComObjects = 0 then S_OK else S_FALSE

// ---- avrt.dll (Multimedia Class Scheduler Service) --------------------------

type private AvrtEntry =
    { mutable Active: bool
      mutable TaskName: string
      mutable TaskIndex: int
      mutable Priority: int }

let [<Literal>] private AvrtHandleBase = 0x52415600L // "RAV\0"
let mutable private avrtSlots : AvrtEntry[] = [||]
let mutable private avrtCount = 0
let mutable private nextAvrtTaskIndex = 1

let private registerAvrtTask (taskName: string) (pTaskIndex: int64) : int64 =
    if taskName.Length = 0 || pTaskIndex = 0L then
        winSetLastError (int64 ERROR_INVALID_PARAMETER)
        0L
    else
        let reqIdx = ptrRead32 pTaskIndex
        let assignedIdx =
            if reqIdx = 0 then
                let n = nextAvrtTaskIndex
                nextAvrtTaskIndex <- n + 1
                ptrWrite32 pTaskIndex n
                n
            else reqIdx
        let mutable idx = -1
        let mutable i = 0
        while i < avrtCount && idx < 0 do
            if not avrtSlots.[i].Active then idx <- i
            i <- i + 1
        if idx < 0 then
            if avrtCount >= avrtSlots.Length then
                let newCap = if avrtSlots.Length < 16 then 32 else avrtSlots.Length * 2
                let grown = Array.zeroCreate<AvrtEntry> newCap
                let mutable j = 0
                while j < avrtSlots.Length do
                    grown.[j] <- avrtSlots.[j]
                    j <- j + 1
                avrtSlots <- grown
            idx <- avrtCount
            avrtCount <- avrtCount + 1
        avrtSlots.[idx] <- { Active = true; TaskName = taskName; TaskIndex = assignedIdx; Priority = 0 }
        AvrtHandleBase + int64 (idx + 1)

let private tryGetAvrtSlot (h: int64) : int =
    let off = h - AvrtHandleBase
    if off >= 1L && off <= int64 avrtCount then
        let idx = int off - 1
        if avrtSlots.[idx].Active then idx else -1
    else -1

#if RBT_NT
[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_AvSetMmThreadCharacteristicsW")>]
#endif
let avSetMmThreadCharacteristicsW (taskName: int64) (taskIndex: int64) : int64 =
    if taskName = 0L || taskIndex = 0L then
        winSetLastError (int64 ERROR_INVALID_PARAMETER)
        0L
    else
        registerAvrtTask (readWideStr taskName 128) taskIndex

#if RBT_NT
[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_AvSetMmThreadCharacteristicsA")>]
#endif
let avSetMmThreadCharacteristicsA (taskName: int64) (taskIndex: int64) : int64 =
    if taskName = 0L || taskIndex = 0L then
        winSetLastError (int64 ERROR_INVALID_PARAMETER)
        0L
    else
        registerAvrtTask (readAnsiStr taskName 128) taskIndex

#if RBT_NT
[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_AvSetMmMaxThreadCharacteristicsW")>]
#endif
let avSetMmMaxThreadCharacteristicsW (firstTask: int64) (_secondTask: int64) (taskIndex: int64) : int64 =
    if firstTask = 0L || taskIndex = 0L then
        winSetLastError (int64 ERROR_INVALID_PARAMETER)
        0L
    else
        registerAvrtTask (readWideStr firstTask 128) taskIndex

#if RBT_NT
[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_AvRevertMmThreadCharacteristics")>]
#endif
let avRevertMmThreadCharacteristics (avrtHandle: int64) : int =
    let idx = tryGetAvrtSlot avrtHandle
    if idx < 0 then
        winSetLastError (int64 ERROR_INVALID_HANDLE)
        0
    else
        avrtSlots.[idx].Active <- false
        1

#if RBT_NT
[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_AvSetMmThreadPriority")>]
#endif
let avSetMmThreadPriority (avrtHandle: int64) (priority: int) : int =
    let idx = tryGetAvrtSlot avrtHandle
    if idx < 0 then
        winSetLastError (int64 ERROR_INVALID_HANDLE)
        0
    elif priority < -2 || priority > 2 then
        winSetLastError (int64 ERROR_INVALID_PARAMETER)
        0
    else
        avrtSlots.[idx].Priority <- priority
        1

#if RBT_NT
[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_AvQuerySystemResponsiveness")>]
#endif
let avQuerySystemResponsiveness (avrtHandle: int64) (pResponsiveness: int64) : int =
    let idx = tryGetAvrtSlot avrtHandle
    if idx < 0 then
        winSetLastError (int64 ERROR_INVALID_HANDLE)
        0
    elif pResponsiveness = 0L then
        winSetLastError (int64 ERROR_INVALID_PARAMETER)
        0
    else
        ptrWrite32 pResponsiveness 20 // 20% default multimedia responsiveness
        1

// ---- xinput1_4.dll (Win10 Gamepad Capability-Scoped API) --------------------

type private PadSeat =
    { mutable Connected: bool
      mutable Packet: int
      mutable Buttons: int
      mutable LeftTrigger: int
      mutable RightTrigger: int
      mutable ThumbLX: int
      mutable ThumbLY: int
      mutable ThumbRX: int
      mutable ThumbRY: int
      mutable LeftMotor: int
      mutable RightMotor: int }

let mutable private xinputEnabled = true
let mutable private xinputSeats : PadSeat[] = [||]

let private ensureXInputSeats () : unit =
    if xinputSeats.Length = 0 then
        let arr = Array.zeroCreate<PadSeat> 4
        let mutable i = 0
        while i < 4 do
            arr.[i] <-
                { Connected = false; Packet = 0; Buttons = 0
                  LeftTrigger = 0; RightTrigger = 0
                  ThumbLX = 0; ThumbLY = 0; ThumbRX = 0; ThumbRY = 0
                  LeftMotor = 0; RightMotor = 0 }
            i <- i + 1
        xinputSeats <- arr

let setPadState (userIndex: int) (connected: bool) (buttons: int) (lt: int) (rt: int)
                (lx: int) (ly: int) (rx: int) (ry: int) : unit =
    ensureXInputSeats ()
    if userIndex >= 0 && userIndex < 4 then
        let s = xinputSeats.[userIndex]
        s.Connected <- connected
        s.Packet <- s.Packet + 1
        s.Buttons <- buttons &&& 0xFFFF
        s.LeftTrigger <- lt &&& 0xFF
        s.RightTrigger <- rt &&& 0xFF
        s.ThumbLX <- lx
        s.ThumbLY <- ly
        s.ThumbRX <- rx
        s.ThumbRY <- ry

let getPadMotors (userIndex: int) : int * int =
    ensureXInputSeats ()
    if userIndex >= 0 && userIndex < 4 then
        xinputSeats.[userIndex].LeftMotor, xinputSeats.[userIndex].RightMotor
    else 0, 0

#if RBT_NT
[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_XInputGetState")>]
#endif
let xinputGetState (dwUserIndex: int) (pState: int64) : int =
    ensureXInputSeats ()
    if dwUserIndex < 0 || dwUserIndex >= 4 || pState = 0L then ERROR_BAD_ARGUMENTS
    else
        let s = xinputSeats.[dwUserIndex]
        if not s.Connected then ERROR_DEVICE_NOT_CONNECTED
        else
            ptrWrite32 pState s.Packet
            if xinputEnabled then
                ptrWrite16 (pState + 4L) s.Buttons
                ptrWrite8 (pState + 6L) s.LeftTrigger
                ptrWrite8 (pState + 7L) s.RightTrigger
                ptrWrite16 (pState + 8L) s.ThumbLX
                ptrWrite16 (pState + 10L) s.ThumbLY
                ptrWrite16 (pState + 12L) s.ThumbRX
                ptrWrite16 (pState + 14L) s.ThumbRY
            else
                ptrWrite32 (pState + 4L) 0
                ptrWrite64 (pState + 8L) 0L
            ERROR_SUCCESS

#if RBT_NT
[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_XInputSetState")>]
#endif
let xinputSetState (dwUserIndex: int) (pVibration: int64) : int =
    ensureXInputSeats ()
    if dwUserIndex < 0 || dwUserIndex >= 4 || pVibration = 0L then ERROR_BAD_ARGUMENTS
    else
        let s = xinputSeats.[dwUserIndex]
        if not s.Connected then ERROR_DEVICE_NOT_CONNECTED
        else
            if xinputEnabled then
                s.LeftMotor <- readU16 pVibration
                s.RightMotor <- readU16 (pVibration + 2L)
            else
                s.LeftMotor <- 0
                s.RightMotor <- 0
            ERROR_SUCCESS

#if RBT_NT
[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_XInputGetCapabilities")>]
#endif
let xinputGetCapabilities (dwUserIndex: int) (dwFlags: int) (pCapabilities: int64) : int =
    ensureXInputSeats ()
    if dwUserIndex < 0 || dwUserIndex >= 4 || (dwFlags <> 0 && dwFlags <> 1) || pCapabilities = 0L then
        ERROR_BAD_ARGUMENTS
    else
        let s = xinputSeats.[dwUserIndex]
        if not s.Connected then ERROR_DEVICE_NOT_CONNECTED
        else
            // XINPUT_CAPABILITIES (20 bytes)
            ptrWrite8 (pCapabilities + 0L) XINPUT_DEVTYPE_GAMEPAD
            ptrWrite8 (pCapabilities + 1L) XINPUT_DEVSUBTYPE_GAMEPAD
            ptrWrite16 (pCapabilities + 2L) 0
            // Supported buttons/axes mask (XINPUT_GAMEPAD: 12 bytes at +4)
            ptrWrite16 (pCapabilities + 4L) 0xF3FF
            ptrWrite8 (pCapabilities + 6L) 0xFF
            ptrWrite8 (pCapabilities + 7L) 0xFF
            ptrWrite16 (pCapabilities + 8L) 0xFFC0
            ptrWrite16 (pCapabilities + 10L) 0xFFC0
            ptrWrite16 (pCapabilities + 12L) 0xFFC0
            ptrWrite16 (pCapabilities + 14L) 0xFFC0
            // Vibration (4 bytes at +16)
            ptrWrite16 (pCapabilities + 16L) 0xFF00
            ptrWrite16 (pCapabilities + 18L) 0xFF00
            ERROR_SUCCESS

#if RBT_NT
[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_XInputGetAudioDeviceIds")>]
#endif
let xinputGetAudioDeviceIds (dwUserIndex: int) (pRenderDeviceId: int64) (pRenderCount: int64)
                            (pCaptureDeviceId: int64) (pCaptureCount: int64) : int =
    ensureXInputSeats ()
    if dwUserIndex < 0 || dwUserIndex >= 4 then ERROR_BAD_ARGUMENTS
    else
        let s = xinputSeats.[dwUserIndex]
        if not s.Connected then ERROR_DEVICE_NOT_CONNECTED
        else
            let mutable status = ERROR_SUCCESS
            if pRenderCount <> 0L then
                let cap = ptrRead32 pRenderCount
                if grantRender then
                    let needed = RenderEndpointId.Length + 1
                    ptrWrite32 pRenderCount needed
                    if pRenderDeviceId <> 0L then
                        if cap < needed then status <- ERROR_INSUFFICIENT_BUFFER
                        else writeWideStr pRenderDeviceId cap RenderEndpointId |> ignore
                else
                    ptrWrite32 pRenderCount 0
                    if pRenderDeviceId <> 0L && cap > 0 then ptrWrite16 pRenderDeviceId 0
            if pCaptureCount <> 0L then
                let cap = ptrRead32 pCaptureCount
                // Respect capture capability gate: zero ambient microphone disclosure!
                if grantCapture then
                    let needed = CaptureEndpointId.Length + 1
                    ptrWrite32 pCaptureCount needed
                    if pCaptureDeviceId <> 0L then
                        if cap < needed then status <- ERROR_INSUFFICIENT_BUFFER
                        else writeWideStr pCaptureDeviceId cap CaptureEndpointId |> ignore
                else
                    ptrWrite32 pCaptureCount 0
                    if pCaptureDeviceId <> 0L && cap > 0 then ptrWrite16 pCaptureDeviceId 0
            status

#if RBT_NT
[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_XInputGetBatteryInformation")>]
#endif
let xinputGetBatteryInformation (dwUserIndex: int) (devType: int) (pBatteryInfo: int64) : int =
    ensureXInputSeats ()
    if dwUserIndex < 0 || dwUserIndex >= 4 || pBatteryInfo = 0L then ERROR_BAD_ARGUMENTS
    else
        let s = xinputSeats.[dwUserIndex]
        if not s.Connected then ERROR_DEVICE_NOT_CONNECTED
        else
            if devType = 0 then // BATTERY_DEVTYPE_GAMEPAD
                ptrWrite8 (pBatteryInfo + 0L) BATTERY_TYPE_WIRED
                ptrWrite8 (pBatteryInfo + 1L) BATTERY_LEVEL_FULL
            else
                ptrWrite8 (pBatteryInfo + 0L) BATTERY_TYPE_DISCONNECTED
                ptrWrite8 (pBatteryInfo + 1L) 0
            ERROR_SUCCESS

#if RBT_NT
[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_XInputGetKeystroke")>]
#endif
let xinputGetKeystroke (dwUserIndex: int) (_dwReserved: int) (pKeystroke: int64) : int =
    ensureXInputSeats ()
    if (dwUserIndex < 0 || (dwUserIndex >= 4 && dwUserIndex <> 255)) || pKeystroke = 0L then
        ERROR_BAD_ARGUMENTS
    else
        if dwUserIndex < 4 && not xinputSeats.[dwUserIndex].Connected then ERROR_DEVICE_NOT_CONNECTED
        else ERROR_EMPTY

#if RBT_NT
[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_XInputEnable")>]
#endif
let xinputEnable (enable: int) : unit =
    ensureXInputSeats ()
    xinputEnabled <- (enable <> 0)
    if not xinputEnabled then
        let mutable i = 0
        while i < 4 do
            xinputSeats.[i].LeftMotor <- 0
            xinputSeats.[i].RightMotor <- 0
            i <- i + 1

// ---- Private Diagnostic / Capability Grant Hooks (rbt_nt.dll only) ----------

#if RBT_NT
[<UnmanagedCallersOnly(EntryPoint = "rbt_wasapi_set_grants")>]
#endif
let rbtWasapiSetGrants (allowRender: int) (allowCapture: int) : unit =
    grantRender <- (allowRender <> 0)
    grantCapture <- (allowCapture <> 0)

#if RBT_NT
[<UnmanagedCallersOnly(EntryPoint = "rbt_wasapi_set_render_sink")>]
#endif
let rbtWasapiSetRenderSink (sinkFn: int64) : unit =
    nativeSinkFn <- sinkFn

#if RBT_NT
[<UnmanagedCallersOnly(EntryPoint = "rbt_wasapi_get_sink_frames")>]
#endif
let rbtWasapiGetSinkFrames () : int64 =
    totalSinkFrames

#if RBT_NT
[<UnmanagedCallersOnly(EntryPoint = "rbt_wasapi_reset_stats")>]
#endif
let rbtWasapiResetStats () : unit =
    totalSinkFrames <- 0L
    totalSinkCalls <- 0L

#if RBT_NT
[<UnmanagedCallersOnly(EntryPoint = "rbt_wasapi_envbuf_live")>]
#endif
let rbtWasapiEnvBufLive () : int64 =
    let _ = EnvironmentBuffers.collectAndDrain ()
    let st = EnvironmentBuffers.stats ()
    int64 st.LiveBuffers

#if RBT_NT
[<UnmanagedCallersOnly(EntryPoint = "rbt_xinput_set_pad")>]
#endif
let rbtXInputSetPad (userIndex: int) (connected: int) (buttons: int) (lt: int) (rt: int)
                    (lx: int) (ly: int) (rx: int) (ry: int) : unit =
    setPadState userIndex (connected <> 0) buttons lt rt lx ly rx ry

#if RBT_NT
[<UnmanagedCallersOnly(EntryPoint = "rbt_xinput_get_motors")>]
#endif
let rbtXInputGetMotors (userIndex: int) : int =
    let l, r = getPadMotors userIndex
    (l &&& 0xFFFF) ||| ((r &&& 0xFFFF) <<< 16)

// ---- Direct Host/FSI Entry Points for Managed Tests -------------------------

let hostCreateEnumerator () : int64 =
    ensureWasapiVtables ()
    allocEntry vtblEnumerator 2 ObjEnumerator

let hostGetDefaultEndpoint (enumPtr: int64) (dataFlow: int) (role: int) (ppDev: int64) : int =
    enumGetDefaultAudioEndpoint enumPtr dataFlow role ppDev

let hostEnumEndpoints (enumPtr: int64) (dataFlow: int) (mask: int) (ppCol: int64) : int =
    enumEnumAudioEndpoints enumPtr dataFlow mask ppCol

let hostColGetCount (colPtr: int64) (pCount: int64) : int = colGetCount colPtr pCount
let hostColItem (colPtr: int64) (idx: int) (ppDev: int64) : int = colItem colPtr idx ppDev
let hostDevActivate (devPtr: int64) (iid: int64) (ppv: int64) : int = devActivate devPtr iid 1 0L ppv
let hostDevGetId (devPtr: int64) (ppStr: int64) : int = devGetId devPtr ppStr
let hostDevOpenProps (devPtr: int64) (ppProps: int64) : int = devOpenPropertyStore devPtr 0 ppProps
let hostPropGetValue (psPtr: int64) (pkey: int64) (pv: int64) : int = psGetValue psPtr pkey pv
let hostAcGetMixFormat (acPtr: int64) (ppFmt: int64) : int = acGetMixFormat acPtr ppFmt
let hostAcInitialize (acPtr: int64) (share: int) (flags: int) (hnsDur: int64) (hnsPer: int64) (pFmt: int64) : int =
    acInitialize acPtr share flags hnsDur hnsPer pFmt 0L
let hostAcGetBufferSize (acPtr: int64) (pFrames: int64) : int = acGetBufferSize acPtr pFrames
let hostAcGetPadding (acPtr: int64) (pPad: int64) : int = acGetCurrentPadding acPtr pPad
let hostAcGetService (acPtr: int64) (iid: int64) (ppv: int64) : int = acGetService acPtr iid ppv
let hostAcStart (acPtr: int64) : int = acStart acPtr
let hostAcStop (acPtr: int64) : int = acStop acPtr
let hostRcGetBuffer (rcPtr: int64) (frames: int) (ppData: int64) : int = rcGetBuffer rcPtr frames ppData
let hostRcReleaseBuffer (rcPtr: int64) (frames: int) (flags: int) : int = rcReleaseBuffer rcPtr frames flags
let hostSvSetVolume (svPtr: int64) (vol: float32) : int = svSetMasterVolume svPtr vol 0L
let hostSvGetVolume (svPtr: int64) (pVol: int64) : int = svGetMasterVolume svPtr pVol
let hostSvSetMute (svPtr: int64) (m: int) : int = svSetMute svPtr m 0L
let hostSvGetMute (svPtr: int64) (pM: int64) : int = svGetMute svPtr pM
let hostComRelease (ptr: int64) : int = comRelease ptr
let hostLiveComObjects () : int = liveComObjects
