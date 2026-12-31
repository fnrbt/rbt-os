module Rtw89

// ============================================================================
// Pure-F# Realtek RTL8852AE (10ec:8852) PCIe Wi-Fi 6 driver core.
//
// Spec / hardware basis: upstream Linux
//   drivers/net/wireless/realtek/rtw89/{reg.h,pci.h,fw.h,txrx.h}
// and verified end-to-end against models/rtw89/Core/Rtw89Device.fs.
//
// Purity & kernel-compatibility invariants:
//   - ZERO module-level mutable state; all mutable driver state lives inside
//     Rtw89State records created by createState.
//   - Abstract Rtw89Bus (Read32/Write32/Read16/Write16) and Rtw89DmaOps
//     callbacks allow identical execution over kernel MMIO/DMA and host tests.
//   - ZERO BCL calls beyond plain arrays, records, DUs, and integer loops.
//   - Compiles cleanly under `dotnet fsi --define:HOST_TEST` and `rbtc`.
// ============================================================================

// ============================================================================
// PCI identity & command bits
// ============================================================================

let PCI_VENDOR_ID_REALTEK   = 0x10ECus
let PCI_DEVICE_ID_RTL8852AE = 0x8852us
let PCI_CLASS_NET_OTHER     = 0x028000u

let PCI_CFG_VENDOR_ID       = 0x00
let PCI_CFG_DEVICE_ID       = 0x02
let PCI_CFG_COMMAND         = 0x04
let PCI_CFG_CLASS_REV       = 0x08

let PCI_CMD_MEM             = 0x0002us
let PCI_CMD_BUS_MASTER      = 0x0004us
let PCI_CMD_INTX_DISABLE    = 0x0400us

// ============================================================================
// BAR2 MMIO register offsets & bitfields (reg.h / pci.h)
// ============================================================================

// System power / isolation / function enable
let R_AX_SYS_ISO_CTRL       = 0x0000u
let B_AX_ISO_EB2CORE        = 0x00000002u

let R_AX_SYS_FUNC_EN        = 0x0002u
let B_AX_FEN_BBRSTB         = 0x0001us
let B_AX_FEN_BB_GLB_RSTN    = 0x0002us
let B_AX_FEN_USBA_RSTN      = 0x0004us
let B_AX_FEN_MREGEN         = 0x0008us
let B_AX_FEN_CPUEN          = 0x0400us

let R_AX_SYS_PW_CTRL        = 0x0004u
let B_AX_SOP_WLFW           = 0x00000001u
let B_AX_PFM_WOWL           = 0x00000008u
let B_AX_XCLK_VLD           = 0x00000010u
let B_AX_RDY_SYSPWR         = 0x00000100u
let B_AX_AFSM_WLSUS_EN      = 0x00000200u
let B_AX_APDM_HPDN          = 0x00000400u

let R_AX_SYS_STATUS1        = 0x000Cu
let R_AX_PLATFORM_ENABLE    = 0x0088u
let B_AX_WCPU_EN            = 0x00000001u
let B_AX_APB_WRAP_EN        = 0x00000008u
let B_AX_PLATFORM_EN        = 0x00000080u

// EFUSE autoload status (16-bit register)
let R_AX_SYS_WL_EFUSE_CTRL  = 0x000Au
let B_AX_AUTOLOAD_SUS       = 0x0020us

// EFUSE indirect control
let R_AX_EFUSE_CTRL         = 0x0030u
let B_AX_EF_MODE_SEL_MASK   = 0xC0000000u
let B_AX_EF_MODE_SEL_SHIFT  = 30
let B_AX_EF_RDY             = 0x20000000u
let B_AX_EF_COMP_RESULT     = 0x10000000u
let B_AX_EF_ADDR_MASK       = 0x07FF0000u // GENMASK(26, 16): physical OTP byte
let B_AX_EF_ADDR_SHIFT      = 16
let B_AX_EF_DATA_MASK       = 0x000000FFu
let R_AX_EFUSE_CTRL_1       = 0x0038u
let B_AX_EF_CELL_SEL_MASK   = 0x00000300u // GENMASK(9, 8): 0=WiFi bank, 1=BT bank

// RTL8852A OTP geometry (rtw8852a_chip_info) and logical offsets (struct rtw8852a_efuse)
let EFUSE_PHY_SIZE          = 1216
let EFUSE_LOG_SIZE          = 1536
let EFUSE_SEC_CTRL_SIZE     = 4
let EFUSE_LOG_RFE_TYPE      = 0x2CA
let EFUSE_LOG_MAC_PCIE      = 0x400
// Linux polls at 1 us intervals for up to 1 s. Each poll here is an uncached PCIe read.
let EFUSE_POLL_LIMIT        = 1000000

// WCPU firmware control
let R_AX_WCPU_FW_CTRL       = 0x01E0u
let B_AX_WCPU_FWDL_EN       = 0x00000001u
let B_AX_H2C_PATH_RDY       = 0x00000002u
let B_AX_FWDL_PATH_RDY      = 0x00000004u
let B_AX_WCPU_FWDL_STS_MASK = 0x000000E0u
let B_AX_WCPU_FWDL_STS_SHIFT = 5

// Firmware download status (`enum rtw89_fw_dl_status`)
let FWDL_STS_INITIAL        = 0
let FWDL_STS_ONGOING        = 1
let FWDL_STS_CHECKSUM_FAIL  = 2
let FWDL_STS_SECURITY_FAIL  = 3
let FWDL_STS_CV_NOT_MATCH   = 4
let FWDL_STS_RSVD0          = 5
let FWDL_STS_WCPU_FWDL_RDY  = 6
let FWDL_STS_WCPU_INIT_RDY  = 7

// PCIe init, DMA stop, pointer clear, ring sizing, indices, DESAs
let R_AX_PCIE_INIT_CFG1     = 0x1000u
let B_AX_PCIE_TXBD_MODE_EXT = 0x00000010u
let B_AX_PCIE_RXBD_MODE_EXT = 0x00000020u
let B_AX_TXHCI_EN           = 0x00000100u
let B_AX_RXHCI_EN           = 0x00000200u
let B_AX_PCIE_TXRST_KEEP_REG = 0x00400000u
let B_AX_PCIE_RXRST_KEEP_REG = 0x00800000u

let R_AX_PCIE_DMA_STOP1     = 0x1010u
let B_AX_STOP_ACH0          = 0x00000001u
let B_AX_STOP_CH12          = 0x00001000u
let B_AX_STOP_RXQ           = 0x00010000u
let B_AX_STOP_RPQ           = 0x00020000u

let R_AX_TXBD_RWPTR_CLR1    = 0x1014u
let B_AX_CLR_ACH0_IDX       = 0x00000001u
let B_AX_CLR_CH12_IDX       = 0x00001000u

let R_AX_RXBD_RWPTR_CLR     = 0x1018u
let B_AX_CLR_RXQ_IDX        = 0x00000001u
let B_AX_CLR_RPQ_IDX        = 0x00000002u

let R_AX_RXQ_RXBD_NUM       = 0x1020u
let R_AX_RPQ_RXBD_NUM       = 0x1022u
let R_AX_ACH0_TXBD_NUM      = 0x1024u
let R_AX_CH12_TXBD_NUM      = 0x1038u

let R_AX_RXQ_RXBD_IDX       = 0x1050u
let R_AX_RPQ_RXBD_IDX       = 0x1054u
let R_AX_ACH0_TXBD_IDX      = 0x1058u
let R_AX_CH12_TXBD_IDX      = 0x1080u

let R_AX_PCIE_HIMR00        = 0x10B0u
let R_AX_PCIE_HISR00        = 0x10B4u
let B_AX_RXDMA_INT_EN       = 0x00000001u
let B_AX_RDU_INT_EN         = 0x00000002u
let B_AX_RPQDMA_INT_EN      = 0x00000004u
let B_AX_RPQBD_FULL_INT_EN  = 0x00000008u
let B_AX_TXDMA_CH0_INT_EN   = 0x00000100u
let B_AX_TXDMA_CH12_INT_EN  = 0x00001000u
let B_AX_C2HREG_INT_EN      = 0x00010000u

let R_AX_PCIE_HIMR01        = 0x10B8u
let R_AX_PCIE_HISR01        = 0x10BCu
let B_AX_TXDMA_ERR_INT_EN   = 0x00000001u
let B_AX_FWDL_ERR_INT_EN    = 0x00000002u
let B_AX_SER_INT_EN         = 0x00000004u
let B_AX_H2CREG_ACK_INT_EN  = 0x00000008u

let R_AX_RXQ_RXBD_DESA_L    = 0x1100u
let R_AX_RXQ_RXBD_DESA_H    = 0x1104u
let R_AX_RPQ_RXBD_DESA_L    = 0x1108u
let R_AX_RPQ_RXBD_DESA_H    = 0x110Cu
let R_AX_ACH0_TXBD_DESA_L   = 0x1110u
let R_AX_ACH0_TXBD_DESA_H   = 0x1114u
let R_AX_CH12_TXBD_DESA_L   = 0x1160u
let R_AX_CH12_TXBD_DESA_H   = 0x1164u

// H2C / C2H register mailboxes
let R_AX_H2CREG_DATA0       = 0x8140u
let R_AX_H2CREG_DATA1       = 0x8144u
let R_AX_H2CREG_DATA2       = 0x8148u
let R_AX_H2CREG_DATA3       = 0x814Cu
let R_AX_C2HREG_DATA0       = 0x8150u
let R_AX_C2HREG_DATA1       = 0x8154u
let R_AX_C2HREG_DATA2       = 0x8158u
let R_AX_C2HREG_DATA3       = 0x815Cu
let R_AX_H2CREG_CTRL        = 0x8160u
let B_AX_H2CREG_TRIGGER     = 0x00000001u
let R_AX_C2HREG_CTRL        = 0x8164u
let B_AX_C2HREG_TRIGGER     = 0x00000001u

// DMAC & CMAC enable
let R_AX_DMAC_FUNC_EN       = 0x8400u
let B_AX_PKT_BUF_EN         = 0x00020000u
let B_AX_MPDU_PROC_EN       = 0x10000000u
let B_AX_DMAC_FUNC_EN       = 0x20000000u
let B_AX_MAC_FUNC_EN        = 0x40000000u

let R_AX_CMAC_FUNC_EN       = 0xC000u
let B_AX_RMAC_EN            = 0x00000001u
let B_AX_TMAC_EN            = 0x00000002u
let B_AX_CMAC_RXEN          = 0x20000000u
let B_AX_CMAC_TXEN          = 0x40000000u
let B_AX_CMAC_EN            = 0x80000000u

// Descriptor constants
let RTW89_PCI_TXBD_SIZE     = 8
let RTW89_PCI_RXBD_SIZE     = 8
let RTW89_PCI_TXBD_OPT_LS   = 0x0001us
let RTW89_PCI_RXBD_FS       = 0x8000us
let RTW89_PCI_RXBD_LS       = 0x4000us

let RTW89_RXBD_INFO_SIZE    = 4
let RTW89_RXD_SHORT_SIZE    = 24
let RTW89_RX_HDR_TOTAL      = 28 // 4B rxbd_info + 24B short RXD

let RTW89_PKT_TYPE_WIFI     = 0
let RTW89_PKT_TYPE_PPDU     = 1
let RTW89_PKT_TYPE_C2H      = 10

let RTW89_H2C_HDR_SIZE      = 8
let RTW89_C2H_HDR_SIZE      = 8
let RTW89_FW_HDR_SIZE       = 32
let RTW89_FW_SECTION_SIZE   = 16

let RTW89_H2C_CAT_MAC       = 1uy
let RTW89_C2H_CAT_MAC       = 1uy
let RTW89_MAC_CLASS_CFG     = 1uy
let RTW89_MAC_CLASS_FW_ACK  = 0x0Fuy
let RTW89_MAC_FUNC_ECHO     = 0x01uy
let RTW89_MAC_FUNC_FW_INFO  = 0x02uy
let RTW89_MAC_FUNC_SET_CHANNEL = 0x10uy
let RTW89_MAC_FUNC_SCAN     = 0x11uy
let RTW89_MAC_FUNC_PS_MODE  = 0x12uy

let FWDL_POLL_LIMIT         = 1024
let H2C_POLL_LIMIT          = 1024
let RTW89_PENDING_H2C_CAP   = 16
let RTW89_C2H_STATUS_OK     = 0uy
let RTW89_MAX_H2C_PAYLOAD   = 0xFFFF - RTW89_H2C_HDR_SIZE

// IEEE 802.11 management/data header constants (for beacon/scan & data frame checks)
let RTW89_FRAME_TYPE_MGMT       = 0x00us
let RTW89_FRAME_TYPE_DATA       = 0x08us
let RTW89_FRAME_TYPE_MASK       = 0x0Cus
let RTW89_MGMT_SUBTYPE_PROBE_RESP = 0x50us
let RTW89_MGMT_SUBTYPE_BEACON   = 0x80us
let RTW89_MGMT_SUBTYPE_MASK     = 0xF0us
let RTW89_IE_SSID               = 0uy
let RTW89_IE_DS_PARAMS          = 3uy

// ============================================================================
// Abstract hardware interfaces (kernel MMIO/DMA or host test harness)
// ============================================================================

/// Abstract BAR2 MMIO accessor. Kernel supplies volatile MMIO load/store;
/// host tests supply Rtw89Device.BarRead / BarWrite.
type Rtw89Bus = {
    Read32: uint32 -> uint32
    Write32: uint32 -> uint32 -> unit
    Read16: uint32 -> uint16
    Write16: uint32 -> uint16 -> unit
}

/// Abstract guest-physical DMA memory accessor.
type Rtw89DmaOps = {
    ReadPhys: uint64 -> byte[] -> int -> int -> bool
    WritePhys: uint64 -> byte[] -> int -> int -> bool
}

/// Abstract PCI configuration space accessor for probing/enabling the function.
type Rtw89PciOps = {
    Read16: int -> uint16
    Write16: int -> uint16 -> unit
    Read32: int -> uint32
}

// ============================================================================
// Driver types
// ============================================================================

type Rtw89PowerState =
    | PoweredOff
    | SysPowerReady
    | MacEnabled
    | DmacEnabled
    | CmacEnabled
    | PowerFault of uint32

type Rtw89Error =
    | ErrBadVendor of uint16
    | ErrBadDevice of uint16
    | ErrBadClass of uint32
    | ErrPowerTimeout of int
    | ErrEfuseTimeout of int
    | ErrEfuseAutoload
    | ErrEfuseBank
    | ErrEfuseCorrupt of int // physical offset of the bad block data
    | ErrInvalidMac
    | ErrRingNotInit
    | ErrRingFull
    | ErrInvalidRingSize of int
    | ErrInvalidLength of int
    | ErrDmaFailed
    | ErrFwNotReady of int
    | ErrFwdlFailed of int
    | ErrFwdlTimeout of int
    | ErrH2cNotReady
    | ErrH2cTimeout of byte
    | ErrBadC2h of int
    | ErrC2hStatus of byte
    | ErrBadDmaAddr
    | ErrBadRxDesc

type Rtw89Result<'T> =
    | Rtw89Ok of 'T
    | Rtw89Err of Rtw89Error

type Rtw89EfuseInfo = {
    MacAddr: byte[]
    RfeType: byte
}

type Rtw89C2hPacket = {
    Category: byte
    Class: byte
    Func: byte
    Seq: byte
    TotalLen: int
    Payload: byte[]
}

type Rtw89BeaconInfo = {
    Bssid: byte[]
    Ssid: byte[]
    Channel: int
    BeaconInterval: uint16
    CapInfo: uint16
}

type Rtw89Ring = {
    mutable Desa: uint64
    mutable BufBase: uint64
    mutable SlotSize: int
    mutable Num: int
    mutable HostIdx: int
    mutable CleanIdx: int
    mutable RxNext: int
    mutable Initialized: bool
}

type Rtw89State = {
    Bus: Rtw89Bus
    Dma: Rtw89DmaOps
    mutable PowerState: Rtw89PowerState
    mutable MacAddr: byte[]
    mutable HasMacAddr: bool
    mutable RfeType: byte
    Ach0: Rtw89Ring
    Ch12: Rtw89Ring
    Rxq: Rtw89Ring
    Rpq: Rtw89Ring
    mutable NextH2cSeq: byte
    mutable LastC2hSeq: byte
    mutable HasC2hSeq: bool
    PendingH2cSeqs: byte[]
    mutable PendingH2cHead: int
    mutable PendingH2cCount: int
    mutable C2hSeqMismatches: int
    mutable C2hErrors: int
    mutable RxErrors: int
    mutable FwdlAttempts: int
    mutable FwdlLastStatus: int
    mutable TxSubmitted: int
    mutable TxCompleted: int
    mutable Ch12Submitted: int
    mutable Ch12Completed: int
    mutable RxReceived: int
    mutable C2hReceived: int
}

// ============================================================================
// Little-endian byte buffer helpers (no BCL dependencies)
// ============================================================================

let rdU16 (buf: byte[]) (off: int) : uint16 =
    uint16 buf.[off] ||| (uint16 buf.[off + 1] <<< 8)

let rdU32 (buf: byte[]) (off: int) : uint32 =
    uint32 buf.[off]
    ||| (uint32 buf.[off + 1] <<< 8)
    ||| (uint32 buf.[off + 2] <<< 16)
    ||| (uint32 buf.[off + 3] <<< 24)

let wrU16 (buf: byte[]) (off: int) (v: uint16) : unit =
    buf.[off] <- byte v
    buf.[off + 1] <- byte (v >>> 8)

let wrU32 (buf: byte[]) (off: int) (v: uint32) : unit =
    buf.[off] <- byte v
    buf.[off + 1] <- byte (v >>> 8)
    buf.[off + 2] <- byte (v >>> 16)
    buf.[off + 3] <- byte (v >>> 24)

// ============================================================================
// State construction & MMIO helpers
// ============================================================================

let private emptyRing () : Rtw89Ring = {
    Desa = 0UL
    BufBase = 0UL
    SlotSize = 0
    Num = 0
    HostIdx = 0
    CleanIdx = 0
    RxNext = 0
    Initialized = false
}

let createState (bus: Rtw89Bus) (dma: Rtw89DmaOps) : Rtw89State = {
    Bus = bus
    Dma = dma
    PowerState = PoweredOff
    MacAddr = Array.zeroCreate<byte> 6
    HasMacAddr = false
    RfeType = 0xFFuy
    Ach0 = emptyRing ()
    Ch12 = emptyRing ()
    Rxq = emptyRing ()
    Rpq = emptyRing ()
    NextH2cSeq = 0uy
    LastC2hSeq = 0uy
    HasC2hSeq = false
    PendingH2cSeqs = Array.zeroCreate<byte> RTW89_PENDING_H2C_CAP
    PendingH2cHead = 0
    PendingH2cCount = 0
    C2hSeqMismatches = 0
    C2hErrors = 0
    RxErrors = 0
    FwdlAttempts = 0
    FwdlLastStatus = FWDL_STS_INITIAL
    TxSubmitted = 0
    TxCompleted = 0
    Ch12Submitted = 0
    Ch12Completed = 0
    RxReceived = 0
    C2hReceived = 0
}

let readReg32 (bus: Rtw89Bus) (off: uint32) : uint32 = bus.Read32 off
let writeReg32 (bus: Rtw89Bus) (off: uint32) (v: uint32) : unit = bus.Write32 off v
let readReg16 (bus: Rtw89Bus) (off: uint32) : uint16 = bus.Read16 off
let writeReg16 (bus: Rtw89Bus) (off: uint32) (v: uint16) : unit = bus.Write16 off v

let setBits32 (bus: Rtw89Bus) (off: uint32) (bits: uint32) : unit =
    let cur = bus.Read32 off
    bus.Write32 off (cur ||| bits)

let clearBits32 (bus: Rtw89Bus) (off: uint32) (bits: uint32) : unit =
    let cur = bus.Read32 off
    bus.Write32 off (cur &&& ~~~bits)

// ============================================================================
// PCI probe & enable (10ec:8852, class 0x028000)
// ============================================================================

/// Verifies RTL8852AE PCI identity and enables Memory Space + Bus Mastering.
let probePci (pci: Rtw89PciOps) : Rtw89Result<uint16> =
    let vid = pci.Read16 PCI_CFG_VENDOR_ID
    if vid <> PCI_VENDOR_ID_REALTEK then
        Rtw89Err (ErrBadVendor vid)
    else
        let did = pci.Read16 PCI_CFG_DEVICE_ID
        if did <> PCI_DEVICE_ID_RTL8852AE then
            Rtw89Err (ErrBadDevice did)
        else
            let cls = pci.Read32 PCI_CFG_CLASS_REV >>> 8
            if cls <> PCI_CLASS_NET_OTHER then
                Rtw89Err (ErrBadClass cls)
            else
                let cmd = pci.Read16 PCI_CFG_COMMAND
                let newCmd = cmd ||| PCI_CMD_MEM ||| PCI_CMD_BUS_MASTER
                pci.Write16 PCI_CFG_COMMAND newCmd
                Rtw89Ok (pci.Read16 PCI_CFG_COMMAND)

// ============================================================================
// Power-on sequence: PoweredOff -> SysPowerReady -> MacEnabled -> DmacEnabled -> CmacEnabled
// ============================================================================

let readPowerState (bus: Rtw89Bus) : Rtw89PowerState =
    let raw = bus.Read32 R_AX_SYS_STATUS1
    if raw = 0u then PoweredOff
    elif raw = 1u then SysPowerReady
    elif raw = 2u then MacEnabled
    elif raw = 3u then DmacEnabled
    elif raw = 4u then CmacEnabled
    else PowerFault raw

let private powerStateCode (ps: Rtw89PowerState) : int =
    match ps with
    | PoweredOff -> 0
    | SysPowerReady -> 1
    | MacEnabled -> 2
    | DmacEnabled -> 3
    | CmacEnabled -> 4
    | PowerFault _ -> -1

let private waitPowerState (bus: Rtw89Bus) (want: int) (limit: int) : bool =
    let mutable i = 0
    let mutable ok = false
    while not ok && i < limit do
        if int (bus.Read32 R_AX_SYS_STATUS1) = want then
            ok <- true
        else
            i <- i + 1
    ok

/// Step 1: De-assert HPDN/WLSUS, enable SOP_WLFW, clear bus-to-core isolation.
let powerOnSys (state: Rtw89State) : Rtw89Result<Rtw89PowerState> =
    state.Bus.Write32 R_AX_SYS_PW_CTRL B_AX_SOP_WLFW
    state.Bus.Write32 R_AX_SYS_ISO_CTRL 0u
    if waitPowerState state.Bus 1 16 then
        state.PowerState <- SysPowerReady
        Rtw89Ok SysPowerReady
    else
        Rtw89Err (ErrPowerTimeout 1)

/// Step 2: Enable CPU reset release and platform/WCPU clock wrap.
let enableMac (state: Rtw89State) : Rtw89Result<Rtw89PowerState> =
    let funcEn = B_AX_FEN_BBRSTB ||| B_AX_FEN_BB_GLB_RSTN ||| B_AX_FEN_CPUEN
    state.Bus.Write16 R_AX_SYS_FUNC_EN funcEn
    let platEn = B_AX_PLATFORM_EN ||| B_AX_APB_WRAP_EN ||| B_AX_WCPU_EN
    state.Bus.Write32 R_AX_PLATFORM_ENABLE platEn
    if waitPowerState state.Bus 2 16 then
        state.PowerState <- MacEnabled
        Rtw89Ok MacEnabled
    else
        Rtw89Err (ErrPowerTimeout 2)

/// Step 3: Enable DMAC, MAC function block, MPDU processor, and packet buffer.
let enableDmac (state: Rtw89State) : Rtw89Result<Rtw89PowerState> =
    let dmacEn = B_AX_MAC_FUNC_EN ||| B_AX_DMAC_FUNC_EN ||| B_AX_MPDU_PROC_EN ||| B_AX_PKT_BUF_EN
    state.Bus.Write32 R_AX_DMAC_FUNC_EN dmacEn
    if waitPowerState state.Bus 3 16 then
        state.PowerState <- DmacEnabled
        Rtw89Ok DmacEnabled
    else
        Rtw89Err (ErrPowerTimeout 3)

/// Step 4: Enable CMAC TX/RX engines, RMAC, and TMAC.
let enableCmac (state: Rtw89State) : Rtw89Result<Rtw89PowerState> =
    let cmacEn = B_AX_CMAC_EN ||| B_AX_CMAC_TXEN ||| B_AX_CMAC_RXEN ||| B_AX_RMAC_EN ||| B_AX_TMAC_EN
    state.Bus.Write32 R_AX_CMAC_FUNC_EN cmacEn
    if waitPowerState state.Bus 4 16 then
        state.PowerState <- CmacEnabled
        Rtw89Ok CmacEnabled
    else
        Rtw89Err (ErrPowerTimeout 4)

/// Runs the complete RTL8852AE power-on sequence through CmacEnabled.
let powerOn (state: Rtw89State) : Rtw89Result<Rtw89PowerState> =
    match powerOnSys state with
    | Rtw89Err e -> Rtw89Err e
    | Rtw89Ok _ ->
        match enableMac state with
        | Rtw89Err e -> Rtw89Err e
        | Rtw89Ok _ ->
            match enableDmac state with
            | Rtw89Err e -> Rtw89Err e
            | Rtw89Ok _ ->
                enableCmac state

/// Cleanly powers down CMAC/DMAC/platform and re-asserts isolation + HPDN/WLSUS.
let powerOff (state: Rtw89State) : unit =
    state.Bus.Write32 R_AX_CMAC_FUNC_EN 0u
    state.Bus.Write32 R_AX_DMAC_FUNC_EN 0u
    state.Bus.Write32 R_AX_PLATFORM_ENABLE 0u
    state.Bus.Write16 R_AX_SYS_FUNC_EN 0us
    state.Bus.Write32 R_AX_SYS_ISO_CTRL B_AX_ISO_EB2CORE
    state.Bus.Write32 R_AX_SYS_PW_CTRL (B_AX_APDM_HPDN ||| B_AX_AFSM_WLSUS_EN)
    state.PowerState <- readPowerState state.Bus

let isPoweredOn (state: Rtw89State) : bool =
    powerStateCode state.PowerState >= 4

// ============================================================================
// Physical EFUSE read, block decode & MAC / RFE extraction (Linux rtw89 efuse.c)
// ============================================================================

/// Routes R_AX_EFUSE_CTRL accesses to the WiFi OTP bank (the BT core shares the port).
let selectWifiEfuseBank (bus: Rtw89Bus) : bool =
    let cur = bus.Read32 R_AX_EFUSE_CTRL_1
    if (cur &&& B_AX_EF_CELL_SEL_MASK) = 0u then true
    else
        bus.Write32 R_AX_EFUSE_CTRL_1 (cur &&& ~~~B_AX_EF_CELL_SEL_MASK)
        (bus.Read32 R_AX_EFUSE_CTRL_1 &&& B_AX_EF_CELL_SEL_MASK) = 0u

/// Reads one physical OTP byte from the selected bank.
let readEfuseByte (bus: Rtw89Bus) (addr: int) : Rtw89Result<byte> =
    let cmd = (uint32 (addr &&& 0x7FF) <<< B_AX_EF_ADDR_SHIFT) &&& B_AX_EF_ADDR_MASK
    bus.Write32 R_AX_EFUSE_CTRL cmd
    let mutable tries = 0
    let mutable doneFlag = false
    let mutable regVal = 0u
    while not doneFlag && tries < EFUSE_POLL_LIMIT do
        regVal <- bus.Read32 R_AX_EFUSE_CTRL
        if (regVal &&& B_AX_EF_RDY) <> 0u then
            doneFlag <- true
        else
            tries <- tries + 1
    if not doneFlag then
        Rtw89Err (ErrEfuseTimeout addr)
    else
        Rtw89Ok (byte (regVal &&& B_AX_EF_DATA_MASK))

let readEfuseBytes (bus: Rtw89Bus) (startAddr: int) (len: int) : Rtw89Result<byte[]> =
    if len < 0 then Rtw89Err (ErrInvalidLength len)
    else
        let out = Array.zeroCreate<byte> len
        let mutable i = 0
        let mutable err = None
        while i < len && err.IsNone do
            match readEfuseByte bus (startAddr + i) with
            | Rtw89Ok b ->
                out.[i] <- b
                i <- i + 1
            | Rtw89Err e ->
                err <- Some e
        match err with
        | Some e -> Rtw89Err e
        | None -> Rtw89Ok out

let private isValidMac (mac: byte[]) : bool =
    if mac.Length <> 6 then false
    else
        let mutable allZero = true
        let mutable allFf = true
        for i in 0 .. 5 do
            if mac.[i] <> 0uy then allZero <- false
            if mac.[i] <> 0xFFuy then allFf <- false
        let isMulticast = (mac.[0] &&& 0x01uy) <> 0uy
        not allZero && not allFf && not isMulticast

/// Dumps the WiFi bank's physical OTP image. Fails if the chip did not autoload it.
let readPhysicalEfuse (bus: Rtw89Bus) : Rtw89Result<byte[]> =
    if (bus.Read16 R_AX_SYS_WL_EFUSE_CTRL &&& B_AX_AUTOLOAD_SUS) = 0us then
        Rtw89Err ErrEfuseAutoload
    elif not (selectWifiEfuseBank bus) then
        Rtw89Err ErrEfuseBank
    else
        readEfuseBytes bus 0 EFUSE_PHY_SIZE

/// Expands a physical OTP image into the logical map; unprogrammed bytes are 0xFF.
/// After the security-control bytes come packed blocks. Each has a 2-byte header
/// (h1[3:0]:h2[7:4] = 8-byte block index, h2[3:0] = active-low word enables), then
/// only the enabled 16-bit words. An erased header byte ends the image.
/// AX chips have no 1-byte header form, unlike older Realtek parts.
let decodeEfuse (phy: byte[]) : Rtw89Result<byte[]> =
    if phy.Length <> EFUSE_PHY_SIZE then Rtw89Err (ErrInvalidLength phy.Length)
    else
        let limit = EFUSE_PHY_SIZE - EFUSE_SEC_CTRL_SIZE
        let log = Array.zeroCreate<byte> EFUSE_LOG_SIZE
        for i in 0 .. EFUSE_LOG_SIZE - 1 do
            log.[i] <- 0xFFuy
        let mutable p = EFUSE_SEC_CTRL_SIZE
        let mutable fin = false
        let mutable badAt = -1
        while not fin && badAt < 0 && p < limit do
            let h1 = int phy.[p]
            let h2 = int phy.[p + 1]
            if h1 = 0xFF || h2 = 0xFF then
                fin <- true
            else
                let blk = ((h1 &&& 0x0F) <<< 4) ||| (h2 >>> 4)
                p <- p + 2
                for w in 0 .. 3 do
                    if badAt < 0 && (h2 &&& (1 <<< w)) = 0 then
                        let l = blk * 8 + w * 2
                        if p + 2 > limit || l + 2 > EFUSE_LOG_SIZE then
                            badAt <- p
                        else
                            log.[l] <- phy.[p]
                            log.[l + 1] <- phy.[p + 1]
                            p <- p + 2
        if badAt >= 0 then Rtw89Err (ErrEfuseCorrupt badAt)
        else Rtw89Ok log

/// Reads and decodes the EFUSE, caching the permanent MAC address and RFE type.
let readEfuseInfo (state: Rtw89State) : Rtw89Result<Rtw89EfuseInfo> =
    match readPhysicalEfuse state.Bus with
    | Rtw89Err e -> Rtw89Err e
    | Rtw89Ok phy ->
        match decodeEfuse phy with
        | Rtw89Err e -> Rtw89Err e
        | Rtw89Ok log ->
            let mac = Array.zeroCreate<byte> 6
            for i in 0 .. 5 do
                mac.[i] <- log.[EFUSE_LOG_MAC_PCIE + i]
            if not (isValidMac mac) then
                Rtw89Err ErrInvalidMac
            else
                for i in 0 .. 5 do
                    state.MacAddr.[i] <- mac.[i]
                state.HasMacAddr <- true
                state.RfeType <- log.[EFUSE_LOG_RFE_TYPE]
                let info : Rtw89EfuseInfo = { MacAddr = mac; RfeType = state.RfeType }
                Rtw89Ok info

/// Reads the 6-byte permanent MAC address from EFUSE.
let readMacAddress (state: Rtw89State) : Rtw89Result<byte[]> =
    match readEfuseInfo state with
    | Rtw89Err e -> Rtw89Err e
    | Rtw89Ok info -> Rtw89Ok info.MacAddr

// ============================================================================
// Interrupt control helpers
// ============================================================================

let enableInterrupts (state: Rtw89State) (mask00: uint32) (mask01: uint32) : unit =
    state.Bus.Write32 R_AX_PCIE_HIMR00 mask00
    state.Bus.Write32 R_AX_PCIE_HIMR01 mask01

let disableInterrupts (state: Rtw89State) : unit =
    state.Bus.Write32 R_AX_PCIE_HIMR00 0u
    state.Bus.Write32 R_AX_PCIE_HIMR01 0u

let readAndClearHisr00 (state: Rtw89State) : uint32 =
    let s = state.Bus.Read32 R_AX_PCIE_HISR00
    if s <> 0u then state.Bus.Write32 R_AX_PCIE_HISR00 s
    s

let readAndClearHisr01 (state: Rtw89State) : uint32 =
    let s = state.Bus.Read32 R_AX_PCIE_HISR01
    if s <> 0u then state.Bus.Write32 R_AX_PCIE_HISR01 s
    s

// ============================================================================
// AXIDMA BD ring initialization & control
// ============================================================================

let private rtwDmaWmb () : unit =
#if HOST_TEST
    System.Threading.Thread.MemoryBarrier()
#else
    dmaWmb ()
#endif

let private rtwDmaRmb () : unit =
#if HOST_TEST
    System.Threading.Thread.MemoryBarrier()
#else
    dmaRmb ()
#endif

let private writeTxBd (dma: Rtw89DmaOps) (ring: Rtw89Ring) (idx: int) (bufAddr: uint64) (length: int) (opt: uint16) : bool =
    let bd = Array.zeroCreate<byte> RTW89_PCI_TXBD_SIZE
    wrU16 bd 0 (uint16 length)
    wrU16 bd 2 opt
    wrU32 bd 4 (uint32 bufAddr)
    let bdAddr = ring.Desa + uint64 (idx * RTW89_PCI_TXBD_SIZE)
    dma.WritePhys bdAddr bd 0 RTW89_PCI_TXBD_SIZE

let private writeRxBd (dma: Rtw89DmaOps) (ring: Rtw89Ring) (idx: int) (bufAddr: uint64) (bufSize: int) : bool =
    let bd = Array.zeroCreate<byte> RTW89_PCI_RXBD_SIZE
    wrU16 bd 0 (uint16 bufSize)
    wrU16 bd 2 0us
    wrU32 bd 4 (uint32 bufAddr)
    let bdAddr = ring.Desa + uint64 (idx * RTW89_PCI_RXBD_SIZE)
    dma.WritePhys bdAddr bd 0 RTW89_PCI_RXBD_SIZE

let private initTxRingCommon
    (state: Rtw89State)
    (ring: Rtw89Ring)
    (clrBit: uint32)
    (desaL: uint32)
    (desaH: uint32)
    (numReg: uint32)
    (desa: uint64)
    (bufBase: uint64)
    (slotSize: int)
    (num: int) : Rtw89Result<unit> =
    if num < 2 || num > 4096 then Rtw89Err (ErrInvalidRingSize num)
    elif slotSize <= 0 || slotSize > 0xFFFF then Rtw89Err (ErrInvalidLength slotSize)
    else
        state.Bus.Write32 R_AX_TXBD_RWPTR_CLR1 clrBit
        state.Bus.Write32 desaL (uint32 (desa &&& 0xFFFFFFFFUL))
        state.Bus.Write32 desaH (uint32 (desa >>> 32))
        state.Bus.Write16 numReg (uint16 num)
        ring.Desa <- desa
        ring.BufBase <- bufBase
        ring.SlotSize <- slotSize
        ring.Num <- num
        ring.HostIdx <- 0
        ring.CleanIdx <- 0
        ring.RxNext <- 0
        ring.Initialized <- true
        Rtw89Ok ()

let private initRxRingCommon
    (state: Rtw89State)
    (ring: Rtw89Ring)
    (clrBit: uint32)
    (desaL: uint32)
    (desaH: uint32)
    (numReg: uint32)
    (idxReg: uint32)
    (desa: uint64)
    (bufBase: uint64)
    (slotSize: int)
    (num: int) : Rtw89Result<unit> =
    if num < 2 || num > 4096 then Rtw89Err (ErrInvalidRingSize num)
    elif slotSize < RTW89_RX_HDR_TOTAL || slotSize > 0x3FFF then Rtw89Err (ErrInvalidLength slotSize)
    else
        state.Bus.Write32 R_AX_RXBD_RWPTR_CLR clrBit
        state.Bus.Write32 desaL (uint32 (desa &&& 0xFFFFFFFFUL))
        state.Bus.Write32 desaH (uint32 (desa >>> 32))
        state.Bus.Write16 numReg (uint16 num)
        ring.Desa <- desa
        ring.BufBase <- bufBase
        ring.SlotSize <- slotSize
        ring.Num <- num
        ring.HostIdx <- 0
        ring.CleanIdx <- 0
        ring.RxNext <- 0
        let mutable ok = true
        let mutable i = 0
        while ok && i < num do
            let slotAddr = bufBase + uint64 (i * slotSize)
            if slotAddr > 0xFFFFFFFFUL then
                ok <- false
            elif not (writeRxBd state.Dma ring i slotAddr slotSize) then
                ok <- false
            else
                i <- i + 1
        if not ok then
            let lastAddr = bufBase + uint64 (i * slotSize)
            if lastAddr > 0xFFFFFFFFUL then Rtw89Err ErrBadDmaAddr
            else Rtw89Err ErrDmaFailed
        else
            // Post num - 1 descriptors so hw_idx never collides with host_idx when full.
            let postIdx = num - 1
            ring.HostIdx <- postIdx
            ring.Initialized <- true
            rtwDmaWmb ()
            state.Bus.Write32 idxReg (uint32 postIdx)
            Rtw89Ok ()

let initAch0Ring (state: Rtw89State) (desa: uint64) (bufBase: uint64) (slotSize: int) (num: int) : Rtw89Result<unit> =
    initTxRingCommon state state.Ach0 B_AX_CLR_ACH0_IDX R_AX_ACH0_TXBD_DESA_L R_AX_ACH0_TXBD_DESA_H R_AX_ACH0_TXBD_NUM desa bufBase slotSize num

let initCh12Ring (state: Rtw89State) (desa: uint64) (bufBase: uint64) (slotSize: int) (num: int) : Rtw89Result<unit> =
    initTxRingCommon state state.Ch12 B_AX_CLR_CH12_IDX R_AX_CH12_TXBD_DESA_L R_AX_CH12_TXBD_DESA_H R_AX_CH12_TXBD_NUM desa bufBase slotSize num

let initRxqRing (state: Rtw89State) (desa: uint64) (bufBase: uint64) (slotSize: int) (num: int) : Rtw89Result<unit> =
    initRxRingCommon state state.Rxq B_AX_CLR_RXQ_IDX R_AX_RXQ_RXBD_DESA_L R_AX_RXQ_RXBD_DESA_H R_AX_RXQ_RXBD_NUM R_AX_RXQ_RXBD_IDX desa bufBase slotSize num

let initRpqRing (state: Rtw89State) (desa: uint64) (bufBase: uint64) (slotSize: int) (num: int) : Rtw89Result<unit> =
    initRxRingCommon state state.Rpq B_AX_CLR_RPQ_IDX R_AX_RPQ_RXBD_DESA_L R_AX_RPQ_RXBD_DESA_H R_AX_RPQ_RXBD_NUM R_AX_RPQ_RXBD_IDX desa bufBase slotSize num

let enableDma (state: Rtw89State) : unit =
    state.Bus.Write32 R_AX_PCIE_DMA_STOP1 0u
    state.Bus.Write32 R_AX_PCIE_INIT_CFG1 (B_AX_TXHCI_EN ||| B_AX_RXHCI_EN)

let stopDma (state: Rtw89State) : unit =
    let stopMask = B_AX_STOP_ACH0 ||| B_AX_STOP_CH12 ||| B_AX_STOP_RXQ ||| B_AX_STOP_RPQ
    state.Bus.Write32 R_AX_PCIE_DMA_STOP1 stopMask

/// Returns (hostIdx / WP, hwIdx / RP) packed in a TX/RX BD index register.
let readRingPointers (state: Rtw89State) (idxReg: uint32) : int * int =
    let reg = state.Bus.Read32 idxReg
    let hostIdx = int (reg &&& 0xFFFFu)
    let hwIdx = int ((reg >>> 16) &&& 0xFFFFu)
    (hostIdx, hwIdx)

/// Returns the number of descriptors posted and not yet completed by hardware on a TX ring.
let ringPendingCount (ring: Rtw89Ring) : int =
    if not ring.Initialized || ring.Num <= 0 then 0
    elif ring.HostIdx >= ring.CleanIdx then ring.HostIdx - ring.CleanIdx
    else ring.Num - ring.CleanIdx + ring.HostIdx

let isTxRingFull (state: Rtw89State) (ring: Rtw89Ring) (idxReg: uint32) : bool =
    if not ring.Initialized || ring.Num < 2 then true
    else
        let nextHost = (ring.HostIdx + 1) % ring.Num
        let (_, hwIdx) = readRingPointers state idxReg
        nextHost = hwIdx

let resetRing (ring: Rtw89Ring) : unit =
    ring.Desa <- 0UL
    ring.BufBase <- 0UL
    ring.SlotSize <- 0
    ring.Num <- 0
    ring.HostIdx <- 0
    ring.CleanIdx <- 0
    ring.RxNext <- 0
    ring.Initialized <- false

let private clearPendingH2c (state: Rtw89State) : unit =
    state.PendingH2cHead <- 0
    state.PendingH2cCount <- 0
    state.HasC2hSeq <- false
    state.LastC2hSeq <- 0uy

/// Stops DMA engines, clears hardware ring pointers/DESAs/counts, masks and clears IRQs,
/// and resets all software ring and pending-H2C tracking state.
let teardownRings (state: Rtw89State) : unit =
    disableInterrupts state
    stopDma state
    // Poll DMA busy/init state briefly before clearing DESAs so hardware quiesces.
    let mutable poll = 0
    while poll < 64 && (state.Bus.Read32 R_AX_PCIE_INIT_CFG1 &&& (B_AX_TXHCI_EN ||| B_AX_RXHCI_EN)) <> 0u do
        if poll = 0 then state.Bus.Write32 R_AX_PCIE_INIT_CFG1 0u
        poll <- poll + 1
    rtwDmaRmb ()
    state.Bus.Write32 R_AX_TXBD_RWPTR_CLR1 (B_AX_CLR_ACH0_IDX ||| B_AX_CLR_CH12_IDX)
    state.Bus.Write32 R_AX_RXBD_RWPTR_CLR (B_AX_CLR_RXQ_IDX ||| B_AX_CLR_RPQ_IDX)
    state.Bus.Write32 R_AX_ACH0_TXBD_DESA_L 0u
    state.Bus.Write32 R_AX_ACH0_TXBD_DESA_H 0u
    state.Bus.Write32 R_AX_CH12_TXBD_DESA_L 0u
    state.Bus.Write32 R_AX_CH12_TXBD_DESA_H 0u
    state.Bus.Write32 R_AX_RXQ_RXBD_DESA_L 0u
    state.Bus.Write32 R_AX_RXQ_RXBD_DESA_H 0u
    state.Bus.Write32 R_AX_RPQ_RXBD_DESA_L 0u
    state.Bus.Write32 R_AX_RPQ_RXBD_DESA_H 0u
    state.Bus.Write16 R_AX_ACH0_TXBD_NUM 0us
    state.Bus.Write16 R_AX_CH12_TXBD_NUM 0us
    state.Bus.Write16 R_AX_RXQ_RXBD_NUM 0us
    state.Bus.Write16 R_AX_RPQ_RXBD_NUM 0us
    let _ = readAndClearHisr00 state
    let _ = readAndClearHisr01 state
    resetRing state.Ach0
    resetRing state.Ch12
    resetRing state.Rxq
    resetRing state.Rpq
    clearPendingH2c state

/// Cleanly tears down DMA rings and interrupts, then powers down the RTL8852AE.
let shutdown (state: Rtw89State) : unit =
    teardownRings state
    powerOff state
    state.FwdlLastStatus <- FWDL_STS_INITIAL

// ============================================================================
// CH12 FWCMD submission & WCPU firmware download
// ============================================================================

let readFwdlCtrl (bus: Rtw89Bus) : uint32 =
    bus.Read32 R_AX_WCPU_FW_CTRL

let readFwdlStatus (bus: Rtw89Bus) : int =
    int ((bus.Read32 R_AX_WCPU_FW_CTRL &&& B_AX_WCPU_FWDL_STS_MASK) >>> B_AX_WCPU_FWDL_STS_SHIFT)

let isFwdlPathReady (bus: Rtw89Bus) : bool =
    (bus.Read32 R_AX_WCPU_FW_CTRL &&& B_AX_FWDL_PATH_RDY) <> 0u

let isFwReady (bus: Rtw89Bus) : bool =
    let v = bus.Read32 R_AX_WCPU_FW_CTRL
    let sts = int ((v &&& B_AX_WCPU_FWDL_STS_MASK) >>> B_AX_WCPU_FWDL_STS_SHIFT)
    sts = FWDL_STS_WCPU_INIT_RDY && (v &&& B_AX_H2C_PATH_RDY) <> 0u

let isH2cPathReady (bus: Rtw89Bus) : bool =
    (bus.Read32 R_AX_WCPU_FW_CTRL &&& B_AX_H2C_PATH_RDY) <> 0u

let enableFwdl (bus: Rtw89Bus) : unit =
    setBits32 bus R_AX_WCPU_FW_CTRL B_AX_WCPU_FWDL_EN

let private isFwdlErrorStatus (sts: int) : bool =
    sts = FWDL_STS_CHECKSUM_FAIL || sts = FWDL_STS_SECURITY_FAIL || sts = FWDL_STS_CV_NOT_MATCH

/// Polls R_AX_WCPU_FW_CTRL until targetSts and requirePathBit are set, an error status
/// appears, or limit iterations elapse.
let waitFwdlStatus (bus: Rtw89Bus) (targetSts: int) (requirePathBit: uint32) (limit: int) : Rtw89Result<int> =
    let maxTries = if limit <= 0 then 1 else limit
    let mutable i = 0
    let mutable doneFlag = false
    let mutable lastSts = FWDL_STS_INITIAL
    let mutable result = Rtw89Err (ErrFwdlTimeout FWDL_STS_INITIAL)
    while not doneFlag && i < maxTries do
        let v = bus.Read32 R_AX_WCPU_FW_CTRL
        let sts = int ((v &&& B_AX_WCPU_FWDL_STS_MASK) >>> B_AX_WCPU_FWDL_STS_SHIFT)
        lastSts <- sts
        if sts = targetSts && (requirePathBit = 0u || (v &&& requirePathBit) <> 0u) then
            doneFlag <- true
            result <- Rtw89Ok sts
        elif isFwdlErrorStatus sts then
            doneFlag <- true
            result <- Rtw89Err (ErrFwdlFailed sts)
        else
            i <- i + 1
    if doneFlag then result
    else Rtw89Err (ErrFwdlTimeout lastSts)

let private submitTxRingPacket
    (state: Rtw89State)
    (ring: Rtw89Ring)
    (idxReg: uint32)
    (pkt: byte[])
    (offset: int)
    (len: int) : Rtw89Result<int> =
    if not ring.Initialized then Rtw89Err ErrRingNotInit
    elif len < 0 || offset < 0 || offset + len > pkt.Length || len > ring.SlotSize then
        Rtw89Err (ErrInvalidLength len)
    else
        let nextHost = (ring.HostIdx + 1) % ring.Num
        let (_, hwIdx) = readRingPointers state idxReg
        if hwIdx < 0 || hwIdx >= ring.Num then
            Rtw89Err ErrDmaFailed
        elif nextHost = hwIdx then
            Rtw89Err ErrRingFull
        else
            let slot = ring.HostIdx
            let bufAddr = ring.BufBase + uint64 (slot * ring.SlotSize)
            if bufAddr > 0xFFFFFFFFUL then
                Rtw89Err ErrBadDmaAddr
            else
                let writeOk =
                    if len = 0 then true
                    else state.Dma.WritePhys bufAddr pkt offset len
                if not writeOk then
                    Rtw89Err ErrDmaFailed
                elif not (writeTxBd state.Dma ring slot bufAddr len RTW89_PCI_TXBD_OPT_LS) then
                    Rtw89Err ErrDmaFailed
                else
                    rtwDmaWmb ()
                    ring.HostIdx <- nextHost
                    state.Bus.Write32 idxReg (uint32 nextHost)
                    Rtw89Ok slot

/// Submits a raw packet descriptor onto the CH12 FWCMD TX BD ring.
let submitCh12Packet (state: Rtw89State) (pkt: byte[]) : Rtw89Result<int> =
    match submitTxRingPacket state state.Ch12 R_AX_CH12_TXBD_IDX pkt 0 pkt.Length with
    | Rtw89Ok slot ->
        state.Ch12Submitted <- state.Ch12Submitted + 1
        Rtw89Ok slot
    | Rtw89Err e -> Rtw89Err e

let private reapTxRingCompletions (state: Rtw89State) (ring: Rtw89Ring) (idxReg: uint32) : Rtw89Result<int> =
    if not ring.Initialized then
        Rtw89Err ErrRingNotInit
    else
        let reg = state.Bus.Read32 idxReg
        if reg = 0xFFFFFFFFu then
            Rtw89Err ErrDmaFailed
        else
            let hwIdx = int ((reg >>> 16) &&& 0xFFFFu)
            if hwIdx < 0 || hwIdx >= ring.Num then
                Rtw89Err ErrDmaFailed
            else
                rtwDmaRmb ()
                let mutable count = 0
                while ring.CleanIdx <> hwIdx && count < ring.Num do
                    ring.CleanIdx <- (ring.CleanIdx + 1) % ring.Num
                    count <- count + 1
                Rtw89Ok count

/// Reaps completed FWCMD/H2C descriptors on CH12.
let reapCh12Completions (state: Rtw89State) : Rtw89Result<int> =
    match reapTxRingCompletions state state.Ch12 R_AX_CH12_TXBD_IDX with
    | Rtw89Ok n ->
        state.Ch12Completed <- state.Ch12Completed + n
        Rtw89Ok n
    | Rtw89Err e -> Rtw89Err e

let private submitCh12SliceWithRetry (state: Rtw89State) (buf: byte[]) (off: int) (len: int) : Rtw89Result<int> =
    let mutable tries = 0
    let mutable finished = false
    let mutable out = Rtw89Err ErrRingFull
    while not finished && tries < FWDL_POLL_LIMIT do
        match submitTxRingPacket state state.Ch12 R_AX_CH12_TXBD_IDX buf off len with
        | Rtw89Ok slot ->
            state.Ch12Submitted <- state.Ch12Submitted + 1
            finished <- true
            out <- Rtw89Ok slot
        | Rtw89Err ErrRingFull ->
            let _ = reapCh12Completions state
            tries <- tries + 1
        | Rtw89Err e ->
            finished <- true
            out <- Rtw89Err e
    out

/// Submits a firmware header buffer followed by payload chunks over CH12 and
/// polls until WCPU transitions to WcpuFwInitRdy with H2C_PATH_RDY asserted.
let downloadFirmware (state: Rtw89State) (hdr: byte[]) (payload: byte[]) (maxChunkSize: int) : Rtw89Result<unit> =
    if not state.Ch12.Initialized then
        Rtw89Err ErrRingNotInit
    elif hdr.Length < RTW89_FW_HDR_SIZE || hdr.Length > state.Ch12.SlotSize then
        Rtw89Err (ErrInvalidLength hdr.Length)
    else
        let chunkLimit =
            if maxChunkSize <= 0 || maxChunkSize > state.Ch12.SlotSize then state.Ch12.SlotSize
            else maxChunkSize
        state.FwdlAttempts <- state.FwdlAttempts + 1
        enableFwdl state.Bus
        // Wait for boot ROM to advertise WCPU_FWDL_RDY with FWDL_PATH_RDY asserted.
        let mutable readyTries = 0
        let mutable ready = false
        let mutable sts0 = readFwdlStatus state.Bus
        while not ready && readyTries < FWDL_POLL_LIMIT do
            let v = state.Bus.Read32 R_AX_WCPU_FW_CTRL
            sts0 <- int ((v &&& B_AX_WCPU_FWDL_STS_MASK) >>> B_AX_WCPU_FWDL_STS_SHIFT)
            if sts0 = FWDL_STS_WCPU_FWDL_RDY && (v &&& B_AX_FWDL_PATH_RDY) <> 0u then
                ready <- true
            else
                readyTries <- readyTries + 1
        state.FwdlLastStatus <- sts0
        if not ready then
            Rtw89Err (ErrFwNotReady sts0)
        else
            match submitCh12SliceWithRetry state hdr 0 hdr.Length with
            | Rtw89Err e -> Rtw89Err e
            | Rtw89Ok _ ->
                // Abort early if the boot ROM rejected the header immediately.
                let afterHdr = readFwdlStatus state.Bus
                state.FwdlLastStatus <- afterHdr
                if isFwdlErrorStatus afterHdr then
                    Rtw89Err (ErrFwdlFailed afterHdr)
                else
                    let mutable off = 0
                    let mutable err = None
                    while off < payload.Length && err.IsNone do
                        let rem = payload.Length - off
                        let take = if rem < chunkLimit then rem else chunkLimit
                        match submitCh12SliceWithRetry state payload off take with
                        | Rtw89Ok _ ->
                            off <- off + take
                            let midSts = readFwdlStatus state.Bus
                            state.FwdlLastStatus <- midSts
                        | Rtw89Err e ->
                            err <- Some e
                    match err with
                    | Some e -> Rtw89Err e
                    | None ->
                        match waitFwdlStatus state.Bus FWDL_STS_WCPU_INIT_RDY B_AX_H2C_PATH_RDY FWDL_POLL_LIMIT with
                        | Rtw89Ok sts ->
                            state.FwdlLastStatus <- sts
                            clearPendingH2c state
                            Rtw89Ok ()
                        | Rtw89Err (ErrFwdlFailed sts) ->
                            state.FwdlLastStatus <- sts
                            Rtw89Err (ErrFwdlFailed sts)
                        | Rtw89Err (ErrFwdlTimeout sts) ->
                            state.FwdlLastStatus <- sts
                            Rtw89Err (ErrFwdlTimeout sts)
                        | Rtw89Err e ->
                            Rtw89Err e

// ============================================================================
// H2C / C2H ring packets & register mailboxes
// ============================================================================

let buildH2cPacket (category: byte) (cls: byte) (func: byte) (seq: byte) (payload: byte[]) : byte[] =
    let total = RTW89_H2C_HDR_SIZE + payload.Length
    let buf = Array.zeroCreate<byte> total
    buf.[0] <- cls
    buf.[1] <- func
    buf.[2] <- category
    buf.[3] <- seq
    wrU16 buf 4 (uint16 total)
    wrU16 buf 6 0us
    for i in 0 .. payload.Length - 1 do
        buf.[RTW89_H2C_HDR_SIZE + i] <- payload.[i]
    buf

let parseC2hPacket (buf: byte[]) : Rtw89Result<Rtw89C2hPacket> =
    if buf.Length < RTW89_C2H_HDR_SIZE then
        Rtw89Err (ErrBadC2h buf.Length)
    else
        let declared = int (rdU16 buf 4)
        if declared < RTW89_C2H_HDR_SIZE || declared > buf.Length then
            Rtw89Err (ErrBadC2h declared)
        else
            let cls = buf.[0]
            let func = buf.[1]
            let cat = buf.[2]
            let seq = buf.[3]
            let payLen = declared - RTW89_C2H_HDR_SIZE
            let payload = Array.zeroCreate<byte> payLen
            for i in 0 .. payLen - 1 do
                payload.[i] <- buf.[RTW89_C2H_HDR_SIZE + i]
            Rtw89Ok {
                Category = cat
                Class = cls
                Func = func
                Seq = seq
                TotalLen = declared
                Payload = payload
            }

let tryParseC2hPacket (buf: byte[]) : Rtw89C2hPacket option =
    match parseC2hPacket buf with
    | Rtw89Ok pkt -> Some pkt
    | Rtw89Err _ -> None

let isC2hAckOk (pkt: Rtw89C2hPacket) : bool =
    if pkt.Class <> RTW89_MAC_CLASS_FW_ACK then true
    else pkt.Payload.Length > 0 && pkt.Payload.[0] = RTW89_C2H_STATUS_OK

let private recordPendingH2c (state: Rtw89State) (seq: byte) : unit =
    if state.PendingH2cCount < RTW89_PENDING_H2C_CAP then
        let tail = (state.PendingH2cHead + state.PendingH2cCount) % RTW89_PENDING_H2C_CAP
        state.PendingH2cSeqs.[tail] <- seq
        state.PendingH2cCount <- state.PendingH2cCount + 1

let private trackC2hSeq (state: Rtw89State) (seq: byte) : unit =
    state.LastC2hSeq <- seq
    state.HasC2hSeq <- true
    if state.PendingH2cCount > 0 then
        if state.PendingH2cSeqs.[state.PendingH2cHead] = seq then
            state.PendingH2cHead <- (state.PendingH2cHead + 1) % RTW89_PENDING_H2C_CAP
            state.PendingH2cCount <- state.PendingH2cCount - 1
        else
            state.C2hSeqMismatches <- state.C2hSeqMismatches + 1
            // If seq appears deeper in the pending queue, pop up through it to resync.
            let mutable foundAt = -1
            let mutable i = 1
            while i < state.PendingH2cCount && foundAt < 0 do
                let idx = (state.PendingH2cHead + i) % RTW89_PENDING_H2C_CAP
                if state.PendingH2cSeqs.[idx] = seq then
                    foundAt <- i
                else
                    i <- i + 1
            if foundAt >= 0 then
                let drop = foundAt + 1
                state.PendingH2cHead <- (state.PendingH2cHead + drop) % RTW89_PENDING_H2C_CAP
                state.PendingH2cCount <- state.PendingH2cCount - drop

/// Encodes and submits an H2C command over the CH12 FWCMD ring.
let sendH2cCmd (state: Rtw89State) (category: byte) (cls: byte) (func: byte) (payload: byte[]) : Rtw89Result<byte> =
    if not (isFwReady state.Bus) then
        Rtw89Err ErrH2cNotReady
    elif payload.Length > RTW89_MAX_H2C_PAYLOAD then
        Rtw89Err (ErrInvalidLength payload.Length)
    else
        let seq = state.NextH2cSeq
        let pkt = buildH2cPacket category cls func seq payload
        match submitCh12Packet state pkt with
        | Rtw89Ok _ ->
            recordPendingH2c state seq
            state.NextH2cSeq <- seq + 1uy
            Rtw89Ok seq
        | Rtw89Err e -> Rtw89Err e

/// Writes a 4-dword H2C command into the MAC register mailbox and triggers WCPU.
let writeH2cMailbox (state: Rtw89State) (d0: uint32) (d1: uint32) (d2: uint32) (d3: uint32) : unit =
    state.Bus.Write32 R_AX_H2CREG_DATA0 d0
    state.Bus.Write32 R_AX_H2CREG_DATA1 d1
    state.Bus.Write32 R_AX_H2CREG_DATA2 d2
    state.Bus.Write32 R_AX_H2CREG_DATA3 d3
    state.Bus.Write32 R_AX_H2CREG_CTRL B_AX_H2CREG_TRIGGER

/// Polls and acknowledges the C2H register mailbox. Returns None if not ready.
let readC2hMailbox (state: Rtw89State) : (uint32 * uint32 * uint32 * uint32) option =
    if (state.Bus.Read32 R_AX_C2HREG_CTRL &&& B_AX_C2HREG_TRIGGER) = 0u then
        None
    else
        let d0 = state.Bus.Read32 R_AX_C2HREG_DATA0
        let d1 = state.Bus.Read32 R_AX_C2HREG_DATA1
        let d2 = state.Bus.Read32 R_AX_C2HREG_DATA2
        let d3 = state.Bus.Read32 R_AX_C2HREG_DATA3
        state.Bus.Write32 R_AX_C2HREG_CTRL B_AX_C2HREG_TRIGGER
        Some (d0, d1, d2, d3)

// ============================================================================
// Data TX / RX BD submission & completion reaping
// ============================================================================

/// Submits a frame onto the ACH0 TX BD ring.
let submitTxFrame (state: Rtw89State) (frame: byte[]) : Rtw89Result<int> =
    match submitTxRingPacket state state.Ach0 R_AX_ACH0_TXBD_IDX frame 0 frame.Length with
    | Rtw89Ok slot ->
        state.TxSubmitted <- state.TxSubmitted + 1
        Rtw89Ok slot
    | Rtw89Err e -> Rtw89Err e

/// Reaps completed TX descriptors on ACH0.
let reapTxCompletions (state: Rtw89State) : Rtw89Result<int> =
    match reapTxRingCompletions state state.Ach0 R_AX_ACH0_TXBD_IDX with
    | Rtw89Ok n ->
        state.TxCompleted <- state.TxCompleted + n
        Rtw89Ok n
    | Rtw89Err e -> Rtw89Err e

/// Reaps one completed buffer from RXQ or RPQ, validating rxbd_info and short RXD.
/// Re-posts the consumed BD slot immediately by advancing host_idx.
/// On ErrBadRxDesc the slot is recycled so a single corrupt descriptor cannot wedge the ring.
let private reapRxRingPacket
    (state: Rtw89State)
    (ring: Rtw89Ring)
    (idxReg: uint32)
    (expectedPktType: int) : Rtw89Result<byte[] option> =
    if not ring.Initialized then
        Rtw89Err ErrRingNotInit
    else
        let reg = state.Bus.Read32 idxReg
        if reg = 0xFFFFFFFFu then
            Rtw89Err ErrDmaFailed
        else
        let hwIdx = int ((reg >>> 16) &&& 0xFFFFu)
        if hwIdx < 0 || hwIdx >= ring.Num then
            Rtw89Err ErrDmaFailed
        elif ring.RxNext = hwIdx then
            Rtw89Ok None
        else
            rtwDmaRmb ()
            let slot = ring.RxNext
            let bufAddr = ring.BufBase + uint64 (slot * ring.SlotSize)
            let hdrBuf = Array.zeroCreate<byte> RTW89_RX_HDR_TOTAL
            if not (state.Dma.ReadPhys bufAddr hdrBuf 0 RTW89_RX_HDR_TOTAL) then
                Rtw89Err ErrDmaFailed
            else
                let infoVal = rdU32 hdrBuf 0
                let fs = (infoVal &&& (uint32 RTW89_PCI_RXBD_FS <<< 16)) <> 0u
                let ls = (infoVal &&& (uint32 RTW89_PCI_RXBD_LS <<< 16)) <> 0u
                let bdPktLen = int (infoVal &&& 0x3FFFu)
                let rxd0 = rdU32 hdrBuf RTW89_RXBD_INFO_SIZE
                let payloadLen = int (rxd0 &&& 0x3FFFu)
                let pktType = int ((rxd0 >>> 24) &&& 0xFu)
                let valid =
                    fs && ls
                    && bdPktLen >= RTW89_RXD_SHORT_SIZE + payloadLen
                    && RTW89_RX_HDR_TOTAL + payloadLen <= ring.SlotSize
                    && pktType = expectedPktType
                if not valid then
                    let newHost = (ring.HostIdx + 1) % ring.Num
                    let repostAddr = ring.BufBase + uint64 (ring.HostIdx * ring.SlotSize)
                    if writeRxBd state.Dma ring ring.HostIdx repostAddr ring.SlotSize then
                        rtwDmaWmb ()
                        ring.RxNext <- (slot + 1) % ring.Num
                        ring.HostIdx <- newHost
                        state.Bus.Write32 idxReg (uint32 newHost)
                    Rtw89Err ErrBadRxDesc
                else
                    let payload = Array.zeroCreate<byte> payloadLen
                    let payOk =
                        if payloadLen = 0 then true
                        else state.Dma.ReadPhys (bufAddr + uint64 RTW89_RX_HDR_TOTAL) payload 0 payloadLen
                    if not payOk then
                        Rtw89Err ErrDmaFailed
                    else
                        // Re-post consumed BD slot first; only advance indices if DMA write succeeds.
                        let newHost = (ring.HostIdx + 1) % ring.Num
                        let repostAddr = ring.BufBase + uint64 (ring.HostIdx * ring.SlotSize)
                        if not (writeRxBd state.Dma ring ring.HostIdx repostAddr ring.SlotSize) then
                            Rtw89Err ErrDmaFailed
                        else
                            rtwDmaWmb ()
                            ring.RxNext <- (slot + 1) % ring.Num
                            ring.HostIdx <- newHost
                            state.Bus.Write32 idxReg (uint32 newHost)
                            Rtw89Ok (Some payload)

/// Reaps one completed data frame from RXQ (if available).
let reapRxFrame (state: Rtw89State) : Rtw89Result<byte[] option> =
    match reapRxRingPacket state state.Rxq R_AX_RXQ_RXBD_IDX RTW89_PKT_TYPE_WIFI with
    | Rtw89Ok (Some frame) ->
        state.RxReceived <- state.RxReceived + 1
        Rtw89Ok (Some frame)
    | Rtw89Ok None -> Rtw89Ok None
    | Rtw89Err e ->
        state.RxErrors <- state.RxErrors + 1
        Rtw89Err e

/// Reaps and parses one completed C2H packet from RPQ (if available).
let reapC2h (state: Rtw89State) : Rtw89Result<Rtw89C2hPacket option> =
    match reapRxRingPacket state state.Rpq R_AX_RPQ_RXBD_IDX RTW89_PKT_TYPE_C2H with
    | Rtw89Ok (Some raw) ->
        match parseC2hPacket raw with
        | Rtw89Ok pkt ->
            trackC2hSeq state pkt.Seq
            state.C2hReceived <- state.C2hReceived + 1
            Rtw89Ok (Some pkt)
        | Rtw89Err e ->
            state.C2hErrors <- state.C2hErrors + 1
            Rtw89Err e
    | Rtw89Ok None -> Rtw89Ok None
    | Rtw89Err e ->
        state.C2hErrors <- state.C2hErrors + 1
        Rtw89Err e

/// Submits an H2C command over CH12 and polls RPQ until the matching sequence C2H arrives.
/// Returns ErrC2hStatus if an FW_ACK reports a non-zero status byte, or ErrH2cTimeout on expiry.
let sendH2cAndWait
    (state: Rtw89State)
    (category: byte)
    (cls: byte)
    (func: byte)
    (payload: byte[])
    (pollLimit: int) : Rtw89Result<Rtw89C2hPacket> =
    match sendH2cCmd state category cls func payload with
    | Rtw89Err e -> Rtw89Err e
    | Rtw89Ok seq ->
        let maxTries = if pollLimit <= 0 then 1 else pollLimit
        let mutable tries = 0
        let mutable finished = false
        let mutable out = Rtw89Err (ErrH2cTimeout seq)
        while not finished && tries < maxTries do
            match reapC2h state with
            | Rtw89Ok (Some pkt) ->
                if pkt.Seq = seq then
                    finished <- true
                    if pkt.Class = RTW89_MAC_CLASS_FW_ACK && not (isC2hAckOk pkt) then
                        let status = if pkt.Payload.Length > 0 then pkt.Payload.[0] else 0xFFuy
                        state.C2hErrors <- state.C2hErrors + 1
                        out <- Rtw89Err (ErrC2hStatus status)
                    else
                        out <- Rtw89Ok pkt
                else
                    tries <- tries + 1
            | Rtw89Ok None ->
                tries <- tries + 1
            | Rtw89Err e ->
                finished <- true
                out <- Rtw89Err e
        out

// ============================================================================
// IEEE 802.11 beacon/scan parsing & data frame helpers
// ============================================================================

/// Returns true if the 802.11 frame header represents a Data frame.
let isDataFrame (frame: byte[]) : bool =
    if frame.Length < 24 then false
    else (rdU16 frame 0 &&& RTW89_FRAME_TYPE_MASK) = RTW89_FRAME_TYPE_DATA

/// Parses an IEEE 802.11 Beacon or Probe Response frame (BSSID, SSID, DS channel).
let tryParseBeacon (frame: byte[]) : Rtw89BeaconInfo option =
    if frame.Length < 36 then None
    else
        let fc = rdU16 frame 0
        let isMgmt = (fc &&& RTW89_FRAME_TYPE_MASK) = RTW89_FRAME_TYPE_MGMT
        let sub = fc &&& RTW89_MGMT_SUBTYPE_MASK
        if not isMgmt || (sub <> RTW89_MGMT_SUBTYPE_BEACON && sub <> RTW89_MGMT_SUBTYPE_PROBE_RESP) then
            None
        else
            let bssid = Array.zeroCreate<byte> 6
            for i in 0 .. 5 do
                bssid.[i] <- frame.[16 + i]
            let beaconInterval = rdU16 frame 32
            let capInfo = rdU16 frame 34
            let mutable off = 36
            let mutable ssid = Array.zeroCreate<byte> 0
            let mutable channel = 0
            let mutable ok = true
            while ok && off + 2 <= frame.Length do
                let tag = frame.[off]
                let len = int frame.[off + 1]
                if off + 2 + len > frame.Length then
                    ok <- false
                else
                    if tag = RTW89_IE_SSID then
                        let s = Array.zeroCreate<byte> len
                        for i in 0 .. len - 1 do
                            s.[i] <- frame.[off + 2 + i]
                        ssid <- s
                    elif tag = RTW89_IE_DS_PARAMS && len = 1 then
                        channel <- int frame.[off + 2]
                    off <- off + 2 + len
            if not ok then None
            else
                Some {
                    Bssid = bssid
                    Ssid = ssid
                    Channel = channel
                    BeaconInterval = beaconInterval
                    CapInfo = capInfo
                }

/// Submits a SCAN H2C command and waits for the firmware ACK.
let requestScan (state: Rtw89State) (channelCount: byte) (pollLimit: int) : Rtw89Result<byte> =
    match sendH2cAndWait state RTW89_H2C_CAT_MAC RTW89_MAC_CLASS_CFG RTW89_MAC_FUNC_SCAN [| channelCount |] pollLimit with
    | Rtw89Err e -> Rtw89Err e
    | Rtw89Ok pkt ->
        if pkt.Payload.Length >= 2 then Rtw89Ok pkt.Payload.[1]
        else Rtw89Ok 0uy

/// Drains up to maxFrames from RXQ and returns all valid Beacon/ProbeResp entries parsed.
let drainScanBeacons (state: Rtw89State) (maxFrames: int) : Rtw89Result<Rtw89BeaconInfo[]> =
    if maxFrames <= 0 then Rtw89Ok (Array.zeroCreate<Rtw89BeaconInfo> 0)
    else
        let tmp = Array.zeroCreate<Rtw89BeaconInfo> maxFrames
        let mutable count = 0
        let mutable seen = 0
        let mutable err = None
        let mutable more = true
        while more && seen < maxFrames && err.IsNone do
            match reapRxFrame state with
            | Rtw89Ok (Some frame) ->
                seen <- seen + 1
                match tryParseBeacon frame with
                | Some info ->
                    tmp.[count] <- info
                    count <- count + 1
                | None -> ()
            | Rtw89Ok None ->
                more <- false
            | Rtw89Err e ->
                err <- Some e
        match err with
        | Some e -> Rtw89Err e
        | None ->
            let out = Array.zeroCreate<Rtw89BeaconInfo> count
            for i in 0 .. count - 1 do
                out.[i] <- tmp.[i]
            Rtw89Ok out
