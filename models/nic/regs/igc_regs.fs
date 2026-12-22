[<AutoOpen>]
module IgcRegs

// ============================================================================
// Intel I225/I226 (Linux `igc`) register definitions shared by
//   * the fsc OS NIC driver (future os/nic_igc.fs, compiled by fsc), and
//   * the .NET emulated I226-V (models/nic/Core).
//
// Source of truth: Linux drivers/net/ethernet/intel/igc/{igc_regs.h,
// igc_defines.h, igc_base.h, igc.h} (v7.0, matching the 7.0.0-48 guest
// kernel) and the Intel Ethernet Controller I225/I226 datasheet.
//
// All MMIO offsets are relative to BAR0 (128 KiB of registers in a 1 MiB
// 32-bit non-prefetchable BAR).  BAR3 (16 KiB) holds the MSI-X table (0x0000)
// and PBA (0x2000).
//
// ---- Rules for this file (it must compile under fsc AND .NET) -------------
//  * Only `let` constants and tiny arithmetic functions.  No structs here.
//  * No literal >= 0x80000000: fsc would sign-extend it.  Bit 31 is exposed
//    as a bit NUMBER (xxxBit = 31); build the mask as (1 <<< xxxBit) on the
//    side that needs it (zero-extended ptrRead32 on fsc, uint32 in .NET).
// ============================================================================

// ----------------------------------------------------------------------------
// PCI identity
// ----------------------------------------------------------------------------
let igcPciVendor = 0x8086
let igcDevI226V = 0x125C            // IGC_DEV_ID_I226_V (this model)
let igcDevI226LM = 0x125B
let igcDevI226K = 0x3102
let igcDevI226IT = 0x125D
let igcDevI225V = 0x15F3
let igcDevI225LM = 0x15F2
let igcPciClassEthernet = 0x020000
let igcBar0Size = 0x100000          // 1 MiB memory BAR (registers)
let igcBar3Size = 0x4000            // 16 KiB memory BAR (MSI-X)
let igcMsixTableOff = 0x0000
let igcMsixPbaOff = 0x2000
let igcMsixVectors = 5              // "other" + 4 queue vectors
let igcMaxQueues = 4

// ----------------------------------------------------------------------------
// General
// ----------------------------------------------------------------------------
let regCtrl = 0x00000
let regStatus = 0x00008
let regEecd = 0x00010
let regCtrlExt = 0x00018
let regMdic = 0x00020
let regFcal = 0x00028
let regFcah = 0x0002C
let regFct = 0x00030
let regConnsw = 0x00034
let regVet = 0x00038
let regTssdp = 0x0003C
let regFcttv = 0x00170
let regLtrc = 0x001A0
let regLedctl = 0x00E00
let regPhpm = 0x00E14               // IGC_I225_PHPM
let regEeer = 0x00E30
let regEeeSu = 0x00E34
let regIpcnfg = 0x00E38
let regRxpbs = 0x02404
let regTxpbs = 0x03404
let regFcrtl = 0x02160
let regFcrth = 0x02168
let regFcrtv = 0x02460
let regEerd = 0x12014
let regEewr = 0x12018               // == SRWR (shadow RAM write)
let regSrwr = 0x12018

// CTRL bits
let ctrlFd = 0x00000001
let ctrlGioMasterDisable = 0x00000004
let ctrlSlu = 0x00000040
let ctrlSpeedMask = 0x00000300
let ctrlFrcspd = 0x00000800
let ctrlFrcdpx = 0x00001000
let ctrlSdp0Dir = 0x00400000
let ctrlSdp1Dir = 0x00800000
let ctrlRst = 0x04000000            // global (port) software reset, self clearing
let ctrlRfce = 0x08000000
let ctrlTfce = 0x10000000
let ctrlDevRstBit = 29              // device reset (I225 datasheet CTRL.DEV_RST)
let ctrlVme = 0x40000000
let ctrlPhyRstBit = 31              // IGC_CTRL_PHY_RST

// STATUS bits
let statusFd = 0x00000001
let statusLu = 0x00000002
let statusFuncMask = 0x0000000C
let statusTxoff = 0x00000010
let statusSpeed100 = 0x00000040
let statusSpeed1000 = 0x00000080
let statusPhyra = 0x00000400        // PHY reset asserted (cleared by write 0)
let statusLanInitDone = 0x00000200
let statusGioMasterEnable = 0x00080000
let statusPfRstDone = 0x00200000
let statusSpeed2500 = 0x00400000    // with SPEED_1000: 2.5 Gb/s

// CTRL_EXT bits
let ctrlExtDrvLoad = 0x10000000

// EECD bits
let eecdPres = 0x00000100
let eecdAutoRd = 0x00000200
let eecdAddrBits = 0x00000400
let eecdSizeExMask = 0x00007800
let eecdSizeExShift = 11
let eecdFlashDetected = 0x00080000
let eecdFlupd = 0x00800000
let eecdFludone = 0x04000000
let nvmWordSizeBaseShift = 6

// EERD / SRWR
let nvmRwStart = 1
let nvmRwDone = 2
let nvmRwAddrShift = 2
let nvmRwDataShift = 16

// NVM words
let nvmWordMac0 = 0x00
let nvmWordDevStarter = 0x05
let nvmWordChecksum = 0x3F
let nvmSum = 0xBABA

// MDIC
let mdicDataMask = 0x0000FFFF
let mdicRegMask = 0x001F0000
let mdicRegShift = 16
let mdicPhyMask = 0x03E00000
let mdicPhyShift = 21
let mdicOpWrite = 0x04000000
let mdicOpRead = 0x08000000
let mdicReady = 0x10000000
let mdicError = 0x40000000

// PHPM
let phpmRstComp = 0x0100            // IGC_PHY_RST_COMP

// Semaphores
let regSwsm = 0x05B50
let regFwsm = 0x05B54
let regSwFwSync = 0x05B5C
let regFactps = 0x05B30
let swsmSmbi = 1
let swsmSwesmbi = 2
let swfwEepSm = 1
let swfwPhy0Sm = 2

// ----------------------------------------------------------------------------
// Interrupts
// ----------------------------------------------------------------------------
let regIcr = 0x01500
let regIcs = 0x01504
let regIms = 0x01508
let regImc = 0x0150C
let regIam = 0x01510
let regGpie = 0x01514
let regEics = 0x01520
let regEims = 0x01524
let regEimc = 0x01528
let regEiac = 0x0152C
let regEiam = 0x01530
let regEicr = 0x01580
let regEitr (n: int) = 0x01680 + 4 * n
let regIvar0 = 0x01700              // IVAR(i) = IVAR0 + 4*i, i = queue/2
let regIvarMisc = 0x01740

let icrTxdw = 0x00000001
let icrTxqe = 0x00000002
let icrLsc = 0x00000004
let icrRxseq = 0x00000008
let icrRxdmt0 = 0x00000010
let icrRxo = 0x00000040
let icrRxt0 = 0x00000080
let icrTs = 0x00080000
let icrDoutsync = 0x10000000
let icrDrsta = 0x40000000
let icrIntAssertedBit = 31

let ivarValid = 0x80
let gpieNsicr = 0x00000001
let gpieMsixMode = 0x00000010
let gpieEiame = 0x40000000
let gpiePbaBit = 31
let eitrIntervalMask = 0x7FFC       // interval in bits 14:2, 1 us units
let eitrCntIgnrBit = 31

// ----------------------------------------------------------------------------
// Receive
// ----------------------------------------------------------------------------
let regRctl = 0x00100
let regRxcsum = 0x05000
let regRlpml = 0x05004
let regRfctl = 0x05008
let regMta = 0x05200                // 128 dwords
let regRal (n: int) = 0x05400 + 8 * n
let regRah (n: int) = 0x05404 + 8 * n
let igcRarEntries = 16
let regVlanpqf = 0x055B0
let regPsrtype (i: int) = 0x05480 + 4 * i
let regWuc = 0x05800
let regWufc = 0x05808
let regWus = 0x05810
let regMrqc = 0x05818
let regManc = 0x05820
let regEtqf (n: int) = 0x05CB0 + 4 * n
let regReta (i: int) = 0x05C00 + 4 * i   // 32 dwords, 128 one-byte entries
let regRssrk (i: int) = 0x05C80 + 4 * i  // 10 dwords
let regUta = 0x0A000
let regVfta = 0x05600               // 128 dwords VLAN filter table
let regRdbal (n: int) = 0x0C000 + 0x40 * n
let regRdbah (n: int) = 0x0C004 + 0x40 * n
let regRdlen (n: int) = 0x0C008 + 0x40 * n
let regSrrctl (n: int) = 0x0C00C + 0x40 * n
let regRdh (n: int) = 0x0C010 + 0x40 * n
let regRdt (n: int) = 0x0C018 + 0x40 * n
let regRxdctl (n: int) = 0x0C028 + 0x40 * n
let regRqdpc (n: int) = 0x0C030 + 0x40 * n

let rctlEn = 0x00000002
let rctlSbp = 0x00000004
let rctlUpe = 0x00000008
let rctlMpe = 0x00000010
let rctlLpe = 0x00000020
let rctlLbmMask = 0x000000C0
let rctlLbmMac = 0x00000040
let rctlMoShift = 12
let rctlBam = 0x00008000
let rctlVfe = 0x00040000
let rctlCfien = 0x00080000
let rctlDpf = 0x00400000
let rctlPmcf = 0x00800000
let rctlSecrc = 0x04000000

let rxcsumIpofl = 0x00000100
let rxcsumTuofl = 0x00000200
let rxcsumCrcofl = 0x00000800
let rxcsumPcsd = 0x00002000

let rahAddrMask = 0x0000FFFF
let rahAsselMask = 0x00030000
let rahQselMask = 0x000C0000
let rahQselShift = 18
let rahQselEnable = 0x10000000
let rahAvBit = 31

let mrqcRssMask = 0x00000007
let mrqcEnableRss = 0x00000002
let mrqcDefQShift = 3
let mrqcFieldIpv4Tcp = 0x00010000
let mrqcFieldIpv4 = 0x00020000
let mrqcFieldIpv6TcpEx = 0x00040000
let mrqcFieldIpv6 = 0x00100000
let mrqcFieldIpv6Tcp = 0x00200000
let mrqcFieldIpv4Udp = 0x00400000
let mrqcFieldIpv6Udp = 0x00800000

let etqfFilterEnable = 0x04000000
let etqfQueueShift = 16
let etqfQueueMask = 0x00070000
let etqfQueueEnableBit = 31

let srrctlBsizepktMask = 0x7F       // 1 KiB units
let srrctlBsizehdrMask = 0x3F00     // 64 B units
let srrctlDesctypeMask = 0x0E000000
let srrctlDesctypeAdvOnebuf = 0x02000000
let srrctlTimestamp = 0x40000000

let rxdctlEnable = 0x02000000
let rxdctlSwflush = 0x04000000

// Advanced RX descriptor write-back (16 bytes):
//   +0 pkt_info (RSS type 3:0, packet type 16:4) / hdr_info
//   +4 RSS hash (RXCSUM.PCSD=1) or ip_id/csum
//   +8 status_error   +12 length   +14 vlan
let rxdStatDd = 0x01
let rxdStatEop = 0x02
let rxdStatIxsm = 0x04
let rxdStatVp = 0x08
let rxdStatUdpcs = 0x10
let rxdStatTcpcs = 0x20
let rxdStatIpcs = 0x40
let rxdStatTsip = 0x08000
let rxdStatLb = 0x00040000
let rxdErrL4e = 0x20000000
let rxdErrIpe = 0x40000000
let rxdErrRxeBit = 31
let rssTypeNone = 0
let rssTypeTcpIpv4 = 1
let rssTypeIpv4 = 2
let rssTypeTcpIpv6 = 3
let rssTypeIpv6 = 5
let rssTypeUdpIpv4 = 7
let rssTypeUdpIpv6 = 8
let igcRetaSize = 128
let igcTsHdrLen = 16

// ----------------------------------------------------------------------------
// Transmit
// ----------------------------------------------------------------------------
let regTctl = 0x00400
let regTipg = 0x00410
let regRetxCtl = 0x0041C
let regTdbal (n: int) = 0x0E000 + 0x40 * n
let regTdbah (n: int) = 0x0E004 + 0x40 * n
let regTdlen (n: int) = 0x0E008 + 0x40 * n
let regTdh (n: int) = 0x0E010 + 0x40 * n
let regTdt (n: int) = 0x0E018 + 0x40 * n
let regTxdctl (n: int) = 0x0E028 + 0x40 * n
let regTqavctrl = 0x3570
let regTxqctl (n: int) = 0x3344 + 4 * n
let regDtxmxpktsz = 0x355C

let tctlEn = 0x00000002
let tctlPsp = 0x00000008
let tctlCtMask = 0x00000FF0
let tctlColdMask = 0x003FF000
let tctlRtlc = 0x01000000

let txdctlEnable = 0x02000000
let txdctlSwflush = 0x04000000

// Advanced TX descriptors (16 bytes).
// Data:    +0 buffer addr, +8 cmd_type_len, +12 olinfo_status
// Context: +0 vlan_macip_lens, +4 launch_time, +8 type_tucmd_mlhl, +12 mss_l4len_idx
// Write-back: DD in bit 0 of +12.
let txdDtalenMask = 0xFFFF
let txdMacTstamp = 0x00080000
let txdTstampRegMask = 0x00030000
let txdDtypMask = 0x00F00000
let txdDtypCtxt = 0x00200000
let txdDtypData = 0x00300000
let txdCmdEop = 0x01000000
let txdCmdIfcs = 0x02000000
let txdCmdRs = 0x08000000
let txdCmdDext = 0x20000000
let txdCmdVle = 0x40000000
let txdCmdTseBit = 31
let txdStatDd = 0x1
let txdIdxShift = 4
let txdPoptsIxsm = 0x100
let txdPoptsTxsm = 0x200
let txdPaylenShift = 14
let txCtxIplenMask = 0x1FF
let txCtxMaclenShift = 9
let txCtxMaclenMask = 0x7F
let txCtxVlanShift = 16
let txCtxTucmdIpv4 = 0x400
let txCtxTucmdL4tMask = 0x1800
let txCtxTucmdL4tUdp = 0x0000
let txCtxTucmdL4tTcp = 0x0800
let txCtxTucmdL4tSctp = 0x1000
let txCtxL4lenShift = 8
let txCtxMssShift = 16

// ----------------------------------------------------------------------------
// Statistics (clear on read; 64-bit pairs clear when the HIGH dword is read)
// ----------------------------------------------------------------------------
let regCrcerrs = 0x04000
let regAlgnerrc = 0x04004
let regRxerrc = 0x0400C
let regMpc = 0x04010
let regScc = 0x04014
let regEcol = 0x04018
let regMcc = 0x0401C
let regLatecol = 0x04020
let regColc = 0x04028
let regRerc = 0x0402C
let regDc = 0x04030
let regTncrs = 0x04034
let regHtdpmc = 0x0403C
let regRlec = 0x04040
let regXonrxc = 0x04048
let regXontxc = 0x0404C
let regXoffrxc = 0x04050
let regXofftxc = 0x04054
let regFcruc = 0x04058
let regPrc64 = 0x0405C
let regPrc127 = 0x04060
let regPrc255 = 0x04064
let regPrc511 = 0x04068
let regPrc1023 = 0x0406C
let regPrc1522 = 0x04070
let regGprc = 0x04074
let regBprc = 0x04078
let regMprc = 0x0407C
let regGptc = 0x04080
let regGorcl = 0x04088
let regGorch = 0x0408C
let regGotcl = 0x04090
let regGotch = 0x04094
let regRnbc = 0x040A0
let regRuc = 0x040A4
let regRfc = 0x040A8
let regRoc = 0x040AC
let regRjc = 0x040B0
let regMgtprc = 0x040B4
let regMgtpdc = 0x040B8
let regMgtptc = 0x040BC
let regTorl = 0x040C0
let regTorh = 0x040C4
let regTotl = 0x040C8
let regToth = 0x040CC
let regTpr = 0x040D0
let regTpt = 0x040D4
let regPtc64 = 0x040D8
let regPtc127 = 0x040DC
let regPtc255 = 0x040E0
let regPtc511 = 0x040E4
let regPtc1023 = 0x040E8
let regPtc1522 = 0x040EC
let regMptc = 0x040F0
let regBptc = 0x040F4
let regTsctc = 0x040F8
let regIac = 0x04100
let regRpthc = 0x04104
let regHgptc = 0x04118
let regRxdmtc = 0x04120
let regHgorcl = 0x04128
let regHgorch = 0x0412C
let regHgotcl = 0x04130
let regHgotch = 0x04134
let regLenerrs = 0x04138
let regTlpic = 0x04148
let regRlpic = 0x0414C
let statsFirst = 0x04000
let statsLast = 0x0414C

// ----------------------------------------------------------------------------
// Time sync (IEEE 1588) and PTM
// ----------------------------------------------------------------------------
let regSystiml = 0x0B600
let regSystimh = 0x0B604
let regTiminca = 0x0B608
let regTimadj = 0x0B60C
let regTsynctxctl = 0x0B614
let regTxstmpl0 = 0x0B618
let regTxstmph0 = 0x0B61C
let regTsyncrxctl = 0x0B620
let regTsauxc = 0x0B640
let regTsicr = 0x0B66C
let regTsim = 0x0B674
let regSystimr = 0x0B6F8
let regSystimr1 = 0x0B684
let regSystiml1 = 0x0B688
let regSystimh1 = 0x0B68C
let regTiminca1 = 0x0B690
let regTsyncrxcfg = 0x05F50
let tsicrSysWrap = 0x01
let tsicrTxts = 0x02
let tsicrTt0 = 0x08
let tsicrTt1 = 0x10
let tsynctxctlEnabled = 0x10
let tsyncrxctlEnabled = 0x10
let tsauxcDisable0Bit = 31
let timadjSignBit = 31
let timadjAdjustMeth = 0x40000000

let regPtmCtrl = 0x12540
let regPtmStat = 0x12544
let regPtmCycleCtrl = 0x1254C
let regPcieDigDelay = 0x12550
let regPciePhyDelay = 0x12554
let regPtmT1Tim0L = 0x12558
let regPtmT1Tim0H = 0x1255C
let ptmCtrlStartNow = 0x20000000
let ptmCtrlEn = 0x40000000
let ptmCtrlTrigBit = 31
let ptmStatValid = 0x01
let ptmStatRetErr = 0x02

// ----------------------------------------------------------------------------
// LTR / EEE
// ----------------------------------------------------------------------------
let regLtrminv = 0x05BB0
let regLtrmaxv = 0x05BB4
let eeerTxLpiEn = 0x00010000
let eeerRxLpiEn = 0x00020000
let eeerLpiFc = 0x00040000
let eeerEeeNeg = 0x20000000
let ipcnfgEee100M = 0x04
let ipcnfgEee1G = 0x08
let ipcnfgEee2500 = 0x10

// ----------------------------------------------------------------------------
// GPY211 PHY (internal, reached through MDIC; MMD through regs 13/14)
// ----------------------------------------------------------------------------
let phyBmcr = 0x00
let phyBmsr = 0x01
let phyId1 = 0x02
let phyId2 = 0x03
let phyAnar = 0x04
let phyAnlpar = 0x05
let phyAner = 0x06
let phyGbcr = 0x09                  // 1000BASE-T control
let phyGbsr = 0x0A                  // 1000BASE-T status
let phyMmdCtrl = 0x0D
let phyMmdData = 0x0E
let phyGbesr = 0x0F
let phyGphyVersion = 0x1E           // IGC_GPHY_VERSION
let bmcrResetBit = 15
let bmcrLoopback = 0x4000
let bmcrSpeed100 = 0x2000
let bmcrAnEnable = 0x1000
let bmcrPowerDown = 0x0800
let bmcrAnRestart = 0x0200
let bmcrFullDuplex = 0x0100
let bmcrSpeed1000 = 0x0040
let bmsrLinkStatus = 0x0004
let bmsrAnComplete = 0x0020
let anar10Hd = 0x0020
let anar10Fd = 0x0040
let anar100Hd = 0x0080
let anar100Fd = 0x0100
let anarPause = 0x0400
let anarAsmDir = 0x0800
let gbcr1000Fd = 0x0200
let gbcr1000Hd = 0x0100
let gbsrLp1000Fd = 0x0800
let gbsrRemoteRxOk = 0x1000
let gbsrLocalRxOk = 0x2000
let mmdAn = 7
let mmdAnMgbtCtrl = 0x20            // 7.32 MULTI-GBT AN control
let mmdAnMgbtStat = 0x21            // 7.33 MULTI-GBT AN status
let mmdAnEeeAdv = 0x3C              // 7.60
let mmdAnEeeLpAdv = 0x3D            // 7.61
let mmdAnEeeAdv2 = 0x3E             // 7.62
let mmdAnEeeLpAdv2 = 0x3F           // 7.63
let mgbtCtrl2500Fd = 0x0080
let mgbtStatLp2500 = 0x0020
let mmdCtrlFuncData = 0x4000
