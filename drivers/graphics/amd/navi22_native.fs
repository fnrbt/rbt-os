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

// Linux atomfirmware.h: atom_rom_header_v2_2, master data table v2.1,
// FirmwareInfo (entry 4). Read only the common v3 prefix; the two boot
// clocks became reserved with v3.5. No ATOM commands are executed.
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
        elif start &&& 0xFFFF <> 0xAA55 || start &&& 0xFF0000 = 0 || rd 0x30<bytes> <> 0x31363720 ||
             rd 0x34<bytes> <> 0x35353932 || rd 0x38<bytes> &&& 0xFFFF <> 0x3032 then -1
        else
            let ptr = (rd 0x48<bytes> &&& 0xFFFF) * 1<bytes>
            let length = ((start >>> 16) &&& 255) * 512<bytes>
            let offset off =
                // A 16-bit pointer may be the very last field of the ROM.
                let start = min off (length - 4<bytes>)
                ((rd start >>> (8 * int (off - start))) &&& 65535) * 1<bytes>
            let pcir = offset 0x18<bytes>
            let table off minimum major =
                if off = 0<bytes> || off > length - minimum then false
                else
                    let head = rd off
                    let size = (head &&& 65535) * 1<bytes>
                    size >= minimum && size <= length - off && (head >>> 16) &&& 255 = major
            if pcir > length - 8<bytes> || rd pcir <> 0x52494350 || rd (pcir + 4<bytes>) <> 0x73DF1002 ||
               not (table ptr 34<bytes> 2) then -1
            else
                let sigv = rd (ptr + 4<bytes>)
                let master = offset (ptr + 32<bytes>)
                if (sigv <> 0x4D4F5441 && sigv <> 0x41544F4D) || not (table master 14<bytes> 2) then -1
                else
                    let info = offset (master + 12<bytes>)
                    if not (table info 20<bytes> 3) then -1
                    else
                        let minor = (rd info >>> 24) &&& 255
                        putS "[NAVI22-NATIVE] FirmwareInfo 3."; putd minor
                        putS " revision="; putx32 (rd (info + 4<bytes>))
                        putS " capabilities="; putx32 (rd (info + 16<bytes>))
                        if minor >= 1 && minor <= 4 then
                            putS " boot-sclk-10kHz="; putd (rd (info + 8<bytes>))
                            putS " boot-mclk-10kHz="; putd (rd (info + 12<bytes>))
                        nl ()
                        1
    regWr32 rom index saved
    result

let private run port =
    let strap = regRd32 port.Nbio 0x4C4<regoff>
    let mib = regRd32 port.Nbio 0x78C<regoff>
    if strap &&& 0xFFFF <> 0x73DF then fail "NBIO ASIC strap does not match PCI identity"
    elif mib <= 0 || mib > 65536 || regRd32 port.Mp0 0x184<regoff> >= 0 then fail "discovery VRAM is not ready"
    else
        let ips = amdReadNavi22BootDiscovery port.Indirect mib
        if ips = 0 then fail "invalid or unsupported VRAM discovery"
        else
            putS "[NAVI22-NATIVE] VRAM MiB="; putd mib; putS " IPs="; putd ips
            putS " PSP sOS="; putS (if regRd32 port.Mp0 0x244<regoff> = 0 then "cold" else "running"); nl ()
            let header = romHeader port
            if header < 0 then fail "malformed or unsupported SMUIO board firmware"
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
