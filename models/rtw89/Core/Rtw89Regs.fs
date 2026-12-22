/// Realtek RTL8852AE (10ec:8852) / AX-series register offsets, bitfields,
/// firmware status enum, and PCIe AXIDMA descriptor layouts derived from
/// upstream Linux `drivers/net/wireless/realtek/rtw89/{reg.h,pci.h,fw.h,txrx.h}`.
namespace FakeRtw89

open System

/// Little-endian byte buffer helpers matching repo conventions.
module Le =
    let u8 (b: byte[]) (o: int) = if o >= 0 && o < b.Length then int b.[o] else 0
    let u16 (b: byte[]) (o: int) = u8 b o ||| (u8 b (o + 1) <<< 8)
    let u32 (b: byte[]) (o: int) = uint32 (u16 b o) ||| (uint32 (u16 b (o + 2)) <<< 16)
    let u64 (b: byte[]) (o: int) = uint64 (u32 b o) ||| (uint64 (u32 b (o + 4)) <<< 32)
    let put8 (b: byte[]) (o: int) (v: int) = b.[o] <- byte v
    let put16 (b: byte[]) (o: int) (v: int) =
        b.[o] <- byte v
        b.[o + 1] <- byte (v >>> 8)
    let put32 (b: byte[]) (o: int) (v: uint32) =
        for i in 0 .. 3 do
            b.[o + i] <- byte (v >>> (8 * i))
    let put64 (b: byte[]) (o: int) (v: uint64) =
        for i in 0 .. 7 do
            b.[o + i] <- byte (v >>> (8 * i))
    let hex (b: byte[]) =
        let sb = Text.StringBuilder(b.Length * 2)
        for x in b do sb.Append(x.ToString("x2")) |> ignore
        sb.ToString()
    let mac (b: byte[]) (o: int) =
        String.Join(":", [| for i in 0 .. 5 -> (u8 b (o + i)).ToString("x2") |])

/// RTL8852AE firmware download status (`enum rtw89_fw_dl_status` in `fw.h`).
type FwdlStatus =
    | InitialState   = 0
    | FwdlOngoing    = 1
    | ChecksumFail   = 2
    | SecurityFail   = 3
    | CvNotMatch     = 4
    | Rsvd0          = 5
    | WcpuFwdlRdy    = 6
    | WcpuFwInitRdy  = 7

/// RX/TX DMA ring identifiers modeled by this device.
type Rtw89RingId =
    | Ach0   = 0
    | Ch12   = 12
    | Rxq    = 16
    | Rpq    = 17

/// Register offsets and bit definitions for RTL8852AE (AX MAC).
module Rtw89Regs =
    // PCI identity and BAR geometry.
    let [<Literal>] PCI_VENDOR_ID_REALTEK   = 0x10ECus
    let [<Literal>] PCI_DEVICE_ID_RTL8852AE = 0x8852us
    let [<Literal>] PCI_CLASS_NET_OTHER     = 0x028000u
    let [<Literal>] BAR2_SIZE               = 0x100000UL // 1 MiB MMIO

    // System power / isolation / function enable (reg.h).
    let [<Literal>] R_AX_SYS_ISO_CTRL       = 0x0000u
    let [<Literal>] B_AX_ISO_EB2CORE        = 0x00000002u

    let [<Literal>] R_AX_SYS_FUNC_EN        = 0x0002u
    let [<Literal>] B_AX_FEN_BBRSTB         = 0x0001u
    let [<Literal>] B_AX_FEN_BB_GLB_RSTN    = 0x0002u
    let [<Literal>] B_AX_FEN_USBA_RSTN      = 0x0004u
    let [<Literal>] B_AX_FEN_MREGEN         = 0x0008u
    let [<Literal>] B_AX_FEN_CPUEN          = 0x0400u

    let [<Literal>] R_AX_SYS_PW_CTRL        = 0x0004u
    let [<Literal>] B_AX_SOP_WLFW           = 0x00000001u
    let [<Literal>] B_AX_AFSM_WLSUS_EN      = 0x00000200u
    let [<Literal>] B_AX_APDM_HPDN          = 0x00000400u
    let [<Literal>] B_AX_RDY_SYSPWR         = 0x00000100u
    let [<Literal>] B_AX_PFM_WOWL           = 0x00000008u
    let [<Literal>] B_AX_XCLK_VLD           = 0x00000010u

    // Dword at 0x0008: R_AX_SYS_CLK_CTRL (low half) and R_AX_SYS_WL_EFUSE_CTRL
    // (0x000A, high half), whose B_AX_AUTOLOAD_SUS (BIT(5)) reports autoload success.
    let [<Literal>] R_AX_SYS_CLK_CTRL       = 0x0008u
    let [<Literal>] R_AX_SYS_WL_EFUSE_CTRL  = 0x000Au
    let [<Literal>] B_AX_AUTOLOAD_SUS       = 0x0020u // BIT(5) of the 16-bit register at 0x000A

    let [<Literal>] R_AX_SYS_STATUS1        = 0x000Cu
    let [<Literal>] R_AX_PLATFORM_ENABLE    = 0x0088u
    let [<Literal>] B_AX_WCPU_EN            = 0x00000001u
    let [<Literal>] B_AX_APB_WRAP_EN        = 0x00000008u
    let [<Literal>] B_AX_PLATFORM_EN        = 0x00000080u

    // EFUSE control (reg.h: R_AX_EFUSE_CTRL = 0x0030).
    let [<Literal>] R_AX_EFUSE_CTRL         = 0x0030u
    let [<Literal>] B_AX_EF_MODE_SEL_MASK   = 0xC0000000u // GENMASK(31, 30): 0=read, 1=write, 2=autoload
    let [<Literal>] B_AX_EF_MODE_SEL_SHIFT  = 30
    let [<Literal>] B_AX_EF_RDY             = 0x20000000u // BIT(29)
    let [<Literal>] B_AX_EF_COMP_RESULT     = 0x10000000u // BIT(28)
    // Hardware encoding (reg.h B_AX_EF_ADDR_MASK): physical OTP byte address.
    let [<Literal>] B_AX_EF_PHY_ADDR_MASK   = 0x07FF0000u // GENMASK(26, 16): 0..2047
    let [<Literal>] B_AX_EF_PHY_ADDR_SHIFT  = 16
    // Model-only encoding used by os/rtw89.fs: byte offset into a flat identity map.
    // Selected only when bits [15:8] are non-zero, which rtw89 never writes on a read.
    let [<Literal>] B_AX_EF_ADDR_MASK       = 0x0007FF00u // GENMASK(18, 8)
    let [<Literal>] B_AX_EF_ADDR_SHIFT      = 8
    let [<Literal>] B_AX_EF_FLAT_SEL_MASK   = 0x0000FF00u // GENMASK(15, 8)
    let [<Literal>] B_AX_EF_DATA_MASK       = 0x000000FFu // GENMASK(7, 0)

    // RTL8852A OTP geometry (rtw8852a_chip_info).
    let [<Literal>] EFUSE_PHY_SPACE         = 2048 // full 11-bit address space (phycap at 0x580..0x5FF)
    let [<Literal>] EFUSE_PHY_SIZE          = 1216 // physical_efuse_size
    let [<Literal>] EFUSE_LOG_SIZE          = 1536 // logical_efuse_size
    let [<Literal>] EFUSE_SEC_CTRL_SIZE     = 4    // sec_ctrl_efuse_size
    // Logical offsets (struct rtw8852a_efuse).
    let [<Literal>] EFUSE_LOG_XTAL_K        = 0x2B9
    let [<Literal>] EFUSE_LOG_RFE_TYPE      = 0x2CA
    let [<Literal>] EFUSE_LOG_MAC_PCIE      = 0x400

    // EFUSE helper register for EEPROM autoload status & logical map control.
    let [<Literal>] R_AX_EFUSE_CTRL_1       = 0x0034u
    let [<Literal>] B_AX_EF_PGPD            = 0x00000001u
    let [<Literal>] R_AX_AUTOLOAD_CFG       = 0x0038u
    let [<Literal>] B_AX_AUTOLOAD_OK        = 0x00000001u
    // Upstream names 0x0038 R_AX_EFUSE_CTRL_1; its CELL_SEL field picks the OTP bank.
    let [<Literal>] B_AX_EF_CELL_SEL_MASK   = 0x00000300u // GENMASK(9, 8): 0=WiFi, 1=BT

    let [<Literal>] R_AX_HCI_OPT_CTRL       = 0x0074u
    let [<Literal>] R_AX_SYS_CFG1           = 0x00F0u
    let [<Literal>] B_AX_CHIP_VER_MASK      = 0x0000F000u
    let [<Literal>] R_AX_SYS_CFG2           = 0x00FCu

    // WCPU firmware control register (reg.h: 0x01E0).
    let [<Literal>] R_AX_WCPU_FW_CTRL       = 0x01E0u
    let [<Literal>] B_AX_WCPU_FWDL_EN       = 0x00000001u // BIT(0)
    let [<Literal>] B_AX_H2C_PATH_RDY       = 0x00000002u // BIT(1)
    let [<Literal>] B_AX_FWDL_PATH_RDY      = 0x00000004u // BIT(2)
    let [<Literal>] B_AX_WCPU_FWDL_STS_MASK = 0x000000E0u // GENMASK(7, 5)
    let [<Literal>] B_AX_WCPU_FWDL_STS_SHIFT = 5
    let [<Literal>] B_AX_WCPU_FW_INIT_RDY   = 0x000000E0u // (7 << 5)

    // PCIe initialization, DMA stop, pointer clear, ring sizing, indices, DESAs (pci.h).
    let [<Literal>] R_AX_PCIE_INIT_CFG1     = 0x1000u
    let [<Literal>] B_AX_PCIE_TXRST_KEEP_REG = 0x00400000u // BIT(22)
    let [<Literal>] B_AX_PCIE_RXRST_KEEP_REG = 0x00800000u // BIT(23)
    let [<Literal>] B_AX_PCIE_RXBD_MODE_EXT = 0x00000020u // BIT(5)
    let [<Literal>] B_AX_PCIE_TXBD_MODE_EXT = 0x00000010u // BIT(4)
    let [<Literal>] B_AX_RST_BDRAM          = 0x00000008u // BIT(3) self-clearing BDRAM reset
    let [<Literal>] B_AX_TXHCI_EN           = 0x00000100u // BIT(8)
    let [<Literal>] B_AX_RXHCI_EN           = 0x00000200u // BIT(9)

    let [<Literal>] R_AX_PCIE_DMA_STOP1     = 0x1010u
    let [<Literal>] B_AX_STOP_ACH0          = 0x00000001u
    let [<Literal>] B_AX_STOP_CH12          = 0x00001000u
    let [<Literal>] B_AX_STOP_RXQ           = 0x00010000u
    let [<Literal>] B_AX_STOP_RPQ           = 0x00020000u

    let [<Literal>] R_AX_TXBD_RWPTR_CLR1    = 0x1014u
    let [<Literal>] B_AX_CLR_ACH0_IDX       = 0x00000001u
    let [<Literal>] B_AX_CLR_CH12_IDX       = 0x00001000u
    let [<Literal>] R_AX_TXBD_RWPTR_CLR2    = 0x1314u // real RTL8852AE CH12/FWCMD pointer clear

    let [<Literal>] R_AX_RXBD_RWPTR_CLR     = 0x1018u
    let [<Literal>] B_AX_CLR_RXQ_IDX        = 0x00000001u
    let [<Literal>] B_AX_CLR_RPQ_IDX        = 0x00000002u

    // Ring descriptor counts (16-bit registers).
    let [<Literal>] R_AX_RXQ_RXBD_NUM       = 0x1020u
    let [<Literal>] R_AX_RPQ_RXBD_NUM       = 0x1022u
    let [<Literal>] R_AX_ACH0_TXBD_NUM      = 0x1024u
    let [<Literal>] R_AX_CH12_TXBD_NUM      = 0x1038u

    // Ring read/write indices: low 16 bits = host_idx, high 16 bits = hw_idx.
    let [<Literal>] R_AX_RXQ_RXBD_IDX       = 0x1050u
    let [<Literal>] R_AX_RPQ_RXBD_IDX       = 0x1054u
    let [<Literal>] R_AX_ACH0_TXBD_IDX      = 0x1058u
    let [<Literal>] R_AX_CH12_TXBD_IDX      = 0x1080u

    // Host Interrupt Mask / Status registers (pci.h).
    // Group 00 (upstream R_AX_PCIE_HIMR00 = 0x10B0, R_AX_PCIE_HISR00 = 0x10B4).
    let [<Literal>] R_AX_PCIE_HIMR00        = 0x10B0u
    let [<Literal>] R_AX_PCIE_HISR00        = 0x10B4u
    let [<Literal>] B_AX_RXDMA_INT_EN       = 0x00000001u // BIT(0): RXQ frame ready
    let [<Literal>] B_AX_RDU_INT_EN         = 0x00000002u // BIT(1): RX descriptor unavailable
    let [<Literal>] B_AX_RPQDMA_INT_EN      = 0x00000004u // BIT(2): RPQ C2H / report ready
    let [<Literal>] B_AX_RPQBD_FULL_INT_EN  = 0x00000008u // BIT(3): RPQ BD exhausted
    let [<Literal>] B_AX_TXDMA_CH0_INT_EN   = 0x00000100u // BIT(8): ACH0 TX completed
    let [<Literal>] B_AX_TXDMA_CH12_INT_EN  = 0x00001000u // BIT(12): CH12 FWCMD TX completed
    let [<Literal>] B_AX_C2HREG_INT_EN      = 0x00010000u // BIT(16): C2H mailbox ready

    // Group 01 (extended/secondary mask/status pair at 0x10B8/0x10BC).
    // Upstream Linux also exposes R_AX_PCIE_HIMR10/HISR10 at 0x13B0/0x13B4; we mirror both.
    let [<Literal>] R_AX_PCIE_HIMR01        = 0x10B8u
    let [<Literal>] R_AX_PCIE_HISR01        = 0x10BCu
    let [<Literal>] B_AX_TXDMA_ERR_INT_EN   = 0x00000001u // BIT(0): DMA read/write fault
    let [<Literal>] B_AX_FWDL_ERR_INT_EN    = 0x00000002u // BIT(1): FW download error
    let [<Literal>] B_AX_SER_INT_EN         = 0x00000004u // BIT(2): System error recovery
    let [<Literal>] B_AX_H2CREG_ACK_INT_EN  = 0x00000008u // BIT(3): H2C mailbox consumed

    let [<Literal>] R_AX_PCIE_HIMR10        = 0x13B0u
    let [<Literal>] R_AX_PCIE_HISR10        = 0x13B4u

    // Ring Descriptor Start Addresses (64-bit physical addresses, split L/H).
    let [<Literal>] R_AX_RXQ_RXBD_DESA_L    = 0x1100u
    let [<Literal>] R_AX_RXQ_RXBD_DESA_H    = 0x1104u
    let [<Literal>] R_AX_RPQ_RXBD_DESA_L    = 0x1108u
    let [<Literal>] R_AX_RPQ_RXBD_DESA_H    = 0x110Cu
    let [<Literal>] R_AX_ACH0_TXBD_DESA_L   = 0x1110u
    let [<Literal>] R_AX_ACH0_TXBD_DESA_H   = 0x1114u
    let [<Literal>] R_AX_CH12_TXBD_DESA_L   = 0x1160u
    let [<Literal>] R_AX_CH12_TXBD_DESA_H   = 0x1164u

    // H2C / C2H register mailboxes (reg.h).
    let [<Literal>] R_AX_H2CREG_DATA0       = 0x8140u
    let [<Literal>] R_AX_H2CREG_DATA1       = 0x8144u
    let [<Literal>] R_AX_H2CREG_DATA2       = 0x8148u
    let [<Literal>] R_AX_H2CREG_DATA3       = 0x814Cu
    let [<Literal>] R_AX_C2HREG_DATA0       = 0x8150u
    let [<Literal>] R_AX_C2HREG_DATA1       = 0x8154u
    let [<Literal>] R_AX_C2HREG_DATA2       = 0x8158u
    let [<Literal>] R_AX_C2HREG_DATA3       = 0x815Cu
    let [<Literal>] R_AX_H2CREG_CTRL        = 0x8160u
    let [<Literal>] B_AX_H2CREG_TRIGGER     = 0x00000001u
    let [<Literal>] R_AX_C2HREG_CTRL        = 0x8164u
    let [<Literal>] B_AX_C2HREG_TRIGGER     = 0x00000001u

    // DMAC function enable / clock / DLE (WDE & PLE) init status (reg.h).
    let [<Literal>] R_AX_DMAC_FUNC_EN       = 0x8400u
    let [<Literal>] R_AX_DMAC_CLK_EN        = 0x8404u
    let [<Literal>] B_AX_DMAC_WD_RLS_EN     = 0x00010000u
    let [<Literal>] B_AX_PKT_BUF_EN         = 0x00020000u
    let [<Literal>] B_AX_DLE_WDE_EN         = 0x00040000u
    let [<Literal>] B_AX_STA_SCH_EN         = 0x00080000u
    let [<Literal>] B_AX_MPDU_PROC_EN       = 0x10000000u // BIT(28)
    let [<Literal>] B_AX_DMAC_FUNC_EN       = 0x20000000u // BIT(29)
    let [<Literal>] B_AX_MAC_FUNC_EN        = 0x40000000u // BIT(30)
    let [<Literal>] R_AX_WDE_INI_STATUS     = 0x8D00u
    let [<Literal>] R_AX_PLE_INI_STATUS     = 0x9100u
    let [<Literal>] B_AX_DLE_MGN_INI_RDY    = 0x00000003u // BIT(0)|BIT(1): Q & BUF MGN ready

    // CMAC function enable (reg.h: 0xC000, band 0).
    let [<Literal>] R_AX_CMAC_FUNC_EN       = 0xC000u
    let [<Literal>] B_AX_RMAC_EN            = 0x00000001u
    let [<Literal>] B_AX_TMAC_EN            = 0x00000002u
    let [<Literal>] B_AX_SCHEDULER_EN       = 0x00000004u
    let [<Literal>] B_AX_PTCLTOP_EN         = 0x00000008u
    let [<Literal>] B_AX_CMAC_DMA_EN        = 0x00000010u
    let [<Literal>] B_AX_PHYINTF_EN         = 0x00000020u
    let [<Literal>] B_AX_FORCE_CMACREG_GCKEN = 0x10000000u // BIT(28)
    let [<Literal>] B_AX_CMAC_RXEN          = 0x20000000u // BIT(29)
    let [<Literal>] B_AX_CMAC_TXEN          = 0x40000000u // BIT(30)
    let [<Literal>] B_AX_CMAC_EN            = 0x80000000u // BIT(31)

    // Indirect MAC / BB / RF register access windows (modelled inside BAR2 1 MiB).
    let [<Literal>] R_AX_MAC_IND_CTRL       = 0x0F00u
    let [<Literal>] R_AX_MAC_IND_DATA       = 0x0F04u
    let [<Literal>] R_AX_RF_IND_CTRL        = 0x0F10u // [23:20]=path, [19:8]=addr, [1]=write, [0]=busy/go
    let [<Literal>] R_AX_RF_IND_DATA        = 0x0F14u // 20-bit RF register value
    let [<Literal>] BB_REG_BASE             = 0x10000u // 64 KiB baseband register page
    let [<Literal>] BB_REG_END              = 0x1FFFFu

    // AXIDMA Buffer Descriptor flags (pci.h).
    let [<Literal>] RTW89_PCI_TXBD_OPT_LS   = 0x0001us // BIT(0) last segment
    let [<Literal>] RTW89_PCI_TXBD_OPT_DMA_TXAGG_NUM_SHIFT = 8
    let [<Literal>] RTW89_PCI_RXBD_FS       = 0x8000us // BIT(15) first segment
    let [<Literal>] RTW89_PCI_RXBD_LS       = 0x4000us // BIT(14) last segment

    // RX descriptor (RXD) short header size written ahead of payload / C2H.
    let [<Literal>] RTW89_RXD_SHORT_SIZE    = 24
    let [<Literal>] RTW89_RXBD_INFO_SIZE    = 4

    // RXD pkt_type values (txrx.h).
    let [<Literal>] RTW89_PKT_TYPE_WIFI     = 0
    let [<Literal>] RTW89_PKT_TYPE_PPDU     = 1
    let [<Literal>] RTW89_PKT_TYPE_C2H      = 10

    // TXWD short descriptor size (for CH0 data / CH12 FWCMD packets).
    let [<Literal>] RTW89_TXWD_SHORT_SIZE   = 24
    let [<Literal>] RTW89_TXWD_FWDL_HDR_SIZE = 8

    // Firmware header sizes (`struct rtw89_fw_hdr` = 32 B, section = 16 B).
    let [<Literal>] RTW89_FW_HDR_SIZE       = 32
    let [<Literal>] RTW89_FW_SECTION_SIZE   = 16
    let [<Literal>] RTW89_FW_MAGIC          = 0x88520001u
    let [<Literal>] RTW89_FW_CHIP_8852A     = 0u

    // H2C / C2H frame header size (8 bytes).
    let [<Literal>] RTW89_H2C_HDR_SIZE      = 8
    let [<Literal>] RTW89_C2H_HDR_SIZE      = 8
    let [<Literal>] RTW89_H2C_FUNC_FWDL     = 0xFF

    // Well-known H2C / C2H categories (fw.h).
    let [<Literal>] RTW89_H2C_CAT_TEST      = 0
    let [<Literal>] RTW89_H2C_CAT_MAC       = 1
    let [<Literal>] RTW89_H2C_CAT_OUTSRC    = 2
    let [<Literal>] RTW89_C2H_CAT_TEST      = 0
    let [<Literal>] RTW89_C2H_CAT_MAC       = 1
    let [<Literal>] RTW89_C2H_CAT_OUTSRC    = 2

    // Well-known MAC H2C classes/funcs modeled for round-trip verification.
    let [<Literal>] RTW89_MAC_CLASS_FWDL        = 0
    let [<Literal>] RTW89_MAC_CLASS_CFG         = 1
    let [<Literal>] RTW89_MAC_FUNC_ECHO         = 0x01
    let [<Literal>] RTW89_MAC_FUNC_FW_INFO      = 0x02
    let [<Literal>] RTW89_MAC_FUNC_SET_CHANNEL  = 0x10
    let [<Literal>] RTW89_MAC_FUNC_SCAN         = 0x11
    let [<Literal>] RTW89_MAC_FUNC_PS_MODE      = 0x12
    let [<Literal>] RTW89_MAC_CLASS_FW_ACK      = 0x0F
