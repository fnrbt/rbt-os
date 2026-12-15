/// Model-served PCI configuration bytes of the AX211 CNVi function (00:14.3),
/// matching a real ADL-P `lspci -vv` dump: PM v3 at 0xC8, MSI at 0xD0 (host
/// built, 1 vector, 64-bit, not maskable), PCIe v2 Root Complex Integrated
/// Endpoint at 0x40 (FLR+, LTR+), MSI-X at 0x80 (host built, 16 vectors,
/// table BAR0+0x2000, PBA BAR0+0x3000), extended caps LTR (0x100) and a
/// vendor-specific capability (0x164, ID 0x0010 rev 0 len 0x14).
namespace FakeWifi

open System

type PciConfig(onFlr: unit -> unit, onPowerState: int -> int -> unit) =
    let cfg = Array.zeroCreate<byte> 4096
    let wmask = Array.zeroCreate<byte> 4096
    let w1c = Array.zeroCreate<byte> 4096
    let put16 o (v: int) = cfg.[o] <- byte v; cfg.[o + 1] <- byte (v >>> 8)
    let put32 o (v: uint32) = for i in 0 .. 3 do cfg.[o + i] <- byte (v >>> (8 * i))
    let rw16 o (m: int) = wmask.[o] <- byte m; wmask.[o + 1] <- byte (m >>> 8)
    let rw32 o (m: uint32) = for i in 0 .. 3 do wmask.[o + i] <- byte (m >>> (8 * i))
    let w1c16 o (m: int) = w1c.[o] <- byte m; w1c.[o + 1] <- byte (m >>> 8)
    let get16 o = int cfg.[o] ||| (int cfg.[o + 1] <<< 8)
    // host-built: MSI-X 0x80..0x8B, MSI 0xD0..0xDD (64-bit, no mask: 14 bytes)
    let hostOwned off len = (off < 0x8C && off + len > 0x80) || (off < 0xDE && off + len > 0xD0)

    let init () =
        Array.Clear cfg
        Array.Clear wmask
        Array.Clear w1c
        // 0xC8 Power Management v3 -> 0x40
        cfg.[0xC8] <- 0x01uy; cfg.[0xC9] <- 0x40uy
        put16 0xCA 0xC823                // PMC: v3, DSI+, PME(D0+,D3hot+,D3cold+)
        put16 0xCC 0x0008                // PMCSR: D0, NoSoftRst+
        rw16 0xCC 0x0103
        w1c16 0xCC 0x8000
        // 0x40 PCI Express v2, Root Complex Integrated Endpoint -> end
        cfg.[0x40] <- 0x10uy; cfg.[0x41] <- 0x00uy
        put16 0x42 0x0092                // version 2, device/port type 9 (RCiEP)
        put32 0x44 0x10000000u           // DevCap: MPS 128, ExtTag-, RBE-, FLReset+
        put16 0x48 0x0C10                // DevCtl: RlxdOrd+ AuxPwr+ NoSnoop+, MPS 128, MRRS 128
        rw16 0x48 0x7CFF
        put16 0x4A 0x0010                // DevSta: AuxPwr+
        w1c16 0x4A 0x000F
        put32 0x64 0x00080812u           // DevCap2: CTO range B, TimeoutDis+, LTR+, OBFF via WAKE#
        put16 0x68 0x0005                // DevCtl2: CTO 16ms-55ms
        rw16 0x68 0x061F                 // incl. LTR enable (bit 10), OBFF
        // 0x100 LTR -> 0x164
        put32 0x100 0x16410018u
        rw32 0x104 0x1FFF1FFFu
        // 0x164 Vendor specific: ID 0x0010 rev 0 len 0x14 -> end
        put32 0x164 0x0001000Bu
        put32 0x168 0x01400010u

    do init ()

    member _.Reset() = init ()
    member _.PowerState = get16 0xCC &&& 3
    member _.LtrEnabled = (get16 0x68 &&& 0x400) <> 0

    member _.Read(off: int, len: int) : uint32 option =
        if off < 0x40 || off + len > 4096 || hostOwned off len then None
        else
            let mutable v = 0u
            for i in 0 .. len - 1 do v <- v ||| (uint32 cfg.[off + i] <<< (8 * i))
            Some v

    member _.Write(off: int, len: int, value: uint32) =
        if off >= 0x40 && off + len <= 4096 && not (hostOwned off len) then
            let oldPs = get16 0xCC &&& 3
            let flr = off <= 0x49 && off + len > 0x49 && (value >>> (8 * (0x49 - off))) &&& 0x80u <> 0u
            for i in 0 .. len - 1 do
                let o = off + i
                let b = byte (value >>> (8 * i))
                cfg.[o] <- (cfg.[o] &&& ~~~wmask.[o]) ||| (b &&& wmask.[o])
                cfg.[o] <- cfg.[o] &&& ~~~(b &&& w1c.[o])
            let ps = get16 0xCC &&& 3
            if ps = 1 || ps = 2 then put16 0xCC ((get16 0xCC &&& ~~~3) ||| oldPs)
            elif ps <> oldPs then onPowerState oldPs ps
            if flr then onFlr ()
