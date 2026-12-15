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
