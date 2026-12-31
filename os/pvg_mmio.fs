module PvgMmio

// ============================================================================
// Phase 3: Pure-F# apple-gfx-mmio (PGDevice / ParavirtualizedGraphics MMIO)
// + First-Class PVG-TRACE Off-Heap Recorder, Binary Codec, Pretty-Printer &
// Deterministic Offline Replayer + Clean PvgFrontend Boundary for Phase 4.
//
// Enables blind bare-metal M1 macOS GPU bringup & offline replay on vst:
//   - Register bank + submission/completion ring + IOSurface table +
//     task-memory table + doorbell/IRQ dispatcher.
//   - Automatic Apple AIR metallib ("MTLB") and LLVM bitcode ("BC\xC0\xDE" /
//     0x0B17C0DE) shader blob detection & capture into PVG-TRACE.
//   - Off-heap trace storage (BufH + GC cleaner in RBT-OS kernel mode, clean
//     in-memory byte store in HOST_TEST) -> exportable self-contained binary
//     PVG-TRACE format ("PVGT" v1).
//   - Deterministic replayer driving any PvgFrontend (Phase 4 rbt-gpu
//     AirReader.fs -> AgxIsa / SpirV) identically to live guest execution!
//
// Obeys os/ARCHITECTURE.md strictly:
//   - Idiomatic F# DUs & records, ZERO [<NoAlloc>], ZERO mutable globals.
//   - Zero ambient authority: GuestDma, IrqSink, ClockSource, OffHeapByteStore,
//     and PvgFrontend are injected explicitly at construction.
// ============================================================================

open VmAppleAdt

// ---- Constants & Register Offsets ------------------------------------------

[<Literal>]
let PVG_MAGIC = 0x50564731u          // "PVG1"
[<Literal>]
let PVG_VERSION = 0x00010002u        // PGDevice v1.2

[<Literal>]
let PVG_FEAT_IOSURFACE = 0x01u
[<Literal>]
let PVG_FEAT_TASK_MEMORY = 0x02u
[<Literal>]
let PVG_FEAT_AIR_METALLIB = 0x04u
[<Literal>]
let PVG_FEAT_COMPUTE = 0x08u
[<Literal>]
let PVG_FEAT_MULTI_DISPLAY = 0x10u
[<Literal>]
let PVG_FEAT_TRACE = 0x20u

[<Literal>]
let PVG_STATUS_READY = 0x01u
[<Literal>]
let PVG_STATUS_RING_ENABLED = 0x02u
[<Literal>]
let PVG_STATUS_IRQ_PENDING = 0x04u
[<Literal>]
let PVG_STATUS_FAULT = 0x08u

[<Literal>]
let PVG_CTRL_RESET = 0x01u
[<Literal>]
let PVG_CTRL_ENABLE_RING = 0x02u
[<Literal>]
let PVG_CTRL_ENABLE_IRQ = 0x04u

[<Literal>]
let PVG_INT_COMPLETION = 0x01u
[<Literal>]
let PVG_INT_PRESENT = 0x02u
[<Literal>]
let PVG_INT_FENCE = 0x04u
[<Literal>]
let PVG_INT_ERROR = 0x08u

// MMIO register offsets (0x0000..0xFFFF)
[<Literal>]
let OFF_MAGIC = 0x0000
[<Literal>]
let OFF_VERSION = 0x0004
[<Literal>]
let OFF_FEATURES = 0x0008
[<Literal>]
let OFF_STATUS = 0x000C
[<Literal>]
let OFF_CTRL = 0x0010
[<Literal>]
let OFF_INT_STATUS = 0x0014
[<Literal>]
let OFF_INT_MASK = 0x0018
[<Literal>]
let OFF_CMD_RING_IPA_LO = 0x0020
[<Literal>]
let OFF_CMD_RING_IPA_HI = 0x0024
[<Literal>]
let OFF_CMD_RING_SIZE = 0x0028
[<Literal>]
let OFF_CMD_RING_HEAD = 0x002C
[<Literal>]
let OFF_CMD_RING_TAIL = 0x0030
[<Literal>]
let OFF_COMP_RING_IPA_LO = 0x0038
[<Literal>]
let OFF_COMP_RING_IPA_HI = 0x003C
[<Literal>]
let OFF_COMP_RING_SIZE = 0x0040
[<Literal>]
let OFF_COMP_RING_HEAD = 0x0044
[<Literal>]
let OFF_COMP_RING_TAIL = 0x0048
[<Literal>]
let OFF_DOORBELL = 0x0050
[<Literal>]
let OFF_LAST_FENCE_LO = 0x0058
[<Literal>]
let OFF_LAST_FENCE_HI = 0x005C
[<Literal>]
let OFF_DISPLAY_WIDTH = 0x0060
[<Literal>]
let OFF_DISPLAY_HEIGHT = 0x0064
[<Literal>]
let OFF_DISPLAY_SCALE = 0x0068
[<Literal>]
let OFF_SURFACE_COUNT = 0x0070
[<Literal>]
let OFF_TASKMEM_COUNT = 0x0074
[<Literal>]
let OFF_TRACE_EVENTS = 0x0080
[<Literal>]
let OFF_TRACE_BYTES = 0x0084

// Real Apple ParavirtualizedGraphics.framework (`_PGDevice`) MMIO offsets (32-bit LE, verified live on Apple M1 macOS 27.2.1)
[<Literal>]
let PG_REG_ENABLE_FIFO              = 0x1000 // W:  -[_PGDevice enableFifo]
[<Literal>]
let PG_REG_FIFO_LENGTH              = 0x1004 // W:  -[_PGDevice setFifoLength:]
[<Literal>]
let PG_REG_FIFO_WRITTEN             = 0x1008 // W:  -[_PGDevice setFifoWritten:]
[<Literal>]
let PG_REG_FIFO_START               = 0x1010 // W:  -[_PGDevice setFifoStart:]
[<Literal>]
let PG_REG_ROOT_PAGE                = 0x101C // RW: -[_PGDevice setRootPage:] (4KiB PFN)
[<Literal>]
let PG_REG_WAKE_FIFO                = 0x1020 // W:  -[_PGDevice wakeFifo:]
[<Literal>]
let PG_REG_RESUME_FIFO              = 0x1024 // W:  -[_PGDevice resumeFifo]
[<Literal>]
let PG_REG_RESUME_CHILD_FIFO        = 0x1028 // W:  -[_PGDevice resumeChildFifo:]
[<Literal>]
let PG_REG_READ_INT_FAULT           = 0x102C // R:  -[_PGDevice readInterruptFault]
[<Literal>]
let PG_REG_FIFO_BASE_PAGE           = 0x1030 // W:  -[_PGDevice setFifoBasePage:]
[<Literal>]
let PG_REG_BINARY_VERSION           = 0x1034 // RW: -[_PGDevice setBinaryVersion:] (1..6 -> 0x80000000|ver)
[<Literal>]
let PG_REG_FIFO_FAULT_OFFSET        = 0x103C // R:  -[_PGDevice fifoFaultOffset]
[<Literal>]
let PG_BINARY_VERSION_ACK_BIT       = 0x80000000u
[<Literal>]
let PG_BINARY_VERSION_MIN           = 1u
[<Literal>]
let PG_BINARY_VERSION_MAX           = 6u
[<Literal>]
let PG_REG_EFI_DISPLAY              = 0x1200 // RW: -[_PGDevice setEFIDisplay:]
[<Literal>]
let PG_REG_EFI_MODE_COUNT           = 0x1204 // R:  -[_PGDevice getEFIModeCount]
[<Literal>]
let PG_REG_EFI_MODE_SELECT          = 0x1208 // W:  -[_PGDevice setEFIModeSelect:]
[<Literal>]
let PG_REG_EFI_MODE_VALUE           = 0x120C // R:  -[_PGDevice getEFIModeValue]
[<Literal>]
let PG_REG_EFI_FB_START             = 0x1210 // RW: -[_PGDevice setEFIFramebufferStart:]
[<Literal>]
let PG_REG_EFI_FB_LENGTH            = 0x1214 // RW: -[_PGDevice setEFIFramebufferLength:]
[<Literal>]
let PG_REG_EFI_FB_DEPTH             = 0x1218 // RW: -[_PGDevice setEFIFramebufferDepth:]
[<Literal>]
let PG_REG_EFI_FB_MODE              = 0x121C // RW: -[_PGDevice setEFIFramebufferMode:]
[<Literal>]
let PG_REG_RING_DISPLAY_DOORBELL    = 0x1220 // W:  -[_PGDevice ringDisplayDoorbellAtPort:]
[<Literal>]
let PG_REG_EFI_STRIDE_ALIGN         = 0x1224 // R:  -[_PGDevice getEFIStrideAlignment]
[<Literal>]
let PG_REG_EFI_FB_STRIDE            = 0x1228 // RW: -[_PGDevice setEFIFramebufferStride:]
[<Literal>]
let PG_REG_GUEST_DISPLAY_PORT_COUNT = 0x122C // R:  -[_PGDevice guestDisplayPortCount]
[<Literal>]
let PG_REG_GUEST_DISPLAY_PORT_CONN  = 0x1234 // R:  -[_PGDevice guestDisplayPortConnectionTypes]

// Real Apple `PGIOSurfaceHostDevice` MMIO offsets (Region 1 @ 0x3021_0000, 64-bit LE, unmapped = ~0ULL)
[<Literal>]
let PGIOSFC_REG_RING_BASE           = 0x1000 // RW: -[PGIOSurfaceHostDevice setRingBase:]
[<Literal>]
let PGIOSFC_REG_RING_SIZE           = 0x1008 // RW: -[PGIOSurfaceHostDevice setRingSize:]
[<Literal>]
let PGIOSFC_REG_DESC_BASE           = 0x1010 // RW: -[PGIOSurfaceHostDevice setDescriptorBase:]
[<Literal>]
let PGIOSFC_REG_RING_HEAD           = 0x1018 // RW: ring head / consumer slot
[<Literal>]
let PGIOSFC_REG_RING_TAIL           = 0x1020 // RW: ring tail / producer slot
[<Literal>]
let PGIOSFC_REG_STATUS_VER          = 0x1028 // R:  status / version (1)
[<Literal>]
let PGIOSFC_REG_WAKE_DOORBELL       = 0x1030 // W:  setDescriptorEnable: + wakeDevice

// Submission Ring Opcodes
[<Literal>]
let OP_NOP = 0u
[<Literal>]
let OP_CREATE_CONTEXT = 1u
[<Literal>]
let OP_DESTROY_CONTEXT = 2u
[<Literal>]
let OP_CREATE_IOSURFACE = 3u
[<Literal>]
let OP_DESTROY_IOSURFACE = 4u
[<Literal>]
let OP_MAP_TASK_MEMORY = 5u
[<Literal>]
let OP_UNMAP_TASK_MEMORY = 6u
[<Literal>]
let OP_SUBMIT_SHADER_LIB = 7u
[<Literal>]
let OP_CREATE_PIPELINE = 8u
[<Literal>]
let OP_SUBMIT_RENDER_PASS = 9u
[<Literal>]
let OP_SUBMIT_COMPUTE = 10u
[<Literal>]
let OP_PRESENT_SURFACE = 11u
[<Literal>]
let OP_SIGNAL_FENCE = 12u

// Completion status codes
[<Literal>]
let COMP_OK = 0u
[<Literal>]
let COMP_ERR_INVALID_OP = 1u
[<Literal>]
let COMP_ERR_DMA = 2u
[<Literal>]
let COMP_ERR_INVALID_HANDLE = 3u
[<Literal>]
let COMP_ERR_FRONTEND = 4u
[<Literal>]
let COMP_ERR_TABLE_FULL = 5u

// Shader magics
[<Literal>]
let MAGIC_APPLE_METALLIB = 0x424C544Du  // "MTLB"
[<Literal>]
let MAGIC_LLVM_BITCODE = 0xDEC04342u    // "BC\xC0\xDE"
[<Literal>]
let MAGIC_LLVM_WRAPPER = 0x0B17C0DEu    // LLVM Darwin bitcode wrapper

// PVG-TRACE binary stream constants
[<Literal>]
let TRACE_MAGIC = 0x54475650u           // "PVGT"
[<Literal>]
let TRACE_VERSION = 1us
[<Literal>]
let TRACE_HEADER_SIZE = 24
[<Literal>]
let TRACE_RECORD_HDR_SIZE = 24

[<Literal>]
let REC_MMIO_READ = 1us
[<Literal>]
let REC_MMIO_WRITE = 2us
[<Literal>]
let REC_RING_SUBMIT = 3us
[<Literal>]
let REC_RING_COMPLETE = 4us
[<Literal>]
let REC_IOSURFACE_CREATE = 5us
[<Literal>]
let REC_IOSURFACE_DESTROY = 6us
[<Literal>]
let REC_TASKMEM_MAP = 7us
[<Literal>]
let REC_TASKMEM_UNMAP = 8us
[<Literal>]
let REC_SHADER_BLOB = 9us
[<Literal>]
let REC_IRQ_ASSERT = 10us
[<Literal>]
let REC_PRESENT = 11us
[<Literal>]
let REC_FENCE = 12us
[<Literal>]
let REC_DEVICE_RESET = 13us

[<Literal>]
let PVG_MAX_SURFACES = 256
[<Literal>]
let PVG_MAX_TASKMEMS = 256
[<Literal>]
let PVG_MAX_RING_SIZE = 1024
[<Literal>]
let PVG_MAX_PAYLOAD_BYTES = 262144 // 256 KiB per descriptor payload / shader blob

// ---- Little-Endian & Pure-F# String Helpers --------------------------------

let private putU16Le (b: byte[]) (o: int) (v: uint16) : unit =
    b.[o] <- byte (v &&& 0xFFus)
    b.[o + 1] <- byte ((v >>> 8) &&& 0xFFus)

let private getU16Le (b: byte[]) (o: int) : uint16 =
    uint16 b.[o] ||| (uint16 b.[o + 1] <<< 8)

let private putU32Le (b: byte[]) (o: int) (v: uint32) : unit =
    b.[o] <- byte (v &&& 0xFFu)
    b.[o + 1] <- byte ((v >>> 8) &&& 0xFFu)
    b.[o + 2] <- byte ((v >>> 16) &&& 0xFFu)
    b.[o + 3] <- byte ((v >>> 24) &&& 0xFFu)

let private getU32Le (b: byte[]) (o: int) : uint32 =
    uint32 b.[o] ||| (uint32 b.[o + 1] <<< 8) ||| (uint32 b.[o + 2] <<< 16) ||| (uint32 b.[o + 3] <<< 24)

let private putU64Le (b: byte[]) (o: int) (v: uint64) : unit =
    putU32Le b o (uint32 (v &&& 0xFFFFFFFFUL))
    putU32Le b (o + 4) (uint32 (v >>> 32))

let private getU64Le (b: byte[]) (o: int) : uint64 =
    uint64 (getU32Le b o) ||| (uint64 (getU32Le b (o + 4)) <<< 32)

let private hexChar (n: int) : char =
    if n < 10 then char (int '0' + n) else char (int 'A' + (n - 10))

let private sbAppendStr (buf: char[]) (pos: int) (s: string) : int =
    let mutable p = pos
    let mutable i = 0
    while i < s.Length && p < buf.Length do
        buf.[p] <- s.[i]
        p <- p + 1
        i <- i + 1
    p

let private sbAppendU64Dec (buf: char[]) (pos: int) (v: uint64) : int =
    if v = 0UL then
        if pos < buf.Length then buf.[pos] <- '0'; pos + 1 else pos
    else
        let tmp = Array.zeroCreate<char> 24
        let mutable n = v
        let mutable k = 0
        while n > 0UL && k < 24 do
            tmp.[k] <- char (int '0' + int (n % 10UL))
            n <- n / 10UL
            k <- k + 1
        let mutable p = pos
        while k > 0 && p < buf.Length do
            k <- k - 1
            buf.[p] <- tmp.[k]
            p <- p + 1
        p

let private sbAppendHex64 (buf: char[]) (pos: int) (v: uint64) : int =
    let mutable p = sbAppendStr buf pos "0x"
    let mutable sh = 60
    let mutable started = false
    while sh >= 0 && p < buf.Length do
        let nib = int ((v >>> sh) &&& 0xFUL)
        if nib <> 0 || started || sh = 0 then
            started <- true
            buf.[p] <- hexChar nib
            p <- p + 1
        sh <- sh - 4
    p

let private sbFinish (buf: char[]) (len: int) : string =
    let out = Array.zeroCreate<char> len
    let mutable i = 0
    while i < len do
        out.[i] <- buf.[i]
        i <- i + 1
    System.String(out)

// ---- Clean PvgFrontend Interface Boundary (Phase 4 rbt-gpu ready!) ---------

type PvgPixelFormat =
    | Bgra8Unorm
    | Rgba8Unorm
    | Rgba16Float
    | Depth32Float
    | UnknownPixelFormat of uint32

let encodePixelFormat (fmt: PvgPixelFormat) : uint32 =
    match fmt with
    | Bgra8Unorm -> 80u     // MTLPixelFormatBGRA8Unorm
    | Rgba8Unorm -> 70u     // MTLPixelFormatRGBA8Unorm
    | Rgba16Float -> 115u   // MTLPixelFormatRGBA16Float
    | Depth32Float -> 252u  // MTLPixelFormatDepth32Float
    | UnknownPixelFormat v -> v

let decodePixelFormat (raw: uint32) : PvgPixelFormat =
    if raw = 80u then Bgra8Unorm
    elif raw = 70u then Rgba8Unorm
    elif raw = 115u then Rgba16Float
    elif raw = 252u then Depth32Float
    else UnknownPixelFormat raw

type PvgShaderFormat =
    | AppleAirMetallib
    | LlvmBitcode
    | LlvmBitcodeWrapper
    | UnknownShaderBinary of uint32

let encodeShaderFormat (fmt: PvgShaderFormat) : uint32 =
    match fmt with
    | AppleAirMetallib -> 1u
    | LlvmBitcode -> 2u
    | LlvmBitcodeWrapper -> 3u
    | UnknownShaderBinary v -> v

let decodeShaderFormat (raw: uint32) : PvgShaderFormat =
    if raw = 1u then AppleAirMetallib
    elif raw = 2u then LlvmBitcode
    elif raw = 3u then LlvmBitcodeWrapper
    else UnknownShaderBinary raw

/// Detect Apple AIR metallib ("MTLB") or LLVM bitcode ("BC\xC0\xDE" / 0x0B17C0DE) header.
let detectShaderFormat (blob: byte[]) : PvgShaderFormat =
    if blob.Length < 4 then UnknownShaderBinary 0u
    else
        let magic = getU32Le blob 0
        if magic = MAGIC_APPLE_METALLIB then AppleAirMetallib
        elif magic = MAGIC_LLVM_BITCODE then LlvmBitcode
        elif magic = MAGIC_LLVM_WRAPPER then LlvmBitcodeWrapper
        else UnknownShaderBinary magic

type PvgIoSurfaceInfo =
    { SurfaceId: uint32
      Width: uint32
      Height: uint32
      BytesPerRow: uint32
      Format: PvgPixelFormat
      BackingIpa: GuestIpa
      BackingBytes: uint64 }

type PvgTaskMemoryMap =
    { TaskId: uint32
      MapId: uint32
      GuestIpa: GuestIpa
      GuestVa: uint64
      Length: uint64
      Flags: uint32 }

type PvgCommandKind =
    | CmdNop
    | CmdCreateContext of contextId: uint32 * flags: uint32
    | CmdDestroyContext of contextId: uint32
    | CmdCreateIoSurface of PvgIoSurfaceInfo
    | CmdDestroyIoSurface of surfaceId: uint32
    | CmdMapTaskMemory of PvgTaskMemoryMap
    | CmdUnmapTaskMemory of taskId: uint32 * mapId: uint32
    | CmdSubmitShaderLibrary of libId: uint32 * format: PvgShaderFormat * byteLen: int
    | CmdCreatePipeline of pipelineId: uint32 * vertexLibId: uint32 * fragmentLibId: uint32
    | CmdSubmitRenderPass of contextId: uint32 * targetSurfaceId: uint32 * pipelineId: uint32 * vertexCount: uint32 * instanceCount: uint32
    | CmdSubmitCompute of contextId: uint32 * pipelineId: uint32 * gridX: uint32 * gridY: uint32 * gridZ: uint32
    | CmdPresentSurface of surfaceId: uint32 * displayId: uint32 * syncToken: uint64
    | CmdSignalFence of fenceId: uint64
    | CmdRawVendor of opcode: uint32 * arg0: uint32 * arg1: uint32

/// Clean Phase 4 frontend boundary (rbt-gpu AirReader.fs -> AgxIsa / SpirV plugs in here).
type PvgFrontend =
    { OnDeviceReset: unit -> unit
      OnCreateIoSurface: PvgIoSurfaceInfo -> bool
      OnDestroyIoSurface: uint32 -> unit
      OnMapTaskMemory: PvgTaskMemoryMap -> bool
      OnUnmapTaskMemory: uint32 -> uint32 -> unit
      OnShaderBlob: uint32 -> PvgShaderFormat -> byte[] -> bool
      OnCommand: uint32 -> PvgCommandKind -> byte[] -> uint32
      OnPresent: uint32 -> uint32 -> uint64 -> unit
      OnFenceCompleted: uint64 -> unit }

let nullFrontend : PvgFrontend =
    { OnDeviceReset = fun () -> ()
      OnCreateIoSurface = fun _ -> true
      OnDestroyIoSurface = fun _ -> ()
      OnMapTaskMemory = fun _ -> true
      OnUnmapTaskMemory = fun _ _ -> ()
      OnShaderBlob = fun _ _ _ -> true
      OnCommand = fun _ _ _ -> COMP_OK
      OnPresent = fun _ _ _ -> ()
      OnFenceCompleted = fun _ -> () }

// ---- Off-Heap Byte Store (BufH + GC Cleaner in Kernel, Byte Array in Host) -

type OffHeapByteStore =
    { Capacity: int
      Length: unit -> int
      Append: byte[] -> int -> int -> bool
      WriteAt: int -> byte[] -> int -> int -> bool
      ReadRange: int -> byte[] -> int -> int -> bool
      Reset: unit -> unit }

/// Pure in-memory byte store (used in HOST_TEST and standalone offline tooling).
let createMemoryByteStore (capacity: int) : OffHeapByteStore =
    let cap = if capacity < 256 then 256 else capacity
    let storage = Array.zeroCreate<byte> cap
    let mutable len = 0
    { Capacity = cap
      Length = fun () -> len
      Append = fun src srcOff count ->
        if count < 0 || srcOff < 0 || srcOff + count > src.Length || len + count > cap then false
        else
            let mutable i = 0
            while i < count do
                storage.[len + i] <- src.[srcOff + i]
                i <- i + 1
            len <- len + count
            true
      WriteAt = fun dstOff src srcOff count ->
        if count < 0 || dstOff < 0 || srcOff < 0 || srcOff + count > src.Length || dstOff + count > cap then false
        else
            let mutable i = 0
            while i < count do
                storage.[dstOff + i] <- src.[srcOff + i]
                i <- i + 1
            if dstOff + count > len then len <- dstOff + count
            true
      ReadRange = fun srcOff dst dstOff count ->
        if count < 0 || srcOff < 0 || dstOff < 0 || srcOff + count > len || dstOff + count > dst.Length then false
        else
            let mutable i = 0
            while i < count do
                dst.[dstOff + i] <- storage.[srcOff + i]
                i <- i + 1
            true
      Reset = fun () -> len <- 0 }

#if !HOST_TEST
/// Kernel off-heap byte store backed by a private BufH with automatic GC cleaner release.
/// Bulk PVG-TRACE data stays strictly off the per-process Cheney heap (ZERO manual free!).
let createKernelOffHeapStore (capacity: int) : OffHeapByteStore =
    let cap = if capacity < 4096 then 4096 else capacity
    let handle = bufAllocPrivate (cap * 1<bytes>)
    if handle = 0 then
        createMemoryByteStore 4096
    else
        let mutable len = 0
        let store =
            { Capacity = cap
              Length = fun () -> len
              Append = fun src srcOff count ->
                if count < 0 || srcOff < 0 || srcOff + count > src.Length || len + count > cap then false
                else
                    let mutable written = 0
                    let mutable ok = true
                    while written < count && ok do
                        let rem = count - written
                        let sp = bufSpan handle (len + written)
                        let k = if sp < rem then sp else rem
                        let p = bufAtPtr handle (len + written) k
                        if kIsNull p || k <= 0 then ok <- false
                        else
                            let mutable i = 0
                            while i < k do
                                kWr8 p (i * 1<bytes>) (int src.[srcOff + written + i])
                                i <- i + 1
                            written <- written + k
                    if ok then len <- len + count
                    ok
              WriteAt = fun dstOff src srcOff count ->
                if count < 0 || dstOff < 0 || srcOff < 0 || srcOff + count > src.Length || dstOff + count > cap then false
                else
                    let mutable written = 0
                    let mutable ok = true
                    while written < count && ok do
                        let rem = count - written
                        let sp = bufSpan handle (dstOff + written)
                        let k = if sp < rem then sp else rem
                        let p = bufAtPtr handle (dstOff + written) k
                        if kIsNull p || k <= 0 then ok <- false
                        else
                            let mutable i = 0
                            while i < k do
                                kWr8 p (i * 1<bytes>) (int src.[srcOff + written + i])
                                i <- i + 1
                            written <- written + k
                    if ok && dstOff + count > len then len <- dstOff + count
                    ok
              ReadRange = fun srcOff dst dstOff count ->
                if count < 0 || srcOff < 0 || dstOff < 0 || srcOff + count > len || dstOff + count > dst.Length then false
                else
                    let mutable copied = 0
                    let mutable ok = true
                    while copied < count && ok do
                        let rem = count - copied
                        let sp = bufSpan handle (srcOff + copied)
                        let k = if sp < rem then sp else rem
                        let p = bufAtPtr handle (srcOff + copied) k
                        if kIsNull p || k <= 0 then ok <- false
                        else
                            let mutable i = 0
                            while i < k do
                                dst.[dstOff + copied + i] <- byte (kRd8 p (i * 1<bytes>))
                                i <- i + 1
                            copied <- copied + k
                    ok
              Reset = fun () -> len <- 0 }
        // Register cleaner so the off-heap BufH is released automatically when store dies
        registerCleaner store (fun () -> bufRelease handle)
        store
#endif

// ---- PVG-TRACE Event AST, Recorder, Binary Codec & Pretty-Printer ----------

type PvgTracePayload =
    | EvMmioRead of offset: uint32 * size: uint32 * value: uint64
    | EvMmioWrite of offset: uint32 * size: uint32 * value: uint64
    | EvRingSubmit of seqId: uint32 * opcode: uint32 * arg0: uint32 * arg1: uint32 * payloadIpa: GuestIpa * flags: uint32 * payloadBytes: byte[]
    | EvRingComplete of seqId: uint32 * status: uint32 * result: uint64
    | EvIoSurfaceCreate of PvgIoSurfaceInfo
    | EvIoSurfaceDestroy of surfaceId: uint32
    | EvTaskMemMap of PvgTaskMemoryMap
    | EvTaskMemUnmap of taskId: uint32 * mapId: uint32
    | EvShaderBlob of libId: uint32 * format: PvgShaderFormat * blob: byte[]
    | EvIrqAssert of irqStatus: uint32
    | EvPresent of surfaceId: uint32 * displayId: uint32 * syncToken: uint64
    | EvFence of fenceId: uint64
    | EvDeviceReset

type PvgTraceEvent =
    { Timestamp: uint64
      Pc: uint64
      Payload: PvgTracePayload }

type PvgTraceError =
    | TraceTruncatedHeader
    | TraceBadMagic of uint32
    | TraceUnsupportedVersion of uint16
    | TraceTruncatedRecord of offset: int
    | TraceTruncatedPayload of offset: int * expectedLen: int
    | TraceUnknownRecordKind of uint16
    | TraceMalformedPayload of uint16 * offset: int

type PvgTraceResult<'T> =
    | TraceOk of 'T
    | TraceErr of PvgTraceError

type PvgTraceRecorder =
    { Store: OffHeapByteStore
      mutable EventCount: uint32
      mutable DroppedCount: uint32
      mutable Flags: uint32 }

let private writeTraceHeader (store: OffHeapByteStore) (flags: uint32) (eventCount: uint32) (payloadBytes: uint64) : bool =
    let hdr = Array.zeroCreate<byte> TRACE_HEADER_SIZE
    putU32Le hdr 0 TRACE_MAGIC
    putU16Le hdr 4 TRACE_VERSION
    putU16Le hdr 6 (uint16 TRACE_HEADER_SIZE)
    putU32Le hdr 8 flags
    putU32Le hdr 12 eventCount
    putU64Le hdr 16 payloadBytes
    store.WriteAt 0 hdr 0 TRACE_HEADER_SIZE

let createRecorder (store: OffHeapByteStore) : PvgTraceRecorder =
    store.Reset ()
    let _ = writeTraceHeader store 0u 0u 0UL
    { Store = store
      EventCount = 0u
      DroppedCount = 0u
      Flags = 0u }

let private recordRaw (r: PvgTraceRecorder) (kind: uint16) (ts: uint64) (pc: uint64) (payload: byte[]) : bool =
    let hdr = Array.zeroCreate<byte> TRACE_RECORD_HDR_SIZE
    putU16Le hdr 0 kind
    putU16Le hdr 2 0us
    putU32Le hdr 4 (uint32 payload.Length)
    putU64Le hdr 8 ts
    putU64Le hdr 16 pc
    let need = TRACE_RECORD_HDR_SIZE + payload.Length
    if r.Store.Length () + need > r.Store.Capacity then
        r.DroppedCount <- r.DroppedCount + 1u
        false
    else
        let ok1 = r.Store.Append hdr 0 TRACE_RECORD_HDR_SIZE
        let ok2 = if ok1 && payload.Length > 0 then r.Store.Append payload 0 payload.Length else ok1
        if ok2 then
            r.EventCount <- r.EventCount + 1u
            true
        else
            r.DroppedCount <- r.DroppedCount + 1u
            false

let recordEvent (r: PvgTraceRecorder) (ev: PvgTraceEvent) : bool =
    match ev.Payload with
    | EvMmioRead (off, sz, v) ->
        let p = Array.zeroCreate<byte> 16
        putU32Le p 0 off; putU32Le p 4 sz; putU64Le p 8 v
        recordRaw r REC_MMIO_READ ev.Timestamp ev.Pc p
    | EvMmioWrite (off, sz, v) ->
        let p = Array.zeroCreate<byte> 16
        putU32Le p 0 off; putU32Le p 4 sz; putU64Le p 8 v
        recordRaw r REC_MMIO_WRITE ev.Timestamp ev.Pc p
    | EvRingSubmit (seqId, opcode, arg0, arg1, payloadIpa, flags, data) ->
        let p = Array.zeroCreate<byte> (32 + data.Length)
        putU32Le p 0 seqId
        putU32Le p 4 opcode
        putU32Le p 8 arg0
        putU32Le p 12 arg1
        putU64Le p 16 (rawGuestIpa payloadIpa)
        putU32Le p 24 flags
        putU32Le p 28 (uint32 data.Length)
        let mutable i = 0
        while i < data.Length do
            p.[32 + i] <- data.[i]
            i <- i + 1
        recordRaw r REC_RING_SUBMIT ev.Timestamp ev.Pc p
    | EvRingComplete (seqId, status, result) ->
        let p = Array.zeroCreate<byte> 16
        putU32Le p 0 seqId; putU32Le p 4 status; putU64Le p 8 result
        recordRaw r REC_RING_COMPLETE ev.Timestamp ev.Pc p
    | EvIoSurfaceCreate info ->
        let p = Array.zeroCreate<byte> 36
        putU32Le p 0 info.SurfaceId
        putU32Le p 4 info.Width
        putU32Le p 8 info.Height
        putU32Le p 12 info.BytesPerRow
        putU32Le p 16 (encodePixelFormat info.Format)
        putU64Le p 20 (rawGuestIpa info.BackingIpa)
        putU64Le p 28 info.BackingBytes
        recordRaw r REC_IOSURFACE_CREATE ev.Timestamp ev.Pc p
    | EvIoSurfaceDestroy sid ->
        let p = Array.zeroCreate<byte> 4
        putU32Le p 0 sid
        recordRaw r REC_IOSURFACE_DESTROY ev.Timestamp ev.Pc p
    | EvTaskMemMap tm ->
        let p = Array.zeroCreate<byte> 36
        putU32Le p 0 tm.TaskId
        putU32Le p 4 tm.MapId
        putU64Le p 8 (rawGuestIpa tm.GuestIpa)
        putU64Le p 16 tm.GuestVa
        putU64Le p 24 tm.Length
        putU32Le p 32 tm.Flags
        recordRaw r REC_TASKMEM_MAP ev.Timestamp ev.Pc p
    | EvTaskMemUnmap (tid, mid) ->
        let p = Array.zeroCreate<byte> 8
        putU32Le p 0 tid; putU32Le p 4 mid
        recordRaw r REC_TASKMEM_UNMAP ev.Timestamp ev.Pc p
    | EvShaderBlob (libId, fmt, blob) ->
        let p = Array.zeroCreate<byte> (12 + blob.Length)
        putU32Le p 0 libId
        putU32Le p 4 (encodeShaderFormat fmt)
        putU32Le p 8 (uint32 blob.Length)
        let mutable i = 0
        while i < blob.Length do
            p.[12 + i] <- blob.[i]
            i <- i + 1
        recordRaw r REC_SHADER_BLOB ev.Timestamp ev.Pc p
    | EvIrqAssert irqSt ->
        let p = Array.zeroCreate<byte> 4
        putU32Le p 0 irqSt
        recordRaw r REC_IRQ_ASSERT ev.Timestamp ev.Pc p
    | EvPresent (sid, dispId, token) ->
        let p = Array.zeroCreate<byte> 16
        putU32Le p 0 sid; putU32Le p 4 dispId; putU64Le p 8 token
        recordRaw r REC_PRESENT ev.Timestamp ev.Pc p
    | EvFence fid ->
        let p = Array.zeroCreate<byte> 8
        putU64Le p 0 fid
        recordRaw r REC_FENCE ev.Timestamp ev.Pc p
    | EvDeviceReset ->
        recordRaw r REC_DEVICE_RESET ev.Timestamp ev.Pc (Array.zeroCreate 0)

/// Finalize the stream header and export the complete self-contained binary PVG-TRACE blob.
let exportTraceBytes (r: PvgTraceRecorder) : byte[] =
    let totalLen = r.Store.Length ()
    let payloadBytes = if totalLen >= TRACE_HEADER_SIZE then uint64 (totalLen - TRACE_HEADER_SIZE) else 0UL
    let _ = writeTraceHeader r.Store r.Flags r.EventCount payloadBytes
    let out = Array.zeroCreate<byte> totalLen
    let _ = r.Store.ReadRange 0 out 0 totalLen
    out

module PvgTraceCodec =

    let private copySub (src: byte[]) (off: int) (len: int) : byte[] =
        let dst = Array.zeroCreate<byte> len
        let mutable i = 0
        while i < len do
            dst.[i] <- src.[off + i]
            i <- i + 1
        dst

    let private revList (xs: 'T list) : 'T list =
        let mutable acc = []
        let mutable cur = xs
        while not (List.isEmpty cur) do
            acc <- List.head cur :: acc
            cur <- List.tail cur
        acc

    /// Decode a binary PVG-TRACE stream into typed PvgTraceEvent list.
    let decode (blob: byte[]) : PvgTraceResult<PvgTraceEvent list> =
        if blob.Length < TRACE_HEADER_SIZE then TraceErr TraceTruncatedHeader
        else
            let magic = getU32Le blob 0
            let ver = getU16Le blob 4
            let hdrSz = int (getU16Le blob 6)
            let payloadBytes = getU64Le blob 16
            if magic <> TRACE_MAGIC then TraceErr (TraceBadMagic magic)
            elif ver <> TRACE_VERSION then TraceErr (TraceUnsupportedVersion ver)
            elif hdrSz < TRACE_HEADER_SIZE || hdrSz > blob.Length then TraceErr TraceTruncatedHeader
            else
                let endPos =
                    let declared = uint64 hdrSz + payloadBytes
                    if declared > uint64 blob.Length then blob.Length else int declared
                let mutable pos = hdrSz
                let mutable accRev = []
                let mutable err : PvgTraceError option = None
                while pos < endPos && Option.isNone err do
                    if pos + TRACE_RECORD_HDR_SIZE > endPos then
                        err <- Some (TraceTruncatedRecord pos)
                    else
                        let kind = getU16Le blob pos
                        let pLen = int (getU32Le blob (pos + 4))
                        let ts = getU64Le blob (pos + 8)
                        let pc = getU64Le blob (pos + 16)
                        let pStart = pos + TRACE_RECORD_HDR_SIZE
                        if pLen < 0 || pStart + pLen > endPos then
                            err <- Some (TraceTruncatedPayload (pStart, pLen))
                        else
                            let decoded : PvgTracePayload option =
                                if kind = REC_MMIO_READ && pLen >= 16 then
                                    Some (EvMmioRead (getU32Le blob pStart, getU32Le blob (pStart + 4), getU64Le blob (pStart + 8)))
                                elif kind = REC_MMIO_WRITE && pLen >= 16 then
                                    Some (EvMmioWrite (getU32Le blob pStart, getU32Le blob (pStart + 4), getU64Le blob (pStart + 8)))
                                elif kind = REC_RING_SUBMIT && pLen >= 32 then
                                    let dLen = int (getU32Le blob (pStart + 28))
                                    if dLen < 0 || 32 + dLen > pLen then None
                                    else
                                        Some (EvRingSubmit (
                                            getU32Le blob pStart,
                                            getU32Le blob (pStart + 4),
                                            getU32Le blob (pStart + 8),
                                            getU32Le blob (pStart + 12),
                                            mkGuestIpa (getU64Le blob (pStart + 16)),
                                            getU32Le blob (pStart + 24),
                                            copySub blob (pStart + 32) dLen))
                                elif kind = REC_RING_COMPLETE && pLen >= 16 then
                                    Some (EvRingComplete (getU32Le blob pStart, getU32Le blob (pStart + 4), getU64Le blob (pStart + 8)))
                                elif kind = REC_IOSURFACE_CREATE && pLen >= 36 then
                                    Some (EvIoSurfaceCreate {
                                        SurfaceId = getU32Le blob pStart
                                        Width = getU32Le blob (pStart + 4)
                                        Height = getU32Le blob (pStart + 8)
                                        BytesPerRow = getU32Le blob (pStart + 12)
                                        Format = decodePixelFormat (getU32Le blob (pStart + 16))
                                        BackingIpa = mkGuestIpa (getU64Le blob (pStart + 20))
                                        BackingBytes = getU64Le blob (pStart + 28) })
                                elif kind = REC_IOSURFACE_DESTROY && pLen >= 4 then
                                    Some (EvIoSurfaceDestroy (getU32Le blob pStart))
                                elif kind = REC_TASKMEM_MAP && pLen >= 36 then
                                    Some (EvTaskMemMap {
                                        TaskId = getU32Le blob pStart
                                        MapId = getU32Le blob (pStart + 4)
                                        GuestIpa = mkGuestIpa (getU64Le blob (pStart + 8))
                                        GuestVa = getU64Le blob (pStart + 16)
                                        Length = getU64Le blob (pStart + 24)
                                        Flags = getU32Le blob (pStart + 32) })
                                elif kind = REC_TASKMEM_UNMAP && pLen >= 8 then
                                    Some (EvTaskMemUnmap (getU32Le blob pStart, getU32Le blob (pStart + 4)))
                                elif kind = REC_SHADER_BLOB && pLen >= 12 then
                                    let bLen = int (getU32Le blob (pStart + 8))
                                    if bLen < 0 || 12 + bLen > pLen then None
                                    else
                                        Some (EvShaderBlob (
                                            getU32Le blob pStart,
                                            decodeShaderFormat (getU32Le blob (pStart + 4)),
                                            copySub blob (pStart + 12) bLen))
                                elif kind = REC_IRQ_ASSERT && pLen >= 4 then
                                    Some (EvIrqAssert (getU32Le blob pStart))
                                elif kind = REC_PRESENT && pLen >= 16 then
                                    Some (EvPresent (getU32Le blob pStart, getU32Le blob (pStart + 4), getU64Le blob (pStart + 8)))
                                elif kind = REC_FENCE && pLen >= 8 then
                                    Some (EvFence (getU64Le blob pStart))
                                elif kind = REC_DEVICE_RESET then
                                    Some EvDeviceReset
                                else None
                            match decoded with
                            | Some pay ->
                                accRev <- { Timestamp = ts; Pc = pc; Payload = pay } :: accRev
                                pos <- pStart + pLen
                            | None ->
                                if kind < 1us || kind > 13us then
                                    err <- Some (TraceUnknownRecordKind kind)
                                else
                                    err <- Some (TraceMalformedPayload (kind, pStart))
                match err with
                | Some e -> TraceErr e
                | None -> TraceOk (revList accRev)

    /// Pure-F# pretty-printer for a single PVG-TRACE event (rbt-compiler safe).
    let formatEvent (ev: PvgTraceEvent) : string =
        let buf = Array.zeroCreate<char> 224
        let mutable p = 0
        p <- sbAppendStr buf p "[ts="
        p <- sbAppendU64Dec buf p ev.Timestamp
        p <- sbAppendStr buf p " pc="
        p <- sbAppendHex64 buf p ev.Pc
        p <- sbAppendStr buf p "] "
        match ev.Payload with
        | EvMmioRead (off, sz, v) ->
            p <- sbAppendStr buf p "MMIO_RD off="
            p <- sbAppendHex64 buf p (uint64 off)
            p <- sbAppendStr buf p " sz="
            p <- sbAppendU64Dec buf p (uint64 sz)
            p <- sbAppendStr buf p " val="
            p <- sbAppendHex64 buf p v
        | EvMmioWrite (off, sz, v) ->
            p <- sbAppendStr buf p "MMIO_WR off="
            p <- sbAppendHex64 buf p (uint64 off)
            p <- sbAppendStr buf p " sz="
            p <- sbAppendU64Dec buf p (uint64 sz)
            p <- sbAppendStr buf p " val="
            p <- sbAppendHex64 buf p v
        | EvRingSubmit (seqId, opcode, arg0, arg1, _, _, data) ->
            p <- sbAppendStr buf p "RING_SUB seq="
            p <- sbAppendU64Dec buf p (uint64 seqId)
            p <- sbAppendStr buf p " op="
            p <- sbAppendU64Dec buf p (uint64 opcode)
            p <- sbAppendStr buf p " a0="
            p <- sbAppendU64Dec buf p (uint64 arg0)
            p <- sbAppendStr buf p " a1="
            p <- sbAppendU64Dec buf p (uint64 arg1)
            p <- sbAppendStr buf p " len="
            p <- sbAppendU64Dec buf p (uint64 data.Length)
        | EvRingComplete (seqId, st, res) ->
            p <- sbAppendStr buf p "RING_CMP seq="
            p <- sbAppendU64Dec buf p (uint64 seqId)
            p <- sbAppendStr buf p " status="
            p <- sbAppendU64Dec buf p (uint64 st)
            p <- sbAppendStr buf p " res="
            p <- sbAppendHex64 buf p res
        | EvIoSurfaceCreate info ->
            p <- sbAppendStr buf p "IOSURF_NEW id="
            p <- sbAppendU64Dec buf p (uint64 info.SurfaceId)
            p <- sbAppendStr buf p " "
            p <- sbAppendU64Dec buf p (uint64 info.Width)
            p <- sbAppendStr buf p "x"
            p <- sbAppendU64Dec buf p (uint64 info.Height)
            p <- sbAppendStr buf p " bpr="
            p <- sbAppendU64Dec buf p (uint64 info.BytesPerRow)
        | EvIoSurfaceDestroy sid ->
            p <- sbAppendStr buf p "IOSURF_DEL id="
            p <- sbAppendU64Dec buf p (uint64 sid)
        | EvTaskMemMap tm ->
            p <- sbAppendStr buf p "TASKMEM_MAP task="
            p <- sbAppendU64Dec buf p (uint64 tm.TaskId)
            p <- sbAppendStr buf p " map="
            p <- sbAppendU64Dec buf p (uint64 tm.MapId)
            p <- sbAppendStr buf p " len="
            p <- sbAppendHex64 buf p tm.Length
        | EvTaskMemUnmap (tid, mid) ->
            p <- sbAppendStr buf p "TASKMEM_UNMAP task="
            p <- sbAppendU64Dec buf p (uint64 tid)
            p <- sbAppendStr buf p " map="
            p <- sbAppendU64Dec buf p (uint64 mid)
        | EvShaderBlob (libId, fmt, blob) ->
            p <- sbAppendStr buf p "SHADER_BLOB lib="
            p <- sbAppendU64Dec buf p (uint64 libId)
            p <- sbAppendStr buf p " fmt="
            let fname =
                match fmt with
                | AppleAirMetallib -> "AIR_MTLB"
                | LlvmBitcode -> "LLVM_BC"
                | LlvmBitcodeWrapper -> "LLVM_WRAP"
                | UnknownShaderBinary _ -> "RAW"
            p <- sbAppendStr buf p fname
            p <- sbAppendStr buf p " bytes="
            p <- sbAppendU64Dec buf p (uint64 blob.Length)
        | EvIrqAssert irqSt ->
            p <- sbAppendStr buf p "IRQ status="
            p <- sbAppendHex64 buf p (uint64 irqSt)
        | EvPresent (sid, dispId, tok) ->
            p <- sbAppendStr buf p "PRESENT surf="
            p <- sbAppendU64Dec buf p (uint64 sid)
            p <- sbAppendStr buf p " disp="
            p <- sbAppendU64Dec buf p (uint64 dispId)
            p <- sbAppendStr buf p " tok="
            p <- sbAppendU64Dec buf p tok
        | EvFence fid ->
            p <- sbAppendStr buf p "FENCE id="
            p <- sbAppendU64Dec buf p fid
        | EvDeviceReset ->
            p <- sbAppendStr buf p "DEV_RESET"
        sbFinish buf p

// ---- Command Decoding Shared by Live Ring Execution & Offline Replayer -----

let decodeRingCommand (opcode: uint32) (arg0: uint32) (arg1: uint32) (payload: byte[]) : PvgCommandKind option =
    if opcode = OP_NOP then Some CmdNop
    elif opcode = OP_CREATE_CONTEXT then Some (CmdCreateContext (arg0, arg1))
    elif opcode = OP_DESTROY_CONTEXT then Some (CmdDestroyContext arg0)
    elif opcode = OP_CREATE_IOSURFACE then
        if payload.Length < 32 then None
        else
            Some (CmdCreateIoSurface {
                SurfaceId = arg0
                Width = getU32Le payload 0
                Height = getU32Le payload 4
                BytesPerRow = getU32Le payload 8
                Format = decodePixelFormat (getU32Le payload 12)
                BackingIpa = mkGuestIpa (getU64Le payload 16)
                BackingBytes = getU64Le payload 24 })
    elif opcode = OP_DESTROY_IOSURFACE then Some (CmdDestroyIoSurface arg0)
    elif opcode = OP_MAP_TASK_MEMORY then
        if payload.Length < 28 then None
        else
            Some (CmdMapTaskMemory {
                TaskId = arg0
                MapId = arg1
                GuestIpa = mkGuestIpa (getU64Le payload 0)
                GuestVa = getU64Le payload 8
                Length = getU64Le payload 16
                Flags = getU32Le payload 24 })
    elif opcode = OP_UNMAP_TASK_MEMORY then Some (CmdUnmapTaskMemory (arg0, arg1))
    elif opcode = OP_SUBMIT_SHADER_LIB then
        let fmt = detectShaderFormat payload
        Some (CmdSubmitShaderLibrary (arg0, fmt, payload.Length))
    elif opcode = OP_CREATE_PIPELINE then
        if payload.Length < 8 then None
        else Some (CmdCreatePipeline (arg0, getU32Le payload 0, getU32Le payload 4))
    elif opcode = OP_SUBMIT_RENDER_PASS then
        if payload.Length < 12 then None
        else Some (CmdSubmitRenderPass (arg0, arg1, getU32Le payload 0, getU32Le payload 4, getU32Le payload 8))
    elif opcode = OP_SUBMIT_COMPUTE then
        if payload.Length < 12 then None
        else Some (CmdSubmitCompute (arg0, arg1, getU32Le payload 0, getU32Le payload 4, getU32Le payload 8))
    elif opcode = OP_PRESENT_SURFACE then
        let tok = if payload.Length >= 8 then getU64Le payload 0 else 0UL
        Some (CmdPresentSurface (arg0, arg1, tok))
    elif opcode = OP_SIGNAL_FENCE then
        let fid = if payload.Length >= 8 then getU64Le payload 0 else (uint64 arg0 ||| (uint64 arg1 <<< 32))
        Some (CmdSignalFence fid)
    else
        Some (CmdRawVendor (opcode, arg0, arg1))

// ---- Live apple-gfx-mmio Device State & Execution --------------------------

type PvgInit =
    { Dma: GuestDma
      RaiseIrq: IrqSink
      ReadClock: ClockSource
      Frontend: PvgFrontend
      TraceRecorder: PvgTraceRecorder option
      DisplayWidth: uint32
      DisplayHeight: uint32
      DisplayScale: uint32 }

type State =
    { Dma: GuestDma
      RaiseIrq: IrqSink
      ReadClock: ClockSource
      Frontend: PvgFrontend
      Trace: PvgTraceRecorder option
      mutable Status: uint32
      mutable Ctrl: uint32
      mutable IntStatus: uint32
      mutable IntMask: uint32
      mutable CmdRingIpaLo: uint32
      mutable CmdRingIpaHi: uint32
      mutable CmdRingSize: uint32
      mutable CmdRingHead: uint32
      mutable CmdRingTail: uint32
      mutable CompRingIpaLo: uint32
      mutable CompRingIpaHi: uint32
      mutable CompRingSize: uint32
      mutable CompRingHead: uint32
      mutable CompRingTail: uint32
      mutable LastFence: uint64
      mutable DisplayWidth: uint32
      mutable DisplayHeight: uint32
      mutable DisplayScale: uint32
      Surfaces: PvgIoSurfaceInfo option[]
      TaskMems: PvgTaskMemoryMap option[]
      mutable ActiveSurfaces: int
      mutable ActiveTaskMems: int
      mutable CommandsProcessed: int64
      mutable ShadersCaptured: int64
      // Live-verified Apple `_PGDevice` MMIO bank (0x1000..0x1234)
      mutable PgBinaryVersionReg: uint32
      mutable PgRootPage: uint32
      mutable PgFifoBasePage: uint32
      mutable PgFifoLength: uint32
      mutable PgFifoStart: uint32
      mutable PgFifoWritten: uint32
      mutable PgFifoEnabled: bool
      mutable PgFifoWakeCount: uint32
      mutable PgInterruptFault: uint32
      mutable PgFifoFaultOffset: uint32
      mutable PgEfiDisplay: uint32
      mutable PgEfiModeSelect: uint32
      mutable PgEfiFbStart: uint32
      mutable PgEfiFbLength: uint32
      mutable PgEfiFbDepth: uint32
      mutable PgEfiFbMode: uint32
      mutable PgEfiFbStride: uint32
      mutable PgDisplayDoorbellCount: uint32
      mutable PgGuestDisplayPortCount: uint32
      // Live-verified Apple `PGIOSurfaceHostDevice` Region 1 MMIO bank (0x1000..0x1030, 64-bit LE)
      mutable IosfcRingBase: uint64
      mutable IosfcRingSize: uint64
      mutable IosfcDescBase: uint64
      mutable IosfcRingHead: uint64
      mutable IosfcRingTail: uint64
      mutable IosfcWakeCount: uint64 }

let create (init: PvgInit) : State =
    { Dma = init.Dma
      RaiseIrq = init.RaiseIrq
      ReadClock = init.ReadClock
      Frontend = init.Frontend
      Trace = init.TraceRecorder
      Status = PVG_STATUS_READY
      Ctrl = 0u
      IntStatus = 0u
      IntMask = 0u
      CmdRingIpaLo = 0u
      CmdRingIpaHi = 0u
      CmdRingSize = 0u
      CmdRingHead = 0u
      CmdRingTail = 0u
      CompRingIpaLo = 0u
      CompRingIpaHi = 0u
      CompRingSize = 0u
      CompRingHead = 0u
      CompRingTail = 0u
      LastFence = 0UL
      DisplayWidth = if init.DisplayWidth = 0u then 1920u else init.DisplayWidth
      DisplayHeight = if init.DisplayHeight = 0u then 1080u else init.DisplayHeight
      DisplayScale = if init.DisplayScale = 0u then 2u else init.DisplayScale
      Surfaces = Array.create PVG_MAX_SURFACES None
      TaskMems = Array.create PVG_MAX_TASKMEMS None
      ActiveSurfaces = 0
      ActiveTaskMems = 0
      CommandsProcessed = 0L
      ShadersCaptured = 0L
      PgBinaryVersionReg = 0u
      PgRootPage = 0u
      PgFifoBasePage = 0u
      PgFifoLength = 0u
      PgFifoStart = 0u
      PgFifoWritten = 0u
      PgFifoEnabled = false
      PgFifoWakeCount = 0u
      PgInterruptFault = 0u
      PgFifoFaultOffset = 0u
      PgEfiDisplay = 0u
      PgEfiModeSelect = 0u
      PgEfiFbStart = 0u
      PgEfiFbLength = 0u
      PgEfiFbDepth = 0u
      PgEfiFbMode = 0u
      PgEfiFbStride = 0u
      PgDisplayDoorbellCount = 0u
      PgGuestDisplayPortCount = 1u
      IosfcRingBase = 0UL
      IosfcRingSize = 0UL
      IosfcDescBase = 0UL
      IosfcRingHead = 0UL
      IosfcRingTail = 0UL
      IosfcWakeCount = 0UL }

let private emitTrace (st: State) (pc: uint64) (payload: PvgTracePayload) : unit =
    match st.Trace with
    | Some rec_ ->
        recordEvent rec_ { Timestamp = st.ReadClock (); Pc = pc; Payload = payload } |> ignore
    | None -> ()

let private assertIrq (st: State) (pc: uint64) (bits: uint32) : unit =
    st.IntStatus <- st.IntStatus ||| bits
    let active = (st.IntStatus &&& st.IntMask) <> 0u && (st.Ctrl &&& PVG_CTRL_ENABLE_IRQ) <> 0u
    if active then
        st.Status <- st.Status ||| PVG_STATUS_IRQ_PENDING
        emitTrace st pc (EvIrqAssert st.IntStatus)
        st.RaiseIrq ()

let private resetDevice (st: State) (pc: uint64) : unit =
    st.CmdRingHead <- 0u
    st.CmdRingTail <- 0u
    st.CompRingHead <- 0u
    st.CompRingTail <- 0u
    st.IntStatus <- 0u
    st.LastFence <- 0UL
    st.Status <- PVG_STATUS_READY
    let mutable i = 0
    while i < PVG_MAX_SURFACES do
        st.Surfaces.[i] <- None
        i <- i + 1
    i <- 0
    while i < PVG_MAX_TASKMEMS do
        st.TaskMems.[i] <- None
        i <- i + 1
    st.ActiveSurfaces <- 0
    st.ActiveTaskMems <- 0
    st.PgBinaryVersionReg <- 0u
    st.PgRootPage <- 0u
    st.PgFifoBasePage <- 0u
    st.PgFifoLength <- 0u
    st.PgFifoStart <- 0u
    st.PgFifoWritten <- 0u
    st.PgFifoEnabled <- false
    st.PgInterruptFault <- 0u
    st.PgFifoFaultOffset <- 0u
    st.Frontend.OnDeviceReset ()
    emitTrace st pc EvDeviceReset

let findIoSurface (st: State) (surfaceId: uint32) : PvgIoSurfaceInfo option =
    let mutable i = 0
    let mutable found = None
    while i < PVG_MAX_SURFACES && Option.isNone found do
        match st.Surfaces.[i] with
        | Some s when s.SurfaceId = surfaceId -> found <- Some s
        | _ -> ()
        i <- i + 1
    found

let private insertIoSurface (st: State) (info: PvgIoSurfaceInfo) : bool =
    let mutable freeSlot = -1
    let mutable dup = false
    let mutable i = 0
    while i < PVG_MAX_SURFACES do
        match st.Surfaces.[i] with
        | Some s when s.SurfaceId = info.SurfaceId -> dup <- true
        | None when freeSlot < 0 -> freeSlot <- i
        | _ -> ()
        i <- i + 1
    if dup || freeSlot < 0 then false
    else
        st.Surfaces.[freeSlot] <- Some info
        st.ActiveSurfaces <- st.ActiveSurfaces + 1
        true

let private removeIoSurface (st: State) (surfaceId: uint32) : bool =
    let mutable i = 0
    let mutable removed = false
    while i < PVG_MAX_SURFACES && not removed do
        match st.Surfaces.[i] with
        | Some s when s.SurfaceId = surfaceId ->
            st.Surfaces.[i] <- None
            st.ActiveSurfaces <- st.ActiveSurfaces - 1
            removed <- true
        | _ -> ()
        i <- i + 1
    removed

let private insertTaskMem (st: State) (tm: PvgTaskMemoryMap) : bool =
    let mutable freeSlot = -1
    let mutable dup = false
    let mutable i = 0
    while i < PVG_MAX_TASKMEMS do
        match st.TaskMems.[i] with
        | Some m when m.TaskId = tm.TaskId && m.MapId = tm.MapId -> dup <- true
        | None when freeSlot < 0 -> freeSlot <- i
        | _ -> ()
        i <- i + 1
    if dup || freeSlot < 0 then false
    else
        st.TaskMems.[freeSlot] <- Some tm
        st.ActiveTaskMems <- st.ActiveTaskMems + 1
        true

let private removeTaskMem (st: State) (taskId: uint32) (mapId: uint32) : bool =
    let mutable i = 0
    let mutable removed = false
    while i < PVG_MAX_TASKMEMS && not removed do
        match st.TaskMems.[i] with
        | Some m when m.TaskId = taskId && m.MapId = mapId ->
            st.TaskMems.[i] <- None
            st.ActiveTaskMems <- st.ActiveTaskMems - 1
            removed <- true
        | _ -> ()
        i <- i + 1
    removed

let private writeCompletion (st: State) (seqId: uint32) (status: uint32) (result: uint64) : unit =
    if st.CompRingSize > 0u && st.CompRingSize <= uint32 PVG_MAX_RING_SIZE then
        let compBase = mkGuestIpa (uint64 st.CompRingIpaLo ||| (uint64 st.CompRingIpaHi <<< 32))
        let slot = st.CompRingTail % st.CompRingSize
        let entryIpa = addGuestIpa compBase (uint64 slot * 16UL)
        let buf = Array.zeroCreate<byte> 16
        putU32Le buf 0 seqId
        putU32Le buf 4 status
        putU64Le buf 8 result
        let _ = st.Dma.WriteBytes entryIpa buf 0 16
        st.CompRingTail <- st.CompRingTail + 1u

let private processOneDescriptor (st: State) (pc: uint64) (desc: byte[]) : uint32 =
    let seqId = getU32Le desc 0
    let opcode = getU32Le desc 4
    let arg0 = getU32Le desc 8
    let arg1 = getU32Le desc 12
    let payloadIpa = mkGuestIpa (getU64Le desc 16)
    let payloadLen = int (getU32Le desc 24)
    let flags = getU32Le desc 28

    if payloadLen < 0 || payloadLen > PVG_MAX_PAYLOAD_BYTES then
        writeCompletion st seqId COMP_ERR_DMA 0UL
        emitTrace st pc (EvRingComplete (seqId, COMP_ERR_DMA, 0UL))
        PVG_INT_ERROR
    else
        let payload = Array.zeroCreate<byte> payloadLen
        let dmaOk =
            if payloadLen = 0 then true
            else st.Dma.ReadBytes payloadIpa payload 0 payloadLen
        if not dmaOk then
            writeCompletion st seqId COMP_ERR_DMA 0UL
            emitTrace st pc (EvRingComplete (seqId, COMP_ERR_DMA, 0UL))
            PVG_INT_ERROR
        else
            emitTrace st pc (EvRingSubmit (seqId, opcode, arg0, arg1, payloadIpa, flags, payload))
            let mutable compStatus = COMP_OK
            let mutable compResult = 0UL
            let mutable irqBits = PVG_INT_COMPLETION

            match decodeRingCommand opcode arg0 arg1 payload with
            | None ->
                compStatus <- COMP_ERR_INVALID_OP
                irqBits <- irqBits ||| PVG_INT_ERROR
            | Some cmd ->
                match cmd with
                | CmdCreateIoSurface info ->
                    if not (insertIoSurface st info) then
                        compStatus <- COMP_ERR_TABLE_FULL
                    elif not (st.Frontend.OnCreateIoSurface info) then
                        removeIoSurface st info.SurfaceId |> ignore
                        compStatus <- COMP_ERR_FRONTEND
                    else
                        emitTrace st pc (EvIoSurfaceCreate info)
                        compResult <- uint64 info.SurfaceId
                | CmdDestroyIoSurface sid ->
                    if removeIoSurface st sid then
                        st.Frontend.OnDestroyIoSurface sid
                        emitTrace st pc (EvIoSurfaceDestroy sid)
                    else
                        compStatus <- COMP_ERR_INVALID_HANDLE
                | CmdMapTaskMemory tm ->
                    if not (insertTaskMem st tm) then
                        compStatus <- COMP_ERR_TABLE_FULL
                    elif not (st.Frontend.OnMapTaskMemory tm) then
                        removeTaskMem st tm.TaskId tm.MapId |> ignore
                        compStatus <- COMP_ERR_FRONTEND
                    else
                        emitTrace st pc (EvTaskMemMap tm)
                        compResult <- uint64 tm.MapId
                | CmdUnmapTaskMemory (tid, mid) ->
                    if removeTaskMem st tid mid then
                        st.Frontend.OnUnmapTaskMemory tid mid
                        emitTrace st pc (EvTaskMemUnmap (tid, mid))
                    else
                        compStatus <- COMP_ERR_INVALID_HANDLE
                | CmdSubmitShaderLibrary (libId, fmt, _) ->
                    st.ShadersCaptured <- st.ShadersCaptured + 1L
                    emitTrace st pc (EvShaderBlob (libId, fmt, payload))
                    if not (st.Frontend.OnShaderBlob libId fmt payload) then
                        compStatus <- COMP_ERR_FRONTEND
                    else
                        compResult <- uint64 libId
                | CmdPresentSurface (sid, dispId, token) ->
                    if Option.isNone (findIoSurface st sid) then
                        compStatus <- COMP_ERR_INVALID_HANDLE
                    else
                        st.Frontend.OnPresent sid dispId token
                        emitTrace st pc (EvPresent (sid, dispId, token))
                        irqBits <- irqBits ||| PVG_INT_PRESENT
                        compResult <- token
                | CmdSignalFence fid ->
                    st.LastFence <- fid
                    st.Frontend.OnFenceCompleted fid
                    emitTrace st pc (EvFence fid)
                    irqBits <- irqBits ||| PVG_INT_FENCE
                    compResult <- fid
                | otherCmd ->
                    compStatus <- st.Frontend.OnCommand seqId otherCmd payload
                    if compStatus <> COMP_OK then irqBits <- irqBits ||| PVG_INT_ERROR

            st.CommandsProcessed <- st.CommandsProcessed + 1L
            writeCompletion st seqId compStatus compResult
            emitTrace st pc (EvRingComplete (seqId, compStatus, compResult))
            irqBits

let private ringDoorbell (st: State) (pc: uint64) : unit =
    if (st.Ctrl &&& PVG_CTRL_ENABLE_RING) <> 0u && st.CmdRingSize > 0u && st.CmdRingSize <= uint32 PVG_MAX_RING_SIZE then
        let ringBase = mkGuestIpa (uint64 st.CmdRingIpaLo ||| (uint64 st.CmdRingIpaHi <<< 32))
        let desc = Array.zeroCreate<byte> 32
        let mutable processed = 0u
        let mutable aggIrq = 0u
        while st.CmdRingHead <> st.CmdRingTail && processed < st.CmdRingSize do
            let slot = st.CmdRingHead % st.CmdRingSize
            let descIpa = addGuestIpa ringBase (uint64 slot * 32UL)
            st.CmdRingHead <- st.CmdRingHead + 1u
            processed <- processed + 1u
            if st.Dma.ReadBytes descIpa desc 0 32 then
                aggIrq <- aggIrq ||| processOneDescriptor st pc desc
            else
                st.Status <- st.Status ||| PVG_STATUS_FAULT
                aggIrq <- aggIrq ||| PVG_INT_ERROR
        if aggIrq <> 0u then
            assertIrq st pc aggIrq

/// MMIO read with guest caller PC (recorded into PVG-TRACE).
let mmioReadAtPc (st: State) (pc: uint64) (off: int) (size: int) : uint64 =
    let sz = if size < 1 then 1 elif size > 8 then 8 else size
    let v =
        if off = OFF_MAGIC then uint64 PVG_MAGIC
        elif off = OFF_VERSION then uint64 PVG_VERSION
        elif off = OFF_FEATURES then
            uint64 (PVG_FEAT_IOSURFACE ||| PVG_FEAT_TASK_MEMORY ||| PVG_FEAT_AIR_METALLIB ||| PVG_FEAT_COMPUTE ||| PVG_FEAT_MULTI_DISPLAY ||| PVG_FEAT_TRACE)
        elif off = OFF_STATUS then uint64 st.Status
        elif off = OFF_CTRL then uint64 st.Ctrl
        elif off = OFF_INT_STATUS then uint64 st.IntStatus
        elif off = OFF_INT_MASK then uint64 st.IntMask
        elif off = OFF_CMD_RING_IPA_LO then uint64 st.CmdRingIpaLo
        elif off = OFF_CMD_RING_IPA_HI then uint64 st.CmdRingIpaHi
        elif off = OFF_CMD_RING_SIZE then uint64 st.CmdRingSize
        elif off = OFF_CMD_RING_HEAD then uint64 st.CmdRingHead
        elif off = OFF_CMD_RING_TAIL then uint64 st.CmdRingTail
        elif off = OFF_COMP_RING_IPA_LO then uint64 st.CompRingIpaLo
        elif off = OFF_COMP_RING_IPA_HI then uint64 st.CompRingIpaHi
        elif off = OFF_COMP_RING_SIZE then uint64 st.CompRingSize
        elif off = OFF_COMP_RING_HEAD then uint64 st.CompRingHead
        elif off = OFF_COMP_RING_TAIL then uint64 st.CompRingTail
        elif off = OFF_LAST_FENCE_LO then if sz = 8 then st.LastFence else st.LastFence &&& 0xFFFFFFFFUL
        elif off = OFF_LAST_FENCE_HI then st.LastFence >>> 32
        elif off = OFF_DISPLAY_WIDTH then uint64 st.DisplayWidth
        elif off = OFF_DISPLAY_HEIGHT then uint64 st.DisplayHeight
        elif off = OFF_DISPLAY_SCALE then uint64 st.DisplayScale
        elif off = OFF_SURFACE_COUNT then uint64 st.ActiveSurfaces
        elif off = OFF_TASKMEM_COUNT then uint64 st.ActiveTaskMems
        elif off = OFF_TRACE_EVENTS then
            match st.Trace with Some r -> uint64 r.EventCount | None -> 0UL
        elif off = OFF_TRACE_BYTES then
            match st.Trace with Some r -> uint64 (r.Store.Length ()) | None -> 0UL
        // Live-verified Apple `_PGDevice` MMIO bank (0x1000..0x1234)
        elif off = PG_REG_ROOT_PAGE then uint64 st.PgRootPage
        elif off = PG_REG_READ_INT_FAULT then uint64 st.PgInterruptFault
        elif off = PG_REG_BINARY_VERSION then uint64 st.PgBinaryVersionReg
        elif off = PG_REG_FIFO_FAULT_OFFSET then uint64 st.PgFifoFaultOffset
        elif off = PG_REG_EFI_DISPLAY then uint64 st.PgEfiDisplay
        elif off = PG_REG_EFI_MODE_COUNT then 1UL
        elif off = PG_REG_EFI_MODE_VALUE then (uint64 st.DisplayWidth <<< 16) ||| uint64 st.DisplayHeight
        elif off = PG_REG_EFI_FB_START then uint64 st.PgEfiFbStart
        elif off = PG_REG_EFI_FB_LENGTH then uint64 st.PgEfiFbLength
        elif off = PG_REG_EFI_FB_DEPTH then uint64 st.PgEfiFbDepth
        elif off = PG_REG_EFI_FB_MODE then uint64 st.PgEfiFbMode
        elif off = PG_REG_EFI_STRIDE_ALIGN then 64UL
        elif off = PG_REG_EFI_FB_STRIDE then uint64 st.PgEfiFbStride
        elif off = PG_REG_GUEST_DISPLAY_PORT_COUNT then uint64 st.PgGuestDisplayPortCount
        elif off = PG_REG_GUEST_DISPLAY_PORT_CONN then 0UL
        else 0UL
    emitTrace st pc (EvMmioRead (uint32 off, uint32 sz, v))
    v

let mmioRead (st: State) (off: int) (size: int) : uint64 =
    mmioReadAtPc st 0UL off size

/// MMIO write with guest caller PC (recorded into PVG-TRACE).
let mmioWriteAtPc (st: State) (pc: uint64) (off: int) (size: int) (value: uint64) : unit =
    let sz = if size < 1 then 1 elif size > 8 then 8 else size
    let v32 = uint32 (value &&& 0xFFFFFFFFUL)
    emitTrace st pc (EvMmioWrite (uint32 off, uint32 sz, value))
    if off = OFF_CTRL then
        if (v32 &&& PVG_CTRL_RESET) <> 0u then
            resetDevice st pc
        st.Ctrl <- v32 &&& ~~~PVG_CTRL_RESET
        if (st.Ctrl &&& PVG_CTRL_ENABLE_RING) <> 0u then
            st.Status <- st.Status ||| PVG_STATUS_RING_ENABLED
        else
            st.Status <- st.Status &&& ~~~PVG_STATUS_RING_ENABLED
    elif off = OFF_INT_STATUS then
        st.IntStatus <- st.IntStatus &&& ~~~v32
        if (st.IntStatus &&& st.IntMask) = 0u then
            st.Status <- st.Status &&& ~~~PVG_STATUS_IRQ_PENDING
    elif off = OFF_INT_MASK then
        st.IntMask <- v32
    elif off = OFF_CMD_RING_IPA_LO then
        st.CmdRingIpaLo <- v32
        if sz = 8 then st.CmdRingIpaHi <- uint32 (value >>> 32)
    elif off = OFF_CMD_RING_IPA_HI then st.CmdRingIpaHi <- v32
    elif off = OFF_CMD_RING_SIZE then
        if v32 <= uint32 PVG_MAX_RING_SIZE then st.CmdRingSize <- v32
    elif off = OFF_CMD_RING_TAIL then st.CmdRingTail <- v32
    elif off = OFF_COMP_RING_IPA_LO then
        st.CompRingIpaLo <- v32
        if sz = 8 then st.CompRingIpaHi <- uint32 (value >>> 32)
    elif off = OFF_COMP_RING_IPA_HI then st.CompRingIpaHi <- v32
    elif off = OFF_COMP_RING_SIZE then
        if v32 <= uint32 PVG_MAX_RING_SIZE then st.CompRingSize <- v32
    elif off = OFF_COMP_RING_HEAD then st.CompRingHead <- v32
    elif off = OFF_DOORBELL then
        ringDoorbell st pc
    // Live-verified Apple `_PGDevice` MMIO bank (0x1000..0x1234)
    elif off = PG_REG_ENABLE_FIFO then
        st.PgFifoEnabled <- v32 <> 0u
        if st.PgFifoEnabled then st.Status <- st.Status ||| PVG_STATUS_RING_ENABLED
        else st.Status <- st.Status &&& ~~~PVG_STATUS_RING_ENABLED
    elif off = PG_REG_FIFO_LENGTH then st.PgFifoLength <- v32
    elif off = PG_REG_FIFO_WRITTEN then st.PgFifoWritten <- v32
    elif off = PG_REG_FIFO_START then st.PgFifoStart <- v32
    elif off = PG_REG_ROOT_PAGE then st.PgRootPage <- v32
    elif off = PG_REG_WAKE_FIFO then
        st.PgFifoWakeCount <- st.PgFifoWakeCount + 1u
        if (st.Ctrl &&& PVG_CTRL_ENABLE_RING) <> 0u then ringDoorbell st pc
    elif off = PG_REG_RESUME_FIFO || off = PG_REG_RESUME_CHILD_FIFO then
        st.PgInterruptFault <- 0u
    elif off = PG_REG_FIFO_BASE_PAGE then st.PgFifoBasePage <- v32
    elif off = PG_REG_BINARY_VERSION then
        if v32 >= PG_BINARY_VERSION_MIN && v32 <= PG_BINARY_VERSION_MAX then
            st.PgBinaryVersionReg <- PG_BINARY_VERSION_ACK_BIT ||| v32
        else
            st.PgBinaryVersionReg <- v32
    elif off = PG_REG_EFI_DISPLAY then st.PgEfiDisplay <- v32
    elif off = PG_REG_EFI_MODE_SELECT then st.PgEfiModeSelect <- v32
    elif off = PG_REG_EFI_FB_START then st.PgEfiFbStart <- v32
    elif off = PG_REG_EFI_FB_LENGTH then st.PgEfiFbLength <- v32
    elif off = PG_REG_EFI_FB_DEPTH then st.PgEfiFbDepth <- v32
    elif off = PG_REG_EFI_FB_MODE then st.PgEfiFbMode <- v32
    elif off = PG_REG_RING_DISPLAY_DOORBELL then
        st.PgDisplayDoorbellCount <- st.PgDisplayDoorbellCount + 1u
        st.Frontend.OnPresent 0u v32 (uint64 st.PgDisplayDoorbellCount)
        emitTrace st pc (EvPresent (0u, v32, uint64 st.PgDisplayDoorbellCount))
    elif off = PG_REG_EFI_FB_STRIDE then st.PgEfiFbStride <- v32

let mmioWrite (st: State) (off: int) (size: int) (value: uint64) : unit =
    mmioWriteAtPc st 0UL off size value

/// Real Apple `PGIOSurfaceHostDevice` Region 1 MMIO read (0x3021_0000, 64-bit LE, unmapped = ~0ULL).
let iosfcMmioReadAtPc (st: State) (pc: uint64) (off: int) (size: int) : uint64 =
    let sz = if size < 1 then 1 elif size > 8 then 8 else size
    let v =
        if off = PGIOSFC_REG_RING_BASE then st.IosfcRingBase
        elif off = PGIOSFC_REG_RING_SIZE then st.IosfcRingSize
        elif off = PGIOSFC_REG_DESC_BASE then st.IosfcDescBase
        elif off = PGIOSFC_REG_RING_HEAD then st.IosfcRingHead
        elif off = PGIOSFC_REG_RING_TAIL then st.IosfcRingTail
        elif off = PGIOSFC_REG_STATUS_VER then 1UL
        elif off = PGIOSFC_REG_WAKE_DOORBELL then 0UL
        else 0xFFFFFFFFFFFFFFFFUL
    emitTrace st pc (EvMmioRead (0x10000u + uint32 off, uint32 sz, v))
    v

let iosfcMmioRead (st: State) (off: int) (size: int) : uint64 =
    iosfcMmioReadAtPc st 0UL off size

/// Real Apple `PGIOSurfaceHostDevice` Region 1 MMIO write (0x3021_0000, 64-bit LE).
let iosfcMmioWriteAtPc (st: State) (pc: uint64) (off: int) (size: int) (value: uint64) : unit =
    let sz = if size < 1 then 1 elif size > 8 then 8 else size
    emitTrace st pc (EvMmioWrite (0x10000u + uint32 off, uint32 sz, value))
    if off = PGIOSFC_REG_RING_BASE then st.IosfcRingBase <- value
    elif off = PGIOSFC_REG_RING_SIZE then st.IosfcRingSize <- value
    elif off = PGIOSFC_REG_DESC_BASE then st.IosfcDescBase <- value
    elif off = PGIOSFC_REG_RING_HEAD then st.IosfcRingHead <- value
    elif off = PGIOSFC_REG_RING_TAIL then st.IosfcRingTail <- value
    elif off = PGIOSFC_REG_WAKE_DOORBELL then st.IosfcWakeCount <- st.IosfcWakeCount + 1UL

let iosfcMmioWrite (st: State) (off: int) (size: int) (value: uint64) : unit =
    iosfcMmioWriteAtPc st 0UL off size value

// ---- Deterministic Offline PVG-TRACE Replayer ------------------------------

module PvgReplayer =

    type ReplayReport =
        { TotalEvents: int
          MmioReads: int
          MmioWrites: int
          RingSubmits: int
          SurfacesCreated: int
          SurfacesDestroyed: int
          TaskMemsMapped: int
          TaskMemsUnmapped: int
          ShadersReplayed: int
          CommandsReplayed: int
          PresentsReplayed: int
          FencesReplayed: int
          DeviceResets: int
          FrontendFailures: int }

    /// Replay decoded PVG-TRACE events deterministically against any PvgFrontend.
    /// Produces the exact same sequence of PvgFrontend calls as live guest execution!
    let replayEvents (events: PvgTraceEvent list) (frontend: PvgFrontend) : ReplayReport =
        let mutable total = 0
        let mutable mmioRd = 0
        let mutable mmioWr = 0
        let mutable ringSub = 0
        let mutable surfNew = 0
        let mutable surfDel = 0
        let mutable tmMap = 0
        let mutable tmUnmap = 0
        let mutable shaders = 0
        let mutable cmds = 0
        let mutable presents = 0
        let mutable fences = 0
        let mutable resets = 0
        let mutable failures = 0

        let mutable cur = events
        while not (List.isEmpty cur) do
            let ev = List.head cur
            total <- total + 1
            match ev.Payload with
            | EvMmioRead _ -> mmioRd <- mmioRd + 1
            | EvMmioWrite _ -> mmioWr <- mmioWr + 1
            | EvDeviceReset ->
                resets <- resets + 1
                frontend.OnDeviceReset ()
            | EvIoSurfaceCreate info ->
                surfNew <- surfNew + 1
                if not (frontend.OnCreateIoSurface info) then failures <- failures + 1
            | EvIoSurfaceDestroy sid ->
                surfDel <- surfDel + 1
                frontend.OnDestroyIoSurface sid
            | EvTaskMemMap tm ->
                tmMap <- tmMap + 1
                if not (frontend.OnMapTaskMemory tm) then failures <- failures + 1
            | EvTaskMemUnmap (tid, mid) ->
                tmUnmap <- tmUnmap + 1
                frontend.OnUnmapTaskMemory tid mid
            | EvShaderBlob (libId, fmt, blob) ->
                shaders <- shaders + 1
                if not (frontend.OnShaderBlob libId fmt blob) then failures <- failures + 1
            | EvPresent (sid, dispId, token) ->
                presents <- presents + 1
                frontend.OnPresent sid dispId token
            | EvFence fid ->
                fences <- fences + 1
                frontend.OnFenceCompleted fid
            | EvRingSubmit (seqId, opcode, arg0, arg1, _, _, payload) ->
                ringSub <- ringSub + 1
                // Dispatch non-lifecycle commands (context, pipeline, render pass, compute, raw vendor)
                // directly to frontend.OnCommand; lifecycle events are replayed from their canonical records.
                match decodeRingCommand opcode arg0 arg1 payload with
                | Some (CmdCreateIoSurface _)
                | Some (CmdDestroyIoSurface _)
                | Some (CmdMapTaskMemory _)
                | Some (CmdUnmapTaskMemory _)
                | Some (CmdSubmitShaderLibrary _)
                | Some (CmdPresentSurface _)
                | Some (CmdSignalFence _)
                | None -> ()
                | Some cmd ->
                    cmds <- cmds + 1
                    if frontend.OnCommand seqId cmd payload <> COMP_OK then
                        failures <- failures + 1
            | EvRingComplete _
            | EvIrqAssert _ -> ()
            cur <- List.tail cur

        { TotalEvents = total
          MmioReads = mmioRd
          MmioWrites = mmioWr
          RingSubmits = ringSub
          SurfacesCreated = surfNew
          SurfacesDestroyed = surfDel
          TaskMemsMapped = tmMap
          TaskMemsUnmapped = tmUnmap
          ShadersReplayed = shaders
          CommandsReplayed = cmds
          PresentsReplayed = presents
          FencesReplayed = fences
          DeviceResets = resets
          FrontendFailures = failures }

    /// Decode a binary PVG-TRACE blob and replay it deterministically against `frontend`.
    let replayBinary (blob: byte[]) (frontend: PvgFrontend) : PvgTraceResult<ReplayReport> =
        match PvgTraceCodec.decode blob with
        | TraceErr e -> TraceErr e
        | TraceOk events -> TraceOk (replayEvents events frontend)
