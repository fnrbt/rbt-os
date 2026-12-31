module Rbt.Drivers.Nvidia.GspRpc

// =============================================================================
// Pure-F# NVIDIA GSP-RM RPC Ring Transport & Message Protocol
// =============================================================================
// Freestanding-compatible (zero BCL deps, zero-copy DMA byte[] ring buffers).
// Implements Open GPU Kernel Modules GSP-RM SPSC command (TX) & message (RX)
// queue rings, NV_GSP_MSG_QUEUE_ELEMENT framing, XOR-folded 64-bit checksums,
// strict bounds validation, pinned firmware table, and core RM RPCs.

open Rbt.Drivers.Nvidia.Regs

module Const =
    let [<Literal>] PageSize       = 4096
    let [<Literal>] ElemHeaderSize = 64   // NV_GSP_MSG_QUEUE_ELEMENT header
    let [<Literal>] RpcHeaderSize  = 32   // rpc_message_header_v
    let [<Literal>] TotalHdrSize   = 96   // ElemHeaderSize + RpcHeaderSize
    let [<Literal>] RpcHeaderVer   = 0x03000000u
    let [<Literal>] RpcSignature   = 0x43505256u // 'VRPC'

    // GSP-RM RPC function opcodes (Open GPU Kernel Modules vgpu/rpc_headers.h)
    let [<Literal>] FnFree             = 0x0Au
    let [<Literal>] FnGspSetSystemInfo = 0x15u
    let [<Literal>] FnGspRmAlloc       = 0x2Eu
    let [<Literal>] FnGspRmControl     = 0x2Fu
    let [<Literal>] FnSetRegistry      = 0x4Au
    let [<Literal>] FnGspInitPostGpu   = 0x4Fu
    let [<Literal>] EvGspInitDone      = 0x1001u

    // RPC status codes
    let [<Literal>] NvOk               = 0x00000000u
    let [<Literal>] NvErrGeneric       = 0x0000FFFFu

    // TX/RX queue header byte offsets inside page 0 (TX hdr) and page 1 (RX hdr)
    let [<Literal>] TxHdrOffVersion    = 0
    let [<Literal>] TxHdrOffSize       = 4
    let [<Literal>] TxHdrOffEntryOff   = 8
    let [<Literal>] TxHdrOffMsgSize    = 12
    let [<Literal>] TxHdrOffMsgCount   = 16
    let [<Literal>] TxHdrOffWritePtr   = 20
    let [<Literal>] TxHdrOffFlags      = 24
    let [<Literal>] TxHdrOffRxHdrOff   = 28
    let [<Literal>] RxHdrOffReadPtr    = 0

/// Pinned GSP firmware image selector (matches common/inc/nv-firmware.h).
module FirmwareImage =
    let [<Literal>] GspTu10x = 1 // gsp_tu10x.bin (TU10x, TU11x, GA100)
    let [<Literal>] GspGa10x = 2 // gsp_ga10x.bin (GA10x, AD10x, GH100, GB10x, GB20x)

/// Pinned GSP firmware ABI table (Turing -> Ampere -> Ada -> Blackwell, 595.71.05).
[<Struct>]
type PinnedGspFirmware = {
    Arch: NvArch
    MajorVer: int
    MinorVer: int
    PatchVer: int
    RequiresRiscvBoot: bool
    MinWpr2MiB: int
    FirmwareTag: int      // 0x16=tu10x, 0x17=ga10x, 0x19=ad10x, 0x1B=gb20x
    FirmwareImage: int    // FirmwareImage.GspTu10x or FirmwareImage.GspGa10x
}

let pinnedGspFirmwareTable : PinnedGspFirmware[] =
    [| { Arch = NvArch.ArchTuring;    MajorVer = 595; MinorVer = 71; PatchVer = 5; RequiresRiscvBoot = false; MinWpr2MiB = 128; FirmwareTag = 0x16; FirmwareImage = FirmwareImage.GspTu10x }
       { Arch = NvArch.ArchAmpere;    MajorVer = 595; MinorVer = 71; PatchVer = 5; RequiresRiscvBoot = true;  MinWpr2MiB = 128; FirmwareTag = 0x17; FirmwareImage = FirmwareImage.GspGa10x }
       { Arch = NvArch.ArchAda;       MajorVer = 595; MinorVer = 71; PatchVer = 5; RequiresRiscvBoot = true;  MinWpr2MiB = 128; FirmwareTag = 0x19; FirmwareImage = FirmwareImage.GspGa10x }
       { Arch = NvArch.ArchBlackwell; MajorVer = 595; MinorVer = 71; PatchVer = 5; RequiresRiscvBoot = true;  MinWpr2MiB = 256; FirmwareTag = 0x1B; FirmwareImage = FirmwareImage.GspGa10x } |]

let tryLookupPinnedFirmware (arch: NvArch) : PinnedGspFirmware voption =
    let mutable res = ValueNone
    let mutable i = 0
    while res.IsNone && i < pinnedGspFirmwareTable.Length do
        if pinnedGspFirmwareTable.[i].Arch = arch then
            res <- ValueSome pinnedGspFirmwareTable.[i]
        i <- i + 1
    res

// Little-endian DMA memory helpers (zero allocation)
let inline readU32 (b: byte[]) (off: int) : uint32 =
    uint32 b.[off]
    ||| (uint32 b.[off + 1] <<< 8)
    ||| (uint32 b.[off + 2] <<< 16)
    ||| (uint32 b.[off + 3] <<< 24)

let inline writeU32 (b: byte[]) (off: int) (v: uint32) : unit =
    b.[off]     <- byte (v &&& 0xFFu)
    b.[off + 1] <- byte ((v >>> 8) &&& 0xFFu)
    b.[off + 2] <- byte ((v >>> 16) &&& 0xFFu)
    b.[off + 3] <- byte ((v >>> 24) &&& 0xFFu)

let inline readU64 (b: byte[]) (off: int) : uint64 =
    uint64 (readU32 b off) ||| (uint64 (readU32 b (off + 4)) <<< 32)

let inline writeU64 (b: byte[]) (off: int) (v: uint64) : unit =
    writeU32 b off (uint32 (v &&& 0xFFFFFFFFUL))
    writeU32 b (off + 4) (uint32 (v >>> 32))

/// Exact NVIDIA GSP-RM XOR-folded 64-bit checksum over bytes [startOff .. startOff + byteLen - 1].
let computeChecksum (buf: byte[]) (startOff: int) (byteLen: int) : uint32 =
    let mutable acc = 0UL
    let mutable off = startOff
    let fullEnd = startOff + (byteLen &&& ~~~7)
    while off < fullEnd do
        acc <- acc ^^^ readU64 buf off
        off <- off + 8
    let rem = startOff + byteLen - off
    if rem > 0 then
        let mutable tail = 0UL
        let mutable k = 0
        while k < rem do
            tail <- tail ||| (uint64 buf.[off + k] <<< (k * 8))
            k <- k + 1
        acc <- acc ^^^ tail
    uint32 ((acc >>> 32) ^^^ (acc &&& 0xFFFFFFFFUL))

[<Struct>]
type GspRpcError =
    | ErrQueueFull
    | ErrQueueEmpty
    | ErrPayloadTooLarge
    | ErrBadLength
    | ErrBadSignature
    | ErrBadVersion
    | ErrBadChecksum
    | ErrBadElemCount
    | ErrBufferTooSmall

/// Decoded GSP-RM RPC message view.
type GspRpcMessage = {
    SeqNum: uint32
    Function: uint32
    RpcResult: uint32
    Payload: byte[]
}

/// Single SPSC GSP-RM Queue Ring backed by DMA-coherent page-aligned memory.
/// Layout starting at `BaseOff` in `DmaMem`:
///   Page 0: TX header (writePtr written by producer)
///   Page 1: RX header (readPtr written by consumer)
///   Pages 2 .. (2 + RingPages - 1): circular element slots (4 KiB each)
type GspQueueRing = {
    DmaMem: byte[]
    BaseOff: int
    DmaPhysBase: uint64
    RingPages: int
    mutable NextSeq: uint32
}

module GspQueueRing =
    let createAt (dmaMem: byte[]) (baseOff: int) (dmaPhysBase: uint64) (ringPages: int) : Result<GspQueueRing, GspRpcError> =
        let requiredBytes = (ringPages + 2) * Const.PageSize
        if ringPages < 4 || baseOff < 0 || baseOff + requiredBytes > dmaMem.Length then
            Error ErrBufferTooSmall
        else
            // Zero TX and RX header pages
            let mutable i = 0
            while i < 2 * Const.PageSize do
                dmaMem.[baseOff + i] <- 0uy
                i <- i + 1
            // Populate msgqTxHeader in page 0
            writeU32 dmaMem (baseOff + Const.TxHdrOffVersion) 0u
            writeU32 dmaMem (baseOff + Const.TxHdrOffSize) (uint32 (ringPages * Const.PageSize))
            writeU32 dmaMem (baseOff + Const.TxHdrOffEntryOff) (uint32 (2 * Const.PageSize))
            writeU32 dmaMem (baseOff + Const.TxHdrOffMsgSize) (uint32 Const.PageSize)
            writeU32 dmaMem (baseOff + Const.TxHdrOffMsgCount) (uint32 ringPages)
            writeU32 dmaMem (baseOff + Const.TxHdrOffWritePtr) 0u
            writeU32 dmaMem (baseOff + Const.TxHdrOffFlags) 0u
            writeU32 dmaMem (baseOff + Const.TxHdrOffRxHdrOff) (uint32 Const.PageSize)
            // Populate msgqRxHeader in page 1
            writeU32 dmaMem (baseOff + Const.PageSize + Const.RxHdrOffReadPtr) 0u
            Ok { DmaMem = dmaMem; BaseOff = baseOff; DmaPhysBase = dmaPhysBase; RingPages = ringPages; NextSeq = 1u }

    let create (dmaMem: byte[]) (dmaPhysBase: uint64) (ringPages: int) : Result<GspQueueRing, GspRpcError> =
        createAt dmaMem 0 dmaPhysBase ringPages

    let getWritePtr (q: GspQueueRing) : int =
        int (readU32 q.DmaMem (q.BaseOff + Const.TxHdrOffWritePtr))

    let setWritePtr (q: GspQueueRing) (v: int) : unit =
        writeU32 q.DmaMem (q.BaseOff + Const.TxHdrOffWritePtr) (uint32 v)

    let getReadPtr (q: GspQueueRing) : int =
        int (readU32 q.DmaMem (q.BaseOff + Const.PageSize + Const.RxHdrOffReadPtr))

    let setReadPtr (q: GspQueueRing) (v: int) : unit =
        writeU32 q.DmaMem (q.BaseOff + Const.PageSize + Const.RxHdrOffReadPtr) (uint32 v)

    let freePages (q: GspQueueRing) : int =
        let wp = getWritePtr q
        let rp = getReadPtr q
        if wp >= rp then (q.RingPages - 1) - (wp - rp)
        else (rp - wp) - 1

    let usedPages (q: GspQueueRing) : int =
        let wp = getWritePtr q
        let rp = getReadPtr q
        if wp >= rp then wp - rp
        else q.RingPages - (rp - wp)

    let private slotOffset (q: GspQueueRing) (pageIdx: int) : int =
        q.BaseOff + (2 + pageIdx) * Const.PageSize

    /// Enqueue an RPC message onto the SPSC ring (handles page wrap-around & XOR checksum).
    let enqueue (q: GspQueueRing) (fnCode: uint32) (rpcResult: uint32) (payload: byte[]) : Result<uint32, GspRpcError> =
        let totalBytes = Const.TotalHdrSize + payload.Length
        let elemCount = (totalBytes + Const.PageSize - 1) / Const.PageSize
        if payload.Length < 0 || elemCount > q.RingPages - 1 then
            Error ErrPayloadTooLarge
        elif freePages q < elemCount then
            Error ErrQueueFull
        else
            // Assemble contiguous message frame to compute exact checksum before ring write
            let frameLen = elemCount * Const.PageSize
            let frame = Array.zeroCreate<byte> frameLen
            let seq = q.NextSeq
            q.NextSeq <- q.NextSeq + 1u

            // Element header (64 bytes): checkSum at 32, seqNum at 36, elemCount at 40
            writeU32 frame 36 seq
            writeU32 frame 40 (uint32 elemCount)
            writeU32 frame 44 0u

            // RPC header (32 bytes at offset 64)
            let rpcLen = uint32 (Const.RpcHeaderSize + payload.Length)
            writeU32 frame (Const.ElemHeaderSize + 0)  Const.RpcHeaderVer
            writeU32 frame (Const.ElemHeaderSize + 4)  Const.RpcSignature
            writeU32 frame (Const.ElemHeaderSize + 8)  rpcLen
            writeU32 frame (Const.ElemHeaderSize + 12) fnCode
            writeU32 frame (Const.ElemHeaderSize + 16) rpcResult
            writeU32 frame (Const.ElemHeaderSize + 20) 0u
            writeU32 frame (Const.ElemHeaderSize + 24) seq
            writeU32 frame (Const.ElemHeaderSize + 28) 0u

            // Copy payload into frame
            let mutable i = 0
            while i < payload.Length do
                frame.[Const.TotalHdrSize + i] <- payload.[i]
                i <- i + 1

            // Compute checksum starting from offset 36 (seqNum) across remaining frame bytes
            let csum = computeChecksum frame 36 (totalBytes - 36)
            writeU32 frame 32 csum

            // Write pages into circular ring
            let mutable wp = getWritePtr q
            let mutable p = 0
            while p < elemCount do
                let dstBase = slotOffset q wp
                let srcBase = p * Const.PageSize
                let mutable k = 0
                while k < Const.PageSize do
                    q.DmaMem.[dstBase + k] <- frame.[srcBase + k]
                    k <- k + 1
                wp <- (wp + 1) % q.RingPages
                p <- p + 1
            setWritePtr q wp
            Ok seq

    /// Dequeue and strictly validate the next RPC message from the SPSC ring.
    let dequeue (q: GspQueueRing) : Result<GspRpcMessage, GspRpcError> =
        let avail = usedPages q
        if avail <= 0 then
            Error ErrQueueEmpty
        else
            let rp = getReadPtr q
            if rp < 0 || rp >= q.RingPages then
                Error ErrBadElemCount
            else
                let firstOff = slotOffset q rp
                let expectedCsum = readU32 q.DmaMem (firstOff + 32)
                let seq = readU32 q.DmaMem (firstOff + 36)
                let elemCount = int (readU32 q.DmaMem (firstOff + 40))
                if elemCount <= 0 || elemCount > avail || elemCount >= q.RingPages then
                    Error ErrBadElemCount
                else
                    // Gather wrapped pages into contiguous frame
                    let frame = Array.zeroCreate<byte> (elemCount * Const.PageSize)
                    let mutable cur = rp
                    let mutable p = 0
                    while p < elemCount do
                        let srcBase = slotOffset q cur
                        let dstBase = p * Const.PageSize
                        let mutable k = 0
                        while k < Const.PageSize do
                            frame.[dstBase + k] <- q.DmaMem.[srcBase + k]
                            k <- k + 1
                        cur <- (cur + 1) % q.RingPages
                        p <- p + 1

                    // Validate RPC header fields BEFORE advancing readPtr
                    let ver = readU32 frame (Const.ElemHeaderSize + 0)
                    let rpcSig = readU32 frame (Const.ElemHeaderSize + 4)
                    let rpcLen = int (readU32 frame (Const.ElemHeaderSize + 8))
                    let fnCode = readU32 frame (Const.ElemHeaderSize + 12)
                    let rpcRes = readU32 frame (Const.ElemHeaderSize + 16)

                    if ver <> Const.RpcHeaderVer then
                        Error ErrBadVersion
                    elif rpcSig <> Const.RpcSignature then
                        Error ErrBadSignature
                    elif rpcLen < Const.RpcHeaderSize || (Const.ElemHeaderSize + rpcLen) > frame.Length then
                        Error ErrBadLength
                    else
                        let totalBytes = Const.ElemHeaderSize + rpcLen
                        let actualCsum = computeChecksum frame 36 (totalBytes - 36)
                        if actualCsum <> expectedCsum then
                            Error ErrBadChecksum
                        else
                            let payLen = rpcLen - Const.RpcHeaderSize
                            let payload = Array.zeroCreate<byte> payLen
                            let mutable i = 0
                            while i < payLen do
                                payload.[i] <- frame.[Const.TotalHdrSize + i]
                                i <- i + 1
                            // Commit readPtr only after full validation passes!
                            setReadPtr q cur
                            Ok { SeqNum = seq; Function = fnCode; RpcResult = rpcRes; Payload = payload }

// -----------------------------------------------------------------------------
// Structured RM RPC Payload Builders (RM_ALLOC, RM_CONTROL, RM_FREE, SET_REGISTRY)
// -----------------------------------------------------------------------------

module RpcBuilders =
    /// Build RM_ALLOC payload: (hClient, hParent, hObject, hClass, flags)
    let buildRmAlloc (hClient: uint32) (hParent: uint32) (hObject: uint32) (hClass: uint32) (flags: uint32) : byte[] =
        let buf = Array.zeroCreate<byte> 32
        writeU32 buf 0  hClient
        writeU32 buf 4  hParent
        writeU32 buf 8  hObject
        writeU32 buf 12 hClass
        writeU32 buf 16 flags
        buf

    /// Build RM_ALLOC payload for a GPFIFO channel, embedding channelId + NV_RAMIN Instance Block PA.
    let buildRmAllocChannel
        (hClient: uint32) (hParent: uint32) (hObject: uint32) (hClass: uint32)
        (channelId: uint32) (instBlockPhys: uint64) : byte[] =
        let buf = Array.zeroCreate<byte> 32
        writeU32 buf 0  hClient
        writeU32 buf 4  hParent
        writeU32 buf 8  hObject
        writeU32 buf 12 hClass
        writeU32 buf 16 channelId
        writeU32 buf 20 0u
        writeU64 buf 24 instBlockPhys
        buf

    /// Build RM_CONTROL payload: (hClient, hObject, cmd, flags, params)
    let buildRmControl (hClient: uint32) (hObject: uint32) (cmd: uint32) (flags: uint32) (paramsBuf: byte[]) : byte[] =
        let buf = Array.zeroCreate<byte> (24 + paramsBuf.Length)
        writeU32 buf 0  hClient
        writeU32 buf 4  hObject
        writeU32 buf 8  cmd
        writeU32 buf 12 flags
        writeU32 buf 16 (uint32 paramsBuf.Length)
        let mutable i = 0
        while i < paramsBuf.Length do
            buf.[24 + i] <- paramsBuf.[i]
            i <- i + 1
        buf

    /// Build RM_FREE payload: (hClient, hParent, hObject)
    let buildRmFree (hClient: uint32) (hParent: uint32) (hObject: uint32) : byte[] =
        let buf = Array.zeroCreate<byte> 16
        writeU32 buf 0 hClient
        writeU32 buf 4 hParent
        writeU32 buf 8 hObject
        buf

    /// Build SET_REGISTRY payload: single uint32 registry key hash + value.
    let buildSetRegistry (keyHash: uint32) (value: uint32) : byte[] =
        let buf = Array.zeroCreate<byte> 16
        writeU32 buf 0 1u          // numEntries
        writeU32 buf 4 16u         // size
        writeU32 buf 8 keyHash
        writeU32 buf 12 value
        buf

    /// Build GSP_SET_SYSTEM_INFO payload (PCI IDs + BAR0/BAR1 physical bases + VRAM size).
    let buildSetSystemInfo (gpuPhysAddr: uint64) (fbPhysAddr: uint64) (vramBytes: uint64) (deviceId: int) : byte[] =
        let buf = Array.zeroCreate<byte> 40
        writeU64 buf 0  gpuPhysAddr
        writeU64 buf 8  fbPhysAddr
        writeU64 buf 16 vramBytes
        writeU32 buf 24 (uint32 PciVendorNvidia)
        writeU32 buf 28 (uint32 deviceId)
        writeU32 buf 32 1u // isPrimary
        buf
