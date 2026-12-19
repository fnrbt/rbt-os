module Navi22Native

// Cold-boot probe only. The composition root selects the PCI function. The
// probe sees four BAR5 pages, no PCI config, doorbells, BAR0 or DMA authority.
[<Struct>]
type private BootPort =
    { Indirect: MmioBase
      Nbio: MmioBase
      Mp0: MmioBase
      Smuio: MmioBase }

let private fail reason =
    putS "[NAVI22-NATIVE] FAIL "
    putS reason
    nl ()

// amdgpu_discovery.c: VRAM size is in MiB; discovery starts 64 KiB below
// the end of VRAM, read through the MM_INDEX_HI/MM_INDEX/MM_DATA window.
let private discoveryValid port mib =
    let mem = port.Indirect
    let savedIndex = regRd32 mem 0<regoff>
    let savedHi = regRd32 mem 24<regoff>
    let tmr = (int64 mib <<< 20) - 65536L
    regWr32 mem 24<regoff> (int (tmr >>> 31))
    let readWord (off: int<bytes>) =
        regWr32 mem 0<regoff> (int ((tmr + int64 off) &&& 0x7FFFFFFFL) ||| System.Int32.MinValue)
        regRd32 mem 4<regoff>
    let u16 (off: int<bytes>) =
        (readWord ((int off &&& ~~~3) * 1<bytes>) >>> ((int off &&& 3) * 8)) &&& 0xFFFF
    let checksum (start: int<bytes>) (limit: int<bytes>) =
        let mutable off = (int start &&& ~~~3) * 1<bytes>
        let mutable sum = 0
        while off < limit do
            let w = readWord off
            let mutable i = max 0 (int (start - off))
            while i < 4 && off + i * 1<bytes> < limit do
                sum <- sum + ((w >>> (8 * i)) &&& 0xFF)
                i <- i + 1
            off <- off + 4<bytes>
        sum &&& 0xFFFF
    let size = u16 10<bytes> * 1<bytes>
    let table = u16 12<bytes> * 1<bytes>
    let length = u16 16<bytes> * 1<bytes>
    let limit = table + length
    let mutable found = 0
    if readWord 0<bytes> = 0x28211407 && size <= 10240<bytes> &&
       table >= 60<bytes> && length >= 84<bytes> && limit <= size &&
       int table &&& 3 = 0 && readWord table = 0x53445049 &&
       u16 (table + 4<bytes>) = 4 && u16 (table + 6<bytes>) * 1<bytes> = length &&
       u16 8<bytes> = checksum 10<bytes> size && u16 14<bytes> = checksum table limit &&
       u16 (table + 12<bytes>) = 1 then
        let die = u16 (table + 16<bytes>) * 1<bytes>
        if die >= table + 80<bytes> && die + 4<bytes> <= limit && int die &&& 3 = 0 && u16 die = 0 then
            let stride = if u16 (table + 78<bytes>) &&& 1 = 0 then 4<bytes> else 8<bytes>
            let count = u16 (die + 2<bytes>)
            let mutable off = die + 4<bytes>
            let mutable i = 0
            while i < count && off + 8<bytes> <= limit do
                let descriptor = readWord off
                let next = off + 8<bytes> + ((descriptor >>> 24) &&& 255) * stride
                if next > limit then off <- limit
                else
                    if descriptor &&& 0xFF0000 = 0 && next > off + 8<bytes> then
                        let version = readWord (off + 4<bytes>) &&& 0xFFFFFF
                        let first = readWord (off + 8<bytes>)
                        match descriptor &&& 0xFFFF with
                        | 11 when version = 0x02030A && first = 0x1260 -> found <- found ||| 1
                        | 255 when version = 0x0B000B && first = 0x16000 -> found <- found ||| 2
                        | 4 when version = 0x00000B && first = 0x16800 -> found <- found ||| 4
                        | _ -> ()
                    off <- next
                    i <- i + 1
            if i <> count then found <- 0
    regWr32 mem 0<regoff> savedIndex
    regWr32 mem 24<regoff> savedHi
    found = 7

// smuio_v11_0.c + amdgpu_bios.c: the real ROM data stream. This is a
// header check only: no board tables are used and no ATOM code is executed.
let private romHeader port =
    let rom = port.Smuio
    let index, data = 0x390<regoff>, 0x394<regoff>
    let saved = regRd32 rom index
    let rd (off: int<bytes>) =
        regWr32 rom index (int off &&& ~~~3)
        let word = regRd32 rom data
        let shift = (int off &&& 3) * 8
        if shift = 0 then word else
            (int ((uint32 word) >>> shift)) ||| (regRd32 rom data <<< (32 - shift))
    regWr32 rom index 0
    let start = regRd32 rom data
    let next = regRd32 rom data
    let result =
        if start = -1 && next = -1 then 0
        elif start &&& 0xFFFF <> 0xAA55 || rd 0x30<bytes> <> 0x31363720 ||
             rd 0x34<bytes> <> 0x35353932 || rd 0x38<bytes> &&& 0xFFFF <> 0x3032 then -1
        else
            let ptr = (rd 0x48<bytes> &&& 0xFFFF) * 1<bytes>
            let length = ((start >>> 16) &&& 255) * 512<bytes>
            if ptr = 0<bytes> || ptr > length - 8<bytes> then -1
            else
                let sigv = rd (ptr + 4<bytes>)
                if sigv = 0x4D4F5441 || sigv = 0x41544F4D then 1 else -1
    regWr32 rom index saved
    result

let private run port =
    let strap = regRd32 port.Nbio 0x4C4<regoff>
    let mib = regRd32 port.Nbio 0x78C<regoff>
    if strap &&& 0xFFFF <> 0x73DF then fail "NBIO ASIC strap does not match PCI identity"
    elif mib <= 0 || regRd32 port.Mp0 0x184<regoff> >= 0 then fail "discovery VRAM is not ready"
    elif not (discoveryValid port mib) then fail "invalid or unsupported VRAM discovery"
    else
        let header = romHeader port
        if header < 0 then fail "malformed SMUIO ROM header"
        elif header = 0 then putS "[NAVI22-NATIVE] 1002:73df ASIC strap and VRAM discovery valid; VBIOS absent\n"
        else putS "[NAVI22-NATIVE] 1002:73df ASIC strap and VRAM discovery valid; VBIOS ATOM header\n"

// Boot-time broker: BAR sizing and temporary decode are private to this
// synchronous call. The local port does not survive it or cross a process.
let probeBootFunction (bdf: Bdf) =
    if pciRd32 bdf 0<regoff> <> 0x73DF1002 then fail "delegated PCI function is not Navi 22"
    else
        let bar = pciBarOf bdf 5
        let phys = barPhys bar
        if not (barIsMem bar) || barIs64 bar || barPrefetch bar || int64 phys = 0L || barBytes bar < 0x5B000L<bytes> then
            fail "delegated BAR5 is not a complete MMIO aperture"
        else
            let map off =
                let p = paddrOf (int64 phys + int64 (off: int64<bytes>))
                if pageMapIdentity4kP p = 1 then mmioOf (int64 (kvaOfPaddr p)) else mmioOf 0L
            let port =
                { Indirect = map 0L<bytes>; Nbio = map 0x3000L<bytes>
                  Mp0 = map 0x58000L<bytes>; Smuio = map 0x5A000L<bytes> }
            let missing = mmioOf 0L
            if port.Indirect = missing || port.Nbio = missing || port.Mp0 = missing || port.Smuio = missing then
                fail "cannot map delegated BAR5 pages"
            else
                let command = pciRd16 bdf 4<regoff>
                pciWr16 bdf 4<regoff> ((command &&& ~~~7) ||| 2)
                run port
                pciWr16 bdf 4<regoff> command
