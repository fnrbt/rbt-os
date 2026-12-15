/// Model-served PCI configuration bytes (0x40..0xFFF): Power Management,
/// PCI Express v2 endpoint, and the PCIe extended capabilities of a real
/// I226 (AER, Device Serial Number, LTR, PTM, L1 PM Substates).  The QEMU
/// host builds MSI (0x50) and MSI-X (0x70) itself.
namespace FakeNic

open System

type PciConfig(mac: byte[], onFlr: unit -> unit, onPowerState: int -> int -> unit) =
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
        // 0x40 Power Management v3 -> 0xA0
        cfg.[0x40] <- 0x01uy; cfg.[0x41] <- 0xA0uy
        put16 0x42 0xC823                // PMC: v3, DSI, PME from D0/D3hot/D3cold
        put16 0x44 0x0008                // PMCSR: D0, No_Soft_Reset
        rw16 0x44 0x0103                 // PowerState, PME_En
        w1c16 0x44 0x8000                // PME_Status
        // 0xA0 PCI Express v2, endpoint -> end of list
        cfg.[0xA0] <- 0x10uy; cfg.[0xA1] <- 0x00uy
        put16 0xA2 0x0002
        put32 0xA4 0x10008CC2u           // DevCap: MPS 512, L0s/L1 lat, RBE, FLR
        put16 0xA8 0x2810                // DevCtl: MRRS 512, MPS 128, RO, NS
        rw16 0xA8 0x7CFF                 // (bit 15 = Initiate FLR, handled on write)
        put16 0xAA 0x0010                // DevSta: AUX power detected
        w1c16 0xAA 0x000F
        put32 0xAC 0x00477C12u           // LinkCap: 5 GT/s x1, ASPM L0s/L1, clock PM
        put16 0xB0 0x0040                // LinkCtl: common clock
        rw16 0xB0 0x0FC3
        put16 0xB2 0x1012                // LinkSta: 5 GT/s x1, slot clock
        put32 0xC4 0x00000810u           // DevCap2: LTR, completion timeout disable
        rw16 0xC8 0x043F                 // DevCtl2 (incl. LTR enable bit 10)
        put32 0xCC 0x00000006u           // LinkCap2: 2.5 + 5 GT/s
        put16 0xD0 0x0002                // LinkCtl2: target 5 GT/s
        rw16 0xD0 0x003F
        // 0x100 AER v2 -> 0x140
        put32 0x100 (0x14020001u)
        w1c32 0x104 0x03FFF030u          // uncorrectable status
        rw32 0x108 0x03FFF030u           // uncorrectable mask
        put32 0x10C 0x00462030u          // uncorrectable severity (defaults)
        rw32 0x10C 0x03FFF030u
        w1c32 0x110 0x0000F1C1u          // correctable status
        put32 0x114 0x00002000u          // correctable mask: advisory non-fatal
        rw32 0x114 0x0000F1C1u
        put32 0x118 0x000000A0u          // ECRC gen/check capable
        rw32 0x118 0x00000140u
        // 0x140 Device Serial Number -> 0x1C0  (MAC-derived, as Intel NICs report)
        put32 0x140 (0x1C010003u)
        put32 0x144 (uint32 mac.[5] ||| (uint32 mac.[4] <<< 8) ||| (uint32 mac.[3] <<< 16) ||| (0xFEu <<< 24))
        put32 0x148 (0xFFu ||| (uint32 mac.[2] <<< 8) ||| (uint32 mac.[1] <<< 16) ||| (uint32 mac.[0] <<< 24))
        // 0x1C0 LTR -> 0x1F0
        put32 0x1C0 (0x1F010018u)
        rw32 0x1C4 0x1FFF1FFFu
        // 0x1F0 PTM -> 0x1E0
        put32 0x1F0 (0x1E01001Fu)
        put32 0x1F4 0x00000401u          // requester capable, local clock granularity 4 ns
        rw32 0x1F8 0x0000FF03u           // enable, root select, effective granularity
        // 0x1E0 L1 PM Substates -> end
        put32 0x1E0 (0x0001001Eu)
        put32 0x1E4 0x0028281Fu          // PCI-PM L1.2/L1.1, ASPM L1.2/L1.1, L1SS; Tcommon/Tpower
        rw32 0x1E8 0xFFFFFF0Fu
        rw32 0x1EC 0x000000FBu

    do init ()

    member _.Reset() = init ()
    member _.PowerState = get16 0x44 &&& 3
    member _.PtmEnabled = cfg.[0x1F8] &&& 1uy <> 0uy
    member _.BusMasterHint = 0

    member _.Read(off: int, len: int) : uint32 option =
        if off < 0x40 || off + len > 4096 || (off < 0x7C && off + len > 0x50) then None   // host-built MSI/MSI-X
        else
            let mutable v = 0u
            for i in 0 .. len - 1 do v <- v ||| (uint32 cfg.[off + i] <<< (8 * i))
            Some v

    member _.Write(off: int, len: int, value: uint32) =
        if off >= 0x40 && off + len <= 4096 && not (off < 0x7C && off + len > 0x50) then
            let oldPs = get16 0x44 &&& 3
            let flr = off <= 0xA9 && off + len > 0xA9 && (value >>> (8 * (0xA9 - off))) &&& 0x80u <> 0u
            for i in 0 .. len - 1 do
                let o = off + i
                let b = byte (value >>> (8 * i))
                cfg.[o] <- (cfg.[o] &&& ~~~wmask.[o]) ||| (b &&& wmask.[o])
                cfg.[o] <- cfg.[o] &&& ~~~(b &&& w1c.[o])
            let ps = get16 0x44 &&& 3
            // Only D0 and D3hot are supported; others are ignored (stay put).
            if ps = 1 || ps = 2 then put16 0x44 ((get16 0x44 &&& ~~~3) ||| oldPs)
            elif ps <> oldPs then onPowerState oldPs ps
            if flr then onFlr ()
