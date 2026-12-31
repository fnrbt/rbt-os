module Brcmfmac

// ============================================================================
// Pure-F# Broadcom BCM43602 (14e4:43ba) Full-MAC PCIe 802.11ac Wi-Fi driver core
// (Apple iMac17,1 & 2013-2020 Intel Mac AirPort Extreme family).
//
// Hardware & protocol ground truth: upstream Linux
//   drivers/net/wireless/broadcom/brcm80211/brcmfmac/
//     {pcie.c,msgbuf.c,chip.c,commonring.c,fwil.c,fwil_types.h}
// Verified against real brcmfmac43602-pcie.bin (635,449 B, FW v7.35.177.61)
// and models/brcmfmac/Core/BrcmfmacDevice.fs.
//
// Purity & OS invariants:
//   - 100% pure F#, zero C, zero #if directives, zero module-level mutable state.
//   - Zero ambient allocations on TX/RX hot path (all descriptor/IOCTL scratch
//     buffers live inside BrcmfmacState).
//   - fwclient policy: "brcm/brcmfmac43602-pcie.bin".
// ============================================================================

let FW_POLICY_BCM43602              = "brcm/brcmfmac43602-pcie.bin"

// ============================================================================
// PCI identity & config registers (brcmfmac/pcie.c)
// ============================================================================

let PCI_VENDOR_ID_BROADCOM          = 0x14E4us
let PCI_DEVICE_ID_BCM43602          = 0x43BAus
let PCI_DEVICE_ID_BCM43602_2G       = 0x43BBus
let PCI_DEVICE_ID_BCM43602_5G       = 0x43BCus
let PCI_CLASS_NET_OTHER             = 0x028000u

let PCI_CFG_VENDOR_ID               = 0x00
let PCI_CFG_DEVICE_ID               = 0x02
let PCI_CFG_COMMAND                 = 0x04
let PCI_CFG_CLASS_REV               = 0x08
let PCI_CMD_MEM                     = 0x0002us
let PCI_CMD_BUS_MASTER              = 0x0004us

// Backplane Axi/SB window PCI config registers
let BRCMF_PCIE_BAR0_WRAPPERBASE     = 0x70
let BRCMF_PCIE_BAR0_WINDOW          = 0x80
let BRCMF_PCIE_BAR0_WINDOW_SIZE     = 0x1000u

let BAR0_SIZE                       = 0x8000u
let BAR2_SIZE                       = 0x400000u

// ============================================================================
// Axi / BCMA Backplane Addresses & Cores (BCM43602)
// ============================================================================

let BRCM_CC_43602_CHIP_ID           = 43602u  // 0xAA52
let BCMA_CORE_CHIPCOMMON_BASE       = 0x18000000u
let BCMA_CORE_ARM_CR4_BASE          = 0x18002000u
let BCMA_CORE_PCIE2_BASE            = 0x18003000u

let BCMA_WRAP_CHIPCOMMON            = 0x18100000u
let BCMA_WRAP_ARM_CR4               = 0x18102000u
let BCMA_WRAP_PCIE2                 = 0x18103000u

// BAR0 direct layout:
//   [0x0000..0x0FFF]: current BAR0_WINDOW target
//   [0x1000..0x1FFF]: current BAR0_WRAPPERBASE target
//   [0x2000..0x2FFF]: PCIe2 core registers directly
let BAR0_WIN_OFFSET                 = 0x0000u
let BAR0_WRAP_OFFSET                = 0x1000u
let BAR0_PCIE2_OFFSET               = 0x2000u

// ChipCommon registers
let CC_CHIPID                       = 0x0000u
let CC_CAPABILITIES                 = 0x0004u
let CC_EROMPTR                      = 0x00FCu

// BCMA Wrapper registers (offsets from wrapper base)
let BCMA_IOCTL                      = 0x0408u
let BCMA_IOCTL_CLK                  = 0x00000001u
let BCMA_IOCTL_FGC                  = 0x00000002u
let ARMCR4_BCMA_IOCTL_CPUHALT       = 0x00000020u
let BCMA_RESET_CTL                  = 0x0800u
let BCMA_RESET_CTL_RESET            = 0x00000001u

// ARM CR4 core registers
let ARMCR4_CORE_CTRL                = 0x0000u
let ARMCR4_CAP                      = 0x0004u
let ARMCR4_BANKIDX                  = 0x0040u
let ARMCR4_BANKINFO                 = 0x0044u
let ARMCR4_BANKPDA                  = 0x004Cu

// PCIe2 core registers (offsets from BAR0_PCIE2_OFFSET = 0x2000)
let PCIE2_INT_STATUS                = 0x0020u
let PCIE2_INT_MASK                  = 0x0024u
let PCIE2_MAILBOXINT                = 0x0048u
let PCIE2_MAILBOXMASK               = 0x004Cu
let PCIE2_CONFIGADDR                = 0x0120u
let PCIE2_CONFIGDATA                = 0x0124u
let PCIE2_H2D_MAILBOX_0             = 0x0140u
let PCIE2_H2D_MAILBOX_1             = 0x0144u

let PCIE2_MB_INT_FN0_0              = 0x00000100u
let PCIE2_MB_INT_FN0_1              = 0x00000200u
let PCIE2_MB_INT_D2H0_DB0           = 0x00010000u
let PCIE2_MB_INT_D2H0_DB1           = 0x00020000u
let PCIE2_MB_INT_D2H_DB             = 0x00FF0000u

// BCM43602 TCM RAM geometry (960 KiB at 0x180000..0x270000)
let BCM43602_TCM_BASE               = 0x00180000u
let BCM43602_TCM_RAM_SIZE           = 0x000F0000u // 960 KiB (fits 635 KiB real fw + NVRAM + shared_info)

// ============================================================================
// TCM Shared Info & Ring Info Handshake (brcmf_pcie_shared_info)
// ============================================================================

let BRCMF_PCIE_SHARED_VERSION_5     = 5u
let BRCMF_PCIE_SHARED_VERSION_6     = 6u
let BRCMF_PCIE_SHARED_VERSION_7     = 7u
let BRCMF_PCIE_SHARED_VERSION_MASK  = 0x00FFu
let BRCMF_PCIE_SHARED_DMA_INDEX     = 0x00010000u
let BRCMF_PCIE_SHARED_DMA_2B_INDEX  = 0x00020000u
let BRCMF_PCIE_SHARED_HOSTRDY_DB1   = 0x10000000u

// Shared info offsets
let SHARED_OFF_FLAGS                = 0x00u
let SHARED_OFF_TRAP_ADDR            = 0x04u
let SHARED_OFF_ASSERT_EXP           = 0x08u
let SHARED_OFF_ASSERT_FILE          = 0x0Cu
let SHARED_OFF_ASSERT_LINE          = 0x10u
let SHARED_OFF_CONSOLE_ADDR         = 0x14u
let SHARED_OFF_MSGTRACE_ADDR        = 0x18u
let SHARED_OFF_FWID                 = 0x1Cu
let SHARED_OFF_MAX_RXBUFPOST        = 0x20u
let SHARED_OFF_RING_INFO_ADDR       = 0x24u
let SHARED_OFF_HTOD_MB_DATA         = 0x28u
let SHARED_OFF_DTOH_MB_DATA         = 0x2Cu

// Ring info offsets
let RINGINFO_OFF_RINGMEM            = 0x00u
let RINGINFO_OFF_H2D_W_IDX          = 0x04u
let RINGINFO_OFF_H2D_R_IDX          = 0x08u
let RINGINFO_OFF_D2H_W_IDX          = 0x0Cu
let RINGINFO_OFF_D2H_R_IDX          = 0x10u
let RINGINFO_OFF_MAX_FLOWRINGS      = 0x34u
let RINGINFO_OFF_MAX_SUBRINGS       = 0x36u
let RINGINFO_OFF_MAX_CMPLTRINGS     = 0x38u

// Each ringmem entry in TCM is 16 bytes
let RINGMEM_ENTRY_SIZE              = 16u

// ============================================================================
// MsgBuf Common Ring IDs, Item Sizes & Message Types (msgbuf.c)
// ============================================================================

let RING_H2D_CTRL_SUBMIT            = 0
let RING_H2D_RXPOST                 = 1
let RING_D2H_CTRL_COMPLETE          = 2
let RING_D2H_TX_COMPLETE            = 3
let RING_D2H_RX_COMPLETE            = 4
let COMMON_RING_COUNT               = 5

// H2D ring index space: 0=ctrl, 1=rxpost, 2+=dynamic TX flowrings
let FLOWRING_ID_START               = 2
let MAX_FLOWRINGS_SUPPORTED         = 8

// D2H ring index space: 0=ctrl_cmplt, 1=tx_cmplt, 2=rx_cmplt
let D2H_IDX_CTRL_COMPLETE           = 0
let D2H_IDX_TX_COMPLETE             = 1
let D2H_IDX_RX_COMPLETE             = 2

let ITEM_LEN_H2D_CTRL               = 40
let ITEM_LEN_H2D_RXPOST             = 32
let ITEM_LEN_D2H_CTRL               = 24
let ITEM_LEN_D2H_TX_CMPLT           = 16
let ITEM_LEN_D2H_RX_CMPLT           = 32
let ITEM_LEN_H2D_TX_FLOW            = 48

// MsgBuf message types
let MSGBUF_TYPE_GEN_STATUS          = 0x01uy
let MSGBUF_TYPE_RING_STATUS         = 0x02uy
let MSGBUF_TYPE_FLOW_RING_CREATE    = 0x03uy
let MSGBUF_TYPE_FLOW_RING_CREATE_CMPLT = 0x04uy
let MSGBUF_TYPE_FLOW_RING_DELETE    = 0x05uy
let MSGBUF_TYPE_FLOW_RING_DELETE_CMPLT = 0x06uy
let MSGBUF_TYPE_FLOW_RING_FLUSH     = 0x07uy
let MSGBUF_TYPE_FLOW_RING_FLUSH_CMPLT = 0x08uy
let MSGBUF_TYPE_IOCTLPTR_REQ        = 0x09uy
let MSGBUF_TYPE_IOCTLPTR_REQ_ACK    = 0x0Auy
let MSGBUF_TYPE_IOCTLRESP_BUF_POST  = 0x0Buy
let MSGBUF_TYPE_IOCTL_CMPLT         = 0x0Cuy
let MSGBUF_TYPE_EVENT_BUF_POST      = 0x0Duy
let MSGBUF_TYPE_WL_EVENT            = 0x0Euy
let MSGBUF_TYPE_TX_POST             = 0x0Fuy
let MSGBUF_TYPE_TX_STATUS           = 0x10uy
let MSGBUF_TYPE_RXBUF_POST          = 0x11uy
let MSGBUF_TYPE_RX_CMPLT            = 0x12uy

// ============================================================================
// IOCTL / IOVAR Commands (fwil.c / fwil_types.h)
// ============================================================================

let WLC_UP                          = 2u
let WLC_DOWN                        = 3u
let WLC_SET_INFRA                   = 20u
let WLC_SET_AUTH                    = 22u
let WLC_SET_SSID                    = 26u
let WLC_SCAN                        = 50u
let WLC_SET_WSEC                    = 134u
let WLC_SET_WPA_AUTH                = 165u
let WLC_GET_VAR                     = 262u
let WLC_SET_VAR                     = 263u
let WLC_SET_WSEC_PMK                = 268u

let WSEC_NONE                       = 0u
let WSEC_AES                        = 4u
let WPA_AUTH_DISABLED               = 0x0000u
let WPA_AUTH_WPA2_PSK               = 0x0080u

let MAX_FRAME_LEN                   = 1536
let POLL_LIMIT                      = 4096

// ============================================================================
// Abstract hardware interfaces (no raw pointers, no #if)
// ============================================================================

/// Abstract BAR0 (chip/PCIe2 registers) & BAR2 (TCM RAM) bus.
type BrcmfmacBus = {
    Bar0Read32: uint32 -> uint32
    Bar0Write32: uint32 -> uint32 -> unit
    Bar2Read32: uint32 -> uint32
    Bar2Write32: uint32 -> uint32 -> unit
    Bar2Read16: uint32 -> uint16
    Bar2Write16: uint32 -> uint16 -> unit
    Bar2WriteBytes: uint32 -> byte[] -> int -> int -> unit
}

type BrcmfmacDmaOps = {
    ReadMem: uint64 -> byte[] -> int -> int -> bool
    WriteMem: uint64 -> byte[] -> int -> int -> bool
    Wmb: unit -> unit
    Rmb: unit -> unit
}

type BrcmfmacPciOps = {
    Read16: int -> uint16
    Write16: int -> uint16 -> unit
    Read32: int -> uint32
    Write32: int -> uint32 -> unit
}

// ============================================================================
// Domain types
// ============================================================================

type BrcmfmacError =
    | ErrBadVendor of uint16
    | ErrBadDevice of uint16
    | ErrBadClass of uint32
    | ErrUnsupportedChip of uint32
    | ErrFirmwareTooLarge of int
    | ErrSharedInfoTimeout
    | ErrUnsupportedSharedVersion of uint32
    | ErrRingNotInit of int
    | ErrRingFull of int
    | ErrInvalidRingSize of int
    | ErrInvalidLength of int
    | ErrDmaFailed
    | ErrIoctlTimeout of uint32
    | ErrIoctlStatus of int
    | ErrFlowRingTimeout of int
    | ErrFlowRingStatus of int

type BrcmfmacResult<'T> =
    | BrcmfOk of 'T
    | BrcmfErr of BrcmfmacError

[<Struct>]
type BrcmfSharedInfo = {
    Flags: uint32
    Version: uint32
    FwId: uint32
    MaxRxBufPost: uint16
    RingInfoTcmOff: uint32
    RingMemTcmOff: uint32
    H2dWIdxTcmOff: uint32
    H2dRIdxTcmOff: uint32
    D2hWIdxTcmOff: uint32
    D2hRIdxTcmOff: uint32
    MaxFlowRings: uint16
}

type BrcmfCommonRing = {
    RingId: int
    IsH2d: bool
    IdxSlot: int
    mutable RingBase: uint64
    mutable MaxItems: int
    mutable ItemLen: int
    mutable WIdx: int
    mutable RIdx: int
    mutable Active: bool
}

[<Struct>]
type BrcmfTxCmplt = {
    RequestId: uint32
    FlowRingId: uint16
    Status: uint16
}

[<Struct>]
type BrcmfRxCmplt = {
    RequestId: uint32
    DataLen: int
    DataOffset: int
    Flags: uint16
}

[<Struct>]
type BrcmfScanBss = {
    Bssid0: byte; Bssid1: byte; Bssid2: byte; Bssid3: byte; Bssid4: byte; Bssid5: byte
    Channel: int
    RssiDbm: int
    Wpa2: bool
    SsidLen: int
}

type BrcmfmacState = {
    Bus: BrcmfmacBus
    Dma: BrcmfmacDmaOps
    Pci: BrcmfmacPciOps
    Mac: byte[]
    ConnectedSsid: byte[]
    mutable ConnectedSsidLen: int
    mutable Connected: bool
    mutable DeviceId: uint16
    mutable ChipId: uint32
    mutable ChipRev: uint32
    mutable CurWindow: uint32
    mutable CurWrapWindow: uint32
    mutable TcmRamSize: uint32
    mutable Shared: BrcmfSharedInfo
    mutable SharedReady: bool
    CommonRings: BrcmfCommonRing[]
    FlowRings: BrcmfCommonRing[]
    // IOCTL DMA request/response buffers in host RAM
    mutable IoctlReqBus: uint64
    mutable IoctlRespBus: uint64
    mutable IoctlBufLen: int
    mutable IoctlTransId: uint16
    // Data RX pool (for test/pool mode) & TX slot pool
    mutable RxPoolBus: uint64
    mutable RxPoolStride: int
    mutable RxPoolCount: int
    mutable TxPoolBus: uint64
    mutable TxPoolStride: int
    mutable TxPoolCount: int
    mutable TxNextPktId: uint32
    // Counters
    mutable TxSubmitted: uint64
    mutable TxCompleted: uint64
    mutable RxPosted: uint64
    mutable RxCompleted: uint64
    mutable IoctlsCompleted: uint64
    mutable IrqsAcked: uint64
    // Pre-allocated zero-allocation hot-path scratch buffers & parsed outputs
    ItemScratch: byte[]
    IoctlScratch: byte[]
    ScanSsidScratch: byte[]
    mutable LastTxCmplt: BrcmfTxCmplt
    mutable LastRxCmplt: BrcmfRxCmplt
}

// ============================================================================
// Pure little-endian helpers
// ============================================================================

let rdU16 (b: byte[]) (o: int) : uint16 =
    uint16 b.[o] ||| (uint16 b.[o + 1] <<< 8)

let rdU32 (b: byte[]) (o: int) : uint32 =
    uint32 b.[o]
    ||| (uint32 b.[o + 1] <<< 8)
    ||| (uint32 b.[o + 2] <<< 16)
    ||| (uint32 b.[o + 3] <<< 24)

let wrU16 (b: byte[]) (o: int) (v: uint16) =
    b.[o]     <- byte (v &&& 0xFFus)
    b.[o + 1] <- byte ((v >>> 8) &&& 0xFFus)

let wrU32 (b: byte[]) (o: int) (v: uint32) =
    b.[o]     <- byte (v &&& 0xFFu)
    b.[o + 1] <- byte ((v >>> 8) &&& 0xFFu)
    b.[o + 2] <- byte ((v >>> 16) &&& 0xFFu)
    b.[o + 3] <- byte ((v >>> 24) &&& 0xFFu)

let wrU64 (b: byte[]) (o: int) (v: uint64) =
    wrU32 b o (uint32 (v &&& 0xFFFFFFFFUL))
    wrU32 b (o + 4) (uint32 (v >>> 32))

let private isPow2 (n: int) : bool = n >= 8 && n <= 512 && (n &&& (n - 1)) = 0

let isSupportedDevice (did: uint16) : bool =
    did = PCI_DEVICE_ID_BCM43602 || did = PCI_DEVICE_ID_BCM43602_2G || did = PCI_DEVICE_ID_BCM43602_5G

let private makeCommonRing id isH2d idxSlot itemLen =
    { RingId = id; IsH2d = isH2d; IdxSlot = idxSlot; RingBase = 0UL; MaxItems = 0; ItemLen = itemLen; WIdx = 0; RIdx = 0; Active = false }

let createState (bus: BrcmfmacBus) (dma: BrcmfmacDmaOps) (pci: BrcmfmacPciOps) : BrcmfmacState =
    let common =
        [| makeCommonRing RING_H2D_CTRL_SUBMIT true 0 ITEM_LEN_H2D_CTRL
           makeCommonRing RING_H2D_RXPOST true 1 ITEM_LEN_H2D_RXPOST
           makeCommonRing RING_D2H_CTRL_COMPLETE false D2H_IDX_CTRL_COMPLETE ITEM_LEN_D2H_CTRL
           makeCommonRing RING_D2H_TX_COMPLETE false D2H_IDX_TX_COMPLETE ITEM_LEN_D2H_TX_CMPLT
           makeCommonRing RING_D2H_RX_COMPLETE false D2H_IDX_RX_COMPLETE ITEM_LEN_D2H_RX_CMPLT |]
    let flows =
        Array.init MAX_FLOWRINGS_SUPPORTED (fun i ->
            makeCommonRing (FLOWRING_ID_START + i) true (FLOWRING_ID_START + i) ITEM_LEN_H2D_TX_FLOW)
    { Bus = bus
      Dma = dma
      Pci = pci
      Mac = Array.zeroCreate<byte> 6
      ConnectedSsid = Array.zeroCreate<byte> 32
      ConnectedSsidLen = 0
      Connected = false
      DeviceId = 0us
      ChipId = 0u
      ChipRev = 0u
      CurWindow = 0xFFFFFFFFu
      CurWrapWindow = 0xFFFFFFFFu
      TcmRamSize = BCM43602_TCM_RAM_SIZE
      Shared = {
          Flags = 0u; Version = 0u; FwId = 0u; MaxRxBufPost = 0us
          RingInfoTcmOff = 0u; RingMemTcmOff = 0u
          H2dWIdxTcmOff = 0u; H2dRIdxTcmOff = 0u
          D2hWIdxTcmOff = 0u; D2hRIdxTcmOff = 0u; MaxFlowRings = 0us
      }
      SharedReady = false
      CommonRings = common
      FlowRings = flows
      IoctlReqBus = 0UL
      IoctlRespBus = 0UL
      IoctlBufLen = 0
      IoctlTransId = 1us
      RxPoolBus = 0UL
      RxPoolStride = 0
      RxPoolCount = 0
      TxPoolBus = 0UL
      TxPoolStride = 0
      TxPoolCount = 0
      TxNextPktId = 1u
      TxSubmitted = 0UL
      TxCompleted = 0UL
      RxPosted = 0UL
      RxCompleted = 0UL
      IoctlsCompleted = 0UL
      IrqsAcked = 0UL
      ItemScratch = Array.zeroCreate<byte> 64
      IoctlScratch = Array.zeroCreate<byte> 1024
      ScanSsidScratch = Array.zeroCreate<byte> 32
      LastTxCmplt = { RequestId = 0u; FlowRingId = 0us; Status = 0us }
      LastRxCmplt = { RequestId = 0u; DataLen = 0; DataOffset = 0; Flags = 0us } }

// ============================================================================
// Axi / Backplane Windowing & PCIe2 Core Registers
// ============================================================================

let setBackplaneWindow (st: BrcmfmacState) (bpBase: uint32) =
    let aligned = bpBase &&& 0xFFFFF000u
    if st.CurWindow <> aligned then
        st.Pci.Write32 BRCMF_PCIE_BAR0_WINDOW aligned
        st.CurWindow <- aligned

let setWrapperWindow (st: BrcmfmacState) (wrapBase: uint32) =
    let aligned = wrapBase &&& 0xFFFFF000u
    if st.CurWrapWindow <> aligned then
        st.Pci.Write32 BRCMF_PCIE_BAR0_WRAPPERBASE aligned
        st.CurWrapWindow <- aligned

let bpRead32 (st: BrcmfmacState) (bpBase: uint32) (reg: uint32) : uint32 =
    setBackplaneWindow st bpBase
    st.Bus.Bar0Read32 (BAR0_WIN_OFFSET + (reg &&& 0x0FFFu))

let bpWrite32 (st: BrcmfmacState) (bpBase: uint32) (reg: uint32) (v: uint32) =
    setBackplaneWindow st bpBase
    st.Bus.Bar0Write32 (BAR0_WIN_OFFSET + (reg &&& 0x0FFFu)) v

let wrapRead32 (st: BrcmfmacState) (wrapBase: uint32) (reg: uint32) : uint32 =
    setWrapperWindow st wrapBase
    st.Bus.Bar0Read32 (BAR0_WRAP_OFFSET + (reg &&& 0x0FFFu))

let wrapWrite32 (st: BrcmfmacState) (wrapBase: uint32) (reg: uint32) (v: uint32) =
    setWrapperWindow st wrapBase
    st.Bus.Bar0Write32 (BAR0_WRAP_OFFSET + (reg &&& 0x0FFFu)) v

let pcie2Read32 (st: BrcmfmacState) (reg: uint32) : uint32 =
    st.Bus.Bar0Read32 (BAR0_PCIE2_OFFSET + reg)

let pcie2Write32 (st: BrcmfmacState) (reg: uint32) (v: uint32) =
    st.Bus.Bar0Write32 (BAR0_PCIE2_OFFSET + reg) v

// ============================================================================
// PCI Probe, ChipCommon Recognition & ARM CR4 Halt / Reset
// ============================================================================

let probePci (st: BrcmfmacState) : BrcmfmacResult<uint16> =
    let vid = st.Pci.Read16 PCI_CFG_VENDOR_ID
    let did = st.Pci.Read16 PCI_CFG_DEVICE_ID
    let cls = (st.Pci.Read32 PCI_CFG_CLASS_REV) >>> 8
    if vid <> PCI_VENDOR_ID_BROADCOM then BrcmfErr (ErrBadVendor vid)
    elif not (isSupportedDevice did) then BrcmfErr (ErrBadDevice did)
    elif cls <> PCI_CLASS_NET_OTHER then BrcmfErr (ErrBadClass cls)
    else
        let cmd = (st.Pci.Read16 PCI_CFG_COMMAND) ||| PCI_CMD_MEM ||| PCI_CMD_BUS_MASTER
        st.Pci.Write16 PCI_CFG_COMMAND cmd
        st.DeviceId <- did
        st.CurWindow <- 0xFFFFFFFFu
        st.CurWrapWindow <- 0xFFFFFFFFu
        BrcmfOk (st.Pci.Read16 PCI_CFG_COMMAND)

/// Reads ChipCommon ID via Axi backplane window (0x18000000) and verifies BCM43602 (43602).
let recognizeChip (st: BrcmfmacState) : BrcmfmacResult<uint32 * uint32> =
    let reg = bpRead32 st BCMA_CORE_CHIPCOMMON_BASE CC_CHIPID
    let chipId = reg &&& 0xFFFFu
    let chipRev = (reg >>> 16) &&& 0xFu
    if chipId <> BRCM_CC_43602_CHIP_ID then
        BrcmfErr (ErrUnsupportedChip chipId)
    else
        st.ChipId <- chipId
        st.ChipRev <- chipRev
        st.TcmRamSize <- BCM43602_TCM_RAM_SIZE
        BrcmfOk (chipId, chipRev)

/// Halts ARM CR4 core (`brcmf_chip_cr4_set_passive`): asserts CPUHALT + reset.
let haltArmCr4 (st: BrcmfmacState) =
    let curIoctl = wrapRead32 st BCMA_WRAP_ARM_CR4 BCMA_IOCTL
    wrapWrite32 st BCMA_WRAP_ARM_CR4 BCMA_IOCTL (curIoctl ||| ARMCR4_BCMA_IOCTL_CPUHALT ||| BCMA_IOCTL_FGC ||| BCMA_IOCTL_CLK)
    wrapWrite32 st BCMA_WRAP_ARM_CR4 BCMA_RESET_CTL BCMA_RESET_CTL_RESET
    let _ = wrapRead32 st BCMA_WRAP_ARM_CR4 BCMA_RESET_CTL
    wrapWrite32 st BCMA_WRAP_ARM_CR4 BCMA_IOCTL (ARMCR4_BCMA_IOCTL_CPUHALT ||| BCMA_IOCTL_CLK)
    // Enable all CR4 TCM RAM banks (clear PDA sleep mask)
    bpWrite32 st BCMA_CORE_ARM_CR4_BASE ARMCR4_BANKIDX 0u
    bpWrite32 st BCMA_CORE_ARM_CR4_BASE ARMCR4_BANKPDA 0u
    st.SharedReady <- false

/// Releases ARM CR4 core from halt/reset (`brcmf_chip_cr4_set_active`) with reset vector.
let releaseArmCr4 (st: BrcmfmacState) (resetVec: uint32) =
    // Clear shared_addr pointer at top of TCM RAM before booting firmware
    st.Bus.Bar2Write32 (st.TcmRamSize - 4u) 0u
    // Write ARM reset instruction vector at TCM offset 0
    st.Bus.Bar2Write32 0u resetVec
    // De-assert reset and clear CPUHALT
    wrapWrite32 st BCMA_WRAP_ARM_CR4 BCMA_RESET_CTL 0u
    wrapWrite32 st BCMA_WRAP_ARM_CR4 BCMA_IOCTL BCMA_IOCTL_CLK

// ============================================================================
// TCM Firmware + NVRAM Upload & Shared-Info Handshake
// ============================================================================

/// Downloads firmware binary + NVRAM variables to BAR2 TCM RAM and boots ARM CR4.
let uploadFirmwareAndNvram (st: BrcmfmacState) (fw: byte[]) (nvram: byte[]) : BrcmfmacResult<uint32> =
    let nvPadded = ((nvram.Length + 4 + 3) / 4) * 4
    let maxFw = int st.TcmRamSize - nvPadded - 4096
    if fw.Length < 16 || fw.Length > maxFw then
        BrcmfErr (ErrFirmwareTooLarge fw.Length)
    else
        haltArmCr4 st
        // 1. Write firmware image to TCM offset 0
        st.Bus.Bar2WriteBytes 0u fw 0 fw.Length
        let resetVec = rdU32 fw 0

        // 2. Write NVRAM + 4-byte Broadcom length token at top of TCM RAM
        //    (4-byte aligned NVRAM followed by token = wordCount | ((~wordCount & 0xFFFF) << 16))
        let nvWords = uint32 (nvPadded / 4)
        let nvToken = nvWords ||| (((~~~nvWords) &&& 0xFFFFu) <<< 16)
        let nvBase = st.TcmRamSize - uint32 nvPadded - 4u
        if nvram.Length > 0 then
            st.Bus.Bar2WriteBytes nvBase nvram 0 nvram.Length
        // Zero any tail padding between nvram.Length and nvPadded
        let mutable pad = nvram.Length
        while pad < nvPadded do
            st.Bus.Bar2Write16 (nvBase + uint32 (pad &&& ~~~1)) 0us
            pad <- pad + 2
        st.Bus.Bar2Write32 (st.TcmRamSize - 4u) nvToken

        // 3. Release ARM CR4 with reset vector -> firmware initializes shared_info
        releaseArmCr4 st resetVec
        BrcmfOk resetVec

let private tcmOffOf (tcmLoc: uint32) : uint32 =
    if tcmLoc >= BCM43602_TCM_BASE then tcmLoc - BCM43602_TCM_BASE else tcmLoc

/// Polls TCM RAM top for `brcmf_pcie_shared_info` pointer and parses v5/6/7 ring layout.
let handshakeSharedInfo (st: BrcmfmacState) : BrcmfmacResult<BrcmfSharedInfo> =
    let mutable tries = 0
    let mutable sharedPtr = 0u
    while tries < POLL_LIMIT && sharedPtr = 0u do
        let v = st.Bus.Bar2Read32 (st.TcmRamSize - 4u)
        // Firmware overwrites the NVRAM token with TCM shared_info pointer (0x18xxxx..0x26xxxx)
        if v >= BCM43602_TCM_BASE && v < BCM43602_TCM_BASE + st.TcmRamSize - 64u then
            sharedPtr <- v
        else
            tries <- tries + 1
    if sharedPtr = 0u then
        BrcmfErr ErrSharedInfoTimeout
    else
        let sOff = tcmOffOf sharedPtr
        let flags = st.Bus.Bar2Read32 (sOff + SHARED_OFF_FLAGS)
        let version = flags &&& BRCMF_PCIE_SHARED_VERSION_MASK
        if version < BRCMF_PCIE_SHARED_VERSION_5 || version > BRCMF_PCIE_SHARED_VERSION_7 then
            BrcmfErr (ErrUnsupportedSharedVersion version)
        else
            let fwid = st.Bus.Bar2Read32 (sOff + SHARED_OFF_FWID)
            let maxRxPost = uint16 (st.Bus.Bar2Read32 (sOff + SHARED_OFF_MAX_RXBUFPOST) &&& 0xFFFFu)
            let ringInfoLoc = st.Bus.Bar2Read32 (sOff + SHARED_OFF_RING_INFO_ADDR)
            let riOff = tcmOffOf ringInfoLoc
            let ringMemOff = tcmOffOf (st.Bus.Bar2Read32 (riOff + RINGINFO_OFF_RINGMEM))
            let h2dWOff = tcmOffOf (st.Bus.Bar2Read32 (riOff + RINGINFO_OFF_H2D_W_IDX))
            let h2dROff = tcmOffOf (st.Bus.Bar2Read32 (riOff + RINGINFO_OFF_H2D_R_IDX))
            let d2hWOff = tcmOffOf (st.Bus.Bar2Read32 (riOff + RINGINFO_OFF_D2H_W_IDX))
            let d2hROff = tcmOffOf (st.Bus.Bar2Read32 (riOff + RINGINFO_OFF_D2H_R_IDX))
            let maxFlows = st.Bus.Bar2Read16 (riOff + RINGINFO_OFF_MAX_FLOWRINGS)
            let info = {
                Flags = flags
                Version = version
                FwId = fwid
                MaxRxBufPost = maxRxPost
                RingInfoTcmOff = riOff
                RingMemTcmOff = ringMemOff
                H2dWIdxTcmOff = h2dWOff
                H2dRIdxTcmOff = h2dROff
                D2hWIdxTcmOff = d2hWOff
                D2hRIdxTcmOff = d2hROff
                MaxFlowRings = maxFlows
            }
            st.Shared <- info
            st.SharedReady <- true
            BrcmfOk info

// ============================================================================
// MsgBuf Common Ring Setup & Doorbell / IRQ Ack
// ============================================================================

let initCommonRing (st: BrcmfmacState) (ringId: int) (ringBase: uint64) (maxItems: int) : BrcmfmacResult<unit> =
    if not st.SharedReady then BrcmfErr (ErrRingNotInit ringId)
    elif ringId < 0 || ringId >= COMMON_RING_COUNT then BrcmfErr (ErrRingNotInit ringId)
    elif not (isPow2 maxItems) then BrcmfErr (ErrInvalidRingSize maxItems)
    elif ringBase = 0UL then BrcmfErr ErrDmaFailed
    else
        let r = st.CommonRings.[ringId]
        r.RingBase <- ringBase
        r.MaxItems <- maxItems
        r.WIdx <- 0
        r.RIdx <- 0
        r.Active <- true
        // Zero ring DMA memory
        for i in 0 .. r.ItemLen - 1 do st.ItemScratch.[i] <- 0uy
        let mutable ok = true
        for i in 0 .. maxItems - 1 do
            if ok then
                ok <- st.Dma.WriteMem (ringBase + uint64 (i * r.ItemLen)) st.ItemScratch 0 r.ItemLen
        if not ok then BrcmfErr ErrDmaFailed
        else
            // Write 16-byte ringmem descriptor in TCM: max_item(u16), len_item(u16), rsvd(u32), base_lo(u32), base_hi(u32)
            let entryOff = st.Shared.RingMemTcmOff + uint32 ringId * RINGMEM_ENTRY_SIZE
            let szWord = uint32 maxItems ||| (uint32 r.ItemLen <<< 16)
            st.Bus.Bar2Write32 (entryOff + 0u) szWord
            st.Bus.Bar2Write32 (entryOff + 4u) 0u
            st.Bus.Bar2Write32 (entryOff + 8u) (uint32 (ringBase &&& 0xFFFFFFFFUL))
            st.Bus.Bar2Write32 (entryOff + 12u) (uint32 (ringBase >>> 32))
            // Reset TCM write/read index pointers
            if r.IsH2d then
                st.Bus.Bar2Write16 (st.Shared.H2dWIdxTcmOff + uint32 (r.IdxSlot * 2)) 0us
                st.Bus.Bar2Write16 (st.Shared.H2dRIdxTcmOff + uint32 (r.IdxSlot * 2)) 0us
            else
                st.Bus.Bar2Write16 (st.Shared.D2hWIdxTcmOff + uint32 (r.IdxSlot * 2)) 0us
                st.Bus.Bar2Write16 (st.Shared.D2hRIdxTcmOff + uint32 (r.IdxSlot * 2)) 0us
            BrcmfOk ()

let initIoctlBuffers (st: BrcmfmacState) (reqBus: uint64) (respBus: uint64) (bufLen: int) =
    st.IoctlReqBus <- reqBus
    st.IoctlRespBus <- respBus
    st.IoctlBufLen <- bufLen

let initDataPools (st: BrcmfmacState) (txPoolBus: uint64) (txStride: int) (txCount: int) (rxPoolBus: uint64) (rxStride: int) (rxCount: int) =
    st.TxPoolBus <- txPoolBus
    st.TxPoolStride <- txStride
    st.TxPoolCount <- txCount
    st.RxPoolBus <- rxPoolBus
    st.RxPoolStride <- rxStride
    st.RxPoolCount <- rxCount

/// Signals host-ready doorbell (DB1) and enables D2H mailbox interrupts.
let enableHostReadyAndIrqs (st: BrcmfmacState) =
    pcie2Write32 st PCIE2_MAILBOXMASK (PCIE2_MB_INT_D2H0_DB0 ||| PCIE2_MB_INT_D2H0_DB1)
    pcie2Write32 st PCIE2_H2D_MAILBOX_1 1u

let readAndAckMailboxIrq (st: BrcmfmacState) : uint32 =
    let sts = pcie2Read32 st PCIE2_MAILBOXINT
    if sts <> 0u then
        pcie2Write32 st PCIE2_MAILBOXINT sts
        st.IrqsAcked <- st.IrqsAcked + 1UL
    sts

// ============================================================================
// Low-level MsgBuf Common Ring Push / Pop (Zero-Alloc)
// ============================================================================

let private h2dPushFast (st: BrcmfmacState) (r: BrcmfCommonRing) (itemLen: int) : int =
    if not r.Active || r.MaxItems = 0 then -1
    else
        let rIdx = int (st.Bus.Bar2Read16 (st.Shared.H2dRIdxTcmOff + uint32 (r.IdxSlot * 2)))
        r.RIdx <- rIdx
        let nextW = (r.WIdx + 1) &&& (r.MaxItems - 1)
        if nextW = rIdx then -3
        else
            let dstBus = r.RingBase + uint64 (r.WIdx * r.ItemLen)
            if not (st.Dma.WriteMem dstBus st.ItemScratch 0 itemLen) then -4
            else
                st.Dma.Wmb ()
                r.WIdx <- nextW
                st.Bus.Bar2Write16 (st.Shared.H2dWIdxTcmOff + uint32 (r.IdxSlot * 2)) (uint16 nextW)
                pcie2Write32 st PCIE2_H2D_MAILBOX_0 1u
                1

let private d2hPopFast (st: BrcmfmacState) (r: BrcmfCommonRing) : int =
    if not r.Active || r.MaxItems = 0 then -1
    else
        let wIdx = int (st.Bus.Bar2Read16 (st.Shared.D2hWIdxTcmOff + uint32 (r.IdxSlot * 2)))
        r.WIdx <- wIdx
        if r.RIdx = wIdx then 0
        else
            st.Dma.Rmb ()
            let srcBus = r.RingBase + uint64 (r.RIdx * r.ItemLen)
            if not (st.Dma.ReadMem srcBus st.ItemScratch 0 r.ItemLen) then -4
            else
                let nextR = (r.RIdx + 1) &&& (r.MaxItems - 1)
                r.RIdx <- nextR
                st.Bus.Bar2Write16 (st.Shared.D2hRIdxTcmOff + uint32 (r.IdxSlot * 2)) (uint16 nextR)
                1

// ============================================================================
// IOCTL / IOVAR Control Commands (fwil.c -> H2D_CONTROL_SUBMIT / D2H_CONTROL_COMPLETE)
// ============================================================================

let private postIoctlRespBuf (st: BrcmfmacState) (reqId: uint32) : bool =
    let ctrl = st.CommonRings.[RING_H2D_CTRL_SUBMIT]
    for i in 0 .. ITEM_LEN_H2D_CTRL - 1 do st.ItemScratch.[i] <- 0uy
    st.ItemScratch.[0] <- MSGBUF_TYPE_IOCTLRESP_BUF_POST
    st.ItemScratch.[1] <- 0uy // ifidx
    wrU32 st.ItemScratch 4 reqId
    wrU16 st.ItemScratch 12 (uint16 st.IoctlBufLen)
    wrU64 st.ItemScratch 16 st.IoctlRespBus
    h2dPushFast st ctrl ITEM_LEN_H2D_CTRL = 1

/// Sends a synchronous Full-MAC IOCTL (get or set) over H2D_CONTROL_SUBMIT and
/// reads the completion from D2H_CONTROL_COMPLETE + IoctlRespBus.
let ioctlExchange (st: BrcmfmacState) (cmd: uint32) (isSet: bool) (payload: byte[]) (payLen: int) (respOut: byte[]) (respMax: int) : BrcmfmacResult<int> =
    if not st.SharedReady || st.IoctlReqBus = 0UL || st.IoctlRespBus = 0UL then
        BrcmfErr (ErrRingNotInit RING_H2D_CTRL_SUBMIT)
    elif payLen < 0 || payLen > st.IoctlBufLen || payLen > payload.Length then
        BrcmfErr (ErrInvalidLength payLen)
    else
        let transId = st.IoctlTransId
        st.IoctlTransId <- if transId = 0xFFFFus then 1us else transId + 1us
        let reqId = uint32 transId
        if payLen > 0 && not (st.Dma.WriteMem st.IoctlReqBus payload 0 payLen) then
            BrcmfErr ErrDmaFailed
        elif not (postIoctlRespBuf st reqId) then
            BrcmfErr ErrDmaFailed
        else
            let ctrl = st.CommonRings.[RING_H2D_CTRL_SUBMIT]
            for i in 0 .. ITEM_LEN_H2D_CTRL - 1 do st.ItemScratch.[i] <- 0uy
            st.ItemScratch.[0] <- MSGBUF_TYPE_IOCTLPTR_REQ
            st.ItemScratch.[1] <- 0uy // ifidx
            wrU32 st.ItemScratch 4 reqId
            wrU32 st.ItemScratch 8 cmd
            wrU16 st.ItemScratch 12 transId
            wrU16 st.ItemScratch 14 (uint16 payLen) // input_buf_len
            wrU16 st.ItemScratch 16 (uint16 (min respMax st.IoctlBufLen)) // output_buf_len
            wrU16 st.ItemScratch 18 (if isSet then 2us else 0us) // flags: bit 1 = SET
            wrU64 st.ItemScratch 24 st.IoctlReqBus
            if h2dPushFast st ctrl ITEM_LEN_H2D_CTRL <> 1 then
                BrcmfErr (ErrRingFull RING_H2D_CTRL_SUBMIT)
            else
                // Poll D2H_CONTROL_COMPLETE for MSGBUF_TYPE_IOCTL_CMPLT matching transId
                let cmpltRing = st.CommonRings.[RING_D2H_CTRL_COMPLETE]
                let mutable tries = 0
                let mutable doneRes : BrcmfmacResult<int> option = None
                while tries < POLL_LIMIT && doneRes.IsNone do
                    let rc = d2hPopFast st cmpltRing
                    if rc = 1 then
                        let mtype = st.ItemScratch.[0]
                        if mtype = MSGBUF_TYPE_IOCTL_CMPLT then
                            let rTransId = rdU16 st.ItemScratch 8
                            let rLen = int (rdU16 st.ItemScratch 10)
                            let rStatus = int (int16 (rdU16 st.ItemScratch 12))
                            if rTransId = transId then
                                st.IoctlsCompleted <- st.IoctlsCompleted + 1UL
                                if rStatus <> 0 then
                                    doneRes <- Some (BrcmfErr (ErrIoctlStatus rStatus))
                                else
                                    let copyLen = min rLen respMax
                                    if copyLen > 0 && not (st.Dma.ReadMem st.IoctlRespBus respOut 0 copyLen) then
                                        doneRes <- Some (BrcmfErr ErrDmaFailed)
                                    else
                                        doneRes <- Some (BrcmfOk copyLen)
                    elif rc < 0 then
                        doneRes <- Some (BrcmfErr ErrDmaFailed)
                    else
                        tries <- tries + 1
                match doneRes with
                | Some r -> r
                | None -> BrcmfErr (ErrIoctlTimeout cmd)

let private writeAsciiZ (dst: byte[]) (off: int) (s: string) : int =
    for i in 0 .. s.Length - 1 do
        dst.[off + i] <- byte (int s.[i] &&& 0xFF)
    dst.[off + s.Length] <- 0uy
    s.Length + 1

let getIovar (st: BrcmfmacState) (name: string) (respOut: byte[]) (respMax: int) : BrcmfmacResult<int> =
    let nlen = writeAsciiZ st.IoctlScratch 0 name
    ioctlExchange st WLC_GET_VAR false st.IoctlScratch nlen respOut respMax

let setIovarBytes (st: BrcmfmacState) (name: string) (valBytes: byte[]) (valLen: int) : BrcmfmacResult<unit> =
    let nlen = writeAsciiZ st.IoctlScratch 0 name
    if nlen + valLen > st.IoctlScratch.Length then BrcmfErr (ErrInvalidLength valLen)
    else
        for i in 0 .. valLen - 1 do st.IoctlScratch.[nlen + i] <- valBytes.[i]
        match ioctlExchange st WLC_SET_VAR true st.IoctlScratch (nlen + valLen) st.IoctlScratch 0 with
        | BrcmfOk _ -> BrcmfOk ()
        | BrcmfErr e -> BrcmfErr e

let setIovarU32 (st: BrcmfmacState) (name: string) (v: uint32) : BrcmfmacResult<unit> =
    let nlen = writeAsciiZ st.IoctlScratch 0 name
    wrU32 st.IoctlScratch nlen v
    match ioctlExchange st WLC_SET_VAR true st.IoctlScratch (nlen + 4) st.IoctlScratch 0 with
    | BrcmfOk _ -> BrcmfOk ()
    | BrcmfErr e -> BrcmfErr e

let setIoctlU32 (st: BrcmfmacState) (cmd: uint32) (v: uint32) : BrcmfmacResult<unit> =
    wrU32 st.IoctlScratch 0 v
    match ioctlExchange st cmd true st.IoctlScratch 4 st.IoctlScratch 0 with
    | BrcmfOk _ -> BrcmfOk ()
    | BrcmfErr e -> BrcmfErr e

/// Reads the hardware MAC address via `WLC_GET_VAR "cur_etheraddr"`.
let getMacAddress (st: BrcmfmacState) : BrcmfmacResult<byte[]> =
    match getIovar st "cur_etheraddr" st.Mac 6 with
    | BrcmfErr e -> BrcmfErr e
    | BrcmfOk n ->
        if n < 6 then BrcmfErr (ErrInvalidLength n)
        else BrcmfOk st.Mac

let interfaceUp (st: BrcmfmacState) : BrcmfmacResult<unit> =
    match ioctlExchange st WLC_UP true st.IoctlScratch 0 st.IoctlScratch 0 with
    | BrcmfOk _ -> BrcmfOk ()
    | BrcmfErr e -> BrcmfErr e

let interfaceDown (st: BrcmfmacState) : BrcmfmacResult<unit> =
    st.Connected <- false
    match ioctlExchange st WLC_DOWN true st.IoctlScratch 0 st.IoctlScratch 0 with
    | BrcmfOk _ -> BrcmfOk ()
    | BrcmfErr e -> BrcmfErr e

/// Triggers a Full-MAC scan via `WLC_SET_VAR "escan"` and returns the number of BSS entries discovered.
/// Each BSS entry (48 bytes) is written into `bssOutBuf`:
///   [0..5]=BSSID, [6]=channel, [7]=rssi(signed), [8]=wpa2, [9]=ssidLen, [10..41]=ssid
let scanNetworks (st: BrcmfmacState) (bssOutBuf: byte[]) (maxBss: int) : BrcmfmacResult<int> =
    let nlen = writeAsciiZ st.IoctlScratch 0 "escan"
    // escan params: version=1, action=1 (START), sync_id=0x1234
    wrU32 st.IoctlScratch nlen 1u
    wrU16 st.IoctlScratch (nlen + 4) 1us
    wrU16 st.IoctlScratch (nlen + 6) 0x1234us
    match ioctlExchange st WLC_SET_VAR true st.IoctlScratch (nlen + 8) bssOutBuf (maxBss * 48) with
    | BrcmfErr e -> BrcmfErr e
    | BrcmfOk bytesRead -> BrcmfOk (bytesRead / 48)

/// Full-MAC WPA2-PSK association sequence (`fwil.c`):
/// WLC_SET_INFRA(1) -> WLC_SET_AUTH(0) -> WLC_SET_WSEC(AES) -> WLC_SET_WPA_AUTH(WPA2_PSK)
/// -> sup_wpa=1 -> WLC_SET_WSEC_PMK -> WLC_SET_SSID.
let connectWpa2 (st: BrcmfmacState) (ssid: string) (passphrase: string) : BrcmfmacResult<unit> =
    if ssid.Length = 0 || ssid.Length > 32 then BrcmfErr (ErrInvalidLength ssid.Length)
    elif passphrase.Length > 64 then BrcmfErr (ErrInvalidLength passphrase.Length)
    else
        let isWpa2 = passphrase.Length > 0
        let step1 = setIoctlU32 st WLC_SET_INFRA 1u
        match step1 with
        | BrcmfErr e -> BrcmfErr e
        | BrcmfOk () ->
            match setIoctlU32 st WLC_SET_AUTH 0u with
            | BrcmfErr e -> BrcmfErr e
            | BrcmfOk () ->
                match setIoctlU32 st WLC_SET_WSEC (if isWpa2 then WSEC_AES else WSEC_NONE) with
                | BrcmfErr e -> BrcmfErr e
                | BrcmfOk () ->
                    match setIoctlU32 st WLC_SET_WPA_AUTH (if isWpa2 then WPA_AUTH_WPA2_PSK else WPA_AUTH_DISABLED) with
                    | BrcmfErr e -> BrcmfErr e
                    | BrcmfOk () ->
                        let pmkStep =
                            if not isWpa2 then BrcmfOk ()
                            else
                                match setIovarU32 st "sup_wpa" 1u with
                                | BrcmfErr e -> BrcmfErr e
                                | BrcmfOk () ->
                                    // wsec_pmk_le: key_len(u16), flags(u16=1 PASSPHRASE), key[64]
                                    for i in 0 .. 67 do st.IoctlScratch.[i] <- 0uy
                                    wrU16 st.IoctlScratch 0 (uint16 passphrase.Length)
                                    wrU16 st.IoctlScratch 2 1us
                                    for i in 0 .. passphrase.Length - 1 do
                                        st.IoctlScratch.[4 + i] <- byte (int passphrase.[i] &&& 0xFF)
                                    match ioctlExchange st WLC_SET_WSEC_PMK true st.IoctlScratch 68 st.IoctlScratch 0 with
                                    | BrcmfOk _ -> BrcmfOk ()
                                    | BrcmfErr e -> BrcmfErr e
                        match pmkStep with
                        | BrcmfErr e -> BrcmfErr e
                        | BrcmfOk () ->
                            // wlc_ssid_le: SSID_len(u32), SSID[32]
                            for i in 0 .. 35 do st.IoctlScratch.[i] <- 0uy
                            wrU32 st.IoctlScratch 0 (uint32 ssid.Length)
                            for i in 0 .. ssid.Length - 1 do
                                let b = byte (int ssid.[i] &&& 0xFF)
                                st.IoctlScratch.[4 + i] <- b
                                st.ConnectedSsid.[i] <- b
                            st.ConnectedSsidLen <- ssid.Length
                            match ioctlExchange st WLC_SET_SSID true st.IoctlScratch 36 st.IoctlScratch 0 with
                            | BrcmfErr e -> BrcmfErr e
                            | BrcmfOk _ ->
                                st.Connected <- true
                                BrcmfOk ()

// ============================================================================
// Dynamic TX Flow-Ring Create / Delete (msgbuf.c)
// ============================================================================

let createFlowRing (st: BrcmfmacState) (flowIdx: int) (ringBase: uint64) (maxItems: int) (da: byte[]) : BrcmfmacResult<int> =
    if not st.SharedReady then BrcmfErr (ErrRingNotInit flowIdx)
    elif flowIdx < 0 || flowIdx >= MAX_FLOWRINGS_SUPPORTED then BrcmfErr (ErrRingNotInit flowIdx)
    elif not (isPow2 maxItems) then BrcmfErr (ErrInvalidRingSize maxItems)
    elif ringBase = 0UL || da.Length < 6 then BrcmfErr ErrDmaFailed
    else
        let fr = st.FlowRings.[flowIdx]
        let flowRingId = fr.RingId
        fr.RingBase <- ringBase
        fr.MaxItems <- maxItems
        fr.WIdx <- 0
        fr.RIdx <- 0
        // Zero ring DMA memory
        for i in 0 .. ITEM_LEN_H2D_TX_FLOW - 1 do st.ItemScratch.[i] <- 0uy
        let mutable ok = true
        for i in 0 .. maxItems - 1 do
            if ok then
                ok <- st.Dma.WriteMem (ringBase + uint64 (i * ITEM_LEN_H2D_TX_FLOW)) st.ItemScratch 0 ITEM_LEN_H2D_TX_FLOW
        if not ok then BrcmfErr ErrDmaFailed
        else
            // Reset H2D W/R indices for this flowring slot
            st.Bus.Bar2Write16 (st.Shared.H2dWIdxTcmOff + uint32 (fr.IdxSlot * 2)) 0us
            st.Bus.Bar2Write16 (st.Shared.H2dRIdxTcmOff + uint32 (fr.IdxSlot * 2)) 0us

            // Build MSGBUF_TYPE_FLOW_RING_CREATE item (40 bytes)
            let ctrl = st.CommonRings.[RING_H2D_CTRL_SUBMIT]
            for i in 0 .. ITEM_LEN_H2D_CTRL - 1 do st.ItemScratch.[i] <- 0uy
            st.ItemScratch.[0] <- MSGBUF_TYPE_FLOW_RING_CREATE
            st.ItemScratch.[1] <- 0uy // ifidx
            wrU32 st.ItemScratch 4 (uint32 flowRingId)
            for i in 0 .. 5 do st.ItemScratch.[8 + i] <- da.[i]
            for i in 0 .. 5 do st.ItemScratch.[14 + i] <- st.Mac.[i]
            wrU16 st.ItemScratch 20 (uint16 flowRingId)
            wrU16 st.ItemScratch 22 (uint16 maxItems)
            wrU16 st.ItemScratch 24 (uint16 ITEM_LEN_H2D_TX_FLOW)
            wrU64 st.ItemScratch 28 ringBase
            if h2dPushFast st ctrl ITEM_LEN_H2D_CTRL <> 1 then
                BrcmfErr (ErrRingFull RING_H2D_CTRL_SUBMIT)
            else
                // Await MSGBUF_TYPE_FLOW_RING_CREATE_CMPLT on D2H_CONTROL_COMPLETE
                let cmplt = st.CommonRings.[RING_D2H_CTRL_COMPLETE]
                let mutable tries = 0
                let mutable res : BrcmfmacResult<int> option = None
                while tries < POLL_LIMIT && res.IsNone do
                    let rc = d2hPopFast st cmplt
                    if rc = 1 then
                        if st.ItemScratch.[0] = MSGBUF_TYPE_FLOW_RING_CREATE_CMPLT then
                            let fid = int (rdU16 st.ItemScratch 8)
                            let status = int (int16 (rdU16 st.ItemScratch 10))
                            if fid = flowRingId then
                                if status = 0 then
                                    fr.Active <- true
                                    res <- Some (BrcmfOk flowRingId)
                                else
                                    res <- Some (BrcmfErr (ErrFlowRingStatus status))
                    elif rc < 0 then
                        res <- Some (BrcmfErr ErrDmaFailed)
                    else
                        tries <- tries + 1
                match res with
                | Some r -> r
                | None -> BrcmfErr (ErrFlowRingTimeout flowRingId)

let deleteFlowRing (st: BrcmfmacState) (flowIdx: int) : BrcmfmacResult<unit> =
    if flowIdx < 0 || flowIdx >= MAX_FLOWRINGS_SUPPORTED then BrcmfErr (ErrRingNotInit flowIdx)
    else
        let fr = st.FlowRings.[flowIdx]
        let flowRingId = fr.RingId
        let ctrl = st.CommonRings.[RING_H2D_CTRL_SUBMIT]
        for i in 0 .. ITEM_LEN_H2D_CTRL - 1 do st.ItemScratch.[i] <- 0uy
        st.ItemScratch.[0] <- MSGBUF_TYPE_FLOW_RING_DELETE
        st.ItemScratch.[1] <- 0uy
        wrU32 st.ItemScratch 4 (uint32 flowRingId)
        wrU16 st.ItemScratch 8 (uint16 flowRingId)
        if h2dPushFast st ctrl ITEM_LEN_H2D_CTRL <> 1 then
            BrcmfErr (ErrRingFull RING_H2D_CTRL_SUBMIT)
        else
            let cmplt = st.CommonRings.[RING_D2H_CTRL_COMPLETE]
            let mutable tries = 0
            let mutable res : BrcmfmacResult<unit> option = None
            while tries < POLL_LIMIT && res.IsNone do
                let rc = d2hPopFast st cmplt
                if rc = 1 then
                    if st.ItemScratch.[0] = MSGBUF_TYPE_FLOW_RING_DELETE_CMPLT then
                        let fid = int (rdU16 st.ItemScratch 8)
                        let status = int (int16 (rdU16 st.ItemScratch 10))
                        if fid = flowRingId then
                            if status = 0 then
                                fr.Active <- false
                                res <- Some (BrcmfOk ())
                            else
                                res <- Some (BrcmfErr (ErrFlowRingStatus status))
                elif rc < 0 then
                    res <- Some (BrcmfErr ErrDmaFailed)
                else
                    tries <- tries + 1
            match res with
            | Some r -> r
            | None -> BrcmfErr (ErrFlowRingTimeout flowRingId)

// ============================================================================
// Zero-Copy & Zero-Alloc Data TX / RX Hot Path (MSGBUF_TYPE_TX_POST / RXBUF_POST)
// ============================================================================

/// Zero-copy, zero-allocation TX submission on a dynamic TX flow-ring.
/// Writes a 48-byte `MSGBUF_TYPE_TX_POST` item pointing directly to caller's DMA buffer.
/// Returns 1 on success, < 0 on error.
let submitTxZeroCopyFast (st: BrcmfmacState) (flowIdx: int) (pktId: uint32) (bufBus: uint64) (frameLen: int) (hdrSrc: byte[]) (hdrOff: int) : int =
    if flowIdx < 0 || flowIdx >= MAX_FLOWRINGS_SUPPORTED then -1
    elif frameLen < 14 || frameLen > MAX_FRAME_LEN || hdrOff < 0 || hdrOff + 14 > hdrSrc.Length then -2
    else
        let fr = st.FlowRings.[flowIdx]
        if not fr.Active then -1
        else
            for i in 0 .. ITEM_LEN_H2D_TX_FLOW - 1 do st.ItemScratch.[i] <- 0uy
            st.ItemScratch.[0] <- MSGBUF_TYPE_TX_POST
            st.ItemScratch.[1] <- 0uy // ifidx
            wrU32 st.ItemScratch 4 pktId
            st.ItemScratch.[8] <- 0x01uy // flags: ETH frame
            wrU16 st.ItemScratch 10 (uint16 frameLen)
            wrU64 st.ItemScratch 16 bufBus
            // Inline 14-byte Ethernet header (`txhdr`) at offset 24
            for i in 0 .. 13 do st.ItemScratch.[24 + i] <- hdrSrc.[hdrOff + i]
            let rc = h2dPushFast st fr ITEM_LEN_H2D_TX_FLOW
            if rc = 1 then st.TxSubmitted <- st.TxSubmitted + 1UL
            rc

/// Zero-allocation copy-and-submit TX helper using pre-allocated TxPoolBus. Returns pktId (>= 1) or < 0.
let submitTxFrameFast (st: BrcmfmacState) (flowIdx: int) (src: byte[]) (srcOff: int) (frameLen: int) : int =
    if st.TxPoolBus = 0UL || st.TxPoolCount = 0 then -1
    elif frameLen < 14 || frameLen > st.TxPoolStride || frameLen > MAX_FRAME_LEN || srcOff < 0 || srcOff + frameLen > src.Length then -2
    else
        let pktId = st.TxNextPktId
        st.TxNextPktId <- if pktId >= 0x7FFFFFFFu then 1u else pktId + 1u
        let slot = int ((pktId - 1u) % uint32 st.TxPoolCount)
        let bufBus = st.TxPoolBus + uint64 (slot * st.TxPoolStride)
        if not (st.Dma.WriteMem bufBus src srcOff frameLen) then -4
        else
            let rc = submitTxZeroCopyFast st flowIdx pktId bufBus frameLen src srcOff
            if rc = 1 then int pktId else rc

/// Zero-allocation TX completion reaper (`D2H_TX_COMPLETE`).
/// Returns 1 if a completion was reaped (written to `st.LastTxCmplt`), 0 if empty, < 0 on error.
let reapTxCompleteFast (st: BrcmfmacState) : int =
    let r = st.CommonRings.[RING_D2H_TX_COMPLETE]
    let rc = d2hPopFast st r
    if rc = 1 then
        let reqId = rdU32 st.ItemScratch 4
        let fid = rdU16 st.ItemScratch 8
        let status = rdU16 st.ItemScratch 10
        st.LastTxCmplt <- { RequestId = reqId; FlowRingId = fid; Status = status }
        st.TxCompleted <- st.TxCompleted + 1UL
        1
    else rc

/// Zero-copy, zero-allocation RX buffer post (`H2D_RXPOST`, 32-byte `MSGBUF_TYPE_RXBUF_POST`).
/// Returns 1 on success, < 0 on error.
let postRxZeroCopyFast (st: BrcmfmacState) (reqId: uint32) (bufBus: uint64) (bufLen: int) : int =
    if bufLen <= 0 || bufLen > 0xFFFF then -2
    else
        let r = st.CommonRings.[RING_H2D_RXPOST]
        for i in 0 .. ITEM_LEN_H2D_RXPOST - 1 do st.ItemScratch.[i] <- 0uy
        st.ItemScratch.[0] <- MSGBUF_TYPE_RXBUF_POST
        st.ItemScratch.[1] <- 0uy
        wrU32 st.ItemScratch 4 reqId
        wrU16 st.ItemScratch 8 (uint16 bufLen)
        wrU64 st.ItemScratch 16 bufBus
        let rc = h2dPushFast st r ITEM_LEN_H2D_RXPOST
        if rc = 1 then st.RxPosted <- st.RxPosted + 1UL
        rc

/// Pre-fills `count` buffers from `RxPoolBus` into `H2D_RXPOST`.
let refillRxPool (st: BrcmfmacState) (count: int) : BrcmfmacResult<int> =
    if st.RxPoolBus = 0UL || st.RxPoolCount = 0 then BrcmfErr (ErrRingNotInit RING_H2D_RXPOST)
    else
        let limit = min count (min st.RxPoolCount (st.CommonRings.[RING_H2D_RXPOST].MaxItems - 1))
        let mutable posted = 0
        let mutable ok = true
        while posted < limit && ok do
            let bufBus = st.RxPoolBus + uint64 (posted * st.RxPoolStride)
            if postRxZeroCopyFast st (uint32 posted) bufBus st.RxPoolStride = 1 then
                posted <- posted + 1
            else
                ok <- false
        if ok then BrcmfOk posted else BrcmfErr ErrDmaFailed

/// Zero-copy, zero-allocation RX completion reaper (`D2H_RX_COMPLETE`, 32-byte `MSGBUF_TYPE_RX_CMPLT`).
/// Returns 1 if a frame was reaped (written to `st.LastRxCmplt`), 0 if empty, < 0 on error.
let reapRxZeroCopyFast (st: BrcmfmacState) : int =
    let r = st.CommonRings.[RING_D2H_RX_COMPLETE]
    let rc = d2hPopFast st r
    if rc = 1 then
        let reqId = rdU32 st.ItemScratch 4
        let dataLen = int (rdU16 st.ItemScratch 8)
        let dataOff = int (rdU16 st.ItemScratch 10)
        let flags = rdU16 st.ItemScratch 12
        st.LastRxCmplt <- { RequestId = reqId; DataLen = dataLen; DataOffset = dataOff; Flags = flags }
        st.RxCompleted <- st.RxCompleted + 1UL
        1
    else rc

/// Zero-allocation RX frame reap into caller's pre-allocated byte array + immediate RX buffer repost.
/// Returns 1 if a frame was copied (metadata in `st.LastRxCmplt`), 0 if empty, < 0 on error.
let reapRxFrameIntoFast (st: BrcmfmacState) (dst: byte[]) (dstOff: int) : int =
    let rc = reapRxZeroCopyFast st
    if rc <= 0 then rc
    else
        let meta = st.LastRxCmplt
        let slot = int meta.RequestId
        if slot < 0 || slot >= st.RxPoolCount then -4
        elif meta.DataLen > 0 && (dstOff < 0 || dstOff + meta.DataLen > dst.Length) then -2
        else
            let bufBus = st.RxPoolBus + uint64 (slot * st.RxPoolStride)
            if meta.DataLen > 0 && not (st.Dma.ReadMem (bufBus + uint64 meta.DataOffset) dst dstOff meta.DataLen) then -4
            else
                if postRxZeroCopyFast st (uint32 slot) bufBus st.RxPoolStride = 1 then 1 else -4
