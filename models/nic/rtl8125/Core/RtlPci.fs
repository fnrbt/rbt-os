/// Model-served PCI configuration bytes of the RTL8125B (0x40..0xFFF):
/// Power Management at 0x40 (PME from every D-state, NoSoftRst), PCI Express
/// v2 endpoint at 0x70, and the extended capabilities AER (0x100), Device
/// Serial Number (0x168), LTR (0x204) and L1 PM Substates (0x20C), plus the
/// Realtek-specific ASPM entry latency byte at 0x70F.  The QEMU host builds
/// MSI (0x50, 64-bit, maskable) and MSI-X (0xB0, 32 vectors in BAR4).
namespace FakeNic.Rtl

open System

type RtlPciConfig(onPowerState: int -> int -> unit) =
    let cfg = Array.zeroCreate<byte> 4096
    let wmask = Array.zeroCreate<byte> 4096
    let w1c = Array.zeroCreate<byte> 4096
    let mutable command = 0
    let put16 o (v: int) = cfg.[o] <- byte v; cfg.[o + 1] <- byte (v >>> 8)
    let put32 o (v: uint32) = for i in 0 .. 3 do cfg.[o + i] <- byte (v >>> (8 * i))
    let rw8 o (m: int) = wmask.[o] <- byte m
    let rw16 o (m: int) = wmask.[o] <- byte m; wmask.[o + 1] <- byte (m >>> 8)
    let rw32 o (m: uint32) = for i in 0 .. 3 do wmask.[o + i] <- byte (m >>> (8 * i))
    let w1c16 o (m: int) = w1c.[o] <- byte m; w1c.[o + 1] <- byte (m >>> 8)
    let w1c32 o (m: uint32) = for i in 0 .. 3 do w1c.[o + i] <- byte (m >>> (8 * i))
    let get16 o = int cfg.[o] ||| (int cfg.[o + 1] <<< 8)
    let hostOwned off len = off < 0x40 || (off < 0x68 && off + len > 0x50) || (off < 0xBC && off + len > 0xB0)

    let init () =
        Array.Clear cfg
        Array.Clear wmask
        Array.Clear w1c
        // 0x40 Power Management v3 -> 0x70
        cfg.[0x40] <- 0x01uy; cfg.[0x41] <- 0x70uy
        put16 0x42 0xFFC3                // v3, D1/D2, AuxCurrent 375 mA, PME from D0/D1/D2/D3hot/D3cold
        put16 0x44 0x0008                // PMCSR: D0, No_Soft_Reset
        rw16 0x44 0x0103                 // PowerState, PME_En
        w1c16 0x44 0x8000                // PME_Status
        // 0x70 PCI Express v2 endpoint, MSI message 1 -> end (host MSI-X at 0xB0 is chained by the host)
        cfg.[0x70] <- 0x10uy; cfg.[0x71] <- 0x00uy
        put16 0x72 0x0202
        put32 0x74 0x00008CC1u           // DevCap: MPS 256, L0s <512ns, L1 <64us, RBE, no FLR
        put16 0x78 0x2810                // DevCtl: MRRS 512, MPS 128, relaxed ordering, no-snoop
        rw16 0x78 0x7CFF
        put16 0x7A 0x0010                // DevSta: AUX power detected
        w1c16 0x7A 0x000F
        put32 0x7C 0x00477C12u           // LinkCap: 5 GT/s x1, ASPM L0s/L1, clock PM, ASPM opt. compliance
        put16 0x80 0x0040                // LinkCtl: common clock
        rw16 0x80 0x0FC3
        put16 0x82 0x1012                // LinkSta: 5 GT/s x1, slot clock
        put32 0x94 0x0000081Fu           // DevCap2: completion timeout ABCD + disable, LTR
        rw16 0x98 0x041F
        put32 0x9C 0x00000006u           // LinkCap2: 2.5 + 5 GT/s
        put16 0xA0 0x0002
        rw16 0xA0 0x003F
        // 0x100 AER v2 -> 0x168
        put32 0x100 0x16820001u
        w1c32 0x104 0x03FFF030u
        rw32 0x108 0x03FFF030u
        put32 0x10C 0x00462030u
        rw32 0x10C 0x03FFF030u
        w1c32 0x110 0x0000F1C1u
        put32 0x114 0x00002000u
        rw32 0x114 0x0000F1C1u
        put32 0x118 0x000000A0u
        rw32 0x118 0x00000140u
        // 0x168 Device Serial Number -> 0x204   (01-00-00-00-68-4c-e0-00, as Realtek parts report)
        put32 0x168 0x20410003u
        put32 0x16C 0x684CE000u
        put32 0x170 0x01000000u
        // 0x204 LTR -> 0x20C
        put32 0x204 0x20C10018u
        rw32 0x208 0x1FFF1FFFu
        // 0x20C L1 PM Substates -> end
        put32 0x20C 0x0001001Eu
        put32 0x210 0x00FF001Fu          // PCI-PM L1.2/L1.1, ASPM L1.2/L1.1, L1SS; Tcommon/Tpower
        rw32 0x214 0xFFFFFF0Fu
        rw32 0x218 0x000000FBu
        // 0x70C..0x70F: Realtek vendor config (0x70F = L0s/L1 entry latency, r8169 writes 0x27)
        put32 0x70C 0x17000000u
        rw32 0x70C 0xFFFFFFFFu

    do init ()

    member _.Reset() =
        init ()
        command <- 0
    member _.PowerState = get16 0x44 &&& 3
    member _.PmeEnabled = get16 0x44 &&& 0x0100 <> 0
    member _.PmeStatus = get16 0x44 &&& 0x8000 <> 0
    /// The function signals PME: PME_Status latches (the OS polls / gets the PME message).
    member _.SetPmeStatus() = put16 0x44 (get16 0x44 ||| 0x8000)
    member _.BusMaster = command &&& 0x4 <> 0
    member _.MemEnabled = command &&& 0x2 <> 0
    member _.IoEnabled = command &&& 0x1 <> 0
    member _.AspmL1Enabled = get16 0x80 &&& 0x2 <> 0
    /// Raw bytes for CSI (the MAC's own window onto its config space).
    member _.CsiRead(off: int) : uint32 =
        let o = off &&& 0xFFC
        uint32 cfg.[o] ||| (uint32 cfg.[o + 1] <<< 8) ||| (uint32 cfg.[o + 2] <<< 16) ||| (uint32 cfg.[o + 3] <<< 24)
    member this.CsiWrite(off: int, v: uint32) = this.Write(off &&& 0xFFC, 4, v)

    member _.Read(off: int, len: int) : uint32 option =
        if off + len > 4096 || hostOwned off len then None
        else
            let mutable v = 0u
            for i in 0 .. len - 1 do v <- v ||| (uint32 cfg.[off + i] <<< (8 * i))
            Some v

    member _.Write(off: int, len: int, value: uint32) =
        if off <= 0x04 && off + len > 0x04 then
            let sh = 8 * (0x04 - off)
            let lo = int (value >>> sh) &&& 0xFF
            command <- (command &&& 0xFF00) ||| lo
        if off + len <= 4096 && not (hostOwned off len) then
            let oldPs = get16 0x44 &&& 3
            for i in 0 .. len - 1 do
                let o = off + i
                let b = byte (value >>> (8 * i))
                cfg.[o] <- (cfg.[o] &&& ~~~wmask.[o]) ||| (b &&& wmask.[o])
                cfg.[o] <- cfg.[o] &&& ~~~(b &&& w1c.[o])
            let ps = get16 0x44 &&& 3
            if ps <> oldPs then onPowerState oldPs ps
