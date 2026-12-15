/// RegsCheck: verifies that the [<Bits>] struct layouts in intel_regs.fs, as
/// packed by fsc's algorithm (RegLayout), land every field on the bit range
/// the Linux i915 headers define, and that offset helpers match Linux.
module Program

open System
open RegLayout

let mutable failures = 0
let mutable checks = 0

let fail fmt = Printf.kprintf (fun s -> failures <- failures + 1; eprintfn "FAIL: %s" s) fmt

/// Expected field position: type, field, msb, lsb, Linux name.
let bitf (t: Type) (name: string) (msb: int) (lsb: int) (linux: string) =
    checks <- checks + 1
    match layoutOf t |> List.tryFind (fun f -> f.Name = name) with
    | None -> fail "%s.%s missing (%s)" t.Name name linux
    | Some f ->
        if f.Lsb <> lsb || f.Msb <> msb then
            fail "%s.%s is [%d:%d], Linux %s is [%d:%d]" t.Name name f.Msb f.Lsb linux msb lsb

let reg (name: string) (actual: int) (expected: int) =
    checks <- checks + 1
    if actual <> expected then fail "%s = 0x%X, expected 0x%X" name actual expected

let expectedBits () =
    // GGC (pci_config.h BDW_GMCH_*, i915_reg.h GMS_MASK/GGMS_MASK)
    bitf typeof<Ggc> "ggms" 7 6 "GGMS_MASK"
    bitf typeof<Ggc> "gms" 15 8 "GMS_MASK"
    // DSMBASE
    bitf typeof<DsmBase> "baseLo" 31 20 "GEN11_BDSM_MASK (low)"
    bitf typeof<DsmBase> "baseHi" 63 32 "GEN11_BDSM_MASK (high)"
    // GGTT PTE (gt/intel_gtt.h)
    bitf typeof<GgttPte> "present" 0 0 "GEN8_PAGE_PRESENT"
    bitf typeof<GgttPte> "lm" 1 1 "GEN12_GGTT_PTE_LM"
    bitf typeof<GgttPte> "addrLo" 31 12 "GEN12_GGTT_PTE_ADDR_MASK"
    bitf typeof<GgttPte> "addrHi" 45 32 "GEN12_GGTT_PTE_ADDR_MASK"
    bitf typeof<GgttPte> "pat" 53 52 "MTL_GGTT_PTE_PAT_MASK"
    // Forcewake
    bitf typeof<ForcewakeAck> "kernel" 0 0 "FORCEWAKE_KERNEL"
    bitf typeof<ForcewakeAck> "user" 1 1 "FORCEWAKE_USER"
    bitf typeof<ForcewakeAck> "kernelFallback" 15 15 "FORCEWAKE_KERNEL_FALLBACK"
    bitf typeof<MaskedReg> "value" 15 0 "_MASKED_BIT value"
    bitf typeof<MaskedReg> "mask" 31 16 "_MASKED_BIT mask"
    bitf typeof<RingResetCtl> "requestReset" 0 0 "RESET_CTL_REQUEST_RESET"
    bitf typeof<RingResetCtl> "readyToReset" 1 1 "RESET_CTL_READY_TO_RESET"
    bitf typeof<RingResetCtl> "catError" 2 2 "RESET_CTL_CAT_ERROR"
    // SKL_FUSE_STATUS
    bitf typeof<FuseStatus> "downloadDone" 31 31 "SKL_FUSE_DOWNLOAD_STATUS"
    bitf typeof<FuseStatus> "pg0Dist" 27 27 "SKL_FUSE_PG_DIST_STATUS(0)"
    bitf typeof<FuseStatus> "pg1Dist" 26 26 "SKL_FUSE_PG_DIST_STATUS(1)"
    bitf typeof<FuseStatus> "pg5Dist" 22 22 "SKL_FUSE_PG_DIST_STATUS(5)"
    // PCODE mailbox
    bitf typeof<PcodeMailbox> "ready" 31 31 "GEN6_PCODE_READY"
    bitf typeof<PcodeMailbox> "param2" 23 16 "GEN6_PCODE_MB_PARAM2"
    bitf typeof<PcodeMailbox> "param1" 15 8 "GEN6_PCODE_MB_PARAM1"
    bitf typeof<PcodeMailbox> "command" 7 0 "GEN6_PCODE_MB_COMMAND"
    // GEN11_GFX_MSTR_IRQ
    bitf typeof<GfxMstrIrq> "master" 31 31 "GEN11_MASTER_IRQ"
    bitf typeof<GfxMstrIrq> "pcu" 30 30 "GEN11_PCU_IRQ"
    bitf typeof<GfxMstrIrq> "guMisc" 29 29 "GEN11_GU_MISC_IRQ"
    bitf typeof<GfxMstrIrq> "display" 16 16 "GEN11_DISPLAY_IRQ"
    bitf typeof<GfxMstrIrq> "gtDw1" 1 1 "GEN11_GT_DW1_IRQ"
    bitf typeof<GfxMstrIrq> "gtDw0" 0 0 "GEN11_GT_DW0_IRQ"
    // GEN11_DISPLAY_INT_CTL
    bitf typeof<DisplayIntCtl> "enable" 31 31 "GEN11_DISPLAY_IRQ_ENABLE"
    bitf typeof<DisplayIntCtl> "audioCodec" 24 24 "GEN11_AUDIO_CODEC_IRQ"
    bitf typeof<DisplayIntCtl> "dePch" 23 23 "GEN11_DE_PCH_IRQ"
    bitf typeof<DisplayIntCtl> "deMisc" 22 22 "GEN11_DE_MISC_IRQ"
    bitf typeof<DisplayIntCtl> "deHpd" 21 21 "GEN11_DE_HPD_IRQ"
    bitf typeof<DisplayIntCtl> "dePort" 20 20 "GEN11_DE_PORT_IRQ"
    bitf typeof<DisplayIntCtl> "dePipeA" 16 16 "GEN11_DE_PIPE_A"
    bitf typeof<DisplayIntCtl> "dePipeC" 18 18 "GEN11_DE_PIPE_C"
    bitf typeof<DisplayIntCtl> "dePipeD" 19 19 "GEN8_DE_PIPE_IRQ(PIPE_D)"
    // GEN8_MASTER_IRQ (Gen9)
    bitf typeof<Gen8MasterIrq> "masterControl" 31 31 "GEN8_MASTER_IRQ_CONTROL"
    bitf typeof<Gen8MasterIrq> "pcu" 30 30 "GEN8_PCU_IRQ"
    bitf typeof<Gen8MasterIrq> "dePch" 23 23 "GEN8_DE_PCH_IRQ"
    bitf typeof<Gen8MasterIrq> "deMisc" 22 22 "GEN8_DE_MISC_IRQ"
    bitf typeof<Gen8MasterIrq> "dePort" 20 20 "GEN8_DE_PORT_IRQ"
    bitf typeof<Gen8MasterIrq> "dePipeA" 16 16 "GEN8_DE_PIPE_A_IRQ"
    bitf typeof<Gen8MasterIrq> "dePipeC" 18 18 "GEN8_DE_PIPE_C_IRQ"
    bitf typeof<Gen8MasterIrq> "gtVecs" 6 6 "GEN8_GT_VECS_IRQ"
    bitf typeof<Gen8MasterIrq> "gtRcs" 0 0 "GEN8_GT_RCS_IRQ"
    // GEN8_DE_PIPE_* bits
    let dp = typeof<DePipeIrq>
    bitf dp "vblank" 0 0 "GEN8_PIPE_VBLANK"
    bitf dp "vsync" 1 1 "GEN8_PIPE_VSYNC"
    bitf dp "scanLineEvent" 2 2 "GEN8_PIPE_SCAN_LINE_EVENT"
    bitf dp "plane1FlipDone" 3 3 "GEN9_PIPE_PLANE1_FLIP_DONE"
    bitf dp "plane2FlipDone" 4 4 "GEN9_PIPE_PLANE2_FLIP_DONE"
    bitf dp "plane4FlipDone" 6 6 "GEN9_PIPE_PLANE4_FLIP_DONE"
    bitf dp "plane1Fault" 7 7 "GEN9_PIPE_PLANE1_FAULT"
    bitf dp "plane4Fault" 10 10 "GEN9_PIPE_PLANE4_FAULT"
    bitf dp "cursorFault" 11 11 "GEN9_PIPE_CURSOR_FAULT"
    bitf dp "dsb0" 13 13 "GEN12_DSB_0_INT"
    bitf dp "dsb2" 15 15 "GEN12_DSB_2_INT"
    bitf dp "plane5FlipDone" 16 16 "GEN11_PIPE_PLANE5_FLIP_DONE"
    bitf dp "plane7FlipDone" 18 18 "GEN11_PIPE_PLANE7_FLIP_DONE"
    bitf dp "vblankUnmod" 19 19 "GEN12_PIPE_VBLANK_UNMOD"
    bitf dp "plane5Fault" 20 20 "GEN11_PIPE_PLANE5_FAULT"
    bitf dp "plane7Fault" 22 22 "GEN11_PIPE_PLANE7_FAULT"
    bitf dp "pipedmcFlipqDone" 24 24 "GEN12_PIPEDMC_FLIPQ_DONE"
    bitf dp "pipedmcFault" 25 25 "GEN12_PIPEDMC_FAULT"
    bitf dp "pipedmcInterrupt" 26 26 "GEN12_PIPEDMC_INTERRUPT"
    bitf dp "cdclkCrcDone" 28 28 "GEN8_PIPE_CDCLK_CRC_DONE"
    bitf dp "cdclkCrcError" 29 29 "GEN8_PIPE_CDCLK_CRC_ERROR"
    bitf dp "fifoUnderrun" 31 31 "GEN8_PIPE_FIFO_UNDERRUN"
    // PLANE_CTL (skl_universal_plane_regs.h)
    let pc = typeof<PlaneCtl>
    bitf pc "enable" 31 31 "PLANE_CTL_ENABLE"
    bitf pc "arbSlots" 30 28 "PLANE_CTL_ARB_SLOTS_MASK"
    bitf pc "format" 27 24 "PLANE_CTL_FORMAT_MASK_SKL"
    bitf pc "formatLsb" 23 23 "PLANE_CTL_FORMAT_MASK_ICL low bit"
    bitf pc "keyEnable" 22 21 "PLANE_CTL_KEY_ENABLE_MASK"
    bitf pc "orderRgbx" 20 20 "PLANE_CTL_ORDER_RGBX"
    bitf pc "yuv420YPlane" 19 19 "PLANE_CTL_YUV420_Y_PLANE"
    bitf pc "yuvCscBt709" 18 18 "PLANE_CTL_YUV_TO_RGB_CSC_FORMAT_BT709"
    bitf pc "yuv422Order" 17 16 "PLANE_CTL_YUV422_ORDER_MASK"
    bitf pc "renderDecomp" 15 15 "PLANE_CTL_RENDER_DECOMPRESSION_ENABLE"
    bitf pc "trickleFeedDisable" 14 14 "PLANE_CTL_TRICKLE_FEED_DISABLE"
    bitf pc "clearColorDisable" 13 13 "PLANE_CTL_CLEAR_COLOR_DISABLE"
    bitf pc "tiled" 12 10 "PLANE_CTL_TILED_MASK"
    bitf pc "asyncFlip" 9 9 "PLANE_CTL_ASYNC_FLIP"
    bitf pc "flipHorizontal" 8 8 "PLANE_CTL_FLIP_HORIZONTAL"
    bitf pc "mediaDecomp" 4 4 "PLANE_CTL_MEDIA_DECOMPRESSION_ENABLE"
    bitf pc "rotate" 1 0 "PLANE_CTL_ROTATE_MASK"
    bitf typeof<PlaneStride> "stride" 11 0 "PLANE_STRIDE__MASK"
    bitf typeof<PlaneXY> "x" 15 0 "PLANE_POS_X_MASK / PLANE_OFFSET_X_MASK"
    bitf typeof<PlaneXY> "y" 31 16 "PLANE_POS_Y_MASK / PLANE_OFFSET_Y_MASK"
    bitf typeof<PlaneSize> "widthM1" 15 0 "PLANE_WIDTH_MASK"
    bitf typeof<PlaneSize> "heightM1" 31 16 "PLANE_HEIGHT_MASK"
    bitf typeof<PlaneSurf> "addr4k" 31 12 "PLANE_SURF_ADDR_MASK"
    bitf typeof<PlaneSurf> "decrypt" 2 2 "PLANE_SURF_DECRYPT"
    bitf typeof<PlaneSurf> "asyncUpdate" 0 0 "PLANE_SURF_ASYNC_UPDATE"
    bitf typeof<PlaneBufCfg> "start" 12 0 "PLANE_BUF_START_MASK"
    bitf typeof<PlaneBufCfg> "bufEnd" 28 16 "PLANE_BUF_END_MASK"
    bitf typeof<PlaneWm> "enable" 31 31 "PLANE_WM_EN"
    bitf typeof<PlaneWm> "ignoreLines" 30 30 "PLANE_WM_IGNORE_LINES"
    bitf typeof<PlaneWm> "autoMinAlloc" 29 29 "PLANE_WM_AUTO_MIN_ALLOC_EN"
    bitf typeof<PlaneWm> "lines" 26 14 "PLANE_WM_LINES_MASK"
    bitf typeof<PlaneWm> "blocks" 12 0 "PLANE_WM_BLOCKS_MASK"
    // Transcoder timings / PIPESRC
    bitf typeof<TransTotal> "totalM1" 31 16 "HTOTAL_MASK / VTOTAL_MASK"
    bitf typeof<TransTotal> "activeM1" 15 0 "HACTIVE_MASK / VACTIVE_MASK"
    bitf typeof<TransStartEnd> "endM1" 31 16 "HBLANK_END_MASK etc."
    bitf typeof<TransStartEnd> "startM1" 15 0 "HBLANK_START_MASK etc."
    bitf typeof<PipeSrc> "widthM1" 31 16 "PIPESRC_WIDTH_MASK"
    bitf typeof<PipeSrc> "heightM1" 15 0 "PIPESRC_HEIGHT_MASK"
    let td = typeof<TransDdiFuncCtl>
    bitf td "enable" 31 31 "TRANS_DDI_FUNC_ENABLE"
    bitf td "port" 30 27 "TGL_TRANS_DDI_PORT_MASK"
    bitf td "modeSelect" 26 24 "TRANS_DDI_MODE_SELECT_MASK"
    bitf td "bpc" 22 20 "TRANS_DDI_BPC_MASK"
    bitf td "portSyncMasterSel" 19 18 "TRANS_DDI_PORT_SYNC_MASTER_SELECT_MASK"
    bitf td "pvsync" 17 17 "TRANS_DDI_PVSYNC"
    bitf td "phsync" 16 16 "TRANS_DDI_PHSYNC"
    bitf td "portSyncEnable" 15 15 "TRANS_DDI_PORT_SYNC_ENABLE"
    bitf td "edpInput" 14 12 "TRANS_DDI_EDP_INPUT_MASK"
    bitf td "mstTransportSel" 11 10 "TRANS_DDI_MST_TRANSPORT_SELECT_MASK"
    bitf td "hdcpSignalling" 9 9 "TRANS_DDI_HDCP_SIGNALLING"
    bitf td "dpVcPayloadAlloc" 8 8 "TRANS_DDI_DP_VC_PAYLOAD_ALLOC"
    bitf td "portWidth" 3 1 "TRANS_DDI_PORT_WIDTH_MASK"
    bitf td "hdmiScrambling" 0 0 "TRANS_DDI_HDMI_SCRAMBLING"
    // TRANSCONF / PIPEDSL / frame counters
    bitf typeof<TransConf> "enable" 31 31 "TRANSCONF_ENABLE"
    bitf typeof<TransConf> "state" 30 30 "TRANSCONF_STATE_ENABLE"
    bitf typeof<TransConf> "interlace" 22 21 "TRANSCONF_INTERLACE_MASK_HSW"
    bitf typeof<PipeDsl> "line" 19 0 "PIPEDSL_LINE_MASK"
    bitf typeof<PipeDsl> "currField" 31 31 "PIPEDSL_CURR_FIELD"
    bitf typeof<PipeFrameLegacy> "frameHigh" 15 0 "PIPE_FRAME_HIGH_MASK"
    bitf typeof<PipeFramePixelLegacy> "frameLow" 31 24 "PIPE_FRAME_LOW_MASK"
    bitf typeof<PipeFramePixelLegacy> "pixel" 23 0 "PIPE_PIXEL_MASK"
    // DBUF_CTL
    bitf typeof<DbufCtl> "powerRequest" 31 31 "DBUF_POWER_REQUEST"
    bitf typeof<DbufCtl> "powerState" 30 30 "DBUF_POWER_STATE"
    bitf typeof<DbufCtl> "trackerStateService" 23 19 "DBUF_TRACKER_STATE_SERVICE_MASK"
    bitf typeof<DbufCtl> "minTrackerStateService" 18 16 "DBUF_MIN_TRACKER_STATE_SERVICE_MASK"
    // PLL enable
    bitf typeof<PllEnable> "enable" 31 31 "PLL_ENABLE"
    bitf typeof<PllEnable> "lock" 30 30 "PLL_LOCK"
    bitf typeof<PllEnable> "powerEnable" 27 27 "PLL_POWER_ENABLE"
    bitf typeof<PllEnable> "powerState" 26 26 "PLL_POWER_STATE"
    bitf typeof<PllEnable> "freqReq" 23 23 "BXT_DE_PLL_FREQ_REQ"
    bitf typeof<PllEnable> "freqReqAck" 22 22 "BXT_DE_PLL_FREQ_REQ_ACK"
    // DDI_BUF_CTL
    let db = typeof<DdiBufCtl>
    bitf db "enable" 31 31 "DDI_BUF_CTL_ENABLE"
    bitf db "transSelect" 27 24 "DDI_BUF_EMP_MASK"
    bitf db "phyLinkRate" 23 20 "DDI_BUF_PHY_LINK_RATE_MASK"
    bitf db "portData" 19 18 "DDI_BUF_PORT_DATA_MASK"
    bitf db "portReversal" 16 16 "DDI_BUF_PORT_REVERSAL"
    bitf db "laneStagger" 15 8 "DDI_BUF_LANE_STAGGER_DELAY_MASK"
    bitf db "isIdle" 7 7 "DDI_BUF_IS_IDLE"
    bitf db "tcPhyOwnership" 6 6 "DDI_BUF_CTL_TC_PHY_OWNERSHIP"
    bitf db "aLanes4" 4 4 "DDI_A_4_LANES"
    bitf db "portWidth" 3 1 "DDI_PORT_WIDTH_MASK"
    // DP_TP_CTL / STATUS
    let tp = typeof<DpTpCtl>
    bitf tp "enable" 31 31 "DP_TP_CTL_ENABLE"
    bitf tp "fecEnable" 30 30 "DP_TP_CTL_FEC_ENABLE"
    bitf tp "modeMst" 27 27 "DP_TP_CTL_MODE_MASK"
    bitf tp "forceAct" 25 25 "DP_TP_CTL_FORCE_ACT"
    bitf tp "tp4Select" 20 19 "DP_TP_CTL_TRAIN_PAT4_SEL_MASK"
    bitf tp "enhancedFrame" 18 18 "DP_TP_CTL_ENHANCED_FRAME_ENABLE"
    bitf tp "fdiAutotrain" 15 15 "DP_TP_CTL_FDI_AUTOTRAIN"
    bitf tp "linkTrain" 10 8 "DP_TP_CTL_LINK_TRAIN_MASK"
    bitf tp "scrambleDisable" 7 7 "DP_TP_CTL_SCRAMBLE_DISABLE"
    bitf typeof<DpTpStatus> "fecEnableLive" 28 28 "DP_TP_STATUS_FEC_ENABLE_LIVE"
    bitf typeof<DpTpStatus> "idleDone" 25 25 "DP_TP_STATUS_IDLE_DONE"
    bitf typeof<DpTpStatus> "actSent" 24 24 "DP_TP_STATUS_ACT_SENT"
    // DP_AUX_CH_CTL
    let ax = typeof<DpAuxCtl>
    bitf ax "sendBusy" 31 31 "DP_AUX_CH_CTL_SEND_BUSY"
    bitf ax "isDone" 30 30 "DP_AUX_CH_CTL_DONE"
    bitf ax "interrupt" 29 29 "DP_AUX_CH_CTL_INTERRUPT"
    bitf ax "timeOutError" 28 28 "DP_AUX_CH_CTL_TIME_OUT_ERROR"
    bitf ax "timeOut" 27 26 "DP_AUX_CH_CTL_TIME_OUT_MASK"
    bitf ax "receiveError" 25 25 "DP_AUX_CH_CTL_RECEIVE_ERROR"
    bitf ax "messageSize" 24 20 "DP_AUX_CH_CTL_MESSAGE_SIZE_MASK"
    bitf ax "aksvSelect" 15 15 "DP_AUX_CH_CTL_AUX_AKSV_SELECT"
    bitf ax "psrData" 14 14 "DP_AUX_CH_CTL_PSR_DATA_AUX_REG_SKL"
    bitf ax "fsData" 13 13 "DP_AUX_CH_CTL_FS_DATA_AUX_REG_SKL"
    bitf ax "gtcData" 12 12 "DP_AUX_CH_CTL_GTC_DATA_AUX_REG_SKL"
    bitf ax "tbtIo" 11 11 "DP_AUX_CH_CTL_TBT_IO"
    bitf ax "fwSyncPulse" 9 5 "DP_AUX_CH_CTL_FW_SYNC_PULSE_SKL_MASK"
    bitf ax "syncPulse" 4 0 "DP_AUX_CH_CTL_SYNC_PULSE_SKL_MASK"
    // PPS
    bitf typeof<PpStatus> "on" 31 31 "PP_ON"
    bitf typeof<PpStatus> "ready" 30 30 "PP_READY"
    bitf typeof<PpStatus> "sequence" 29 28 "PP_SEQUENCE_MASK"
    bitf typeof<PpStatus> "cycleDelayActive" 27 27 "PP_CYCLE_DELAY_ACTIVE"
    bitf typeof<PpStatus> "seqState" 3 0 "PP_SEQUENCE_STATE_MASK"
    bitf typeof<PpControl> "unlock" 31 16 "PANEL_UNLOCK_MASK"
    bitf typeof<PpControl> "powerCycleDelay" 8 4 "BXT_POWER_CYCLE_DELAY_MASK"
    bitf typeof<PpControl> "forceVdd" 3 3 "EDP_FORCE_VDD"
    bitf typeof<PpControl> "blcEnable" 2 2 "EDP_BLC_ENABLE"
    bitf typeof<PpControl> "powerReset" 1 1 "PANEL_POWER_RESET"
    bitf typeof<PpControl> "powerOn" 0 0 "PANEL_POWER_ON"
    // DSB
    bitf typeof<DsbCtrl> "enable" 31 31 "DSB_ENABLE"
    bitf typeof<DsbCtrl> "bufReiterate" 29 29 "DSB_BUF_REITERATE"
    bitf typeof<DsbCtrl> "waitForVblank" 28 28 "DSB_WAIT_FOR_VBLANK"
    bitf typeof<DsbCtrl> "waitForLineIn" 27 27 "DSB_WAIT_FOR_LINE_IN"
    bitf typeof<DsbCtrl> "halt" 16 16 "DSB_HALT"
    bitf typeof<DsbCtrl> "nonPosted" 8 8 "DSB_NON_POSTED"
    bitf typeof<DsbCtrl> "statusBusy" 0 0 "DSB_STATUS_BUSY"
    bitf typeof<DsbInsnHi> "opcode" 31 24 "DSB_OPCODE_SHIFT"
    bitf typeof<DsbInsnHi> "byteEn" 23 20 "DSB_BYTE_EN_SHIFT"
    bitf typeof<DsbInsnHi> "reg" 19 0 "DSB_REG_VALUE_MASK"

let expectedOffsets () =
    // Plane block (skl_universal_plane_regs.h: _PLANE_*_1_A / _1_B / _2_A)
    reg "PLANE_CTL(A,1)" (regPlaneCtl 0 0) 0x70180
    reg "PLANE_CTL(A,2)" (regPlaneCtl 0 1) 0x70280
    reg "PLANE_CTL(B,1)" (regPlaneCtl 1 0) 0x71180
    reg "PLANE_CTL(B,2)" (regPlaneCtl 1 1) 0x71280
    reg "PLANE_STRIDE(B,2)" (regPlaneStride 1 1) 0x71288
    reg "PLANE_POS(A,1)" (regPlanePos 0 0) 0x7018C
    reg "PLANE_SIZE(A,1)" (regPlaneSize 0 0) 0x70190
    reg "PLANE_SURF(B,2)" (regPlaneSurf 1 1) 0x7129C
    reg "PLANE_OFFSET(A,2)" (regPlaneOffset 0 1) 0x702A4
    reg "PLANE_SURFLIVE(A,1)" (regPlaneSurfLive 0 0) 0x701AC
    reg "PLANE_WM(B,2,0)" (regPlaneWm 1 1 0) 0x71340
    reg "PLANE_WM(A,1,7)" (regPlaneWm 0 0 7) 0x7025C
    reg "PLANE_WM_SAGV(A,1)" (regPlaneWmSagv 0 0) 0x70258
    reg "PLANE_WM_TRANS(B,2)" (regPlaneWmTrans 1 1) 0x71368
    reg "PLANE_BUF_CFG(B,2)" (regPlaneBufCfg 1 1) 0x7137C
    reg "PLANE_NV12_BUF_CFG(A,1)" (regPlaneNv12BufCfg 0 0) 0x70278
    reg "PLANE_COLOR_CTL(A,1)" (regPlaneColorCtl 0 0) 0x701CC
    // Transcoder (TRANSCODER_x_OFFSET 0x60000 + 0x1000*n)
    reg "TRANS_HTOTAL(A)" (regTransHtotal 0) 0x60000
    reg "TRANS_HBLANK(B)" (regTransHblank 1) 0x61004
    reg "TRANS_HSYNC(C)" (regTransHsync 2) 0x62008
    reg "TRANS_VTOTAL(D)" (regTransVtotal 3) 0x6300C
    reg "TRANS_VBLANK(A)" (regTransVblank 0) 0x60010
    reg "TRANS_VSYNC(A)" (regTransVsync 0) 0x60014
    reg "PIPESRC(B)" (regPipeSrc 1) 0x6101C
    reg "TRANS_DDI_FUNC_CTL(A)" (regTransDdiFuncCtl 0) 0x60400
    reg "TGL_DP_TP_CTL(A)" (regTglDpTpCtl 0) 0x60540
    reg "TGL_DP_TP_STATUS(D)" (regTglDpTpStatus 3) 0x63544
    // Pipe (PIPE_x_OFFSET 0x70000 + 0x1000*n)
    reg "PIPEDSL(A)" (regPipeDsl 0) 0x70000
    reg "TRANSCONF(B)" (regTransConf 1) 0x71008
    reg "TRANSCONF(D)" (regTransConf 3) 0x73008
    reg "PIPE_FRMCOUNT_G4X(C)" (regPipeFrmCount 2) 0x72040
    reg "PIPE_FLIPCOUNT_G4X(A)" (regPipeFlipCount 0) 0x70044
    // Interrupts
    reg "GEN11_GFX_MSTR_IRQ" regGfxMstrIrq 0x190010
    reg "GEN11_DISPLAY_INT_CTL" regDisplayIntCtl 0x44200
    reg "GEN8_DE_PIPE_ISR(A)" (regDePipeIsr 0) 0x44400
    reg "GEN8_DE_PIPE_IMR(B)" (regDePipeImr 1) 0x44414
    reg "GEN8_DE_PIPE_IIR(C)" (regDePipeIir 2) 0x44428
    reg "GEN8_DE_PIPE_IER(D)" (regDePipeIer 3) 0x4443C
    reg "GEN8_DE_PORT_IIR" regDePortIir 0x44448
    reg "GEN8_DE_MISC_IER" regDeMiscIer 0x4446C
    reg "GEN11_DE_HPD_IMR" regDeHpdImr 0x44474
    reg "GEN11_GU_MISC_IIR" regGuMiscIir 0x444F8
    reg "GEN9_PIPE_PLANE_FLIP_DONE(PLANE_1)" (dePipePlaneFlipDoneBit 0) 3
    reg "GEN9_PIPE_PLANE_FLIP_DONE(PLANE_4)" (dePipePlaneFlipDoneBit 3) 6
    reg "GEN9_PIPE_PLANE_FLIP_DONE(PLANE_5)" (dePipePlaneFlipDoneBit 4) 16
    reg "GEN9_PIPE_PLANE_FLIP_DONE(PLANE_7)" (dePipePlaneFlipDoneBit 6) 18
    // GT / forcewake / misc
    reg "GGC" regGgc 0x108040
    reg "GEN6_DSMBASE" regDsmBase 0x1080C0
    reg "GEN6_GSMBASE" regGsmBase 0x108100
    reg "SNB_GMCH_CTRL" cfgGgc 0x50
    reg "INTEL_BSM" cfgBsmGen9 0x5C
    reg "INTEL_GEN11_BSM_DW0" cfgBsmLoGen11 0xC0
    reg "FORCEWAKE_GT_GEN9" regForcewakeGt 0xA188
    reg "FORCEWAKE_ACK_GT_GEN9" regForcewakeAckGt 0x130044
    reg "FORCEWAKE_RENDER_GEN9" regForcewakeRender 0xA278
    reg "FORCEWAKE_ACK_RENDER_GEN9" regForcewakeAckRender 0xD84
    reg "FORCEWAKE_MEDIA_GEN9" regForcewakeMedia 0xA270
    reg "FORCEWAKE_ACK_MEDIA_GEN9" regForcewakeAckMedia 0xD88
    reg "FORCEWAKE_MEDIA_VDBOX_GEN11(2)" (regForcewakeVdbox 2) 0xA548
    reg "FORCEWAKE_ACK_MEDIA_VDBOX_GEN11(2)" (regForcewakeAckVdbox 2) 0xD58
    reg "FORCEWAKE_MEDIA_VEBOX_GEN11(0)" (regForcewakeVebox 0) 0xA560
    reg "FORCEWAKE_ACK_MEDIA_VEBOX_GEN11(0)" (regForcewakeAckVebox 0) 0xD70
    reg "GEN6_GDRST" regGdrst 0x941C
    reg "GEN11_GT_SLICE_ENABLE" regGtSliceEnable 0x9138
    reg "RING_RESET_CTL(RCS)" (regRingResetCtl engineBaseRcs) 0x20D0
    reg "RING_RESET_CTL(BCS)" (regRingResetCtl engineBaseBcs) 0x220D0
    reg "RING_RESET_CTL(VCS0)" (regRingResetCtl engineBaseVcs0) 0x1C00D0
    reg "RING_RESET_CTL(VCS2)" (regRingResetCtl engineBaseVcs2) 0x1D00D0
    reg "RING_RESET_CTL(VECS0)" (regRingResetCtl engineBaseVecs0) 0x1C80D0
    reg "SKL_FUSE_STATUS" regFuseStatus 0x42000
    reg "GEN6_PCODE_MAILBOX" regPcodeMailbox 0x138124
    reg "GEN6_PCODE_DATA0" regPcodeData0 0x138128
    reg "GEN6_PCODE_DATA1" regPcodeData1 0x13812C
    reg "maskedBitEnable(FORCEWAKE_KERNEL)" (maskedBitEnable forcewakeKernel) 0x10001
    // Power / DBUF / PLL
    reg "HSW_PWR_WELL_CTL2" regPwrWellCtlDriver 0x45404
    reg "ICL_PWR_WELL_CTL_AUX2" regPwrWellCtlAuxDriver 0x45444
    reg "ICL_PWR_WELL_CTL_DDI2" regPwrWellCtlDdiDriver 0x45454
    reg "HSW_PWR_WELL_CTL_REQ(PW_2) bit" (pwrWellReqBit pwrWellIdxPw2) 3
    reg "HSW_PWR_WELL_CTL_STATE(PW_5) bit" (pwrWellStateBit pwrWellIdxPw5) 8
    reg "DC_STATE_EN" regDcStateEn 0x45504
    reg "DBUF_CTL_S0" regDbufCtlS0 0x45008
    reg "DBUF_CTL_S1" regDbufCtlS1 0x44FE8
    reg "DBUF_CTL_S2" regDbufCtlS2 0x44300
    reg "DBUF_CTL_S3" regDbufCtlS3 0x44304
    reg "CDCLK_CTL" regCdclkCtl 0x46000
    reg "ICL_DPLL_ENABLE(0)" (regAdlsDpllEnable 0) 0x46010
    reg "ICL_DPLL_ENABLE(1)" (regAdlsDpllEnable 1) 0x46014
    reg "ICL_DPLL_ENABLE(2) (ADL-S DPLL2)" (regAdlsDpllEnable 2) 0x46018
    reg "ICL_DPLL_ENABLE(3) (ADL-S DPLL3)" (regAdlsDpllEnable 3) 0x46030
    reg "TBT_PLL_ENABLE" regTbtPllEnable 0x46020
    reg "MG_PLL_ENABLE(TC4)" (regMgPllEnable 3) 0x4603C
    reg "ADLP_PORTTC_PLL_ENABLE(TC2)" (regPortTcPllEnable 1) 0x46040
    reg "BXT_DE_PLL_ENABLE" regCdclkPllEnable 0x46070
    // DDI / DP / AUX / PPS / DSB
    reg "DDI_BUF_CTL(A)" (regDdiBufCtl 0) 0x64000
    reg "DDI_BUF_CTL(TC4=G)" (regDdiBufCtl 6) 0x64600
    reg "DP_TP_CTL(B)" (regDpTpCtl 1) 0x64140
    reg "DP_TP_STATUS(A)" (regDpTpStatus 0) 0x64044
    reg "DP_AUX_CH_CTL(B)" (regDpAuxCtl 1) 0x64110
    reg "DP_AUX_CH_DATA(A,1)" (regDpAuxData 0 1) 0x64018
    reg "PP_STATUS(0) PCH" (regPpStatus 0) 0xC7200
    reg "PP_CONTROL(1) PCH" (regPpControl 1) 0xC7304
    reg "DSB_HEAD(A,0)" (regDsbHead 0 0) 0x70B00
    reg "DSB_CTRL(B,2)" (regDsbCtrl 1 2) 0x71D08
    reg "DSB_INTERRUPT(A,1)" (regDsbInterrupt 0 1) 0x70C28
    reg "DSB_CURRENT_HEAD(A,0)" (regDsbCurrentHead 0 0) 0x70B2C
    reg "GGTT PTE for gfx 0x302000" (ggttPteAddr 0x302000) (0x800000 + 0x302 * 8)

/// Every [<Struct>] register type in IntelRegs must tile its dwords exactly.
let structCoverage () =
    let asm = typeof<PlaneCtl>.Assembly
    let types =
        asm.GetTypes()
        |> Array.filter (fun t -> t.DeclaringType <> null && t.DeclaringType.Name = "IntelRegs"
                                  && Microsoft.FSharp.Reflection.FSharpType.IsRecord(t, System.Reflection.BindingFlags.Public ||| System.Reflection.BindingFlags.NonPublic))
    for t in types do
        checks <- checks + 1
        let g = gaps t
        let size = sizeOf t
        if not g.IsEmpty then fail "%s has uncovered/overlapping bits %A" t.Name g
        if size % 4 <> 0 then fail "%s size %d not a multiple of 4" t.Name size
        if layoutOf t |> List.exists (fun f -> f.BitWidth = 0) then
            fail "%s has a non-bitfield field" t.Name
    types.Length

/// Sanity-check decode/encode against values the Python model uses.
let decodeChecks () =
    let pc = typeof<PlaneCtl>
    // Python: I915_PLANE_CTL_ENABLE | FORMAT_XRGB_8888 | TILED_X
    let raw = (1UL <<< 31) ||| 0x04000000UL ||| (0x1UL <<< 10)
    let d = decode pc raw |> Map.ofList
    checks <- checks + 1
    if d.["enable"] <> 1UL || d.["format"] <> uint64 planeFmtXrgb8888 || d.["tiled"] <> uint64 planeTileX then
        fail "PlaneCtl decode of 0x%X gave %A" raw d
    checks <- checks + 1
    let rebuilt =
        0UL |> fun r -> setField (field pc "enable") r 1UL
            |> fun r -> setField (field pc "format") r (uint64 planeFmtXrgb8888)
            |> fun r -> setField (field pc "tiled") r (uint64 planeTileX)
    if rebuilt <> raw then fail "PlaneCtl encode gave 0x%X expected 0x%X" rebuilt raw
    // Python I915_GGC_MMIO_VALUE = (1<<6)|(1<<7) -> GGMS = 3 (8 MiB)
    checks <- checks + 1
    if getField (field typeof<Ggc> "ggms") 0xC0UL <> uint64 ggcGgms8M then fail "GGC GGMS decode"
    // Python I915_GGTT_PTE_ADDR_MASK = 0x00003FFFFFFFF000
    checks <- checks + 1
    let m = fieldMask (field typeof<GgttPte> "addrLo") ||| fieldMask (field typeof<GgttPte> "addrHi")
    if m <> 0x00003FFFFFFFF000UL then fail "GGTT PTE addr mask 0x%X" m
    // Python I915_PLANE_SURF_ADDR_MASK / STRIDE_MASK / TILED_MASK / FORMAT_MASK
    checks <- checks + 1
    if fieldMask (field typeof<PlaneSurf> "addr4k") <> 0xFFFFF000UL then fail "PLANE_SURF mask"
    checks <- checks + 1
    if fieldMask (field typeof<PlaneStride> "stride") <> 0xFFFUL then fail "PLANE_STRIDE mask"
    checks <- checks + 1
    if fieldMask (field pc "tiled") <> 0x1C00UL then fail "PLANE_CTL tiled mask"
    checks <- checks + 1
    if fieldMask (field pc "format") <> 0x0F000000UL then fail "PLANE_CTL format mask"
    checks <- checks + 1
    if fieldMask (field typeof<DpAuxCtl> "messageSize") <> (0x1FUL <<< 20) then fail "AUX msg size mask"
    printfn "example: %s" (format pc raw)
    printfn "example: %s" (format typeof<DisplayIntCtl> ((1UL <<< 31) ||| (1UL <<< 16)))

[<EntryPoint>]
let main _ =
    expectedBits ()
    expectedOffsets ()
    let n = structCoverage ()
    decodeChecks ()
    printfn "RegsCheck: %d struct types, %d checks, %d failures" n checks failures
    for t in [ typeof<PlaneCtl>; typeof<GgttPte>; typeof<DePipeIrq> ] do
        printfn "%s:" t.Name
        for f in layoutOf t do
            printfn "  %-20s byte+%d bits [%d:%d]" f.Name f.ByteOffset f.Msb f.Lsb
    if failures = 0 then 0 else 1
