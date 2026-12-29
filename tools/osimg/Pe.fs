/// Generic PE32+ (x64) image writer: N sections, optional DIR64 base
/// relocations, any subsystem. Generalised from the legacy fsc boot-image
/// writer's buildPE (one RWX .text section and no relocations). Has no
/// dependency on the rest of osimg, so it can move to rbt as a general
/// freestanding-target writer.
module OsImg.Pe

open System
open System.Text

[<Literal>]
let SectionAlignment = 0x1000

[<Literal>]
let FileAlignment = 0x200

/// Section characteristics.
module Scn =
    let Code = 0x00000020u
    let InitData = 0x00000040u
    let Discardable = 0x02000000u
    let Exec = 0x20000000u
    let Read = 0x40000000u
    let Write = 0x80000000u
    let text = Code ||| Exec ||| Read
    let rdata = InitData ||| Read
    let data = InitData ||| Read ||| Write
    let reloc = InitData ||| Read ||| Discardable

type Section =
    { Name: string
      /// RVA; must be SectionAlignment-aligned and increasing.
      Rva: int
      Bytes: byte[]
      /// In-memory size (>= Bytes.Length; the tail is zero-filled).
      VirtualSize: int
      Characteristics: uint32 }

module Subsystem =
    let EfiApplication = 10us

let alignTo (a: int) (v: int) = (v + a - 1) / a * a

let private w16 (b: byte[]) o (v: uint16) = BitConverter.TryWriteBytes(Span<byte>(b, o, 2), v) |> ignore
let private w32 (b: byte[]) o (v: uint32) = BitConverter.TryWriteBytes(Span<byte>(b, o, 4), v) |> ignore
let private w64 (b: byte[]) o (v: uint64) = BitConverter.TryWriteBytes(Span<byte>(b, o, 8), v) |> ignore

/// Zero-filled bytes guaranteed between the section table and SizeOfHeaders.
/// The linker stores its native guest metadata in the last 64 header bytes.
[<Literal>]
let HeaderTrailerSize = 64

/// SizeOfHeaders for `nSections` (the final count, including .reloc if
/// present): headers, section table and trailer slack, file-aligned. Must not
/// exceed SectionAlignment, the lowest section RVA; `build` checks this.
let headerSize (nSections: int) =
    alignTo FileAlignment (128 + 4 + 20 + 240 + 40 * nSections + HeaderTrailerSize)

/// Encode DIR64 base relocations (IMAGE_REL_BASED_DIR64 = 10) for the given
/// RVAs as a .reloc section body (blocks per 4 KiB page, each 4-aligned).
let buildRelocBlocks (rvas: int seq) : byte[] =
    let out = ResizeArray<byte>()
    for page, items in rvas |> Seq.distinct |> Seq.sort |> Seq.groupBy (fun r -> r &&& ~~~0xFFF) do
        let entries = items |> Seq.map (fun r -> uint16 ((10 <<< 12) ||| (r &&& 0xFFF))) |> Seq.toArray
        let entries = if entries.Length % 2 = 1 then Array.append entries [| 0us |] else entries
        let size = 8 + 2 * entries.Length
        out.AddRange(BitConverter.GetBytes(uint32 page))
        out.AddRange(BitConverter.GetBytes(uint32 size))
        for e in entries do out.AddRange(BitConverter.GetBytes e)
    out.ToArray()

let internal checksumOffset = 128 + 4 + 20 + 64

// Standard PE32+ CheckSum (16-bit fold-with-carry + file length).
let internal updateChecksum (pe: byte[]) =
    w32 pe checksumOffset 0u
    let mutable sum = 0UL
    let mutable i = 0
    while i + 1 < pe.Length do
        sum <- sum + uint64 (BitConverter.ToUInt16(pe, i))
        i <- i + 2
    if pe.Length % 2 = 1 then sum <- sum + uint64 pe.[pe.Length - 1]
    while sum > 0xFFFFUL do sum <- (sum &&& 0xFFFFUL) + (sum >>> 16)
    w32 pe checksumOffset (uint32 sum + uint32 pe.Length)

/// Build the image. `sections` must not include .reloc: pass `relocRvas` and
/// a .reloc section is appended (and data directory 5 set) when non-empty.
let build (imageBase: uint64) (entryRva: int) (subsystem: uint16) (sections: Section list) (relocRvas: int list) : byte[] =
    let relocBody = buildRelocBlocks relocRvas
    let lastEnd =
        sections |> List.fold (fun acc s -> max acc (s.Rva + alignTo SectionAlignment (max 1 s.VirtualSize))) SectionAlignment
    let sections =
        if relocBody.Length = 0 then sections
        else
            sections
            @ [ { Name = ".reloc"; Rva = lastEnd; Bytes = relocBody; VirtualSize = relocBody.Length
                  Characteristics = Scn.reloc } ]
    let n = sections.Length
    let hdr = headerSize n
    if hdr > SectionAlignment then
        failwithf "PE: too many sections (%d): headers 0x%x exceed 0x%x" n hdr SectionAlignment
    // file layout
    let mutable filePos = hdr
    let placed =
        [ for s in sections ->
            if s.Rva % SectionAlignment <> 0 then failwithf "PE: section %s RVA 0x%x not aligned" s.Name s.Rva
            if s.VirtualSize < s.Bytes.Length then failwithf "PE: section %s VirtualSize < raw size" s.Name
            let raw = alignTo FileAlignment s.Bytes.Length
            let p = filePos
            filePos <- filePos + raw
            s, p, raw ]
    let imageSize =
        sections |> List.fold (fun acc s -> max acc (s.Rva + alignTo SectionAlignment (max 1 s.VirtualSize))) SectionAlignment
    let pe = Array.zeroCreate<byte> filePos
    // DOS header + stub
    w16 pe 0 0x5A4Dus
    w16 pe 2 0x0090us
    w16 pe 4 0x0003us
    w16 pe 8 0x0004us
    w16 pe 12 0xFFFFus
    w16 pe 16 0x00B8us
    w16 pe 24 0x0040us
    w32 pe 60 128u
    let mutable p = 128
    pe.[p] <- 0x50uy; pe.[p + 1] <- 0x45uy
    p <- p + 4
    // COFF header
    w16 pe p 0x8664us
    w16 pe (p + 2) (uint16 n)
    w16 pe (p + 16) 240us
    // EXECUTABLE_IMAGE | LARGE_ADDRESS_AWARE. Never RELOCS_STRIPPED: with it,
    // EDK2 refuses to load the image anywhere but ImageBase ("Not Found" in
    // BdsDxe), even when there is nothing to relocate.
    w16 pe (p + 18) 0x0022us
    p <- p + 20
    // Optional header, standard fields
    let sumBy f = sections |> List.filter f |> List.sumBy (fun s -> alignTo FileAlignment s.Bytes.Length)
    w16 pe p 0x020Bus
    pe.[p + 2] <- 14uy
    w32 pe (p + 4) (uint32 (sumBy (fun s -> s.Characteristics &&& Scn.Code <> 0u)))
    w32 pe (p + 8) (uint32 (sumBy (fun s -> s.Characteristics &&& Scn.InitData <> 0u)))
    w32 pe (p + 16) (uint32 entryRva)
    let firstCode = sections |> List.tryFind (fun s -> s.Characteristics &&& Scn.Code <> 0u)
    w32 pe (p + 20) (uint32 (match firstCode with Some s -> s.Rva | None -> SectionAlignment))
    p <- p + 24
    // Windows-specific fields
    w64 pe p imageBase
    w32 pe (p + 8) (uint32 SectionAlignment)
    w32 pe (p + 12) (uint32 FileAlignment)
    w32 pe (p + 32) (uint32 imageSize)
    w32 pe (p + 36) (uint32 hdr)
    w16 pe (p + 44) subsystem
    w64 pe (p + 48) 0x100000UL
    w64 pe (p + 56) 0x1000UL
    w64 pe (p + 64) 0x100000UL
    w64 pe (p + 72) 0x1000UL
    w32 pe (p + 84) 16u
    p <- p + 88
    // Data directories: 5 = base relocation table
    match sections |> List.tryFind (fun s -> s.Name = ".reloc") with
    | Some r ->
        w32 pe (p + 5 * 8) (uint32 r.Rva)
        w32 pe (p + 5 * 8 + 4) (uint32 r.Bytes.Length)
    | None -> ()
    p <- p + 128
    // Section headers + bodies
    for s, fileOff, raw in placed do
        let nm = Encoding.ASCII.GetBytes s.Name
        Array.Copy(nm, 0, pe, p, min 8 nm.Length)
        w32 pe (p + 8) (uint32 (max 1 s.VirtualSize))
        w32 pe (p + 12) (uint32 s.Rva)
        w32 pe (p + 16) (uint32 raw)
        w32 pe (p + 20) (uint32 (if raw = 0 then 0 else fileOff))
        w32 pe (p + 36) s.Characteristics
        Array.Copy(s.Bytes, 0, pe, fileOff, s.Bytes.Length)
        p <- p + 40
    updateChecksum pe
    pe
