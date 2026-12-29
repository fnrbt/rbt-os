#load "../models/rtw89/Core/Rtw89Regs.fs"
#load "../models/rtw89/Core/Rtw89Pci.fs"
#load "../models/rtw89/Core/Rtw89Mac.fs"
#load "../models/rtw89/Core/Rtw89Fw.fs"
#load "../models/rtw89/Core/Rtw89Device.fs"
#load "../drivers/network/rtw89.fs"

open System
open FakeRtw89

let mutable passed = 0
let mutable failed = 0

let check (name: string) (cond: bool) (detail: string) =
    if cond then
        passed <- passed + 1
        printfn "PASS %s" name
    else
        failed <- failed + 1
        eprintfn "FAIL %s: %s" name detail

let checkEq<'T when 'T : equality> (name: string) (actual: 'T) (expected: 'T) =
    check name (actual = expected) (sprintf "expected %A, got %A" expected actual)

/// Real guest-physical RAM backing store connected to Rtw89Device DMA and drivers/network/rtw89.fs DMA callbacks.
type GuestRam(size: int) =
    let ram = Array.zeroCreate<byte> size
    let mutable irqLine = false
    let mutable irqEdges = 0

    member _.IrqLine = irqLine
    member _.IrqEdges = irqEdges

    member _.ReadPhys(addr: uint64, dst: byte[], offset: int, len: int) : bool =
        if len < 0 || offset < 0 || offset + len > dst.Length then false
        elif addr + uint64 len > uint64 ram.Length then false
        else
            Array.blit ram (int addr) dst offset len
            true

    member _.WritePhys(addr: uint64, src: byte[], offset: int, len: int) : bool =
        if len < 0 || offset < 0 || offset + len > src.Length then false
        elif addr + uint64 len > uint64 ram.Length then false
        else
            Array.blit src offset ram (int addr) len
            true

    interface IRtw89Dma with
        member this.ReadPhys(addr, dst, offset, len) = this.ReadPhys(addr, dst, offset, len)
        member this.WritePhys(addr, src, offset, len) = this.WritePhys(addr, src, offset, len)
        member _.RaiseIrq(asserted) =
            irqLine <- asserted
            irqEdges <- irqEdges + 1

// Physical DMA layout inside 1 MiB guest RAM.
let ACH0_DESA = 0x01000UL
let CH12_DESA = 0x02000UL
let RXQ_DESA  = 0x03000UL
let RPQ_DESA  = 0x04000UL
let ACH0_BUFS = 0x10000UL
let CH12_BUFS = 0x20000UL
let RXQ_BUFS  = 0x40000UL
let RPQ_BUFS  = 0x60000UL
let RING_LEN  = 8
let SLOT_SIZE = 2048

let makeBus (dev: Rtw89Device) : Rtw89.Rtw89Bus =
    { Read32 = fun off ->
          let b = Array.zeroCreate<byte> 4
          dev.BarRead(uint64 off, b, 4)
          Rtw89.rdU32 b 0
      Write32 = fun off v ->
          let b = Array.zeroCreate<byte> 4
          Rtw89.wrU32 b 0 v
          dev.BarWrite(uint64 off, b, 4)
      Read16 = fun off ->
          let b = Array.zeroCreate<byte> 2
          dev.BarRead(uint64 off, b, 2)
          Rtw89.rdU16 b 0
      Write16 = fun off v ->
          let b = Array.zeroCreate<byte> 2
          Rtw89.wrU16 b 0 v
          dev.BarWrite(uint64 off, b, 2) }

let makeDmaOps (ram: GuestRam) : Rtw89.Rtw89DmaOps =
    { ReadPhys = fun addr dst off len -> ram.ReadPhys(addr, dst, off, len)
      WritePhys = fun addr src off len -> ram.WritePhys(addr, src, off, len) }

let makePciOps (dev: Rtw89Device) : Rtw89.Rtw89PciOps =
    { Read16 = fun off -> uint16 (dev.Pci.Read(off, 2))
      Write16 = fun off v -> dev.Pci.Write(off, 2, uint32 v)
      Read32 = fun off -> dev.Pci.Read(off, 4) }

/// Constructs minimal IEEE 802.11 management/data frames with realistic headers.
let make80211Beacon (bssid: byte[]) (ssid: string) (seqNum: int) : byte[] =
    let ssidBytes = System.Text.Encoding.ASCII.GetBytes ssid
    let buf = Array.zeroCreate<byte> (24 + 12 + 2 + ssidBytes.Length)
    // Frame Control: type=Mgmt(0), subtype=Beacon(8) -> 0x0080
    buf.[0] <- 0x80uy; buf.[1] <- 0x00uy
    // DA = broadcast, SA = bssid, BSSID = bssid
    for i in 0 .. 5 do buf.[4 + i] <- 0xFFuy
    Array.blit bssid 0 buf 10 6
    Array.blit bssid 0 buf 16 6
    Rtw89.wrU16 buf 22 (uint16 (seqNum <<< 4))
    // Fixed params: timestamp(8) + beacon interval 100 TU(2) + cap info(2)
    Rtw89.wrU16 buf 32 100us
    Rtw89.wrU16 buf 34 0x0401us
    // SSID IE (tag 0)
    buf.[36] <- 0x00uy
    buf.[37] <- byte ssidBytes.Length
    Array.blit ssidBytes 0 buf 38 ssidBytes.Length
    buf

let make80211Auth (da: byte[]) (sa: byte[]) (bssid: byte[]) (authSeq: uint16) (status: uint16) (seqNum: int) : byte[] =
    let buf = Array.zeroCreate<byte> (24 + 6)
    // Frame Control: type=Mgmt(0), subtype=Auth(11) -> 0x00B0
    buf.[0] <- 0xB0uy; buf.[1] <- 0x00uy
    Array.blit da 0 buf 4 6
    Array.blit sa 0 buf 10 6
    Array.blit bssid 0 buf 16 6
    Rtw89.wrU16 buf 22 (uint16 (seqNum <<< 4))
    Rtw89.wrU16 buf 24 0us      // Open System
    Rtw89.wrU16 buf 26 authSeq
    Rtw89.wrU16 buf 28 status
    buf

let make80211AssocReq (da: byte[]) (sa: byte[]) (bssid: byte[]) (ssid: string) (seqNum: int) : byte[] =
    let ssidBytes = System.Text.Encoding.ASCII.GetBytes ssid
    let buf = Array.zeroCreate<byte> (24 + 4 + 2 + ssidBytes.Length)
    // Frame Control: type=Mgmt(0), subtype=AssocReq(0) -> 0x0000
    buf.[0] <- 0x00uy; buf.[1] <- 0x00uy
    Array.blit da 0 buf 4 6
    Array.blit sa 0 buf 10 6
    Array.blit bssid 0 buf 16 6
    Rtw89.wrU16 buf 22 (uint16 (seqNum <<< 4))
    Rtw89.wrU16 buf 24 0x0401us // cap info
    Rtw89.wrU16 buf 26 10us     // listen interval
    buf.[28] <- 0x00uy
    buf.[29] <- byte ssidBytes.Length
    Array.blit ssidBytes 0 buf 30 ssidBytes.Length
    buf

let make80211AssocResp (da: byte[]) (sa: byte[]) (bssid: byte[]) (status: uint16) (aid: uint16) (seqNum: int) : byte[] =
    let buf = Array.zeroCreate<byte> (24 + 6)
    // Frame Control: type=Mgmt(0), subtype=AssocResp(1) -> 0x0010
    buf.[0] <- 0x10uy; buf.[1] <- 0x00uy
    Array.blit da 0 buf 4 6
    Array.blit sa 0 buf 10 6
    Array.blit bssid 0 buf 16 6
    Rtw89.wrU16 buf 22 (uint16 (seqNum <<< 4))
    Rtw89.wrU16 buf 24 0x0401us
    Rtw89.wrU16 buf 26 status
    Rtw89.wrU16 buf 28 (0xC000us ||| aid)
    buf

let make80211Data (toDs: bool) (a1: byte[]) (a2: byte[]) (a3: byte[]) (seqNum: int) (payload: byte[]) : byte[] =
    // 24B MAC header + 8B LLC/SNAP (IPv4 0x0800) + payload
    let buf = Array.zeroCreate<byte> (24 + 8 + payload.Length)
    buf.[0] <- 0x08uy // Data
    buf.[1] <- if toDs then 0x01uy else 0x02uy
    Array.blit a1 0 buf 4 6
    Array.blit a2 0 buf 10 6
    Array.blit a3 0 buf 16 6
    Rtw89.wrU16 buf 22 (uint16 (seqNum <<< 4))
    // LLC/SNAP header: AA AA 03 00 00 00 08 00
    buf.[24] <- 0xAAuy; buf.[25] <- 0xAAuy; buf.[26] <- 0x03uy
    buf.[30] <- 0x08uy; buf.[31] <- 0x00uy
    Array.blit payload 0 buf 32 payload.Length
    buf

let unwrapOk<'T> (name: string) (r: Rtw89.Rtw89Result<'T>) : 'T =
    match r with
    | Rtw89.Rtw89Ok v -> v
    | Rtw89.Rtw89Err e ->
        failwith (sprintf "%s returned unexpected error: %A" name e)

let initRings (st: Rtw89.Rtw89State) =
    unwrapOk "initAch0Ring" (Rtw89.initAch0Ring st ACH0_DESA ACH0_BUFS SLOT_SIZE RING_LEN)
    unwrapOk "initCh12Ring" (Rtw89.initCh12Ring st CH12_DESA CH12_BUFS SLOT_SIZE RING_LEN)
    unwrapOk "initRxqRing"  (Rtw89.initRxqRing  st RXQ_DESA  RXQ_BUFS  SLOT_SIZE RING_LEN)
    unwrapOk "initRpqRing"  (Rtw89.initRpqRing  st RPQ_DESA  RPQ_BUFS  SLOT_SIZE RING_LEN)
    Rtw89.enableDma st

let makeTestFirmware (version: uint16) =
    let sec0 = Array.init 192 (fun i -> byte ((i * 7 + 0x13) &&& 0xFF))
    let sec1 = Array.init 144 (fun i -> byte ((i * 11 + 0x5A) &&& 0xFF))
    let sections = [|
        (0x18E00000u, 1uy, sec0)
        (0x18E10000u, 2uy, sec1)
    |]
    Rtw89FwFormat.buildHeader (uint16 Rtw89Regs.RTW89_FW_CHIP_8852A) 1u version sections

// ----------------------------------------------------------------------------
// Build real device + real guest RAM + real drivers/network/rtw89.fs state
// ----------------------------------------------------------------------------
let ram = GuestRam(0x100000)
let dev = Rtw89Device(ram)
let st = Rtw89.createState (makeBus dev) (makeDmaOps ram)

// 1. PCI probe & enable (positive + fail-closed negatives + BAR2 sizing & caps)
let badVidPci : Rtw89.Rtw89PciOps =
    { Read16 = fun off -> if off = 0 then 0x8086us else 0x8852us
      Write16 = fun _ _ -> ()
      Read32 = fun _ -> 0x02800000u }
match Rtw89.probePci badVidPci with
| Rtw89.Rtw89Err (Rtw89.ErrBadVendor 0x8086us) -> check "pci_probe_rejects_bad_vendor" true ""
| other -> check "pci_probe_rejects_bad_vendor" false (sprintf "got %A" other)

let badDidPci : Rtw89.Rtw89PciOps =
    { Read16 = fun off -> if off = 0 then 0x10ECus else 0x1234us
      Write16 = fun _ _ -> ()
      Read32 = fun _ -> 0x02800000u }
match Rtw89.probePci badDidPci with
| Rtw89.Rtw89Err (Rtw89.ErrBadDevice 0x1234us) -> check "pci_probe_rejects_bad_device" true ""
| other -> check "pci_probe_rejects_bad_device" false (sprintf "got %A" other)

let badClsPci : Rtw89.Rtw89PciOps =
    { Read16 = fun off -> if off = 0 then 0x10ECus else 0x8852us
      Write16 = fun _ _ -> ()
      Read32 = fun _ -> 0x02000000u }
match Rtw89.probePci badClsPci with
| Rtw89.Rtw89Err (Rtw89.ErrBadClass 0x020000u) -> check "pci_probe_rejects_bad_class" true ""
| other -> check "pci_probe_rejects_bad_class" false (sprintf "got %A" other)

// BAR2 64-bit 1 MiB sizing probe and assignment
dev.Pci.Write(0x18, 4, 0xFFFFFFFFu)
dev.Pci.Write(0x1C, 4, 0xFFFFFFFFu)
checkEq "pci_bar2_size_mask_lo" (dev.Pci.Read(0x18, 4)) 0xFFF00004u
checkEq "pci_bar2_size_mask_hi" (dev.Pci.Read(0x1C, 4)) 0xFFFFFFFFu
dev.Pci.Write(0x18, 4, 0xFE200000u)
dev.Pci.Write(0x1C, 4, 0x00000000u)
checkEq "pci_bar2_assigned" dev.Pci.Bar2Address 0xFE200000UL

let cmdAfterProbe = unwrapOk "probePci" (Rtw89.probePci (makePciOps dev))
checkEq "pci_probe_enables_mem_bm" (cmdAfterProbe &&& 0x0006us) 0x0006us
check "pci_mem_enabled" dev.Pci.MemoryEnabled "MemoryEnabled should be true"
check "pci_bm_enabled" dev.Pci.BusMasterEnabled "BusMasterEnabled should be true"
checkEq "pci_cap_pm" (dev.Pci.Read(0x40, 2)) 0x5001u
checkEq "pci_cap_msi" (dev.Pci.Read(0x50, 2)) 0x7005u
checkEq "pci_cap_pcie" (dev.Pci.Read(0x70, 2)) 0xB010u
checkEq "pci_cap_msix" (dev.Pci.Read(0xB0, 2)) 0x0011u

// 2. Power-on sequence step-by-step
checkEq "power_initial_off" (Rtw89.readPowerState st.Bus) Rtw89.PoweredOff

let ps1 = unwrapOk "powerOnSys" (Rtw89.powerOnSys st)
checkEq "power_step1_sys" ps1 Rtw89.SysPowerReady
checkEq "mac_step1_sys" dev.Mac.State Rtw89MacState.SysPowerReady

let ps2 = unwrapOk "enableMac" (Rtw89.enableMac st)
checkEq "power_step2_mac" ps2 Rtw89.MacEnabled
checkEq "mac_step2_mac" dev.Mac.State Rtw89MacState.MacEnabled
checkEq "fw_bootrom_rdy_after_mac" (Rtw89.readFwdlStatus st.Bus) Rtw89.FWDL_STS_WCPU_FWDL_RDY

let ps3 = unwrapOk "enableDmac" (Rtw89.enableDmac st)
checkEq "power_step3_dmac" ps3 Rtw89.DmacEnabled
checkEq "mac_step3_dmac" dev.Mac.State Rtw89MacState.DmacEnabled

let ps4 = unwrapOk "enableCmac" (Rtw89.enableCmac st)
checkEq "power_step4_cmac" ps4 Rtw89.CmacEnabled
checkEq "mac_step4_cmac" dev.Mac.State Rtw89MacState.CmacEnabled

// Power off & full powerOn convenience helper
Rtw89.powerOff st
checkEq "power_after_off" dev.Mac.State Rtw89MacState.PoweredOff
let psFull = unwrapOk "powerOn" (Rtw89.powerOn st)
checkEq "power_full_cmac" psFull Rtw89.CmacEnabled
check "is_powered_on" (Rtw89.isPoweredOn st) "expected powered on"

// 3. EFUSE MAC address read
let defaultMac = unwrapOk "readMacAddress_default" (Rtw89.readMacAddress st)
checkEq "efuse_default_mac" defaultMac [| 0x02uy; 0xE0uy; 0x4Cuy; 0x88uy; 0x52uy; 0xAEuy |]

let customMac = [| 0x02uy; 0x11uy; 0x22uy; 0x33uy; 0x44uy; 0x55uy |]
dev.Mac.SetMacAddress customMac
let readCustomMac = unwrapOk "readMacAddress_custom" (Rtw89.readMacAddress st)
checkEq "efuse_custom_mac" readCustomMac customMac
checkEq "state_mac_cached" st.MacAddr customMac

// Invalid EFUSE MAC (all 0xFF) rejected cleanly
dev.Mac.SetMacAddress [| 0xFFuy; 0xFFuy; 0xFFuy; 0xFFuy; 0xFFuy; 0xFFuy |]
match Rtw89.readMacAddress st with
| Rtw89.Rtw89Err Rtw89.ErrInvalidMac -> check "efuse_invalid_mac_rejected" true ""
| other -> check "efuse_invalid_mac_rejected" false (sprintf "got %A" other)
dev.Mac.SetMacAddress customMac

// 3b. RFE type, autoload status, bank select and packed-block decoding
let expectErr (name: string) (want: Rtw89.Rtw89Error) (r: Rtw89.Rtw89Result<'T>) =
    match r with
    | Rtw89.Rtw89Err e -> checkEq name e want
    | Rtw89.Rtw89Ok v -> check name false (sprintf "expected %A, got %A" want v)

for rfe in [ 0x01uy; 0x21uy ] do
    dev.Mac.ProvisionEfuse(Rtw89Regs.EFUSE_LOG_RFE_TYPE, [| rfe |])
    let info = unwrapOk "readEfuseInfo" (Rtw89.readEfuseInfo st)
    checkEq (sprintf "efuse_rfe_type_%02x" rfe) (info.RfeType, st.RfeType) (rfe, rfe)
    checkEq (sprintf "efuse_mac_with_rfe_%02x" rfe) info.MacAddr customMac

dev.Mac.SetEfuseAutoload false
expectErr "efuse_autoload_failure_rejected" Rtw89.ErrEfuseAutoload (Rtw89.readEfuseInfo st)
dev.Mac.SetEfuseAutoload true

// The BT bank reads as erased, so this only works if the driver switches to WiFi,
// and it must leave the register's other fields alone.
dev.MmioWrite32(Rtw89Regs.R_AX_AUTOLOAD_CFG, 0x10000101u)
checkEq "efuse_mac_after_bt_bank" (unwrapOk "readMacAddress_bt_bank" (Rtw89.readMacAddress st)) customMac
checkEq "efuse_bank_switch_keeps_other_bits" (dev.MmioRead32 Rtw89Regs.R_AX_AUTOLOAD_CFG) 0x10000001u

// A removed card reads all-ones, so the bank never reads back as WiFi.
let removedBus = { st.Bus with Read32 = (fun _ -> 0xFFFFFFFFu); Read16 = (fun _ -> 0xFFFFus) }
expectErr "efuse_removed_card_rejected" Rtw89.ErrEfuseBank (Rtw89.readPhysicalEfuse removedBus)

// OTP that never becomes ready: the same device with B_AX_EF_RDY masked off.
let notReadyBus =
    { st.Bus with
        Read32 = fun off ->
            let v = st.Bus.Read32 off
            if off = Rtw89.R_AX_EFUSE_CTRL then v &&& ~~~Rtw89.B_AX_EF_RDY else v }
expectErr "efuse_not_ready_times_out" (Rtw89.ErrEfuseTimeout 0) (Rtw89.readPhysicalEfuse notReadyBus)

/// A second device whose OTP can be damaged, with memory decoding enabled.
let newEfuseDevice () =
    let d = Rtw89Device(ram)
    unwrapOk "efuse_dev_probe" (Rtw89.probePci (makePciOps d)) |> ignore
    d, Rtw89.createState (makeBus d) (makeDmaOps ram)

let readLogical (s: Rtw89.Rtw89State) =
    match Rtw89.readPhysicalEfuse s.Bus with
    | Rtw89.Rtw89Ok phy -> Rtw89.decodeEfuse phy
    | Rtw89.Rtw89Err e -> Rtw89.Rtw89Err e

/// Burns a physical OTP byte through R_AX_EFUSE_CTRL write mode.
let burn (d: Rtw89Device) (addr: int) (v: byte) =
    d.MmioWrite32(Rtw89Regs.R_AX_EFUSE_CTRL, 0x40000000u ||| (uint32 addr <<< 16) ||| uint32 v)

let dense blocks = Array.init (blocks * 8) (fun i -> byte (i * 7 % 251))

// Sparse words, including the last logical block.
let sparseDev, sparseSt = newEfuseDevice ()
sparseDev.Mac.ProvisionEfuse(0, Array.init 256 (fun i -> if (i / 2) % 3 = 0 then byte (i % 251) else 0xFFuy))
sparseDev.Mac.ProvisionEfuse(1534, [| 0x12uy; 0x34uy |])
checkEq "efuse_sparse_map_exact" (unwrapOk "sparse" (readLogical sparseSt)) sparseDev.Mac.LogicalEfuse

// 120 full blocks (10 bytes each) plus the MAC block (8 bytes) fill OTP bytes 4..1211 exactly.
let fullDev, fullSt = newEfuseDevice ()
fullDev.Mac.ProvisionEfuse(0, dense 120)
checkEq "efuse_full_otp_exact" (unwrapOk "full" (readLogical fullSt)) fullDev.Mac.LogicalEfuse

// 119 full blocks, one 3-word block and the MAC block end at byte 1210. A header burned
// there leaves no room for its data.
let truncDev, truncSt = newEfuseDevice ()
truncDev.Mac.ProvisionEfuse(0, dense 119)
truncDev.Mac.ProvisionEfuse(119 * 8, [| 1uy; 2uy; 3uy; 4uy; 5uy; 6uy |])
checkEq "efuse_near_full_exact" (unwrapOk "near_full" (readLogical truncSt)) truncDev.Mac.LogicalEfuse
burn truncDev 1210 0x30uy
burn truncDev 1211 0x0Euy
expectErr "efuse_truncated_block_rejected" (Rtw89.ErrEfuseCorrupt 1212) (Rtw89.readEfuseInfo truncSt)

// Block index 0xC0 is the first one past the 1536-byte logical map.
let rangeDev, rangeSt = newEfuseDevice ()
let imageEnd = 4 + (Rtw89Efuse.encode rangeDev.Mac.LogicalEfuse).Length
burn rangeDev imageEnd 0x3Cuy
burn rangeDev (imageEnd + 1) 0x0Euy
expectErr "efuse_block_out_of_range_rejected" (Rtw89.ErrEfuseCorrupt (imageEnd + 2)) (Rtw89.readEfuseInfo rangeSt)
check "efuse_failure_leaves_state_uncached" (not rangeSt.HasMacAddr && rangeSt.RfeType = 0xFFuy) "MAC/RFE cached from corrupt EFUSE"

// 4. Ring initialization & interrupts
initRings st
let mask00 =
    Rtw89.B_AX_RXDMA_INT_EN
    ||| Rtw89.B_AX_RPQDMA_INT_EN
    ||| Rtw89.B_AX_TXDMA_CH0_INT_EN
    ||| Rtw89.B_AX_TXDMA_CH12_INT_EN
    ||| Rtw89.B_AX_C2HREG_INT_EN
let mask01 =
    Rtw89.B_AX_TXDMA_ERR_INT_EN
    ||| Rtw89.B_AX_FWDL_ERR_INT_EN
    ||| Rtw89.B_AX_H2CREG_ACK_INT_EN
Rtw89.enableInterrupts st mask00 mask01
checkEq "ring_ach0_num" (int dev.Ach0Ring.Num) RING_LEN
checkEq "ring_ch12_num" (int dev.Ch12Ring.Num) RING_LEN
checkEq "ring_rxq_num"  (int dev.RxqRing.Num)  RING_LEN
checkEq "ring_rpq_num"  (int dev.RpqRing.Num)  RING_LEN
checkEq "ring_ach0_desa" dev.Ach0Ring.Desa ACH0_DESA
checkEq "ring_ch12_desa" dev.Ch12Ring.Desa CH12_DESA
checkEq "ring_rxq_desa"  dev.RxqRing.Desa  RXQ_DESA
checkEq "ring_rpq_desa"  dev.RpqRing.Desa  RPQ_DESA

// 5. CH12 FWCMD firmware download (bad CRC rejected, valid multi-chunk accepted)
let fwHdr, fwPayload = makeTestFirmware 0x0123us
let badPayload = Array.copy fwPayload
badPayload.[5] <- badPayload.[5] ^^^ 0xFFuy
match Rtw89.downloadFirmware st fwHdr badPayload 64 with
| Rtw89.Rtw89Err (Rtw89.ErrFwdlFailed sts) ->
    checkEq "fwdl_bad_crc_status" sts Rtw89.FWDL_STS_CHECKSUM_FAIL
| other ->
    check "fwdl_bad_crc_status" false (sprintf "expected ErrFwdlFailed, got %A" other)

let hisr01Err = Rtw89.readAndClearHisr01 st
check "fwdl_bad_crc_raises_int" ((hisr01Err &&& Rtw89.B_AX_FWDL_ERR_INT_EN) <> 0u) (sprintf "hisr01=0x%x" hisr01Err)
let ch12ReapedBad = unwrapOk "reapCh12_bad_fw" (Rtw89.reapCh12Completions st)
checkEq "ch12_reaped_bad_fw_chunks" ch12ReapedBad 7

// Download valid firmware split into 64-byte CH12 chunks (1 header + 6 payload chunks)
unwrapOk "downloadFirmware_valid" (Rtw89.downloadFirmware st fwHdr fwPayload 64)
check "fw_is_ready" dev.Fw.IsReady "WCPU should be ready"
checkEq "fw_version" dev.Fw.FwVersion 0x0123us
check "h2c_path_ready" (Rtw89.isH2cPathReady st.Bus) "H2C_PATH_RDY should be set"
let ch12ReapedFw = unwrapOk "reapCh12_fw" (Rtw89.reapCh12Completions st)
checkEq "ch12_reaped_fw_chunks" ch12ReapedFw 7
checkEq "fw_chunk_count" dev.Fw.ChunkCount 6

// 6. H2C/C2H ring round-trips (CH12 -> WCPU -> RPQ)
let echoPayload = [| 0xDEuy; 0xADuy; 0xBEuy; 0xEFuy; 0x42uy; 0x99uy |]
let echoSeq = unwrapOk "h2c_echo" (Rtw89.sendH2cCmd st Rtw89.RTW89_H2C_CAT_MAC Rtw89.RTW89_MAC_CLASS_CFG Rtw89.RTW89_MAC_FUNC_ECHO echoPayload)
check "irq_asserted_on_c2h" ram.IrqLine "IRQ line should be asserted after C2H"
let hisr00C2h = Rtw89.readAndClearHisr00 st
check "hisr00_ch12_and_rpq" (((hisr00C2h &&& Rtw89.B_AX_TXDMA_CH12_INT_EN) <> 0u) && ((hisr00C2h &&& Rtw89.B_AX_RPQDMA_INT_EN) <> 0u)) (sprintf "hisr00=0x%x" hisr00C2h)
check "irq_deasserted_after_w1c" (not ram.IrqLine) "IRQ line should drop after W1C"
let c2hEcho = unwrapOk "reapC2h_echo" (Rtw89.reapC2h st)
match c2hEcho with
| Some pkt ->
    checkEq "c2h_echo_seq" pkt.Seq echoSeq
    checkEq "c2h_echo_func" pkt.Func Rtw89.RTW89_MAC_FUNC_ECHO
    checkEq "c2h_echo_payload" pkt.Payload echoPayload
| None -> check "c2h_echo_present" false "expected C2H echo packet"

// FW_INFO H2C/C2H
let infoSeq = unwrapOk "h2c_fw_info" (Rtw89.sendH2cCmd st Rtw89.RTW89_H2C_CAT_MAC Rtw89.RTW89_MAC_CLASS_CFG Rtw89.RTW89_MAC_FUNC_FW_INFO [||])
match unwrapOk "reapC2h_fw_info" (Rtw89.reapC2h st) with
| Some pkt ->
    checkEq "c2h_info_seq" pkt.Seq infoSeq
    checkEq "c2h_info_did" (Rtw89.rdU16 pkt.Payload 0) 0x8852us
    checkEq "c2h_info_fwver" (Rtw89.rdU16 pkt.Payload 2) 0x0123us
| None -> check "c2h_info_present" false "expected FW_INFO C2H packet"

// SET_CHANNEL H2C/C2H
let chSeq = unwrapOk "h2c_set_channel" (Rtw89.sendH2cCmd st Rtw89.RTW89_H2C_CAT_MAC Rtw89.RTW89_MAC_CLASS_CFG Rtw89.RTW89_MAC_FUNC_SET_CHANNEL [| 36uy; 2uy |])
match unwrapOk "reapC2h_set_channel" (Rtw89.reapC2h st) with
| Some pkt ->
    checkEq "c2h_setch_class" pkt.Class Rtw89.RTW89_MAC_CLASS_FW_ACK
    checkEq "c2h_setch_seq" pkt.Seq chSeq
    checkEq "fw_current_channel" dev.Fw.CurrentChannel 36
    checkEq "fw_current_bw" dev.Fw.CurrentBandwidth 2
| None -> check "c2h_setch_present" false "expected SET_CHANNEL ACK"

// SCAN & PS_MODE H2C/C2H events + RPQ wraparound (10 commands over 8-entry CH12/RPQ rings)
let scanSeq = unwrapOk "h2c_scan" (Rtw89.sendH2cCmd st Rtw89.RTW89_H2C_CAT_MAC Rtw89.RTW89_MAC_CLASS_CFG Rtw89.RTW89_MAC_FUNC_SCAN [| 11uy |])
match unwrapOk "reapC2h_scan" (Rtw89.reapC2h st) with
| Some pkt ->
    checkEq "c2h_scan_class" pkt.Class Rtw89.RTW89_MAC_CLASS_FW_ACK
    checkEq "c2h_scan_seq" pkt.Seq scanSeq
    checkEq "c2h_scan_ch_count" pkt.Payload.[1] 11uy
| None -> check "c2h_scan_present" false "expected SCAN ACK"

let psSeq = unwrapOk "h2c_ps_mode" (Rtw89.sendH2cCmd st Rtw89.RTW89_H2C_CAT_MAC Rtw89.RTW89_MAC_CLASS_CFG Rtw89.RTW89_MAC_FUNC_PS_MODE [| 2uy |])
match unwrapOk "reapC2h_ps_mode" (Rtw89.reapC2h st) with
| Some pkt ->
    checkEq "c2h_ps_class" pkt.Class Rtw89.RTW89_MAC_CLASS_FW_ACK
    checkEq "c2h_ps_seq" pkt.Seq psSeq
    checkEq "fw_ps_mode" dev.Fw.PsMode 2
| None -> check "c2h_ps_present" false "expected PS_MODE ACK"

let mutable h2cWrapOk = true
for i in 0 .. 9 do
    let pat = [| byte i; byte (i ^^^ 0x5A); 0xE1uy |]
    let sq = unwrapOk (sprintf "h2c_wrap_%d" i) (Rtw89.sendH2cCmd st Rtw89.RTW89_H2C_CAT_MAC Rtw89.RTW89_MAC_CLASS_CFG Rtw89.RTW89_MAC_FUNC_ECHO pat)
    unwrapOk (sprintf "reapCh12_wrap_%d" i) (Rtw89.reapCh12Completions st) |> ignore
    match unwrapOk (sprintf "reapC2h_wrap_%d" i) (Rtw89.reapC2h st) with
    | Some pkt when pkt.Seq = sq && pkt.Payload = pat -> ()
    | _ -> h2cWrapOk <- false
check "h2c_c2h_10_cmd_ring_wraparound" h2cWrapOk "H2C/C2H wraparound mismatch"

// 7. H2C/C2H register mailbox round-trip
Rtw89.readAndClearHisr00 st |> ignore
Rtw89.readAndClearHisr01 st |> ignore
Rtw89.writeH2cMailbox st 0x00010203u 0x11223344u 0x55667788u 0xAABBCCDDu
match Rtw89.readC2hMailbox st with
| Some (r0, r1, r2, r3) ->
    checkEq "mbox_r0" r0 0x80010203u
    checkEq "mbox_r1" r1 0x11223344u
    checkEq "mbox_r2" r2 0x55667788u
    checkEq "mbox_r3" r3 0xAABBCCDDu
| None -> check "mbox_reply_present" false "expected C2H mailbox reply"
checkEq "mbox_cleared_after_read" (Rtw89.readC2hMailbox st) None
let mboxHisr00 = Rtw89.readAndClearHisr00 st
let mboxHisr01 = Rtw89.readAndClearHisr01 st
check "mbox_c2hreg_int" ((mboxHisr00 &&& Rtw89.B_AX_C2HREG_INT_EN) <> 0u) (sprintf "hisr00=0x%x" mboxHisr00)
check "mbox_h2creg_ack_int" ((mboxHisr01 &&& Rtw89.B_AX_H2CREG_ACK_INT_EN) <> 0u) (sprintf "hisr01=0x%x" mboxHisr01)

// 8. Data TX/RX BD ring wrap-around & loopback (20 frames over 8-entry rings)
dev.LoopbackEnabled <- true
let mutable allLoopbackOk = true
for i in 0 .. 19 do
    let len = 64 + i * 17
    let txFrame = Array.init len (fun j -> byte ((i * 31 + j * 13 + 7) &&& 0xFF))
    unwrapOk (sprintf "submitTx_%d" i) (Rtw89.submitTxFrame st txFrame) |> ignore
    let reapedTx = unwrapOk (sprintf "reapTx_%d" i) (Rtw89.reapTxCompletions st)
    if reapedTx <> 1 then allLoopbackOk <- false
    match unwrapOk (sprintf "reapRx_%d" i) (Rtw89.reapRxFrame st) with
    | Some rxFrame ->
        if rxFrame <> txFrame then allLoopbackOk <- false
    | None -> allLoopbackOk <- false

check "tx_rx_20_frames_loopback_wraparound" allLoopbackOk "one or more loopback frames mismatched"
checkEq "tx_submitted_count" st.TxSubmitted 20
checkEq "tx_completed_count" st.TxCompleted 20
checkEq "rx_received_count" st.RxReceived 20
checkEq "dev_tx_count" dev.TxFramesCount 20
checkEq "dev_rx_count" dev.RxFramesCount 20
checkEq "dev_dropped_rx" dev.DroppedRxCount 0
checkEq "dev_dma_errors" dev.DmaErrorCount 0
checkEq "rxq_empty_returns_none" (unwrapOk "reapRx_empty" (Rtw89.reapRxFrame st)) None

// External RX injection test
let extRx = Array.init 96 (fun i -> byte (0xA0 + (i &&& 0x3F)))
check "inject_rx_ok" (dev.InjectRxFrame extRx) "InjectRxFrame failed"
match unwrapOk "reapRx_external" (Rtw89.reapRxFrame st) with
| Some got -> checkEq "external_rx_payload" got extRx
| None -> check "external_rx_payload" false "expected injected frame"

// 8b. IEEE 802.11 management & data frame exchange (beacon / auth / assoc / data)
dev.LoopbackEnabled <- false
let txCaptured = System.Collections.Generic.List<byte[]>()
dev.SetTxFrameHook(fun f -> txCaptured.Add f)
let apBssid = [| 0x02uy; 0xF5uy; 0xC0uy; 0x00uy; 0x00uy; 0x01uy |]

let beacon = make80211Beacon apBssid "rbt-rtw89" 1
check "rx_inject_beacon" (dev.InjectRxFrame beacon) "beacon inject failed"
match unwrapOk "reap_beacon" (Rtw89.reapRxFrame st) with
| Some got ->
    checkEq "beacon_exact" got beacon
    checkEq "beacon_fc" (Rtw89.rdU16 got 0) 0x0080us
| None -> check "beacon_exact" false "expected beacon"

let authReq = make80211Auth apBssid customMac apBssid 1us 0us 2
unwrapOk "tx_auth_req" (Rtw89.submitTxFrame st authReq) |> ignore
checkEq "tx_auth_reaped" (unwrapOk "reap_tx_auth" (Rtw89.reapTxCompletions st)) 1
let authResp = make80211Auth customMac apBssid apBssid 2us 0us 3
check "rx_inject_auth_resp" (dev.InjectRxFrame authResp) "auth resp inject failed"
match unwrapOk "reap_auth_resp" (Rtw89.reapRxFrame st) with
| Some got ->
    checkEq "auth_resp_exact" got authResp
    checkEq "auth_resp_status_ok" (Rtw89.rdU16 got 28) 0us
| None -> check "auth_resp_exact" false "expected auth resp"

let assocReq = make80211AssocReq apBssid customMac apBssid "rbt-rtw89" 4
unwrapOk "tx_assoc_req" (Rtw89.submitTxFrame st assocReq) |> ignore
checkEq "tx_assoc_reaped" (unwrapOk "reap_tx_assoc" (Rtw89.reapTxCompletions st)) 1
let assocResp = make80211AssocResp customMac apBssid apBssid 0us 7us 5
check "rx_inject_assoc_resp" (dev.InjectRxFrame assocResp) "assoc resp inject failed"
match unwrapOk "reap_assoc_resp" (Rtw89.reapRxFrame st) with
| Some got ->
    checkEq "assoc_resp_exact" got assocResp
    checkEq "assoc_resp_aid" (Rtw89.rdU16 got 28 &&& 0x3FFFus) 7us
| None -> check "assoc_resp_exact" false "expected assoc resp"

let txDataPayload = [| 0x45uy; 0x00uy; 0x00uy; 0x20uy; 0xDEuy; 0xADuy; 0xBEuy; 0xEFuy |]
let txData = make80211Data true apBssid customMac apBssid 6 txDataPayload
unwrapOk "tx_data" (Rtw89.submitTxFrame st txData) |> ignore
checkEq "tx_data_reaped" (unwrapOk "reap_tx_data" (Rtw89.reapTxCompletions st)) 1
let rxDataPayload = [| 0x45uy; 0x00uy; 0x00uy; 0x20uy; 0xCAuy; 0xFEuy; 0xBAuy; 0xBEuy |]
let rxData = make80211Data false customMac apBssid apBssid 7 rxDataPayload
check "rx_inject_data" (dev.InjectRxFrame rxData) "data inject failed"
match unwrapOk "reap_data" (Rtw89.reapRxFrame st) with
| Some got ->
    checkEq "rx_data_exact" got rxData
    checkEq "rx_data_fc_fromds" (Rtw89.rdU16 got 0) 0x0208us
| None -> check "rx_data_exact" false "expected data frame"

checkEq "tx_hook_count_80211" txCaptured.Count 3
checkEq "tx_hook_auth_exact" txCaptured.[0] authReq
checkEq "tx_hook_assoc_exact" txCaptured.[1] assocReq
checkEq "tx_hook_data_exact" txCaptured.[2] txData

// 8c. Dropped RX (RDU) accounting and ring drain recovery
Rtw89.readAndClearHisr00 st |> ignore
let droppedBefore = dev.DroppedRxCount
let mutable filled = 0
while dev.InjectRxFrame (make80211Beacon apBssid "flood" filled) && filled < 16 do
    filled <- filled + 1
checkEq "rdu_filled_capacity_minus_2" filled (RING_LEN - 2)
check "rdu_dropped_incremented" (dev.DroppedRxCount = droppedBefore + 1) (sprintf "before=%d after=%d" droppedBefore dev.DroppedRxCount)
let rduHisr = Rtw89.readAndClearHisr00 st
check "rdu_hisr_bit_set" ((rduHisr &&& Rtw89.B_AX_RDU_INT_EN) <> 0u) (sprintf "hisr00=0x%x" rduHisr)
let mutable drained = 0
let mutable drainMore = true
while drainMore do
    match unwrapOk "drain_rdu" (Rtw89.reapRxFrame st) with
    | Some _ -> drained <- drained + 1
    | None -> drainMore <- false
checkEq "rdu_drained_all_frames" drained filled
check "rdu_accepts_frame_after_drain" (dev.InjectRxFrame beacon) "RXQ should accept frame after drain"
unwrapOk "reap_after_rdu_drain" (Rtw89.reapRxFrame st) |> ignore

// 8d. DMA-error accounting (BusMaster disabled + injected DMA fault)
Rtw89.readAndClearHisr01 st |> ignore
let dmaErrBefore = dev.DmaErrorCount
dev.Pci.Write(0x04, 2, 0x0002u) // MEM on, Bus Master OFF
unwrapOk "tx_with_bm_off_submits_bd" (Rtw89.submitTxFrame st txData) |> ignore
check "dma_err_bm_off_counted" (dev.DmaErrorCount > dmaErrBefore) "expected DmaErrorCount increment with BM=0"
let bmErrHisr = Rtw89.readAndClearHisr01 st
check "dma_err_bm_off_hisr01" ((bmErrHisr &&& Rtw89.B_AX_TXDMA_ERR_INT_EN) <> 0u) (sprintf "hisr01=0x%x" bmErrHisr)

dev.Pci.Write(0x04, 2, 0x0006u) // re-enable Bus Master
let dmaErrMid = dev.DmaErrorCount
dev.InjectDmaFault true
check "dma_fault_rx_rejected" (not (dev.InjectRxFrame beacon)) "InjectRxFrame must fail under DMA fault"
check "dma_fault_rx_counted" (dev.DmaErrorCount > dmaErrMid) "expected DmaErrorCount increment on RX fault"
let rxErrHisr = Rtw89.readAndClearHisr01 st
check "dma_fault_hisr01" ((rxErrHisr &&& Rtw89.B_AX_TXDMA_ERR_INT_EN) <> 0u) (sprintf "hisr01=0x%x" rxErrHisr)

// 9. PCIe FLR reset & full driver re-initialization recovery (clears DMA fault!)
dev.Pci.Write(0x78, 2, 0x8010u) // Initiate FLR
checkEq "flr_resets_mac" dev.Mac.State Rtw89MacState.PoweredOff
check "flr_clears_fw_ready" (not dev.Fw.IsReady) "FW should not be ready after FLR"

let st2 = Rtw89.createState (makeBus dev) (makeDmaOps ram)
unwrapOk "post_flr_probe" (Rtw89.probePci (makePciOps dev)) |> ignore
checkEq "post_flr_power" (unwrapOk "post_flr_power" (Rtw89.powerOn st2)) Rtw89.CmacEnabled
checkEq "post_flr_mac" (unwrapOk "post_flr_mac" (Rtw89.readMacAddress st2)) customMac
initRings st2
unwrapOk "post_flr_fwdl" (Rtw89.downloadFirmware st2 fwHdr fwPayload 128) |> ignore
let postFlrSeq = unwrapOk "post_flr_h2c_echo" (Rtw89.sendH2cCmd st2 Rtw89.RTW89_H2C_CAT_MAC Rtw89.RTW89_MAC_CLASS_CFG Rtw89.RTW89_MAC_FUNC_ECHO [| 0x77uy; 0x88uy |])
match unwrapOk "post_flr_reap_c2h" (Rtw89.reapC2h st2) with
| Some pkt ->
    checkEq "post_flr_c2h_seq" pkt.Seq postFlrSeq
    checkEq "post_flr_c2h_payload" pkt.Payload [| 0x77uy; 0x88uy |]
| None -> check "post_flr_c2h_payload" false "expected C2H echo after FLR"
dev.LoopbackEnabled <- true
let postFlrDmaErr = dev.DmaErrorCount
let postFlrFrame = make80211Data true apBssid customMac apBssid 9 [| 0x10uy; 0x20uy; 0x30uy; 0x40uy; 0x50uy; 0x60uy |]
unwrapOk "post_flr_tx" (Rtw89.submitTxFrame st2 postFlrFrame) |> ignore
match unwrapOk "post_flr_rx" (Rtw89.reapRxFrame st2) with
| Some got -> checkEq "post_flr_loopback" got postFlrFrame
| None -> check "post_flr_loopback" false "expected post-FLR loopback frame"
checkEq "post_flr_no_new_dma_errors" dev.DmaErrorCount postFlrDmaErr

printfn ""
printfn "Summary: %d passed, %d failed" passed failed
if failed > 0 then exit 1
