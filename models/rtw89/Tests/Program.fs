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

let private efuseReadByte (dev: Rtw89Device) (addr: int) : uint32 * byte =
    let cmd = uint32 (addr &&& 0x7FF) <<< Rtw89Regs.B_AX_EF_ADDR_SHIFT
    dev.MmioWrite32(Rtw89Regs.R_AX_EFUSE_CTRL, cmd)
    let res = dev.MmioRead32(Rtw89Regs.R_AX_EFUSE_CTRL)
    res, byte (res &&& Rtw89Regs.B_AX_EF_DATA_MASK)

let private efuseWriteByte (dev: Rtw89Device) (addr: int) (value: byte) =
    let cmd =
        (1u <<< Rtw89Regs.B_AX_EF_MODE_SEL_SHIFT)
        ||| (uint32 (addr &&& 0x7FF) <<< Rtw89Regs.B_AX_EF_ADDR_SHIFT)
        ||| uint32 value
    dev.MmioWrite32(Rtw89Regs.R_AX_EFUSE_CTRL, cmd)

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
// 3. EFUSE MAC address read/write
// ---------------------------------------------------------------------------
let testEfuse () =
    let _, dev = newSetup ()
    checkEq "efuse: autoload ok" (dev.MmioRead32 Rtw89Regs.R_AX_AUTOLOAD_CFG &&& Rtw89Regs.B_AX_AUTOLOAD_OK) Rtw89Regs.B_AX_AUTOLOAD_OK

    let r0, sig1 = efuseReadByte dev 0x01
    check "efuse: RDY+COMP set on read" ((r0 &&& (Rtw89Regs.B_AX_EF_RDY ||| Rtw89Regs.B_AX_EF_COMP_RESULT)) = (Rtw89Regs.B_AX_EF_RDY ||| Rtw89Regs.B_AX_EF_COMP_RESULT)) $"ctrl=0x{r0:x8}"
    checkEq "efuse: signature byte 0" (dev.Mac.ReadEfuseByte 0x00) 0x29uy
    checkEq "efuse: signature byte 1" sig1 0x81uy

    let mac = [| for i in 0 .. 5 -> snd (efuseReadByte dev (0x0A + i)) |]
    checkEq "efuse: default MAC address" (Le.mac mac 0) "02:e0:4c:88:52:ae"

    // Write & read back custom byte at offset 0x40.
    efuseWriteByte dev 0x40 0xA7uy
    let _, rb = efuseReadByte dev 0x40
    checkEq "efuse: write/read back custom byte" rb 0xA7uy

    // Update MAC address via API and verify EFUSE read sees it.
    dev.Mac.SetMacAddress([| 0x02uy; 0x11uy; 0x22uy; 0x33uy; 0x44uy; 0x55uy |])
    let mac2 = [| for i in 0 .. 5 -> snd (efuseReadByte dev (0x0A + i)) |]
    checkEq "efuse: updated MAC address" (Le.mac mac2 0) "02:11:22:33:44:55"

// ---------------------------------------------------------------------------
// 3b. Physical EFUSE, accessed exactly as Linux rtw89 does (efuse.c)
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

    // MACs with erased bytes/words exercise word enables and re-provisioning.
    for mac, text in
        [ [| 0x02uy; 0x11uy; 0x22uy; 0x33uy; 0x44uy; 0x55uy |], "02:11:22:33:44:55"
          [| 0x02uy; 0xFFuy; 0xFFuy; 0xFFuy; 0xFFuy; 0x01uy |], "02:ff:ff:ff:ff:01" ] do
        dev.Mac.SetMacAddress mac
        let l = decodeLikeLinux (physDump dev 0 1216)
        checkEq $"efuse phys: re-provisioned MAC {text}" (Le.mac l 0x400) text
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

[<EntryPoint>]
let main _ =
    testPciProbe ()
    testPowerOnSequence ()
    testEfuse ()
    testPhysicalEfuse ()
    testFwDownload ()
    testH2cC2hRoundTrip ()
    testTxRxDmaAndIrq ()
    testBadFirmwareFaults ()
    testFaultAndResetRecovery ()

    printfn ""
    printfn "Summary: %d passed, %d failed" passed failed
    if failed = 0 then 0 else 1
