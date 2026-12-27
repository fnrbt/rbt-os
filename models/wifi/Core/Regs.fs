/// AX211 (SO MAC + GF CRF) register map as iwlwifi uses it
/// (iwl-csr.h, iwl-prph.h, iwl-fh.h, pcie/iwl-context-info-v2.h).
namespace FakeWifi

module Csr =
    let HW_IF_CONFIG = 0x000
    let INT_COALESCING = 0x004
    let INT = 0x008
    let INT_MASK = 0x00c
    let FH_INT_STATUS = 0x010
    let GPIO_IN = 0x018
    let RESET = 0x020
    let GP_CNTRL = 0x024
    let HW_REV = 0x028
    let FUNC_SCRATCH = 0x02c
    let EEPROM_GP = 0x030
    let OTP_GP = 0x034
    let GIO = 0x03c
    let GP_UCODE = 0x048
    let GP_DRIVER = 0x050
    let UCODE_DRV_GP1 = 0x054
    let UCODE_DRV_GP1_SET = 0x058
    let UCODE_DRV_GP1_CLR = 0x05c
    let UCODE_DRV_GP2 = 0x060
    let MBOX_SET = 0x088
    let LED = 0x094
    let HW_RF_ID = 0x09c
    let DRAM_INT_TBL = 0x0a0
    let MAC_SHADOW_REG_CTRL = 0x0a8
    let MAC_SHADOW_REG_CTL2 = 0x0ac
    let LTR_LONG_VAL_AD = 0x0d4
    let LTR_LAST_MSG = 0x0dc
    let GIO_CHICKEN = 0x100
    let IPC_STATE = 0x110
    let IPC_SLEEP_CONTROL = 0x114
    let CTXT_INFO_BOOT_CTRL = 0x000   // shares offset 0 with HW_IF_CONFIG
    let CTXT_INFO_ADDR = 0x118
    let IML_DATA_ADDR = 0x120
    let IML_SIZE_ADDR = 0x128
    let IML_RESP_ADDR = 0x12c
    let DOORBELL_VECTOR = 0x130
    let HOST_CHICKEN = 0x204
    let MONITOR_STATUS = 0x228
    let HW_REV_WA = 0x22c
    let DBG_HPET_MEM = 0x240
    let DBG_LINK_PWR_MGMT = 0x250
    let MAC_ADDR0_OTP = 0x380
    let MAC_ADDR1_OTP = 0x384
    let MAC_ADDR0_STRAP = 0x388
    let MAC_ADDR1_STRAP = 0x38c
    // HBUS
    let HBUS_TARG_MEM_RADDR = 0x40c
    let HBUS_TARG_MEM_WADDR = 0x410
    let HBUS_TARG_MEM_WDAT = 0x418
    let HBUS_TARG_MEM_RDAT = 0x41c
    let HBUS_TARG_MBX_C = 0x430
    let HBUS_TARG_PRPH_WADDR = 0x444
    let HBUS_TARG_PRPH_RADDR = 0x448
    let HBUS_TARG_PRPH_WDAT = 0x44c
    let HBUS_TARG_PRPH_RDAT = 0x450
    let HBUS_TARG_TEST = 0x45c
    let HBUS_TARG_WRPTR = 0x460
    // RX free-ring write index triggers (one per queue)
    let RFH_Q0_FRBDCB_WIDX_TRG = 0x1C80
    // MSI-X
    let MSIX_FH_INT_CAUSES_AD = 0x2800
    let MSIX_FH_INT_MASK_AD = 0x2804
    let MSIX_HW_INT_CAUSES_AD = 0x2808
    let MSIX_HW_INT_MASK_AD = 0x280c
    let MSIX_AUTOMASK_ST_AD = 0x2810
    let MSIX_RX_IVAR_AD = 0x2880
    let MSIX_IVAR_AD = 0x2890

    // HW_IF_CONFIG bits
    let IFC_HAP_WAKE = 0x00080000u
    let IFC_PCI_OWN_SET = 0x00400000u
    let IFC_WAKE_ME = 0x08000000u
    let BOOT_ENA = 0x2u                       // CSR_AUTO_FUNC_BOOT_ENA (bit 1)
    // RESET
    let RST_FORCE_NMI = 0x2u
    let RST_SW_RESET = 0x80u
    let RST_MASTER_DISABLED = 0x100u
    let RST_STOP_MASTER = 0x200u
    // GP_CNTRL
    let GP_MAC_CLOCK_READY = 0x1u
    let GP_INIT_DONE = 0x4u
    let GP_MAC_ACCESS_REQ = 0x8u
    let GP_GOING_TO_SLEEP = 0x10u
    let GP_XTAL_ON = 0x400u
    let GP_RFKILL_WAKE_L1A_EN = 0x04000000u
    let GP_HW_RF_KILL_SW = 0x08000000u
    // CSR_INT bits (MSI/INTx mode)
    let INT_FH_RX = 1u <<< 31
    let INT_HW_ERR = 1u <<< 29
    let INT_FH_TX = 1u <<< 27
    let INT_SW_ERR = 1u <<< 25
    let INT_RF_KILL = 1u <<< 7
    let INT_CT_KILL = 1u <<< 6
    let INT_SW_RX = 1u <<< 3
    let INT_RESET_DONE = 1u <<< 2
    let INT_WAKEUP = 1u <<< 1
    let INT_ALIVE = 1u
    // MSI-X HW causes
    let HW_ALIVE = 1u
    let HW_IML = 2u
    let HW_WAKEUP = 2u
    let HW_RESET_DONE = 4u
    let HW_CT_KILL = 1u <<< 6
    let HW_RF_KILL = 1u <<< 7
    let HW_SW_ERR = 1u <<< 25
    let HW_HW_ERR = 1u <<< 29
    // MSI-X FH causes
    let FH_D2S_CH0 = 1u <<< 16
    let FH_ERR = 1u <<< 21

module Prph =
    /// iwl_trans_pcie_prph_msk for AX210+
    let MASK = 0x00FFFFFF
    let SCD_EN_CTRL = 0x2e54
    let UMAC = 0x300000
    let WFPM_CTRL_REG = 0xA03030 + UMAC
    let WFPM_OTP_CFG1_ADDR = 0xA03098 + UMAC
    let WFPM_GP2 = 0xA030B4 + UMAC
    let WFPM_ARC1_PD_NOTIFICATION = 0xA03044 + UMAC
    let WFPM_LMAC2_PD_NOTIFICATION = 0xA033CC + UMAC
    let SB_MODIFY_CFG_FLAG = 0xA03088 + UMAC
    let UMAG_SB_CPU_1_STATUS = 0xA038C0 + UMAC
    let UMAG_SB_CPU_2_STATUS = 0xA038C4 + UMAC
    let UREG_CHICK = 0xA05C00 + UMAC
    let UREG_DOORBELL_TO_ISR6 = 0xA05C04 + UMAC
    let UREG_CPU_INIT_RUN = 0xA05C44 + UMAC
    let RFH_RXF_DMA_CFG_AX210 = 0xA07880 + UMAC
    let RFH_GEN_STATUS_AX210 = 0xA07824 + UMAC
    let CNVI_AUX_MISC_CHIP = 0xA200B0
    let CNVR_AUX_MISC_CHIP = 0xA2B800
    let SD_REG_VER_GEN2 = 0xA2B800
    let CNVI_SCU_SEQ_DATA_DW9 = 0xA27488
    let CNVI_MBOX_C = 0xA3400C
    let DOORBELL_PNVM = 1u <<< 20
    let DOORBELL_RESET_HANDSHAKE = 3u
    let DOORBELL_SUSPEND = 1u <<< 18
    let DOORBELL_RESUME = 1u <<< 19
