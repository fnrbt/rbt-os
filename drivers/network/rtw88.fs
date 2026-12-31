module Rtw88

// ============================================================================
// Pure-F# Realtek RTL8822BE (10ec:b822) PCIe 802.11a/b/g/n/ac Wi-Fi driver core.
//
// Hardware & protocol ground truth: upstream Linux 6.18
//   drivers/net/wireless/realtek/rtw88/{reg.h,pci.h,pci.c,fw.h,fw.c,mac.c,
//     efuse.c,tx.h,rx.h,rtw8822b.h,rtw8822b.c}
// Verified against real evans rtw8822b_fw.bin (v30.20.0, H2C v14, 161240 B)
// and models/rtw88/Core/Rtw88Device.fs (plus Linux rtw88_8822be oracle).
//
// Purity & OS invariants:
//   - 100% pure F#, zero C, zero #if directives, zero module-level mutable state.
//   - Zero ambient allocations on TX/RX hot path (all descriptor scratch buffers
//     are pre-allocated once inside Rtw88State).
//   - Abstract Rtw88Bus / Rtw88DmaOps / Rtw88PciOps allow identical execution
//     in the RBT-OS kernel driver proc (rtw88_os.fs) and host/model tests.
// ============================================================================

// ============================================================================
// PCI identity & command bits
// ============================================================================

let PCI_VENDOR_ID_REALTEK   = 0x10ECus
let PCI_DEVICE_ID_RTL8822BE = 0xB822us
let PCI_CLASS_NET_OTHER     = 0x028000u

let PCI_CFG_VENDOR_ID       = 0x00
let PCI_CFG_DEVICE_ID       = 0x02
let PCI_CFG_COMMAND         = 0x04
let PCI_CFG_CLASS_REV       = 0x08

let PCI_CMD_MEM             = 0x0002us
let PCI_CMD_BUS_MASTER      = 0x0004us
let PCI_CMD_INTX_DISABLE    = 0x0400us

// ============================================================================
// BAR2 (64 KiB MMIO) register offsets & bitfields (reg.h / pci.h / rtw8822b.h)
// ============================================================================

let BAR2_SIZE               = 0x10000u

// System / Power / Clock / Reset
let REG_SYS_FUNC_EN         = 0x0002u
let BIT_FEN_BB_RSTB         = 0x0001us
let BIT_FEN_BB_GLB_RST      = 0x0002us
let BIT_FEN_CPUEN           = 0x0400us // BIT(2) in REG_SYS_FUNC_EN + 1
let BIT_FEN_PCIEA           = 0x0040us
let BIT_FEN_ELDR            = 0x1000us
let BIT_FEN_EN_25_1         = 0x2000us
let RTW8822B_SYS_FUNC_EN    = 0xDCuy   // byte written to REG_SYS_FUNC_EN + 1

let REG_SYS_PW_CTRL         = 0x0004u
let REG_APS_FSMCO           = 0x0004u
let BIT_PFM_WOWL            = 0x08uy
let APS_FSMCO_MAC_ENABLE    = 0x00000100u
let APS_FSMCO_MAC_OFF       = 0x00000200u
let APS_FSMCO_HW_POWERDOWN  = 0x00008000u

let REG_SYS_CLK_CTRL        = 0x0008u
let REG_SYS_CLKR            = 0x0008u
let BIT_ANA8M               = 0x0002us
let BIT_WAKEPAD_EN          = 0x0008us
let BIT_LOADER_CLK_EN       = 0x0020us
let BIT_CPU_CLK_EN          = 0x4000us

let REG_RSV_CTRL            = 0x001Cu
let BIT_WLMCU_IOIF          = 0x01uy // in REG_RSV_CTRL + 1

let REG_RF_CTRL             = 0x001Fu
let BIT_RF_EN               = 0x01uy
let BIT_RF_RSTB             = 0x02uy
let BIT_RF_SDM_RSTB         = 0x04uy

let REG_AFE_CTRL1           = 0x0024u
let REG_AFE_PLL_CTRL        = 0x0028u
let BIT_MAC_CLK_SEL_MASK    = 0x00300000u
let BIT_SHIFT_MAC_CLK_SEL   = 20
let MAC_CLK_HW_DEF_80M      = 0u
let MAC_CLK_SPEED           = 80uy

// eFuse indirect access
let REG_EFUSE_CTRL          = 0x0030u
let BIT_EF_FLAG             = 0x80000000u
let BIT_SHIFT_EF_ADDR       = 8
let BIT_MASK_EF_ADDR        = 0x3FFu
let BIT_MASK_EF_DATA        = 0xFFu
let BITS_EF_ADDR            = 0x0003FF00u

let REG_LDO_EFUSE_CTRL      = 0x0034u
let BIT_MASK_EFUSE_BANK_SEL = 0x00000300u
let BIT_LDO25_EN            = 0x80uy
let RTW_EFUSE_BANK_WIFI     = 0u

// RTL8822BE eFuse geometry (rtw8822b_hw_spec)
let EFUSE_PHY_SIZE          = 1024
let EFUSE_LOG_SIZE          = 768
let EFUSE_PROTECT_SIZE      = 96
let EFUSE_LOG_TXPWR_BASE    = 0x10
let EFUSE_LOG_CHAN_PLAN     = 0xB8
let EFUSE_LOG_XTAL_K        = 0xB9
let EFUSE_LOG_THERMAL       = 0xBA
let EFUSE_LOG_PA_TYPE       = 0xBC
let EFUSE_LOG_LNA_2G        = 0xBD
let EFUSE_LOG_LNA_5G        = 0xBF
let EFUSE_LOG_BOARD_OPT     = 0xC1
let EFUSE_LOG_BT_SETTING    = 0xC3
let EFUSE_LOG_RFE_OPT       = 0xCA
let EFUSE_LOG_COUNTRY       = 0xCB
let EFUSE_LOG_MAC_PCIE      = 0xD0
let EFUSE_POLL_LIMIT        = 100000

// GPIO / LED / PAD / HCI opt / WLRF / SYS_CFG1
let REG_GPIO_MUXCFG         = 0x0040u
let BIT_WLRFE_4_5_EN        = 0x00000004u
let BIT_FSPI_EN             = 0x00080000u

let REG_LED_CFG             = 0x004Cu
let BIT_PAPE_SEL_EN         = 0x02000000u
let BIT_LNAON_SEL_EN        = 0x04000000u

let REG_PAD_CTRL1           = 0x0064u
let BIT_LNAON_WLBT_SEL      = 0x10000000u
let BIT_PAPE_WLBT_SEL       = 0x20000000u

let REG_HCI_OPT_CTRL        = 0x0074u
let BIT_USB_SUS_DIS         = 0x00000100u

// MCU Firmware control
let REG_MCUFW_CTRL          = 0x0080u
let BIT_MCUFWDL_EN          = 0x0001u
let BIT_IMEM_DW_OK          = 0x0008u
let BIT_IMEM_CHKSUM_OK      = 0x0010u
let BIT_DMEM_DW_OK          = 0x0020u
let BIT_DMEM_CHKSUM_OK      = 0x0040u
let BIT_CHECK_SUM_OK        = 0x0050u // BIT(4) | BIT(6)
let BIT_CPU_CLK_SEL         = 0x3000u
let BIT_FW_DW_RDY           = 0x4000u
let BIT_FW_INIT_RDY         = 0x8000u
let BIT_BOOT_FSPI_EN        = 0x00100000u
let FW_READY                = 0xC078u // FW_INIT_RDY|FW_DW_RDY|IMEM_DW_OK|DMEM_DW_OK|CHECK_SUM_OK
let FW_READY_MASK           = 0xCFFFu // 0xFFFF & ~BIT_CPU_CLK_SEL

// Interrupt Mask & Status registers
let REG_HIMR0               = 0x00B0u
let REG_HISR0               = 0x00B4u
let REG_HIMR1               = 0x00B8u
let REG_HISR1               = 0x00BCu
let REG_HIMR2               = 0x10B0u
let REG_HISR2               = 0x10B4u
let REG_HIMR3               = 0x10B8u
let REG_HISR3               = 0x10BCu

let IMR_ROK                 = 0x00000001u
let IMR_RDU                 = 0x00000002u
let IMR_VODOK               = 0x00000004u
let IMR_VIDOK               = 0x00000008u
let IMR_BEDOK               = 0x00000010u
let IMR_BKDOK               = 0x00000020u
let IMR_MGNTDOK             = 0x00000040u
let IMR_HIGHDOK             = 0x00000080u
let IMR_C2HCMD              = 0x00000400u
let IMR_BCNDMAINT_E         = 0x00004000u
let IMR_DEFAULT_0           = IMR_HIGHDOK ||| IMR_MGNTDOK ||| IMR_BKDOK ||| IMR_BEDOK ||| IMR_VIDOK ||| IMR_VODOK ||| IMR_ROK ||| IMR_BCNDMAINT_E ||| IMR_C2HCMD

let IMR_RXFOVW              = 0x00000100u
let IMR_TXFOVW              = 0x00000200u
let IMR_RXERR               = 0x00000400u
let IMR_TXERR               = 0x00000800u
let IMR_MCUERR              = 0x10000000u
let IMR_DEFAULT_1           = IMR_TXFOVW

let IMR_H2CDOK              = 0x00010000u
let IMR_DEFAULT_3           = IMR_H2CDOK

let REG_WLRF1               = 0x00ECu
let BIT_WLRF1_BBRF_EN       = 0x07000000u

let REG_SYS_CFG1            = 0x00F0u
let BIT_RTL_ID              = 0x00800000u
let BIT_RF_TYPE_ID          = 0x08000000u

// MAC CR / TXDMA / FIFO / LLT / H2C mailbox
let REG_CR                  = 0x0100u
let BIT_HCI_TXDMA_EN        = 0x0001u
let BIT_HCI_RXDMA_EN        = 0x0002u
let BIT_TXDMA_EN            = 0x0004u
let BIT_RXDMA_EN            = 0x0008u
let BIT_PROTOCOL_EN         = 0x0010u
let BIT_SCHEDULE_EN         = 0x0020u
let BIT_MACTXEN             = 0x0040u
let BIT_MACRXEN             = 0x0080u
let BIT_ENSWBCN             = 0x0100u
let BIT_MAC_SEC_EN          = 0x0200u
let MAC_TRX_ENABLE          = 0xFFuy
let CR_POWER_OFF_MARKER     = 0xEAuy

let REG_TXDMA_PQ_MAP        = 0x010Cu
let REG_TRXFF_BNDY          = 0x0114u
let REG_RXFF_BNDY           = 0x011Cu
let REG_C2HEVT              = 0x01A0u
let C2H_HW_FEATURE_REPORT   = 0x19uy
let C2H_HW_FEATURE_DUMP     = 0xFDuy

let REG_HMETFR              = 0x01CCu
let REG_HMEBOX0             = 0x01D0u
let REG_HMEBOX1             = 0x01D4u
let REG_HMEBOX2             = 0x01D8u
let REG_HMEBOX3             = 0x01DCu
let REG_HMEBOX0_EX          = 0x01F0u
let REG_HMEBOX1_EX          = 0x01F4u
let REG_HMEBOX2_EX          = 0x01F8u
let REG_HMEBOX3_EX          = 0x01FCu

let REG_FIFOPAGE_CTRL_2     = 0x0204u
let BIT_BCN_VALID_V1        = 0x8000us
let BIT_MASK_BCN_HEAD_1_V1  = 0x0FFFus

let REG_AUTO_LLT_V1         = 0x0208u
let BIT_AUTO_INIT_LLT_V1    = 0x01uy

let REG_TXDMA_OFFSET_CHK    = 0x020Cu
let REG_TXDMA_STATUS        = 0x0210u
let BIT_TXDMA_PAGE_OVF      = 0x00000004u

let REG_RQPN_CTRL_2         = 0x022Cu
let BIT_LD_RQPN             = 0x80000000u

let REG_FIFOPAGE_INFO_1     = 0x0230u
let REG_FIFOPAGE_INFO_2     = 0x0234u
let REG_FIFOPAGE_INFO_3     = 0x0238u
let REG_FIFOPAGE_INFO_4     = 0x023Cu
let REG_FIFOPAGE_INFO_5     = 0x0240u
let REG_H2C_HEAD            = 0x0244u
let REG_H2C_TAIL            = 0x0248u
let REG_H2C_READ_ADDR       = 0x024Cu
let REG_H2C_INFO            = 0x0254u

// PCIe DMA rings (pci.h)
let RTK_PCI_CTRL            = 0x0300u
let BIT_RST_TRXDMA_INTF     = 0x00100000u
let BIT_RX_TAG_EN           = 0x00008000u

let RTK_PCI_TXBD_DESA_BCNQ  = 0x0308u
let RTK_PCI_TXBD_DESA_MGMTQ = 0x0310u
let RTK_PCI_TXBD_DESA_VOQ   = 0x0318u
let RTK_PCI_TXBD_DESA_VIQ   = 0x0320u
let RTK_PCI_TXBD_DESA_BEQ   = 0x0328u
let RTK_PCI_TXBD_DESA_BKQ   = 0x0330u
let RTK_PCI_RXBD_DESA_MPDUQ = 0x0338u
let RTK_PCI_TXBD_DESA_HI0Q  = 0x0340u
let RTK_PCI_TXBD_DESA_H2CQ  = 0x1320u

let RTK_PCI_TXBD_NUM_MGMTQ  = 0x0380u
let RTK_PCI_RXBD_NUM_MPDUQ  = 0x0382u
let RTK_PCI_TXBD_BCN_WORK   = 0x0383u
let BIT_PCI_BCNQ_FLAG       = 0x10uy
let RTK_PCI_TXBD_NUM_VOQ    = 0x0384u
let RTK_PCI_TXBD_NUM_VIQ    = 0x0386u
let RTK_PCI_TXBD_NUM_BEQ    = 0x0388u
let RTK_PCI_TXBD_NUM_BKQ    = 0x038Au
let RTK_PCI_TXBD_NUM_HI0Q   = 0x038Cu
let RTK_PCI_TXBD_NUM_H2CQ   = 0x1328u

let RTK_PCI_TXBD_RWPTR_CLR  = 0x039Cu

let RTK_PCI_TXBD_IDX_VOQ    = 0x03A0u
let RTK_PCI_TXBD_IDX_VIQ    = 0x03A4u
let RTK_PCI_TXBD_IDX_BEQ    = 0x03A8u
let RTK_PCI_TXBD_IDX_BKQ    = 0x03ACu
let RTK_PCI_TXBD_IDX_MGMTQ  = 0x03B0u
let RTK_PCI_RXBD_IDX_MPDUQ  = 0x03B4u
let RTK_PCI_TXBD_IDX_HI0Q   = 0x03B8u
let RTK_PCI_TXBD_IDX_H2CQ   = 0x132Cu
let RTK_PCI_TXBD_H2CQ_CSR   = 0x1330u
let BIT_CLR_H2CQ_HW_IDX     = 0x00000100u
let BIT_CLR_H2CQ_HOST_IDX   = 0x00010000u
let BIT_H2CQ_FULL           = 0x80000000u

let TRX_BD_IDX_MASK         = 0x0FFFu
let RX_TAG_MAX              = 8192

// TX/RX / MAC protocol / EDCA / BCN / WMAC / Security CAM
let REG_FWHW_TXQ_CTRL       = 0x0420u
let BIT_EN_WR_FREE_TAIL     = 0x00100000u
let BIT_EN_BCNQ_DL          = 0x00400000u
let REG_BCNQ_BDNY_V1        = 0x0424u
let REG_CCK_CHECK           = 0x0454u
let BIT_CHECK_CCK_EN        = 0x80uy
let REG_AMPDU_MAX_TIME_V1   = 0x0455u
let REG_BCNQ1_BDNY_V1       = 0x0456u
let REG_TX_HANG_CTRL        = 0x045Eu
let BIT_EN_EOF_V1           = 0x04uy
let REG_DATA_SC             = 0x0483u
let REG_SW_AMPDU_BURST_CTRL = 0x04BCu
let REG_PROT_MODE_CTRL      = 0x04C8u
let REG_BAR_MODE_CTRL       = 0x04CCu

let REG_EDCA_VO_PARAM       = 0x0500u
let REG_EDCA_VI_PARAM       = 0x0504u
let REG_EDCA_BE_PARAM       = 0x0508u
let REG_EDCA_BK_PARAM       = 0x050Cu
let REG_PIFS                = 0x0512u
let REG_SIFS                = 0x0514u
let REG_SLOT                = 0x051Bu
let REG_TXPAUSE             = 0x0522u
let REG_TBTT_PROHIBIT       = 0x0540u
let REG_RD_NAV_NXT          = 0x0544u
let REG_BCN_CTRL            = 0x0550u
let BIT_EN_BCN_FUNCTION     = 0x08uy
let BIT_DIS_TSF_UDT         = 0x10uy
let REG_DRVERLYINT          = 0x0558u
let REG_BCNDMATIM           = 0x0559u
let REG_USTIME_TSF          = 0x055Cu
let REG_RXTSF_OFFSET_CCK    = 0x055Eu
let REG_TIMER0_SRC_SEL      = 0x05B4u

let REG_TCR                 = 0x0604u
let REG_RCR                 = 0x0608u
let BIT_AAP                 = 0x00000001u
let BIT_APM                 = 0x00000002u
let BIT_AM                  = 0x00000004u
let BIT_AB                  = 0x00000008u
let BIT_CBSSID_DATA         = 0x00000040u
let BIT_CBSSID_BCN          = 0x00000080u
let BIT_HTC_LOC_CTRL        = 0x00004000u
let BIT_PKTCTL_DLEN         = 0x00100000u
let BIT_VHT_DACK            = 0x04000000u
let BIT_APP_PHYSTS          = 0x10000000u
let BIT_APP_ICV             = 0x20000000u
let BIT_APP_MIC             = 0x40000000u
let BIT_APP_FCS             = 0x80000000u
let WLAN_RCR_CFG            = 0xE400220Eu
let WLAN_RCR_DEFAULT        = BIT_APP_FCS ||| BIT_APP_MIC ||| BIT_APP_ICV ||| BIT_PKTCTL_DLEN ||| BIT_HTC_LOC_CTRL ||| BIT_APP_PHYSTS ||| BIT_VHT_DACK ||| BIT_AB ||| BIT_AM ||| BIT_APM

let REG_RX_PKT_LIMIT        = 0x060Cu
let REG_RX_DRVINFO_SZ       = 0x060Fu
let REG_MACID               = 0x0610u
let REG_BSSID               = 0x0618u
let REG_USTIME_EDCA         = 0x0638u
let REG_WMAC_TRXPTCL_CTL    = 0x0668u
let BIT_RFMOD_MASK          = 0x00000180u
let BIT_RFMOD_40M           = 0x00000080u
let BIT_RFMOD_80M           = 0x00000100u

// Security CAM (sec.c / reg.h)
let REG_CAMCMD              = 0x0670u
let REG_CAMWRITE            = 0x0674u
let REG_CAMREAD             = 0x0678u
let REG_SECCFG              = 0x0680u
let BIT_CAM_POLLING         = 0x80000000u
let BIT_CAM_WRITE           = 0x00010000u
let BIT_SEC_TX_USE_DK       = 0x0001us
let BIT_SEC_RX_USE_DK       = 0x0002us
let BIT_SEC_TX_ENC_EN       = 0x0004us
let BIT_SEC_RX_DEC_EN       = 0x0008us
let BIT_SEC_SKBYA2          = 0x0010us
let BIT_SEC_NOSKMC          = 0x0020us
let BIT_SEC_TXBCUSEDK       = 0x0040us
let BIT_SEC_RXBCUSEDK       = 0x0080us
let SEC_CAM_TYPE_AES        = 4u

let REG_RXFLTMAP0           = 0x06A0u
let REG_RXFLTMAP1           = 0x06A2u
let REG_RXFLTMAP2           = 0x06A4u
let REG_WMAC_OPTION_FUNC    = 0x07D0u

// Baseband / RF registers (rtw8822b.h)
let REG_FPGA0_RFMOD         = 0x0800u
let REG_RXPSEL              = 0x0808u
let REG_BWINDICATION        = 0x0834u
let REG_LSSI_WRITE_A        = 0x0C90u
let REG_TRSW_A              = 0x0CA0u
let REG_RFESEL0_A           = 0x0CB0u
let REG_RFESEL8_A           = 0x0CB4u
let REG_RFECTL_A            = 0x0CB8u
let REG_RFEINV_A            = 0x0CBCu
let REG_LSSI_WRITE_B        = 0x0E90u
let REG_TRSW_B              = 0x0EA0u
let REG_RFESEL0_B           = 0x0EB0u
let REG_RFESEL8_B           = 0x0EB4u
let REG_RFECTL_B            = 0x0EB8u
let REG_RFEINV_B            = 0x0EBCu

// CPU DMEM / DDMA / H2C packet FIFO
let REG_CPU_DMEM_CON        = 0x1080u
let BIT_DDMA_EN             = 0x00000100u
let BIT_WL_PLATFORM_RST     = 0x00010000u
let REG_H2C_PKT_READADDR    = 0x10D0u
let REG_H2C_PKT_WRITEADDR   = 0x10D4u
let REG_FW_DBG7             = 0x10FCu
let REG_CR_EXT              = 0x1100u

let REG_DDMA_CH0SA          = 0x1200u
let REG_DDMA_CH0DA          = 0x1204u
let REG_DDMA_CH0CTRL        = 0x1208u
let BIT_DDMACH0_OWN         = 0x80000000u
let BIT_DDMACH0_CHKSUM_EN   = 0x20000000u
let BIT_DDMACH0_CHKSUM_STS  = 0x08000000u
let BIT_DDMACH0_DDMA_MODE   = 0x04000000u
let BIT_DDMACH0_RESET_CHKSUM = 0x02000000u
let BIT_DDMACH0_CHKSUM_CONT = 0x01000000u
let BIT_MASK_DDMACH0_DLEN   = 0x0003FFFFu

let OCPBASE_TXBUF_88XX      = 0x18780000u
let OCPBASE_DMEM_88XX       = 0x00200000u

// Descriptor & firmware geometry constants
let RTW_TX_DESC_SIZE        = 48
let RTW_TX_BD_SIZE          = 16
let RTW_RX_DESC_SIZE        = 24
let RTW_RX_BD_SIZE          = 8
let RTW_FW_HDR_SIZE         = 64
let RTW_FW_CHKSUM_SIZE      = 8
let RTW_FW_CHUNK_MAX        = 0x1000
let RTW_FW_SIG_8822B        = 0x8822us
let RTW_H2C_VER_14          = 14us
let RTW_H2C_PKT_SIZE        = 32
let RTW_H2C_PKT_HDR_SIZE    = 8
let RTW_TX_PAGE_SIZE        = 128
let RTW_TX_PAGE_SHIFT       = 7
let RTW_TXFF_SIZE           = 262144
let RTW_RXFF_SIZE           = 24576
let RTW_RSVD_DRV_PG_NUM     = 8
let RTW_RSVD_H2C_EXTRA_NUM  = 2
let RTW_RSVD_H2C_STATIC_NUM = 8
let RTW_RSVD_H2CQ_NUM       = 8
let RTW_RSVD_CPU_INSTR_NUM  = 0
let RTW_RSVD_FW_TXBUF_NUM   = 4
let RTW_C2H_PKT_BUF         = 256
let RTW_PHY_STATUS_SIZE     = 4 // in 8-byte units (32 bytes)

// TX queue indices matching Linux enum rtw_tx_queue_type
let TXQ_BK                  = 0
let TXQ_BE                  = 1
let TXQ_VI                  = 2
let TXQ_VO                  = 3
let TXQ_BCN                 = 4
let TXQ_MGMT                = 5
let TXQ_HI0                 = 6
let TXQ_H2C                 = 7
let TXQ_COUNT               = 8

// TX descriptor QSEL values
let QSEL_TID0               = 0u
let QSEL_BEACON             = 16u
let QSEL_HIGH               = 17u
let QSEL_MGMT               = 18u
let QSEL_H2C                = 19u

// H2C command IDs (fw.h)
let H2C_CMD_RSVD_PAGE       = 0x00uy
let H2C_CMD_MEDIA_STATUS    = 0x01uy
let H2C_CMD_SET_PWR_MODE    = 0x20uy
let H2C_CMD_RA_INFO         = 0x40uy
let H2C_CMD_SCAN            = 0x59uy
let H2C_PKT_CMD_ID          = 0xFFuy
let H2C_PKT_CATEGORY        = 0x01uy
let H2C_PKT_GENERAL_INFO    = 0x0Duy
let H2C_PKT_PHYDM_INFO      = 0x11uy

// Bandwidth enum (matching Linux enum rtw_bandwidth)
let BW_20M                  = 0
let BW_40M                  = 1
let BW_80M                  = 2

// Primary channel index (subchannel)
let SC_20_DONTCARE          = 0
let SC_20_UPPER             = 1
let SC_20_LOWER             = 2
let SC_20_DUPLEX            = 3
let SC_20_UPPERST           = 4
let SC_20_LOWEST            = 5
let SC_40_UPPER             = 9
let SC_40_LOWER             = 10

// 802.11 frame control constants
let FC_TYPE_MASK            = 0x0Cus
let FC_TYPE_MGMT            = 0x00us
let FC_TYPE_DATA            = 0x08us
let FC_SUBTYPE_MASK         = 0xF0us
let FC_SUBTYPE_PROBE_RESP   = 0x50us
let FC_SUBTYPE_BEACON       = 0x80us
let IE_SSID                 = 0uy
let IE_DS_PARAMS            = 3uy

let POLL_LIMIT              = 4096

// ============================================================================
// Abstract hardware interfaces (no raw pointers, no #if)
// ============================================================================

/// Abstract BAR2 MMIO register bus (64 KiB window).
type Rtw88Bus = {
    Read8: uint32 -> byte
    Read16: uint32 -> uint16
    Read32: uint32 -> uint32
    Write8: uint32 -> byte -> unit
    Write16: uint32 -> uint16 -> unit
    Write32: uint32 -> uint32 -> unit
}

/// Abstract DMA memory & barrier operations.
type Rtw88DmaOps = {
    ReadMem: uint64 -> byte[] -> int -> int -> bool
    WriteMem: uint64 -> byte[] -> int -> int -> bool
    Wmb: unit -> unit
    Rmb: unit -> unit
}

/// Abstract PCI configuration space operations.
type Rtw88PciOps = {
    Read16: int -> uint16
    Write16: int -> uint16 -> unit
    Read32: int -> uint32
}

// ============================================================================
// Driver domain types
// ============================================================================

type Rtw88Error =
    | ErrBadVendor of uint16
    | ErrBadDevice of uint16
    | ErrBadClass of uint32
    | ErrPowerPollTimeout of uint32
    | ErrEfuseTimeout of int
    | ErrEfuseCorrupt of int
    | ErrInvalidMac
    | ErrInvalidFwHeader of int
    | ErrInvalidFwSize of int * int
    | ErrFwBcnValidTimeout
    | ErrFwDdmaTimeout
    | ErrFwChecksumFail
    | ErrFwInitTimeout of uint32
    | ErrLltTimeout
    | ErrH2cTimeout of int
    | ErrRingNotInit of int
    | ErrRingFull of int
    | ErrInvalidRingSize of int
    | ErrInvalidLength of int
    | ErrBadDmaRange
    | ErrDmaFailed
    | ErrBadRxDesc
    | ErrInvalidChannel of int
    | ErrCamTimeout

type Rtw88Result<'T> =
    | Rtw88Ok of 'T
    | Rtw88Err of Rtw88Error

type Rtw88FwHeader = {
    Signature: uint16
    Category: byte
    Func: byte
    Version: uint16
    Subversion: byte
    Subindex: byte
    Feature: uint32
    Month: byte
    Day: byte
    Hour: byte
    Minute: byte
    Year: uint16
    MemUsage: byte
    H2cFmtVer: uint16
    DmemBase: uint32
    DmemSize: int
    ImemBase: uint32
    ImemSize: int
    EmemBase: uint32
    EmemSize: int
}

type Rtw88EfuseInfo = {
    MacAddr: byte[]
    RfeOption: byte
    ChannelPlan: byte
    CrystalCap: byte
    ThermalMeter: byte
    BoardOption: byte
    CountryCode0: byte
    CountryCode1: byte
    TxPwrIdx2gA: byte
    TxPwrIdx2gB: byte
    TxPwrIdx5gA: byte
    TxPwrIdx5gB: byte
}

type Rtw88RxMeta = {
    PayloadLen: int
    DrvInfoLen: int
    ShiftBytes: int
    IsC2h: bool
    CrcErr: bool
    IcvErr: bool
    RxRate: int
    Bw: int
    RssiDbm: int
    TsfLow: uint32
}

type Rtw88C2hEvent = {
    Id: byte
    Seq: byte
    Payload: byte[]
}

type Rtw88BeaconInfo = {
    Bssid: byte[]
    Ssid: byte[]
    Channel: int
    BeaconInterval: uint16
    CapInfo: uint16
}

type Rtw88Ring = {
    mutable DescBase: uint64
    mutable BufBase: uint64
    mutable SlotSize: int
    mutable Len: int
    mutable Wp: int
    mutable Rp: int
    mutable Initialized: bool
}

type Rtw88State = {
    Bus: Rtw88Bus
    Dma: Rtw88DmaOps
    mutable PoweredOn: bool
    mutable FwLoaded: bool
    mutable FwVersion: uint16
    mutable FwSubversion: byte
    mutable H2cVersion: uint16
    mutable CutVersion: int
    mutable Is2T2R: bool
    mutable MacAddr: byte[]
    mutable HasMacAddr: bool
    mutable Bssid: byte[]
    mutable RfeOption: byte
    mutable ChannelPlan: byte
    mutable CrystalCap: byte
    mutable CurrentChannel: int
    mutable CurrentBw: int
    mutable Rcr: uint32
    mutable RsvdBoundary: uint16
    mutable RsvdH2cqPage: uint16
    mutable RsvdFwTxBufPage: uint16
    TxRings: Rtw88Ring[]
    RxRing: Rtw88Ring
    mutable RxTag: int
    mutable H2cBoxNum: int
    mutable H2cSeq: uint16
    mutable TxSubmitted: int
    mutable TxCompleted: int
    mutable RxReceived: int
    mutable RxErrors: int
    mutable C2hReceived: int
    // Pre-allocated zero-allocation hot-path scratch buffers
    TxDescScratch: byte[]
    TxBdScratch: byte[]
    RxBdScratch: byte[]
    RxDescScratch: byte[]
    RxPhyScratch: byte[]
    H2cPktScratch: byte[]
}

// ============================================================================
// Little-endian helpers (pure, zero allocation)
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

let private zeroBytes (buf: byte[]) (off: int) (len: int) : unit =
    for i in 0 .. len - 1 do
        buf.[off + i] <- 0uy

// ============================================================================
// State creation & register read/modify/write helpers
// ============================================================================

let private emptyRing () : Rtw88Ring = {
    DescBase = 0UL
    BufBase = 0UL
    SlotSize = 0
    Len = 0
    Wp = 0
    Rp = 0
    Initialized = false
}

let createState (bus: Rtw88Bus) (dma: Rtw88DmaOps) : Rtw88State =
    let txRings = Array.init TXQ_COUNT (fun _ -> emptyRing ())
    {
        Bus = bus
        Dma = dma
        PoweredOn = false
        FwLoaded = false
        FwVersion = 0us
        FwSubversion = 0uy
        H2cVersion = 0us
        CutVersion = 0
        Is2T2R = true
        MacAddr = Array.zeroCreate<byte> 6
        HasMacAddr = false
        Bssid = Array.zeroCreate<byte> 6
        RfeOption = 2uy
        ChannelPlan = 0x7Fuy
        CrystalCap = 0uy
        CurrentChannel = 1
        CurrentBw = BW_20M
        Rcr = WLAN_RCR_DEFAULT
        RsvdBoundary = 0us
        RsvdH2cqPage = 0us
        RsvdFwTxBufPage = 0us
        TxRings = txRings
        RxRing = emptyRing ()
        RxTag = 0
        H2cBoxNum = 0
        H2cSeq = 0us
        TxSubmitted = 0
        TxCompleted = 0
        RxReceived = 0
        RxErrors = 0
        C2hReceived = 0
        TxDescScratch = Array.zeroCreate<byte> RTW_TX_DESC_SIZE
        TxBdScratch = Array.zeroCreate<byte> RTW_TX_BD_SIZE
        RxBdScratch = Array.zeroCreate<byte> RTW_RX_BD_SIZE
        RxDescScratch = Array.zeroCreate<byte> RTW_RX_DESC_SIZE
        RxPhyScratch = Array.zeroCreate<byte> 32
        H2cPktScratch = Array.zeroCreate<byte> RTW_H2C_PKT_SIZE
    }

let private write8Mask (bus: Rtw88Bus) (regOff: uint32) (mask: byte) (value: byte) : unit =
    let cur = bus.Read8 regOff
    bus.Write8 regOff ((cur &&& ~~~mask) ||| (value &&& mask))

let private write32Mask (bus: Rtw88Bus) (regOff: uint32) (mask: uint32) (value: uint32) : unit =
    let cur = bus.Read32 regOff
    bus.Write32 regOff ((cur &&& ~~~mask) ||| (value &&& mask))

let private pollReg8 (bus: Rtw88Bus) (regOff: uint32) (mask: byte) (target: byte) (limit: int) : bool =
    let want = target &&& mask
    let mutable tries = 0
    let mutable ok = false
    while not ok && tries < limit do
        if (bus.Read8 regOff &&& mask) = want then ok <- true
        else tries <- tries + 1
    ok

let private pollReg16 (bus: Rtw88Bus) (regOff: uint32) (mask: uint16) (target: uint16) (limit: int) : bool =
    let want = target &&& mask
    let mutable tries = 0
    let mutable ok = false
    while not ok && tries < limit do
        if (bus.Read16 regOff &&& mask) = want then ok <- true
        else tries <- tries + 1
    ok

let private pollReg32 (bus: Rtw88Bus) (regOff: uint32) (mask: uint32) (target: uint32) (limit: int) : bool =
    let want = target &&& mask
    let mutable tries = 0
    let mutable ok = false
    while not ok && tries < limit do
        if (bus.Read32 regOff &&& mask) = want then ok <- true
        else tries <- tries + 1
    ok

// ============================================================================
// PCI probe & enable (10ec:b822, class 0x028000)
// ============================================================================

let probePci (pci: Rtw88PciOps) : Rtw88Result<uint16> =
    let vid = pci.Read16 PCI_CFG_VENDOR_ID
    if vid <> PCI_VENDOR_ID_REALTEK then
        Rtw88Err (ErrBadVendor vid)
    else
        let did = pci.Read16 PCI_CFG_DEVICE_ID
        if did <> PCI_DEVICE_ID_RTL8822BE then
            Rtw88Err (ErrBadDevice did)
        else
            let cls = pci.Read32 PCI_CFG_CLASS_REV >>> 8
            if cls <> PCI_CLASS_NET_OTHER then
                Rtw88Err (ErrBadClass cls)
            else
                let cmd = pci.Read16 PCI_CFG_COMMAND
                let enabled = cmd ||| PCI_CMD_MEM ||| PCI_CMD_BUS_MASTER
                pci.Write16 PCI_CFG_COMMAND enabled
                Rtw88Ok (pci.Read16 PCI_CFG_COMMAND)

// ============================================================================
// RTL8822BE Power-On / Power-Off Sequence (Linux rtw8822b.c + mac.c)
// ============================================================================

[<Struct>]
type private PwrCmd = {
    Offset: uint32
    CutMask: byte
    IsPoll: bool
    Mask: byte
    Value: byte
}

let private pwrWr (off: uint32) (cutMask: byte) (mask: byte) (v: byte) : PwrCmd =
    { Offset = off; CutMask = cutMask; IsPoll = false; Mask = mask; Value = v }

let private pwrPoll (off: uint32) (cutMask: byte) (mask: byte) (v: byte) : PwrCmd =
    { Offset = off; CutMask = cutMask; IsPoll = true; Mask = mask; Value = v }

// Exact PCI-filtered entries from Linux card_enable_flow_8822b
let private pwrOnSeq8822be : PwrCmd[] = [|
    // trans_carddis_to_cardemu_8822b
    pwrWr 0x0005u 0xFFuy 0x1Cuy 0x00uy
    pwrWr 0x0075u 0xFFuy 0x01uy 0x01uy
    pwrPoll 0x0006u 0xFFuy 0x02uy 0x02uy
    pwrWr 0x0075u 0xFFuy 0x01uy 0x00uy
    // trans_cardemu_to_act_8822b
    pwrWr 0x0006u 0xFFuy 0x01uy 0x01uy
    pwrWr 0x0005u 0xFFuy 0x80uy 0x00uy
    pwrWr 0x0005u 0xFFuy 0x18uy 0x00uy
    pwrWr 0x0005u 0xFFuy 0x01uy 0x01uy
    pwrPoll 0x0005u 0xFFuy 0x01uy 0x00uy
    pwrWr 0x0020u 0xFFuy 0x08uy 0x08uy
    pwrWr 0x10A8u 0x04uy 0xFFuy 0x00uy // cut C
    pwrWr 0x10A9u 0x04uy 0xFFuy 0xEFuy
    pwrWr 0x10AAu 0x04uy 0xFFuy 0x0Cuy
    pwrWr 0x0029u 0xFFuy 0xFFuy 0xF9uy
    pwrWr 0x0024u 0xFFuy 0x04uy 0x00uy
    pwrWr 0x0074u 0xFFuy 0x20uy 0x20uy
    pwrWr 0x00AFu 0xFFuy 0x20uy 0x20uy
|]

// Exact PCI-filtered entries from Linux card_disable_flow_8822b
let private pwrOffSeq8822be : PwrCmd[] = [|
    // trans_act_to_cardemu_8822b
    pwrWr 0x0093u 0xFFuy 0x08uy 0x00uy
    pwrWr 0x001Fu 0xFFuy 0xFFuy 0x00uy
    pwrWr 0x00EFu 0xFFuy 0xFFuy 0x00uy
    pwrWr 0x0049u 0xFFuy 0x02uy 0x00uy
    pwrWr 0x0006u 0xFFuy 0x01uy 0x01uy
    pwrWr 0x0002u 0xFFuy 0x02uy 0x00uy
    pwrWr 0x0005u 0xFFuy 0x02uy 0x02uy
    pwrPoll 0x0005u 0xFFuy 0x02uy 0x00uy
    pwrWr 0x0020u 0xFFuy 0x08uy 0x00uy
    // trans_cardemu_to_carddis_8822b
    pwrWr 0x0067u 0xFFuy 0x20uy 0x00uy
    pwrWr 0x0005u 0xFFuy 0x04uy 0x04uy
    pwrWr 0x0081u 0xFFuy 0xC0uy 0x00uy
    pwrWr 0x0090u 0xFFuy 0x02uy 0x00uy
|]

let private runPowerSeq (bus: Rtw88Bus) (cutVersion: int) (seq: PwrCmd[]) : Rtw88Result<unit> =
    let cutMask = byte (1 <<< (cutVersion &&& 7))
    let mutable i = 0
    let mutable err = None
    while i < seq.Length && err.IsNone do
        let c = seq.[i]
        if (c.CutMask &&& cutMask) <> 0uy then
            if c.IsPoll then
                if not (pollReg8 bus c.Offset c.Mask c.Value POLL_LIMIT) then
                    // PCI retry: toggle BIT_PFM_WOWL on REG_SYS_PW_CTRL
                    let v = bus.Read8 REG_SYS_PW_CTRL
                    bus.Write8 REG_SYS_PW_CTRL (v ||| BIT_PFM_WOWL)
                    bus.Write8 REG_SYS_PW_CTRL (v &&& ~~~BIT_PFM_WOWL)
                    if not (pollReg8 bus c.Offset c.Mask c.Value POLL_LIMIT) then
                        err <- Some (ErrPowerPollTimeout c.Offset)
            else
                write8Mask bus c.Offset c.Mask c.Value
        i <- i + 1
    match err with
    | Some e -> Rtw88Err e
    | None -> Rtw88Ok ()

let private preSystemCfg (bus: Rtw88Bus) : unit =
    bus.Write8 REG_RSV_CTRL 0uy
    write32Mask bus REG_HCI_OPT_CTRL BIT_USB_SUS_DIS BIT_USB_SUS_DIS
    write32Mask bus REG_PAD_CTRL1 (BIT_PAPE_WLBT_SEL ||| BIT_LNAON_WLBT_SEL) (BIT_PAPE_WLBT_SEL ||| BIT_LNAON_WLBT_SEL)
    write32Mask bus REG_LED_CFG (BIT_PAPE_SEL_EN ||| BIT_LNAON_SEL_EN) 0u
    write32Mask bus REG_GPIO_MUXCFG BIT_WLRFE_4_5_EN BIT_WLRFE_4_5_EN
    write8Mask bus REG_SYS_FUNC_EN (byte (BIT_FEN_BB_RSTB ||| BIT_FEN_BB_GLB_RST)) 0uy
    write8Mask bus REG_RF_CTRL (BIT_RF_SDM_RSTB ||| BIT_RF_RSTB ||| BIT_RF_EN) 0uy
    write32Mask bus REG_WLRF1 BIT_WLRF1_BBRF_EN 0u

let private initSystemCfg (bus: Rtw88Bus) : unit =
    write32Mask bus REG_CPU_DMEM_CON (BIT_WL_PLATFORM_RST ||| BIT_DDMA_EN) (BIT_WL_PLATFORM_RST ||| BIT_DDMA_EN)
    let curFuncHi = bus.Read8 (REG_SYS_FUNC_EN + 1u)
    bus.Write8 (REG_SYS_FUNC_EN + 1u) (curFuncHi ||| RTW8822B_SYS_FUNC_EN)
    let crExt3 = bus.Read8 (REG_CR_EXT + 3u)
    bus.Write8 (REG_CR_EXT + 3u) ((crExt3 &&& 0xF0uy) ||| 0x0Cuy)
    let mcu = bus.Read32 REG_MCUFW_CTRL
    if (mcu &&& BIT_BOOT_FSPI_EN) <> 0u then
        bus.Write32 REG_MCUFW_CTRL (mcu &&& ~~~BIT_BOOT_FSPI_EN)
        write32Mask bus REG_GPIO_MUXCFG BIT_FSPI_EN 0u

/// Probes chip revision/RF type from REG_SYS_CFG1 and runs full RTL8822BE MAC power-on.
let powerOn (state: Rtw88State) : Rtw88Result<unit> =
    let cfg1 = state.Bus.Read32 REG_SYS_CFG1
    state.CutVersion <- int ((cfg1 >>> 12) &&& 0xFu)
    state.Is2T2R <- (cfg1 &&& BIT_RF_TYPE_ID) <> 0u
    preSystemCfg state.Bus
    // If already powered on (REG_CR <> 0xEA), cycle off first like Linux rtw_mac_power_on.
    let needCycle = state.Bus.Read8 REG_CR <> CR_POWER_OFF_MARKER
    let cycleRes =
        if needCycle then
            match runPowerSeq state.Bus state.CutVersion pwrOffSeq8822be with
            | Rtw88Err e -> Rtw88Err e
            | Rtw88Ok () ->
                preSystemCfg state.Bus
                Rtw88Ok ()
        else Rtw88Ok ()
    match cycleRes with
    | Rtw88Err e -> Rtw88Err e
    | Rtw88Ok () ->
        match runPowerSeq state.Bus state.CutVersion pwrOnSeq8822be with
        | Rtw88Err e -> Rtw88Err e
        | Rtw88Ok () ->
            initSystemCfg state.Bus
            state.PoweredOn <- true
            Rtw88Ok ()

/// Powers off RTL8822BE MAC cleanly.
let powerOff (state: Rtw88State) : Rtw88Result<unit> =
    if state.Bus.Read8 REG_CR = CR_POWER_OFF_MARKER then
        state.PoweredOn <- false
        state.FwLoaded <- false
        Rtw88Ok ()
    else
        match runPowerSeq state.Bus state.CutVersion pwrOffSeq8822be with
        | Rtw88Err e -> Rtw88Err e
        | Rtw88Ok () ->
            state.PoweredOn <- false
            state.FwLoaded <- false
            Rtw88Ok ()

// ============================================================================
// eFuse physical read, logical decode & MAC / board / TX-power extraction
// ============================================================================

let readEfuseByte (bus: Rtw88Bus) (efuseOff: int) : Rtw88Result<byte> =
    let cur = bus.Read32 REG_EFUSE_CTRL
    let cleared = cur &&& ~~~(BIT_MASK_EF_DATA ||| BITS_EF_ADDR ||| BIT_EF_FLAG)
    let cmd = cleared ||| ((uint32 efuseOff &&& BIT_MASK_EF_ADDR) <<< BIT_SHIFT_EF_ADDR)
    bus.Write32 REG_EFUSE_CTRL cmd
    let mutable tries = 0
    let mutable ready = false
    let mutable regVal = 0u
    while not ready && tries < EFUSE_POLL_LIMIT do
        regVal <- bus.Read32 REG_EFUSE_CTRL
        if (regVal &&& BIT_EF_FLAG) <> 0u then ready <- true
        else tries <- tries + 1
    if not ready then Rtw88Err (ErrEfuseTimeout efuseOff)
    else Rtw88Ok (byte (regVal &&& BIT_MASK_EF_DATA))

let readPhysicalEfuse (bus: Rtw88Bus) : Rtw88Result<byte[]> =
    // Select WiFi eFuse bank (bank 0) and disable 2.5V LDO programming voltage.
    write32Mask bus REG_LDO_EFUSE_CTRL BIT_MASK_EFUSE_BANK_SEL (RTW_EFUSE_BANK_WIFI <<< 8)
    write8Mask bus REG_LDO_EFUSE_CTRL BIT_LDO25_EN 0uy
    let out = Array.zeroCreate<byte> EFUSE_PHY_SIZE
    let mutable i = 0
    let mutable err = None
    while i < EFUSE_PHY_SIZE && err.IsNone do
        match readEfuseByte bus i with
        | Rtw88Ok b ->
            out.[i] <- b
            i <- i + 1
        | Rtw88Err e -> err <- Some e
    match err with
    | Some e -> Rtw88Err e
    | None -> Rtw88Ok out

/// Decodes RTL8822B physical OTP (1024 B, 96 B protected) into logical map (768 B).
/// Supports both 1-byte and 2-byte Realtek headers (Linux efuse.c).
let decodeLogicalEfuse (phy: byte[]) : Rtw88Result<byte[]> =
    if phy.Length <> EFUSE_PHY_SIZE then Rtw88Err (ErrInvalidLength phy.Length)
    else
        let limit = EFUSE_PHY_SIZE - EFUSE_PROTECT_SIZE
        let log = Array.create EFUSE_LOG_SIZE 0xFFuy
        let mutable p = 0
        let mutable stop = false
        let mutable badAt = -1
        while not stop && badAt < 0 && p < limit do
            let h1 = int phy.[p]
            let h2 = if p + 1 < limit then int phy.[p + 1] else 0xFF
            if h1 = 0xFF || (((h1 &&& 0x1F) = 0x0F) && h2 = 0xFF) then
                stop <- true
            else
                let blkIdx, wordEn =
                    if (h1 &&& 0x1F) = 0x0F then
                        let b = ((h2 &&& 0xF0) >>> 1) ||| ((h1 >>> 5) &&& 0x07)
                        p <- p + 2
                        b, (h2 &&& 0x0F)
                    else
                        let b = (h1 &&& 0xF0) >>> 4
                        p <- p + 1
                        b, (h1 &&& 0x0F)
                for w in 0 .. 3 do
                    if badAt < 0 && (wordEn &&& (1 <<< w)) = 0 then
                        let l = (blkIdx <<< 3) + (w <<< 1)
                        if p + 2 > limit || l + 2 > EFUSE_LOG_SIZE then
                            badAt <- p
                        else
                            log.[l] <- phy.[p]
                            log.[l + 1] <- phy.[p + 1]
                            p <- p + 2
        if badAt >= 0 then Rtw88Err (ErrEfuseCorrupt badAt)
        else Rtw88Ok log

let isValidMac (mac: byte[]) : bool =
    if mac.Length <> 6 then false
    else
        let mutable allZero = true
        let mutable allFf = true
        for i in 0 .. 5 do
            if mac.[i] <> 0uy then allZero <- false
            if mac.[i] <> 0xFFuy then allFf <- false
        not allZero && not allFf && (mac.[0] &&& 0x01uy) = 0uy

let readEfuseInfo (state: Rtw88State) : Rtw88Result<Rtw88EfuseInfo> =
    match readPhysicalEfuse state.Bus with
    | Rtw88Err e -> Rtw88Err e
    | Rtw88Ok phy ->
        match decodeLogicalEfuse phy with
        | Rtw88Err e -> Rtw88Err e
        | Rtw88Ok log ->
            let mac = Array.zeroCreate<byte> 6
            for i in 0 .. 5 do
                mac.[i] <- log.[EFUSE_LOG_MAC_PCIE + i]
            if not (isValidMac mac) then Rtw88Err ErrInvalidMac
            else
                for i in 0 .. 5 do
                    state.MacAddr.[i] <- mac.[i]
                state.HasMacAddr <- true
                let rfe = log.[EFUSE_LOG_RFE_OPT]
                let plan = if log.[EFUSE_LOG_CHAN_PLAN] = 0xFFuy then 0x7Fuy else log.[EFUSE_LOG_CHAN_PLAN]
                let xtal = if log.[EFUSE_LOG_XTAL_K] = 0xFFuy then 0uy else log.[EFUSE_LOG_XTAL_K]
                let board = if log.[EFUSE_LOG_BOARD_OPT] = 0xFFuy then 0uy else log.[EFUSE_LOG_BOARD_OPT]
                state.RfeOption <- rfe
                state.ChannelPlan <- plan
                state.CrystalCap <- xtal
                Rtw88Ok {
                    MacAddr = mac
                    RfeOption = rfe
                    ChannelPlan = plan
                    CrystalCap = xtal
                    ThermalMeter = log.[EFUSE_LOG_THERMAL]
                    BoardOption = board
                    CountryCode0 = log.[EFUSE_LOG_COUNTRY]
                    CountryCode1 = log.[EFUSE_LOG_COUNTRY + 1]
                    TxPwrIdx2gA = log.[EFUSE_LOG_TXPWR_BASE]
                    TxPwrIdx2gB = log.[EFUSE_LOG_TXPWR_BASE + 0x2A]
                    TxPwrIdx5gA = log.[EFUSE_LOG_TXPWR_BASE + 0x12]
                    TxPwrIdx5gB = log.[EFUSE_LOG_TXPWR_BASE + 0x3C]
                }

// ============================================================================
// TX descriptor (48 B) & PCIe TX/RX buffer descriptor helpers (zero-alloc)
// ============================================================================

/// Computes the 16-bit XOR checksum over the first 16 16-bit words of a 48-byte TXD
/// and stores it in w7[15:0] (matching Linux fill_txdesc_checksum_common(txdesc, 16)).
let fillTxDescChecksum (txDesc: byte[]) : unit =
    wrU16 txDesc 28 0us
    let mutable csum = 0us
    for w in 0 .. 15 do
        csum <- csum ^^^ rdU16 txDesc (w * 2)
    wrU16 txDesc 28 csum

let private fillTxDescInto
    (txDesc: byte[])
    (pktSize: int)
    (qsel: uint32)
    (macId: uint32)
    (isBmc: bool)
    (useRate: bool)
    (dataRate: uint32)
    (secType: uint32)
    (hwSeq: bool) : unit =
    zeroBytes txDesc 0 RTW_TX_DESC_SIZE
    let w0 =
        (uint32 pktSize &&& 0xFFFFu)
        ||| ((uint32 RTW_TX_DESC_SIZE &&& 0xFFu) <<< 16)
        ||| (if isBmc then 1u <<< 24 else 0u)
        ||| (1u <<< 26) // LS
        ||| (if qsel = QSEL_BEACON || qsel = QSEL_H2C then 1u <<< 31 else 0u)
    let w1 =
        (macId &&& 0xFFu)
        ||| ((qsel &&& 0x1Fu) <<< 8)
        ||| ((secType &&& 0x3u) <<< 22)
    let w3 = if useRate then (1u <<< 8) else 0u
    let w4 = dataRate &&& 0x7Fu
    let w8 = if hwSeq then (1u <<< 15) else 0u
    wrU32 txDesc 0 w0
    wrU32 txDesc 4 w1
    wrU32 txDesc 12 w3
    wrU32 txDesc 16 w4
    wrU32 txDesc 32 w8
    fillTxDescChecksum txDesc

// ============================================================================
// PCIe TX / RX ring initialization & control
// ============================================================================

let private txQueueRegs (queue: int) : uint32 * uint32 * uint32 =
    match queue with
    | 0 -> RTK_PCI_TXBD_DESA_BKQ,   RTK_PCI_TXBD_NUM_BKQ,   RTK_PCI_TXBD_IDX_BKQ
    | 1 -> RTK_PCI_TXBD_DESA_BEQ,   RTK_PCI_TXBD_NUM_BEQ,   RTK_PCI_TXBD_IDX_BEQ
    | 2 -> RTK_PCI_TXBD_DESA_VIQ,   RTK_PCI_TXBD_NUM_VIQ,   RTK_PCI_TXBD_IDX_VIQ
    | 3 -> RTK_PCI_TXBD_DESA_VOQ,   RTK_PCI_TXBD_NUM_VOQ,   RTK_PCI_TXBD_IDX_VOQ
    | 4 -> RTK_PCI_TXBD_DESA_BCNQ,  0u,                     0u
    | 5 -> RTK_PCI_TXBD_DESA_MGMTQ, RTK_PCI_TXBD_NUM_MGMTQ, RTK_PCI_TXBD_IDX_MGMTQ
    | 6 -> RTK_PCI_TXBD_DESA_HI0Q,  RTK_PCI_TXBD_NUM_HI0Q,  RTK_PCI_TXBD_IDX_HI0Q
    | _ -> RTK_PCI_TXBD_DESA_H2CQ,  RTK_PCI_TXBD_NUM_H2CQ,  RTK_PCI_TXBD_IDX_H2CQ

let initTxRing
    (state: Rtw88State)
    (queue: int)
    (descBase: uint64)
    (bufBase: uint64)
    (slotSize: int)
    (len: int) : Rtw88Result<unit> =
    if queue < 0 || queue >= TXQ_COUNT then Rtw88Err (ErrRingNotInit queue)
    elif (queue <> TXQ_BCN && (len < 2 || len > 4095)) || (queue = TXQ_BCN && len < 1) then
        Rtw88Err (ErrInvalidRingSize len)
    elif slotSize < RTW_TX_DESC_SIZE + 16 || slotSize > 0xFFFF then
        Rtw88Err (ErrInvalidLength slotSize)
    elif descBase > 0xFFFFFFFFUL || bufBase + uint64 (len * slotSize) > 0xFFFFFFFFUL then
        Rtw88Err ErrBadDmaRange
    else
        let desaReg, numReg, _ = txQueueRegs queue
        let ring = state.TxRings.[queue]
        ring.DescBase <- descBase
        ring.BufBase <- bufBase
        ring.SlotSize <- slotSize
        ring.Len <- len
        ring.Wp <- 0
        ring.Rp <- 0
        ring.Initialized <- true
        if numReg <> 0u then
            state.Bus.Write16 numReg (uint16 (len &&& int TRX_BD_IDX_MASK))
        state.Bus.Write32 desaReg (uint32 descBase)
        Rtw88Ok ()

let initRxRing
    (state: Rtw88State)
    (descBase: uint64)
    (bufBase: uint64)
    (slotSize: int)
    (len: int) : Rtw88Result<unit> =
    if len < 2 || len > 512 then Rtw88Err (ErrInvalidRingSize len)
    elif slotSize < RTW_RX_DESC_SIZE + 64 || slotSize > 0xFFFF then Rtw88Err (ErrInvalidLength slotSize)
    elif descBase > 0xFFFFFFFFUL || bufBase + uint64 (len * slotSize) > 0xFFFFFFFFUL then Rtw88Err ErrBadDmaRange
    else
        let ring = state.RxRing
        ring.DescBase <- descBase
        ring.BufBase <- bufBase
        ring.SlotSize <- slotSize
        ring.Len <- len
        ring.Wp <- 0
        ring.Rp <- 0
        let mutable ok = true
        let mutable i = 0
        while ok && i < len do
            let slotBase = bufBase + uint64 (i * slotSize)
            wrU16 state.RxBdScratch 0 (uint16 slotSize)
            wrU16 state.RxBdScratch 2 0us
            wrU32 state.RxBdScratch 4 (uint32 slotBase)
            if not (state.Dma.WriteMem (descBase + uint64 (i * RTW_RX_BD_SIZE)) state.RxBdScratch 0 RTW_RX_BD_SIZE) then
                ok <- false
            else
                i <- i + 1
        if not ok then Rtw88Err ErrDmaFailed
        else
            state.Dma.Wmb ()
            state.Bus.Write16 RTK_PCI_RXBD_NUM_MPDUQ (uint16 (len &&& int TRX_BD_IDX_MASK))
            state.Bus.Write32 RTK_PCI_RXBD_DESA_MPDUQ (uint32 descBase)
            ring.Initialized <- true
            state.RxTag <- 0
            Rtw88Ok ()

/// Resets hardware TX/RX BD pointers and enables RX tag mode (rtw_pci_setup).
let setupPciDma (state: Rtw88State) : unit =
    let ctrl3 = state.Bus.Read8 (RTK_PCI_CTRL + 3u)
    state.Bus.Write8 (RTK_PCI_CTRL + 3u) (ctrl3 ||| 0xF7uy)
    state.Bus.Write32 RTK_PCI_TXBD_RWPTR_CLR 0xFFFFFFFFu
    write32Mask state.Bus RTK_PCI_TXBD_H2CQ_CSR (BIT_CLR_H2CQ_HOST_IDX ||| BIT_CLR_H2CQ_HW_IDX) (BIT_CLR_H2CQ_HOST_IDX ||| BIT_CLR_H2CQ_HW_IDX)
    write32Mask state.Bus RTK_PCI_CTRL (BIT_RST_TRXDMA_INTF ||| BIT_RX_TAG_EN) (BIT_RST_TRXDMA_INTF ||| BIT_RX_TAG_EN)
    for q in 0 .. TXQ_COUNT - 1 do
        state.TxRings.[q].Wp <- 0
        state.TxRings.[q].Rp <- 0
    state.RxRing.Wp <- 0
    state.RxRing.Rp <- 0
    state.RxTag <- 0

// ============================================================================
// Firmware header parsing & download (rtw8822b_fw.bin -> BCNQ + IDDMA)
// ============================================================================

/// Parses and validates the 64-byte Realtek rtw_fw_hdr and total image length.
let parseFirmwareHeader (fw: byte[]) : Rtw88Result<Rtw88FwHeader> =
    if fw.Length < RTW_FW_HDR_SIZE then
        Rtw88Err (ErrInvalidFwHeader fw.Length)
    else
        let fwSig = rdU16 fw 0
        if fwSig <> RTW_FW_SIG_8822B then
            Rtw88Err (ErrInvalidFwHeader (int fwSig))
        else
            let memUsage = fw.[0x18]
            let dmemSize = int (rdU32 fw 0x24)
            let imemSize = int (rdU32 fw 0x30)
            let ememSize = if (memUsage &&& 0x10uy) <> 0uy then int (rdU32 fw 0x34) else 0
            let expected =
                RTW_FW_HDR_SIZE
                + dmemSize + RTW_FW_CHKSUM_SIZE
                + imemSize + RTW_FW_CHKSUM_SIZE
                + (if ememSize > 0 then ememSize + RTW_FW_CHKSUM_SIZE else 0)
            if dmemSize <= 0 || imemSize <= 0 || expected <> fw.Length then
                Rtw88Err (ErrInvalidFwSize (expected, fw.Length))
            else
                Rtw88Ok {
                    Signature = fwSig
                    Category = fw.[2]
                    Func = fw.[3]
                    Version = rdU16 fw 4
                    Subversion = fw.[6]
                    Subindex = fw.[7]
                    Feature = rdU32 fw 0x0C
                    Month = fw.[0x10]
                    Day = fw.[0x11]
                    Hour = fw.[0x12]
                    Minute = fw.[0x13]
                    Year = rdU16 fw 0x14
                    MemUsage = memUsage
                    H2cFmtVer = rdU16 fw 0x1C
                    DmemBase = rdU32 fw 0x20 &&& 0x7FFFFFFFu
                    DmemSize = dmemSize
                    ImemBase = rdU32 fw 0x3C &&& 0x7FFFFFFFu
                    ImemSize = imemSize
                    EmemBase = rdU32 fw 0x38 &&& 0x7FFFFFFFu
                    EmemSize = ememSize
                }

let private wlanCpuEnable (bus: Rtw88Bus) (enable: bool) : unit =
    if enable then
        write8Mask bus (REG_RSV_CTRL + 1u) BIT_WLMCU_IOIF BIT_WLMCU_IOIF
        write8Mask bus (REG_SYS_FUNC_EN + 1u) 0x04uy 0x04uy
    else
        write8Mask bus (REG_SYS_FUNC_EN + 1u) 0x04uy 0x00uy
        write8Mask bus (REG_RSV_CTRL + 1u) BIT_WLMCU_IOIF 0x00uy

/// Writes a firmware or reserved-page chunk onto BCNQ and waits for BIT_BCN_VALID_V1.
let writeRsvdPageData (state: Rtw88State) (pgAddr: uint16) (data: byte[]) (off: int) (len: int) : Rtw88Result<unit> =
    let bcn = state.TxRings.[TXQ_BCN]
    if not bcn.Initialized then Rtw88Err (ErrRingNotInit TXQ_BCN)
    elif len <= 0 || len + RTW_TX_DESC_SIZE > bcn.SlotSize || off < 0 || off + len > data.Length then
        Rtw88Err (ErrInvalidLength len)
    else
        let bckpBcnCtrl = state.Bus.Read8 REG_BCN_CTRL
        state.Bus.Write16 REG_FIFOPAGE_CTRL_2 ((pgAddr &&& BIT_MASK_BCN_HEAD_1_V1) ||| BIT_BCN_VALID_V1)
        let bckpCr1 = state.Bus.Read8 (REG_CR + 1u)
        state.Bus.Write8 (REG_CR + 1u) (bckpCr1 ||| 0x01uy)
        state.Bus.Write8 REG_BCN_CTRL ((bckpBcnCtrl &&& ~~~BIT_EN_BCN_FUNCTION) ||| BIT_DIS_TSF_UDT)
        let bckpTxq = state.Bus.Read8 (REG_FWHW_TXQ_CTRL + 2u)
        state.Bus.Write8 (REG_FWHW_TXQ_CTRL + 2u) (bckpTxq &&& ~~~0x40uy)

        // Build 48-byte TXD + payload in BCNQ slot 0, then program BCNQ BD[0..1].
        fillTxDescInto state.TxDescScratch len QSEL_BEACON 0u false false 0u 0u false
        let slotBase = bcn.BufBase
        let writeOk =
            state.Dma.WriteMem slotBase state.TxDescScratch 0 RTW_TX_DESC_SIZE
            && state.Dma.WriteMem (slotBase + uint64 RTW_TX_DESC_SIZE) data off len
        let res =
            if not writeOk then Rtw88Err ErrDmaFailed
            else
                let totalLen = RTW_TX_DESC_SIZE + len
                let psbLen = uint16 (((totalLen - 1) / 128 + 1) ||| 0x8000) // OWN bit 15 set for BCNQ
                wrU16 state.TxBdScratch 0 (uint16 RTW_TX_DESC_SIZE)
                wrU16 state.TxBdScratch 2 psbLen
                wrU32 state.TxBdScratch 4 (uint32 slotBase)
                wrU16 state.TxBdScratch 8 (uint16 len)
                wrU16 state.TxBdScratch 10 0us
                wrU32 state.TxBdScratch 12 (uint32 (slotBase + uint64 RTW_TX_DESC_SIZE))
                if not (state.Dma.WriteMem bcn.DescBase state.TxBdScratch 0 RTW_TX_BD_SIZE) then
                    Rtw88Err ErrDmaFailed
                else
                    state.Dma.Wmb ()
                    let work = state.Bus.Read8 RTK_PCI_TXBD_BCN_WORK
                    state.Bus.Write8 RTK_PCI_TXBD_BCN_WORK (work ||| BIT_PCI_BCNQ_FLAG)
                    if pollReg16 state.Bus REG_FIFOPAGE_CTRL_2 BIT_BCN_VALID_V1 BIT_BCN_VALID_V1 POLL_LIMIT then
                        Rtw88Ok ()
                    else
                        Rtw88Err ErrFwBcnValidTimeout

        // Restore beacon/CR control registers (matching Linux rtw_fw_write_data_rsvd_page).
        state.Bus.Write16 REG_FIFOPAGE_CTRL_2 (state.RsvdBoundary ||| BIT_BCN_VALID_V1)
        state.Bus.Write8 REG_BCN_CTRL bckpBcnCtrl
        state.Bus.Write8 (REG_FWHW_TXQ_CTRL + 2u) bckpTxq
        state.Bus.Write8 (REG_CR + 1u) bckpCr1
        res

let private iddmaDownloadChunk (bus: Rtw88Bus) (srcOcp: uint32) (dstOcp: uint32) (len: int) (isFirst: bool) : Rtw88Result<unit> =
    if not (pollReg32 bus REG_DDMA_CH0CTRL BIT_DDMACH0_OWN 0u POLL_LIMIT) then
        Rtw88Err ErrFwDdmaTimeout
    else
        let ctrl =
            BIT_DDMACH0_OWN
            ||| BIT_DDMACH0_CHKSUM_EN
            ||| (uint32 len &&& BIT_MASK_DDMACH0_DLEN)
            ||| (if isFirst then 0u else BIT_DDMACH0_CHKSUM_CONT)
        bus.Write32 REG_DDMA_CH0SA srcOcp
        bus.Write32 REG_DDMA_CH0DA dstOcp
        bus.Write32 REG_DDMA_CH0CTRL ctrl
        if pollReg32 bus REG_DDMA_CH0CTRL BIT_DDMACH0_OWN 0u POLL_LIMIT then Rtw88Ok ()
        else Rtw88Err ErrFwDdmaTimeout

let private downloadFwSection (state: Rtw88State) (fw: byte[]) (secOff: int) (dstOcp: uint32) (secSize: int) : Rtw88Result<unit> =
    write32Mask state.Bus REG_DDMA_CH0CTRL BIT_DDMACH0_RESET_CHKSUM BIT_DDMACH0_RESET_CHKSUM
    let mutable off = 0
    let mutable first = true
    let mutable err = None
    while off < secSize && err.IsNone do
        let rem = secSize - off
        let chunk = if rem > RTW_FW_CHUNK_MAX then RTW_FW_CHUNK_MAX else rem
        match writeRsvdPageData state 0us fw (secOff + off) chunk with
        | Rtw88Err e -> err <- Some e
        | Rtw88Ok () ->
            match iddmaDownloadChunk state.Bus (OCPBASE_TXBUF_88XX + uint32 RTW_TX_DESC_SIZE) (dstOcp + uint32 off) chunk first with
            | Rtw88Err e -> err <- Some e
            | Rtw88Ok () ->
                first <- false
                off <- off + chunk
    match err with
    | Some e -> Rtw88Err e
    | None ->
        let chkFail = (state.Bus.Read32 REG_DDMA_CH0CTRL &&& BIT_DDMACH0_CHKSUM_STS) <> 0u
        let curCtrl = state.Bus.Read8 REG_MCUFW_CTRL
        if chkFail then
            let badCtrl =
                if dstOcp < OCPBASE_DMEM_88XX then (curCtrl ||| byte BIT_IMEM_DW_OK) &&& ~~~(byte BIT_IMEM_CHKSUM_OK)
                else (curCtrl ||| byte BIT_DMEM_DW_OK) &&& ~~~(byte BIT_DMEM_CHKSUM_OK)
            state.Bus.Write8 REG_MCUFW_CTRL badCtrl
            Rtw88Err ErrFwChecksumFail
        else
            let okCtrl =
                if dstOcp < OCPBASE_DMEM_88XX then curCtrl ||| byte (BIT_IMEM_DW_OK ||| BIT_IMEM_CHKSUM_OK)
                else curCtrl ||| byte (BIT_DMEM_DW_OK ||| BIT_DMEM_CHKSUM_OK)
            state.Bus.Write8 REG_MCUFW_CTRL okCtrl
            Rtw88Ok ()

/// Downloads an RTL8822BE firmware image (rtw8822b_fw.bin) and waits for FW_READY.
let downloadFirmware (state: Rtw88State) (fw: byte[]) : Rtw88Result<Rtw88FwHeader> =
    match parseFirmwareHeader fw with
    | Rtw88Err e -> Rtw88Err e
    | Rtw88Ok hdr ->
        wlanCpuEnable state.Bus false
        // Backup registers (Linux download_firmware_reg_backup)
        let bckpPqMap1 = state.Bus.Read8 (REG_TXDMA_PQ_MAP + 1u)
        let bckpCr = state.Bus.Read8 REG_CR
        let bckpFifo1 = state.Bus.Read16 REG_FIFOPAGE_INFO_1
        let bckpRqpn2 = state.Bus.Read32 REG_RQPN_CTRL_2 ||| BIT_LD_RQPN
        let bckpBcnCtrl = state.Bus.Read8 REG_BCN_CTRL

        state.Bus.Write8 (REG_TXDMA_PQ_MAP + 1u) 0xC0uy // HIQ -> HIGH
        state.Bus.Write8 REG_CR (byte (BIT_HCI_TXDMA_EN ||| BIT_TXDMA_EN))
        state.Bus.Write32 RTK_PCI_TXBD_H2CQ_CSR BIT_H2CQ_FULL
        state.Bus.Write16 REG_FIFOPAGE_INFO_1 0x0200us
        state.Bus.Write32 REG_RQPN_CTRL_2 bckpRqpn2
        state.Bus.Write8 REG_BCN_CTRL ((bckpBcnCtrl &&& ~~~BIT_EN_BCN_FUNCTION) ||| BIT_DIS_TSF_UDT)

        // Reset CPU platform (download_firmware_reset_platform)
        write8Mask state.Bus (REG_CPU_DMEM_CON + 2u) 0x01uy 0x00uy
        write8Mask state.Bus (REG_SYS_CLK_CTRL + 1u) 0x40uy 0x00uy
        write8Mask state.Bus (REG_CPU_DMEM_CON + 2u) 0x01uy 0x01uy
        write8Mask state.Bus (REG_SYS_CLK_CTRL + 1u) 0x40uy 0x40uy

        // Enable FWDL
        let curFw = state.Bus.Read16 REG_MCUFW_CTRL &&& 0x3800us
        state.Bus.Write16 REG_MCUFW_CTRL (curFw ||| uint16 BIT_MCUFWDL_EN)

        let dmemTotal = hdr.DmemSize + RTW_FW_CHKSUM_SIZE
        let imemTotal = hdr.ImemSize + RTW_FW_CHKSUM_SIZE
        let ememTotal = if hdr.EmemSize > 0 then hdr.EmemSize + RTW_FW_CHKSUM_SIZE else 0

        let dlRes =
            match downloadFwSection state fw RTW_FW_HDR_SIZE hdr.DmemBase dmemTotal with
            | Rtw88Err e -> Rtw88Err e
            | Rtw88Ok () ->
                match downloadFwSection state fw (RTW_FW_HDR_SIZE + dmemTotal) hdr.ImemBase imemTotal with
                | Rtw88Err e -> Rtw88Err e
                | Rtw88Ok () ->
                    if ememTotal > 0 then
                        downloadFwSection state fw (RTW_FW_HDR_SIZE + dmemTotal + imemTotal) hdr.EmemBase ememTotal
                    else Rtw88Ok ()

        // Restore registers before enabling CPU
        state.Bus.Write8 (REG_TXDMA_PQ_MAP + 1u) bckpPqMap1
        state.Bus.Write8 REG_CR bckpCr
        state.Bus.Write32 RTK_PCI_TXBD_H2CQ_CSR BIT_H2CQ_FULL
        state.Bus.Write16 REG_FIFOPAGE_INFO_1 bckpFifo1
        state.Bus.Write32 REG_RQPN_CTRL_2 bckpRqpn2
        state.Bus.Write8 REG_BCN_CTRL bckpBcnCtrl

        match dlRes with
        | Rtw88Err e ->
            write8Mask state.Bus REG_MCUFW_CTRL (byte BIT_MCUFWDL_EN) 0uy
            write8Mask state.Bus (REG_SYS_FUNC_EN + 1u) 0x04uy 0x04uy
            Rtw88Err e
        | Rtw88Ok () ->
            state.Bus.Write32 REG_TXDMA_STATUS BIT_TXDMA_PAGE_OVF
            let fwCtrl = state.Bus.Read16 REG_MCUFW_CTRL
            if (uint32 fwCtrl &&& BIT_CHECK_SUM_OK) <> BIT_CHECK_SUM_OK then
                write8Mask state.Bus REG_MCUFW_CTRL (byte BIT_MCUFWDL_EN) 0uy
                Rtw88Err ErrFwChecksumFail
            else
                state.Bus.Write16 REG_MCUFW_CTRL ((fwCtrl ||| uint16 BIT_FW_DW_RDY) &&& ~~~(uint16 BIT_MCUFWDL_EN))
                wlanCpuEnable state.Bus true
                if pollReg16 state.Bus REG_MCUFW_CTRL (uint16 FW_READY_MASK) (uint16 FW_READY) POLL_LIMIT then
                    setupPciDma state
                    state.H2cBoxNum <- 0
                    state.H2cSeq <- 0us
                    state.FwLoaded <- true
                    state.FwVersion <- hdr.Version
                    state.FwSubversion <- hdr.Subversion
                    state.H2cVersion <- hdr.H2cFmtVer
                    Rtw88Ok hdr
                else
                    let last = state.Bus.Read32 REG_MCUFW_CTRL
                    write8Mask state.Bus REG_MCUFW_CTRL (byte BIT_MCUFWDL_EN) 0uy
                    Rtw88Err (ErrFwInitTimeout last)

// ============================================================================
// MAC / LLT / FIFO / BB / RF / Channel Tuning / Security CAM
// ============================================================================

/// Initializes TXDMA queue mapping, FIFO page boundaries, Auto-LLT, H2C queue,
/// WMAC/EDCA/RCR, and BB/RF power domain (Linux rtw_mac_init + rtw8822b_mac_init).
let initMacAndLlt (state: Rtw88State) : Rtw88Result<unit> =
    // 1. TXDMA priority queue map (PCIe entry from rqpn_table_8822b: HI=3, MG=3, BK=1, BE=2, VI=2, VO=3)
    let pqMap =
        (3us <<< 14) ||| (3us <<< 12) ||| (1us <<< 10) ||| (2us <<< 8) ||| (2us <<< 6) ||| (3us <<< 4)
    state.Bus.Write16 REG_TXDMA_PQ_MAP pqMap
    state.Bus.Write8 REG_CR 0uy
    state.Bus.Write8 REG_CR MAC_TRX_ENABLE
    state.Bus.Write32 RTK_PCI_TXBD_H2CQ_CSR BIT_H2CQ_FULL

    // 2. Compute TRX FIFO boundaries (262144 / 128 = 2048 pages; rsvd = 8+2+8+8+4 = 30 pages)
    let txffPages = RTW_TXFF_SIZE / RTW_TX_PAGE_SIZE
    let rsvdPages =
        RTW_RSVD_DRV_PG_NUM + RTW_RSVD_H2C_EXTRA_NUM + RTW_RSVD_H2C_STATIC_NUM
        + RTW_RSVD_H2CQ_NUM + RTW_RSVD_CPU_INSTR_NUM + RTW_RSVD_FW_TXBUF_NUM
    let rsvdBoundary = uint16 (txffPages - rsvdPages)
    let fwTxBufPage = uint16 (txffPages - RTW_RSVD_FW_TXBUF_NUM)
    let h2cqPage = uint16 (int fwTxBufPage - RTW_RSVD_H2CQ_NUM)
    state.RsvdBoundary <- rsvdBoundary
    state.RsvdFwTxBufPage <- fwTxBufPage
    state.RsvdH2cqPage <- h2cqPage

    // PCIe page_table_8822b: hq=64, lq=64, nq=64, exq=0, gapq=1
    let hq = 64us
    let lq = 64us
    let nq = 64us
    let exq = 0us
    let pubq = uint16 (int rsvdBoundary - int hq - int lq - int nq - int exq - 1)
    state.Bus.Write16 REG_FIFOPAGE_INFO_1 hq
    state.Bus.Write16 REG_FIFOPAGE_INFO_2 lq
    state.Bus.Write16 REG_FIFOPAGE_INFO_3 nq
    state.Bus.Write16 REG_FIFOPAGE_INFO_4 exq
    state.Bus.Write16 REG_FIFOPAGE_INFO_5 pubq
    write32Mask state.Bus REG_RQPN_CTRL_2 BIT_LD_RQPN BIT_LD_RQPN

    state.Bus.Write16 REG_FIFOPAGE_CTRL_2 rsvdBoundary
    write8Mask state.Bus (REG_FWHW_TXQ_CTRL + 2u) 0x10uy 0x10uy
    state.Bus.Write16 REG_BCNQ_BDNY_V1 rsvdBoundary
    state.Bus.Write16 (REG_FIFOPAGE_CTRL_2 + 2u) rsvdBoundary
    state.Bus.Write16 REG_BCNQ1_BDNY_V1 rsvdBoundary
    state.Bus.Write32 REG_RXFF_BNDY (uint32 (RTW_RXFF_SIZE - RTW_C2H_PKT_BUF - 1))

    // 3. Auto-LLT initialization (REG_AUTO_LLT_V1)
    write8Mask state.Bus REG_AUTO_LLT_V1 BIT_AUTO_INIT_LLT_V1 BIT_AUTO_INIT_LLT_V1
    if not (pollReg8 state.Bus REG_AUTO_LLT_V1 BIT_AUTO_INIT_LLT_V1 0uy POLL_LIMIT) then
        Rtw88Err ErrLltTimeout
    else
        state.Bus.Write8 (REG_CR + 3u) 0uy

        // 4. H2C packet FIFO pointers
        let h2cHead = uint32 h2cqPage <<< RTW_TX_PAGE_SHIFT
        let h2cSize = uint32 RTW_RSVD_H2CQ_NUM <<< RTW_TX_PAGE_SHIFT
        write32Mask state.Bus REG_H2C_HEAD 0x0003FFFFu h2cHead
        write32Mask state.Bus REG_H2C_READ_ADDR 0x0003FFFFu h2cHead
        write32Mask state.Bus REG_H2C_TAIL 0x0003FFFFu (h2cHead + h2cSize)
        write8Mask state.Bus REG_H2C_INFO 0x03uy 0x01uy
        write8Mask state.Bus REG_H2C_INFO 0x04uy 0x04uy
        write8Mask state.Bus (REG_TXDMA_OFFSET_CHK + 1u) 0x80uy 0x80uy

        // 5. RTL8822B protocol / EDCA / WMAC init (rtw8822b_mac_init)
        write8Mask state.Bus REG_SW_AMPDU_BURST_CTRL 0x40uy 0x00uy
        state.Bus.Write8 REG_AMPDU_MAX_TIME_V1 0x70uy
        write8Mask state.Bus REG_TX_HANG_CTRL BIT_EN_EOF_V1 BIT_EN_EOF_V1
        state.Bus.Write32 REG_PROT_MODE_CTRL 0x202008FFu
        state.Bus.Write16 (REG_BAR_MODE_CTRL + 2u) 0x0801us
        state.Bus.Write16 REG_TXPAUSE 0x0000us
        state.Bus.Write8 REG_SLOT 0x09uy
        state.Bus.Write8 REG_PIFS 0x19uy
        state.Bus.Write32 REG_SIFS 0x10100E0Au
        state.Bus.Write16 (REG_EDCA_VO_PARAM + 2u) 0x0186us
        state.Bus.Write16 (REG_EDCA_VI_PARAM + 2u) 0x03BCus
        state.Bus.Write32 REG_RD_NAV_NXT 0x001B0005u
        state.Bus.Write16 REG_RXTSF_OFFSET_CCK 0x3030us
        write8Mask state.Bus REG_BCN_CTRL BIT_EN_BCN_FUNCTION BIT_EN_BCN_FUNCTION
        state.Bus.Write32 REG_TBTT_PROHIBIT 0x00006404u
        state.Bus.Write8 REG_DRVERLYINT 0x04uy
        state.Bus.Write8 REG_BCNDMATIM 0x02uy

        // WMAC RX filters & DRV_INFO
        state.Bus.Write32 REG_RXFLTMAP0 0x0FFFFFFFu
        state.Bus.Write16 REG_RXFLTMAP2 0xFFFFus
        state.Bus.Write32 REG_RCR state.Rcr
        state.Bus.Write8 REG_RX_PKT_LIMIT 24uy // 12288 >> 9
        state.Bus.Write8 (REG_TCR + 2u) 0x30uy
        state.Bus.Write8 (REG_TCR + 1u) 0x30uy
        state.Bus.Write8 REG_RX_DRVINFO_SZ (byte RTW_PHY_STATUS_SIZE)
        write8Mask state.Bus (REG_TRXFF_BNDY + 1u) 0x0Fuy 0x0Fuy

        // 6. Enable BB/RF power domain + crystal cap (rtw8822b_phy_set_param)
        write8Mask state.Bus REG_SYS_FUNC_EN (byte (BIT_FEN_BB_RSTB ||| BIT_FEN_BB_GLB_RST)) (byte (BIT_FEN_BB_RSTB ||| BIT_FEN_BB_GLB_RST))
        write8Mask state.Bus REG_RF_CTRL (BIT_RF_EN ||| BIT_RF_RSTB ||| BIT_RF_SDM_RSTB) (BIT_RF_EN ||| BIT_RF_RSTB ||| BIT_RF_SDM_RSTB)
        write32Mask state.Bus REG_WLRF1 BIT_WLRF1_BBRF_EN BIT_WLRF1_BBRF_EN
        let xtal = uint32 (state.CrystalCap &&& 0x3Fuy)
        write32Mask state.Bus REG_AFE_CTRL1 0x7E000000u (xtal <<< 25)
        write32Mask state.Bus REG_AFE_PLL_CTRL 0x0000007Eu (xtal <<< 1)
        Rtw88Ok ()

let setMacAddress (state: Rtw88State) (mac: byte[]) : Rtw88Result<unit> =
    if not (isValidMac mac) then Rtw88Err ErrInvalidMac
    else
        for i in 0 .. 5 do
            state.Bus.Write8 (REG_MACID + uint32 i) mac.[i]
            state.MacAddr.[i] <- mac.[i]
        state.HasMacAddr <- true
        Rtw88Ok ()

let setBssid (state: Rtw88State) (bssid: byte[]) : Rtw88Result<unit> =
    if bssid.Length <> 6 then Rtw88Err (ErrInvalidLength bssid.Length)
    else
        for i in 0 .. 5 do
            state.Bus.Write8 (REG_BSSID + uint32 i) bssid.[i]
            state.Bssid.[i] <- bssid.[i]
        Rtw88Ok ()

let setRxFilter (state: Rtw88State) (rcr: uint32) : unit =
    state.Rcr <- rcr
    state.Bus.Write32 REG_RCR rcr

let isValidChannel (ch: int) : bool =
    (ch >= 1 && ch <= 14)
    || (ch >= 36 && ch <= 64 && ch % 4 = 0)
    || (ch >= 100 && ch <= 144 && ch % 4 = 0)
    || (ch >= 149 && ch <= 165 && (ch - 149) % 4 = 0)

let is5GChannel (ch: int) : bool = ch > 14

/// Switches RTL8822BE MAC, BB/RFE, and RF paths A/B to the target 2.4/5 GHz channel
/// and bandwidth (BW_20M / BW_40M / BW_80M) with primary subchannel index.
let setChannel (state: Rtw88State) (channel: int) (bw: int) (primaryChIdx: int) : Rtw88Result<unit> =
    if not (isValidChannel channel) then Rtw88Err (ErrInvalidChannel channel)
    elif bw <> BW_20M && bw <> BW_40M && bw <> BW_80M then Rtw88Err (ErrInvalidChannel bw)
    else
        // 1. MAC channel & bandwidth (rtw_set_channel_mac)
        let txsc20 = primaryChIdx &&& 0x0F
        let txsc40 =
            if bw = BW_80M then
                if txsc20 = SC_20_UPPER || txsc20 = SC_20_UPPERST then SC_40_UPPER
                else SC_40_LOWER
            else 0
        state.Bus.Write8 REG_DATA_SC (byte (txsc20 ||| (txsc40 <<< 4)))
        let rfModBits =
            if bw = BW_80M then BIT_RFMOD_80M
            elif bw = BW_40M then BIT_RFMOD_40M
            else 0u
        write32Mask state.Bus REG_WMAC_TRXPTCL_CTL BIT_RFMOD_MASK rfModBits
        write32Mask state.Bus REG_AFE_CTRL1 BIT_MAC_CLK_SEL_MASK (MAC_CLK_HW_DEF_80M <<< BIT_SHIFT_MAC_CLK_SEL)
        state.Bus.Write8 REG_USTIME_TSF MAC_CLK_SPEED
        state.Bus.Write8 REG_USTIME_EDCA MAC_CLK_SPEED
        write8Mask state.Bus REG_CCK_CHECK BIT_CHECK_CCK_EN (if is5GChannel channel then BIT_CHECK_CCK_EN else 0uy)

        // 2. BB bandwidth & RFE band switch (rtw8822b_set_channel_bb / rfe)
        let bwCode =
            if bw = BW_80M then 2u
            elif bw = BW_40M then 1u
            else 0u
        write32Mask state.Bus REG_FPGA0_RFMOD 0x00000003u bwCode
        write32Mask state.Bus REG_BWINDICATION 0x00000003u bwCode
        let rfeSel0, rfeSel8 =
            if is5GChannel channel then 0x177517u, 0x00007500u
            else 0x705770u, 0x00005700u
        write32Mask state.Bus REG_RFESEL0_A 0x00FFFFFFu rfeSel0
        write32Mask state.Bus REG_RFESEL0_B 0x00FFFFFFu rfeSel0
        write32Mask state.Bus REG_RFESEL8_A 0x0000FF00u rfeSel8
        write32Mask state.Bus REG_RFESEL8_B 0x0000FF00u rfeSel8
        let trsw = if state.Is2T2R then 0xA501u else 0xA500u
        write32Mask state.Bus REG_TRSW_A 0x0000FFFFu trsw
        write32Mask state.Bus REG_TRSW_B 0x0000FFFFu trsw

        // 3. RF path A & B channel synth write (RF_CFGCH = 0x18 via LSSI/PI 0xC90/0xE90)
        // Format: [27:20] = RF reg addr (0x18), [19:0] = value (ch[7:0] | bw[11:10] | band[16])
        let rfBw =
            if bw = BW_80M then 1u
            elif bw = BW_40M then 2u
            else 3u
        let rfBand = if is5GChannel channel then 1u else 0u
        let rfVal = (uint32 channel &&& 0xFFu) ||| (rfBw <<< 10) ||| (rfBand <<< 16)
        let lssiCmd = (0x18u <<< 20) ||| (rfVal &&& 0xFFFFFu)
        state.Bus.Write32 REG_LSSI_WRITE_A lssiCmd
        if state.Is2T2R then
            state.Bus.Write32 REG_LSSI_WRITE_B lssiCmd

        state.CurrentChannel <- channel
        state.CurrentBw <- bw
        Rtw88Ok ()

// Hardware Security CAM (CCMP/AES-128 for WPA2)
let enableSecEngine (state: Rtw88State) (enable: bool) : unit =
    if enable then
        write32Mask state.Bus REG_CR (uint32 BIT_MAC_SEC_EN) (uint32 BIT_MAC_SEC_EN)
        let sec = BIT_SEC_TX_USE_DK ||| BIT_SEC_RX_USE_DK ||| BIT_SEC_TX_ENC_EN ||| BIT_SEC_RX_DEC_EN ||| BIT_SEC_TXBCUSEDK ||| BIT_SEC_RXBCUSEDK
        state.Bus.Write16 REG_SECCFG sec
    else
        state.Bus.Write16 REG_SECCFG 0us

let private writeCamWord (bus: Rtw88Bus) (entry: int) (wordIdx: int) (data: uint32) : Rtw88Result<unit> =
    let camAddr = uint32 ((entry <<< 3) ||| (wordIdx &&& 7))
    bus.Write32 REG_CAMWRITE data
    bus.Write32 REG_CAMCMD (BIT_CAM_POLLING ||| BIT_CAM_WRITE ||| camAddr)
    if pollReg32 bus REG_CAMCMD BIT_CAM_POLLING 0u POLL_LIMIT then Rtw88Ok ()
    else Rtw88Err ErrCamTimeout

let writeSecCamAesKey (state: Rtw88State) (camIdx: int) (keyIdx: int) (peerMac: byte[]) (key: byte[]) : Rtw88Result<unit> =
    if camIdx < 0 || camIdx >= 32 || peerMac.Length <> 6 || key.Length <> 16 then
        Rtw88Err (ErrInvalidLength key.Length)
    else
        let w0 =
            (uint32 keyIdx &&& 0x3u)
            ||| ((SEC_CAM_TYPE_AES &&& 0x7u) <<< 2)
            ||| (1u <<< 15) // VALID
            ||| (uint32 peerMac.[0] <<< 16)
            ||| (uint32 peerMac.[1] <<< 24)
        let w1 =
            uint32 peerMac.[2]
            ||| (uint32 peerMac.[3] <<< 8)
            ||| (uint32 peerMac.[4] <<< 16)
            ||| (uint32 peerMac.[5] <<< 24)
        let words = [| w0; w1; rdU32 key 0; rdU32 key 4; rdU32 key 8; rdU32 key 12 |]
        let mutable i = 0
        let mutable err = None
        while i < words.Length && err.IsNone do
            match writeCamWord state.Bus camIdx i words.[i] with
            | Rtw88Ok () -> i <- i + 1
            | Rtw88Err e -> err <- Some e
        match err with
        | Some e -> Rtw88Err e
        | None -> Rtw88Ok ()

let clearSecCamEntry (state: Rtw88State) (camIdx: int) : Rtw88Result<unit> =
    if camIdx < 0 || camIdx >= 32 then Rtw88Err (ErrInvalidLength camIdx)
    else writeCamWord state.Bus camIdx 0 0u

// ============================================================================
// H2C Command Mailbox (v14) & H2C Packet Queue
// ============================================================================

/// Sends an 8-byte H2C command via REG_HMEBOX0..3 / REG_HMEBOX0_EX..3_EX
/// after polling REG_HMETFR bit `box == 0` (matching Linux rtw_fw_send_h2c_command).
let sendH2cMailbox (state: Rtw88State) (msg: uint32) (msgExt: uint32) : Rtw88Result<int> =
    let box = state.H2cBoxNum &&& 3
    let boxBit = byte (1 <<< box)
    if not (pollReg8 state.Bus REG_HMETFR boxBit 0uy POLL_LIMIT) then
        Rtw88Err (ErrH2cTimeout box)
    else
        let boxReg, boxExReg =
            match box with
            | 0 -> REG_HMEBOX0, REG_HMEBOX0_EX
            | 1 -> REG_HMEBOX1, REG_HMEBOX1_EX
            | 2 -> REG_HMEBOX2, REG_HMEBOX2_EX
            | _ -> REG_HMEBOX3, REG_HMEBOX3_EX
        state.Bus.Write32 boxExReg msgExt
        state.Bus.Write32 boxReg msg
        state.H2cBoxNum <- (box + 1) &&& 3
        Rtw88Ok box

let sendMediaStatusRpt (state: Rtw88State) (connected: bool) (macId: byte) : Rtw88Result<int> =
    let w0 =
        uint32 H2C_CMD_MEDIA_STATUS
        ||| (if connected then 1u <<< 8 else 0u)
        ||| (uint32 macId <<< 16)
    sendH2cMailbox state w0 0u

let sendPowerMode (state: Rtw88State) (lpsEnable: bool) : Rtw88Result<int> =
    let mode = if lpsEnable then 1u else 0u
    let pwrState = if lpsEnable then 0u else 4u // 4 = RF ON active
    let w0 = uint32 H2C_CMD_SET_PWR_MODE ||| (mode <<< 8)
    let w1 = pwrState <<< 8
    sendH2cMailbox state w0 w1

let sendScanNotify (state: Rtw88State) (start: bool) : Rtw88Result<int> =
    let w0 = uint32 H2C_CMD_SCAN ||| (if start then 1u <<< 8 else 0u)
    sendH2cMailbox state w0 0u

/// Reads firmware hardware feature report from REG_C2HEVT (written after fw boot).
let readHwFeatureReport (bus: Rtw88Bus) : byte[] option =
    if bus.Read8 REG_C2HEVT <> C2H_HW_FEATURE_REPORT then None
    else
        let out = Array.zeroCreate<byte> 10
        for i in 0 .. 9 do
            out.[i] <- bus.Read8 (REG_C2HEVT + 2u + uint32 i)
        bus.Write8 REG_C2HEVT 0uy
        Some out

// ============================================================================
// Interrupt control (HIMR0/1/3, HISR0/1/3 W1C)
// ============================================================================

let enableInterrupts (state: Rtw88State) (imr0: uint32) (imr1: uint32) (imr3: uint32) : unit =
    state.Bus.Write32 REG_HIMR0 imr0
    state.Bus.Write32 REG_HIMR1 imr1
    state.Bus.Write32 REG_HIMR3 imr3

let disableInterrupts (state: Rtw88State) : unit =
    state.Bus.Write32 REG_HIMR0 0u
    state.Bus.Write32 REG_HIMR1 0u
    state.Bus.Write32 REG_HIMR3 0u

let readAndClearInterrupts (state: Rtw88State) : struct (uint32 * uint32 * uint32) =
    let s0 = state.Bus.Read32 REG_HISR0
    let s1 = state.Bus.Read32 REG_HISR1
    let s3 = state.Bus.Read32 REG_HISR3
    if s0 <> 0u then state.Bus.Write32 REG_HISR0 s0
    if s1 <> 0u then state.Bus.Write32 REG_HISR1 s1
    if s3 <> 0u then state.Bus.Write32 REG_HISR3 s3
    struct (s0, s1, s3)

// ============================================================================
// TX / RX DMA hot path (ZERO heap allocations)
// ============================================================================

let private availDesc (wp: int) (rp: int) (len: int) : int =
    if rp > wp then rp - wp - 1
    else len - wp + rp - 1

/// Zero-allocation TX submission onto any RTL8822BE PCIe TX ring (BE/BK/VI/VO/MGMT/HI0/H2C).
let submitTxPacket
    (state: Rtw88State)
    (queue: int)
    (qsel: uint32)
    (macId: uint32)
    (isBmc: bool)
    (useRate: bool)
    (dataRate: uint32)
    (secType: uint32)
    (hwSeq: bool)
    (frame: byte[])
    (offset: int)
    (len: int) : Rtw88Result<int> =
    if queue < 0 || queue >= TXQ_COUNT || queue = TXQ_BCN then
        Rtw88Err (ErrRingNotInit queue)
    else
        let ring = state.TxRings.[queue]
        if not ring.Initialized then Rtw88Err (ErrRingNotInit queue)
        elif len <= 0 || offset < 0 || offset + len > frame.Length || len + RTW_TX_DESC_SIZE > ring.SlotSize then
            Rtw88Err (ErrInvalidLength len)
        else
            let _, _, idxReg = txQueueRegs queue
            // Refresh RP from hardware if ring looks full
            if availDesc ring.Wp ring.Rp ring.Len = 0 then
                let hwRp = int (state.Bus.Read16 (idxReg + 2u) &&& uint16 TRX_BD_IDX_MASK)
                if hwRp < ring.Len then ring.Rp <- hwRp
            if availDesc ring.Wp ring.Rp ring.Len = 0 then
                Rtw88Err (ErrRingFull queue)
            else
                let slot = ring.Wp
                let slotBase = ring.BufBase + uint64 (slot * ring.SlotSize)
                fillTxDescInto state.TxDescScratch len qsel macId isBmc useRate dataRate secType hwSeq
                let totalLen = RTW_TX_DESC_SIZE + len
                let psbLen = uint16 ((totalLen - 1) / 128 + 1)
                wrU16 state.TxBdScratch 0 (uint16 RTW_TX_DESC_SIZE)
                wrU16 state.TxBdScratch 2 psbLen
                wrU32 state.TxBdScratch 4 (uint32 slotBase)
                wrU16 state.TxBdScratch 8 (uint16 len)
                wrU16 state.TxBdScratch 10 0us
                wrU32 state.TxBdScratch 12 (uint32 (slotBase + uint64 RTW_TX_DESC_SIZE))
                let ok =
                    state.Dma.WriteMem slotBase state.TxDescScratch 0 RTW_TX_DESC_SIZE
                    && state.Dma.WriteMem (slotBase + uint64 RTW_TX_DESC_SIZE) frame offset len
                    && state.Dma.WriteMem (ring.DescBase + uint64 (slot * RTW_TX_BD_SIZE)) state.TxBdScratch 0 RTW_TX_BD_SIZE
                if not ok then Rtw88Err ErrDmaFailed
                else
                    state.Dma.Wmb ()
                    let nextWp = (slot + 1) % ring.Len
                    ring.Wp <- nextWp
                    state.Bus.Write16 idxReg (uint16 (nextWp &&& int TRX_BD_IDX_MASK))
                    state.TxSubmitted <- state.TxSubmitted + 1
                    Rtw88Ok slot

/// Convenience helper: sends a 32-byte H2C packet over the H2CQ TX ring.
let sendH2cPacket (state: Rtw88State) (subId: byte) (totalLen: int) (w2: uint32) (w3: uint32) : Rtw88Result<int> =
    zeroBytes state.H2cPktScratch 0 RTW_H2C_PKT_SIZE
    let w0 =
        (uint32 H2C_PKT_CATEGORY &&& 0x7Fu)
        ||| (uint32 H2C_PKT_CMD_ID <<< 8)
        ||| (uint32 subId <<< 16)
    let w1 = (uint32 totalLen &&& 0xFFFFu) ||| (uint32 state.H2cSeq <<< 16)
    wrU32 state.H2cPktScratch 0 w0
    wrU32 state.H2cPktScratch 4 w1
    wrU32 state.H2cPktScratch 8 w2
    wrU32 state.H2cPktScratch 12 w3
    state.H2cSeq <- state.H2cSeq + 1us
    submitTxPacket state TXQ_H2C QSEL_H2C 0u false false 0u 0u false state.H2cPktScratch 0 RTW_H2C_PKT_SIZE

/// Reaps completed TX descriptors on a TX queue (zero allocation).
let reapTxCompletions (state: Rtw88State) (queue: int) : Rtw88Result<int> =
    if queue < 0 || queue >= TXQ_COUNT || queue = TXQ_BCN then
        Rtw88Err (ErrRingNotInit queue)
    else
        let ring = state.TxRings.[queue]
        if not ring.Initialized then Rtw88Err (ErrRingNotInit queue)
        else
            let _, _, idxReg = txQueueRegs queue
            let raw = state.Bus.Read32 idxReg
            if raw = 0xFFFFFFFFu then Rtw88Err ErrDmaFailed
            else
                let hwRp = int ((raw >>> 16) &&& TRX_BD_IDX_MASK)
                if hwRp >= ring.Len then Rtw88Err ErrDmaFailed
                else
                    state.Dma.Rmb ()
                    let count =
                        if hwRp >= ring.Rp then hwRp - ring.Rp
                        else ring.Len - ring.Rp + hwRp
                    ring.Rp <- hwRp
                    state.TxCompleted <- state.TxCompleted + count
                    Rtw88Ok count

/// Parses a 24-byte RTL8822B RX descriptor (rx.h) and optional PHY status page.
let parseRxDesc (desc: byte[]) (phyStat: byte[] option) : Rtw88RxMeta =
    let w0 = rdU32 desc 0
    let w2 = rdU32 desc 8
    let w3 = rdU32 desc 12
    let w4 = rdU32 desc 16
    let w5 = rdU32 desc 20
    let pktLen = int (w0 &&& 0x3FFFu)
    let crcErr = (w0 &&& (1u <<< 14)) <> 0u
    let icvErr = (w0 &&& (1u <<< 15)) <> 0u
    let drvInfoLen = int ((w0 >>> 16) &&& 0xFu) * 8
    let shiftBytes = int ((w0 >>> 24) &&& 0x3u)
    let isC2h = (w2 &&& (1u <<< 28)) <> 0u
    let rxRate = int (w3 &&& 0x7Fu)
    let bw = int ((w4 >>> 4) &&& 0x3u)
    let rssiDbm =
        match phyStat with
        | Some ps when ps.Length >= 4 ->
            let pwdb = int ps.[1]
            let dbm = (pwdb / 2) - 110
            if dbm < -100 then -100 elif dbm > -10 then -10 else dbm
        | _ -> -50
    {
        PayloadLen = pktLen
        DrvInfoLen = drvInfoLen
        ShiftBytes = shiftBytes
        IsC2h = isC2h
        CrcErr = crcErr
        IcvErr = icvErr
        RxRate = rxRate
        Bw = bw
        RssiDbm = rssiDbm
        TsfLow = w5
    }

/// Zero-allocation RX reap: copies payload into caller's `dst` buffer and recycles the RX BD.
/// Returns `Rtw88Ok None` when no packet is pending, or `Rtw88Ok (Some meta)` on delivery.
let reapRxFrameInto (state: Rtw88State) (dst: byte[]) (dstOff: int) : Rtw88Result<Rtw88RxMeta option> =
    let ring = state.RxRing
    if not ring.Initialized then Rtw88Err (ErrRingNotInit 0)
    else
        let raw = state.Bus.Read32 RTK_PCI_RXBD_IDX_MPDUQ
        if raw = 0xFFFFFFFFu then Rtw88Err ErrDmaFailed
        else
            let hwWp = int ((raw >>> 16) &&& TRX_BD_IDX_MASK)
            if hwWp >= ring.Len then Rtw88Err ErrDmaFailed
            elif ring.Rp = hwWp then Rtw88Ok None
            else
                state.Dma.Rmb ()
                let curRp = ring.Rp
                let bdOff = ring.DescBase + uint64 (curRp * RTW_RX_BD_SIZE)
                let slotBase = ring.BufBase + uint64 (curRp * ring.SlotSize)
                let recycle () =
                    wrU16 state.RxBdScratch 0 (uint16 ring.SlotSize)
                    wrU16 state.RxBdScratch 2 0us
                    wrU32 state.RxBdScratch 4 (uint32 slotBase)
                    let ok = state.Dma.WriteMem bdOff state.RxBdScratch 0 RTW_RX_BD_SIZE
                    if ok then
                        state.Dma.Wmb ()
                        let nextRp = (curRp + 1) % ring.Len
                        ring.Rp <- nextRp
                        ring.Wp <- hwWp
                        state.Bus.Write16 RTK_PCI_RXBD_IDX_MPDUQ (uint16 (nextRp &&& int TRX_BD_IDX_MASK))
                    ok
                if not (state.Dma.ReadMem bdOff state.RxBdScratch 0 RTW_RX_BD_SIZE) then
                    Rtw88Err ErrDmaFailed
                else
                    // Advance RX tag counter (total_pkt_size holds hw rx_tag when BIT_RX_TAG_EN is set)
                    state.RxTag <- (state.RxTag + 1) % RX_TAG_MAX
                    if not (state.Dma.ReadMem slotBase state.RxDescScratch 0 RTW_RX_DESC_SIZE) then
                        Rtw88Err ErrDmaFailed
                    else
                        let w0 = rdU32 state.RxDescScratch 0
                        let hasPhyst = (w0 &&& (1u <<< 26)) <> 0u
                        let drvInfoLen = int ((w0 >>> 16) &&& 0xFu) * 8
                        let phyOpt =
                            if hasPhyst && drvInfoLen >= 4 && RTW_RX_DESC_SIZE + 4 <= ring.SlotSize then
                                let toRead = if drvInfoLen > 32 then 32 else drvInfoLen
                                if state.Dma.ReadMem (slotBase + uint64 RTW_RX_DESC_SIZE) state.RxPhyScratch 0 toRead then
                                    Some state.RxPhyScratch
                                else None
                            else None
                        let meta = parseRxDesc state.RxDescScratch phyOpt
                        let pktOffset = RTW_RX_DESC_SIZE + meta.DrvInfoLen + meta.ShiftBytes
                        let invalid =
                            meta.PayloadLen <= 0
                            || pktOffset + meta.PayloadLen > ring.SlotSize
                            || dstOff < 0
                            || dstOff + meta.PayloadLen > dst.Length
                        if invalid then
                            state.RxErrors <- state.RxErrors + 1
                            recycle () |> ignore
                            Rtw88Err ErrBadRxDesc
                        else
                            let ok = state.Dma.ReadMem (slotBase + uint64 pktOffset) dst dstOff meta.PayloadLen
                            if not ok then Rtw88Err ErrDmaFailed
                            elif not (recycle ()) then Rtw88Err ErrDmaFailed
                            else
                                if meta.IsC2h then state.C2hReceived <- state.C2hReceived + 1
                                else state.RxReceived <- state.RxReceived + 1
                                Rtw88Ok (Some meta)

/// Convenience allocating wrapper for test/management paths.
let reapRxFrame (state: Rtw88State) : Rtw88Result<(Rtw88RxMeta * byte[]) option> =
    if not state.RxRing.Initialized then Rtw88Err (ErrRingNotInit 0)
    else
        let tmp = Array.zeroCreate<byte> state.RxRing.SlotSize
        match reapRxFrameInto state tmp 0 with
        | Rtw88Err e -> Rtw88Err e
        | Rtw88Ok None -> Rtw88Ok None
        | Rtw88Ok (Some meta) ->
            let out = Array.zeroCreate<byte> meta.PayloadLen
            for i in 0 .. meta.PayloadLen - 1 do
                out.[i] <- tmp.[i]
            Rtw88Ok (Some (meta, out))

// ============================================================================
// C2H event & IEEE 802.11 frame parsing helpers
// ============================================================================

let parseC2hEvent (buf: byte[]) (len: int) : Rtw88C2hEvent option =
    if len < 2 || len > buf.Length then None
    else
        let payLen = len - 2
        let pay = Array.zeroCreate<byte> payLen
        for i in 0 .. payLen - 1 do
            pay.[i] <- buf.[2 + i]
        Some { Id = buf.[0]; Seq = buf.[1]; Payload = pay }

let isDataFrame (frame: byte[]) (len: int) : bool =
    len >= 24 && len <= frame.Length && (rdU16 frame 0 &&& FC_TYPE_MASK) = FC_TYPE_DATA

let isMgmtFrame (frame: byte[]) (len: int) : bool =
    len >= 24 && len <= frame.Length && (rdU16 frame 0 &&& FC_TYPE_MASK) = FC_TYPE_MGMT

let tryParseBeacon (frame: byte[]) (len: int) : Rtw88BeaconInfo option =
    if len < 36 || len > frame.Length then None
    else
        let fc = rdU16 frame 0
        let isMgmt = (fc &&& FC_TYPE_MASK) = FC_TYPE_MGMT
        let sub = fc &&& FC_SUBTYPE_MASK
        if not isMgmt || (sub <> FC_SUBTYPE_BEACON && sub <> FC_SUBTYPE_PROBE_RESP) then None
        else
            let bssid = Array.zeroCreate<byte> 6
            for i in 0 .. 5 do bssid.[i] <- frame.[16 + i]
            let bi = rdU16 frame 32
            let cap = rdU16 frame 34
            let mutable off = 36
            let mutable ssid = Array.zeroCreate<byte> 0
            let mutable ch = 0
            let mutable ok = true
            while ok && off + 2 <= len do
                let tag = frame.[off]
                let ieLen = int frame.[off + 1]
                if off + 2 + ieLen > len then ok <- false
                else
                    if tag = IE_SSID then
                        let s = Array.zeroCreate<byte> ieLen
                        for i in 0 .. ieLen - 1 do s.[i] <- frame.[off + 2 + i]
                        ssid <- s
                    elif tag = IE_DS_PARAMS && ieLen = 1 then
                        ch <- int frame.[off + 2]
                    off <- off + 2 + ieLen
            if not ok then None
            else Some { Bssid = bssid; Ssid = ssid; Channel = ch; BeaconInterval = bi; CapInfo = cap }
