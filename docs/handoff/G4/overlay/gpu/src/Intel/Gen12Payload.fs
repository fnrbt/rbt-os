module Gpu.Intel.Gen12Payload

// Initial GRF contents of a Gfx12.0 GPGPU (GPGPU_WALKER) compute thread, as
// Mesa's brw compiler expects them (brw_cs_thread_payload for verx10 < 125
// plus the CURBE push-constant layout of brw_cs_fill_push_const_info):
//
//   r0          thread header (R0 payload)
//     r0.1      thread group ID X
//     r0.2      [30:24] barrier ID (0: one group in flight per model call)
//     r0.3      [3:0]   per-thread scratch space (MEDIA_VFE_STATE encoding)
//     r0.5      [31:10] scratch space pointer for this thread
//                       (ScratchSpaceBasePointer + slot * per-thread size,
//                       relative to GeneralStateBase); [9:0] FFTID (= slot)
//     r0.6      thread group ID Y
//     r0.7      thread group ID Z
//   r1 ..       cross-thread constant data
//               (CrossThreadConstantDataReadLength GRFs from CURBE offset 0)
//   r1+X ..     this thread's per-thread constant data
//               (ConstantUrbEntryReadLength GRFs from CURBE offset
//                X*32 + threadInGroup*P*32)
//
// Gfx12.0 has no hardware-generated local IDs (that is Gfx12.5+); Mesa
// derives them from the subgroup id it pushes per thread, so r0 + CURBE is
// the whole payload. Fields Mesa does not read are left zero.

open System
open Gpu.Intel.Gen12Emu

let private put32 (g: byte[]) (off: int) (v: uint32) =
    BitConverter.TryWriteBytes(Span<byte>(g, off, 4), v) |> ignore

/// GRF image (4096 bytes) for thread `threadInGroup` of group
/// (gx, gy, gz). `curbe` is the MEDIA_CURBE_LOAD data.
let computeThreadGrf (st: EuState) (gx: uint32) (gy: uint32) (gz: uint32)
                     (threadInGroup: int) (curbe: byte[]) : byte[] =
    let g = Array.zeroCreate 4096
    put32 g (1 * 4) gx
    put32 g (6 * 4) gy
    put32 g (7 * 4) gz
    put32 g (3 * 4) (uint32 (st.PerThreadScratchSpace &&& 0xF))
    let slot = uint64 threadInGroup
    let scratch =
        if st.ScratchSpaceBasePointer = 0UL && st.PerThreadScratchSpace = 0 then 0UL
        else st.ScratchSpaceBasePointer + slot * uint64 st.PerThreadScratchBytes
    put32 g (5 * 4) ((uint32 scratch &&& 0xFFFFFC00u) ||| (uint32 slot &&& 0x3FFu))
    let cross = st.CrossThreadConstantDataReadLength
    let per = st.ConstantUrbEntryReadLength
    let copy (src: int) (dstReg: int) (regs: int) =
        for r in 0 .. regs - 1 do
            let s = src + r * 32
            let d = (dstReg + r) * 32
            if d + 32 <= g.Length then
                let n = max 0 (min 32 (curbe.Length - s))
                if n > 0 then Array.blit curbe s g d n
    copy 0 1 cross
    copy (cross * 32 + threadInGroup * per * 32) (1 + cross) per
    g

/// Dispatch mask of thread t (of n) for a group of `groupSize` invocations
/// at `simd` width: full except the right-most partial thread.
let channelMask (simd: int) (groupSize: int) (t: int) : uint32 =
    let rem = groupSize - t * simd
    let n = max 0 (min simd rem)
    if n >= 32 then 0xFFFFFFFFu else (1u <<< n) - 1u

// ---------------------------------------------------------------------------
// Gfx12.5 (COMPUTE_WALKER) thread payload, as the hardware builds it and as
// Mesa's brw_cs_thread_payload for verx10 >= 125 expects it:
//
//   r0          thread header
//     r0.1      thread group ID X
//     r0.2      [7:0] thread (subgroup) index within the group
//     r0.5      [31:10] CFE_STATE Scratch Space Buffer (scratch surface state
//                       offset >> 6, in field position); [9:0] FFTID
//     r0.6      thread group ID Y
//     r0.7      thread group ID Z
//   r1 ..       hardware-generated local IDs, one block per dimension enabled
//               by COMPUTE_WALKER Emit Local (X, XY or XYZ): one 16-bit ID per
//               channel; a block is 1 GRF (SIMD8/16) or 2 GRFs (SIMD32)
//   next        inline data (COMPUTE_WALKER Inline Data, 8 dwords) when Emit
//               Inline Parameter is set
//   next ..     indirect data (Indirect Data Length bytes from Indirect Data
//               Start Address): the cross-thread constants
//
// Local IDs follow Walk Order, a permutation of the dimensions with the
// first fastest (0 XYZ, 1 XZY, 2 YXZ, 3 ZXY, 4 YZX, 5 ZYX: the table Intel's
// compute runtime documents as matching the hardware, hw_walk_order.h), in
// the Linear tile layout. The TileY32bpe layout (Mesa pairs it with YXZ for
// image kernels) has no public description of its channel order, so it is
// only accepted where it cannot differ from Linear (a Y extent of 1).

/// Dimension order of each Walk Order value, fastest first.
let private walkOrders = [| [|0;1;2|]; [|0;2;1|]; [|1;0;2|]; [|2;0;1|]; [|1;2;0|]; [|2;1;0|] |]

/// COMPUTE_WALKER fields that shape the Gfx12.5 thread payload.
type XeHpDispatch = {
    Simd: int
    LocalSize: int[]
    /// Emit Local bitmask: 1 = X, 3 = XY, 7 = XYZ (0 = none).
    EmitLocal: int
    WalkOrder: int
    /// Tile Layout: false = Linear, true = TileY32bpe.
    TileY32bpe: bool
    /// Inline data (32 bytes) when Emit Inline Parameter is set, else null.
    InlineData: byte[]
    /// Indirect (cross-thread constant) data.
    Indirect: byte[]
    /// CFE_STATE Scratch Space Buffer field value (scratch surface state
    /// offset >> 6); 0 = no scratch.
    ScratchSpaceBuffer: uint32
}

/// GRF image for thread `t` of group (gx, gy, gz) under a Gfx12.5
/// COMPUTE_WALKER.
let computeThreadGrf125 (d: XeHpDispatch) (gx: uint32) (gy: uint32) (gz: uint32) (t: int) : byte[] =
    let g = Array.zeroCreate 4096
    put32 g (1 * 4) gx
    put32 g (2 * 4) (uint32 t &&& 0xFFu)
    put32 g (5 * 4) ((d.ScratchSpaceBuffer <<< 10) ||| (uint32 t &&& 0x3FFu))
    put32 g (6 * 4) gy
    put32 g (7 * 4) gz
    let lx = d.LocalSize.[0]
    let ly = d.LocalSize.[1]
    if d.EmitLocal <> 0 && d.EmitLocal <> 1 && d.EmitLocal <> 3 && d.EmitLocal <> 7 then
        failwithf "COMPUTE_WALKER Emit Local %d: hardware generates X, XY or XYZ only" d.EmitLocal
    if d.WalkOrder < 0 || d.WalkOrder > 5 then failwithf "walk order %d" d.WalkOrder
    if d.TileY32bpe && ly > 1 then
        failwithf "TileY32bpe local-ID layout with a %dx%d group is not modelled" lx ly
    let order = walkOrders.[d.WalkOrder]
    let ls = d.LocalSize
    let regsPerDim = if d.Simd = 32 then 2 else 1
    let mutable r = 1
    for dim in 0 .. 2 do
        if (d.EmitLocal >>> dim) &&& 1 <> 0 then
            for lane in 0 .. d.Simd - 1 do
                let i = t * d.Simd + lane
                let a = ls.[order.[0]]
                let b = ls.[order.[1]]
                let c = [| i % a; (i / a) % b; i / (a * b) |]
                let v = c.[Array.findIndex ((=) dim) order]
                BitConverter.TryWriteBytes(Span<byte>(g, r * 32 + 2 * lane, 2), uint16 v) |> ignore
            r <- r + regsPerDim
    if not (isNull d.InlineData) then
        Array.blit d.InlineData 0 g (r * 32) (min 32 d.InlineData.Length)
        r <- r + 1
    let n = min d.Indirect.Length (4096 - r * 32)
    if n > 0 then Array.blit d.Indirect 0 g (r * 32) n
    g
