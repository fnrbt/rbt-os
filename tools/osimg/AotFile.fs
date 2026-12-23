/// Reader/writer for rbt's on-disk AOT module format "RBTAOTM1"
/// (rbt-compiler compiler/Asm/AotObject.fs writeModule/readModule, branch
/// fsc-os; version 2 adds a u32 alignment to each symbol record, after the
/// exported byte). This is an independent implementation so that osimg builds
/// without rbt; scripts/test_osimg.sh round-trips a module written by rbt.
module OsImg.AotFile

open System
open System.IO
open System.Text

type SiteKind =
    | ShortBranch
    | LongBranch
    | AddressOf
    | Imm64

type RelocKind =
    | CallRel
    | LeaRel
    | Abs64

/// A relocation inside .text. `Offset` = instruction start, `SitePos` = the
/// patch position (both relative to the module's .text).
type TextReloc =
    { Offset: int
      SiteKind: SiteKind
      SitePos: int
      Kind: RelocKind
      Symbol: string
      Addend: int64 }

/// An 8-byte absolute address at `Offset` of `Section` (".rodata" | ".data").
type DataReloc =
    { Section: string
      Offset: int
      Symbol: string
      Addend: int64 }

type SymbolDef =
    { Name: string
      Section: string
      Offset: int
      Size: int
      IsExported: bool
      /// 0 or 1 = no requirement, else a power of two (offset within the section).
      Align: int }

type AotModule =
    { Arch: int // 0 = x64, 1 = arm64
      Text: byte[]
      Rodata: byte[]
      Data: byte[]
      /// Section alignments as written (>= every symbol's Align in it).
      TextAlign: int
      RodataAlign: int
      DataAlign: int
      Symbols: SymbolDef[]
      Relocations: TextReloc[]
      DataRelocations: DataReloc[]
      /// The module's RBTGCTB1 blob, kept verbatim (empty = none).
      GcTable: byte[] }

let empty =
    { Arch = 0; Text = [||]; Rodata = [||]; Data = [||]; TextAlign = 16; RodataAlign = 8; DataAlign = 8; Symbols = [||]
      Relocations = [||]; DataRelocations = [||]; GcTable = [||] }

[<Literal>]
let Magic = "RBTAOTM1"

[<Literal>]
let Version = 3u

let private siteCode = function ShortBranch -> 0uy | LongBranch -> 1uy | AddressOf -> 2uy | Imm64 -> 3uy
let private siteOf = function
    | 0uy -> ShortBranch | 1uy -> LongBranch | 2uy -> AddressOf | 3uy -> Imm64
    | b -> failwithf "RBTAOTM1: unknown site kind %d" b
let private kindCode = function CallRel -> 0uy | LeaRel -> 1uy | Abs64 -> 2uy
let private kindOf = function
    | 0uy -> CallRel | 1uy -> LeaRel | 2uy -> Abs64
    | b -> failwithf "RBTAOTM1: unknown relocation kind %d" b

let write (m: AotModule) : byte[] =
    use ms = new MemoryStream()
    use bw = new BinaryWriter(ms, Encoding.UTF8, true)
    let str (s: string) =
        let b = Encoding.UTF8.GetBytes s
        bw.Write(uint32 b.Length)
        bw.Write b
    bw.Write(Encoding.ASCII.GetBytes Magic)
    bw.Write Version
    bw.Write(uint32 m.Arch)
    let symAlign sec = m.Symbols |> Array.filter (fun s -> s.Section = sec) |> Array.fold (fun a s -> max a s.Align) 1
    let sections =
        [ ".text", uint32 (max m.TextAlign (symAlign ".text")), m.Text
          ".rodata", uint32 (max m.RodataAlign (symAlign ".rodata")), m.Rodata
          ".data", uint32 (max m.DataAlign (symAlign ".data")), m.Data ]
    bw.Write(uint32 sections.Length)
    for name, align, bytes in sections do
        str name
        bw.Write align
        bw.Write(uint32 bytes.Length)
        bw.Write bytes
    bw.Write(uint32 m.Symbols.Length)
    for s in m.Symbols do
        str s.Name
        str s.Section
        bw.Write s.Offset
        bw.Write s.Size
        bw.Write(if s.IsExported then 1uy else 0uy)
        bw.Write(uint32 s.Align)
    bw.Write(uint32 m.Relocations.Length)
    for r in m.Relocations do
        bw.Write r.Offset
        bw.Write(siteCode r.SiteKind)
        bw.Write r.SitePos
        bw.Write(kindCode r.Kind)
        str r.Symbol
        bw.Write r.Addend
    bw.Write(uint32 m.DataRelocations.Length)
    for r in m.DataRelocations do
        str r.Section
        bw.Write r.Offset
        str r.Symbol
        bw.Write r.Addend
    bw.Write(uint32 m.GcTable.Length)
    bw.Write m.GcTable
    bw.Flush()
    ms.ToArray()

let read (bytes: byte[]) : AotModule =
    use ms = new MemoryStream(bytes, false)
    use br = new BinaryReader(ms, Encoding.UTF8, false)
    let str () = Encoding.UTF8.GetString(br.ReadBytes(int (br.ReadUInt32())))
    let magic = Encoding.ASCII.GetString(br.ReadBytes 8)
    if magic <> Magic then failwithf "not an RBTAOTM1 module (magic '%s')" magic
    let version = br.ReadUInt32()
    // Versions 1 (no symbol alignment) and 2 (no NoAllocSysV flag) are still read.
    if version <> Version && version <> 2u && version <> 1u then
        failwithf "RBTAOTM1 version %d unsupported (want 1..%d)" version Version
    let arch = int (br.ReadUInt32())
    let mutable text, rodata, data = [||], [||], [||]
    let mutable ta, ra, da = 16, 8, 8
    for _ in 1 .. int (br.ReadUInt32()) do
        let name = str ()
        let al = max 1 (int (br.ReadUInt32()))
        if al &&& (al - 1) <> 0 then failwithf "RBTAOTM1: section %s alignment %d is not a power of two" name al
        let b = br.ReadBytes(int (br.ReadUInt32()))
        match name with
        | ".text" -> text <- b; ta <- al
        | ".rodata" -> rodata <- b; ra <- al
        | ".data" -> data <- b; da <- al
        | _ -> ()
    let symbols =
        Array.init (int (br.ReadUInt32())) (fun _ ->
            let n = str ()
            let s = str ()
            let o = br.ReadInt32()
            let z = br.ReadInt32()
            let flags = br.ReadByte()
            if version < 3u then
                if flags > 1uy then failwithf "RBTAOTM1: invalid v%d flags 0x%02x for %s" version flags n
            else
                if flags <> 0uy && flags <> 1uy && flags <> 3uy && flags <> 4uy && flags <> 5uy then
                    failwithf "RBTAOTM1: invalid v3 flags 0x%02x for %s" flags n
            let ex = (flags &&& 1uy) <> 0uy
            let al = if version >= 2u then int (br.ReadUInt32()) else 0
            if al > 1 && al &&& (al - 1) <> 0 then failwithf "RBTAOTM1: symbol %s alignment %d is not a power of two" n al
            { Name = n; Section = s; Offset = o; Size = z; IsExported = ex; Align = al })
    let relocs =
        Array.init (int (br.ReadUInt32())) (fun _ ->
            let o = br.ReadInt32()
            let sk = siteOf (br.ReadByte())
            let sp = br.ReadInt32()
            let k = kindOf (br.ReadByte())
            let sym = str ()
            { Offset = o; SiteKind = sk; SitePos = sp; Kind = k; Symbol = sym; Addend = br.ReadInt64() })
    let drelocs =
        Array.init (int (br.ReadUInt32())) (fun _ ->
            let s = str ()
            let o = br.ReadInt32()
            let sym = str ()
            { Section = s; Offset = o; Symbol = sym; Addend = br.ReadInt64() })
    let gc = br.ReadBytes(int (br.ReadUInt32()))
    if ms.Position <> ms.Length then failwithf "RBTAOTM1: %d trailing bytes" (ms.Length - ms.Position)
    { Arch = arch; Text = text; Rodata = rodata; Data = data
      TextAlign = ta; RodataAlign = ra; DataAlign = da; Symbols = symbols
      Relocations = relocs; DataRelocations = drelocs; GcTable = gc }
