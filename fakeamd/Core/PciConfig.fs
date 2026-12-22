/// Model-served PCI configuration bytes (0x40..0xFFF) of the integrated GPU
/// function: vendor-specific (0x48), Power Management (0x50), PCI Express
/// endpoint (0x64), with the host-built MSI (0xA0) and MSI-X (0xC0) in the
/// same places as on a real Raven/Picasso iGPU, then PCIe extended caps.
namespace FakeAmd

type PciConfig(?discrete: bool) =
    let discrete = defaultArg discrete false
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

    /// Host-built capability windows (MSI 64-bit + per-vector mask = 0x18 bytes, MSI-X = 12).
    static member MsiOff = 0xA0
    static member MsixOff = 0xC0
    static member HostOwned(off: int, len: int) =
        len > 0 && ((off < 0xA0 + 0x18 && off > 0xA0 - len) || (off < 0xC0 + 12 && off > 0xC0 - len))

    member _.Init() =
        System.Array.Clear cfg
        System.Array.Clear wmask
        System.Array.Clear w1c
        // 0x48 vendor-specific (AMD) -> 0x50
        cfg.[0x48] <- 0x09uy; cfg.[0x49] <- 0x50uy; cfg.[0x4A] <- 0x08uy
        // 0x50 Power Management v3 -> 0x64
        cfg.[0x50] <- 0x01uy; cfg.[0x51] <- 0x64uy
        put16 0x52 0x0603                // PMC: v3, D1+D2
        put16 0x54 0x0008                // PMCSR: D0, No_Soft_Reset
        rw16 0x54 0x0103
        w1c16 0x54 0x8000
        // 0x64 PCI Express v2, legacy endpoint (integrated, behind the GPP bridge) -> end of model list
        cfg.[0x64] <- 0x10uy; cfg.[0x65] <- 0x00uy
        put16 0x66 (if discrete then 0x0002 else 0x0012) // endpoint / legacy endpoint
        put32 0x68 0x00008FA0u           // DevCap: MPS 256, RBE, phantom 0, L0s/L1 latencies
        put16 0x6C 0x2810
        rw16 0x6C 0x7CFF
        put16 0x6E 0x0000
        w1c16 0x6E 0x000F
        put32 0x70 0x00700D03u           // LinkCap: 8 GT/s x16, ASPM L0s/L1
        put16 0x74 0x0040
        rw16 0x74 0x0FC3
        put16 0x76 0x1103                // LinkSta: 8 GT/s x16, slot clock
        put32 0x88 0x00000870u           // DevCap2: LTR, 10-bit tags compl, AtomicOp completer? no: 32/64 completer bits 7/8
        rw16 0x8C 0x047F
        put32 0x90 0x0000000Eu           // LinkCap2: 2.5/5/8 GT/s
        put16 0x94 0x0003
        rw16 0x94 0x003F
        if discrete then
            // Do not advertise the APU's ATS, PRI, PASID or AER capabilities.
            ()
        else
        // 0x100 Vendor-specific extended (AMD) -> 0x150
            put32 0x100 0x15010010u
            put32 0x104 0x01010001u
            // 0x150 AER v2 -> 0x2C0
            put32 0x150 0x2C020001u
            w1c32 0x154 0x03FFF030u
            rw32 0x158 0x03FFF030u
            put32 0x15C 0x00462030u
            rw32 0x15C 0x03FFF030u
            w1c32 0x160 0x0000F1C1u
            put32 0x164 0x00002000u
            rw32 0x164 0x0000F1C1u
            // 0x2C0 PRI -> 0x2D0
            put32 0x2C0 0x2D010013u
            put32 0x2C8 0x00000100u
            rw32 0x2CC 0xFFFFFFFFu
            // 0x2D0 PASID -> 0x2B0
            put32 0x2D0 0x2B01001Bu
            put16 0x2D4 0x1004
            rw16 0x2D6 0x0007
            // 0x2B0 ATS -> end
            put32 0x2B0 0x0001000Fu
            put16 0x2B4 0x0020
            rw16 0x2B6 0x801F

    member this.Reset() = this.Init()
    member _.PowerState = get16 0x54 &&& 3

    member _.Read(off: int, len: int) : uint32 option =
        if len <= 0 || len > 4 || off < 0x40 || off > 4096 - len || PciConfig.HostOwned(off, len) then None
        else
            let mutable v = 0u
            for i in 0 .. len - 1 do v <- v ||| (uint32 cfg.[off + i] <<< (8 * i))
            Some v

    member _.Write(off: int, len: int, value: uint32) =
        if len > 0 && len <= 4 && off >= 0x40 && off <= 4096 - len && not (PciConfig.HostOwned(off, len)) then
            for i in 0 .. len - 1 do
                let o = off + i
                let b = byte (value >>> (8 * i))
                cfg.[o] <- (cfg.[o] &&& ~~~wmask.[o]) ||| (b &&& wmask.[o])
                cfg.[o] <- cfg.[o] &&& ~~~(b &&& w1c.[o])
