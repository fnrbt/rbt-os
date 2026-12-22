/// NBIO 7.0 (Raven): the host-interface block.  Identity straps, the UMA
/// frame-buffer size, and the indirect register windows:
///   MM_INDEX/MM_DATA/MM_INDEX_HI  -> the MMIO register file (byte addresses)
///   PCIE_INDEX2/PCIE_DATA2        -> the SMN space (amdgpu_device_indirect_*)
/// Sources: amdgpu/nbio_v7_0.c, amdgpu_device.c, include/asic_reg/nbio/nbio_7_0_*.h.
namespace FakeAmd

open System.Collections.Generic
open FakeAmd.RavenRegs

type Nbio7(ctx: Ctx, smnRead: uint32 -> uint32, smnWrite: uint32 -> uint32 -> unit) =
    inherit IpBlock(ctx, NBIO)
    let r = ctx.Regs
    let mutable mmIndex = 0u
    let mutable mmIndexHi = 0u
    let mutable pcieIndex = 0u
    let mutable pcieIndex2 = 0u
    let mutable syshubIndex = 0u
    let syshub = Dictionary<uint32, uint32>()

    override _.Reset() =
        mmIndex <- 0u; mmIndexHi <- 0u; pcieIndex <- 0u; pcieIndex2 <- 0u; syshubIndex <- 0u; syshub.Clear()
        // Device id + internal ASIC revision (Raven2 iff >= 8).
        r.Plain(Nbio.RCC_DEV0_EPF0_STRAP0, (uint32 (ctx.Chip.AsicRevId &&& 0xF) <<< 24) ||| uint32 ctx.Chip.DeviceId)
        // UMA frame buffer size in MiB (read-only, programmed by the SBIOS).
        r.Plain(Nbio.RCC_CONFIG_MEMSIZE, uint32 (ctx.VramSize >>> 20))
        r.OnWrite(Nbio.RCC_CONFIG_MEMSIZE, fun _ _ -> ())
        // MM_INDEX / MM_DATA: byte address into the register space (bit 31 = aperture select).
        r.OnRead(Nbio.MM_INDEX, fun _ -> mmIndex)
        r.OnWrite(Nbio.MM_INDEX, fun _ v -> mmIndex <- v)
        r.OnRead(Nbio.MM_INDEX_HI, fun _ -> mmIndexHi)
        r.OnWrite(Nbio.MM_INDEX_HI, fun _ v -> mmIndexHi <- v)
        let mmAddr () =
            let dw = ((uint64 mmIndexHi <<< 31) ||| uint64 (mmIndex &&& 0x7FFFFFFFu)) >>> 2
            if dw < uint64 r.Size then int dw else -1
        r.OnRead(Nbio.MM_DATA, fun _ -> let a = mmAddr () in if a = Nbio.MM_DATA then 0u else r.Read a)
        r.OnWrite(Nbio.MM_DATA, fun _ v -> let a = mmAddr () in if a <> Nbio.MM_DATA then r.Write(a, v))
        // PCIE_INDEX/DATA and PCIE_INDEX2/DATA2: SMN.
        r.OnRead(Nbio.PCIE_INDEX, fun _ -> pcieIndex)
        r.OnWrite(Nbio.PCIE_INDEX, fun _ v -> pcieIndex <- v)
        r.OnRead(Nbio.PCIE_DATA, fun _ -> smnRead pcieIndex)
        r.OnWrite(Nbio.PCIE_DATA, fun _ v -> smnWrite pcieIndex v)
        r.OnRead(Nbio.PCIE_INDEX2, fun _ -> pcieIndex2)
        r.OnWrite(Nbio.PCIE_INDEX2, fun _ v -> pcieIndex2 <- v)
        r.OnRead(Nbio.PCIE_DATA2, fun _ -> smnRead pcieIndex2)
        r.OnWrite(Nbio.PCIE_DATA2, fun _ v -> smnWrite pcieIndex2 v)
        // BIOS scratch registers (firmwareinfo.bios_scratch_reg_startaddr = 0x4C).
        // The SBIOS/GOP has run the VBIOS init: S7 ASIC_INIT_COMPLETE (bit 9), pre-OS
        // mode GOP (bits 1:0 = 2).
        for i in 0 .. 15 do r.Plain(Nbio.BIOS_SCRATCH_0 + i, 0u)
        r.[Nbio.BIOS_SCRATCH_7] <- 0x00000202u
        // Doorbell aperture enable and the per-engine doorbell ranges (decoded by the device).
        r.Plain(Nbio.RCC_DOORBELL_APER_EN, 0u)
        r.Plain(Nbio.BIF_SDMA0_DOORBELL_RANGE, 0u)
        r.Plain(Nbio.BIF_SDMA1_DOORBELL_RANGE, 0u)
        r.Plain(Nbio.BIF_IH_DOORBELL_RANGE, 0u)
        r.Plain(Nbio.BIF_MMSCH0_DOORBELL_RANGE, 0u)
        r.Plain(Nbio.RCC_IOV_FUNC_IDENTIFIER, 0u)            // bare metal, not a VF
        r.Plain(Nbio.INTERRUPT_CNTL, 0u)
        r.Plain(Nbio.INTERRUPT_CNTL2, 0u)
        // HDP flush handshake used by ring packets: REQ bit n -> DONE bit n (the
        // carve-out is coherent guest RAM, so the flush itself is immediate).
        r.Plain(Nbio.GPU_HDP_FLUSH_REQ, 0u)
        r.Plain(Nbio.GPU_HDP_FLUSH_DONE, 0u)
        r.OnWrite(Nbio.GPU_HDP_FLUSH_REQ, fun a v ->
            r.[a] <- v
            r.[Nbio.GPU_HDP_FLUSH_DONE] <- v)
        // HDP flush remap page (BAR5 0x7F000/0x7F004 after REMAP_HDP_*_FLUSH_CNTL).
        r.Plain(Nbio.REMAP_HDP_MEM_FLUSH_CNTL, 0u)
        r.Plain(Nbio.REMAP_HDP_REG_FLUSH_CNTL, 0u)
        r.Plain(0x1FC00, 0u)
        r.Plain(0x1FC01, 0u)
        // SYSHUB indirect space (clock gating controls)
        r.OnRead(Nbio.SYSHUB_INDEX, fun _ -> syshubIndex)
        r.OnWrite(Nbio.SYSHUB_INDEX, fun _ v -> syshubIndex <- v)
        r.OnRead(Nbio.SYSHUB_DATA, fun _ -> match syshub.TryGetValue syshubIndex with | true, v -> v | _ -> 0u)
        r.OnWrite(Nbio.SYSHUB_DATA, fun _ v -> syshub.[syshubIndex] <- v)

    /// Doorbell range register -> (first dword index, count) or None.
    member _.DoorbellRange(reg: int) =
        let v = r.[reg]
        let size = int ((v >>> 16) &&& 0x1Fu)
        if size = 0 then None else Some(int ((v >>> 2) &&& 0x3FFu), size)
    member _.DoorbellApertureEnabled = r.[Nbio.RCC_DOORBELL_APER_EN] &&& 1u <> 0u
