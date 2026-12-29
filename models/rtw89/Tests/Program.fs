module FakeRtw89.Tests.Program

open System
open System.Collections.Generic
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
    check name (actual = expected) $"expected {expected}, got {actual}"

/// Simple physical RAM backing store implementing IRtw89Dma for tests.
type TestHostMem(size: int) =
    let ram = Array.zeroCreate<byte> size
    let irqTransitions = List<bool>()
    let mutable irqLine = false

    member _.Ram = ram
    member _.IrqLine = irqLine
    member _.IrqTransitions = irqTransitions
    member _.ClearTransitions() = irqTransitions.Clear()

    member _.WriteBytes(addr: uint64, data: byte[]) =
        Array.blit data 0 ram (int addr) data.Length

    member _.ReadBytes(addr: uint64, len: int) =
        let dst = Array.zeroCreate<byte> len
        Array.blit ram (int addr) dst 0 len
        dst

    member this.WriteTxBd(ringBase: uint64, idx: int, bufAddr: uint64, length: int, opt: uint16) =
        let bd = Array.zeroCreate<byte> 8
        Le.put16 bd 0 length
        Le.put16 bd 2 (int opt)
        Le.put32 bd 4 (uint32 bufAddr)
        this.WriteBytes(ringBase + uint64 (idx * 8), bd)

    member this.WriteRxBd(ringBase: uint64, idx: int, bufAddr: uint64, bufSize: int) =
        let bd = Array.zeroCreate<byte> 8
        Le.put16 bd 0 bufSize
        Le.put16 bd 2 0
        Le.put32 bd 4 (uint32 bufAddr)
        this.WriteBytes(ringBase + uint64 (idx * 8), bd)

    interface IRtw89Dma with
        member _.ReadPhys(addr, dst, offset, len) =
            if addr + uint64 len > uint64 ram.Length then false
            else
                Array.blit ram (int addr) dst offset len
                true
        member _.WritePhys(addr, src, offset, len) =
            if addr + uint64 len > uint64 ram.Length then false
            else
                Array.blit src offset ram (int addr) len
                true
        member _.RaiseIrq(asserted) =
            irqLine <- asserted
            irqTransitions.Add asserted

// Well-known physical memory layout inside TestHostMem (1 MiB).
let private ACH0_RING = 0x01000UL
let private CH12_RING = 0x02000UL
let private RXQ_RING  = 0x03000UL
let private RPQ_RING  = 0x04000UL
let private TX_BUF    = 0x10000UL
let private CH12_BUF  = 0x20000UL
let private RXQ_BUFS  = 0x30000UL
let private RPQ_BUFS  = 0x50000UL
let private RX_SLOT_SZ = 2048
let private RING_LEN   = 8

let private newSetup () =
    let mem = TestHostMem(0x100000)
    let dev = Rtw89Device(mem)
    mem, dev

let private enableBusAndMem (dev: Rtw89Device) =
    dev.Pci.Write(0x04, 2, 0x0006u) // MEM + Bus Master

let private powerOnToCmac (dev: Rtw89Device) =
    // Clear WLSUS/HPDN, keep SOP_WLFW -> RDY_SYSPWR
    dev.MmioWrite32(Rtw89Regs.R_AX_SYS_PW_CTRL, Rtw89Regs.B_AX_SOP_WLFW)
    // Clear bus-to-core isolation
    dev.MmioWrite32(Rtw89Regs.R_AX_SYS_ISO_CTRL, 0u)
    // Enable CPU and platform
    dev.MmioWrite32(Rtw89Regs.R_AX_SYS_FUNC_EN, uint32 (Rtw89Regs.B_AX_FEN_BBRSTB ||| Rtw89Regs.B_AX_FEN_BB_GLB_RSTN ||| Rtw89Regs.B_AX_FEN_CPUEN))
    dev.MmioWrite32(Rtw89Regs.R_AX_PLATFORM_ENABLE, Rtw89Regs.B_AX_PLATFORM_EN ||| Rtw89Regs.B_AX_APB_WRAP_EN ||| Rtw89Regs.B_AX_WCPU_EN)
    // Enable DMAC
    dev.MmioWrite32(
        Rtw89Regs.R_AX_DMAC_FUNC_EN,
        Rtw89Regs.B_AX_MAC_FUNC_EN ||| Rtw89Regs.B_AX_DMAC_FUNC_EN ||| Rtw89Regs.B_AX_MPDU_PROC_EN ||| Rtw89Regs.B_AX_PKT_BUF_EN
    )
    // Enable CMAC
    dev.MmioWrite32(
        Rtw89Regs.R_AX_CMAC_FUNC_EN,
        Rtw89Regs.B_AX_CMAC_EN ||| Rtw89Regs.B_AX_CMAC_TXEN ||| Rtw89Regs.B_AX_CMAC_RXEN ||| Rtw89Regs.B_AX_RMAC_EN ||| Rtw89Regs.B_AX_TMAC_EN
    )

let private setupRings (mem: TestHostMem) (dev: Rtw89Device) =
    // Clear indices.
    dev.MmioWrite32(Rtw89Regs.R_AX_TXBD_RWPTR_CLR1, Rtw89Regs.B_AX_CLR_ACH0_IDX ||| Rtw89Regs.B_AX_CLR_CH12_IDX)
    dev.MmioWrite32(Rtw89Regs.R_AX_RXBD_RWPTR_CLR, Rtw89Regs.B_AX_CLR_RXQ_IDX ||| Rtw89Regs.B_AX_CLR_RPQ_IDX)

    // Configure ring sizes (using both 32-bit and 16-bit BAR writes).
    dev.MmioWrite32(Rtw89Regs.R_AX_ACH0_TXBD_NUM, uint32 RING_LEN)
    dev.MmioWrite32(Rtw89Regs.R_AX_CH12_TXBD_NUM, uint32 RING_LEN)
    let b16 = Array.zeroCreate<byte> 2
    Le.put16 b16 0 RING_LEN
    dev.BarWrite(uint64 Rtw89Regs.R_AX_RXQ_RXBD_NUM, b16, 2)
    dev.BarWrite(uint64 Rtw89Regs.R_AX_RPQ_RXBD_NUM, b16, 2)

    // Program DESA L/H.
    dev.MmioWrite32(Rtw89Regs.R_AX_ACH0_TXBD_DESA_L, uint32 ACH0_RING)
    dev.MmioWrite32(Rtw89Regs.R_AX_ACH0_TXBD_DESA_H, 0u)
    dev.MmioWrite32(Rtw89Regs.R_AX_CH12_TXBD_DESA_L, uint32 CH12_RING)
    dev.MmioWrite32(Rtw89Regs.R_AX_CH12_TXBD_DESA_H, 0u)
    dev.MmioWrite32(Rtw89Regs.R_AX_RXQ_RXBD_DESA_L, uint32 RXQ_RING)
    dev.MmioWrite32(Rtw89Regs.R_AX_RXQ_RXBD_DESA_H, 0u)
    dev.MmioWrite32(Rtw89Regs.R_AX_RPQ_RXBD_DESA_L, uint32 RPQ_RING)
    dev.MmioWrite32(Rtw89Regs.R_AX_RPQ_RXBD_DESA_H, 0u)

    // Populate RXQ and RPQ buffer descriptors.
    for i in 0 .. RING_LEN - 1 do
        mem.WriteRxBd(RXQ_RING, i, RXQ_BUFS + uint64 (i * RX_SLOT_SZ), RX_SLOT_SZ)
        mem.WriteRxBd(RPQ_RING, i, RPQ_BUFS + uint64 (i * RX_SLOT_SZ), RX_SLOT_SZ)

    // Post all RX slots except one so ring is ready to receive RING_LEN - 1 packets.
    dev.MmioWrite32(Rtw89Regs.R_AX_RXQ_RXBD_IDX, uint32 (RING_LEN - 1))
    dev.MmioWrite32(Rtw89Regs.R_AX_RPQ_RXBD_IDX, uint32 (RING_LEN - 1))

let private makeSampleFirmware (version: uint16) (cutVer: uint32) =
    let sec0 = Array.init 192 (fun i -> byte ((i * 7 + 0x13) &&& 0xFF))
    let sec1 = Array.init 128 (fun i -> byte ((i * 11 + 0x5A) &&& 0xFF))
    let hdr, payload =
        Rtw89FwFormat.buildHeader
            (uint16 Rtw89Regs.RTW89_FW_CHIP_8852A)
            cutVer
            version
            [| (0x18E00000u, 1uy, sec0); (0x18E01000u, 2uy, sec1) |]
    hdr, payload

let private sendCh12 (mem: TestHostMem) (dev: Rtw89Device) (hostIdx: byref<int>) (pkt: byte[]) =
    let bufAddr = CH12_BUF + uint64 (hostIdx * 1024)
    mem.WriteBytes(bufAddr, pkt)
    mem.WriteTxBd(CH12_RING, hostIdx, bufAddr, pkt.Length, Rtw89Regs.RTW89_PCI_TXBD_OPT_LS)
    hostIdx <- (hostIdx + 1) % RING_LEN
    dev.MmioWrite32(Rtw89Regs.R_AX_CH12_TXBD_IDX, uint32 hostIdx)

let private readRxPacket (mem: TestHostMem) (ringBaseBuf: uint64) (slot: int) =
    let baseAddr = ringBaseBuf + uint64 (slot * RX_SLOT_SZ)
    let hdr = mem.ReadBytes(baseAddr, Rtw89Regs.RTW89_RXBD_INFO_SIZE + Rtw89Regs.RTW89_RXD_SHORT_SIZE)
    let bdInfo = Le.u32 hdr 0
    let fs = (bdInfo &&& (uint32 Rtw89Regs.RTW89_PCI_RXBD_FS <<< 16)) <> 0u
    let ls = (bdInfo &&& (uint32 Rtw89Regs.RTW89_PCI_RXBD_LS <<< 16)) <> 0u
    let bdLen = int (bdInfo &&& 0x3FFFu)
    let rxd0 = Le.u32 hdr Rtw89Regs.RTW89_RXBD_INFO_SIZE
    let pktLen = int (rxd0 &&& 0x3FFFu)
    let pktType = int ((rxd0 >>> 24) &&& 0xFu)
    let payload = mem.ReadBytes(baseAddr + uint64 (Rtw89Regs.RTW89_RXBD_INFO_SIZE + Rtw89Regs.RTW89_RXD_SHORT_SIZE), pktLen)
    fs, ls, bdLen, pktType, payload

let private downloadValidFirmware (mem: TestHostMem) (dev: Rtw89Device) (version: uint16) =
    let hdr, payload = makeSampleFirmware version 1u
    let mutable ch12Idx = 0
    dev.MmioWrite32(Rtw89Regs.R_AX_WCPU_FW_CTRL, Rtw89Regs.B_AX_WCPU_FWDL_EN)
    sendCh12 mem dev &ch12Idx hdr
    let chunk1 = payload.[0 .. 159]
    let chunk2 = payload.[160 ..]
    sendCh12 mem dev &ch12Idx chunk1
    sendCh12 mem dev &ch12Idx chunk2
    ch12Idx

// ---------------------------------------------------------------------------
// 1. PCI probe & config space
// ---------------------------------------------------------------------------
let testPciProbe () =
    let _, dev = newSetup ()
    let id = dev.Pci.Read(0x00, 4)
    checkEq "pci: vendor+device 10ec:8852" id 0x885210ECu
    let cls = dev.Pci.Read(0x08, 4) >>> 8
    checkEq "pci: class code 0x028000" cls 0x028000u
    let status = dev.Pci.Read(0x06, 2)
    check "pci: capabilities list bit set" ((status &&& 0x0010u) <> 0u) $"status=0x{status:x}"

    // BAR2 64-bit 1 MiB sizing probe.
    dev.Pci.Write(0x18, 4, 0xFFFFFFFFu)
    dev.Pci.Write(0x1C, 4, 0xFFFFFFFFu)
    checkEq "pci: BAR2 low size mask (1 MiB 64-bit)" (dev.Pci.Read(0x18, 4)) 0xFFF00004u
    checkEq "pci: BAR2 high size mask" (dev.Pci.Read(0x1C, 4)) 0xFFFFFFFFu

    // Assign BAR2 address.
    dev.Pci.Write(0x18, 4, 0xFE200000u)
    dev.Pci.Write(0x1C, 4, 0x00000001u)
    checkEq "pci: BAR2 assigned 64-bit address" dev.Pci.Bar2Address 0x00000001FE200000UL

    // Traverse capability chain: PM (0x40) -> MSI (0x50) -> PCIe (0x70) -> MSI-X (0xB0).
    let capPtr = int (dev.Pci.Read(0x34, 1))
    checkEq "pci: cap head is 0x40 (PM)" capPtr 0x40
    let pmCap = dev.Pci.Read(0x40, 2)
    checkEq "pci: PM cap id=0x01 next=0x50" pmCap 0x5001u
    let msiCap = dev.Pci.Read(0x50, 2)
    checkEq "pci: MSI cap id=0x05 next=0x70" msiCap 0x7005u
    let pcieCap = dev.Pci.Read(0x70, 2)
    checkEq "pci: PCIe cap id=0x10 next=0xB0" pcieCap 0xB010u
    let msixCap = dev.Pci.Read(0xB0, 2)
    checkEq "pci: MSI-X cap id=0x11 next=0x00" msixCap 0x0011u
    let msixTbl = dev.Pci.Read(0xB4, 4)
    checkEq "pci: MSI-X table BIR=BAR2 offset=0xF0000" msixTbl 0x000F0002u

    // Extended caps: AER (0x100) -> LTR (0x148).
    checkEq "pci: ext cap AER id" (dev.Pci.Read(0x100, 4) &&& 0xFFFFu) 0x0001u
    checkEq "pci: ext cap LTR id" (dev.Pci.Read(0x148, 4) &&& 0xFFFFu) 0x0018u

    // Bus master & MSI/MSI-X enable + D3hot/D0 transitions.
    dev.Pci.Write(0x04, 2, 0x0006u)
    check "pci: bus master + mem enabled" (dev.Pci.BusMasterEnabled && dev.Pci.MemoryEnabled) "command bits failed"
    dev.Pci.Write(0x52, 2, 0x0001u)
    check "pci: MSI enabled" dev.Pci.MsiEnabled "MSI bit not set"
    dev.Pci.Write(0xB2, 2, 0x8000u)
    check "pci: MSI-X enabled" dev.Pci.MsixEnabled "MSI-X bit not set"
    dev.Pci.Write(0x44, 2, 0x0003u) // D3hot
    checkEq "pci: power state D3hot" dev.Pci.PowerState 3
    dev.Pci.Write(0x44, 2, 0x0000u) // D0
    checkEq "pci: power state D0" dev.Pci.PowerState 0

// ---------------------------------------------------------------------------
// 2. Power-on sequence & MAC/DMAC/CMAC/BB/RF
// ---------------------------------------------------------------------------
let testPowerOnSequence () =
    let _, dev = newSetup ()
    checkEq "mac: starts PoweredOff" dev.Mac.State PoweredOff
    checkEq "mac: SYS_STATUS1=0 at reset" (dev.MmioRead32 Rtw89Regs.R_AX_SYS_STATUS1) 0u

    dev.MmioWrite32(Rtw89Regs.R_AX_SYS_PW_CTRL, Rtw89Regs.B_AX_SOP_WLFW)
    dev.MmioWrite32(Rtw89Regs.R_AX_SYS_ISO_CTRL, 0u)
    checkEq "mac: transitions to SysPowerReady" dev.Mac.State SysPowerReady
    check "mac: RDY_SYSPWR asserted" ((dev.MmioRead32 Rtw89Regs.R_AX_SYS_PW_CTRL &&& Rtw89Regs.B_AX_RDY_SYSPWR) <> 0u) "RDY_SYSPWR missing"

    dev.MmioWrite32(Rtw89Regs.R_AX_SYS_FUNC_EN, uint32 (Rtw89Regs.B_AX_FEN_BBRSTB ||| Rtw89Regs.B_AX_FEN_CPUEN))
    dev.MmioWrite32(Rtw89Regs.R_AX_PLATFORM_ENABLE, Rtw89Regs.B_AX_PLATFORM_EN ||| Rtw89Regs.B_AX_WCPU_EN)
    checkEq "mac: transitions to MacEnabled" dev.Mac.State MacEnabled
    checkEq "fw: boot ROM advertises WcpuFwdlRdy" dev.Fw.Status FwdlStatus.WcpuFwdlRdy

    dev.MmioWrite32(Rtw89Regs.R_AX_DMAC_FUNC_EN, Rtw89Regs.B_AX_MAC_FUNC_EN ||| Rtw89Regs.B_AX_DMAC_FUNC_EN ||| Rtw89Regs.B_AX_MPDU_PROC_EN)
    checkEq "mac: transitions to DmacEnabled" dev.Mac.State DmacEnabled

    dev.MmioWrite32(Rtw89Regs.R_AX_CMAC_FUNC_EN, Rtw89Regs.B_AX_CMAC_EN ||| Rtw89Regs.B_AX_CMAC_TXEN ||| Rtw89Regs.B_AX_CMAC_RXEN)
    checkEq "mac: transitions to CmacEnabled" dev.Mac.State CmacEnabled
    checkEq "mac: SYS_STATUS1=4 when CmacEnabled" (dev.MmioRead32 Rtw89Regs.R_AX_SYS_STATUS1) 4u

    // Indirect BB access.
    dev.MmioWrite32(Rtw89Regs.BB_REG_BASE + 0x0400u, 0xCAFEBABEu)
    checkEq "mac: BB register round-trip" (dev.MmioRead32 (Rtw89Regs.BB_REG_BASE + 0x0400u)) 0xCAFEBABEu

    // Indirect RF access (path 1, addr 0x18, 20-bit value).
    dev.MmioWrite32(Rtw89Regs.R_AX_RF_IND_DATA, 0xABCDEu)
    dev.MmioWrite32(Rtw89Regs.R_AX_RF_IND_CTRL, (1u <<< 20) ||| (0x18u <<< 8) ||| 0x3u) // write + go
    dev.MmioWrite32(Rtw89Regs.R_AX_RF_IND_DATA, 0u)
    dev.MmioWrite32(Rtw89Regs.R_AX_RF_IND_CTRL, (1u <<< 20) ||| (0x18u <<< 8) ||| 0x1u) // read + go
    checkEq "mac: RF indirect read/write" (dev.MmioRead32 Rtw89Regs.R_AX_RF_IND_DATA) 0xABCDEu

    // Indirect MAC access.
    dev.MmioWrite32(Rtw89Regs.R_AX_MAC_IND_DATA, 0x12345678u)
    dev.MmioWrite32(Rtw89Regs.R_AX_MAC_IND_CTRL, 0x80000240u) // write @ 0x240
    dev.MmioWrite32(Rtw89Regs.R_AX_MAC_IND_DATA, 0u)
    dev.MmioWrite32(Rtw89Regs.R_AX_MAC_IND_CTRL, 0x00000240u) // read @ 0x240
    checkEq "mac: indirect MAC read/write" (dev.MmioRead32 Rtw89Regs.R_AX_MAC_IND_DATA) 0x12345678u

// ---------------------------------------------------------------------------
// 3. Physical EFUSE, accessed exactly as Linux rtw89 does (efuse.c)
// ---------------------------------------------------------------------------
let private barRead (dev: Rtw89Device) (off: uint64) (len: int) =
    let b = Array.zeroCreate<byte> 4
    dev.BarRead(off, b, len)
    Le.u32 b 0

let private barWrite32 (dev: Rtw89Device) (off: uint64) (v: uint32) =
    dev.BarWrite(off, BitConverter.GetBytes v, 4)

/// rtw89_dump_physical_efuse_map_ddv: address in [26:16], poll BIT(29), data in [7:0].
let private physDump (dev: Rtw89Device) (start: int) (len: int) =
    [| for a in start .. start + len - 1 ->
        barWrite32 dev 0x30UL (uint32 a <<< 16)
        let r = barRead dev 0x30UL 4
        if (r &&& 0x20000000u) = 0u || ((r >>> 16) &&& 0x7FFu) <> uint32 a then
            failwithf "efuse read of 0x%x not ready / wrong address: 0x%08x" a r
        byte r |]

/// rtw89_dump_logical_efuse_map with the RTL8852A sizes (1216 / 1536 / 4).
let private decodeLikeLinux (phy: byte[]) =
    let log = Array.create<byte> 1536 0xFFuy
    let mutable p = 4
    let mutable fin = false
    while not fin && p < 1216 - 4 do
        let h1, h2 = int phy.[p], int phy.[p + 1]
        if h1 = 0xFF || h2 = 0xFF then fin <- true
        else
            let blk = ((h2 &&& 0xF0) >>> 4) ||| ((h1 &&& 0x0F) <<< 4)
            p <- p + 2
            for i in 0 .. 3 do
                if (h2 &&& (1 <<< i)) = 0 then
                    let l = (blk <<< 3) + (i <<< 1)
                    if p + 1 > 1216 - 4 - 1 || l + 1 > 1536 then failwith "driver would return -EINVAL"
                    log.[l] <- phy.[p]
                    log.[l + 1] <- phy.[p + 1]
                    p <- p + 2
    log

let testPhysicalEfuse () =
    let _, dev = newSetup ()
    check "efuse phys: AUTOLOAD_SUS in 16-bit read of 0x000A" ((barRead dev 0x0AUL 2 &&& 0x20u) <> 0u) "BIT(5) clear"
    dev.Mac.SetEfuseAutoload false
    checkEq "efuse phys: failed autoload clears AUTOLOAD_SUS" (barRead dev 0x0AUL 2 &&& 0x20u) 0u
    dev.Mac.SetEfuseAutoload true
    dev.MmioWrite32(0x0008u, 0x4000u)
    checkEq "efuse phys: SYS_CLK_CTRL stored, autoload status read-only" (dev.MmioRead32 0x0008u) 0x00204000u

    let log = decodeLikeLinux (physDump dev 0 1216)
    checkEq "efuse phys: PCIe MAC at logical 0x400" (Le.mac log 0x400) "02:e0:4c:88:52:ae"
    checkEq "efuse phys: RFE type at logical 0x2CA" log.[0x2CA] 1uy
    checkEq "efuse phys: xtal_k at logical 0x2B9" log.[0x2B9] 0x40uy
    let programmed = Set.ofList ([ 0x2B9; 0x2CA ] @ [ 0x400 .. 0x405 ])
    checkEq "efuse phys: every other logical byte is erased"
        (log |> Array.indexed |> Array.filter (fun (i, b) -> b <> 0xFFuy && not (programmed.Contains i))) [||]
    check "efuse phys: phycap area is unprogrammed" (physDump dev 0x580 128 |> Array.forall ((=) 0xFFuy)) "phycap not erased"

    // Bits [15:8] are not an address: every value there still reads physical byte 4.
    let hdr = physDump dev 4 1
    checkEq "efuse phys: only [26:16] select the byte"
        [| for hi in 0u .. 0xFFu do
            barWrite32 dev 0x30UL ((4u <<< 16) ||| (hi <<< 8))
            byte (barRead dev 0x30UL 4) |]
        (Array.create 256 hdr.[0])
    dev.Mac.ProvisionEfuse(0x2CA, [| 0x21uy |])
    checkEq "efuse phys: provisioned RFE type" (decodeLikeLinux (physDump dev 0 1216)).[0x2CA] 0x21uy
    dev.Mac.ProvisionEfuse(0x2CA, [| 1uy |])

    // MACs with erased bytes/words exercise word enables and re-provisioning.
    for mac, text in
        [ [| 0x02uy; 0x11uy; 0x22uy; 0x33uy; 0x44uy; 0x55uy |], "02:11:22:33:44:55"
          [| 0x02uy; 0xFFuy; 0xFFuy; 0xFFuy; 0xFFuy; 0x01uy |], "02:ff:ff:ff:ff:01" ] do
        dev.Mac.SetMacAddress mac
        let l = decodeLikeLinux (physDump dev 0 1216)
        checkEq $"efuse phys: re-provisioned MAC {text}" (Le.mac l 0x400) text
        checkEq $"efuse phys: GetMacAddress {text}" (Le.mac (dev.Mac.GetMacAddress()) 0) text
        checkEq $"efuse phys: RFE kept with MAC {text}" l.[0x2CA] 1uy

    // Encoder round trip over a dense-ish map including the highest logical block.
    let src = Array.init 1536 (fun i -> if (i / 2) % 5 = 0 || i >= 1528 then byte (i * 7) else 0xFFuy)
    let phy = Array.create<byte> 1216 0xFFuy
    let image = Rtw89Efuse.encode src
    Array.blit image 0 phy 4 image.Length
    checkEq "efuse phys: encoder round trip" (decodeLikeLinux phy) src

    // rtw89_switch_efuse_bank: CELL_SEL reads back, and the BT bank has other contents.
    dev.MmioWrite32(0x0038u, 0x100u)
    checkEq "efuse phys: BT bank select reads back" ((dev.MmioRead32 0x0038u >>> 8) &&& 3u) 1u
    check "efuse phys: BT bank does not expose WiFi OTP" (physDump dev 0 64 |> Array.forall ((=) 0xFFuy)) "WiFi data visible"
    dev.MmioWrite32(0x0038u, 0u)
    check "efuse phys: WiFi bank visible again" (physDump dev 4 1 <> [| 0xFFuy |]) "still erased"

    // OTP programming only clears bits; contents survive a device reset.
    barWrite32 dev 0x30UL (0x40000000u ||| (0x5D6u <<< 16) ||| 0xF0u)
    barWrite32 dev 0x30UL (0x40000000u ||| (0x5D6u <<< 16) ||| 0x3Fu)
    checkEq "efuse phys: programming burns 1 -> 0 only" (physDump dev 0x5D6 1) [| 0x30uy |]
    dev.Reset()
    checkEq "efuse phys: OTP survives reset" (physDump dev 0x5D6 1) [| 0x30uy |]
    checkEq "efuse phys: MAC survives reset" (Le.mac (decodeLikeLinux (physDump dev 0 1216)) 0x400) "02:ff:ff:ff:ff:01"

// ---------------------------------------------------------------------------
// 4. FW download over CH12 BD ring
// ---------------------------------------------------------------------------
let testFwDownload () =
    let mem, dev = newSetup ()
    enableBusAndMem dev
    powerOnToCmac dev
    setupRings mem dev

    dev.MmioWrite32(Rtw89Regs.R_AX_PCIE_HIMR00, Rtw89Regs.B_AX_TXDMA_CH12_INT_EN ||| Rtw89Regs.B_AX_RPQDMA_INT_EN)

    let hdr, payload = makeSampleFirmware 0x0102us 1u
    let mutable ch12Idx = 0

    // Begin download.
    dev.MmioWrite32(Rtw89Regs.R_AX_WCPU_FW_CTRL, Rtw89Regs.B_AX_WCPU_FWDL_EN)
    let ctrl0 = dev.MmioRead32 Rtw89Regs.R_AX_WCPU_FW_CTRL
    let sts0 = (ctrl0 &&& Rtw89Regs.B_AX_WCPU_FWDL_STS_MASK) >>> Rtw89Regs.B_AX_WCPU_FWDL_STS_SHIFT
    checkEq "fwdl: WcpuFwdlRdy before header" (int sts0) (int FwdlStatus.WcpuFwdlRdy)
    check "fwdl: FWDL_PATH_RDY set" ((ctrl0 &&& Rtw89Regs.B_AX_FWDL_PATH_RDY) <> 0u) $"ctrl=0x{ctrl0:x8}"

    // Send header -> FwdlOngoing.
    sendCh12 mem dev &ch12Idx hdr
    checkEq "fwdl: FwdlOngoing after header" dev.Fw.Status FwdlStatus.FwdlOngoing
    check "fwdl: CH12 IRQ asserted after header" dev.IrqAsserted "IRQ not asserted"
    dev.MmioWrite32(Rtw89Regs.R_AX_PCIE_HISR00, Rtw89Regs.B_AX_TXDMA_CH12_INT_EN)
    check "fwdl: CH12 IRQ cleared by W1C" (not dev.IrqAsserted) "IRQ still asserted"

    // Stream payload in 3 chunks.
    sendCh12 mem dev &ch12Idx payload.[0 .. 99]
    checkEq "fwdl: still ongoing after chunk 1" dev.Fw.Status FwdlStatus.FwdlOngoing
    sendCh12 mem dev &ch12Idx payload.[100 .. 199]
    checkEq "fwdl: still ongoing after chunk 2" dev.Fw.Status FwdlStatus.FwdlOngoing
    sendCh12 mem dev &ch12Idx payload.[200 ..]

    let ctrlEnd = dev.MmioRead32 Rtw89Regs.R_AX_WCPU_FW_CTRL
    let stsEnd = (ctrlEnd &&& Rtw89Regs.B_AX_WCPU_FWDL_STS_MASK) >>> Rtw89Regs.B_AX_WCPU_FWDL_STS_SHIFT
    checkEq "fwdl: WcpuFwInitRdy after final chunk" (int stsEnd) (int FwdlStatus.WcpuFwInitRdy)
    check "fwdl: H2C_PATH_RDY asserted" ((ctrlEnd &&& Rtw89Regs.B_AX_H2C_PATH_RDY) <> 0u) $"ctrl=0x{ctrlEnd:x8}"
    checkEq "fwdl: fwVersion recorded" dev.Fw.FwVersion 0x0102us
    checkEq "fwdl: chunkCount=3" dev.Fw.ChunkCount 3

    let ch12IdxReg = dev.MmioRead32 Rtw89Regs.R_AX_CH12_TXBD_IDX
    checkEq "fwdl: CH12 hw_idx caught up to host_idx" (ch12IdxReg >>> 16) (ch12IdxReg &&& 0xFFFFu)

// ---------------------------------------------------------------------------
// 5. H2C / C2H round-trip (CH12/RPQ rings + register mailbox)
// ---------------------------------------------------------------------------
let testH2cC2hRoundTrip () =
    let mem, dev = newSetup ()
    enableBusAndMem dev
    powerOnToCmac dev
    setupRings mem dev
    dev.MmioWrite32(Rtw89Regs.R_AX_PCIE_HIMR00, Rtw89Regs.B_AX_RPQDMA_INT_EN ||| Rtw89Regs.B_AX_C2HREG_INT_EN)

    let mutable ch12Idx = downloadValidFirmware mem dev 0x0203us

    // Clear any prior IRQ.
    dev.MmioWrite32(Rtw89Regs.R_AX_PCIE_HISR00, 0xFFFFFFFFu)

    // 5a. ECHO H2C -> C2H on RPQ.
    let echoPayload = [| 0xDEuy; 0xADuy; 0xBEuy; 0xEFuy; 0x11uy; 0x22uy |]
    let echoCmd = Rtw89FwFormat.buildH2c (byte Rtw89Regs.RTW89_H2C_CAT_MAC) (byte Rtw89Regs.RTW89_MAC_CLASS_CFG) (byte Rtw89Regs.RTW89_MAC_FUNC_ECHO) 0x07uy echoPayload
    sendCh12 mem dev &ch12Idx echoCmd

    check "h2c: RPQDMA IRQ asserted" dev.IrqAsserted "IRQ missing"
    check "h2c: RPQDMA status bit set" ((dev.Hisr00 &&& Rtw89Regs.B_AX_RPQDMA_INT_EN) <> 0u) $"hisr00=0x{dev.Hisr00:x8}"
    let rpqHw = int (dev.MmioRead32 Rtw89Regs.R_AX_RPQ_RXBD_IDX >>> 16)
    checkEq "h2c: RPQ hw_idx advanced to 1" rpqHw 1

    let fs, ls, bdLen, pktType, c2h0 = readRxPacket mem RPQ_BUFS 0
    check "c2h: rxbd FS & LS set" (fs && ls) $"fs={fs} ls={ls}"
    checkEq "c2h: rxbd len = RXD + c2h" bdLen (Rtw89Regs.RTW89_RXD_SHORT_SIZE + c2h0.Length)
    checkEq "c2h: RXD pkt_type = C2H (10)" pktType Rtw89Regs.RTW89_PKT_TYPE_C2H
    checkEq "c2h: echoed func" c2h0.[1] (byte Rtw89Regs.RTW89_MAC_FUNC_ECHO)
    checkEq "c2h: echoed seq" c2h0.[3] 0x07uy
    checkEq "c2h: echoed payload" c2h0.[8..] echoPayload

    // 5b. SET_CHANNEL H2C -> ACK on RPQ.
    let chCmd = Rtw89FwFormat.buildH2c (byte Rtw89Regs.RTW89_H2C_CAT_MAC) (byte Rtw89Regs.RTW89_MAC_CLASS_CFG) (byte Rtw89Regs.RTW89_MAC_FUNC_SET_CHANNEL) 0x08uy [| 36uy; 2uy |]
    sendCh12 mem dev &ch12Idx chCmd
    checkEq "h2c: channel updated to 36" dev.Fw.CurrentChannel 36
    checkEq "h2c: bandwidth updated to 2 (80MHz)" dev.Fw.CurrentBandwidth 2

    // 5c. FW_INFO H2C -> returns 0x8852, fwVersion, channel=36.
    let infoCmd = Rtw89FwFormat.buildH2c (byte Rtw89Regs.RTW89_H2C_CAT_MAC) (byte Rtw89Regs.RTW89_MAC_CLASS_CFG) (byte Rtw89Regs.RTW89_MAC_FUNC_FW_INFO) 0x09uy [||]
    sendCh12 mem dev &ch12Idx infoCmd
    let _, _, _, _, infoC2h = readRxPacket mem RPQ_BUFS 2
    checkEq "c2h: FW_INFO chipId" (Le.u16 infoC2h 8) 0x8852
    checkEq "c2h: FW_INFO version" (Le.u16 infoC2h 10) 0x0203
    checkEq "c2h: FW_INFO channel" (Le.u16 infoC2h 12) 36
    checkEq "c2h: total C2H count" dev.C2hFramesCount 3

    // 5d. H2CREG / C2HREG register mailbox round-trip.
    dev.MmioWrite32(Rtw89Regs.R_AX_PCIE_HISR00, 0xFFFFFFFFu)
    dev.MmioWrite32(Rtw89Regs.R_AX_H2CREG_DATA0, 0x00000042u)
    dev.MmioWrite32(Rtw89Regs.R_AX_H2CREG_DATA1, 0x11223344u)
    dev.MmioWrite32(Rtw89Regs.R_AX_H2CREG_CTRL, Rtw89Regs.B_AX_H2CREG_TRIGGER)
    checkEq "mbx: H2C trigger self-cleared" (dev.MmioRead32 Rtw89Regs.R_AX_H2CREG_CTRL) 0u
    check "mbx: C2H trigger set" ((dev.MmioRead32 Rtw89Regs.R_AX_C2HREG_CTRL &&& Rtw89Regs.B_AX_C2HREG_TRIGGER) <> 0u) "C2H trigger missing"
    check "mbx: C2HREG IRQ raised" dev.IrqAsserted "C2HREG IRQ missing"
    checkEq "mbx: C2H data0 ACK bit" (dev.MmioRead32 Rtw89Regs.R_AX_C2HREG_DATA0) 0x80000042u
    checkEq "mbx: C2H data1 echoed" (dev.MmioRead32 Rtw89Regs.R_AX_C2HREG_DATA1) 0x11223344u
    dev.MmioWrite32(Rtw89Regs.R_AX_C2HREG_CTRL, Rtw89Regs.B_AX_C2HREG_TRIGGER)
    checkEq "mbx: C2H trigger W1C cleared" (dev.MmioRead32 Rtw89Regs.R_AX_C2HREG_CTRL) 0u

// ---------------------------------------------------------------------------
// 6. TX/RX frame DMA + loopback + IRQ masking/W1C + RDU + DMA stop
// ---------------------------------------------------------------------------
let testTxRxDmaAndIrq () =
    let mem, dev = newSetup ()
    enableBusAndMem dev
    powerOnToCmac dev
    setupRings mem dev
    dev.LoopbackEnabled <- true

    let capturedTx = List<byte[]>()
    dev.SetTxFrameHook(fun f -> capturedTx.Add f)

    // Keep IRQ masked first; confirm status latches while IRQ line stays low.
    dev.MmioWrite32(Rtw89Regs.R_AX_PCIE_HIMR00, 0u)

    let mutable ach0Idx = 0
    for i in 0 .. 9 do // > RING_LEN (8) to exercise wrap-around!
        let frame = Array.init 64 (fun j -> byte ((i * 31 + j) &&& 0xFF))
        let bufAddr = TX_BUF + uint64 ((i % RING_LEN) * 256)
        mem.WriteBytes(bufAddr, frame)
        mem.WriteTxBd(ACH0_RING, ach0Idx, bufAddr, frame.Length, Rtw89Regs.RTW89_PCI_TXBD_OPT_LS)
        ach0Idx <- (ach0Idx + 1) % RING_LEN
        dev.MmioWrite32(Rtw89Regs.R_AX_ACH0_TXBD_IDX, uint32 ach0Idx)
        // Reclaim RXQ slot after slot 6 so all 10 loopback frames succeed.
        if i >= 5 then
            let newHost = (i - 4) % RING_LEN
            dev.MmioWrite32(Rtw89Regs.R_AX_RXQ_RXBD_IDX, uint32 ((newHost + RING_LEN - 1) % RING_LEN))

    checkEq "dma: all 10 TX frames sent (with wrap)" capturedTx.Count 10
    checkEq "dma: TxFramesCount=10" dev.TxFramesCount 10
    checkEq "dma: RxFramesCount=10 via loopback" dev.RxFramesCount 10
    check "dma: HISR00 latched CH0 & RXDMA" ((dev.Hisr00 &&& (Rtw89Regs.B_AX_TXDMA_CH0_INT_EN ||| Rtw89Regs.B_AX_RXDMA_INT_EN)) = (Rtw89Regs.B_AX_TXDMA_CH0_INT_EN ||| Rtw89Regs.B_AX_RXDMA_INT_EN)) $"hisr00=0x{dev.Hisr00:x8}"
    check "dma: IRQ line suppressed when HIMR00=0" (not dev.IrqAsserted) "IRQ asserted while masked"

    // Verify loopback frame bytes across ring wrap-around:
    // frames 8 & 9 wrapped into slots 0 & 1; slot 2 still holds frame 2.
    let fs, ls, _, pktType, rx0 = readRxPacket mem RXQ_BUFS 0
    check "dma: RXQ slot0 FS & LS" (fs && ls) $"fs={fs} ls={ls}"
    checkEq "dma: RXQ slot0 pkt_type = WIFI (0)" pktType Rtw89Regs.RTW89_PKT_TYPE_WIFI
    check "dma: RXQ slot0 exact wrapped frame8" (rx0 = capturedTx.[8]) $"got {Le.hex rx0}, expected {Le.hex capturedTx.[8]}"
    let _, _, _, _, rx1 = readRxPacket mem RXQ_BUFS 1
    check "dma: RXQ slot1 exact wrapped frame9" (rx1 = capturedTx.[9]) $"got {Le.hex rx1}, expected {Le.hex capturedTx.[9]}"
    let _, _, _, _, rx2 = readRxPacket mem RXQ_BUFS 2
    check "dma: RXQ slot2 exact frame2" (rx2 = capturedTx.[2]) $"got {Le.hex rx2}, expected {Le.hex capturedTx.[2]}"

    // Unmask RXDMA only -> IRQ asserts immediately.
    dev.MmioWrite32(Rtw89Regs.R_AX_PCIE_HIMR00, Rtw89Regs.B_AX_RXDMA_INT_EN)
    check "irq: asserts immediately upon unmasking pending bit" dev.IrqAsserted "IRQ did not assert"

    // Disable INTx via PCI Command bit 10 -> line drops; re-enable -> line returns.
    dev.Pci.Write(0x04, 2, 0x0406u)
    dev.RefreshIrq()
    check "irq: suppressed by PCI INTx disable" (not dev.IrqAsserted) "IRQ stayed asserted"
    dev.Pci.Write(0x04, 2, 0x0006u)
    dev.RefreshIrq()
    check "irq: restored when INTx re-enabled" dev.IrqAsserted "IRQ did not return"

    // Writing 0 to HISR00 does NOT clear bits (W1C semantics).
    dev.MmioWrite32(Rtw89Regs.R_AX_PCIE_HISR00, 0u)
    check "irq: W1C ignores 0 write" dev.IrqAsserted "IRQ cleared by 0"

    // Writing CH0 bit does NOT clear RXDMA bit.
    dev.MmioWrite32(Rtw89Regs.R_AX_PCIE_HISR00, Rtw89Regs.B_AX_TXDMA_CH0_INT_EN)
    check "irq: partial W1C keeps un-cleared RXDMA" dev.IrqAsserted "RXDMA cleared prematurely"

    // Writing RXDMA bit clears status and deasserts IRQ.
    dev.MmioWrite32(Rtw89Regs.R_AX_PCIE_HISR00, Rtw89Regs.B_AX_RXDMA_INT_EN)
    check "irq: W1C clears RXDMA and deasserts IRQ" (not dev.IrqAsserted && dev.Hisr00 = 0u) $"hisr00=0x{dev.Hisr00:x8}"

    // RDU (RX ring full): fill remaining RXQ slots until InjectRxFrame returns false.
    let mutable injected = 0
    while dev.InjectRxFrame([| 1uy; 2uy; 3uy; 4uy |]) && injected < 20 do
        injected <- injected + 1
    check "dma: RDU raised when RXQ exhausted" ((dev.Hisr00 &&& Rtw89Regs.B_AX_RDU_INT_EN) <> 0u) $"hisr00=0x{dev.Hisr00:x8}"
    check "dma: DroppedRxCount incremented on RDU" (dev.DroppedRxCount > 0) "no drop recorded"

    // DMA stop halts ACH0 processing.
    let beforeStop = dev.TxFramesCount
    dev.MmioWrite32(Rtw89Regs.R_AX_PCIE_DMA_STOP1, Rtw89Regs.B_AX_STOP_ACH0)
    let bufAddr = TX_BUF
    mem.WriteBytes(bufAddr, [| 0xAAuy; 0xBBuy |])
    mem.WriteTxBd(ACH0_RING, ach0Idx, bufAddr, 2, Rtw89Regs.RTW89_PCI_TXBD_OPT_LS)
    ach0Idx <- (ach0Idx + 1) % RING_LEN
    dev.MmioWrite32(Rtw89Regs.R_AX_ACH0_TXBD_IDX, uint32 ach0Idx)
    checkEq "dma: stopped ACH0 does not consume TXBD" dev.TxFramesCount beforeStop

    // Resuming ACH0 allows next kick to drain it.
    dev.MmioWrite32(Rtw89Regs.R_AX_PCIE_DMA_STOP1, 0u)
    dev.MmioWrite32(Rtw89Regs.R_AX_ACH0_TXBD_IDX, uint32 ach0Idx)
    checkEq "dma: resumed ACH0 drains queued TXBD" dev.TxFramesCount (beforeStop + 1)

// ---------------------------------------------------------------------------
// 7. Bad-FW fault handling & retry recovery
// ---------------------------------------------------------------------------
let testBadFirmwareFaults () =
    let mem, dev = newSetup ()
    enableBusAndMem dev
    powerOnToCmac dev
    setupRings mem dev
    dev.MmioWrite32(Rtw89Regs.R_AX_PCIE_HIMR01, Rtw89Regs.B_AX_FWDL_ERR_INT_EN)

    let mutable ch12Idx = 0

    // 7a. Bad magic -> SecurityFail.
    dev.MmioWrite32(Rtw89Regs.R_AX_WCPU_FW_CTRL, Rtw89Regs.B_AX_WCPU_FWDL_EN)
    let badMagic = Array.zeroCreate<byte> 32
    Le.put32 badMagic 0 0xDEADBEEFu
    sendCh12 mem dev &ch12Idx badMagic
    checkEq "badfw: bad magic -> SecurityFail" dev.Fw.Status FwdlStatus.SecurityFail
    check "badfw: FWDL_ERR IRQ raised" dev.IrqAsserted "FWDL_ERR IRQ missing"
    check "badfw: MAC enters Fault state" (match dev.Mac.State with Fault _ -> true | _ -> false) $"state={dev.Mac.State}"

    // Clear fault IRQ and re-enable FWDL.
    dev.MmioWrite32(Rtw89Regs.R_AX_PCIE_HISR01, Rtw89Regs.B_AX_FWDL_ERR_INT_EN)

    // 7b. Wrong cut version -> CvNotMatch.
    let wrongCvHdr, _ = makeSampleFirmware 0x0100us 9u
    dev.MmioWrite32(Rtw89Regs.R_AX_WCPU_FW_CTRL, Rtw89Regs.B_AX_WCPU_FWDL_EN)
    sendCh12 mem dev &ch12Idx wrongCvHdr
    checkEq "badfw: wrong cut version -> CvNotMatch" dev.Fw.Status FwdlStatus.CvNotMatch

    // 7c. Corrupted payload CRC32 -> ChecksumFail.
    let hdr, payload = makeSampleFirmware 0x0100us 1u
    let corruptPayload = Array.copy payload
    corruptPayload.[17] <- corruptPayload.[17] ^^^ 0x40uy
    dev.MmioWrite32(Rtw89Regs.R_AX_WCPU_FW_CTRL, Rtw89Regs.B_AX_WCPU_FWDL_EN)
    sendCh12 mem dev &ch12Idx hdr
    sendCh12 mem dev &ch12Idx corruptPayload
    checkEq "badfw: flipped bit -> ChecksumFail" dev.Fw.Status FwdlStatus.ChecksumFail
    check "badfw: H2C path stays disabled on bad CRC" (not dev.Fw.H2cPathReady) "H2C ready despite bad FW"

    // 7d. Clean retry with valid firmware succeeds!
    dev.MmioWrite32(Rtw89Regs.R_AX_PCIE_HISR01, Rtw89Regs.B_AX_FWDL_ERR_INT_EN)
    dev.MmioWrite32(Rtw89Regs.R_AX_WCPU_FW_CTRL, Rtw89Regs.B_AX_WCPU_FWDL_EN)
    sendCh12 mem dev &ch12Idx hdr
    sendCh12 mem dev &ch12Idx payload
    checkEq "badfw: retry with valid FW -> WcpuFwInitRdy" dev.Fw.Status FwdlStatus.WcpuFwInitRdy
    check "badfw: H2C path ready after recovery" dev.Fw.H2cPathReady "H2C not ready"
    check "badfw: MAC fault cleared after recovery" (match dev.Mac.State with Fault _ -> false | _ -> true) $"state={dev.Mac.State}"

// ---------------------------------------------------------------------------
// 8. Bus master gating, DMA fault injection, SER fault & FLR reset recovery
// ---------------------------------------------------------------------------
let testFaultAndResetRecovery () =
    let mem, dev = newSetup ()
    powerOnToCmac dev
    setupRings mem dev
    dev.MmioWrite32(Rtw89Regs.R_AX_PCIE_HIMR01, Rtw89Regs.B_AX_TXDMA_ERR_INT_EN ||| Rtw89Regs.B_AX_SER_INT_EN)

    // Without Bus Master enabled, DMA fails and raises TXDMA_ERR.
    let bufAddr = TX_BUF
    mem.WriteBytes(bufAddr, [| 1uy; 2uy; 3uy; 4uy |])
    mem.WriteTxBd(ACH0_RING, 0, bufAddr, 4, Rtw89Regs.RTW89_PCI_TXBD_OPT_LS)
    dev.MmioWrite32(Rtw89Regs.R_AX_ACH0_TXBD_IDX, 1u)
    check "fault: DMA blocked when BusMaster=0" (dev.DmaErrorCount > 0 && (dev.Hisr01 &&& Rtw89Regs.B_AX_TXDMA_ERR_INT_EN) <> 0u) "DMA succeeded without bus master"
    check "fault: TXDMA_ERR IRQ asserted" dev.IrqAsserted "IRQ missing"

    // Enable Bus Master, inject DMA fault, confirm error.
    enableBusAndMem dev
    dev.MmioWrite32(Rtw89Regs.R_AX_PCIE_HISR01, 0xFFFFFFFFu)
    dev.InjectDmaFault true
    let errsBefore = dev.DmaErrorCount
    dev.MmioWrite32(Rtw89Regs.R_AX_ACH0_TXBD_IDX, 1u)
    check "fault: injected DMA fault increments error count" (dev.DmaErrorCount > errsBefore) "injected fault ignored"

    // Trigger SER fault.
    dev.TriggerSerFault "synthetic watchdog timeout"
    check "fault: SER sets HISR01 bit" ((dev.Hisr01 &&& Rtw89Regs.B_AX_SER_INT_EN) <> 0u) $"hisr01=0x{dev.Hisr01:x8}"
    check "fault: SER puts MAC in Fault" (match dev.Mac.State with Fault _ -> true | _ -> false) $"state={dev.Mac.State}"

    // Initiate PCIe FLR (bit 15 of PCIe DevCtl @ 0x78).
    dev.Pci.Write(0x78, 2, 0x8010u)
    checkEq "flr: DevCtl FLR bit self-clears" (dev.Pci.Read(0x78, 2) &&& 0x8000u) 0u
    checkEq "flr: MAC reset to PoweredOff" dev.Mac.State PoweredOff
    checkEq "flr: FW reset to InitialState" dev.Fw.Status FwdlStatus.InitialState
    checkEq "flr: HISR00 cleared" dev.Hisr00 0u
    checkEq "flr: HISR01 cleared" dev.Hisr01 0u
    check "flr: IRQ deasserted" (not dev.IrqAsserted) "IRQ stuck asserted after FLR"

    // Full recovery after FLR: power on -> setup rings -> load FW -> H2C/C2H -> TX/RX loopback.
    enableBusAndMem dev
    powerOnToCmac dev
    setupRings mem dev
    dev.LoopbackEnabled <- true
    let mutable ch12Idx = downloadValidFirmware mem dev 0x0300us
    check "recovery: FW ready after FLR" dev.Fw.IsReady "FW not ready"

    let echo = Rtw89FwFormat.buildH2c (byte Rtw89Regs.RTW89_H2C_CAT_MAC) (byte Rtw89Regs.RTW89_MAC_CLASS_CFG) (byte Rtw89Regs.RTW89_MAC_FUNC_ECHO) 0x55uy [| 0xCAuy; 0xFEuy |]
    sendCh12 mem dev &ch12Idx echo
    let _, _, _, pktType, c2h = readRxPacket mem RPQ_BUFS 0
    checkEq "recovery: C2H pkt_type" pktType Rtw89Regs.RTW89_PKT_TYPE_C2H
    checkEq "recovery: C2H echo payload" c2h.[8..] [| 0xCAuy; 0xFEuy |]

    let txFrame = [| 0x88uy; 0x42uy; 0x00uy; 0x00uy; 0xAAuy; 0xBBuy; 0xCCuy; 0xDDuy |]
    mem.WriteBytes(TX_BUF, txFrame)
    mem.WriteTxBd(ACH0_RING, 0, TX_BUF, txFrame.Length, Rtw89Regs.RTW89_PCI_TXBD_OPT_LS)
    dev.MmioWrite32(Rtw89Regs.R_AX_ACH0_TXBD_IDX, 1u)
    let _, _, _, rxType, rxFrame = readRxPacket mem RXQ_BUFS 0
    checkEq "recovery: loopback RX pkt_type" rxType Rtw89Regs.RTW89_PKT_TYPE_WIFI
    checkEq "recovery: loopback RX exact frame" rxFrame txFrame

// ---------------------------------------------------------------------------
// Driver-vs-model runtime interop helpers (drivers/network/rtw89.fs <-> Rtw89Device)
// ---------------------------------------------------------------------------
let private makeDrvBus (dev: Rtw89Device) : Rtw89.Rtw89Bus =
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

let private makeDrvDma (mem: TestHostMem) : Rtw89.Rtw89DmaOps =
    { ReadPhys = fun addr dst off len -> (mem :> IRtw89Dma).ReadPhys(addr, dst, off, len)
      WritePhys = fun addr src off len -> (mem :> IRtw89Dma).WritePhys(addr, src, off, len) }

let private makeDrvPci (dev: Rtw89Device) : Rtw89.Rtw89PciOps =
    { Read16 = fun off -> uint16 (dev.Pci.Read(off, 2))
      Write16 = fun off v -> dev.Pci.Write(off, 2, uint32 v)
      Read32 = fun off -> dev.Pci.Read(off, 4) }

let private drvUnwrap<'T> (name: string) (r: Rtw89.Rtw89Result<'T>) : 'T =
    match r with
    | Rtw89.Rtw89Ok v -> v
    | Rtw89.Rtw89Err e -> failwithf "%s unexpected error: %A" name e

let private drvInitRings (st: Rtw89.Rtw89State) =
    drvUnwrap "drv initAch0" (Rtw89.initAch0Ring st ACH0_RING TX_BUF 1024 RING_LEN)
    drvUnwrap "drv initCh12" (Rtw89.initCh12Ring st CH12_RING CH12_BUF 1024 RING_LEN)
    drvUnwrap "drv initRxq"  (Rtw89.initRxqRing  st RXQ_RING  RXQ_BUFS RX_SLOT_SZ RING_LEN)
    drvUnwrap "drv initRpq"  (Rtw89.initRpqRing  st RPQ_RING  RPQ_BUFS RX_SLOT_SZ RING_LEN)
    Rtw89.enableDma st

let private makeBeaconFrame (bssid: byte[]) (ssid: string) (channel: byte) (isProbeResp: bool) =
    let ssidBytes = Text.Encoding.ASCII.GetBytes ssid
    let buf = Array.zeroCreate<byte> (36 + 2 + ssidBytes.Length + 3)
    buf.[0] <- if isProbeResp then 0x50uy else 0x80uy
    buf.[1] <- 0x00uy
    for i in 0 .. 5 do buf.[4 + i] <- 0xFFuy
    Array.blit bssid 0 buf 10 6
    Array.blit bssid 0 buf 16 6
    Rtw89.wrU16 buf 32 100us
    Rtw89.wrU16 buf 34 0x0401us
    buf.[36] <- 0uy
    buf.[37] <- byte ssidBytes.Length
    Array.blit ssidBytes 0 buf 38 ssidBytes.Length
    let dsOff = 38 + ssidBytes.Length
    buf.[dsOff] <- 3uy
    buf.[dsOff + 1] <- 1uy
    buf.[dsOff + 2] <- channel
    buf

let private makeDataFrame (toDs: bool) (a1: byte[]) (a2: byte[]) (a3: byte[]) (seqNum: int) (payload: byte[]) =
    let buf = Array.zeroCreate<byte> (24 + 8 + payload.Length)
    buf.[0] <- 0x08uy
    buf.[1] <- if toDs then 0x01uy else 0x02uy
    Array.blit a1 0 buf 4 6
    Array.blit a2 0 buf 10 6
    Array.blit a3 0 buf 16 6
    Rtw89.wrU16 buf 22 (uint16 (seqNum <<< 4))
    buf.[24] <- 0xAAuy; buf.[25] <- 0xAAuy; buf.[26] <- 0x03uy
    buf.[30] <- 0x08uy; buf.[31] <- 0x00uy
    Array.blit payload 0 buf 32 payload.Length
    buf

// ---------------------------------------------------------------------------
// 9. Driver interop: FWDL ring-wrap streaming, early abort & timeout handling
// ---------------------------------------------------------------------------
let testDriverFwdlInterop () =
    let mem, dev = newSetup ()
    let st = Rtw89.createState (makeDrvBus dev) (makeDrvDma mem)
    drvUnwrap "drv9 probe" (Rtw89.probePci (makeDrvPci dev)) |> ignore
    checkEq "drv9: powerOn CmacEnabled" (drvUnwrap "drv9 powerOn" (Rtw89.powerOn st)) Rtw89.CmacEnabled
    let ef = drvUnwrap "drv9 efuse" (Rtw89.readEfuseInfo st)
    checkEq "drv9: default MAC" ef.MacAddr [| 0x02uy; 0xE0uy; 0x4Cuy; 0x88uy; 0x52uy; 0xAEuy |]

    // 64-bit DMA address beyond 32-bit TX/RX BD limit is rejected cleanly.
    checkEq "drv9: rejects >4GiB RXQ bufBase" (Rtw89.initRxqRing st RXQ_RING 0x100000000UL RX_SLOT_SZ RING_LEN) (Rtw89.Rtw89Err Rtw89.ErrBadDmaAddr)

    drvInitRings st

    // Bad FW magic aborts immediately after header without streaming payload chunks.
    let badHdr = Array.zeroCreate<byte> 32
    Le.put32 badHdr 0 0xDEADBEEFu
    let bigPayload = Array.init 640 (fun i -> byte ((i * 13 + 7) &&& 0xFF))
    checkEq "drv9: bad magic aborts with SecurityFail" (Rtw89.downloadFirmware st badHdr bigPayload 64) (Rtw89.Rtw89Err (Rtw89.ErrFwdlFailed Rtw89.FWDL_STS_SECURITY_FAIL))
    checkEq "drv9: bad magic streamed 0 chunks" dev.Fw.ChunkCount 0

    // Wrong cut version aborts immediately after header.
    let wrongCvHdr, _ = makeSampleFirmware 0x0101us 9u
    checkEq "drv9: wrong cv aborts with CvNotMatch" (Rtw89.downloadFirmware st wrongCvHdr bigPayload 64) (Rtw89.Rtw89Err (Rtw89.ErrFwdlFailed Rtw89.FWDL_STS_CV_NOT_MATCH))
    checkEq "drv9: wrong cv streamed 0 chunks" dev.Fw.ChunkCount 0

    // FWDL timeout when WCPU status stays stuck at FwdlOngoing.
    let stuckOngoingBus =
        { st.Bus with
            Read32 = fun off ->
                if off = Rtw89.R_AX_WCPU_FW_CTRL then uint32 (Rtw89.FWDL_STS_ONGOING <<< Rtw89.B_AX_WCPU_FWDL_STS_SHIFT)
                else st.Bus.Read32 off }
    checkEq "drv9: waitFwdlStatus times out on stuck ONGOING" (Rtw89.waitFwdlStatus stuckOngoingBus Rtw89.FWDL_STS_WCPU_INIT_RDY Rtw89.B_AX_H2C_PATH_RDY 8) (Rtw89.Rtw89Err (Rtw89.ErrFwdlTimeout Rtw89.FWDL_STS_ONGOING))

    let stuckSt = Rtw89.createState stuckOngoingBus (makeDrvDma mem)
    stuckSt.Ch12.Initialized <- true
    stuckSt.Ch12.SlotSize <- 1024
    let goodHdr, goodPayload =
        let s0 = Array.init 320 (fun i -> byte ((i * 5 + 0x11) &&& 0xFF))
        let s1 = Array.init 320 (fun i -> byte ((i * 9 + 0x33) &&& 0xFF))
        Rtw89FwFormat.buildHeader (uint16 Rtw89Regs.RTW89_FW_CHIP_8852A) 1u 0x0405us [| (0x18E00000u, 1uy, s0); (0x18E10000u, 2uy, s1) |]
    checkEq "drv9: downloadFirmware errors when FWDL_PATH_RDY never asserts" (Rtw89.downloadFirmware stuckSt goodHdr goodPayload 64) (Rtw89.Rtw89Err (Rtw89.ErrFwNotReady Rtw89.FWDL_STS_ONGOING))

    // Bad CRC payload rejected cleanly and leaves H2C blocked.
    let badCrc = Array.copy goodPayload
    badCrc.[200] <- badCrc.[200] ^^^ 0x55uy
    checkEq "drv9: corrupt multi-wrap payload -> ChecksumFail" (Rtw89.downloadFirmware st goodHdr badCrc 64) (Rtw89.Rtw89Err (Rtw89.ErrFwdlFailed Rtw89.FWDL_STS_CHECKSUM_FAIL))

    // Valid 640-byte payload split into 64-byte chunks (1 hdr + 10 chunks = 11 descriptors)
    // wraps cleanly around the 8-entry CH12 ring via automatic ring-full reaping!
    drvUnwrap "drv9 valid multi-wrap fwdl" (Rtw89.downloadFirmware st goodHdr goodPayload 64)
    check "drv9: FW ready after multi-wrap FWDL" (dev.Fw.IsReady && Rtw89.isFwReady st.Bus) "FW not ready"
    checkEq "drv9: fwVersion 0x0405" dev.Fw.FwVersion 0x0405us
    checkEq "drv9: chunkCount=10 (> RING_LEN)" dev.Fw.ChunkCount 10
    checkEq "drv9: FwdlLastStatus=WCPU_INIT_RDY" st.FwdlLastStatus Rtw89.FWDL_STS_WCPU_INIT_RDY

// ---------------------------------------------------------------------------
// 10. Driver interop: H2C/C2H validation, error ACKs, timeouts & seq tracking
// ---------------------------------------------------------------------------
let testDriverH2cC2hInterop () =
    let mem, dev = newSetup ()
    let st = Rtw89.createState (makeDrvBus dev) (makeDrvDma mem)
    drvUnwrap "drv10 probe" (Rtw89.probePci (makeDrvPci dev)) |> ignore
    drvUnwrap "drv10 powerOn" (Rtw89.powerOn st) |> ignore
    drvInitRings st

    // H2C rejected before FW download completes even if FWDL_EN is set.
    Rtw89.enableFwdl st.Bus
    checkEq "drv10: H2C rejected before FW ready" (Rtw89.sendH2cCmd st Rtw89.RTW89_H2C_CAT_MAC Rtw89.RTW89_MAC_CLASS_CFG Rtw89.RTW89_MAC_FUNC_ECHO [| 1uy |]) (Rtw89.Rtw89Err Rtw89.ErrH2cNotReady)

    // Download valid firmware.
    let hdr, payload = makeSampleFirmware 0x0506us 1u
    drvUnwrap "drv10 fwdl" (Rtw89.downloadFirmware st hdr payload 128)

    // Oversized H2C payload rejected before touching CH12.
    let huge = Array.zeroCreate<byte> (Rtw89.RTW89_MAX_H2C_PAYLOAD + 1)
    checkEq "drv10: oversized H2C rejected" (Rtw89.sendH2cCmd st Rtw89.RTW89_H2C_CAT_MAC Rtw89.RTW89_MAC_CLASS_CFG Rtw89.RTW89_MAC_FUNC_ECHO huge) (Rtw89.Rtw89Err (Rtw89.ErrInvalidLength huge.Length))

    // sendH2cAndWait round-trip for ECHO + FW_INFO + SET_CHANNEL + PS_MODE.
    let echoPay = [| 0x12uy; 0x34uy; 0x56uy; 0x78uy |]
    let echoC2h = drvUnwrap "drv10 echo" (Rtw89.sendH2cAndWait st Rtw89.RTW89_H2C_CAT_MAC Rtw89.RTW89_MAC_CLASS_CFG Rtw89.RTW89_MAC_FUNC_ECHO echoPay 16)
    checkEq "drv10: echo payload" echoC2h.Payload echoPay
    check "drv10: LastC2hSeq tracked" (st.HasC2hSeq && st.LastC2hSeq = echoC2h.Seq && st.PendingH2cCount = 0) "seq tracking mismatch"

    let infoC2h = drvUnwrap "drv10 info" (Rtw89.sendH2cAndWait st Rtw89.RTW89_H2C_CAT_MAC Rtw89.RTW89_MAC_CLASS_CFG Rtw89.RTW89_MAC_FUNC_FW_INFO [||] 16)
    checkEq "drv10: info fwVersion" (Rtw89.rdU16 infoC2h.Payload 2) 0x0506us

    drvUnwrap "drv10 setch" (Rtw89.sendH2cAndWait st Rtw89.RTW89_H2C_CAT_MAC Rtw89.RTW89_MAC_CLASS_CFG Rtw89.RTW89_MAC_FUNC_SET_CHANNEL [| 149uy; 2uy |] 16) |> ignore
    checkEq "drv10: channel=149" dev.Fw.CurrentChannel 149

    // Rejected command class (0xFF) returns FW_ACK status 0x02 -> ErrC2hStatus 0x02.
    let c2hErrBefore = st.C2hErrors
    checkEq "drv10: rejected H2C class -> ErrC2hStatus 2" (Rtw89.sendH2cAndWait st Rtw89.RTW89_H2C_CAT_MAC 0xFFuy 0x01uy [||] 16) (Rtw89.Rtw89Err (Rtw89.ErrC2hStatus 2uy))
    check "drv10: C2hErrors incremented on status fail" (st.C2hErrors = c2hErrBefore + 1) $"before={c2hErrBefore} after={st.C2hErrors}"

    // Truncated H2C sent to model increments H2cInvalidCount and emits error ACK (status 0x01).
    let invBefore = dev.Fw.H2cInvalidCount
    drvUnwrap "drv10 short ch12" (Rtw89.submitCh12Packet st [| 0x01uy; 0x02uy; 0x03uy |]) |> ignore
    checkEq "drv10: model counted invalid H2C" dev.Fw.H2cInvalidCount (invBefore + 1)
    match drvUnwrap "drv10 reap inv ack" (Rtw89.reapC2h st) with
    | Some pkt ->
        check "drv10: invalid H2C ACK marked not-ok" (not (Rtw89.isC2hAckOk pkt) && pkt.Payload.[0] = 0x01uy) $"payload={Le.hex pkt.Payload}"
    | None -> check "drv10: invalid H2C ACK present" false "expected error ACK C2H"

    // Corrupt C2H packets injected on RPQ are rejected and recycled without wedging RPQ.
    let errBase = st.C2hErrors
    check "drv10: inject short C2H" (dev.InjectRawRpqPacket(Rtw89Regs.RTW89_PKT_TYPE_C2H, [| 1uy; 2uy; 3uy |])) "inject failed"
    checkEq "drv10: short C2H -> ErrBadC2h 3" (Rtw89.reapC2h st) (Rtw89.Rtw89Err (Rtw89.ErrBadC2h 3))

    let overflowC2h = Array.zeroCreate<byte> 12
    Rtw89.wrU16 overflowC2h 4 0x0040us // declared 64 > actual 12
    check "drv10: inject overflow C2H" (dev.InjectRawRpqPacket(Rtw89Regs.RTW89_PKT_TYPE_C2H, overflowC2h)) "inject failed"
    checkEq "drv10: overflow C2H -> ErrBadC2h 64" (Rtw89.reapC2h st) (Rtw89.Rtw89Err (Rtw89.ErrBadC2h 64))

    let wrongTypeC2h = Rtw89FwFormat.buildC2h 1uy 1uy 1uy 0xAAuy [| 1uy |]
    check "drv10: inject wrong pkt_type on RPQ" (dev.InjectRawRpqPacket(Rtw89Regs.RTW89_PKT_TYPE_WIFI, wrongTypeC2h)) "inject failed"
    checkEq "drv10: wrong pkt_type -> ErrBadRxDesc" (Rtw89.reapC2h st) (Rtw89.Rtw89Err Rtw89.ErrBadRxDesc)
    checkEq "drv10: C2hErrors incremented for all 3 corrupt packets" st.C2hErrors (errBase + 3)

    // RPQ recovers immediately after corrupt packets.
    let recoverEcho = drvUnwrap "drv10 recover echo" (Rtw89.sendH2cAndWait st Rtw89.RTW89_H2C_CAT_MAC Rtw89.RTW89_MAC_CLASS_CFG Rtw89.RTW89_MAC_FUNC_ECHO [| 0x99uy |] 16)
    checkEq "drv10: RPQ recovered echo payload" recoverEcho.Payload [| 0x99uy |]

    // Out-of-order C2H sequence mismatch tracking & pending queue resync.
    st.PendingH2cSeqs.[0] <- 10uy
    st.PendingH2cSeqs.[1] <- 11uy
    st.PendingH2cHead <- 0
    st.PendingH2cCount <- 2
    let oooC2h = Rtw89FwFormat.buildC2h 1uy 1uy 1uy 11uy [| 0x42uy |]
    check "drv10: inject ooo C2H seq=11" (dev.InjectRawRpqPacket(Rtw89Regs.RTW89_PKT_TYPE_C2H, oooC2h)) "inject failed"
    let oooMis = st.C2hSeqMismatches
    drvUnwrap "drv10 reap ooo" (Rtw89.reapC2h st) |> ignore
    checkEq "drv10: ooo C2H increments mismatch" st.C2hSeqMismatches (oooMis + 1)
    checkEq "drv10: ooo C2H resyncs pending queue" st.PendingH2cCount 0

    // H2C sequence wraparound 255 -> 0.
    st.NextH2cSeq <- 255uy
    let w255 = drvUnwrap "drv10 seq255" (Rtw89.sendH2cAndWait st Rtw89.RTW89_H2C_CAT_MAC Rtw89.RTW89_MAC_CLASS_CFG Rtw89.RTW89_MAC_FUNC_ECHO [| 0xFFuy |] 16)
    let w0 = drvUnwrap "drv10 seq0" (Rtw89.sendH2cAndWait st Rtw89.RTW89_H2C_CAT_MAC Rtw89.RTW89_MAC_CLASS_CFG Rtw89.RTW89_MAC_FUNC_ECHO [| 0x00uy |] 16)
    checkEq "drv10: seq wraps 255 -> 0" (w255.Seq, w0.Seq) (255uy, 0uy)

    // H2C timeout when CH12 is stopped (no C2H emitted).
    Rtw89.stopDma st
    match Rtw89.sendH2cAndWait st Rtw89.RTW89_H2C_CAT_MAC Rtw89.RTW89_MAC_CLASS_CFG Rtw89.RTW89_MAC_FUNC_ECHO [| 0x11uy |] 4 with
    | Rtw89.Rtw89Err (Rtw89.ErrH2cTimeout s) -> checkEq "drv10: timeout returns submitted seq" s 1uy
    | other -> check "drv10: timeout returns ErrH2cTimeout" false $"got {other}"
    Rtw89.enableDma st

// ---------------------------------------------------------------------------
// 11. Driver interop: TX ring full, scan beacons, wrap-around, teardown & recovery
// ---------------------------------------------------------------------------
let testDriverRingsScanAndTeardown () =
    let mem, dev = newSetup ()
    let st = Rtw89.createState (makeDrvBus dev) (makeDrvDma mem)
    drvUnwrap "drv11 probe" (Rtw89.probePci (makeDrvPci dev)) |> ignore
    drvUnwrap "drv11 powerOn" (Rtw89.powerOn st) |> ignore
    drvInitRings st

    let hdr, payload = makeSampleFirmware 0x0708us 1u
    drvUnwrap "drv11 fwdl" (Rtw89.downloadFirmware st hdr payload 128)

    // TX ring full backpressure when ACH0 is stopped.
    Rtw89.stopDma st
    let apBssid1 = [| 0x02uy; 0xAAuy; 0xBBuy; 0x00uy; 0x00uy; 0x01uy |]
    let apBssid2 = [| 0x02uy; 0xAAuy; 0xBBuy; 0x00uy; 0x00uy; 0x02uy |]
    let staMac = [| 0x02uy; 0xE0uy; 0x4Cuy; 0x88uy; 0x52uy; 0xAEuy |]
    let sampleData = makeDataFrame true apBssid1 staMac apBssid1 0 [| 0x45uy; 0x00uy; 0xDEuy; 0xADuy |]
    for i in 0 .. RING_LEN - 2 do
        drvUnwrap $"drv11 fill ach0 {i}" (Rtw89.submitTxFrame st sampleData) |> ignore
    check "drv11: ACH0 reports full at N-1" (Rtw89.isTxRingFull st st.Ach0 Rtw89.R_AX_ACH0_TXBD_IDX) "expected full"
    checkEq "drv11: pending count N-1" (Rtw89.ringPendingCount st.Ach0) (RING_LEN - 1)
    checkEq "drv11: overflow TX returns ErrRingFull" (Rtw89.submitTxFrame st sampleData) (Rtw89.Rtw89Err Rtw89.ErrRingFull)

    // Resume DMA and kick ACH0 -> drains all N-1 queued frames.
    let txBefore = dev.TxFramesCount
    Rtw89.enableDma st
    st.Bus.Write32 Rtw89.R_AX_ACH0_TXBD_IDX (uint32 st.Ach0.HostIdx)
    checkEq "drv11: resumed ACH0 drained all N-1 frames" (dev.TxFramesCount - txBefore) (RING_LEN - 1)
    checkEq "drv11: reaped all N-1 completions" (drvUnwrap "drv11 reap full" (Rtw89.reapTxCompletions st)) (RING_LEN - 1)
    checkEq "drv11: pending count 0 after reap" (Rtw89.ringPendingCount st.Ach0) 0

    // Scan H2C triggers device-emitted beacons/probe-resp onto RXQ.
    let b1 = makeBeaconFrame apBssid1 "rbt-wifi6" 36uy false
    let b2 = makeBeaconFrame apBssid2 "rbt-mesh" 149uy true
    dev.AddScanBeacon b1
    dev.AddScanBeacon b2
    checkEq "drv11: requestScan ACK chCount=11" (drvUnwrap "drv11 scan" (Rtw89.requestScan st 11uy 16)) 11uy
    let beacons = drvUnwrap "drv11 drain beacons" (Rtw89.drainScanBeacons st 8)
    checkEq "drv11: received 2 scan beacons" beacons.Length 2
    checkEq "drv11: beacon0 bssid" beacons.[0].Bssid apBssid1
    checkEq "drv11: beacon0 ssid" (Text.Encoding.ASCII.GetString beacons.[0].Ssid) "rbt-wifi6"
    checkEq "drv11: beacon0 channel" beacons.[0].Channel 36
    checkEq "drv11: beacon1 ssid" (Text.Encoding.ASCII.GetString beacons.[1].Ssid) "rbt-mesh"
    checkEq "drv11: beacon1 channel" beacons.[1].Channel 149

    // 802.11 Data frame TX/RX loopback across 3 full ring wraps (24 frames on 8-entry rings).
    dev.LoopbackEnabled <- true
    let mutable wrapOk = true
    for i in 0 .. 23 do
        let payload = Array.init (32 + i * 7) (fun j -> byte ((i * 19 + j) &&& 0xFF))
        let f = makeDataFrame true apBssid1 staMac apBssid1 i payload
        if not (Rtw89.isDataFrame f) then wrapOk <- false
        drvUnwrap $"drv11 tx {i}" (Rtw89.submitTxFrame st f) |> ignore
        if drvUnwrap $"drv11 reapTx {i}" (Rtw89.reapTxCompletions st) <> 1 then wrapOk <- false
        match drvUnwrap $"drv11 rx {i}" (Rtw89.reapRxFrame st) with
        | Some got when got = f -> ()
        | _ -> wrapOk <- false
    check "drv11: 24 802.11 data frames wrap cleanly" wrapOk "wrap loopback mismatch"
    let (wp, rp) = Rtw89.readRingPointers st Rtw89.R_AX_ACH0_TXBD_IDX
    checkEq "drv11: ACH0 WP caught up with RP" wp rp

    // RX BD repost DMA failure returns ErrDmaFailed and leaves Rxq pointers uncorrupted.
    dev.LoopbackEnabled <- false
    let testFrame = makeDataFrame false staMac apBssid1 apBssid1 99 [| 0xCAuy; 0xFEuy |]
    check "drv11: inject frame for repost fail" (dev.InjectRxFrame testFrame) "inject failed"
    let failRepostDma =
        { makeDrvDma mem with
            WritePhys = fun _ _ _ _ -> false }
    let badDmaSt = { st with Dma = failRepostDma }
    let rxNextBefore = badDmaSt.Rxq.RxNext
    let hostBefore = badDmaSt.Rxq.HostIdx
    checkEq "drv11: repost DMA fail returns ErrDmaFailed" (Rtw89.reapRxFrame badDmaSt) (Rtw89.Rtw89Err Rtw89.ErrDmaFailed)
    checkEq "drv11: repost fail preserves RxNext & HostIdx" (badDmaSt.Rxq.RxNext, badDmaSt.Rxq.HostIdx) (rxNextBefore, hostBefore)
    checkEq "drv11: repost fail increments RxErrors" badDmaSt.RxErrors 1
    // Retry with working DMA succeeds cleanly.
    checkEq "drv11: retry RX after repost fail succeeds" (drvUnwrap "drv11 retry rx" (Rtw89.reapRxFrame st)) (Some testFrame)

    // Clean teardown & shutdown.
    Rtw89.shutdown st
    check "drv11: rings uninitialized after shutdown" (not st.Ach0.Initialized && not st.Ch12.Initialized && not st.Rxq.Initialized && not st.Rpq.Initialized) "ring still initialized"
    checkEq "drv11: hardware ACH0 DESA cleared" dev.Ach0Ring.Desa 0UL
    checkEq "drv11: hardware RXQ Num cleared" (int dev.RxqRing.Num) 0
    checkEq "drv11: HIMR00 cleared" dev.Himr00 0u
    checkEq "drv11: MAC PoweredOff after shutdown" dev.Mac.State PoweredOff

    // Full re-init after shutdown works end-to-end.
    drvUnwrap "drv11 reopen powerOn" (Rtw89.powerOn st) |> ignore
    drvInitRings st
    drvUnwrap "drv11 reopen fwdl" (Rtw89.downloadFirmware st hdr payload 128)
    let postShutEcho = drvUnwrap "drv11 reopen echo" (Rtw89.sendH2cAndWait st Rtw89.RTW89_H2C_CAT_MAC Rtw89.RTW89_MAC_CLASS_CFG Rtw89.RTW89_MAC_FUNC_ECHO [| 0x5Auy; 0xA5uy |] 16)
    checkEq "drv11: post-shutdown echo payload" postShutEcho.Payload [| 0x5Auy; 0xA5uy |]
    dev.LoopbackEnabled <- true
    drvUnwrap "drv11 reopen tx" (Rtw89.submitTxFrame st testFrame) |> ignore
    checkEq "drv11: post-shutdown data loopback" (drvUnwrap "drv11 reopen rx" (Rtw89.reapRxFrame st)) (Some testFrame)

[<EntryPoint>]
let main _ =
    testPciProbe ()
    testPowerOnSequence ()
    testPhysicalEfuse ()
    testFwDownload ()
    testH2cC2hRoundTrip ()
    testTxRxDmaAndIrq ()
    testBadFirmwareFaults ()
    testFaultAndResetRecovery ()
    testDriverFwdlInterop ()
    testDriverH2cC2hInterop ()
    testDriverRingsScanAndTeardown ()

    printfn ""
    printfn "Summary: %d passed, %d failed" passed failed
    if failed = 0 then 0 else 1
