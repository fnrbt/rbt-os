/// PCIe configuration space model for Realtek RTL8852AE (10ec:8852).
/// Exposes standard Type 0 header, 64-bit BAR2 (1 MiB MMIO), PM v3, MSI
/// (64-bit maskable), PCIe v2 Endpoint (FLR+, LTR+), MSI-X, and AER/LTR
/// extended capabilities.
namespace FakeRtw89

open System

type Rtw89Pci(onFlr: unit -> unit, onPowerState: int -> int -> unit, onBusMasterChanged: bool -> unit) =
    let cfg = Array.zeroCreate<byte> 4096
    let wmask = Array.zeroCreate<byte> 4096
    let w1c = Array.zeroCreate<byte> 4096
    let mutable bar2SizeProbeLo = false
    let mutable bar2SizeProbeHi = false
    let mutable bar2Base = 0UL

    let bar2MaskLo = uint32 (~~~(Rtw89Regs.BAR2_SIZE - 1UL) &&& 0xFFFFFFFFUL)
    let bar2MaskHi = uint32 (~~~(Rtw89Regs.BAR2_SIZE - 1UL) >>> 32)
    let bar2Flags  = 0x4u // 64-bit, non-prefetchable memory BAR

    let put16 o (v: int) =
        cfg.[o] <- byte v
        cfg.[o + 1] <- byte (v >>> 8)

    let put32 o (v: uint32) =
        for i in 0 .. 3 do
            cfg.[o + i] <- byte (v >>> (8 * i))

    let get16 o = int cfg.[o] ||| (int cfg.[o + 1] <<< 8)

    let get32 o =
        uint32 cfg.[o]
        ||| (uint32 cfg.[o + 1] <<< 8)
        ||| (uint32 cfg.[o + 2] <<< 16)
        ||| (uint32 cfg.[o + 3] <<< 24)

    let rw16 o (m: int) =
        wmask.[o] <- byte m
        wmask.[o + 1] <- byte (m >>> 8)

    let rw32 o (m: uint32) =
        for i in 0 .. 3 do
            wmask.[o + i] <- byte (m >>> (8 * i))

    let w1c16 o (m: int) =
        w1c.[o] <- byte m
        w1c.[o + 1] <- byte (m >>> 8)

    let init () =
        Array.Clear cfg
        Array.Clear wmask
        Array.Clear w1c
        bar2SizeProbeLo <- false
        bar2SizeProbeHi <- false
        bar2Base <- 0UL

        // Type 0 header.
        put16 0x00 (int Rtw89Regs.PCI_VENDOR_ID_REALTEK)
        put16 0x02 (int Rtw89Regs.PCI_DEVICE_ID_RTL8852AE)
        put16 0x04 0x0000                    // Command: disabled at reset
        rw16  0x04 0x0547                    // IO/MEM/BM/MWI/PERR/SERR/INTxDisable
        put16 0x06 0x0010                    // Status: Capabilities List
        w1c16 0x06 0xF900
        put32 0x08 (Rtw89Regs.PCI_CLASS_NET_OTHER <<< 8) // rev 0x00, class 0x028000
        cfg.[0x0E] <- 0x00uy                 // Header Type 0 (single function)

        // BAR2: 64-bit non-prefetchable MMIO, 1 MiB (BAR2_L @ 0x18, BAR2_H @ 0x1C).
        put32 0x18 bar2Flags
        put32 0x1C 0u

        // Subsystem IDs.
        put16 0x2C (int Rtw89Regs.PCI_VENDOR_ID_REALTEK)
        put16 0x2E (int Rtw89Regs.PCI_DEVICE_ID_RTL8852AE)

        cfg.[0x34] <- 0x40uy                 // Capabilities pointer -> PM
        cfg.[0x3C] <- 0x00uy                 // Interrupt Line (RW)
        wmask.[0x3C] <- 0xFFuy
        cfg.[0x3D] <- 0x01uy                 // Interrupt Pin: INTA#

        // 0x40: Power Management v3 -> 0x50
        cfg.[0x40] <- 0x01uy
        cfg.[0x41] <- 0x50uy
        put16 0x42 0xC823                    // PMC: v3, DSI, PME D0/D3hot/D3cold
        put16 0x44 0x0008                    // PMCSR: D0, NoSoftRst+
        rw16  0x44 0x0103
        w1c16 0x44 0x8000

        // 0x50: MSI capability (64-bit, per-vector masking, 1 vector) -> 0x70
        cfg.[0x50] <- 0x05uy
        cfg.[0x51] <- 0x70uy
        put16 0x52 0x0180                    // MsgCtl: 64-bit+, PerVectorMask+, MMC=0 (1 vec)
        rw16  0x52 0x0071                    // MSI Enable + MME
        rw32  0x54 0xFFFFFFFCu               // MsgAddr Low
        rw32  0x58 0xFFFFFFFFu               // MsgAddr High
        rw16  0x5C 0xFFFF                    // MsgData
        rw32  0x60 0xFFFFFFFFu               // Mask Bits

        // 0x70: PCIe v2 Endpoint capability (FLR+, LTR+) -> 0xB0
        cfg.[0x70] <- 0x10uy
        cfg.[0x71] <- 0xB0uy
        put16 0x72 0x0002                    // PCIe Cap v2, Endpoint
        put32 0x74 0x10008001u               // DevCap: MPS 256, FLReset+
        put16 0x78 0x0010                    // DevCtl: RlxdOrd+
        rw16  0x78 0xFFFF                    // includes Initiate FLR bit 15
        put16 0x7A 0x0000                    // DevSta
        w1c16 0x7A 0x000F
        put32 0x7C 0x0003FC12u               // LinkCap: Gen1/Gen2 x1, ASPM L0s/L1
        put16 0x80 0x0000                    // LinkCtl
        rw16  0x80 0x01FB
        put16 0x82 0x1011                    // LinkSta: 2.5 GT/s x1
        put32 0x94 0x00000810u               // DevCap2: LTR+
        put16 0x98 0x0000                    // DevCtl2
        rw16  0x98 0x041F                    // LTR enable bit 10

        // 0xB0: MSI-X capability (16 vectors, table BAR2+0xF0000, PBA BAR2+0xF8000) -> end
        cfg.[0xB0] <- 0x11uy
        cfg.[0xB1] <- 0x00uy
        put16 0xB2 0x000F                    // Table Size = 16 (encoded N-1 = 15)
        rw16  0xB2 0xC000                    // MSI-X Enable (bit 15), Function Mask (bit 14)
        put32 0xB4 (0x000F0000u ||| 2u)      // Table offset 0xF0000 in BAR2
        put32 0xB8 (0x000F8000u ||| 2u)      // PBA offset 0xF8000 in BAR2

        // 0x100: Extended Cap AER -> 0x148
        put32 0x100 0x14810001u
        // 0x148: Extended Cap LTR -> end
        put32 0x148 0x00010018u
        rw32  0x14C 0x1FFF1FFFu

    do init ()

    member _.Reset() = init ()
    member _.VendorId = uint16 (get16 0x00)
    member _.DeviceId = uint16 (get16 0x02)
    member _.ClassCode = get32 0x08 >>> 8
    member _.Command = uint16 (get16 0x04)
    member _.MemoryEnabled = (get16 0x04 &&& 0x0002) <> 0
    member _.BusMasterEnabled = (get16 0x04 &&& 0x0004) <> 0
    member _.IntxDisabled = (get16 0x04 &&& 0x0400) <> 0
    member _.MsiEnabled = (get16 0x52 &&& 0x0001) <> 0
    member _.MsixEnabled = (get16 0xB2 &&& 0x8000) <> 0
    member _.PowerState = get16 0x44 &&& 3
    member _.Bar2Address = bar2Base
    member _.Bar2Size = Rtw89Regs.BAR2_SIZE

    member _.Read(off: int, len: int) : uint32 =
        if off < 0 || len <= 0 || off + len > 4096 then 0u
        elif off = 0x18 && len = 4 && bar2SizeProbeLo then
            bar2MaskLo ||| bar2Flags
        elif off = 0x1C && len = 4 && bar2SizeProbeHi then
            bar2MaskHi
        else
            let mutable v = 0u
            for i in 0 .. len - 1 do
                v <- v ||| (uint32 cfg.[off + i] <<< (8 * i))
            v

    member _.Write(off: int, len: int, value: uint32) =
        if off >= 0 && len > 0 && off + len <= 4096 then
            // Handle BAR2 sizing probe and base address assignment.
            if off = 0x18 && len = 4 then
                if value = 0xFFFFFFFFu then
                    bar2SizeProbeLo <- true
                else
                    bar2SizeProbeLo <- false
                    let lo = value &&& bar2MaskLo
                    put32 0x18 (lo ||| bar2Flags)
                    bar2Base <- (bar2Base &&& 0xFFFFFFFF00000000UL) ||| uint64 lo
            elif off = 0x1C && len = 4 then
                if value = 0xFFFFFFFFu then
                    bar2SizeProbeHi <- true
                else
                    bar2SizeProbeHi <- false
                    put32 0x1C value
                    bar2Base <- (bar2Base &&& 0x00000000FFFFFFFFUL) ||| (uint64 value <<< 32)
            else
                let oldBm = (get16 0x04 &&& 0x0004) <> 0
                let oldPs = get16 0x44 &&& 3
                let flr =
                    off <= 0x79 && off + len > 0x79
                    && ((value >>> (8 * (0x79 - off))) &&& 0x80u) <> 0u

                for i in 0 .. len - 1 do
                    let o = off + i
                    let b = byte (value >>> (8 * i))
                    cfg.[o] <- (cfg.[o] &&& ~~~wmask.[o]) ||| (b &&& wmask.[o])
                    cfg.[o] <- cfg.[o] &&& ~~~(b &&& w1c.[o])

                // Clear Initiate FLR bit (self-clearing).
                if flr then
                    cfg.[0x79] <- cfg.[0x79] &&& 0x7Fuy
                    onFlr ()

                let newBm = (get16 0x04 &&& 0x0004) <> 0
                if newBm <> oldBm then
                    onBusMasterChanged newBm

                let newPs = get16 0x44 &&& 3
                if newPs = 1 || newPs = 2 then
                    put16 0x44 ((get16 0x44 &&& ~~~3) ||| oldPs)
                elif newPs <> oldPs then
                    onPowerState oldPs newPs
