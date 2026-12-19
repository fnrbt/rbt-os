/// Per-chip description: which IP block versions a chip has, its PCI
/// identity and its register segment bases.  Mirrors how amdgpu organises
/// itself (amd_hw_ip_block_type + IP_VERSION, *_reg_base_init), so that a new
/// chip of the same family is mostly a new table entry.
///
/// Sources (Linux v7.0): amdgpu_drv.c pciidlist (ids), amdgpu_device.c
/// amdgpu_device_init_apu_flags, amdgpu_discovery.c
/// amdgpu_discovery_set_ip_blocks (CHIP_RAVEN hardcoded versions),
/// include/vega10_ip_offset.h (segment bases).
namespace FakeAmd

/// amdgpu's enum amd_hw_ip_block_type (the subset an APU model needs).
type HwIp =
    | GC | HDP | SDMA0 | SDMA1 | MMHUB | ATHUB | NBIO | MP0 | MP1 | UVD | VCN | JPEG
    | VCE | DF | DCE | OSSSYS | SMUIO | PWR | NBIF | THM | CLK | UMC | ISP
    /// Explicit (the default DU ToString goes through printf, which NativeAOT breaks).
    override this.ToString() =
        match this with
        | GC -> "GC"
        | HDP -> "HDP"
        | SDMA0 -> "SDMA0"
        | SDMA1 -> "SDMA1"
        | MMHUB -> "MMHUB"
        | ATHUB -> "ATHUB"
        | NBIO -> "NBIO"
        | MP0 -> "MP0"
        | MP1 -> "MP1"
        | UVD -> "UVD"
        | VCN -> "VCN"
        | JPEG -> "JPEG"
        | VCE -> "VCE"
        | DF -> "DF"
        | DCE -> "DCE"
        | OSSSYS -> "OSSSYS"
        | SMUIO -> "SMUIO"
        | PWR -> "PWR"
        | NBIF -> "NBIF"
        | THM -> "THM"
        | CLK -> "CLK"
        | UMC -> "UMC"
        | ISP -> "ISP"

[<Struct>]
type IpVersion =
    { Major: int; Minor: int; Rev: int }
    override v.ToString() = $"""{v.Major}.{v.Minor}.{v.Rev}"""

module IpVersion =
    let v a b c = { Major = a; Minor = b; Rev = c }

/// Graphics configuration a real part reports through its fuses / harvest
/// registers.  Must agree with the chip's gpu_info firmware (amdgpu reads
/// max_shader_engines etc. from <chip>_gpu_info.bin and the active-CU masks
/// from CC_/GC_USER_SHADER_ARRAY_CONFIG).
type GfxConfig =
    { ShaderEngines: int
      ShArraysPerSe: int
      CusPerSh: int          // physical CUs per SH
      ActiveCus: int         // CUs left enabled by fuses
      RenderBackends: int }

type ChipDesc =
    { /// amdgpu chip family name used for firmware files ("raven", "picasso", ...).
      FwName: string
      Marketing: string
      VendorId: int
      DeviceId: int
      /// PCI config revision (0x08).  amdgpu uses it for firmware variants
      /// (e.g. Picasso AM4 RLC, Raven "kicker" parts).
      PciRevision: int
      SubsysVendor: int
      SubsysDevice: int
      /// Internal ASIC revision amdgpu reads through NBIO (nbio get_rev_id);
      /// Raven: >= 8 means Raven2.
      AsicRevId: int
      IsApu: bool
      Ip: Map<HwIp, IpVersion>
      /// Register segment bases per IP (dword addresses), instance 0.
      Bases: Map<HwIp, int[]>
      Gfx: GfxConfig
      /// Size of the MMIO register BAR (BAR5) in bytes.
      MmioBarSize: int64
      /// Doorbell BAR (BAR2) size in bytes.
      DoorbellBarSize: int64
      /// Frame buffer BAR (BAR0) size in bytes.
      FbBarSize: int64 }

module Chips =
    let private v = IpVersion.v

    /// include/vega10_ip_offset.h (Raven, Picasso, Raven2 and Renoir all use
    /// vega10_reg_base_init in v7.0; Renoir via discovery later).
    let vega10Bases : Map<HwIp, int[]> =
        Map.ofList
            [ GC, [| 0x2000; 0xA000 |]
              HDP, [| 0x0F20 |]
              MMHUB, [| 0x1A000 |]
              ATHUB, [| 0x0C20 |]
              NBIO, [| 0x0; 0x14; 0xD20; 0x10400 |]
              NBIF, [| 0x0; 0x14; 0xD20; 0x10400 |]
              MP0, [| 0x16000 |]
              MP1, [| 0x16000 |]
              UVD, [| 0x7800; 0x7E00 |]
              VCN, [| 0x7800; 0x7E00 |]
              DF, [| 0x7000 |]
              DCE, [| 0x12; 0xC0; 0x34C0 |]
              OSSSYS, [| 0x10A0 |]
              SDMA0, [| 0x1260 |]
              SDMA1, [| 0x1460 |]
              SMUIO, [| 0x16800 |]
              PWR, [| 0x16A00 |]
              THM, [| 0x16600 |]
              CLK, [| 0x16C00; 0x16E00; 0x17000; 0x17200; 0x17E00 |]
              UMC, [| 0x14000 |] ]

    /// amdgpu_discovery.c, CHIP_RAVEN, not RAVEN2.
    let private ravenIp =
        Map.ofList
            [ MMHUB, v 9 1 0; ATHUB, v 9 1 0; OSSSYS, v 4 1 0; HDP, v 4 1 0; SDMA0, v 4 1 0
              DF, v 2 1 0; NBIO, v 7 0 0; UMC, v 7 0 0; MP0, v 10 0 0; MP1, v 10 0 0
              THM, v 10 0 0; SMUIO, v 10 0 0; GC, v 9 1 0; UVD, v 1 0 0; VCN, v 1 0 0
              JPEG, v 1 0 0; DCE, v 1 0 0; ISP, v 2 0 0 ]

    let private ravenGfx =
        { ShaderEngines = 1; ShArraysPerSe = 1; CusPerSh = 11; ActiveCus = 11; RenderBackends = 2 }

    /// Raven Ridge mobile, e.g. Ryzen 7 2700U (Vega 10, 10 CUs).
    let raven : ChipDesc =
        { FwName = "raven"; Marketing = "Raven Ridge (Ryzen 2000 mobile)"
          VendorId = 0x1002; DeviceId = 0x15DD; PciRevision = 0xC4
          SubsysVendor = 0x1002; SubsysDevice = 0x15DD
          AsicRevId = 0x0; IsApu = true; Ip = ravenIp; Bases = vega10Bases
          Gfx = { ravenGfx with ActiveCus = 10 }
          MmioBarSize = 0x80000L; DoorbellBarSize = 0x200000L; FbBarSize = 0x10000000L }

    /// Picasso, e.g. Ryzen 7 3700U (Vega 10, 10 CUs).  Same IP versions as Raven
    /// (amdgpu tells them apart by PCI device id only).
    let picasso : ChipDesc =
        { raven with
            FwName = "picasso"; Marketing = "Picasso (Ryzen 3000 mobile)"
            DeviceId = 0x15D8; PciRevision = 0xC2; SubsysDevice = 0x15D8 }

    /// Navi 22 / Navy Flounder (gfx1031 ISA, GC IP 10.3.2).
    /// AMD's legacy Navy Flounder support uses sienna_cichlid_ip_offset.h
    /// (Linux c8c959f601dcb). UMR's navy_flounder.asic selects the same
    /// bases and the compatible ATHUB/HDP/MMHUB/NBIO/OSSSYS register layouts.
    let navi22 : ChipDesc =
        let gc = [| 0x1260; 0xA000; 0x1C000; 0x02402C00 |]
        let mp = [| 0x16000; 0xDC0000; 0xE00000; 0xE40000; 0x0243FC00 |]
        { FwName = "navi22"; Marketing = "Navi 22 (Navy Flounder)"
          VendorId = 0x1002; DeviceId = 0x73DF; PciRevision = 0xC1
          SubsysVendor = 0x1002; SubsysDevice = 0x0B36
          AsicRevId = 0; IsApu = false
          Ip = Map.ofList [ GC, v 10 3 2; SDMA0, v 5 2 2; SDMA1, v 5 2 2
                            MP0, v 11 0 11; MP1, v 11 0 11
                            UVD, v 3 0 0; VCN, v 3 0 0; DCE, v 3 0 0
                            ATHUB, v 2 1 0; MMHUB, v 2 0 0; HDP, v 5 0 0
                            NBIO, v 2 3 0; OSSSYS, v 5 0 0
                            // The ROM interface used by the original Navy Flounder nv.c.
                            SMUIO, v 11 0 0 ]
          Bases = Map.ofList
              [ GC, gc; SDMA0, gc; SDMA1, gc; MP0, mp; MP1, mp
                HDP, [| 0x0F20; 0x0240A400 |]
                ATHUB, [| 0x0C00; 0x02408C00 |]
                MMHUB, [| 0x1A000; 0x02408800 |]
                NBIO, [| 0; 0x14; 0x0D20; 0x10400; 0x0241B000 |]
                OSSSYS, [| 0x10A0; 0x0240A000 |]
                SMUIO, [| 0x16800; 0x16A00; 0x440000; 0x02401000 |]
                UVD, [| 0x7800; 0x7E00; 0x02403000 |]
                DCE, [| 0x12; 0xC0; 0x34C0; 0x9000; 0x02403C00 |] ]
          Gfx = { ShaderEngines = 0; ShArraysPerSe = 0; CusPerSh = 0; ActiveCus = 0; RenderBackends = 0 }
          MmioBarSize = 0x80000L; DoorbellBarSize = 0x200000L; FbBarSize = 0x10000000L }

    let all = [ raven; picasso; navi22 ]

    let byName (n: string) =
        all |> List.tryFind (fun c -> c.FwName = n.ToLowerInvariant())

    let ipVersion (c: ChipDesc) ip = Map.tryFind ip c.Ip

    /// Absolute dword address of a register given its IP segment index.
    let reg (c: ChipDesc) ip (baseIdx: int) (off: int) = c.Bases.[ip].[baseIdx] + off
