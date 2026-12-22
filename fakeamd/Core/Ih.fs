/// IH (OSSSYS 4.1.0, vega10_ih): the interrupt handler ring.  Engines post
/// 32-byte IVs; the IH writes them to ring 0 in system memory (MC_SPACE =
/// physical), DMA-writes the write pointer to its writeback address and
/// signals MSI/MSI-X/INTx.  The driver returns the read pointer through the
/// IH doorbell (BIF_IH_DOORBELL_RANGE).  An APU has ring 0 only.
namespace FakeAmd

open System
open System.Buffers.Binary
open FakeAmd.RavenRegs

/// SOC15 IH client ids (include/soc15_ih_clientid.h).
module IhClient =
    let IH = 0x00
    let DCE = 0x04
    let SDMA0 = 0x08
    let VCN = 0x10
    let VMC = 0x12
    let GRBM_CP = 0x14
    let DF = 0x17
    let UTCL2 = 0x1B

[<Struct>]
type Iv =
    { Client: int; Src: int; RingId: int; Vmid: int; VmidSrc: int; Pasid: int
      Data0: uint32; Data1: uint32; Data2: uint32; Data3: uint32 }

module Iv =
    let make client src ring =
        { Client = client; Src = src; RingId = ring; Vmid = 0; VmidSrc = 0; Pasid = 0
          Data0 = 0u; Data1 = 0u; Data2 = 0u; Data3 = 0u }

type Ih4(ctx: Ctx, mem: PhysMem) =
    inherit IpBlock(ctx, OSSSYS)
    let r = ctx.Regs
    let mutable wptr = 0u            // byte offset in the ring
    let mutable overflow = false
    let mutable posted = 0L
    let mutable dropped = 0L
    let cntl () = r.[Osssys.IH_RB_CNTL]
    let enabled () = cntl () &&& 1u <> 0u && cntl () &&& (1u <<< 17) <> 0u
    let ringSize () =
        // Offset fields use mask 0x3FFFC (max 256 KiB); require power-of-two size in [64 B, 256 KiB].
        let bits = int ((cntl () >>> 1) &&& 0x1Fu)
        if bits < 4 || bits > 16 then 0u else 4u <<< bits
    let ringBase () = (uint64 r.[Osssys.IH_RB_BASE] <<< 8) ||| (uint64 (r.[Osssys.IH_RB_BASE_HI] &&& 0xFFu) <<< 40)
    let wbAddr () = uint64 (r.[Osssys.IH_RB_WPTR_ADDR_LO] &&& 0xFFFFFFFCu) ||| (uint64 (r.[Osssys.IH_RB_WPTR_ADDR_HI] &&& 0xFFFFu) <<< 32)
    let rptr () =
        let raw = r.[Osssys.IH_RB_RPTR]
        if (raw &&& 0x1Cu) <> 0u then
            ctx.Lint("ih_rptr_align", "ih0:read", $"IH: unaligned IH_RB_RPTR 0x{raw:x}")
        raw &&& 0x3FFE0u
    let wptrAligned () =
        if (wptr &&& 0x1Cu) <> 0u then
            ctx.Lint("ih_wptr_align", "ih0:read", $"IH: unaligned IH_RB_WPTR 0x{wptr:x}")
        wptr &&& 0x3FFE0u
    let ihUnread (rptrVal: uint32) =
        let size = ringSize ()
        size >= 64u && ((rptrVal &&& 0x3FFE0u) % size) <> ((wptr &&& 0x3FFE0u) % size)
    let wptrReg () = wptr ||| (if overflow then 1u else 0u)
    let raise () = ctx.Host.RaiseVector 0
    let tmp4 = Array.zeroCreate<byte> 4
    let writeback () =
        if cntl () &&& (1u <<< 8) <> 0u then
            let wb = wbAddr ()
            if wb <> 0UL then
                BinaryPrimitives.WriteUInt32LittleEndian(Span(tmp4), wptrReg ())
                if not (mem.Write(wb, tmp4, 0, 4)) then
                    ctx.Lint("ih_wb_fault", "ih0", $"IH: wptr writeback fault at 0x{wb:x}")
    let entry = Array.zeroCreate<byte> 32

    member _.Posted = posted
    member _.Dropped = dropped

    /// Post one IV (from any engine).  Dropped while the ring is disabled.
    member this.Post(iv: Iv) =
        if not (enabled ()) then dropped <- dropped + 1L
        else
            let size = ringSize ()
            let baseAddr = ringBase ()
            if size < 64u || baseAddr = 0UL then dropped <- dropped + 1L
            else
                let rptrMod = rptr () % size
                let cur = wptrAligned () % size
                let next = (cur + 32u) % size
                if next = rptrMod then
                    // ring full: set RB_OVERFLOW (if WPTR_OVERFLOW_ENABLE) and drops
                    if cntl () &&& (1u <<< 16) <> 0u then overflow <- true
                    dropped <- dropped + 1L
                    r.[Osssys.IH_RB_WPTR] <- wptrReg ()
                    writeback ()
                    raise ()
                else
                    let ts = uint64 (ctx.Clock.NowNs() / 40L)        // 25 MHz GPU timestamp
                    let s = Span(entry)
                    BinaryPrimitives.WriteUInt32LittleEndian(s.Slice(0), uint32 (iv.Client &&& 0xFF) ||| (uint32 (iv.Src &&& 0xFF) <<< 8) ||| (uint32 (iv.RingId &&& 0xFF) <<< 16) ||| (uint32 (iv.Vmid &&& 0xF) <<< 24) ||| (uint32 (iv.VmidSrc &&& 1) <<< 31))
                    BinaryPrimitives.WriteUInt32LittleEndian(s.Slice(4), uint32 ts)
                    BinaryPrimitives.WriteUInt32LittleEndian(s.Slice(8), uint32 (ts >>> 32) &&& 0xFFFFu)
                    BinaryPrimitives.WriteUInt32LittleEndian(s.Slice(12), uint32 (iv.Pasid &&& 0xFFFF))
                    BinaryPrimitives.WriteUInt32LittleEndian(s.Slice(16), iv.Data0)
                    BinaryPrimitives.WriteUInt32LittleEndian(s.Slice(20), iv.Data1)
                    BinaryPrimitives.WriteUInt32LittleEndian(s.Slice(24), iv.Data2)
                    BinaryPrimitives.WriteUInt32LittleEndian(s.Slice(28), iv.Data3)
                    if not (mem.Write(baseAddr + uint64 cur, entry, 0, 32)) then
                        ctx.Lint("ih_ring_fault", "ih0", $"IH: IV write fault at 0x{baseAddr + uint64 cur:x}")
                        dropped <- dropped + 1L
                    else
                        wptr <- next
                        r.[Osssys.IH_RB_WPTR] <- wptrReg ()
                        posted <- posted + 1L
                        writeback ()
                        raise ()

    /// The PASID the driver bound to (vmid, hub) through IH_VMID_n_LUT[_MM].
    member _.PasidOf(vmid: int, mmhub: bool) =
        int (r.[(if mmhub then Osssys.IH_VMID_0_LUT_MM else Osssys.IH_VMID_0_LUT) + (vmid &&& 0xF)] &&& 0xFFFFu)

    /// Doorbell write in the IH range: the new read pointer.
    member _.DoorbellRptr(v: uint32) =
        if (v &&& 0x1Cu) <> 0u then
            ctx.Lint("ih_rptr_align", "ih0:doorbell", $"IH: unaligned IH_RB_RPTR doorbell 0x{v:x}")
        r.[Osssys.IH_RB_RPTR] <- v
        // RPTR_REARM: fire again while entries remain (MSI edge would be lost otherwise)
        if enabled () && cntl () &&& (1u <<< 21) <> 0u && ihUnread v then raise ()

    override _.Reset() =
        wptr <- 0u; overflow <- false; posted <- 0L; dropped <- 0L
        for a in [ Osssys.IH_RB_BASE; Osssys.IH_RB_BASE_HI; Osssys.IH_RB_WPTR_ADDR_HI; Osssys.IH_RB_WPTR_ADDR_LO
                   Osssys.IH_DOORBELL_RPTR; Osssys.IH_CNTL; Osssys.IH_STATUS ] do
            r.Plain(a, 0u)
        for v in 0 .. 15 do
            r.Plain(Osssys.IH_VMID_0_LUT + v, 0u)
            r.Plain(Osssys.IH_VMID_0_LUT_MM + v, 0u)
        r.Plain(Osssys.IH_RB_CNTL, 0u)
        r.OnWrite(Osssys.IH_RB_CNTL, fun a v ->
            if v &&& 0x80000000u <> 0u then
                overflow <- false
                r.[Osssys.IH_RB_WPTR] <- wptrReg ()
            r.[a] <- v)
        r.Plain(Osssys.IH_RB_RPTR, 0u)
        r.OnWrite(Osssys.IH_RB_RPTR, fun a v ->
            if (v &&& 0x1Cu) <> 0u then
                ctx.Lint("ih_rptr_align", "ih0:write", $"IH: unaligned IH_RB_RPTR write 0x{v:x}")
            r.[a] <- v)
        r.Plain(Osssys.IH_RB_WPTR, 0u)
        r.OnRead(Osssys.IH_RB_WPTR, fun _ -> wptrReg ())
        // software resets the write pointer while the ring is disabled
        r.OnWrite(Osssys.IH_RB_WPTR, fun a v ->
            if (v &&& 0x1Cu) <> 0u then
                ctx.Lint("ih_wptr_align", "ih0:write", $"IH: unaligned IH_RB_WPTR write 0x{v:x}")
            wptr <- v &&& 0x3FFE0u; overflow <- false; r.[a] <- v)
