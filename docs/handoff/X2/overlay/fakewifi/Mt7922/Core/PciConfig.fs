/// Model-served PCI configuration bytes (0x40..0xFFF) for the MT7922, after
/// real `lspci -v` output of 14c3:0616:
///   [80] Express Endpoint, [e0] MSI Count=1/32 Maskable+ 64bit+ (host-built),
///   [f8] Power Management v3, [100] Vendor Specific ID=1556 Rev=1 Len=008,
///   [108] LTR, [110] L1 PM Substates, [200] AER.
/// BAR0 1 MiB 64-bit prefetchable, BAR2 32 KiB 64-bit non-prefetchable.
namespace FakeWifi.Mt7922

open System

type PciConfig(onPowerState: int -> int -> unit) =
    let cfg = Array.zeroCreate<byte> 4096
    let wmask = Array.zeroCreate<byte> 4096
    let w1c = Array.zeroCreate<byte> 4096
    let put16 o (v: int) = cfg.[o] <- byte v; cfg.[o + 1] <- byte (v >>> 8)
    let put32 o (v: uint32) = for i in 0 .. 3 do cfg.[o + i] <- byte (v >>> (8 * i))
    let rw16 o (m: int) = wmask.[o] <- byte m; wmask.[o + 1] <- byte (m >>> 8)
    let rw32 o (m: uint32) = for i in 0 .. 3 do wmask.[o + i] <- byte (m >>> (8 * i))
    let w1c16 o (m: int) = w1c.[o] <- byte m; w1c.[o + 1] <- byte (m >>> 8)
    let w1c32 o (m: uint32) = for i in 0 .. 3 do w1c.[o + i] <- byte (m >>> (8 * i))
    let get16 o = int cfg.[o] ||| (int cfg.[o + 1] <<< 8)

    let init () =
        Array.Clear cfg
        Array.Clear wmask
        Array.Clear w1c
        // 0x80 PCI Express v2 endpoint -> 0xF8
        cfg.[0x80] <- 0x10uy; cfg.[0x81] <- 0xF8uy
        put16 0x82 0x0002
        put32 0x84 0x00008FC0u           // DevCap: MPS 128, L0s/L1 unlimited, RBE, no FLR
        put16 0x88 0x2810                // DevCtl: MRRS 512, MPS 128, RO, NS
        rw16 0x88 0x7CFF
        put16 0x8A 0x0010                // DevSta: AUX power
        w1c16 0x8A 0x000F
        put32 0x8C 0x0047AC12u           // LnkCap: 5 GT/s x1, ASPM L0s+L1, L0s<2us L1<8us, ClockPM
        put16 0x90 0x0040                // LnkCtl: common clock
        rw16 0x90 0x0FC3
        put16 0x92 0x1012                // LnkSta: 5 GT/s x1, slot clock
        put32 0xA4 0x00080812u           // DevCap2: completion timeout A/B, LTR, OBFF
        rw16 0xA8 0x043F
        put32 0xAC 0x00000006u           // LnkCap2: 2.5 + 5 GT/s
        put16 0xB0 0x0002
        rw16 0xB0 0x003F
        // 0xF8 Power Management v3 -> end
        cfg.[0xF8] <- 0x01uy; cfg.[0xF9] <- 0x00uy
        put16 0xFA 0xC803                // PMC v3, PME from D3hot/D3cold
        put16 0xFC 0x0008                // PMCSR: D0, No_Soft_Reset
        rw16 0xFC 0x0103
        w1c16 0xFC 0x8000
        // 0x100 Vendor Specific (ID 0x1556 rev 1 len 8) -> 0x108
        put32 0x100 (0x10810000u ||| 0x000Bu)
        put32 0x104 (0x00811556u)
        // 0x108 LTR -> 0x110
        put32 0x108 (0x11010018u)
        rw32 0x10C 0x1FFF1FFFu
        // 0x110 L1 PM Substates -> 0x200
        put32 0x110 (0x2001001Eu)
        put32 0x114 0x0028281Fu
        rw32 0x118 0xFFFFFF0Fu
        rw32 0x11C 0x000000FBu
        // 0x200 AER v1 -> end
        put32 0x200 (0x00010001u)
        w1c32 0x204 0x03FFF030u
        rw32 0x208 0x03FFF030u
        put32 0x20C 0x00462030u
        rw32 0x20C 0x03FFF030u
        w1c32 0x210 0x0000F1C1u
        put32 0x214 0x00002000u
        rw32 0x214 0x0000F1C1u
        put32 0x218 0x000000A0u
        rw32 0x218 0x00000140u

    do init ()

    /// Host-built MSI capability bytes (0xe0, 64-bit + per-vector mask = 0x18 bytes).
    static member MsiOff = 0xE0
    static member MsiEnd = 0xF8
    member _.Reset() = init ()
    member _.PowerState = get16 0xFC &&& 3
    /// PMCSR.PME_En (bit 8), set by the host when it allows this function to wake the system.
    member _.PmeEnabled = get16 0xFC &&& 0x100 <> 0
    /// Wake event: PMCSR.PME_Status (bit 15, RW1C) is set when PME_En allows it; true = PME# asserted.
    member _.AssertPme() =
        if get16 0xFC &&& 0x100 <> 0 then
            put16 0xFC (get16 0xFC ||| 0x8000)
            true
        else false
    member _.ModelCapHead = 0x80

    member _.Read(off: int, len: int) : uint32 option =
        if off < 0x40 || off + len > 4096 || (off < PciConfig.MsiEnd && off + len > PciConfig.MsiOff) then None
        else
            let mutable v = 0u
            for i in 0 .. len - 1 do v <- v ||| (uint32 cfg.[off + i] <<< (8 * i))
            Some v

    member _.Write(off: int, len: int, value: uint32) =
        if off >= 0x40 && off + len <= 4096 && not (off < PciConfig.MsiEnd && off + len > PciConfig.MsiOff) then
            let oldPs = get16 0xFC &&& 3
            for i in 0 .. len - 1 do
                let o = off + i
                let b = byte (value >>> (8 * i))
                cfg.[o] <- (cfg.[o] &&& ~~~wmask.[o]) ||| (b &&& wmask.[o])
                cfg.[o] <- cfg.[o] &&& ~~~(b &&& w1c.[o])
            let ps = get16 0xFC &&& 3
            if ps = 1 || ps = 2 then put16 0xFC ((get16 0xFC &&& ~~~3) ||| oldPs)
            elif ps <> oldPs then onPowerState oldPs ps
