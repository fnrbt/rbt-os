[<AutoOpen>]
module Rtl8125Regs

// ============================================================================
// Realtek RTL8168H/8111H (Linux `r8169`, RTL_GIGA_MAC_VER_46, XID 0x541)
// and RTL8125B 2.5GbE (RTL_GIGA_MAC_VER_63, XID 0x641)
// register definitions shared by
//   * the fsc OS NIC driver (drivers/network/rtl8125.fs, compiled by fsc), and
//   * the .NET emulated RTL8125B (models/nic/rtl8125/Core).
//
// Source of truth: Linux drivers/net/ethernet/realtek/{r8169_main.c,
// r8169_phy_config.c, r8169_firmware.c} and drivers/net/phy/realtek/
// realtek_main.c (v7.0, matching the 7.0.0-48 guest kernel), plus the
// rtl8125b-2.fw firmware actions.
//
// BARs (as on real boards): BAR0 = 256 bytes of I/O ports (the first 256
// register bytes), BAR2 = 64-bit 64 KiB MMIO (all registers), BAR4 = 64-bit
// 16 KiB MSI-X table (0x000) + PBA (0x800).
//
// ---- Rules for this file (it must compile under fsc AND .NET) -------------
//  * Only `let` constants and tiny arithmetic functions.  No structs here.
//  * No literal >= 0x80000000: fsc would sign-extend it.  Bit 31 is exposed
//    as a bit NUMBER (xxxBit = 31).
// ============================================================================

// ----------------------------------------------------------------------------
// PCI identity
// ----------------------------------------------------------------------------
let rtlPciVendor = 0x10EC
let rtlDev8168 = 0x8168
let rtlRev8168H = 0x15
let rtlXid8168H = 0x541
let rtlXid8168M = 0x6C0             // same Linux MAC version as H
let rtlMmioSize8168 = 0x1000
let rtlMsixVectors8168 = 4
let rtlDev8125 = 0x8125
let rtlDevE3000 = 0x3000           // Killer E3000; require 8125B XID, not just PCI ID
let rtlRev8125B = 0x05
let rtlPciClassEthernet = 0x020000
let rtlBarIo = 0                    // I/O BAR index
let rtlBarMmio = 2                  // 64-bit MMIO BAR index (registers)
let rtlBarMsix = 4                  // 64-bit MMIO BAR index (MSI-X)
let rtlIoSize = 0x100
let rtlMmioSize = 0x10000
let rtlMsixBarSize = 0x4000
let rtlMsixTableOff = 0x000
let rtlMsixPbaOff = 0x800
let rtlMsixVectors = 32
let rtlXid8125B = 0x641             // (TxConfig >> 20) & 0xFCF

// ----------------------------------------------------------------------------
// MAC registers (byte offsets into BAR2; widths in the comments)
// ----------------------------------------------------------------------------
let rtlMac0 = 0x00                  // 32: IDR0-3 (write needs Cfg9346 unlocked)
let rtlMac4 = 0x04                  // 32: IDR4-5
let rtlMar0 = 0x08                  // 2x32: multicast hash
let rtlCounterAddrLow = 0x10        // 32: tally dump address | command
let rtlCounterAddrHigh = 0x14       // 32
let rtlLedSel0 = 0x18               // 16
let rtlTxDescStartLow = 0x20        // 32: normal-priority TX ring (256-byte aligned)
let rtlTxDescStartHigh = 0x24       // 32
let rtlIntCfg0 = 0x34               // 8
let rtlChipCmd = 0x37               // 8
let rtlTxPoll8168 = 0x38            // 8: NPQ = normal-priority queue
let rtlNpq = 0x40
let rtlIntrMask8168 = 0x3C          // 16
let rtlIntrStatus8168 = 0x3E        // 16, write 1 to clear
let rtlMaxTxPacketSize = 0xEC       // 8 (8168)
let rtlIntrMask = 0x38              // 32 (8125)
let rtlIntrStatus = 0x3C            // 32 (8125), write 1 to clear
let rtlTxConfig = 0x40              // 32
let rtlRxConfig = 0x44              // 32
let rtlCfg9346 = 0x50               // 8
let rtlConfig0 = 0x51
let rtlConfig1 = 0x52
let rtlConfig2 = 0x53
let rtlConfig3 = 0x54
let rtlConfig4 = 0x55
let rtlConfig5 = 0x56
let rtlPhyAr = 0x60                 // 32: legacy MDIO (unused on 8125)
let rtlCsiDr = 0x64                 // 32
let rtlCsiAr = 0x68                 // 32
let rtlPhyStatus = 0x6C             // 8/16
let rtlPmch = 0x6F                  // 8
let rtlEriDr = 0x70                 // 32
let rtlEriAr = 0x74                 // 32
let rtlIntCfg1 = 0x7A               // 16
let rtlEphyAr = 0x80                // 32
let rtlLedSel2 = 0x84               // 16
let rtlLedSel1 = 0x86               // 16
let rtlTxPoll = 0x90                // 16 (8125): bit 0 = normal queue doorbell
let rtlLedSel3 = 0x96               // 16
let rtlOcpDr = 0xB0                 // 32: MAC OCP access (immediate)
let rtlGphyOcp = 0xB8               // 32: PHY OCP access (flag bit 31)
let rtlMcu = 0xD3                   // 8
let rtlRxMaxSize = 0xDA             // 16
let rtlCPlusCmd = 0xE0              // 16
let rtlIntrMitigate = 0xE2          // 16
let rtlRxDescAddrLow = 0xE4         // 32 (256-byte aligned)
let rtlRxDescAddrHigh = 0xE8        // 32
let rtlEfuseAr = 0xDC               // 32
let rtlMisc = 0xF0                  // 32
let rtlMac0Bkp = 0x19E0             // 6 bytes, read-only: MAC from eFuse
let rtlRssCtrl = 0x4500             // 32
let rtlQNumCtrl = 0x4800            // 16
let rtlEeeTxIdleTimer = 0x6048      // 16
let rtlIntMitigateBase = 0x0A00     // 0xA00..0xA7F per-queue moderation (8125B)

// ChipCmd
let chipCmdStopReq = 0x80
let chipCmdReset = 0x10
let chipCmdRxEnb = 0x08
let chipCmdTxEnb = 0x04
let chipCmdRxBufEmpty = 0x01
// Cfg9346
let cfg9346Unlock = 0xC0
// Config bits
let config2PmeSignal = 0x20
let config2ClkReqEn = 0x80
let config3MagicPacket = 0x20
let config3LinkUp = 0x10
let config3RdyToL23 = 0x02
let config5Bwf = 0x40
let config5Mwf = 0x20
let config5Uwf = 0x10
let config5LanWake = 0x02
let config5AspmEn = 0x01
// Interrupt status / mask bits (8125: 32-bit registers, same low bits)
let intSysErr = 0x8000
let intPcsTimeout = 0x4000
let intSwInt = 0x0100
let intTxDescUnavail = 0x0080
let intRxFifoOver = 0x0040
let intLinkChg = 0x0020
let intRxDescUnavail = 0x0010       // "RxOverflow" in r8169
let intTxErr = 0x0008
let intTxOk = 0x0004
let intRxErr = 0x0002
let intRxOk = 0x0001
// RxConfig
let rxAcceptAllPhys = 0x01
let rxAcceptMyPhys = 0x02
let rxAcceptMulticast = 0x04
let rxAcceptBroadcast = 0x08
let rxAcceptRunt = 0x10
let rxAcceptErr = 0x20
let rxVlanInner8125 = 0x00400000
let rxVlanOuter8125 = 0x00800000
let rxFetchDflt8125 = 0x40000000    // 8 << 27
let rxCfg8168H = 0xC800             // RX128_INT_EN | RX_MULTI_EN | RX_EARLY_OFF
let rxDmaBurst = 0x0700
let rxPauseSlotOn = 0x0800
// TxConfig
let txCfgAutoFifo = 0x0080
let txCfgEmpty = 0x0800
let txCfgDmaShift = 8
let txCfgIfgShift = 24
// CPlusCmd
let cpRxVlan = 0x0040
let cpRxChkSum = 0x0020
let cpNormalMode = 0x2000
// PHYstatus
let phyStsFullDup = 0x01
let phyStsLink = 0x02
let phySts10 = 0x04
let phySts100 = 0x08
let phySts1000 = 0x10
let phyStsRxFlow = 0x20
let phyStsTxFlow = 0x40
let phySts2500 = 0x400
// MCU (0xD3)
let mcuNowIsOob = 0x80
let mcuTxEmpty = 0x20
let mcuRxEmpty = 0x10
let mcuLinkListRdy = 0x02
// MISC (0xF0)
let miscRxdvGatedEn = 0x00080000
// PMCH
let pmchD3ColdNoPllDown = 0x80
let pmchD3HotNoPllDown = 0x40
// Tally counter command bits (CounterAddrLow)
let counterReset = 0x01
let counterDump = 0x08
let counterBytes = 64               // classic layout
let counterBytesExt = 192           // with MAC OCP 0xEA84 bits 0|1 (8125)

// Indirect access registers
let ocpFlagBit = 31                 // GPHY_OCP / OCPDR / ERIAR / CSIAR / EPHYAR flag
let ocpRegShift = 15                // OCP address << 15 (address is even)
let ephyRegShift = 16
let csiByteEnable = 0xF000

// ----------------------------------------------------------------------------
// Descriptors (16 bytes: opts1, opts2, addr64), rings 256-byte aligned
// ----------------------------------------------------------------------------
let descSize = 16
let descOwnBit = 31
let descEor = 0x40000000
let descFirstFrag = 0x20000000
let descLastFrag = 0x10000000
// TX opts1
let txGtsenV4 = 0x04000000          // TD1_GTSENV4 (TSO IPv4)
let txGtsenV6 = 0x02000000          // TD1_GTSENV6 (TSO IPv6)
let txGttcphoShift = 18             // transport offset for TSO (7 bits)
let txGttcphoMask = 0x7F
let txLenMask = 0x3FFFF
// TX opts2
let txVlanTag = 0x00020000
let txMssShift = 18                 // 11 bits
let txMssMask = 0x7FF
let txTcphoShift = 18               // transport offset for checksum (10 bits)
let txTcphoMask = 0x3FF
let txIpv6Cs = 0x10000000
let txIpv4Cs = 0x20000000
let txTcpCs = 0x40000000
let txUdpCsBit = 31
// RX opts1
let rxBufSizeMask = 0x3FFF
let rxLenMask = 0x3FFF              // frame length incl. the 4-byte FCS
let rxMar = 0x08000000              // multicast
let rxPam = 0x04000000              // physical address matched
let rxBar = 0x02000000              // broadcast
let rxRwt = 0x00400000
let rxRes = 0x00200000
let rxRunt = 0x00100000
let rxCrc = 0x00080000
let rxPid1 = 0x00040000
let rxPid0 = 0x00020000
let rxIpFail = 0x00010000
let rxUdpFail = 0x00008000
let rxTcpFail = 0x00004000
// RX opts2
let rxVlanTagAvail = 0x00010000
let rxV4f = 0x40000000
let rxV6fBit = 31

// ----------------------------------------------------------------------------
// Internal PHY (RTL8221B core): OCP address space reached through GPHY_OCP.
// Clause-22 register r of page 0 lives at 0xA400 + 2*r; page p register r
// (r >= 0x10) at (p << 4) + 2*(r - 0x10).
// ----------------------------------------------------------------------------
let ocpStdPhyBase = 0xA400
let phyOcpBmcr = 0xA400
let phyOcpBmsr = 0xA402
let phyOcpId1 = 0xA404
let phyOcpId2 = 0xA406
let phyOcpAnar = 0xA408
let phyOcpAnlpar = 0xA40A
let phyOcpAner = 0xA40C
let phyOcpGbcr = 0xA412             // MII_CTRL1000
let phyOcpGbsr = 0xA414             // MII_STAT1000
let phyOcpMmdCtrl = 0xA41A          // reg 13: always reads 0 on internal PHYs
let phyOcpMmdData = 0xA41C          // reg 14
let phyOcpEstatus = 0xA41E
let phyOcpPhysr = 0xA434            // reg 0x1A: link/speed/duplex/master
let phyOcpParamAddr = 0xA436        // page 0xA43 reg 0x13
let phyOcpParamData = 0xA438        // page 0xA43 reg 0x14
let phyOcpEeeAble = 0xA5C4          // RTL_MDIO_PCS_EEE_ABLE
let phyOcpEeeAdv = 0xA5D0
let phyOcpEeeLpAble = 0xA5D2
let phyOcp10gbtCtrl = 0xA5D4
let phyOcp10gbtStat = 0xA5D6
let phyOcpPmaSpeed = 0xA616
let phyOcpTsAlarm = 0xA662
let phyOcpEeeLpAble2 = 0xA6D0
let phyOcpEeeAdv2 = 0xA6D4
let phyOcpEeeAble2 = 0xA6EC
let phyOcpTsSr = 0xB54C
let phyOcpPatchReady = 0xB800       // bit 6: MCU halted, patch RAM writable
let phyOcpPatchReq = 0xB820         // bit 4: patch request, bit 7: patch mode
let phyOcpPatchLock = 0xB82E
let phyOcpSramAddr = 0xB87C
let phyOcpSramData = 0xB87E
let phyOcpTsRr = 0xBD84
let phyPatchReadyBit = 0x0040
let phyPatchReqBit = 0x0010
let phyPatchKeyAddr = 0x8024
let phyPatchKey = 0x3701
let phyPatchVerAddr = 0x801E
let phyIdHi = 0x001C
let phyIdLo8168 = 0xC800            // generic FE-GE Realtek PHY
let phyIdLo = 0xC840                // Realtek internal NBASE-T PHY (RTL8221B core)
let physrLink = 0x0004
let physrDuplex = 0x0008
let physrMaster = 0x0800
let pmaSpeed2500 = 0x2000
let pmaSpeed1000 = 0x0010
let pmaSpeed100 = 0x0020
let pmaSpeed10 = 0x0040
let an10gbtAdv2500 = 0x0080
let an10gbtLp2500 = 0x0020
let an10gbtLocOk = 0x2000
let an10gbtRemOk = 0x1000
let an10gbtMaster = 0x4000

// MII bits used by both sides
let miiBmcrResetBit = 15
let miiBmcrLoopback = 0x4000
let miiBmcrSpeed100 = 0x2000
let miiBmcrAnEnable = 0x1000
let miiBmcrPowerDown = 0x0800
let miiBmcrIsolate = 0x0400
let miiBmcrAnRestart = 0x0200
let miiBmcrFullDuplex = 0x0100
let miiBmcrSpeed1000 = 0x0040
let miiBmsrLink = 0x0004
let miiBmsrAnComplete = 0x0020
let miiAnar10Hd = 0x0020
let miiAnar10Fd = 0x0040
let miiAnar100Hd = 0x0080
let miiAnar100Fd = 0x0100
let miiAnarPause = 0x0400
let miiAnarAsym = 0x0800
let miiGbcr1000Fd = 0x0200
let miiGbcr1000Hd = 0x0100
let miiGbcrPreferMaster = 0x0400
let miiGbcrAsMaster = 0x0800
let miiGbcrForceRole = 0x1000
let miiGbsr1000Fd = 0x0800
let miiGbsrLocalOk = 0x2000
let miiGbsrRemoteOk = 0x1000
let miiGbsrMaster = 0x4000
