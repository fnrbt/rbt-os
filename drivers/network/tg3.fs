module Tg3

// ============================================================================
// Pure-F# Broadcom BCM57766 (14e4:1686) / BCM57762 / BCM57765 Gigabit Ethernet
// driver core (Apple iMac17,1 & Thunderbolt Ethernet family).
//
// Hardware & protocol ground truth: upstream Linux
//   drivers/net/ethernet/broadcom/tg3.{h,c}
// Verified against models/tg3/Core/Tg3Device.fs and Linux tg3 oracle.
//
// Purity & OS invariants:
//   - 100% pure F#, zero C, zero #if directives, zero module-level mutable state.
//   - Zero ambient allocations on TX/RX hot path (all descriptor/status scratch
//     buffers live inside Tg3State).
//   - Zero-copy TX/RX bus-address APIs for RBT-OS netdev NetBufs as well as
//     ring-buffer copy helpers for host/model tests.
// ============================================================================

// ============================================================================
// PCI identity & config registers (tg3.h)
// ============================================================================

let PCI_VENDOR_ID_BROADCOM  = 0x14E4us
let PCI_DEVICE_ID_BCM57766  = 0x1686us
let PCI_DEVICE_ID_BCM57762  = 0x1682us
let PCI_DEVICE_ID_BCM57765  = 0x16B4us
let PCI_DEVICE_ID_BCM57760  = 0x1684us
let PCI_CLASS_NET_ETHERNET  = 0x020000u

let PCI_CFG_VENDOR_ID       = 0x00
let PCI_CFG_DEVICE_ID       = 0x02
let PCI_CFG_COMMAND         = 0x04
let PCI_CFG_CLASS_REV       = 0x08
let PCI_CMD_MEM             = 0x0002us
let PCI_CMD_BUS_MASTER      = 0x0004us
let PCI_CMD_INTX_DISABLE    = 0x0400us

// Tigon3 PCI config registers
let TG3PCI_MISC_HOST_CTRL   = 0x68
let TG3PCI_DMA_RW_CTRL      = 0x6C
let TG3PCI_PCISTATE         = 0x70
let TG3PCI_CLOCK_CTRL       = 0x74
let TG3PCI_REG_BASE_ADDR    = 0x78
let TG3PCI_MEM_WIN_BASE_ADDR = 0x7C
let TG3PCI_REG_DATA         = 0x80
let TG3PCI_MEM_WIN_DATA     = 0x84
let TG3PCI_PRODID_ASICREV   = 0xBC

// MISC_HOST_CTRL bits
let MISC_HOST_CTRL_CLEAR_INT        = 0x00000001u
let MISC_HOST_CTRL_MASK_PCI_INT     = 0x00000002u
let MISC_HOST_CTRL_BYTE_SWAP        = 0x00000004u
let MISC_HOST_CTRL_WORD_SWAP        = 0x00000008u
let MISC_HOST_CTRL_PCISTATE_RW      = 0x00000010u
let MISC_HOST_CTRL_CLKREG_RW        = 0x00000020u
let MISC_HOST_CTRL_REGVIEW_RW       = 0x00000040u
let MISC_HOST_CTRL_INDIRECT_ACCESS  = 0x00000080u
let MISC_HOST_CTRL_TAGGED_STATUS    = 0x00000200u
let MISC_HOST_CTRL_DEFAULT =
    MISC_HOST_CTRL_MASK_PCI_INT
    ||| MISC_HOST_CTRL_WORD_SWAP
    ||| MISC_HOST_CTRL_INDIRECT_ACCESS
    ||| MISC_HOST_CTRL_PCISTATE_RW
    ||| MISC_HOST_CTRL_CLKREG_RW
    ||| MISC_HOST_CTRL_TAGGED_STATUS

// DMA_RW_CTRL bits (BCM57766 PCIe 64-bit DMA)
let DMA_RWCTRL_PCIE_WRITE_WATERMARK = 0x00000007u <<< 19
let DMA_RWCTRL_PCIE_READ_WATERMARK  = 0x00000007u <<< 16
let DMA_RWCTRL_DEFAULT              = 0x76180000u

// ============================================================================
// BAR0 (64 KiB MMIO) register offsets & bitfields (tg3.h)
// ============================================================================

let BAR0_SIZE                       = 0x10000u

// High-priority Mailboxes (64-bit big-endian pairs: Hi at +0, Lo at +4)
let MAILBOX_INTERRUPT_0             = 0x0200u
let MAILBOX_INTERRUPT_0_LO          = 0x0204u
let MAILBOX_RCV_STD_PROD_IDX        = 0x0268u
let MAILBOX_RCV_STD_PROD_IDX_LO     = 0x026Cu
let MAILBOX_RCVRET_CON_IDX_0        = 0x0280u
let MAILBOX_RCVRET_CON_IDX_0_LO     = 0x0284u
let MAILBOX_SNDHOST_PROD_IDX_0      = 0x0300u
let MAILBOX_SNDHOST_PROD_IDX_0_LO   = 0x0304u

// Ethernet MAC registers (0x0400..0x05FF)
let MAC_MODE                        = 0x0400u
let MAC_MODE_HALF_DUPLEX            = 0x00000002u
let MAC_MODE_PORT_MODE_MASK         = 0x0000000Cu
let MAC_MODE_PORT_MODE_MII          = 0x00000004u
let MAC_MODE_PORT_MODE_GMII         = 0x00000008u
let MAC_MODE_PORT_INT_LPBACK        = 0x00000010u
let MAC_MODE_TAGGED_MAC_CTRL        = 0x00000080u
let MAC_MODE_TX_BURSTING            = 0x00000100u
let MAC_MODE_FHDE_ENABLE            = 0x00000200u
let MAC_MODE_RDE_ENABLE             = 0x00000400u
let MAC_MODE_TDE_ENABLE             = 0x00000800u
let MAC_MODE_LINK_POLARITY          = 0x00100000u
let MAC_MODE_TXSTAT_ENABLE          = 0x00800000u
let MAC_MODE_RXSTAT_ENABLE          = 0x04000000u

let MAC_STATUS                      = 0x0404u
let MAC_STATUS_PCS_SYNCED           = 0x00000001u
let MAC_STATUS_SIGNAL_DET           = 0x00000002u
let MAC_STATUS_CFG_CHANGED          = 0x00000008u
let MAC_STATUS_LNKSTATE_CHANGED     = 0x00001000u
let MAC_STATUS_MI_COMPLETION        = 0x00400000u
let MAC_STATUS_MI_INTERRUPT         = 0x00800000u

let MAC_EVENT                       = 0x0408u
let MAC_EVENT_LNKSTATE_CHANGED      = 0x00001000u
let MAC_LED_CTRL                    = 0x040Cu

let MAC_ADDR_0_HIGH                 = 0x0410u
let MAC_ADDR_0_LOW                  = 0x0414u
let MAC_ADDR_1_HIGH                 = 0x0418u
let MAC_ADDR_1_LOW                  = 0x041Cu
let MAC_ADDR_2_HIGH                 = 0x0420u
let MAC_ADDR_2_LOW                  = 0x0424u
let MAC_ADDR_3_HIGH                 = 0x0428u
let MAC_ADDR_3_LOW                  = 0x042Cu

let MAC_RX_MTU_SIZE                 = 0x043Cu
let MAC_TX_LENGTHS                  = 0x0464u
let MAC_TX_LENGTHS_DEFAULT          = 0x00002620u

// MII / PHY interface
let MAC_MI_COM                      = 0x044Cu
let MI_COM_CMD_WRITE                = 0x04000000u
let MI_COM_CMD_READ                 = 0x08000000u
let MI_COM_READ_FAILED              = 0x10000000u
let MI_COM_START                    = 0x20000000u
let MI_COM_BUSY                     = 0x20000000u
let MI_COM_PHY_ADDR_SHIFT           = 21
let MI_COM_REG_ADDR_SHIFT           = 16
let MI_COM_DATA_MASK                = 0x0000FFFFu

let MAC_MI_STAT                     = 0x0450u
let MAC_MI_STAT_LNKSTAT_ATTN_ENAB   = 0x00000001u
let MAC_MI_MODE                     = 0x0454u
let MAC_MI_MODE_BASE                = 0x000C0000u
let MAC_MI_MODE_PORT_POLL           = 0x00000010u

let MAC_TX_MODE                     = 0x045Cu
let TX_MODE_RESET                   = 0x00000001u
let TX_MODE_ENABLE                  = 0x00000002u

let MAC_RX_MODE                     = 0x0468u
let RX_MODE_RESET                   = 0x00000001u
let RX_MODE_ENABLE                  = 0x00000002u
let RX_MODE_PROMISC                 = 0x00000100u
let RX_MODE_KEEP_VLAN_TAG           = 0x00000400u

let MAC_HASH_REG_0                  = 0x0470u
let MAC_HASH_REG_1                  = 0x0474u
let MAC_HASH_REG_2                  = 0x0478u
let MAC_HASH_REG_3                  = 0x047Cu

// Send / Receive Engine Control
let SNDDATAI_MODE                   = 0x0C00u
let SNDDATAI_MODE_ENABLE            = 0x00000002u
let SNDBDS_MODE                     = 0x1400u
let SNDBDS_MODE_ENABLE              = 0x00000002u
let SNDBDI_MODE                     = 0x1800u
let SNDBDI_MODE_ENABLE              = 0x00000002u
let SNDBDC_MODE                     = 0x1C00u
let SNDBDC_MODE_ENABLE              = 0x00000002u

let RXLP_MODE                       = 0x2000u
let RXLP_MODE_ENABLE                = 0x00000002u
let RXLIST_PLACE_MODE               = 0x2400u
let RCVDBDI_STD_BD                  = 0x2450u // 4 dwords: hi, lo, len_flags, nic_addr
let RCVBDI_MODE                     = 0x2C00u
let RCVBDI_MODE_ENABLE              = 0x00000002u
let RCVDBDI_MODE                    = 0x3000u
let RCVDBDI_MODE_ENABLE             = 0x00000002u
let RCVDBDI_MODE_LRG_RING_SZ        = 0x00010000u
let RCVBDC_MODE                     = 0x3400u
let RCVBDC_MODE_ENABLE              = 0x00000002u
let RCVBDC_MODE_BD_PRIORITY         = 0x00000004u

// Host Coalescing (0x3C00..0x3CFF)
let HOSTCC_MODE                     = 0x3C00u
let HOSTCC_MODE_ENABLE              = 0x00000002u
let HOSTCC_MODE_NOW                 = 0x00000008u
let HOSTCC_MODE_CLRTICK_RXBD        = 0x00000010u
let HOSTCC_MODE_CLRTICK_TXBD        = 0x00000020u
let HOSTCC_MODE_64BYTE              = 0x00000080u
let HOSTCC_RXCOL_TICKS              = 0x3C08u
let HOSTCC_TXCOL_TICKS              = 0x3C0Cu
let HOSTCC_RXMAX_FRAMES             = 0x3C10u
let HOSTCC_TXMAX_FRAMES             = 0x3C14u
let HOSTCC_STATBLCK_TICKS           = 0x3C28u
let HOSTCC_STATUS_BLK_HOST_ADDR_HI  = 0x3C38u
let HOSTCC_STATUS_BLK_HOST_ADDR_LO  = 0x3C3Cu
let HOSTCC_STATBLCK_BASE_ADDR       = 0x3C44u
let HOSTCC_FLOW_ATTN                = 0x3C48u

// Memory Arbiter, Buffer Manager, Read/Write DMA
let MEMARB_MODE                     = 0x4000u
let MEMARB_MODE_ENABLE              = 0x00000002u
let BUFMGR_MODE                     = 0x4400u
let BUFMGR_MODE_ENABLE              = 0x00000002u
let RDMAC_MODE                      = 0x4800u
let RDMAC_MODE_ENABLE               = 0x00000002u
let WDMAC_MODE                      = 0x4C00u
let WDMAC_MODE_ENABLE               = 0x00000002u

// GRC / General Reset Control (0x6800..0x68FF)
let GRC_MODE                        = 0x6800u
let GRC_MODE_BYTE_SWAP_NONFRAME     = 0x00000001u
let GRC_MODE_WORD_SWAP_NONFRAME     = 0x00000002u
let GRC_MODE_BYTE_SWAP_DATA         = 0x00000010u
let GRC_MODE_WORD_SWAP_DATA         = 0x00000020u
let GRC_MODE_NO_TX_PHDR_CSUM        = 0x00100000u
let GRC_MODE_NO_RX_PHDR_CSUM        = 0x00800000u
let GRC_MODE_HOST_SENDBDS           = 0x00020000u
let GRC_MODE_HOST_STACKUP           = 0x00010000u
let GRC_MODE_4X_NIC_SEND_RINGS      = 0x20000000u
let GRC_MODE_DEFAULT =
    GRC_MODE_WORD_SWAP_NONFRAME
    ||| GRC_MODE_BYTE_SWAP_DATA
    ||| GRC_MODE_WORD_SWAP_DATA
    ||| GRC_MODE_HOST_STACKUP
    ||| GRC_MODE_HOST_SENDBDS
    ||| GRC_MODE_NO_TX_PHDR_CSUM
    ||| GRC_MODE_NO_RX_PHDR_CSUM

let GRC_MISC_CFG                    = 0x6804u
let GRC_MISC_CFG_CORECLK_RESET      = 0x00000001u
let GRC_MISC_CFG_KEEP_GPHY_POWER    = 0x04000000u
let GRC_MISC_CFG_DISABLE_GRC_RESET_ON_PCIE_BLOCK = 0x20000000u

let MISC_LOCAL_CTRL                 = 0x6808u
let GRC_LCLCTRL_INT_ON_ATTN         = 0x00000004u
let GRC_LCLCTRL_AUTO_SEEPROM        = 0x01000000u

let GRC_FASTBOOT_PC                 = 0x6894u
let DMAC_MODE                       = 0x6C00u

// NVM / OTP registers (0x7000..0x7024)
let NVM_CMD                         = 0x7000u
let NVM_CMD_RESET                   = 0x00000001u
let NVM_CMD_DONE                    = 0x00000008u
let NVM_CMD_DOIT                    = 0x00000010u
let NVM_CMD_RD                      = 0x00000000u
let NVM_CMD_FIRST                   = 0x00000080u
let NVM_CMD_LAST                    = 0x00000100u
let NVM_STAT                        = 0x7004u
let NVM_WRITE                       = 0x7008u
let NVM_ADDR                        = 0x700Cu
let NVM_READ                        = 0x7010u
let NVM_CFG1                        = 0x7014u
let NVM_SWARB                       = 0x7020u
let NVM_SWARB_REQ_SET1              = 0x00000002u
let NVM_SWARB_REQ_CLR1              = 0x00000020u
let NVM_SWARB_GNT1                  = 0x00000200u
let NVM_MAC_OFFSET                  = 0x0000007Cu

// NIC SRAM direct window in BAR0 (0x8000..0xFFFF -> NIC SRAM 0x0000..0x7FFF)
let TG3_SRAM_WIN_BASE               = 0x8000u
let NIC_SRAM_SEND_RCB               = 0x0100u // TX ring 0 RCB (16 B)
let NIC_SRAM_RCV_RET_RCB            = 0x0200u // RX return ring 0 RCB (16 B)
let NIC_SRAM_TX_RING_BASE           = 0x4000u
let NIC_SRAM_STD_RING_BASE          = 0x6000u
let NIC_SRAM_STATUS_BLK_BASE        = 0x0B00u

// Standard MII / Broadcom GPHY registers
let PHY_ADDR_DEFAULT                = 1
let MII_BMCR                        = 0x00
let MII_BMSR                        = 0x01
let MII_PHYSID1                     = 0x02
let MII_PHYSID2                     = 0x03
let MII_ADVERTISE                   = 0x04
let MII_LPA                         = 0x05
let MII_CTRL1000                    = 0x09
let MII_STAT1000                    = 0x0A
let MII_BCM54XX_AUX_STAT            = 0x19

let BMCR_RESET                      = 0x8000us
let BMCR_ANENABLE                   = 0x1000us
let BMCR_ANRESTART                  = 0x0200us
let BMCR_FULLDPLX                   = 0x0100us
let BMCR_SPEED1000                  = 0x0040us

let BMSR_LSTATUS                    = 0x0004us
let BMSR_ANEGCOMPLETE               = 0x0020us

let ADVERTISE_ALL_10_100            = 0x01E1us // 10/100 HD/FD + CSMA
let ADVERTISE_1000FULL              = 0x0200us
let ADVERTISE_1000HALF              = 0x0100us

// Broadcom AUX_STAT (0x19) HCD link speed codes (bits 10:8)
let AUX_STAT_LINK_STATUS            = 0x0004us
let AUX_STAT_SPEED_MASK             = 0x0700us
let AUX_STAT_1000FULL               = 0x0700us
let AUX_STAT_1000HALF               = 0x0600us
let AUX_STAT_100FULL                = 0x0500us
let AUX_STAT_100HALF                = 0x0300us
let AUX_STAT_10FULL                 = 0x0200us
let AUX_STAT_10HALF                 = 0x0100us

// Descriptor & Status Block geometry
let TX_BD_SIZE                      = 16
let RX_BD_SIZE                      = 32
let STATUS_BLK_SIZE                 = 64

let TXD_FLAG_TCPUDP_CSUM            = 0x0001u
let TXD_FLAG_IP_CSUM                = 0x0002u
let TXD_FLAG_END                    = 0x0004u
let TXD_FLAG_VLAN                   = 0x0040u
let TXD_FLAG_COAL_NOW               = 0x0080u

let RXD_FLAG_END                    = 0x0004u
let RXD_FLAG_JUMBO                  = 0x0020u
let RXD_FLAG_VLAN                   = 0x0040u
let RXD_FLAG_ERROR                  = 0x0400u
let RXD_FLAG_IP_CSUM                = 0x1000u
let RXD_FLAG_TCPUDP_CSUM            = 0x2000u

let SD_STATUS_UPDATED               = 0x00000001u
let SD_STATUS_LINK_CHG              = 0x00000002u
let SD_STATUS_ERROR                 = 0x00000004u

let DEFAULT_TX_RING_LEN             = 64
let DEFAULT_RX_RING_LEN             = 64
let DEFAULT_RX_RET_RING_LEN         = 64
let DEFAULT_BUF_SIZE                = 2048
let MAX_FRAME_LEN                   = 1522
let POLL_LIMIT                      = 4096

// ============================================================================
// Abstract hardware interfaces (no raw pointers, no #if)
// ============================================================================

type Tg3Bus = {
    Read32: uint32 -> uint32
    Write32: uint32 -> uint32 -> unit
}

type Tg3DmaOps = {
    ReadMem: uint64 -> byte[] -> int -> int -> bool
    WriteMem: uint64 -> byte[] -> int -> int -> bool
    Wmb: unit -> unit
    Rmb: unit -> unit
}

type Tg3PciOps = {
    Read16: int -> uint16
    Write16: int -> uint16 -> unit
    Read32: int -> uint32
    Write32: int -> uint32 -> unit
}

// ============================================================================
// Domain types
// ============================================================================

type Tg3Error =
    | ErrBadVendor of uint16
    | ErrBadDevice of uint16
    | ErrBadClass of uint32
    | ErrResetTimeout
    | ErrNvmTimeout
    | ErrInvalidMac
    | ErrMiiTimeout of int
    | ErrMiiReadFailed of int
    | ErrInvalidRingSize of int
    | ErrRingNotInit
    | ErrRingFull
    | ErrInvalidLength of int
    | ErrDmaFailed

type Tg3Result<'T> =
    | Tg3Ok of 'T
    | Tg3Err of Tg3Error

[<Struct>]
type Tg3LinkState = {
    Up: bool
    SpeedMbps: int
    FullDuplex: bool
}

[<Struct>]
type Tg3HwStatus = {
    Status: uint32
    Tag: uint32
    RxStdConsumer: uint16
    TxConsumer: uint16
    RxRetProducer: uint16
}

[<Struct>]
type Tg3RxMeta = {
    OpaqueIdx: int
    FrameLen: int
    Flags: uint16
    ErrVlan: uint32
    IpCsumOk: bool
    L4CsumOk: bool
    HasError: bool
}

type Tg3State = {
    Bus: Tg3Bus
    Dma: Tg3DmaOps
    Pci: Tg3PciOps
    Mac: byte[]
    mutable DeviceId: uint16
    mutable AsicRev: uint32
    mutable PhyId: int
    mutable Link: Tg3LinkState
    // Status block (64 B)
    mutable StatusBase: uint64
    mutable LastStatusTag: uint32
    // TX Send BD ring
    mutable TxRingBase: uint64
    mutable TxBufBase: uint64
    mutable TxBufStride: int
    mutable TxRingLen: int
    mutable TxProd: int
    mutable TxCons: int
    // Standard RX producer ring
    mutable RxStdRingBase: uint64
    mutable RxStdBufBase: uint64
    mutable RxStdBufStride: int
    mutable RxStdRingLen: int
    mutable RxStdProd: int
    // RX return ring
    mutable RxRetRingBase: uint64
    mutable RxRetRingLen: int
    mutable RxRetCons: int
    // Counters & state
    mutable Initialized: bool
    mutable TxSubmitted: uint64
    mutable TxCompleted: uint64
    mutable RxReceived: uint64
    mutable IrqAcks: uint64
    // Pre-allocated zero-allocation hot-path scratch buffers & parsed outputs
    StatusScratch: byte[]
    TxDescScratch: byte[]
    RxDescScratch: byte[]
    mutable LastStatus: Tg3HwStatus
    mutable LastRxMeta: Tg3RxMeta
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

let private isPow2 (n: int) : bool = n >= 8 && n <= 512 && (n &&& (n - 1)) = 0

let isSupportedDevice (did: uint16) : bool =
    did = PCI_DEVICE_ID_BCM57766
    || did = PCI_DEVICE_ID_BCM57762
    || did = PCI_DEVICE_ID_BCM57765
    || did = PCI_DEVICE_ID_BCM57760

let createState (bus: Tg3Bus) (dma: Tg3DmaOps) (pci: Tg3PciOps) : Tg3State =
    { Bus = bus
      Dma = dma
      Pci = pci
      Mac = Array.zeroCreate<byte> 6
      DeviceId = 0us
      AsicRev = 0u
      PhyId = PHY_ADDR_DEFAULT
      Link = { Up = false; SpeedMbps = 0; FullDuplex = false }
      StatusBase = 0UL
      LastStatusTag = 0u
      TxRingBase = 0UL
      TxBufBase = 0UL
      TxBufStride = 0
      TxRingLen = 0
      TxProd = 0
      TxCons = 0
      RxStdRingBase = 0UL
      RxStdBufBase = 0UL
      RxStdBufStride = 0
      RxStdRingLen = 0
      RxStdProd = 0
      RxRetRingBase = 0UL
      RxRetRingLen = 0
      RxRetCons = 0
      Initialized = false
      TxSubmitted = 0UL
      TxCompleted = 0UL
      RxReceived = 0UL
      IrqAcks = 0UL
      StatusScratch = Array.zeroCreate<byte> STATUS_BLK_SIZE
      TxDescScratch = Array.zeroCreate<byte> TX_BD_SIZE
      RxDescScratch = Array.zeroCreate<byte> RX_BD_SIZE
      LastStatus = { Status = 0u; Tag = 0u; RxStdConsumer = 0us; TxConsumer = 0us; RxRetProducer = 0us }
      LastRxMeta = { OpaqueIdx = 0; FrameLen = 0; Flags = 0us; ErrVlan = 0u; IpCsumOk = false; L4CsumOk = false; HasError = false } }

// ============================================================================
// Direct & Indirect MMIO / NIC SRAM Register Access
// ============================================================================

let rd32 (st: Tg3State) (reg: uint32) : uint32 = st.Bus.Read32 reg
let wr32 (st: Tg3State) (reg: uint32) (v: uint32) = st.Bus.Write32 reg v

/// PCI config-space indirect register read (used before BAR0 is ready or across reset).
let indirectRd32 (st: Tg3State) (reg: uint32) : uint32 =
    st.Pci.Write32 TG3PCI_REG_BASE_ADDR reg
    st.Pci.Read32 TG3PCI_REG_DATA

/// PCI config-space indirect register write.
let indirectWr32 (st: Tg3State) (reg: uint32) (v: uint32) =
    st.Pci.Write32 TG3PCI_REG_BASE_ADDR reg
    st.Pci.Write32 TG3PCI_REG_DATA v

/// NIC internal SRAM write via direct BAR0 memory window (0x8000..0xFFFF).
let sramWr32 (st: Tg3State) (sramOff: uint32) (v: uint32) =
    wr32 st (TG3_SRAM_WIN_BASE + (sramOff &&& 0x7FFFu)) v

/// NIC internal SRAM read via direct BAR0 memory window (0x8000..0xFFFF).
let sramRd32 (st: Tg3State) (sramOff: uint32) : uint32 =
    rd32 st (TG3_SRAM_WIN_BASE + (sramOff &&& 0x7FFFu))

/// NIC internal SRAM write via PCI indirect MEM_WIN_BASE_ADDR / MEM_WIN_DATA.
let memWinWr32 (st: Tg3State) (sramOff: uint32) (v: uint32) =
    st.Pci.Write32 TG3PCI_MEM_WIN_BASE_ADDR sramOff
    st.Pci.Write32 TG3PCI_MEM_WIN_DATA v

/// NIC internal SRAM read via PCI indirect MEM_WIN_BASE_ADDR / MEM_WIN_DATA.
let memWinRd32 (st: Tg3State) (sramOff: uint32) : uint32 =
    st.Pci.Write32 TG3PCI_MEM_WIN_BASE_ADDR sramOff
    st.Pci.Read32 TG3PCI_MEM_WIN_DATA

// ============================================================================
// PCI Probe, Chip Reset & 64-bit DMA Enable
// ============================================================================

let probePci (st: Tg3State) : Tg3Result<uint16> =
    let vid = st.Pci.Read16 PCI_CFG_VENDOR_ID
    let did = st.Pci.Read16 PCI_CFG_DEVICE_ID
    let cls = (st.Pci.Read32 PCI_CFG_CLASS_REV) >>> 8
    if vid <> PCI_VENDOR_ID_BROADCOM then Tg3Err (ErrBadVendor vid)
    elif not (isSupportedDevice did) then Tg3Err (ErrBadDevice did)
    elif cls <> PCI_CLASS_NET_ETHERNET then Tg3Err (ErrBadClass cls)
    else
        let cmd = (st.Pci.Read16 PCI_CFG_COMMAND) ||| PCI_CMD_MEM ||| PCI_CMD_BUS_MASTER
        st.Pci.Write16 PCI_CFG_COMMAND cmd
        st.DeviceId <- did
        st.AsicRev <- st.Pci.Read32 TG3PCI_PRODID_ASICREV
        Tg3Ok (st.Pci.Read16 PCI_CFG_COMMAND)

let maskInterrupts (st: Tg3State) =
    let mhc = st.Pci.Read32 TG3PCI_MISC_HOST_CTRL
    st.Pci.Write32 TG3PCI_MISC_HOST_CTRL (mhc ||| MISC_HOST_CTRL_MASK_PCI_INT)
    wr32 st MAILBOX_INTERRUPT_0_LO 0x00000001u

let ackInterrupt (st: Tg3State) (tag: uint32) =
    // Tagged status ack: write (tag << 24) to MAILBOX_INTERRUPT_0_LO to re-enable IRQ
    let mhc = st.Pci.Read32 TG3PCI_MISC_HOST_CTRL
    st.Pci.Write32 TG3PCI_MISC_HOST_CTRL (mhc &&& ~~~MISC_HOST_CTRL_MASK_PCI_INT)
    wr32 st MAILBOX_INTERRUPT_0_LO ((tag &&& 0xFFu) <<< 24)
    st.LastStatusTag <- tag &&& 0xFFu
    st.IrqAcks <- st.IrqAcks + 1UL

/// Full Tigon3 GRC chip reset (tg3_chip_reset):
/// masks IRQs, asserts GRC_MISC_CFG_CORECLK_RESET with KEEP_GPHY_POWER,
/// polls completion, restores MISC_HOST_CTRL, MEMARB_MODE, DMA_RW_CTRL, GRC_MODE.
let resetChip (st: Tg3State) : Tg3Result<unit> =
    maskInterrupts st
    st.Pci.Write32 TG3PCI_MISC_HOST_CTRL MISC_HOST_CTRL_DEFAULT
    wr32 st MEMARB_MODE MEMARB_MODE_ENABLE

    // Stop TX/RX engines before core clock reset
    wr32 st MAC_RX_MODE 0u
    wr32 st MAC_TX_MODE 0u
    wr32 st HOSTCC_MODE 0u
    wr32 st RDMAC_MODE 0u
    wr32 st WDMAC_MODE 0u

    // Assert GRC core clock reset while preserving GPHY power (BCM57766 Apple requirement)
    wr32 st GRC_FASTBOOT_PC 0u
    let rstVal =
        GRC_MISC_CFG_CORECLK_RESET
        ||| GRC_MISC_CFG_KEEP_GPHY_POWER
        ||| GRC_MISC_CFG_DISABLE_GRC_RESET_ON_PCIE_BLOCK
    wr32 st GRC_MISC_CFG rstVal

    let mutable tries = 0
    let mutable doneRst = false
    while tries < POLL_LIMIT && not doneRst do
        let v = rd32 st GRC_MISC_CFG
        if (v &&& GRC_MISC_CFG_CORECLK_RESET) = 0u && v <> 0xFFFFFFFFu then
            doneRst <- true
        else
            tries <- tries + 1

    if not doneRst then
        Tg3Err ErrResetTimeout
    else
        // Re-enable PCI host control, indirect access, tagged status, 64-bit DMA & GRC mode
        st.Pci.Write32 TG3PCI_MISC_HOST_CTRL MISC_HOST_CTRL_DEFAULT
        st.Pci.Write32 TG3PCI_MEM_WIN_BASE_ADDR 0u
        st.Pci.Write32 TG3PCI_DMA_RW_CTRL DMA_RWCTRL_DEFAULT
        wr32 st MEMARB_MODE MEMARB_MODE_ENABLE
        wr32 st GRC_MODE GRC_MODE_DEFAULT
        wr32 st MISC_LOCAL_CTRL (GRC_LCLCTRL_INT_ON_ATTN ||| GRC_LCLCTRL_AUTO_SEEPROM)
        st.TxProd <- 0
        st.TxCons <- 0
        st.RxStdProd <- 0
        st.RxRetCons <- 0
        st.LastStatusTag <- 0u
        Tg3Ok ()

// ============================================================================
// NVM / OTP MAC Address Read & Programming
// ============================================================================

let private isValidMac (m: byte[]) : bool =
    let allZero = m.[0] = 0uy && m.[1] = 0uy && m.[2] = 0uy && m.[3] = 0uy && m.[4] = 0uy && m.[5] = 0uy
    let allFF = m.[0] = 0xFFuy && m.[1] = 0xFFuy && m.[2] = 0xFFuy && m.[3] = 0xFFuy && m.[4] = 0xFFuy && m.[5] = 0xFFuy
    let multicast = (m.[0] &&& 1uy) <> 0uy
    not allZero && not allFF && not multicast

let nvmRead32 (st: Tg3State) (nvmOff: uint32) : Tg3Result<uint32> =
    wr32 st NVM_SWARB NVM_SWARB_REQ_SET1
    let mutable tries = 0
    while tries < POLL_LIMIT && (rd32 st NVM_SWARB &&& NVM_SWARB_GNT1) = 0u do
        tries <- tries + 1
    if tries >= POLL_LIMIT then
        Tg3Err ErrNvmTimeout
    else
        wr32 st NVM_CMD NVM_CMD_DONE
        wr32 st NVM_ADDR nvmOff
        wr32 st NVM_CMD (NVM_CMD_DOIT ||| NVM_CMD_RD ||| NVM_CMD_FIRST ||| NVM_CMD_LAST)
        tries <- 0
        while tries < POLL_LIMIT && (rd32 st NVM_CMD &&& NVM_CMD_DONE) = 0u do
            tries <- tries + 1
        let data = rd32 st NVM_READ
        wr32 st NVM_SWARB NVM_SWARB_REQ_CLR1
        if tries >= POLL_LIMIT then Tg3Err ErrNvmTimeout
        else Tg3Ok data

let readMacAddress (st: Tg3State) : Tg3Result<byte[]> =
    let hi = rd32 st MAC_ADDR_0_HIGH
    let lo = rd32 st MAC_ADDR_0_LOW
    st.Mac.[0] <- byte ((hi >>> 8) &&& 0xFFu)
    st.Mac.[1] <- byte (hi &&& 0xFFu)
    st.Mac.[2] <- byte ((lo >>> 24) &&& 0xFFu)
    st.Mac.[3] <- byte ((lo >>> 16) &&& 0xFFu)
    st.Mac.[4] <- byte ((lo >>> 8) &&& 0xFFu)
    st.Mac.[5] <- byte (lo &&& 0xFFu)
    if isValidMac st.Mac then
        Tg3Ok st.Mac
    else
        // Fallback to NVM/OTP MAC storage at offset 0x7C
        match nvmRead32 st NVM_MAC_OFFSET, nvmRead32 st (NVM_MAC_OFFSET + 4u) with
        | Tg3Ok w0, Tg3Ok w1 ->
            st.Mac.[0] <- byte ((w0 >>> 8) &&& 0xFFu)
            st.Mac.[1] <- byte (w0 &&& 0xFFu)
            st.Mac.[2] <- byte ((w1 >>> 24) &&& 0xFFu)
            st.Mac.[3] <- byte ((w1 >>> 16) &&& 0xFFu)
            st.Mac.[4] <- byte ((w1 >>> 8) &&& 0xFFu)
            st.Mac.[5] <- byte (w1 &&& 0xFFu)
            if isValidMac st.Mac then Tg3Ok st.Mac else Tg3Err ErrInvalidMac
        | Tg3Err e, _ -> Tg3Err e
        | _, Tg3Err e -> Tg3Err e

let programMacAddress (st: Tg3State) (mac: byte[]) =
    let hi = (uint32 mac.[0] <<< 8) ||| uint32 mac.[1]
    let lo = (uint32 mac.[2] <<< 24) ||| (uint32 mac.[3] <<< 16) ||| (uint32 mac.[4] <<< 8) ||| uint32 mac.[5]
    for i in 0 .. 3 do
        wr32 st (MAC_ADDR_0_HIGH + uint32 (i * 8)) hi
        wr32 st (MAC_ADDR_0_LOW + uint32 (i * 8)) lo

// ============================================================================
// MII / Broadcom GPHY Access, Gigabit Auto-Neg & Link State
// ============================================================================

let phyRead (st: Tg3State) (reg: int) : Tg3Result<uint16> =
    let cmd =
        MI_COM_START
        ||| MI_COM_CMD_READ
        ||| (uint32 (st.PhyId &&& 0x1F) <<< MI_COM_PHY_ADDR_SHIFT)
        ||| (uint32 (reg &&& 0x1F) <<< MI_COM_REG_ADDR_SHIFT)
    wr32 st MAC_MI_COM cmd
    let mutable tries = 0
    let mutable v = MI_COM_BUSY
    while tries < POLL_LIMIT && (v &&& MI_COM_BUSY) <> 0u do
        v <- rd32 st MAC_MI_COM
        tries <- tries + 1
    if (v &&& MI_COM_BUSY) <> 0u then Tg3Err (ErrMiiTimeout reg)
    elif (v &&& MI_COM_READ_FAILED) <> 0u then Tg3Err (ErrMiiReadFailed reg)
    else Tg3Ok (uint16 (v &&& MI_COM_DATA_MASK))

let phyWrite (st: Tg3State) (reg: int) (value: uint16) : Tg3Result<unit> =
    let cmd =
        MI_COM_START
        ||| MI_COM_CMD_WRITE
        ||| (uint32 (st.PhyId &&& 0x1F) <<< MI_COM_PHY_ADDR_SHIFT)
        ||| (uint32 (reg &&& 0x1F) <<< MI_COM_REG_ADDR_SHIFT)
        ||| uint32 value
    wr32 st MAC_MI_COM cmd
    let mutable tries = 0
    let mutable v = MI_COM_BUSY
    while tries < POLL_LIMIT && (v &&& MI_COM_BUSY) <> 0u do
        v <- rd32 st MAC_MI_COM
        tries <- tries + 1
    if (v &&& MI_COM_BUSY) <> 0u then Tg3Err (ErrMiiTimeout reg)
    else Tg3Ok ()

/// Configures Broadcom GPHY for 10/100/1000 Mbps auto-negotiation & restarts AN.
let phyInitGigabit (st: Tg3State) : Tg3Result<unit> =
    wr32 st MAC_MI_MODE MAC_MI_MODE_BASE
    wr32 st MAC_MI_STAT MAC_MI_STAT_LNKSTAT_ATTN_ENAB
    match phyWrite st MII_ADVERTISE ADVERTISE_ALL_10_100 with
    | Tg3Err e -> Tg3Err e
    | Tg3Ok () ->
        match phyWrite st MII_CTRL1000 (ADVERTISE_1000FULL ||| ADVERTISE_1000HALF) with
        | Tg3Err e -> Tg3Err e
        | Tg3Ok () ->
            phyWrite st MII_BMCR (BMCR_ANENABLE ||| BMCR_ANRESTART)

/// Polls PHY BMSR + Broadcom AUX_STAT (0x19) and updates MAC_MODE GMII/MII & duplex.
let pollLink (st: Tg3State) : Tg3Result<Tg3LinkState> =
    // Read BMSR twice (link-down bit is latched low per IEEE 802.3)
    match phyRead st MII_BMSR with
    | Tg3Err e -> Tg3Err e
    | Tg3Ok _ ->
        match phyRead st MII_BMSR with
        | Tg3Err e -> Tg3Err e
        | Tg3Ok bmsr ->
            if (bmsr &&& BMSR_LSTATUS) = 0us then
                let ls = { Up = false; SpeedMbps = 0; FullDuplex = false }
                st.Link <- ls
                Tg3Ok ls
            else
                match phyRead st MII_BCM54XX_AUX_STAT with
                | Tg3Err e -> Tg3Err e
                | Tg3Ok aux ->
                    let speed, full =
                        match aux &&& AUX_STAT_SPEED_MASK with
                        | x when x = AUX_STAT_1000FULL -> 1000, true
                        | x when x = AUX_STAT_1000HALF -> 1000, false
                        | x when x = AUX_STAT_100FULL  -> 100, true
                        | x when x = AUX_STAT_100HALF  -> 100, false
                        | x when x = AUX_STAT_10FULL   -> 10, true
                        | x when x = AUX_STAT_10HALF   -> 10, false
                        | _ -> 1000, true
                    let curMode = rd32 st MAC_MODE
                    let portBits = if speed = 1000 then MAC_MODE_PORT_MODE_GMII else MAC_MODE_PORT_MODE_MII
                    let dupBits = if full then 0u else MAC_MODE_HALF_DUPLEX
                    let nextMode =
                        (curMode &&& ~~~(MAC_MODE_PORT_MODE_MASK ||| MAC_MODE_HALF_DUPLEX))
                        ||| portBits ||| dupBits
                    wr32 st MAC_MODE nextMode
                    // Acknowledge latched link-change status bit
                    wr32 st MAC_STATUS (MAC_STATUS_LNKSTATE_CHANGED ||| MAC_STATUS_CFG_CHANGED)
                    let ls = { Up = true; SpeedMbps = speed; FullDuplex = full }
                    st.Link <- ls
                    Tg3Ok ls

// ============================================================================
// Ring Initialization & Hardware Start (Status Block + TX + RX Std + RX Ret)
// ============================================================================

let initStatusBlock (st: Tg3State) (statusBase: uint64) : Tg3Result<unit> =
    if statusBase = 0UL then Tg3Err ErrDmaFailed
    else
        st.StatusBase <- statusBase
        for i in 0 .. STATUS_BLK_SIZE - 1 do st.StatusScratch.[i] <- 0uy
        if not (st.Dma.WriteMem statusBase st.StatusScratch 0 STATUS_BLK_SIZE) then
            Tg3Err ErrDmaFailed
        else
            wr32 st HOSTCC_STATUS_BLK_HOST_ADDR_HI (uint32 (statusBase >>> 32))
            wr32 st HOSTCC_STATUS_BLK_HOST_ADDR_LO (uint32 (statusBase &&& 0xFFFFFFFFUL))
            wr32 st HOSTCC_STATBLCK_BASE_ADDR NIC_SRAM_STATUS_BLK_BASE
            Tg3Ok ()

let initTxRing (st: Tg3State) (ringBase: uint64) (bufBase: uint64) (bufStride: int) (ringLen: int) : Tg3Result<unit> =
    if not (isPow2 ringLen) then Tg3Err (ErrInvalidRingSize ringLen)
    elif ringBase = 0UL then Tg3Err ErrDmaFailed
    else
        st.TxRingBase <- ringBase
        st.TxBufBase <- bufBase
        st.TxBufStride <- bufStride
        st.TxRingLen <- ringLen
        st.TxProd <- 0
        st.TxCons <- 0
        for i in 0 .. TX_BD_SIZE - 1 do st.TxDescScratch.[i] <- 0uy
        let mutable ok = true
        for i in 0 .. ringLen - 1 do
            if ok then
                ok <- st.Dma.WriteMem (ringBase + uint64 (i * TX_BD_SIZE)) st.TxDescScratch 0 TX_BD_SIZE
        if not ok then Tg3Err ErrDmaFailed
        else
            // Program TX Ring 0 RCB in NIC SRAM (0x0100 -> BAR0 0x8100)
            sramWr32 st (NIC_SRAM_SEND_RCB + 0u) (uint32 (ringBase >>> 32))
            sramWr32 st (NIC_SRAM_SEND_RCB + 4u) (uint32 (ringBase &&& 0xFFFFFFFFUL))
            sramWr32 st (NIC_SRAM_SEND_RCB + 8u) (uint32 ringLen <<< 16)
            sramWr32 st (NIC_SRAM_SEND_RCB + 12u) NIC_SRAM_TX_RING_BASE
            wr32 st MAILBOX_SNDHOST_PROD_IDX_0_LO 0u
            Tg3Ok ()

let initRxStdRing (st: Tg3State) (ringBase: uint64) (bufBase: uint64) (bufStride: int) (ringLen: int) : Tg3Result<unit> =
    if not (isPow2 ringLen) then Tg3Err (ErrInvalidRingSize ringLen)
    elif ringBase = 0UL then Tg3Err ErrDmaFailed
    else
        st.RxStdRingBase <- ringBase
        st.RxStdBufBase <- bufBase
        st.RxStdBufStride <- bufStride
        st.RxStdRingLen <- ringLen
        st.RxStdProd <- 0
        for i in 0 .. RX_BD_SIZE - 1 do st.RxDescScratch.[i] <- 0uy
        let mutable ok = true
        for i in 0 .. ringLen - 1 do
            if ok then
                ok <- st.Dma.WriteMem (ringBase + uint64 (i * RX_BD_SIZE)) st.RxDescScratch 0 RX_BD_SIZE
        if not ok then Tg3Err ErrDmaFailed
        else
            // Program Standard RX Producer Ring RCB at RCVDBDI_STD_BD (0x2450)
            wr32 st (RCVDBDI_STD_BD + 0u) (uint32 (ringBase >>> 32))
            wr32 st (RCVDBDI_STD_BD + 4u) (uint32 (ringBase &&& 0xFFFFFFFFUL))
            wr32 st (RCVDBDI_STD_BD + 8u) ((uint32 ringLen <<< 16) ||| (uint32 MAX_FRAME_LEN &&& 0xFFFFu))
            wr32 st (RCVDBDI_STD_BD + 12u) NIC_SRAM_STD_RING_BASE
            wr32 st MAILBOX_RCV_STD_PROD_IDX_LO 0u
            Tg3Ok ()

let initRxRetRing (st: Tg3State) (ringBase: uint64) (ringLen: int) : Tg3Result<unit> =
    if not (isPow2 ringLen) then Tg3Err (ErrInvalidRingSize ringLen)
    elif ringBase = 0UL then Tg3Err ErrDmaFailed
    else
        st.RxRetRingBase <- ringBase
        st.RxRetRingLen <- ringLen
        st.RxRetCons <- 0
        for i in 0 .. RX_BD_SIZE - 1 do st.RxDescScratch.[i] <- 0uy
        let mutable ok = true
        for i in 0 .. ringLen - 1 do
            if ok then
                ok <- st.Dma.WriteMem (ringBase + uint64 (i * RX_BD_SIZE)) st.RxDescScratch 0 RX_BD_SIZE
        if not ok then Tg3Err ErrDmaFailed
        else
            // Program RX Return Ring 0 RCB in NIC SRAM (0x0200 -> BAR0 0x8200)
            sramWr32 st (NIC_SRAM_RCV_RET_RCB + 0u) (uint32 (ringBase >>> 32))
            sramWr32 st (NIC_SRAM_RCV_RET_RCB + 4u) (uint32 (ringBase &&& 0xFFFFFFFFUL))
            sramWr32 st (NIC_SRAM_RCV_RET_RCB + 8u) (uint32 ringLen <<< 16)
            sramWr32 st (NIC_SRAM_RCV_RET_RCB + 12u) 0u
            wr32 st MAILBOX_RCVRET_CON_IDX_0_LO 0u
            Tg3Ok ()

/// Starts all BCM57766 DMA, buffer manager, host coalescing, and MAC TX/RX engines.
let startHardware (st: Tg3State) (rxCoalTicks: uint32) (txCoalTicks: uint32) (rxMaxFrames: uint32) (txMaxFrames: uint32) : Tg3Result<unit> =
    if st.StatusBase = 0UL || st.TxRingLen = 0 || st.RxStdRingLen = 0 || st.RxRetRingLen = 0 then
        Tg3Err ErrRingNotInit
    else
        programMacAddress st st.Mac
        wr32 st MAC_RX_MTU_SIZE (uint32 MAX_FRAME_LEN)
        wr32 st MAC_TX_LENGTHS MAC_TX_LENGTHS_DEFAULT
        wr32 st MAC_HASH_REG_0 0xFFFFFFFFu
        wr32 st MAC_HASH_REG_1 0xFFFFFFFFu
        wr32 st MAC_HASH_REG_2 0xFFFFFFFFu
        wr32 st MAC_HASH_REG_3 0xFFFFFFFFu

        // Enable DMA engines & buffer manager (64-bit DMA active via DMA_RW_CTRL)
        wr32 st BUFMGR_MODE BUFMGR_MODE_ENABLE
        wr32 st RDMAC_MODE RDMAC_MODE_ENABLE
        wr32 st WDMAC_MODE WDMAC_MODE_ENABLE

        // Enable RX/TX BD engines
        wr32 st RXLP_MODE RXLP_MODE_ENABLE
        wr32 st RCVBDI_MODE RCVBDI_MODE_ENABLE
        wr32 st RCVDBDI_MODE (RCVDBDI_MODE_ENABLE ||| RCVDBDI_MODE_LRG_RING_SZ)
        wr32 st RCVBDC_MODE (RCVBDC_MODE_ENABLE ||| RCVBDC_MODE_BD_PRIORITY)
        wr32 st SNDDATAI_MODE SNDDATAI_MODE_ENABLE
        wr32 st SNDBDS_MODE SNDBDS_MODE_ENABLE
        wr32 st SNDBDI_MODE SNDBDI_MODE_ENABLE
        wr32 st SNDBDC_MODE SNDBDC_MODE_ENABLE

        // Host coalescing parameters
        wr32 st HOSTCC_RXCOL_TICKS rxCoalTicks
        wr32 st HOSTCC_TXCOL_TICKS txCoalTicks
        wr32 st HOSTCC_RXMAX_FRAMES rxMaxFrames
        wr32 st HOSTCC_TXMAX_FRAMES txMaxFrames
        wr32 st HOSTCC_STATBLCK_TICKS 0u
        wr32 st HOSTCC_MODE (HOSTCC_MODE_ENABLE ||| HOSTCC_MODE_64BYTE)

        // Enable MAC TX & RX
        let portMode = if st.Link.SpeedMbps = 1000 || not st.Link.Up then MAC_MODE_PORT_MODE_GMII else MAC_MODE_PORT_MODE_MII
        wr32 st MAC_MODE (portMode ||| MAC_MODE_FHDE_ENABLE ||| MAC_MODE_RDE_ENABLE ||| MAC_MODE_TDE_ENABLE ||| MAC_MODE_TXSTAT_ENABLE ||| MAC_MODE_RXSTAT_ENABLE)
        wr32 st MAC_EVENT MAC_EVENT_LNKSTATE_CHANGED
        wr32 st MAC_TX_MODE TX_MODE_ENABLE
        wr32 st MAC_RX_MODE (RX_MODE_ENABLE ||| RX_MODE_KEEP_VLAN_TAG)

        // Unmask interrupts
        ackInterrupt st 0u
        st.Initialized <- true
        Tg3Ok ()

// ============================================================================
// Status Block Read (Zero-Alloc)
// ============================================================================

/// Zero-allocation status block read: populates `st.LastStatus` in-place.
let readStatusBlockFast (st: Tg3State) : bool =
    if st.StatusBase = 0UL then false
    else
        st.Dma.Rmb ()
        if not (st.Dma.ReadMem st.StatusBase st.StatusScratch 0 STATUS_BLK_SIZE) then false
        else
            st.LastStatus <- {
                Status = rdU32 st.StatusScratch 0
                Tag = rdU32 st.StatusScratch 4
                RxStdConsumer = rdU16 st.StatusScratch 10
                TxConsumer = rdU16 st.StatusScratch 16
                RxRetProducer = rdU16 st.StatusScratch 18
            }
            true

let readStatusBlock (st: Tg3State) : Tg3Result<Tg3HwStatus> =
    if st.StatusBase = 0UL then Tg3Err ErrRingNotInit
    elif not (readStatusBlockFast st) then Tg3Err ErrDmaFailed
    else Tg3Ok st.LastStatus

// ============================================================================
// Zero-Copy & Buffer-Copy TX Hot Path (Zero Allocations)
// ============================================================================

let txRingFree (st: Tg3State) : int =
    if st.TxRingLen = 0 then 0
    else
        let used = (st.TxProd - st.TxCons) &&& (st.TxRingLen - 1)
        (st.TxRingLen - 1) - used

/// Truly zero-allocation, zero-copy TX submission. Returns slot index >= 0 on success, < 0 on error.
let submitTxZeroCopyFast (st: Tg3State) (bufBus: uint64) (frameLen: int) (flags: uint32) (vlanTag: uint16) : int =
    if st.TxRingLen = 0 then -1
    elif frameLen <= 0 || frameLen > MAX_FRAME_LEN then -2
    elif txRingFree st <= 0 then -3
    else
        let slot = st.TxProd
        let descBus = st.TxRingBase + uint64 (slot * TX_BD_SIZE)
        wrU32 st.TxDescScratch 0 (uint32 (bufBus >>> 32))
        wrU32 st.TxDescScratch 4 (uint32 (bufBus &&& 0xFFFFFFFFUL))
        let lenFlags = (uint32 frameLen <<< 16) ||| (flags ||| TXD_FLAG_END)
        wrU32 st.TxDescScratch 8 lenFlags
        wrU32 st.TxDescScratch 12 (uint32 vlanTag)
        if not (st.Dma.WriteMem descBus st.TxDescScratch 0 TX_BD_SIZE) then -4
        else
            st.Dma.Wmb ()
            let nextProd = (slot + 1) &&& (st.TxRingLen - 1)
            st.TxProd <- nextProd
            st.TxSubmitted <- st.TxSubmitted + 1UL
            wr32 st MAILBOX_SNDHOST_PROD_IDX_0_LO (uint32 nextProd)
            slot

/// Zero-copy TX submission: programs caller's 64-bit DMA bus address directly
/// into the next Send BD and rings MAILBOX_SNDHOST_PROD_IDX_0_LO (0x0304).
let submitTxZeroCopy (st: Tg3State) (bufBus: uint64) (frameLen: int) (flags: uint32) (vlanTag: uint16) : Tg3Result<int> =
    let rc = submitTxZeroCopyFast st bufBus frameLen flags vlanTag
    if rc >= 0 then Tg3Ok rc
    elif rc = -1 then Tg3Err ErrRingNotInit
    elif rc = -2 then Tg3Err (ErrInvalidLength frameLen)
    elif rc = -3 then Tg3Err ErrRingFull
    else Tg3Err ErrDmaFailed

/// Zero-allocation copy-and-submit TX helper. Returns slot index >= 0 on success, < 0 on error.
let submitTxFrameFast (st: Tg3State) (src: byte[]) (srcOff: int) (frameLen: int) (flags: uint32) : int =
    if st.TxRingLen = 0 || st.TxBufBase = 0UL then -1
    elif frameLen <= 0 || frameLen > st.TxBufStride || frameLen > MAX_FRAME_LEN || srcOff < 0 || srcOff + frameLen > src.Length then -2
    elif txRingFree st <= 0 then -3
    else
        let slot = st.TxProd
        let bufBus = st.TxBufBase + uint64 (slot * st.TxBufStride)
        if not (st.Dma.WriteMem bufBus src srcOff frameLen) then -4
        else submitTxZeroCopyFast st bufBus frameLen flags 0us

/// Copies a frame into the pre-allocated TX ring slot buffer and submits it.
let submitTxFrame (st: Tg3State) (src: byte[]) (srcOff: int) (frameLen: int) (flags: uint32) : Tg3Result<int> =
    let rc = submitTxFrameFast st src srcOff frameLen flags
    if rc >= 0 then Tg3Ok rc
    elif rc = -1 then Tg3Err ErrRingNotInit
    elif rc = -2 then Tg3Err (ErrInvalidLength frameLen)
    elif rc = -3 then Tg3Err ErrRingFull
    else Tg3Err ErrDmaFailed

/// Zero-allocation TX completion reaper (no closure needed).
let reapTxCount (st: Tg3State) (hwTxCons: uint16) : int =
    if st.TxRingLen = 0 then 0
    else
        let mask = st.TxRingLen - 1
        let target = int hwTxCons &&& mask
        let mutable reaped = 0
        while st.TxCons <> target do
            st.TxCons <- (st.TxCons + 1) &&& mask
            st.TxCompleted <- st.TxCompleted + 1UL
            reaped <- reaped + 1
        reaped

/// Reaps completed TX descriptors up to `hwTxCons` (from Tg3HwStatus.TxConsumer).
/// Calls `onSlotDone slot` for each completed descriptor so OS drivers can release NetBufs.
let reapTxCompletions (st: Tg3State) (hwTxCons: uint16) (onSlotDone: int -> unit) : int =
    if st.TxRingLen = 0 then 0
    else
        let mask = st.TxRingLen - 1
        let target = int hwTxCons &&& mask
        let mutable reaped = 0
        while st.TxCons <> target do
            let slot = st.TxCons
            onSlotDone slot
            st.TxCons <- (slot + 1) &&& mask
            st.TxCompleted <- st.TxCompleted + 1UL
            reaped <- reaped + 1
        reaped

// ============================================================================
// Zero-Copy & Buffer-Copy RX Hot Path (Zero Allocations)
// ============================================================================

/// Zero-allocation post of a single RX buffer without ringing the mailbox. Returns slot >= 0 or < 0.
let postRxBufferNoKickFast (st: Tg3State) (bufBus: uint64) (bufLen: int) (opaqueIdx: int) : int =
    if st.RxStdRingLen = 0 then -1
    elif bufLen <= 0 || bufLen > 0xFFFF then -2
    else
        let slot = st.RxStdProd
        let descBus = st.RxStdRingBase + uint64 (slot * RX_BD_SIZE)
        wrU32 st.RxDescScratch 0 (uint32 (bufBus >>> 32))
        wrU32 st.RxDescScratch 4 (uint32 (bufBus &&& 0xFFFFFFFFUL))
        wrU32 st.RxDescScratch 8 ((uint32 slot <<< 16) ||| (uint32 bufLen &&& 0xFFFFu))
        wrU32 st.RxDescScratch 12 0u
        wrU32 st.RxDescScratch 16 0u
        wrU32 st.RxDescScratch 20 0u
        wrU32 st.RxDescScratch 24 0u
        wrU32 st.RxDescScratch 28 (uint32 opaqueIdx)
        if not (st.Dma.WriteMem descBus st.RxDescScratch 0 RX_BD_SIZE) then -4
        else
            st.RxStdProd <- (slot + 1) &&& (st.RxStdRingLen - 1)
            slot

/// Posts a single RX buffer (64-bit DMA bus address) into the Standard RX Producer ring
/// without ringing the mailbox yet (batch-friendly).
let postRxBufferNoKick (st: Tg3State) (bufBus: uint64) (bufLen: int) (opaqueIdx: int) : Tg3Result<int> =
    let rc = postRxBufferNoKickFast st bufBus bufLen opaqueIdx
    if rc >= 0 then Tg3Ok rc
    elif rc = -1 then Tg3Err ErrRingNotInit
    elif rc = -2 then Tg3Err (ErrInvalidLength bufLen)
    else Tg3Err ErrDmaFailed

/// Rings the Standard RX Producer mailbox (0x026C) after posting one or more RX buffers.
let commitRxProducer (st: Tg3State) =
    st.Dma.Wmb ()
    wr32 st MAILBOX_RCV_STD_PROD_IDX_LO (uint32 st.RxStdProd)

/// Zero-allocation post + commit of a single RX buffer. Returns slot >= 0 or < 0.
let postRxZeroCopyFast (st: Tg3State) (bufBus: uint64) (bufLen: int) (opaqueIdx: int) : int =
    let rc = postRxBufferNoKickFast st bufBus bufLen opaqueIdx
    if rc >= 0 then commitRxProducer st
    rc

/// Posts a single zero-copy RX buffer and immediately commits MAILBOX_RCV_STD_PROD_IDX_LO (0x026C).
let postRxZeroCopy (st: Tg3State) (bufBus: uint64) (bufLen: int) (opaqueIdx: int) : Tg3Result<int> =
    match postRxBufferNoKick st bufBus bufLen opaqueIdx with
    | Tg3Err e -> Tg3Err e
    | Tg3Ok slot ->
        commitRxProducer st
        Tg3Ok slot

/// Pre-fills `count` slots of the Standard RX Producer ring from the pre-allocated RxStdBufBase pool.
let refillRxStdPool (st: Tg3State) (count: int) : Tg3Result<int> =
    if st.RxStdRingLen = 0 || st.RxStdBufBase = 0UL then Tg3Err ErrRingNotInit
    else
        let n = if count > st.RxStdRingLen - 1 then st.RxStdRingLen - 1 else count
        let mutable posted = 0
        let mutable ok = true
        while posted < n && ok do
            let slot = st.RxStdProd
            let bufBus = st.RxStdBufBase + uint64 (slot * st.RxStdBufStride)
            if postRxBufferNoKickFast st bufBus st.RxStdBufStride slot >= 0 then
                posted <- posted + 1
            else
                ok <- false
        if not ok then Tg3Err ErrDmaFailed
        else
            if posted > 0 then commitRxProducer st
            Tg3Ok posted

/// Zero-allocation, zero-copy RX return reaper.
/// Returns 1 if a frame was reaped (written to `st.LastRxMeta`), 0 if ring empty, < 0 on error.
let reapRxZeroCopyFast (st: Tg3State) (hwRxRetProd: uint16) : int =
    if st.RxRetRingLen = 0 then -1
    else
        let mask = st.RxRetRingLen - 1
        let target = int hwRxRetProd &&& mask
        if st.RxRetCons = target then 0
        else
            st.Dma.Rmb ()
            let slot = st.RxRetCons
            let descBus = st.RxRetRingBase + uint64 (slot * RX_BD_SIZE)
            if not (st.Dma.ReadMem descBus st.RxDescScratch 0 RX_BD_SIZE) then -4
            else
                let idxLen = rdU32 st.RxDescScratch 8
                let typeFlags = rdU32 st.RxDescScratch 12
                let errVlan = rdU32 st.RxDescScratch 20
                let opaque = int (rdU32 st.RxDescScratch 28)
                let frameLen = int (idxLen &&& 0xFFFFu)
                let flags = uint16 (typeFlags &&& 0xFFFFu)
                let hasErr = (uint32 flags &&& RXD_FLAG_ERROR) <> 0u
                let ipOk = (uint32 flags &&& RXD_FLAG_IP_CSUM) <> 0u
                let l4Ok = (uint32 flags &&& RXD_FLAG_TCPUDP_CSUM) <> 0u
                st.RxRetCons <- (slot + 1) &&& mask
                st.RxReceived <- st.RxReceived + 1UL
                st.LastRxMeta <- {
                    OpaqueIdx = opaque
                    FrameLen = frameLen
                    Flags = flags
                    ErrVlan = errVlan
                    IpCsumOk = ipOk
                    L4CsumOk = l4Ok
                    HasError = hasErr
                }
                1

/// Reaps one completed RX descriptor from the RX Return Ring (zero-copy).
let reapRxZeroCopy (st: Tg3State) (hwRxRetProd: uint16) : Tg3Result<Tg3RxMeta option> =
    let rc = reapRxZeroCopyFast st hwRxRetProd
    if rc = 1 then Tg3Ok (Some st.LastRxMeta)
    elif rc = 0 then Tg3Ok None
    elif rc = -1 then Tg3Err ErrRingNotInit
    else Tg3Err ErrDmaFailed

/// Updates MAILBOX_RCVRET_CON_IDX_0_LO (0x0284) with the current RX return consumer index.
let commitRxReturnConsumer (st: Tg3State) =
    st.Dma.Wmb ()
    wr32 st MAILBOX_RCVRET_CON_IDX_0_LO (uint32 st.RxRetCons)

/// Truly zero-allocation RX frame reap into caller's pre-allocated byte array + pool repost.
/// Returns 1 if a frame was copied (metadata in `st.LastRxMeta`), 0 if empty, < 0 on error.
let reapRxFrameIntoFast (st: Tg3State) (hwRxRetProd: uint16) (dst: byte[]) (dstOff: int) : int =
    let rc = reapRxZeroCopyFast st hwRxRetProd
    if rc <= 0 then rc
    else
        let meta = st.LastRxMeta
        let slotIdx = meta.OpaqueIdx
        if slotIdx < 0 || slotIdx >= st.RxStdRingLen then -4
        elif meta.FrameLen > 0 && (dstOff < 0 || dstOff + meta.FrameLen > dst.Length) then -2
        else
            let bufBus = st.RxStdBufBase + uint64 (slotIdx * st.RxStdBufStride)
            if meta.FrameLen > 0 && not (st.Dma.ReadMem bufBus dst dstOff meta.FrameLen) then -4
            else
                commitRxReturnConsumer st
                if postRxZeroCopyFast st bufBus st.RxStdBufStride slotIdx >= 0 then 1 else -4

/// Reaps one RX frame into caller's pre-allocated byte array and immediately reposts
/// its pool slot to the Standard RX Producer ring.
let reapRxFrameInto (st: Tg3State) (hwRxRetProd: uint16) (dst: byte[]) (dstOff: int) : Tg3Result<Tg3RxMeta option> =
    let rc = reapRxFrameIntoFast st hwRxRetProd dst dstOff
    if rc = 1 then Tg3Ok (Some st.LastRxMeta)
    elif rc = 0 then Tg3Ok None
    elif rc = -1 then Tg3Err ErrRingNotInit
    elif rc = -2 then Tg3Err (ErrInvalidLength st.LastRxMeta.FrameLen)
    else Tg3Err ErrDmaFailed
