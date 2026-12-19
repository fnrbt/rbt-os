/// DG2 (Arc A-series, Xe-HPG) discrete-GPU registers: everything i915 (and
/// xe) program or read on DG2 that the integrated ADL model has no notion
/// of.  Registered as a Gpu.MmioHandler (B2 hook: consulted only when
/// g.Desc.IsDgfx), so the ADL paths never see this file.
///
///  * Local-memory bring-up: GU_CNTL.LMEM_INIT (set by the boot firmware
///    after memory training), XEHP_TILE0_ADDR_RANGE, XEHP_FLAT_CCS_BASE_ADDR,
///    DSMBASE / GSMBASE / GEN6_STOLEN_RESERVED (layout below).
///  * PCODE: the dGPU init-status handshake (DG1_PCODE_STATUS) and the
///    mailbox commands DG2 rejects.
///  * GT fuses for the SKU (`sku` below), the pre-locked GuC WOPCM and the
///    HuC-by-GSC fuse, the VEBOX1 forcewake domain.
///  * Driver-initiated FLR (GU_CNTL.DRIVERFLR): wipes LMEM.
///
/// LMEM layout, bottom to top, as on real DG2 ([CI] bat-dg2-8 16 GiB and
/// bat-dg2-14 6 GiB, both i915 drm.debug):
///   [0, ccs)            usable LMEM (region local0)
///   [ccs, gsm)          flat-CCS metadata, total/256
///   [gsm, dsm)          GSM: the 8 MiB GGTT
///   [dsm, total)        DSM 24 MiB (stolen-local 20 MiB usable), its top
///                       4 MiB reserved (GEN6_STOLEN_RESERVED = top-4M | 0x147)
/// Real values: 6 GiB -> local0 ends 0x17c7fffff, stolen-local
/// 0x17e800000-0x17fbfffff, STOLEN_RESERVED 0x17fc00147.
module FakeGpu.Dg2

open System
open FakeGpu.Regs

let GU_CNTL = 0x101010
let LMEM_INIT = 1u <<< 7
let DRIVERFLR = 1u <<< 31
let GU_DEBUG = 0x101018
let DRIVERFLR_STATUS = 1u <<< 31
let GEN6_DSMBASE = 0x1080C0
let GEN6_GSMBASE = 0x108100
let GEN6_STOLEN_RESERVED = 0x1082C0
let XEHP_TILE0_ADDR_RANGE = 0x4900
let XEHP_FLAT_CCS_BASE_ADDR = 0x4910
let PCODE_MAILBOX = 0x138124
let PCODE_DATA = 0x138128
let PCODE_DATA1 = 0x13812C
let GUC_WOPCM_SIZE = 0xC050
let DMA_GUC_WOPCM_OFFSET = 0xC340
let GUC_SHIM_CONTROL2 = 0xC068
let GSC_LOADS_HUC = 1u <<< 30
/// FORCEWAKE_MEDIA_VEBOX_GEN11(1) and its ack (the ADL table has VEBOX0).
let FORCEWAKE_VEBOX1 = 0xA564
let FORCEWAKE_ACK_VEBOX1 = 0x0D74

let private MiB = 1024UL * 1024UL
let private GiB = 1024UL * MiB

/// Per-SKU facts (--dg2-sku).  Sources:
///  * [CI] real Intel CI DG2 boots with drm.debug (intel-gfx-ci.01.org
///    tree/drm-tip/CI_DRM_19642: bat-dg2-8 = 56a0 G10, bat-dg2-14 = 56a3
///    G12): LMEM size, stolen-local placement, GEN6_STOLEN_RESERVED, fuses
///    (vdbox/vebox enable, CCS fusing, subslice/EU totals), revision
///    (GuC param[5] = devid << 16 | revid), WOPCM.
///  * [LSPCI] lspci of a real A380 8086:56a5 rev 05: LTR ext cap at 0x400,
///    Physical Resizable BAR at 0x420 (BAR 2 256M..8G), BAR0 16M.
///  * [DERIVED] G11 (A380) fuse masks: no G11 i915 log available; 8 Xe
///    cores = 8 DSS of 16 EUs (Intel's A380 spec), placed like G12's
///    cslice layout.
type Sku =
    { Revision: byte
      LmemSize: uint64
      /// GEN12_GT_GEOMETRY_DSS_ENABLE / COMPUTE_DSS_ENABLE
      GeometryDss: uint32
      ComputeDss: uint32
      /// XEHP_EU_ENABLE
      EuEnable: uint32
      /// GEN11_GT_VEBOX_VDBOX_DISABLE (enable semantics on 12.55+)
      VeboxVdboxDisable: uint32 }

let sku (o: ModelOptions) =
    let gb, dss, rev =
        match o.Dg2Sku with
        // [CI] bat-dg2-8: 16 GiB, 32 DSS, rev 0x08.
        | "g10" -> 16UL, 0xFFFFFFFFu, 0x08uy
        // [CI] bat-dg2-14: 6 GiB, 16 DSS in cslices 1-2 (ccs0/ccs3 fused
        // off, default steering group 2), rev 0x01.
        | "g12" -> 6UL, 0x00FFFF00u, 0x01uy
        // [LSPCI] rev 05; [DERIVED] 8 DSS in cslice 1.
        | _ -> 6UL, 0x0000FF00u, 0x05uy
    { Revision = rev
      LmemSize = (if o.LmemGb > 0 then uint64 o.LmemGb else gb) * GiB
      GeometryDss = dss; ComputeDss = dss
      // [CI] "EU per subslice: 16": all 8 EU-pair fuse bits.
      EuEnable = 0xFFu
      // [CI] "vdbox enable: 0005" (vcs0, vcs2), "vebox enable: 0003".
      VeboxVdboxDisable = (0x3u <<< 16) ||| 0x5u }

// ----------------------------------------------------------------- LMEM

/// Device-local memory (discrete GPU LMEM).  The host owns the backing when
/// it can (fakegpu_lmem_attach: a raw pointer to sparse RAM shared with the
/// LMEM BAR); otherwise the model keeps a sparse store of its own and serves
/// the LMEM BAR itself.
type ILmem =
    abstract Size : uint64
    abstract Read : off: uint64 * dst: byte[] * dstOff: int * len: int -> unit
    abstract Write : off: uint64 * src: byte[] * srcOff: int * len: int -> unit
    /// Zero [off, off+len) without committing host memory where possible.
    abstract Discard : off: uint64 * len: uint64 -> unit

type SparseLmem(size: uint64) =
    let m = SparseMem(int64 size)
    interface ILmem with
        member _.Size = size
        member _.Read(off, dst, dstOff, len) = m.Read(int64 off, dst, dstOff, len)
        member _.Write(off, src, srcOff, len) = m.Write(int64 off, src, srcOff, len)
        member _.Discard(off, len) =
            if off = 0UL && len >= size then m.Clear()
            else
                let z = Array.zeroCreate<byte> 4096
                let mutable o = off
                while o < off + len do
                    let n = int (min 4096UL (off + len - o))
                    m.Write(int64 o, z, 0, n)
                    o <- o + uint64 n

/// Host-owned backing (QEMU RAM region, ABI draft 9).  `discard` drops host
/// pages (64 KiB aligned) so a wipe reads 0 without committing RAM.
type PtrLmem(ptr: nativeint, size: uint64, discard: (uint64 -> uint64 -> bool)) =
    interface ILmem with
        member _.Size = size
        member _.Read(off, dst, dstOff, len) =
            if off + uint64 len <= size then
                System.Runtime.InteropServices.Marshal.Copy(ptr + nativeint off, dst, dstOff, len)
            else Array.Clear(dst, dstOff, len)
        member _.Write(off, src, srcOff, len) =
            if off + uint64 len <= size then
                System.Runtime.InteropServices.Marshal.Copy(src, srcOff, ptr + nativeint off, len)
        member _.Discard(off, len) =
            let len = min len (size - min size off)
            // Unaligned edges (and a host without lmem_discard) are zeroed.
            let a0 = (off + 0xFFFFUL) &&& ~~~0xFFFFUL
            let a1 = (off + len) &&& ~~~0xFFFFUL
            let zero (o: uint64) (n: uint64) =
                if n > 0UL then
                    let z = Array.zeroCreate<byte> 65536
                    let mutable p = o
                    while p < o + n do
                        let k = int (min 65536UL (o + n - p))
                        System.Runtime.InteropServices.Marshal.Copy(z, 0, ptr + nativeint p, k)
                        p <- p + uint64 k
            if a1 > a0 && discard a0 (a1 - a0) then
                zero off (a0 - off)
                zero a1 (off + len - a1)
            else zero off len

/// The model's view of device memory on a dGPU: addresses tagged with
/// Mem.LocalTag (GGTT/PPGTT LM entries, MemTarget.fs) go to LMEM, everything
/// else to the host's DMA interface.  Installed as Gpu.Dma, so every g.Dma
/// user (not only Mem.read/write) handles LMEM targets.
type LmRouter(inner: IDmaMemory, g: Gpu) =
    member _.Inner = inner
    interface IDmaMemory with
        member _.Read(a, buf, off, len) =
            if Mem.isLocal a then Mem.read g a buf off len else inner.Read(a, buf, off, len)
        member _.Write(a, buf, off, len) =
            if Mem.isLocal a then Mem.write g a buf off len else inner.Write(a, buf, off, len)

// The backing: model-owned sparse store until the host attaches its RAM
// (fakegpu_lmem_attach, PtrLmem).  g.LocalMem (B2, MemTarget.fs) is the
// IDmaMemory view of it.

type private LmemDma(m: ILmem) =
    interface IDmaMemory with
        member _.Read(a, buf, off, len) =
            if a + uint64 len <= m.Size then m.Read(a, buf, off, len); true else false
        member _.Write(a, buf, off, len) =
            if a + uint64 len <= m.Size then m.Write(a, buf, off, len); true else false

type private LmemBox() =
    member val M : ILmem option = None with get, set
let private lmems = Runtime.CompilerServices.ConditionalWeakTable<Gpu, LmemBox>()

/// Install `m` as the device's local memory.
let setLmem (g: Gpu) (m: ILmem) =
    lmems.GetOrCreateValue(g).M <- Some m
    g.LocalMem <- Some(LmemDma m :> IDmaMemory)

/// The device's local memory (a sparse store is created on first use).
let lmem (g: Gpu) : ILmem =
    match lmems.GetOrCreateValue(g).M with
    | Some m -> m
    | None ->
        let m = SparseLmem((sku g.Opts).LmemSize) :> ILmem
        setLmem g m
        m

let PRIMARY_SPI_TRIGGER = 0x102040
let PRIMARY_SPI_ADDRESS = 0x102080
let PRIMARY_SPI_REGIONID = 0x102084
let SPI_STATIC_REGIONS = 0x102090
let OROM_OFFSET = 0x1020C0
/// [DERIVED] option-ROM region at 64 KiB in flash, region id 2.
let private OromBase = 0x10000u
let private OromRegion = 2u
let private VbtOff = 0x400

/// (flat-CCS base, GSMBASE, DSMBASE, total) of the LMEM layout.
let layout (g: Gpu) =
    let total = (sku g.Opts).LmemSize
    let dsm = total - 24UL * MiB
    let gsm = dsm - 8UL * MiB
    let ccs = gsm - total / 256UL
    struct (ccs, gsm, dsm, total)

/// Registers the boot firmware (IFWI / option ROM) leaves programmed, and
/// fuse readouts.  Called after the generic defaults on every reset.
let initRegs (g: Gpu) =
    let b = g.Bar0
    let d = sku g.Opts
    let struct (ccs, gsm, dsm, total) = layout g
    b.PutU32(GU_CNTL, LMEM_INIT)
    // GU_CNTL_PROTECTED.DEPRESENT: the display engine is present (fused in).
    b.PutU32(GU_CNTL_PROTECTED, 1u <<< 9)
    b.PutU64(GEN6_DSMBASE, dsm ||| 1UL)
    b.PutU64(GEN6_GSMBASE, gsm ||| 1UL)
    // [CI] 0x...ffc00147: base top-4M, enable + size/attribute bits.
    b.PutU64(GEN6_STOLEN_RESERVED, (total - 4UL * MiB) ||| 0x147UL)
    // TILE0_ADDR_RANGE: size in GiB at 15:8 (tile offset 7:1 = 0).
    b.PutU32(XEHP_TILE0_ADDR_RANGE, uint32 (total / (1024UL * MiB)) <<< 8)
    b.PutU32(XEHP_FLAT_CCS_BASE_ADDR, uint32 (ccs / 0x10000UL) <<< 8)
    b.PutU32(SPI_STATIC_REGIONS, OromRegion)
    b.PutU32(OROM_OFFSET, OromBase)
    // SKL_FUSE_STATUS: xe_hpd has the xelpd power wells (PG0..PG5 + PW_A..D).
    b.PutU32(0x42000, I915_ADLP_FUSE_STATUS)
    // GT fuses (`sku` for sources).
    b.PutU32(0x913C, d.GeometryDss)        // GEN12_GT_GEOMETRY_DSS_ENABLE
    b.PutU32(0x9144, d.ComputeDss)         // GEN12_GT_COMPUTE_DSS_ENABLE
    b.PutU32(0x9148, 0u)                   // XEHPC_GT_COMPUTE_DSS_ENABLE_EXT
    b.PutU32(0x9134, d.EuEnable)           // XEHP_EU_ENABLE
    b.PutU32(0x9140, d.VeboxVdboxDisable)  // GEN11_GT_VEBOX_VDBOX_DISABLE (enable semantics on 12.55+)
    // GEN10_MIRROR_FUSE3: MEML3_EN (mslices) [DERIVED: one per 8 DSS].
    let dss = Numerics.BitOperations.PopCount d.GeometryDss
    b.PutU32(0x9118, (1u <<< max 1 ((dss + 7) / 8)) - 1u)
    // HSW_PAVP_FUSE1.XEHP_SFC_ENABLE (27:24): an SFC per VDBOX pair.
    b.PutU32(0x911C, 0x3u <<< 24)
    // [CI] "GuC WOPCM is already locked [1440K, 544K)": the firmware locks
    // the GuC WOPCM partition before the OS runs (GuC deprivilege).
    // [DERIVED] the locked offset carries HUC_LOADING_AGENT_GUC (bit 1):
    // i915 uc_init_wopcm write-and-verifies it whenever HuC is in use, and
    // passes on real DG2.
    b.PutU32(DMA_GUC_WOPCM_OFFSET, (1440u * 1024u) ||| 2u ||| 1u)
    b.PutU32(GUC_WOPCM_SIZE, (544u * 1024u) ||| 1u)
    // [CI] "HuC: loaded by GSC = yes": GUC_SHIM_CONTROL2.GSC_LOADS_HUC fuse.
    b.PutU32(GUC_SHIM_CONTROL2, GSC_LOADS_HUC)
    // SNPS_PHY_REF_CONTROL (0x168188 + 0x1000*phy): REF_RANGE 3 (100 MHz
    // reference).  i915 never writes it but compares its readout with the
    // MPLLB tables (all ref_control = REF_RANGE 3, intel_snps_phy.c), so
    // this is the PHY's power-on value.  [DERIVED]
    for phy in [ 0; 1; 2; 3; 5 ] do b.PutU32(0x168188 + 0x1000 * phy, 3u <<< 27)

// ------------------------------------------------------------ PCI config

/// Capability layout.  [LSPCI] (real 56a5): LTR at 0x400, Physical
/// Resizable BAR at 0x420.  [DERIVED] the rest follows Intel's Gen12 GPU
/// layout (vendor-specific 0x40, PCI Express 0x70, MSI 0xAC, PM 0xD0); the
/// host builds MSI at MsiOff and links it ahead of the model's chain.
let MsiOff = 0xAC
let CapHead = 0x40
let RebarOff = 0x420

/// Model-owned capability bytes (0x40..0xFF and the extended space).  The
/// REBAR header is present only when the host implements the resize
/// (`rebar`); it then overlays CAP/CTRL at RebarOff+4/+8.
let initConfig (c: byte[]) (rebar: bool) =
    let put16 (o: int) (v: int) = c.[o] <- byte v; c.[o + 1] <- byte (v >>> 8)
    let put32 (o: int) (v: uint32) = for i in 0..3 do c.[o + i] <- byte (v >>> (8 * i))
    Array.fill c 0x40 (c.Length - 0x40) 0uy
    // 0x40 vendor-specific (len 0x0C) -> 0x70
    c.[0x40] <- 0x09uy; c.[0x41] <- 0x70uy; c.[0x42] <- 0x0Cuy
    // 0x70 PCI Express v2, endpoint -> 0xD0
    c.[0x70] <- 0x10uy; c.[0x71] <- 0xD0uy
    put16 0x72 0x0002                      // version 2, type 0 (endpoint)
    put32 0x74 ((1u <<< 28) ||| (1u <<< 15) ||| 1u) // DevCap: FLR, role-based err, MPS 256
    put16 0x78 0x2810                      // DevCtl: MRRS 512, ext tag, relaxed ord
    // LnkCap / LnkSta: the GPU's link to the card's own switch trains at
    // 2.5 GT/s x1 ([LSPCI] "LnkSta: Speed 2.5GT/s, Width x1").
    put32 0x7C ((1u <<< 4) ||| 1u)         // LnkCap: speed 1, width x1
    put16 0x82 ((1 <<< 4) ||| 1)           // LnkSta
    put32 0x94 (1u <<< 11)                 // DevCap2: LTR supported
    put32 0x9C (1u <<< 1)                  // LnkCap2: 2.5 GT/s
    // 0xD0 Power Management v3 -> end
    c.[0xD0] <- 0x01uy; c.[0xD1] <- 0x00uy
    put16 0xD2 0x0003
    put16 0xD4 0x0008                      // PMCSR: D0, No_Soft_Reset
    // Extended: 0x100 ARI -> 0x400 LTR -> 0x420 REBAR (if any)
    let ext (o: int) (id: int) (ver: int) (next: int) = put32 o (uint32 id ||| (uint32 ver <<< 16) ||| (uint32 next <<< 20))
    // GMCH_CTRL (0x50), still present on the dGPU: GGMS = 3 (8 MiB GSM,
    // [CI] GSM 8M); GMS = 0 (stolen is DSM in LMEM, not host RAM) [DERIVED].
    put16 0x50 0x00C0
    ext 0x100 0x000E 1 0x400
    ext 0x400 0x0018 1 (if rebar then RebarOff else 0)
    if rebar then ext RebarOff 0x0015 1 0

/// Wipe local memory (driver FLR, PCI FLR): the host drops the pages.
let wipeLmem (g: Gpu) =
    let m = lmem g
    m.Discard(0UL, m.Size)

/// Pending pcode reply: the mailbox stays busy for a moment like the real
/// PCU (i915 polls READY).
let private pcode (g: Gpu) (v: uint32) =
    let cmd = v &&& 0xFFu
    let p1 = (v >>> 8) &&& 0xFFu
    let ok (data: uint32 option) =
        data |> Option.iter (fun x -> g.Put(PCODE_DATA, x))
        g.Put(PCODE_MAILBOX, v &&& ~~~(0x80000000u ||| 0xFFu))
    let err (code: uint32) = g.Put(PCODE_MAILBOX, (v &&& ~~~(0x80000000u ||| 0xFFu)) ||| code)
    match cmd with
    | 0x7Eu when p1 = 0u -> ok (Some 1u)        // DG1_PCODE_STATUS: init complete
    | 0x7Cu -> err 0x1u                          // PCODE_POWER_SETUP: [CI] rejected (-ENXIO)
    | 0x07u -> ok (Some 1u)                      // SKL_PCODE_CDCLK_CONTROL: ready for change
    | 0x06u -> PowerMgmt.readWmLatency g v
    | 0x23u -> ok (Some g.Desc.SagvBlockUs)       // i915 discards it when SAGV isn't supported
    | 0x0Du | 0x0Eu | 0x21u -> err 0x1u          // QGV / SAGV: DG2 has no SAGV/QGV points
    | _ -> ok None

let private forcewake (g: Gpu) (v: uint32) =
    let mask = (v >>> 16) &&& 0xFFFFu
    let bits = v &&& 0xFFFFu
    let old = g.U32 FORCEWAKE_ACK_VEBOX1
    g.Put(FORCEWAKE_VEBOX1, v)
    g.Put(FORCEWAKE_ACK_VEBOX1, (old &&& ~~~mask) ||| (bits &&& mask))

/// RING_RESET_CTL of the engines DG2 adds to the ADL set (VECS1, CCS0-3):
/// masked; REQUEST_RESET (bit 0) is acked with READY_TO_RESET (bit 1), as
/// the ADL engines' (Display.fs).
let private extraResetCtl = set [ 0x1D80D0; 0x1A0D0; 0x1C0D0; 0x1E0D0; 0x260D0 ]
let private resetCtl (g: Gpu) (reg: int) (v: uint32) =
    let mask = (v >>> 16) &&& 0xFFFFu
    let bits = v &&& 0xFFFFu
    let old = match g.ResetCtl.TryGetValue reg with | true, x -> x | _ -> 0u
    let mutable nv = (old &&& ~~~mask) ||| (bits &&& mask)
    if mask &&& 1u <> 0u then
        if bits &&& 1u <> 0u then nv <- (nv &&& ~~~1u) ||| 2u
        else nv <- nv &&& ~~~(1u ||| 2u)
    g.ResetCtl.[reg] <- nv
    g.Put(reg, nv)

// ------------------------------------------------------------ SPI flash VBT

/// The board's SPI flash holds the option ROM, and the VBT inside it (dGPUs
/// have no OpRegion).  i915 reads it 32 bits at a time: PRIMARY_SPI_ADDRESS
/// = OROM_OFFSET + offset, then PRIMARY_SPI_TRIGGER returns the dword.

/// Board wiring follows the four children of the DG2 CI card (BDB 251).
/// Its default B connector is HDMI; a session with a DP connector on B
/// instead routes AUX B as well as DDC 2. A cable event does not change VBT.
let private buildVbt (ddiBHasDp: bool) : byte[] =
    let b = ResizeArray<byte>()
    let u8 (v: int) = b.Add(byte v)
    let u16 (v: int) = u8 v; u8 (v >>> 8)
    let block (id: int) (data: byte[]) = Array.concat [ [| byte id; byte data.Length; byte (data.Length >>> 8) |]; data ]
    let child (handle: int) (typ: int) (dvo: int) (ddc: int) (aux: int) (hdmi: bool) (dp: bool) =
        let c = Array.zeroCreate<byte> 39
        c.[0] <- byte handle; c.[1] <- byte (handle >>> 8)
        c.[2] <- byte typ; c.[3] <- byte (typ >>> 8)
        c.[7] <- 9uy                                   // hdmi_level_shifter_value
        c.[16] <- byte dvo
        c.[19] <- byte ddc
        c.[23] <- byte (3 <<< 6)                       // dp_max_lane_count = 4
        c.[24] <- byte ((if hdmi then 1 else 0) ||| (if dp then 2 else 0) ||| (if hdmi then 4 else 0))
        c.[25] <- byte aux
        c.[27] <- 0x20uy                               // integrated_encoder
        c
    let gen1 = block 1 [| 0uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy |]
    let defs =
        Array.concat [
            [| 0uy; 0uy; 0uy; 0uy; 39uy |]
            child 0x0040 0x60D6 10 1 0x40 true true      // DPA,  DP++
            (if ddiBHasDp then child 0x0020 0x60D6 7 2 0x10 true true       // DPB, DP++
             else child 0x0020 0x60D2 1 2 0x00 true false)                 // HDMIB
            child 0x0010 0x60D6 8 3 0x20 true true       // DPC,  DP++
            child 0x0002 0x60D6 9 4 0x30 true true       // DPD -> PORT_D_XELPD ("H"), DP++
            Array.zeroCreate (39 * 4) ]
    let blocks = Array.concat [ gen1; block 2 defs ]
    let bdbHeader = 22
    let bdb = ResizeArray<byte>()
    bdb.AddRange(Text.Encoding.ASCII.GetBytes "BIOS_DATA_BLOCK ")
    for v in [ 251; bdbHeader; bdbHeader + blocks.Length ] do bdb.Add(byte v); bdb.Add(byte (v >>> 8))
    bdb.AddRange blocks
    b.AddRange(Text.Encoding.ASCII.GetBytes "$VBT DASH G2        ")
    u16 251; u16 0x30; u16 (0x30 + bdb.Count); u8 0; u8 0
    for v in [ 0x30; 0; 0; 0; 0 ] do (u16 v; u16 0)
    b.AddRange bdb
    let a = b.ToArray()
    a.[0x1A] <- byte ((256 - ((Array.sumBy int a) &&& 0xFF)) &&& 0xFF)
    a

/// The programmed prefix of the 64 KiB ROM; bytes beyond it are erased.
let private buildOrom (ddiBHasDp: bool) =
    let v = buildVbt ddiBHasDp
    let r = Array.create (VbtOff + v.Length + 3) 0xFFuy
    Array.fill r 0 VbtOff 0uy
    r.[0] <- 0x55uy; r.[1] <- 0xAAuy; r.[2] <- byte (0x10000 / 512)
    Array.blit v 0 r VbtOff v.Length
    r

let private spiRead (g: Gpu) (rom: byte[]) : uint32 =
    let a = int64 (g.U32 PRIMARY_SPI_ADDRESS) - int64 OromBase
    if g.U32 PRIMARY_SPI_REGIONID &&& 0xFFu <> OromRegion || a < 0L || a + 4L > int64 rom.Length then 0xFFFFFFFFu
    else BitConverter.ToUInt32(rom, int a)

// ---------------------------------------------------------- SNPS PHYs ----
// XE_HPD has Synopsys PHYs on every port: DDI A..C = phy A..C, DDI D_XELPD
// = phy D, TC1 = phy F (intel_port_to_phy on display 13; DG2_PHY_MISC
// offsets TC1 "as if PHY F").  Each PHY's MPLLB is programmed through its
// block at 0x168000 + 0x1000*phy (intel_snps_phy_regs.h) and enabled
// through DG2_PLL_ENABLE(phy) (0x46010/14/18/1C for phy A..D; any later
// phy: MG_PLL_ENABLE(0) 0x46030).  intel_mpllb_enable
// sets PLL_ENABLE, then MPLLB_DIV.FORCE_EN, then polls PLL_LOCK: the PLL
// locks once both are set, and drops lock when either is cleared
// (intel_mpllb_disable clears PLL_ENABLE first and polls for !LOCK).
// The other MPLLB / TX registers are plain storage; DG2_PHY_MISC
// (0x64C00 + 4*phy, TC1 0x64C14) DP_TX_ACK bits read 0 = calibrated.

let private pllEnable = Dg2Display.pllEnable
let private SNPS_PHY_A_BASE = 0x168000
let private MPLLB_DIV = 0x4
let private MPLLB_FORCE_EN = 1u <<< 31
let private PLL_ENABLE = 1u <<< 31
let private PLL_LOCK = 1u <<< 30
let private PLL_POWER_ENABLE = 1u <<< 27
let private PLL_POWER_STATE = 1u <<< 26

let private mpllbDiv (phy: int) = SNPS_PHY_A_BASE + 0x1000 * phy + MPLLB_DIV

let private updateLock (g: Gpu) (phy: int) =
    let r = snd (pllEnable |> Array.find (fun (p, _) -> p = phy))
    let en = g.U32 r
    let locked = en &&& PLL_ENABLE <> 0u && g.U32(mpllbDiv phy) &&& MPLLB_FORCE_EN <> 0u
    let v = if locked then en ||| PLL_LOCK else en &&& ~~~PLL_LOCK
    let v = if v &&& PLL_POWER_ENABLE <> 0u then v ||| PLL_POWER_STATE else v &&& ~~~PLL_POWER_STATE
    g.Put(r, v)

let private isMpllbDiv (reg: int) =
    let off = reg - SNPS_PHY_A_BASE
    off >= 0 && off < 0x6000 && off % 0x1000 = MPLLB_DIV && pllEnable |> Array.exists (fun (p, _) -> p = off / 0x1000)

let private isPllEnable (reg: int) = pllEnable |> Array.exists (fun (_, r) -> r = reg)

/// MPLLB enable / divider write.
let private snpsWrite (g: Gpu) (reg: int) (v: uint32) =
    let phy, value =
        match pllEnable |> Array.tryFind (fun (_, r) -> r = reg) with
        | Some(phy, _) -> phy, v &&& ~~~(PLL_LOCK ||| PLL_POWER_STATE)
        | None -> (reg - SNPS_PHY_A_BASE) / 0x1000, v
    let wasLocked = Dg2Display.pllLocked g phy
    g.Put(reg, value)
    updateLock g phy
    if wasLocked && not (Dg2Display.pllLocked g phy)
       && Platform.phyOfPort g.Desc g.ExtPortIdx = Platform.Snps phy then
        match g.Ext with
        | Some k when k.Spec.Kind <> "hdmi" -> Link.invalidate k
        | _ -> ()

/// Registers this unit owns on a DG2 (writes and reads of everything else
/// go to the built-in units).
let private firmwareOwned =
    set [ PRIMARY_SPI_TRIGGER; SPI_STATIC_REGIONS; OROM_OFFSET; GU_CNTL_PROTECTED; XEHP_TILE0_ADDR_RANGE
          XEHP_FLAT_CCS_BASE_ADDR; GEN6_DSMBASE; GEN6_DSMBASE + 4; GEN6_GSMBASE; GEN6_GSMBASE + 4
          GEN6_STOLEN_RESERVED; GEN6_STOLEN_RESERVED + 4; GUC_SHIM_CONTROL2 ]

let owns (reg: int) =
    reg = GU_CNTL || reg = GU_DEBUG || reg = PCODE_MAILBOX || reg = Irq.DG1_MSTR_TILE_INTR
    || isPllEnable reg || isMpllbDiv reg || extraResetCtl.Contains reg || reg = FORCEWAKE_VEBOX1
    || firmwareOwned.Contains reg || (reg >= 0x9114 && reg <= 0x9148)

/// Write to an owned register (`old` = value before the write).
let write (g: Gpu) (reg: int) (_old: uint32) (v: uint32) =
    if reg = GU_CNTL then
        // LMEM_INIT is status (read-only); DRIVERFLR triggers a teardown of
        // GT + display + a wipe of local and stolen memory, then firmware
        // re-init (LMEM_INIT again) and GU_DEBUG.DRIVERFLR_STATUS.
        if v &&& DRIVERFLR <> 0u then
            g.Log("[vfio-fakegpu] dg2 driver-FLR: wiping LMEM")
            wipeLmem g
            g.Put(GU_DEBUG, g.U32 GU_DEBUG ||| DRIVERFLR_STATUS)
        g.Put(GU_CNTL, (v &&& ~~~(DRIVERFLR ||| LMEM_INIT)) ||| LMEM_INIT)
    elif reg = GU_DEBUG then
        g.Put(GU_DEBUG, g.U32 GU_DEBUG &&& ~~~(v &&& DRIVERFLR_STATUS))     // W1C
    elif reg = PCODE_MAILBOX then
        if v &&& 0x80000000u <> 0u then pcode g v else g.Put(reg, v)
    elif reg = Irq.DG1_MSTR_TILE_INTR then Irq.tileWrite g v
    elif isPllEnable reg || isMpllbDiv reg then snpsWrite g reg v
    elif extraResetCtl.Contains reg then resetCtl g reg v
    elif reg = FORCEWAKE_VEBOX1 then forcewake g v
    // Firmware-owned / fuse registers: writes are dropped.
    else ()

/// Read of an owned register.
let private read (g: Gpu) (rom: byte[]) (reg: int) : uint32 =
    if reg = PRIMARY_SPI_TRIGGER then spiRead g rom
    elif reg = Irq.DG1_MSTR_TILE_INTR then Irq.tileRead g
    else g.U32 reg

/// The DG2 unit as a B2 MMIO range handler (State.fs MmioHandler).
let handler (g: Gpu) : MmioHandler =
    let hasDp = g.Ext |> Option.exists (fun sink -> sink.Spec.Kind <> "hdmi")
    let rom = buildOrom hasDp
    { Name = "dg2"; Owns = owns; Read = read g rom; Write = write g }
