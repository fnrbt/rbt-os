/// Memory-target resolver: where a GTT entry points.  An iGPU (ADL) only
/// has system memory reached by DMA; a dGPU (DG2) also has local memory
/// (LMEM, behind BAR2), selected by the LM bit of the entry:
///   GGTT PTE   bit 1  GEN12_GGTT_PTE_LM
///   PPGTT PTE  bit 11 GEN12_PPGTT_PTE_LM
/// MTL uses LM for system stolen memory via LMEMBAR. ADL doesn't decode
/// LM: an LM GGTT PTE is not a valid mapping, PPGTT bit 11 is ignored.
///
/// Translations that are stored (g.Ggtt values, Ppgtt walk results) carry
/// the target in one uint64: a system physical address, or an LMEM offset
/// with LocalTag set.  `read`/`write` dispatch on it; an untagged address is
/// accessed exactly as before (g.Dma).
module FakeGpu.Mem

open FakeGpu.Regs

[<Struct>]
type Target =
    | Sys of phys: uint64
    | Local of lmemOff: uint64

/// Tag bit of an LMEM address in a stored translation (above any physical
/// or LMEM address; PPGTT walk results use bit 0 as the read-only flag).
[<Literal>]
let LocalTag = 0x8000_0000_0000_0000UL

let PPGTT_PTE_LM = 1UL <<< 11

let inline isLocal (a: uint64) = a &&& LocalTag <> 0UL

/// Decode a stored (tagged) address.
let target (a: uint64) = if isLocal a then Local(a &&& ~~~LocalTag) else Sys a

/// Encode a target as a stored address.
let encode (t: Target) =
    match t with
    | Sys p -> p
    | Local o -> o ||| LocalTag

/// MTL LM addresses are offsets from GSMBASE. The fixed 8 MiB GSM
/// precedes DSMBASE; only the stolen region is exposed as local memory.
let dsmOffset = uint64 I915_GGTT_SIZE
let dsmSize (opts: ModelOptions) = uint64 (max 0 opts.StolenMb) <<< 20
let private inDsm (g: Gpu) off len =
    let size = dsmSize g.Opts
    off >= dsmOffset && off - dsmOffset <= size && uint64 len <= size - (off - dsmOffset)

/// GGTT PTE -> stored address of the page, ValueNone if not a mapping.
let ggttPte (g: Gpu) (pte: uint64) : uint64 voption =
    if pte &&& I915_GGTT_PTE_VALID = 0UL then ValueNone
    elif pte &&& I915_GGTT_PTE_LM = 0UL then ValueSome(pte &&& I915_GGTT_PTE_ADDR_MASK)
    elif g.Desc.IsDgfx || (g.Desc.HasMediaGt && inDsm g (pte &&& I915_GGTT_PTE_ADDR_MASK) 4096) then
        ValueSome((pte &&& I915_GGTT_PTE_ADDR_MASK) ||| LocalTag)
    else ValueNone

/// GGTT PTE -> target (Mem.resolve as agreed with track G6).
let resolve (g: Gpu) (pte: uint64) : Target voption =
    match ggttPte g pte with
    | ValueSome a -> ValueSome(target a)
    | ValueNone -> ValueNone

/// Address field of a PPGTT entry (any level) as a stored address.  `mask`
/// is the caller's address mask; LM (bit 11) is decoded on DG2 and MTL.
let ppgttAddr (g: Gpu) (entry: uint64) (mask: uint64) =
    if (g.Desc.IsDgfx || g.Desc.HasMediaGt) && entry &&& PPGTT_PTE_LM <> 0UL then (entry &&& mask) ||| LocalTag
    else entry &&& mask

/// Read `len` bytes at a stored address into dst[off..]; false if
/// unreachable (no DMA / no LMEM backing / out of range).
let read (g: Gpu) (a: uint64) (dst: byte[]) (off: int) (len: int) : bool =
    if isLocal a && g.Desc.HasMediaGt then
        let local = a &&& ~~~LocalTag
        match g.Dma with
        | Some d when inDsm g local len -> d.Read(g.Opts.StolenBase + (local - dsmOffset), dst, off, len)
        | _ -> false
    elif isLocal a then
        match g.LocalMem with
        | Some m -> m.Read(a &&& ~~~LocalTag, dst, off, len)
        | None -> false
    else
        match g.Dma with
        | Some d -> d.Read(a, dst, off, len)
        | None -> false

/// Write bytes at a stored address; false if unreachable.
let write (g: Gpu) (a: uint64) (src: byte[]) (off: int) (len: int) : bool =
    if isLocal a && g.Desc.HasMediaGt then
        let local = a &&& ~~~LocalTag
        match g.Dma with
        | Some d when inDsm g local len -> d.Write(g.Opts.StolenBase + (local - dsmOffset), src, off, len)
        | _ -> false
    elif isLocal a then
        match g.LocalMem with
        | Some m -> m.Write(a &&& ~~~LocalTag, src, off, len)
        | None -> false
    else
        match g.Dma with
        | Some d -> d.Write(a, src, off, len)
        | None -> false

/// Mem.readTarget: `count` bytes at a target.
let readTarget (g: Gpu) (t: Target) (count: int) : byte[] option =
    let b = Array.zeroCreate<byte> count
    if read g (encode t) b 0 count then Some b else None

/// g.DmaRead for a stored address (system memory goes through g.DmaRead
/// itself, with its unmapped-read logging).
let readBytes (g: Gpu) (a: uint64) (count: int) : byte[] option =
    if isLocal a then readTarget g (target a) count else g.DmaRead(a, count)

/// g.DmaWrite for a stored address.
let writeBytes (g: Gpu) (a: uint64) (data: byte[]) : bool =
    if isLocal a then write g a data 0 data.Length else g.DmaWrite(a, data)
