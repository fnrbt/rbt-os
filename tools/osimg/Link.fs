/// Static linker for rbt AOT modules into one UEFI PE32+ image.
///
/// Layout (RVA 0 = __image_base):
///   .text  0x1000: UEFI stub, then each module's .text (16-aligned), in
///          command-line order. __text_base = the first module's text.
///   .rdata each module's .rodata (16-aligned), defaults, actor directory, then the
///          merged RBTGCTB1 table between __gctable and __gctable_end,
///          followed by the optional opaque image asset.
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
      Asset: byte[]
      /// Boot window the stub allocates for the runtime (bootInfo +0x90/+0x98).
      BootWindowBytes: int64 }

let defaultOptions =
    { Entry = "<main>"
      Start = "rt_kernel_start"
      ImageBase = 0x140000000UL
      LegacyGop1000 = false
      Asset = Array.empty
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

type Actor = { Id: uint64; Modules: (string * AotModule) list }

let private actorDirectory = "__osimg_actor_directory"
let private assetSymbol = "__osimg_asset"
let private actorPrefix id = sprintf "actor[%d]:" id

let linkWithActors (opts: Options) (kernel: (string * AotModule) list) (actors: Actor list) : Image =
    if kernel.IsEmpty then failwith "no input modules"
    // Scope is a separate key, never parsed from an input name. Neither a
    // spelling in a relocation nor a filename can select another group.
    let scopes = Dictionary<string, uint64>()
    scopes.Add("<osimg>", 0UL)
    let register id name =
        if not (scopes.TryAdd(name, id)) then failwithf "duplicate or reserved module name: %s" name
    for name, _ in kernel do register 0UL name
    let ids = HashSet<uint64>()
    let privateModules =
        [ for actor in actors do
            if actor.Id = 0UL then failwith "actor ID must be positive"
            if not (ids.Add actor.Id) then failwithf "duplicate actor ID %d" actor.Id
            let prefix = actorPrefix actor.Id
            for name, m in actor.Modules do
                let qualified = prefix + name
                register actor.Id qualified
                yield qualified, m ]
    let modules = if actors.IsEmpty then kernel else kernel @ privateModules
    for name, m in modules do
        if m.Arch <> 0 then failwithf "%s: arch %d is not x64" name m.Arch
    // ---- which weak defaults are needed ----
    let defined = HashSet<string>(kernel |> Seq.collect (fun (_, m) -> m.Symbols |> Seq.map (fun s -> s.Name)))
    let referenced =
        HashSet<string>(
            seq {
                yield opts.Entry
                yield opts.Start
                for _, m in kernel do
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
          ActorDirectorySymbol = if actors.IsEmpty then None else Some actorDirectory
          Asset = if opts.Asset.Length = 0 then None else Some (assetSymbol, opts.Asset.Length)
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
    let directoryOff = r
    let directorySize = if actors.IsEmpty then 0 else 8 + 32 * actors.Length
    r <- align16 (r + directorySize)
    let gcBlob =
        GcTable.merge [ for name, m in modules -> m.GcTable, modTextOff.[name] - textBaseOff, m.Text.Length ]
    let gcOff = r
    r <- align16 (r + gcBlob.Length)
    let assetOff = r
    let rdataSize = max 16 (Checked.(+) assetOff opts.Asset.Length)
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
            let start = secRva name s.Section
            let length =
                match s.Section with
                | ".text" -> m.Text.Length
                | ".rodata" -> m.Rodata.Length
                | _ -> m.Data.Length
            if s.Offset < 0 || s.Size < 0 || s.Offset > length - s.Size then
                failwithf "%s: symbol %s outside %s" name s.Name s.Section
            placed.Add { Name = s.Name; Section = s.Section; Rva = start + s.Offset; Size = s.Size; Module = name }
    for n, sec, bytes in defaults do
        let rva = if sec = ".rodata" then rdataRva + defOff.[n] else dataRva + defOff.[n]
        placed.Add { Name = n; Section = sec; Rva = rva; Size = bytes.Length; Module = "<osimg>" }
    let linkerSym n sec rva size = placed.Add { Name = n; Section = sec; Rva = rva; Size = size; Module = "<osimg>" }
    linkerSym "__image_base" "" 0 0
    linkerSym "__text_base" ".text" (textRva + textBaseOff) 0
    linkerSym "__gctable" ".rodata" (rdataRva + gcOff) gcBlob.Length
    linkerSym "__gctable_end" ".rodata" (rdataRva + gcOff + gcBlob.Length) 0
    linkerSym "__osimg_stub" ".text" textRva stubSize
    if not actors.IsEmpty then linkerSym actorDirectory ".rodata" (rdataRva + directoryOff) directorySize
    if opts.Asset.Length > 0 then linkerSym assetSymbol ".rodata" (rdataRva + assetOff) opts.Asset.Length
    let byName =
        placed |> Seq.groupBy (fun p -> struct (scopes.[p.Module], p.Name))
        |> Seq.map (fun (k, v) -> k, List.ofSeq v) |> dict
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
    let resolve (fromMod: string) (sym: string) (addend: int64) : int =
        let scope = scopes.[fromMod]
        if scope <> 0UL && sym = "__rbt_statics" then
            failwithf "%s: actor references __rbt_statics; keep mutable state in the actor heap" fromMod
        let address (p: Placed) =
            if not actors.IsEmpty && addend <> 0L && (addend < 0L || addend >= int64 p.Size) then
                failwithf "%s: relocation addend outside %s" fromMod sym
            p.Rva
        match byName.TryGetValue(struct (scope, sym)) with
        | true, defs ->
            match defs |> List.filter (fun p -> p.Module = fromMod) with
            | [ p ] -> address p
            | _ :: _ :: _ -> failwithf "%s: symbol %s defined more than once in the module" fromMod sym
            | [] ->
                match defs |> List.filter (fun p -> exported.Contains((p.Module, p.Name)) || p.Module = "<osimg>") with
                | [ p ] -> address p
                | _ :: _ :: _ as ps -> dupExport (sprintf "%s: symbol %s" fromMod sym) (ps |> List.map (fun p -> p.Module))
                | [] ->
                    match defs with
                    | [ p ] -> address p
                    | ps ->
                        failwithf "%s: symbol %s is ambiguous (defined in %s)" fromMod sym
                            (ps |> List.map (fun p -> p.Module) |> String.concat ", ")
        | false, _ ->
            unresolved.Add(sprintf "%s (referenced from %s)" sym fromMod) |> ignore
            0
    // Duplicate exported definitions are an error even if unreferenced.
    for KeyValue(struct (_, n), defs) in byName do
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
    opts.Asset.CopyTo(rdata, assetOff)

    let absRvas = ResizeArray<int>()
    let put32 (buf: byte[]) (off: int) (v: int64) =
        if v < int64 Int32.MinValue || v > int64 Int32.MaxValue then failwithf "rel32 out of range (%d)" v
        BitConverter.TryWriteBytes(Span<byte>(buf, off, 4), int32 v) |> ignore
    let put64 (buf: byte[]) (off: int) (v: uint64) =
        BitConverter.TryWriteBytes(Span<byte>(buf, off, 8), v) |> ignore

    let absolute buf off rva target =
        put64 buf off (opts.ImageBase + uint64 target)
        absRvas.Add rva

    // Only these linker-generated slots can name symbols in another scope.
    if not actors.IsEmpty then
        put64 rdata directoryOff (uint64 actors.Length)
        actors |> List.iteri (fun i actor ->
            let require name section =
                match byName.TryGetValue(struct (actor.Id, name)) with
                | true, [ p ] when p.Section = section -> p
                | _ -> failwithf "actor %d: expected one %s definition of %s" actor.Id section name
            let entry = require "<main>" ".text"
            let closure = require "rt_closure_entry" ".text"
            let literals = require "__rbt_heap_literals" ".rodata"
            let size = require "__rbt_heap_literals_size" ".rodata"
            let litOff = literals.Rva - rdataRva
            if entry.Size <= 0 || closure.Size <= 0 then failwithf "actor %d: empty entry" actor.Id
            if size.Module <> literals.Module || size.Size <> 8 || size.Rva + 8 <> literals.Rva ||
               BitConverter.ToUInt64(rdata, litOff - 8) <> uint64 literals.Size then
                failwithf "actor %d: invalid heap literal size at literals-8" actor.Id
            let record = directoryOff + 8 + 32 * i
            put64 rdata record actor.Id
            let pointer field (symbol: Placed) =
                let off = record + field
                absolute rdata off (rdataRva + off) (int64 symbol.Rva)
            pointer 8 entry
            pointer 16 closure
            pointer 24 literals)

    // ---- text relocations ----
    for name, m in modules do
        let baseOff = modTextOff.[name]
        for rl in m.Relocations do
            let s = resolve name rl.Symbol rl.Addend
            let width = match rl.SiteKind with Imm64 -> 10 | ShortBranch -> 1 | _ -> 4
            if rl.SitePos < 0 || rl.SitePos > m.Text.Length - width then
                failwithf "%s: relocation outside .text" name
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
                absolute text (site + 2) (siteRva + 2) (int64 s + rl.Addend)
            | k, sk -> failwithf "%s: unsupported relocation %A at site kind %A (%s)" name k sk rl.Symbol
    // ---- data relocations ----
    for name, m in modules do
        for rl in m.DataRelocations do
            let s = resolve name rl.Symbol rl.Addend
            let buf, start, sectionRva, length =
                match rl.Section with
                | ".rodata" -> rdata, modRoOff.[name], rdataRva, m.Rodata.Length
                | ".data" -> data, modDataOff.[name], dataRva, m.Data.Length
                | sec -> failwithf "%s: data relocation in unknown section %s" name sec
            if rl.Offset < 0 || rl.Offset > length - 8 then
                failwithf "%s: relocation outside %s" name rl.Section
            let off = start + rl.Offset
            absolute buf off (sectionRva + off) (int64 s + rl.Addend)

    // NativeHostStubs.kernelStart copies the size word's byte count before
    // splitting the remaining heap. Reserve the header page, null word,
    // standard cleaner/fired/root tables, stack and two aligned semispaces.
    // Actor literals are copied into separate windows, not this one.
    match byName.TryGetValue(struct (0UL, "__rbt_heap_literals_size")) with
    | true, [ size ] when size.Module <> "<osimg>" ->
        if size.Section <> ".rodata" || size.Size <> 8 then
            failwithf "%s: invalid kernel heap literal size word" size.Module
        let bytes = BitConverter.ToUInt64(rdata, size.Rva - rdataRva)
        let reserved = 4096L + 8L + 256L * 24L + 64L * 8L + 1048576L + 2L * 8L
        let capacity = max 0L (opts.BootWindowBytes - reserved)
        if bytes > uint64 capacity then
            failwithf "%s: kernel heap literals (%d bytes) exceed boot window capacity (%d bytes available in %d-byte window)"
                size.Module bytes capacity opts.BootWindowBytes
        match byName.TryGetValue(struct (0UL, "__rbt_heap_literals")) with
        | true, [ blob ] when blob.Section = ".rodata" && uint64 blob.Size = bytes -> ()
        | _ -> failwithf "%s: kernel heap literal size does not match __rbt_heap_literals" size.Module
    | _ -> ()

    // ---- stub ----
    let stub = UefiStub.generate (stubOpts imageEnd)
    if stub.Code.Length <> stubSize then failwith "stub size changed between passes"
    Array.Copy(stub.Code, 0, text, 0, stub.Code.Length)
    for off, sym in stub.Fixups do
        let s = resolve "<osimg>" sym 0L
        put32 text off (int64 s - int64 (textRva + off + 4))
    if unresolved.Count > 0 then
        failwithf "unresolved symbols:\n  %s" (String.concat "\n  " unresolved)

    let sections : Pe.Section list =
        [ { Name = ".text"; Rva = textRva; Bytes = text; VirtualSize = text.Length; Characteristics = Pe.Scn.text }
          { Name = ".rdata"; Rva = rdataRva; Bytes = rdata; VirtualSize = rdata.Length; Characteristics = Pe.Scn.rdata }
          { Name = ".data"; Rva = dataRva; Bytes = data; VirtualSize = data.Length; Characteristics = Pe.Scn.data } ]
    let pe = Pe.build opts.ImageBase textRva Pe.Subsystem.EfiApplication sections (List.ofSeq absRvas)

    // Native guest metadata in the last 64 bytes of the headers (SizeOfHeaders
    // at 212), after the section table. The DOS stub is not free: osimg seals
    // the build ID over bytes 64..95 after linking (Program.fs stampBuild).
    // Firmware ignores this block, so one set of EFI bytes serves both boot
    // paths. The reader is services/virtualization/hv_native.fs; bump the
    // version with it. Offsets within the block:
    //    0 u32 "RBTN"      4 u16 version = 2, u16 size = 64
    //    8 u32 start      12 u32 entry         16 u32 text base
    //   20 u32 gctable    24 u32 gctable end
    //   28 u32 actors     32 u32 actor directory bytes (both 0 = none)
    //   36 u32 asset      40 u32 asset bytes           (both 0 = none)
    //   44 u32 image end (excludes .reloc, as bootInfo +0x88)
    //   48 u64 boot window bytes               56 u64 reserved = 0
    // Addresses are RVAs.
    let metaBase = BitConverter.ToInt32(pe, 212) - 64
    if metaBase < 392 + 40 * int (BitConverter.ToUInt16(pe, 134)) then
        failwith "PE: no header room for native guest metadata"
    let meta32 off (v: int) = BitConverter.TryWriteBytes(Span<byte>(pe, metaBase + off, 4), v) |> ignore
    meta32 0 0x4E544252
    meta32 4 0x00400002
    meta32 8 (resolve "<osimg>" opts.Start 0L)
    meta32 12 (resolve "<osimg>" opts.Entry 0L)
    meta32 16 (textRva + textBaseOff)
    meta32 20 (rdataRva + gcOff)
    meta32 24 (rdataRva + gcOff + gcBlob.Length)
    if not actors.IsEmpty then
        meta32 28 (rdataRva + directoryOff)
        meta32 32 directorySize
    if opts.Asset.Length > 0 then
        meta32 36 (rdataRva + assetOff)
        meta32 40 opts.Asset.Length
    meta32 44 imageEnd
    put64 pe (metaBase + 48) (uint64 opts.BootWindowBytes)
    Pe.updateChecksum pe
    { Pe = pe
      Symbols =
        [ for p in placed |> Seq.sortBy (fun p -> p.Rva) do
            match scopes.[p.Module] with
            | 0UL -> yield p
            | id -> yield { p with Name = actorPrefix id + p.Name } ]
      TextRva = textRva
      TextBaseRva = textRva + textBaseOff
      EntryRva = resolve "<osimg>" opts.Entry 0L
      StubSize = stubSize
      AbsRelocs = absRvas.Count }

let link opts modules = linkWithActors opts modules []
