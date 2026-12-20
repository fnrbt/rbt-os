namespace FakeAmd

open System
open System.Buffers.Binary
open System.Collections.Generic
open System.Runtime.InteropServices

/// Linux discovery.h version 4, with 32-bit register base addresses.
module DiscoveryBinary =
    type Ip =
        { HwId: uint16
          Instance: byte
          Version: IpVersion
          Bases: uint32[] }

    let private tmrSize = 10 <<< 10
    let private harvestEntry = 12 + 2 * 8
    let private harvestSize = 8 + 32 * 4
    let private harvestSignature = 0x56524148u

    let private checksum (data: byte[]) off len =
        let mutable sum = 0
        for i = off to off + len - 1 do sum <- sum + int data.[i]
        uint16 (sum &&& 0xffff)

    /// Serialize the model's active IPs, not a physical board's fuse settings.
    let create (ips: Ip[]) =
        let tableOffset = 60
        let dieOffset = tableOffset + 80
        let harvestOffset = dieOffset + 4 + (ips |> Array.sumBy (fun ip -> 8 + 4 * ip.Bases.Length))
        let ipSize = harvestOffset - tableOffset
        let size = harvestOffset + harvestSize
        if size > tmrSize || ips.Length > 65535 || (ips |> Array.exists (fun ip -> ip.Bases.Length > 255)) then
            invalidArg "ips" "discovery table exceeds wire format"
        let data = Array.zeroCreate<byte> size
        let w16 off v = BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(off, 2), v)
        let w32 off v = BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(off, 4), v)
        w32 0 0x28211407u
        w16 4 1us
        w16 10 (uint16 size)
        w16 12 (uint16 tableOffset)
        w16 16 (uint16 ipSize)
        w32 tableOffset 0x53445049u
        w16 (tableOffset + 4) 4us
        w16 (tableOffset + 6) (uint16 ipSize)
        w16 (tableOffset + 12) 1us
        w16 (tableOffset + 16) (uint16 dieOffset)
        w16 (dieOffset + 2) (uint16 ips.Length)
        let mutable off = dieOffset + 4
        for ip in ips do
            w16 off ip.HwId
            data.[off + 2] <- ip.Instance
            data.[off + 3] <- byte ip.Bases.Length
            data.[off + 4] <- byte ip.Version.Major
            data.[off + 5] <- byte ip.Version.Minor
            data.[off + 6] <- byte ip.Version.Rev
            for i = 0 to ip.Bases.Length - 1 do
                w32 (off + 8 + 4 * i) ip.Bases.[i]
            off <- off + 8 + 4 * ip.Bases.Length
        w16 14 (checksum data tableOffset ipSize)
        // Linux validates all 32 slots, then stops parsing at the first zero hw_id.
        // No modeled IP is marked harvested; unmodeled IPs are omitted entirely.
        w32 harvestOffset harvestSignature
        w16 harvestEntry (uint16 harvestOffset)
        w16 (harvestEntry + 2) (checksum data harvestOffset harvestSize)
        w16 (harvestEntry + 4) (uint16 harvestSize)
        w16 8 (checksum data 10 (size - 10))
        data

    /// A driver-compatible subset, not a dump of the board's complete topology.
    /// IDs are from Linux soc15_hw_ip.h; DCE maps to the discovery DMU ID.
    let internal navi22 () =
        let chip = Chips.navi22
        [| 1us, MP1; 4us, SMUIO; 11us, HwIp.GC; 12us, UVD; 34us, MMHUB; 35us, ATHUB
           40us, OSSSYS; 41us, HDP; 42us, SDMA0; 43us, SDMA1
           108us, NBIO; 255us, MP0; 271us, DCE |]
        |> Array.map (fun (id, ip) ->
            { HwId = id; Instance = (if ip = SDMA1 then 1uy else 0uy)
              Version = chip.Ip.[ip]; Bases = Array.map uint32 chip.Bases.[ip] })
        |> create

    // Optional, trusted Linux debugfs amdgpu_discovery capture, not a VBIOS.
    // Keep the other tables intact, including GC and harvest metadata.
    let validateNavi22 (data: byte[]) =
        let require ok detail = if not ok then invalidArg "discovery" detail
        let u16 offset = int (BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(offset, 2)))
        let u32 offset = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(offset, 4))
        require (data.Length >= 60 && data.Length <= tmrSize && u32 0 = 0x28211407u) "invalid binary header"
        let size = u16 10
        require (size >= 60 && size <= data.Length && u16 8 = int (checksum data 10 (size - 10))) "invalid binary checksum"
        let table = u16 12
        require (table >= 60 && table + 80 <= size && u32 table = 0x53445049u) "invalid IP discovery header"
        let version = u16 (table + 4)
        let length = u16 (table + 6)
        let limit = table + length
        require (version >= 1 && version <= 4 && length >= 84 && limit <= size &&
                 u16 14 = int (checksum data table length) && u16 (table + 12) = 1) "invalid single-die IP table"
        // Linux takes the GC and VCN lengths from their respective headers;
        // the harvest table has a fixed wire size. Do not rewrite capture bytes.
        let optionalTable entry signature minimumSize getSize detail =
            let offset = u16 entry
            if offset = 0 then struct (0, 0)
            else
                require (offset >= 60 && minimumSize <= size - offset && u32 offset = signature) detail
                let length = getSize offset
                require (length >= minimumSize && length <= size - offset &&
                         u16 (entry + 2) = int (checksum data offset length)) detail
                struct (offset, offset + length)
        let metadataSize offset = int (u32 (offset + 8))
        let gcInfo = optionalTable (12 + 8) 0x4347u 12 metadataSize "invalid GC info table"
        let harvest = optionalTable harvestEntry harvestSignature harvestSize (fun _ -> harvestSize) "invalid harvest table"
        let vcnInfo = optionalTable (12 + 3 * 8) 0x004E4356u 12 metadataSize "invalid VCN info table"
        let overlaps (struct (a, b)) (struct (c, d)) = a < d && c < b
        let ipTable = struct (table, limit)
        require (not (overlaps ipTable gcInfo || overlaps ipTable harvest || overlaps ipTable vcnInfo ||
                      overlaps gcInfo harvest || overlaps gcInfo vcnInfo || overlaps harvest vcnInfo))
            "overlapping discovery tables"
        let stride = if version = 4 && data.[table + 78] &&& 1uy <> 0uy then 8 else 4
        let die = u16 (table + 16)
        require (die >= table + 80 && die + 4 <= limit && u16 die = 0) "invalid die offset"
        let mutable pos = die + 4
        let mutable gc, mp0 = false, false
        for _ = 1 to u16 (die + 2) do
            require (pos + 8 <= limit) "truncated IP header"
            let next = pos + 8 + stride * int data.[pos + 3]
            require (next <= limit) "truncated register segments"
            if data.[pos + 2] = 0uy then
                let ipVersion () = IpVersion.v (int data.[pos + 4]) (int data.[pos + 5]) (int data.[pos + 6])
                match u16 pos with
                | 11 ->
                    require (not gc && next > pos + 8 && ipVersion () = Chips.navi22.Ip.[HwIp.GC]) "invalid Navi 22 GC"
                    gc <- true
                | 255 ->
                    require (not mp0 && next > pos + 8 && ipVersion () = Chips.navi22.Ip.[MP0]) "invalid Navi 22 MP0"
                    // Linux retains only 30 dword address bits from v4 64-bit bases.
                    let first = u32 (pos + 8)
                    let base0 = if stride = 8 then first &&& 0x3FFFFFFFu else first
                    require (base0 = uint32 Chips.navi22.Bases.[MP0].[0]) "invalid Navi 22 MP0 register base"
                    mp0 <- true
                | _ -> ()
            pos <- next
        require (gc && mp0) "expected Navi 22 GC and MP0"

/// Public boot interfaces only: the model neither executes nor synthesizes firmware.
type Navi22(host: IAmdHost, capture: byte[] option, rom: ReadOnlyMemory<byte>) =
    let chip = Chips.navi22
    let pci = PciConfig(discrete = true)
    let mutable lmem = 0n
    let vramSize = 12UL <<< 30
    let tmr = vramSize - 65536UL
    let mmio ip segment offset = uint64 (Chips.reg chip ip segment offset) * 4UL
    // mp_11_0_offset.h and amdgpu_discovery.c: readiness of the discovery data.
    let discoveryReady = mmio MP0 0 0x61
    // nv_need_reset_on_init checks sOS sign-of-life, not discovery readiness.
    // Without a running PSP the firmware-owned C2PMSG_81 remains zero.
    let pspSignOfLife = mmio MP0 0 0x91
    // nbio_2_3_offset.h: RCC_DEV0_EPF0_RCC_CONFIG_MEMSIZE.
    let configMemsize = mmio NBIO 2 0xC3
    let asicStrap = mmio NBIO 2 0x11
    // nbio_2_3_offset.h/default.h: independent BIOS_SCRATCH_0..15 dwords.
    // Cold reset clears them; only guest writes can claim ASIC_INIT_COMPLETE.
    let biosScratch0 = mmio NBIO 1 0x38
    let biosScratch = Array.zeroCreate<uint32> 16
    let biosScratchEnd = biosScratch0 + 4UL * uint64 biosScratch.Length
    let isBiosScratch off = off >= biosScratch0 && off < biosScratchEnd && off &&& 3UL = 0UL
    let biosScratchIndex off = int ((off - biosScratch0) >>> 2)
    // Linux v5.10 nv_read_bios_from_rom (Navy Flounder); v7.0
    // smuio_v11_0 and amdgpu_soc15_read_bios_from_rom use the same sequence.
    let romIndex = mmio SMUIO 0 0xE4
    let romData = mmio SMUIO 0 0xE5
    let mutable romCursor = 0u
    let mutable romStreamFromZero = false
    // amdgpu_read_bios_from_rom reads through the AMD signature at 0x30
    // before deciding whether to fetch the complete legacy image.
    let romProbeBytes = 60u
    // gc_10_3_0_offset.h and gfxhub_v2_1.c: framebuffer range in 16 MiB units.
    let fbBase = mmio HwIp.GC 0 0x16FC
    let fbTop = mmio HwIp.GC 0 0x16FD
    let fbOffset = mmio HwIp.GC 0 0x16E7
    let discovery =
        match capture with
        | Some data -> DiscoveryBinary.validateNavi22 data; data
        | None -> DiscoveryBinary.navi22 ()
    let publish () =
        if lmem <> 0n then
            Marshal.Copy(discovery, 0, lmem + nativeint tmr, discovery.Length)
            host.Log(0, if capture.IsNone then "navi22 public IP layout published" else "navi22 Linux discovery capture published")
    let mutable mmIndex = 0u
    let mutable mmIndexHi = 0u
    let reported = HashSet<string>()
    let bars =
        [ { Index = 2; Is64 = true; Prefetch = true; Io = false; Size = chip.DoorbellBarSize }
          { Index = 4; Is64 = false; Prefetch = false; Io = true; Size = 256L }
          { Index = 5; Is64 = false; Prefetch = false; Io = false; Size = chip.MmioBarSize } ]
    let report key =
        if reported.Add key then host.Log(2, "navi22 unsupported " + key)
    let observe key =
        if reported.Add key then host.Log(0, "navi22 " + key)
    let readRom () =
        // ROM_INDEX is a 24-bit byte address. Unpopulated flash bytes read
        // as erased (0xff); reads advance the dword stream without writing it.
        if romCursor = 0u then
            observe (if rom.IsEmpty then "SMUIO ROM read: no image" else "SMUIO ROM read: supplied image")
        let off = int romCursor
        romCursor <- (romCursor + 4u) &&& 0xFFFFFFu
        if rom.IsEmpty && romStreamFromZero && romCursor = romProbeBytes then
            observe "SMUIO erased ROM header read from byte 0 through 59"
        let remaining = rom.Length - off
        if remaining >= 4 then BinaryPrimitives.ReadUInt32LittleEndian(rom.Span.Slice(off, 4))
        elif remaining <= 0 then 0xFFFFFFFFu
        else
            let bytes = rom.Span.Slice(off)
            let mutable value = 0xFFFFFFFFu
            for i = 0 to bytes.Length - 1 do
                let shift = 8 * i
                value <- (value &&& ~~~(0xFFu <<< shift)) ||| (uint32 bytes.[i] <<< shift)
            value
    do pci.Reset()
    member _.Chip = chip
    member _.Bars = bars
    member _.VramBase = 0UL
    member _.VramSize = vramSize
    member _.AttachLmem(ptr: nativeint, size: uint64) =
        if size <> vramSize then invalidArg "size" "incorrect Navi 22 local memory size"
        lmem <- ptr
        publish ()
    member _.Passed = false
    member _.Summary() = "navi22: VRAM discovery and SMUIO ROM transport; GPU engines not implemented"
    member _.Reset() =
        pci.Reset()
        reported.Clear()
        mmIndex <- 0u
        mmIndexHi <- 0u
        romCursor <- 0u
        romStreamFromZero <- false
        Array.Clear(biosScratch, 0, biosScratch.Length)
        publish ()
    member _.ConfigRead(off, len) = pci.Read(off, len)
    member _.ConfigWrite(off, len, value) = pci.Write(off, len, value)
    member _.BarRead(bar: int, off: uint64, buf: byte[], len: int) =
        Array.Clear(buf, 0, len)
        if bar = 5 && len = 4 then
            let read (value: uint32) = BitConverter.TryWriteBytes(Span(buf, 0, 4), value) |> ignore
            if off = discoveryReady then
                if lmem <> 0n then read 0x80000000u
            elif off = pspSignOfLife then
                observe "MP0 sOS sign-of-life read: cold"
                read 0u
            elif off = configMemsize then read (uint32 (vramSize >>> 20))
            elif off = asicStrap then
                observe "NBIO ASIC strap read"
                read (0x10000000u ||| (uint32 chip.AsicRevId <<< 24) ||| uint32 chip.DeviceId)
            elif isBiosScratch off then read biosScratch.[biosScratchIndex off]
            elif off = romIndex then read romCursor
            elif off = romData then read (readRom ())
            elif off = 0UL then read mmIndex
            elif off = 24UL then read mmIndexHi
            // A cold discrete device has gated HUBPs. Only DOMAINn_PG_STATUS
            // is accessible, not a firmware-programmed DCN3 plane.
            elif off >= mmio DCE 2 0x81 && off <= mmio DCE 2 0x95 &&
                 (off - mmio DCE 2 0x81) % 16UL = 0UL then read 0x90000000u
            elif off = fbTop then read (uint32 ((vramSize - 1UL) >>> 24))
            elif off = fbBase || off = fbOffset then () // VRAM starts at GPU physical address zero.
            elif off = 4UL && mmIndex &&& 0x80000000u <> 0u then
                let pos = (uint64 mmIndexHi <<< 31) ||| uint64 (mmIndex &&& 0x7fffffffu)
                if lmem <> 0n && pos <= vramSize - 4UL then
                    Marshal.Copy(lmem + nativeint pos, buf, 0, 4)
                    if pos = tmr then observe "VRAM discovery header read"
                else report "VRAM indirect read out of range"
            else report ($"BAR{bar} read 0x{off:x}")
        else report ($"BAR{bar} read 0x{off:x}")
    member _.BarWrite(bar: int, off: uint64, buf: byte[], len: int) =
        if bar = 5 && len = 4 then
            let value = BitConverter.ToUInt32(buf, 0)
            match off with
            | 0UL -> mmIndex <- value
            | 24UL -> mmIndexHi <- value
            | 4UL when mmIndex &&& 0x80000000u <> 0u ->
                let pos = (uint64 mmIndexHi <<< 31) ||| uint64 (mmIndex &&& 0x7fffffffu)
                if lmem <> 0n && pos <= vramSize - 4UL then
                    Marshal.Copy(buf, 0, lmem + nativeint pos, 4)
                else report "VRAM indirect write out of range"
            | _ when isBiosScratch off -> biosScratch.[biosScratchIndex off] <- value
            | _ when off = romIndex ->
                romCursor <- value &&& 0xFFFFFCu
                romStreamFromZero <- romCursor = 0u
            | _ when off = discoveryReady || off = pspSignOfLife -> () // PSP-owned boot status.
            | _ -> report ($"BAR{bar} write 0x{off:x}")
        else report ($"BAR{bar} write 0x{off:x}")
