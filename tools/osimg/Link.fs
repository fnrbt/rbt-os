/// Static linker for rbt AOT modules into one UEFI PE32+ image.
///
/// Layout (RVA 0 = __image_base):
///   .text  0x1000: UEFI stub, then each module's .text (16-aligned), in
///          command-line order. __text_base = the first module's text.
///   .rdata each module's .rodata (16-aligned), linker defaults, then the
///          merged RBTGCTB1 table between __gctable and __gctable_end.
///   .data  each module's .data (16-aligned), linker defaults.
///   .reloc DIR64 entries for every absolute address written.
/// Modules are kept whole (no dead-code removal: rbt's own
/// AotObject.linkStatic does that before a module is written).
/// Symbol lookup for a relocation: the module's own definition, else the
/// unique exported definition, else the unique definition; anything else is
/// an error. All unresolved symbols are reported together.
module OsImg.Link

open System
open System.Collections.Generic
open OsImg.AotFile

type Options =
    { Entry: string
      Start: string
      ImageBase: uint64
      LegacyGop1000: bool
      /// Boot window the stub allocates for the runtime (bootInfo +0x90/+0x98).
      BootWindowBytes: int64 }

let defaultOptions =
    { Entry = "<main>"
      Start = "rt_kernel_start"
      ImageBase = 0x140000000UL
      LegacyGop1000 = false
      BootWindowBytes = 8L * 1024L * 1024L }

type Placed = { Name: string; Section: string; Rva: int; Size: int; Module: string }

type Image =
    { Pe: byte[]
      Symbols: Placed list
      TextRva: int
      TextBaseRva: int
      EntryRva: int
      StubSize: int
      AbsRelocs: int }

let private align16 (v: int) = (v + 15) &&& ~~~15
let private alignUp (a: int) (v: int) = (v + a - 1) / a * a

/// Alignment of a module's section in the image: at least 16, the section
/// alignment it was written with, and every symbol's Align (each symbol
/// offset must already be a multiple of its Align within the section).
let private sectionAlign (name: string) (m: AotModule) (sec: string) =
    let declared =
        match sec with
        | ".text" -> m.TextAlign
        | ".rodata" -> m.RodataAlign
        | _ -> m.DataAlign
    let mutable a = max 16 declared
    for s in m.Symbols do
        if s.Section = sec && s.Align > 1 then
            if s.Offset % s.Align <> 0 then
                failwithf "%s: symbol %s at %s+0x%x is not %d-aligned within its module" name s.Name sec s.Offset s.Align
            a <- max a s.Align
    if a > Pe.SectionAlignment then failwithf "%s: %s alignment %d exceeds the page size" name sec a
    a

/// Symbols that osimg defines when no module does (and something refers to
/// them): section, initial bytes.
let private weakDefaults =
    [ "__rbt_heap_literals", ".rodata", Array.zeroCreate<byte> 8
      "__rbt_heap_literals_size", ".rodata", Array.zeroCreate<byte> 8
      "__rbt_functable", ".data", Array.zeroCreate<byte> 8 ]

let link (opts: Options) (modules: (string * AotModule) list) : Image =
    if modules.IsEmpty then failwith "no input modules"
    for name, m in modules do
        if m.Arch <> 0 then failwithf "%s: arch %d is not x64" name m.Arch
    // ---- which weak defaults are needed ----
    let defined = HashSet<string>(modules |> Seq.collect (fun (_, m) -> m.Symbols |> Seq.map (fun s -> s.Name)))
    let referenced =
        HashSet<string>(
            seq {
                yield opts.Entry
                yield opts.Start
                for _, m in modules do
                    for r in m.Relocations do yield r.Symbol
                    for r in m.DataRelocations do yield r.Symbol })
    let defaults =
        weakDefaults |> List.filter (fun (n, _, _) -> referenced.Contains n && not (defined.Contains n))

    // ---- stub size (its code does not depend on addresses) ----
    let stubOpts imageSize : UefiStub.Options =
        { StartSymbol = opts.Start
          EntrySymbol = opts.Entry
          TextBaseSymbol = "__text_base"
          GcTableSymbol = "__gctable"
          GcTableEndSymbol = "__gctable_end"
          ImageBaseSymbol = "__image_base"
          ImageSize = imageSize
          BootWindowBytes = opts.BootWindowBytes
          LegacyGop1000 = opts.LegacyGop1000 }
    let stubSize = (UefiStub.generate (stubOpts 0)).Code.Length

    // ---- layout ----
    let textRva = Pe.SectionAlignment
    let textBaseOff = align16 stubSize
    let modTextOff = Dictionary<string, int>()
    let mutable t = textBaseOff
    for name, m in modules do
        t <- alignUp (sectionAlign name m ".text") t
        modTextOff.[name] <- t
        t <- align16 (t + m.Text.Length)
    let textSize = t
    let rdataRva = Pe.alignTo Pe.SectionAlignment (textRva + textSize)
    let modRoOff = Dictionary<string, int>()
    let mutable r = 0
    for name, m in modules do
        r <- alignUp (sectionAlign name m ".rodata") r
        modRoOff.[name] <- r
        r <- align16 (r + m.Rodata.Length)
    let defOff = Dictionary<string, int>()
    for n, sec, bytes in defaults do
        if sec = ".rodata" then
            defOff.[n] <- r
            r <- align16 (r + bytes.Length)
    let gcBlob =
        GcTable.merge [ for name, m in modules -> m.GcTable, modTextOff.[name] - textBaseOff, m.Text.Length ]
    let gcOff = r
    r <- align16 (r + gcBlob.Length)
    let rdataSize = max 16 r
    let dataRva = Pe.alignTo Pe.SectionAlignment (rdataRva + rdataSize)
    let modDataOff = Dictionary<string, int>()
    let mutable d = 0
    for name, m in modules do
        d <- alignUp (sectionAlign name m ".data") d
        modDataOff.[name] <- d
        d <- align16 (d + m.Data.Length)
    for n, sec, bytes in defaults do
        if sec = ".data" then
            defOff.[n] <- d
            d <- align16 (d + bytes.Length)
    let dataSize = max 16 d
    let imageEnd = Pe.alignTo Pe.SectionAlignment (dataRva + dataSize)

    // ---- symbols ----
    let placed = ResizeArray<Placed>()
    let secRva (modName: string) (section: string) =
        match section with
        | ".text" -> textRva + modTextOff.[modName]
        | ".rodata" -> rdataRva + modRoOff.[modName]
        | ".data" -> dataRva + modDataOff.[modName]
        | s -> failwithf "%s: unknown section %s" modName s
    for name, m in modules do
        for s in m.Symbols do
            placed.Add { Name = s.Name; Section = s.Section; Rva = secRva name s.Section + s.Offset; Size = s.Size; Module = name }
    for n, sec, bytes in defaults do
        let rva = if sec = ".rodata" then rdataRva + defOff.[n] else dataRva + defOff.[n]
        placed.Add { Name = n; Section = sec; Rva = rva; Size = bytes.Length; Module = "<osimg>" }
    let linkerSym n sec rva size = placed.Add { Name = n; Section = sec; Rva = rva; Size = size; Module = "<osimg>" }
    linkerSym "__image_base" "" 0 0
    linkerSym "__text_base" ".text" (textRva + textBaseOff) 0
    linkerSym "__gctable" ".rodata" (rdataRva + gcOff) gcBlob.Length
    linkerSym "__gctable_end" ".rodata" (rdataRva + gcOff + gcBlob.Length) 0
    linkerSym "__osimg_stub" ".text" textRva stubSize
    let byName = placed |> Seq.groupBy (fun p -> p.Name) |> Seq.map (fun (k, v) -> k, List.ofSeq v) |> dict
    let exported = HashSet<string * string>()
    for name, m in modules do
        for s in m.Symbols do
            if s.IsExported then exported.Add((name, s.Name)) |> ignore
    // minirt (TestModules) is a stand-in runtime; rbtc --kernel brings the real one.
    let isMinirt (m: string) = modules |> Seq.exists (fun (n, mm) -> n = m && mm.Symbols |> Array.exists (fun s -> s.Name = "minirt.ctx"))
    let dupExport (what: string) (mods: string list) =
        match mods |> List.filter isMinirt with
        | mr :: _ ->
            failwithf "%s is exported by several modules (%s): %s is osimg's stand-in runtime (gen-minirt); with rbtc --kernel output link OUT.rbo + OUT.kernel.rbo + OUT.runtime.rbo only, without minirt"
                what (String.concat ", " mods) mr
        | [] -> failwithf "%s is exported by several modules: %s" what (String.concat ", " mods)
    let unresolved = SortedSet<string>()
    let resolve (fromMod: string) (sym: string) : int =
        match byName.TryGetValue sym with
        | true, defs ->
            match defs |> List.filter (fun p -> p.Module = fromMod) with
            | [ p ] -> p.Rva
            | _ :: _ :: _ -> failwithf "%s: symbol %s defined more than once in the module" fromMod sym
            | [] ->
                match defs |> List.filter (fun p -> exported.Contains((p.Module, p.Name)) || p.Module = "<osimg>") with
                | [ p ] -> p.Rva
                | _ :: _ :: _ as ps -> dupExport (sprintf "%s: symbol %s" fromMod sym) (ps |> List.map (fun p -> p.Module))
                | [] ->
                    match defs with
                    | [ p ] -> p.Rva
                    | ps ->
                        failwithf "%s: symbol %s is ambiguous (defined in %s)" fromMod sym
                            (ps |> List.map (fun p -> p.Module) |> String.concat ", ")
        | false, _ ->
            unresolved.Add(sprintf "%s (referenced from %s)" sym fromMod) |> ignore
            0
    // Duplicate exported definitions are an error even if unreferenced.
    for KeyValue(n, defs) in byName do
        let ex = defs |> List.filter (fun p -> exported.Contains((p.Module, p.Name)))
        if ex.Length > 1 && not (n.StartsWith "<") then
            dupExport (sprintf "symbol %s" n) (ex |> List.map (fun p -> p.Module))

    // ---- section bytes ----
    let text = Array.zeroCreate<byte> textSize
    let rdata = Array.zeroCreate<byte> rdataSize
    let data = Array.zeroCreate<byte> dataSize
    for name, m in modules do
        Array.Copy(m.Text, 0, text, modTextOff.[name], m.Text.Length)
        Array.Copy(m.Rodata, 0, rdata, modRoOff.[name], m.Rodata.Length)
        Array.Copy(m.Data, 0, data, modDataOff.[name], m.Data.Length)
    for n, sec, bytes in defaults do
        Array.Copy(bytes, 0, (if sec = ".rodata" then rdata else data), defOff.[n], bytes.Length)
    Array.Copy(gcBlob, 0, rdata, gcOff, gcBlob.Length)

    let absRvas = ResizeArray<int>()
    let put32 (buf: byte[]) (off: int) (v: int64) =
        if v < int64 Int32.MinValue || v > int64 Int32.MaxValue then failwithf "rel32 out of range (%d)" v
        BitConverter.TryWriteBytes(Span<byte>(buf, off, 4), int32 v) |> ignore
    let put64 (buf: byte[]) (off: int) (v: uint64) =
        BitConverter.TryWriteBytes(Span<byte>(buf, off, 8), v) |> ignore

    // ---- text relocations ----
    for name, m in modules do
        let baseOff = modTextOff.[name]
        for rl in m.Relocations do
            let s = resolve name rl.Symbol
            let site = baseOff + rl.SitePos
            let siteRva = textRva + site
            match rl.Kind, rl.SiteKind with
            | (CallRel | LeaRel), (LongBranch | AddressOf) ->
                put32 text site (int64 s + rl.Addend - int64 (siteRva + 4))
            | (CallRel | LeaRel), ShortBranch ->
                let v = int64 s + rl.Addend - int64 (siteRva + 1)
                if v < -128L || v > 127L then failwithf "%s: short branch to %s out of range" name rl.Symbol
                text.[site] <- byte (sbyte v)
            | Abs64, Imm64 ->
                put64 text (site + 2) (opts.ImageBase + uint64 (int64 s + rl.Addend))
                absRvas.Add(siteRva + 2)
            | k, sk -> failwithf "%s: unsupported relocation %A at site kind %A (%s)" name k sk rl.Symbol
    // ---- data relocations ----
    for name, m in modules do
        for rl in m.DataRelocations do
            let s = resolve name rl.Symbol
            let buf, off, rva =
                match rl.Section with
                | ".rodata" -> rdata, modRoOff.[name] + rl.Offset, rdataRva + modRoOff.[name] + rl.Offset
                | ".data" -> data, modDataOff.[name] + rl.Offset, dataRva + modDataOff.[name] + rl.Offset
                | sec -> failwithf "%s: data relocation in unknown section %s" name sec
            put64 buf off (opts.ImageBase + uint64 (int64 s + rl.Addend))
            absRvas.Add rva

    // ---- stub ----
    let stub = UefiStub.generate (stubOpts imageEnd)
    if stub.Code.Length <> stubSize then failwith "stub size changed between passes"
    Array.Copy(stub.Code, 0, text, 0, stub.Code.Length)
    for off, sym in stub.Fixups do
        let s = resolve "<osimg>" sym
        put32 text off (int64 s - int64 (textRva + off + 4))
    if unresolved.Count > 0 then
        failwithf "unresolved symbols:\n  %s" (String.concat "\n  " unresolved)

    let sections : Pe.Section list =
        [ { Name = ".text"; Rva = textRva; Bytes = text; VirtualSize = text.Length; Characteristics = Pe.Scn.text }
          { Name = ".rdata"; Rva = rdataRva; Bytes = rdata; VirtualSize = rdata.Length; Characteristics = Pe.Scn.rdata }
          { Name = ".data"; Rva = dataRva; Bytes = data; VirtualSize = data.Length; Characteristics = Pe.Scn.data } ]
    let pe = Pe.build opts.ImageBase textRva Pe.Subsystem.EfiApplication sections (List.ofSeq absRvas)
    { Pe = pe
      Symbols = placed |> Seq.sortBy (fun p -> p.Rva) |> List.ofSeq
      TextRva = textRva
      TextBaseRva = textRva + textBaseOff
      EntryRva = resolve "<osimg>" opts.Entry
      StubSize = stubSize
      AbsRelocs = absRvas.Count }
