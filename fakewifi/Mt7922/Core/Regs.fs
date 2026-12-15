/// MT7922 (connac2) register map, in chip (bus) address space.
///
/// BAR0 is a 1 MiB window into the chip address space: a set of fixed
/// windows (the same table Linux mt7921/pci.c __mt7921_reg_addr inverts),
/// plus a 64 KiB "L1 remap" window at BAR+0x40000 whose chip base is
/// selected by CONN_INFRA HIF_REMAP_L1 (BAR 0xfe24c, chip 0x7c00e24c).
/// The model keeps every register by chip address, so both windows reach
/// the same register.
namespace FakeWifi.Mt7922

module Regs =
    /// (chip base, BAR offset, size) - the fixed BAR windows.
    let fixedMap : (uint32 * uint32 * uint32)[] =
        [| 0x820d0000u, 0x30000u, 0x10000u   // WF_LMAC_TOP (WF_WTBLON)
           0x820ed000u, 0x24800u, 0x00800u   // BN0 WF_MIB
           0x820e4000u, 0x21000u, 0x00400u   // BN0 WF_TMAC
           0x820e7000u, 0x21e00u, 0x00200u   // BN0 WF_DMA
           0x820eb000u, 0x24200u, 0x00400u   // BN0 WF_LPON
           0x820e2000u, 0x20800u, 0x00400u   // BN0 WF_AGG
           0x820e3000u, 0x20c00u, 0x00400u   // BN0 WF_ARB
           0x820e5000u, 0x21400u, 0x00800u   // BN0 WF_RMAC
           0x00400000u, 0x80000u, 0x10000u   // WF_MCU_SYSRAM
           0x00410000u, 0x90000u, 0x10000u   // WF_MCU_SYSRAM (configure register)
           0x40000000u, 0x70000u, 0x10000u   // WF_UMAC_SYSRAM
           0x54000000u, 0x02000u, 0x01000u   // WFDMA PCIE0 MCU DMA0
           0x55000000u, 0x03000u, 0x01000u   // WFDMA PCIE0 MCU DMA1
           0x58000000u, 0x06000u, 0x01000u   // WFDMA PCIE1 MCU DMA0 (MEM_DMA)
           0x59000000u, 0x07000u, 0x01000u   // WFDMA PCIE1 MCU DMA1
           0x7c000000u, 0xf0000u, 0x10000u   // CONN_INFRA
           0x7c020000u, 0xd0000u, 0x10000u   // CONN_INFRA, WFDMA
           0x7c060000u, 0xe0000u, 0x10000u   // CONN_INFRA, conn_host_csr_top
           0x80020000u, 0xb0000u, 0x10000u   // WF_TOP_MISC_OFF
           0x81020000u, 0xc0000u, 0x10000u   // WF_TOP_MISC_ON
           0x820c0000u, 0x08000u, 0x04000u   // WF_UMAC_TOP (PLE)
           0x820c8000u, 0x0c000u, 0x02000u   // WF_UMAC_TOP (PSE)
           0x820cc000u, 0x0e000u, 0x01000u   // WF_UMAC_TOP (PP)
           0x820cd000u, 0x0f000u, 0x01000u   // WF_MDP_TOP
           0x74030000u, 0x10000u, 0x10000u   // PCIE_MAC_IREG
           0x820ce000u, 0x21c00u, 0x00200u   // WF_SEC
           0x820cf000u, 0x22000u, 0x01000u   // WF_PF
           0x820e0000u, 0x20000u, 0x00400u   // BN0 WF_CFG
           0x820e1000u, 0x20400u, 0x00200u   // BN0 WF_TRB
           0x820e9000u, 0x23400u, 0x00200u   // BN0 WF_WTBLOFF
           0x820ea000u, 0x24000u, 0x00200u   // BN0 WF_ETBF
           0x820ec000u, 0x24600u, 0x00200u   // BN0 WF_INT
           0x820f0000u, 0xa0000u, 0x00400u   // BN1 WF_CFG
           0x820f1000u, 0xa0600u, 0x00200u   // BN1 WF_TRB
           0x820f2000u, 0xa0800u, 0x00400u   // BN1 WF_AGG
           0x820f3000u, 0xa0c00u, 0x00400u   // BN1 WF_ARB
           0x820f4000u, 0xa1000u, 0x00400u   // BN1 WF_TMAC
           0x820f5000u, 0xa1400u, 0x00800u   // BN1 WF_RMAC
           0x820f7000u, 0xa1e00u, 0x00200u   // BN1 WF_DMA
           0x820f9000u, 0xa3400u, 0x00200u   // BN1 WF_WTBLOFF
           0x820fa000u, 0xa4000u, 0x00200u   // BN1 WF_ETBF
           0x820fb000u, 0xa4200u, 0x00400u   // BN1 WF_LPON
           0x820fc000u, 0xa4600u, 0x00200u   // BN1 WF_INT
           0x820fd000u, 0xa4800u, 0x00800u |] // BN1 WF_MIB

    let barSize = 0x100000UL
    let bar2Size = 0x8000UL
    let l1WindowBar = 0x40000u
    let l1WindowSize = 0x10000u

    /// Chip address of a BAR0 offset outside the L1 window; None = not decoded.
    let chipOfBarFixed (off: uint32) : uint32 option =
        let mutable r = None
        for (phys, maps, size) in fixedMap do
            if r.IsNone && off >= maps && off < maps + size then r <- Some (phys + (off - maps))
        r

    // ---------------------------------------------------------- chip addresses
    let wfdma0 = 0x7c024000u                   // BAR 0xd4000
    let wfdma0Rst = wfdma0 + 0x100u
    let wfdma0BusyEna = wfdma0 + 0x13cu
    let mcuCmd = wfdma0 + 0x1f0u               // MCU2HOST SW interrupt status (W1C)
    let mcu2hostSwIntEna = wfdma0 + 0x1f4u
    let hostIntSta = wfdma0 + 0x200u
    let hostIntEna = wfdma0 + 0x204u
    let gloCfg = wfdma0 + 0x208u
    let rstDtxPtr = wfdma0 + 0x20cu
    let rstDrxPtr = wfdma0 + 0x280u
    let gloCfgExt0 = wfdma0 + 0x2b0u
    let gloCfgExt1 = wfdma0 + 0x2b4u
    let priDlyIntCfg0 = wfdma0 + 0x2f0u
    let txRingBase = wfdma0 + 0x300u           // 0x10 per ring: BASE, CNT, CIDX, DIDX
    let rxRingBase = wfdma0 + 0x500u
    let txRingExt = wfdma0 + 0x600u
    let rxRingExt = wfdma0 + 0x680u
    let wfdmaExtCsrHifMisc = 0x7c027044u       // BAR 0xd7044
    let dmashdl = 0x7c026000u                  // MT_DMA_SHDL
    let wfdmaHostConfig = 0x7c027030u

    let infraRemapL1 = 0x7c00e24cu             // BAR 0xfe24c (MT_INFRA(0x24c))
    let wfsysSwRst7922 = 0x7c000140u           // MT7922: CONN_INFRA WFSYS_SW_RST_B
    let wfsysSwRst7921 = 0x18000140u
    let connOnLpctl = 0x7c060010u
    let connOnMisc = 0x7c0600f0u
    let connStatus = 0x7c053c10u
    let topLpcrHostBand0 = 0x18060010u
    let topMisc = 0x180600f0u
    let hwBound = 0x70010020u
    let hwChipId = 0x70010200u
    let hwRev = 0x70010204u
    let cbtopRguWfSubsysRst = 0x70002600u
    let wfdmaDummyCr = 0x54000120u             // MT_MCU_WPDMA0(0x120), BAR 0x2120
    let mcuIntEvent = 0x55000108u              // MT_MCU_WFDMA1(0x108), BAR 0x3108
    let swdefMode = 0x0041f23cu
    let pcieMacIntEnable = 0x74030188u         // BAR 0x10188
    let pcieMacPm = 0x74030194u
    let mdpDcr0 = 0x820cd000u
    let mdpDcr1 = 0x820cd004u
    let wtblUpdate = 0x820d4230u               // MT_WTBLON_TOP(0x230)
    let wtblonWducr = 0x820d4200u
    let wtblBase = 0x820d8000u                 // LMAC WTBL window (MT_WTBL_LMAC_OFFS)

    // ---------------------------------------------------------- bits
    let lpcrSetOwn = 1u
    let lpcrClrOwn = 2u
    let lpcrOwnSync = 4u
    let topLpcrFwOwn = 1u
    let topLpcrDrvOwn = 2u
    let wfsysRstB = 1u
    let wfsysInitDone = 0x10u
    let miscFwPwrOn = 1u
    let miscN9On = 2u
    let wtblUpdateBusy = 0x80000000u

    let gloTxDmaEn = 1u
    let gloTxDmaBusy = 2u
    let gloRxDmaEn = 4u
    let gloRxDmaBusy = 8u
    let gloTxWbDdone = 0x40u
    let gloRxWbDdone = 0x2000u

    // host interrupt bits (HOST_INT_STA / ENA)
    let intRxDone ring =
        match ring with
        | 0 -> 1u | 1 -> 2u | 2 -> 4u | 3 -> 8u | 4 -> 1u <<< 22 | 5 -> 1u <<< 23 | 6 -> 1u <<< 24 | 7 -> 1u <<< 25
        | _ -> 0u
    let intTxDone ring =
        if ring <= 14 then 1u <<< (4 + ring)
        elif ring = 16 then 1u <<< 26
        elif ring = 17 then 1u <<< 27
        elif ring = 18 then 1u <<< 30
        else 0u
    let intMcuCmd = 1u <<< 29
    let mcuCmdWakeRxPcie = 1u

    /// Ring roles in this chip's WFDMA0 as mt7921e programs them.
    let txRingData = 0
    let txRingFwdl = 16
    let txRingMcu = 17
    let rxRingMcuEvent = 0   // events before firmware download
    let rxRingData = 2
    let rxRingMcuWm2 = 4     // events after firmware download ("rx mcu after fw downloaded")
    let numTxRings = 19
    let numRxRings = 8

    /// Reset values that differ from zero (chip address -> value).
    let resetValues : (uint32 * uint32)[] =
        [| gloCfg, 0x1070_0040u &&& 0x0000_0000u   // DMA disabled after reset
           hwChipId, 0x7922u
           connOnLpctl, lpcrOwnSync               // firmware owns the device at power-on
           topLpcrHostBand0, topLpcrFwOwn
           mdpDcr1, (1536u <<< 3) |]
