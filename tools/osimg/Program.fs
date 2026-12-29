/// osimg: link rbt AOT modules (RBTAOTM1 .rbo files) into a UEFI PE32+
/// BOOTX64.EFI. See Link.fs for the layout and UefiStub.fs for the boot
/// contract (rt_kernel_start(bootInfo, entry)).
module OsImg.Program

open System
open System.IO
open OsImg.AotFile

let usage () =
    eprintfn """usage:
  osimg link -o OUT.efi [--entry SYM] [--start SYM] [--map OUT.map]
             [--image-base HEX] [--boot-window-mib N (8)] [--no-legacy-gop]
             [--asset FILE] [--actor ID FILE.rbo]... IN.rbo...
      --asset embeds one read-only blob (boot info +0xA8 pointer, +0xB0 byte count)
      each positive decimal actor ID links FILE.rbo with its private
      .kernel.rbo, .runtime.rbo and optional .crypto.rbo companions
      link modules into a UEFI image (default entry <main>, start rt_kernel_start)
  osimg gen-hello OUT.rbo     write the hand-assembled self-test module
                              (link it with --entry %s)
  osimg gen-minirt OUT.rbo    write a stand-in runtime (rt_kernel_start, rt_gc, rt_oom)
                              that runs an rbt entry-convention <main> on a 64 KiB heap
  osimg dump IN.rbo           print a module's sections, symbols and relocations
  osimg selftest              in-process checks (format round trip, link, PE)""" TestModules.helloEntry
    2

let dump (path: string) =
    let m = read (File.ReadAllBytes path)
    printfn "%s: arch=%d text=%d rodata=%d data=%d symbols=%d relocs=%d datarelocs=%d gctable=%dB"
        path m.Arch m.Text.Length m.Rodata.Length m.Data.Length m.Symbols.Length m.Relocations.Length
        m.DataRelocations.Length m.GcTable.Length
    for s in m.Symbols do
        printfn "  sym %-8s %6x %6x %s%s%s" s.Section s.Offset s.Size s.Name (if s.IsExported then " (exported)" else "")
            (if s.Align > 1 then sprintf " align %d" s.Align else "")
    for r in m.Relocations do
        printfn "  rel .text %6x site %A@%x %A %s%+d" r.Offset r.SiteKind r.SitePos r.Kind r.Symbol r.Addend
    for r in m.DataRelocations do
        printfn "  rel %s %6x Abs64 %s%+d" r.Section r.Offset r.Symbol r.Addend
    for n, s, e in GcTable.functions m.GcTable do
        printfn "  gc  %6x..%6x %s" s e n
    0

let writeMap (path: string) (img: Link.Image) (imageBase: uint64) =
    use w = new StreamWriter(path)
    fprintfn w "# osimg map: image base 0x%x (preferred; UEFI relocates), text base rva 0x%x, stub %d bytes" imageBase img.TextBaseRva img.StubSize
    fprintfn w "# rva      size     section  module  name"
    for p in img.Symbols do
        fprintfn w "%08x %8x %-8s %s %s" p.Rva p.Size (if p.Section = "" then "-" else p.Section) p.Module p.Name

// The loader may relocate code and data. Bind the original image and the
// exact symbol map before loading, in the unused DOS stub (see LogCrash).
let private stampBuild (pe: byte[]) (map: string option) =
    use hash = Security.Cryptography.IncrementalHash.CreateHash(Security.Cryptography.HashAlgorithmName.SHA256)
    Array.Clear(pe, Pe.checksumOffset, 4)
    hash.AppendData pe
    match map with
    | Some path ->
        use input = File.OpenRead path
        hash.AppendData(Security.Cryptography.SHA256.HashData input)
    | None -> ()
    let digest = hash.GetHashAndReset()
    Array.Copy(digest, 0, pe, 64, digest.Length)
    Pe.updateChecksum pe

let private actorId (value: string) =
    match UInt64.TryParse(value, Globalization.NumberStyles.None, Globalization.CultureInfo.InvariantCulture) with
    | true, id when id > 0UL -> id
    | _ -> failwithf "invalid actor ID '%s': expected a positive decimal integer" value

let private loadModule (path: string) = Path.GetFileName path, read (File.ReadAllBytes path)

let private loadActor (id, path: string) : Link.Actor =
    let crypto = Path.ChangeExtension(path, ".crypto.rbo")
    { Id = id
      Modules =
        [ yield loadModule path
          yield loadModule (Path.ChangeExtension(path, ".kernel.rbo"))
          yield loadModule (Path.ChangeExtension(path, ".runtime.rbo"))
          if File.Exists crypto then yield loadModule crypto ] }

let linkCmd (args: string list) =
    let mutable opts = Link.defaultOptions
    let mutable out = None
    let mutable map = None
    let inputs = ResizeArray<string>()
    let actors = ResizeArray<uint64 * string>()
    let rec go =
        function
        | "-o" :: v :: rest -> out <- Some v; go rest
        | "--entry" :: v :: rest -> opts <- { opts with Entry = v }; go rest
        | "--start" :: v :: rest -> opts <- { opts with Start = v }; go rest
        | "--map" :: v :: rest -> map <- Some v; go rest
        | "--asset" :: _ when opts.Asset.Length <> 0 -> failwith "only one --asset is supported"
        | "--asset" :: path :: rest when not (path.StartsWith "-") ->
            let bytes = File.ReadAllBytes path
            if bytes.Length = 0 then failwithf "--asset: empty file: %s" path
            opts <- { opts with Asset = bytes }
            go rest
        | "--asset" :: _ -> failwith "--asset requires FILE"
        | "--actor" :: id :: path :: rest -> actors.Add(actorId id, path); go rest
        | "--actor" :: _ -> failwith "--actor requires ID FILE.rbo"
        | "--image-base" :: v :: rest ->
            opts <- { opts with ImageBase = Convert.ToUInt64(v.Replace("0x", ""), 16) }; go rest
        | "--boot-window-mib" :: v :: rest ->
            opts <- { opts with BootWindowBytes = int64 (int v) * 1024L * 1024L }; go rest
        | "--no-legacy-gop" :: rest -> opts <- { opts with LegacyGop1000 = false }; go rest
        | f :: rest when not (f.StartsWith "-") -> inputs.Add f; go rest
        | f :: _ -> failwithf "unknown option %s" f
        | [] -> ()
    go args
    match out with
    | None -> usage ()
    | Some out ->
        let mods = [ for f in inputs -> loadModule f ]
        let groups = [ for actor in actors -> loadActor actor ]
        let img = Link.linkWithActors opts mods groups
        map |> Option.iter (fun m -> writeMap m img opts.ImageBase)
        stampBuild img.Pe map
        File.WriteAllBytes(out, img.Pe)
        printfn "osimg: %s: %d bytes, %d module(s), entry %s @rva 0x%x, start %s, %d absolute relocation(s)"
            out img.Pe.Length (mods.Length + List.sumBy (fun (g: Link.Actor) -> g.Modules.Length) groups)
            opts.Entry img.EntryRva opts.Start img.AbsRelocs
        0

let private actorTests check (kernel: AotModule) gc =
    let sym name section offset =
        { Name = name; Section = section; Offset = offset; Size = 8; IsExported = true; Align = 8 }
    let main =
        { empty with
            Text = [| 0xe8uy; 0uy; 0uy; 0uy; 0uy; 0xc3uy; 0uy; 0uy |]
            Rodata = Array.append (BitConverter.GetBytes 8UL) (BitConverter.GetBytes 42UL)
            Data = Array.zeroCreate 16
            Symbols =
                [| sym "<main>" ".text" 0; sym "__rbt_functable" ".data" 0; sym "__rbt_statics" ".data" 8
                   sym "__rbt_heap_literals_size" ".rodata" 0; sym "__rbt_heap_literals" ".rodata" 8 |]
            Relocations =
                [| { Offset = 0; SitePos = 1; SiteKind = LongBranch; Kind = CallRel; Symbol = "rt_closure_entry"; Addend = 0L } |]
            DataRelocations = [| { Section = ".data"; Offset = 0; Symbol = "private"; Addend = 0L } |]
            GcTable = gc }
    let code name = { empty with Text = Array.create 8 0xc3uy; Symbols = [| sym name ".text" 0 |] }
    let actor id m : Link.Actor =
        { Id = id; Modules = [ "main", m; "kernel", code "rt_closure_entry"; "runtime", code "private" ] }
    let link host groups =
        Link.linkWithActors { Link.defaultOptions with Entry = TestModules.helloEntry } [ "kernel", host ] groups
    let d = actor 7UL main
    let asset = Array.init 4099 (fun i -> byte (i + 17))
    let img =
        Link.linkWithActors { Link.defaultOptions with Entry = TestModules.helloEntry; Asset = asset }
            [ "kernel", kernel ] [ d; actor 9UL main ]
    let pe = img.Pe
    let intAt off = BitConverter.ToInt32(pe, off)
    let headers = intAt 60 + 24 + 240
    let fileOffset index rva =
        let section = headers + index * 40
        intAt (section + 20) + rva - intAt (section + 12)
    let rva name = (img.Symbols |> List.find (fun p -> p.Name = name)).Rva
    let u64 off = BitConverter.ToUInt64(pe, off)
    let va name = Link.defaultOptions.ImageBase + uint64 (rva name)
    let directory = fileOffset 1 (rva "__osimg_actor_directory")
    let validRecord offset id prefix =
        let entry = prefix + "<main>"
        let closure = prefix + "rt_closure_entry"
        let literals = prefix + "__rbt_heap_literals"
        let table = prefix + "__rbt_functable"
        let pc = rva entry
        u64 offset = id && u64 (offset + 8) = va entry && u64 (offset + 16) = va closure &&
        u64 (offset + 24) = va literals && u64 (fileOffset 1 (rva literals) - 8) = 8UL &&
        pc + 5 + intAt (fileOffset 0 pc + 1) = rva closure &&
        u64 (fileOffset 2 (rva table)) = va (prefix + "private")
    check "actor directory and private code/table bindings survive repeated module and symbol names"
        (u64 directory = 2UL && validRecord (directory + 8) 7UL "actor[7]:" &&
         validRecord (directory + 40) 9UL "actor[9]:" && img.AbsRelocs = 10)
    let gcStart = fileOffset 1 (rva "__gctable")
    let gcEnd = fileOffset 1 (rva "__gctable_end")
    let assetRva = rva "__osimg_asset"
    let assetStart = fileOffset 1 assetRva
    let ro = headers + 40
    check "opaque asset follows GC data and ends inside read-only .rdata without padding in its length"
        (assetStart >= gcEnd && assetRva % 16 = 0 && intAt (ro + 36) = 0x40000040 &&
         assetRva + asset.Length = intAt (ro + 12) + intAt (ro + 8) &&
         pe.AsSpan(assetStart, asset.Length).SequenceEqual(asset.AsSpan()))
    // lea rax,[rip+disp32]; mov [r15+0xa8],rax; mov eax,len; mov [r15+0xb0],rax
    let stubStart = fileOffset 0 img.TextRva
    let store = pe.AsSpan(stubStart, img.StubSize).IndexOf([| 0x49uy; 0x89uy; 0x87uy; 0xa8uy; 0uy; 0uy; 0uy |].AsSpan())
    let pos = stubStart + store
    check "boot info points at the relocated asset and records its exact byte length"
        (store >= 7 && pe.[pos-7..pos-5] = [| 0x48uy; 0x8duy; 0x05uy |] &&
         img.TextRva + store + intAt (pos - 4) = assetRva && pe.[pos+7] = 0xb8uy &&
         intAt (pos+8) = asset.Length && pe.[pos+12..pos+18] = [| 0x49uy; 0x89uy; 0x87uy; 0xb0uy; 0uy; 0uy; 0uy |])
    check "actor GC functions use the linked text base"
        (GcTable.functions pe.[gcStart..gcEnd-1] =
            [ for prefix in [ "actor[7]:"; "actor[9]:" ] do
                let start = rva (prefix + "<main>") - img.TextBaseRva
                yield "f", start, start + 8 ])
    let rejects (expected: string) host groups =
        try link host groups |> ignore; false
        with Failure message -> message.Contains expected
    let call target = { main with Relocations = [| { main.Relocations.[0] with Symbol = target } |] }
    let slot (m: AotModule) target = { m with DataRelocations = [| { m.DataRelocations.[0] with Symbol = target } |] }
    check "actor may not import kernel symbols or linker defaults"
        (rejects "unresolved symbols" kernel [ actor 7UL (call TestModules.helloEntry) ] &&
         rejects "unresolved symbols" kernel [ actor 7UL (slot main "__image_base") ])
    check "kernel and sibling actor cannot import private code, even using qualified map names"
        (rejects "unresolved symbols" (slot kernel "private") [ d ] &&
         rejects "unresolved symbols" (slot kernel "actor[7]:private") [ d ] &&
         rejects "unresolved symbols" kernel [ d; actor 9UL (call "actor[7]:private") ])
    check "actor cannot reference static storage from code or data"
        (rejects "references __rbt_statics" kernel [ actor 7UL (call "__rbt_statics") ] &&
         rejects "references __rbt_statics" kernel [ actor 7UL (slot main "__rbt_statics") ])
    check "invalid or repeated actor IDs are refused"
        (rejects "duplicate actor ID" kernel [ d; d ] &&
         ([ "0"; "-1"; "1.5"; "18446744073709551616" ] |> List.forall (fun value ->
            try actorId value |> ignore; false with Failure _ -> true)))
    check "actor literal length must agree with the preceding size word"
        (rejects "invalid heap literal size" kernel [ actor 7UL { main with Rodata = Array.zeroCreate 16 } ])
    let literalImage bytes =
        let rodata = Array.zeroCreate<byte> (bytes + 8)
        BitConverter.TryWriteBytes(rodata.AsSpan(), int64 bytes) |> ignore
        let literals =
            { empty with Rodata = rodata
                         Symbols = [| sym "__rbt_heap_literals_size" ".rodata" 0
                                      { sym "__rbt_heap_literals" ".rodata" 8 with Size = bytes } |] }
        Link.link { Link.defaultOptions with Entry = TestModules.helloEntry; BootWindowBytes = 2L <<< 20 }
            [ "kernel", kernel; "literals", literals ]
    let capacity = (1 <<< 20) - 4096 - 6656 - 8 - 16
    let plain = literalImage capacity
    check "kernel literals fit up to the boot heap boundary with no image asset"
        (plain.Symbols |> List.forall (fun p -> p.Name <> "__osimg_asset"))
    check "kernel literals cannot consume the boot tables or stack"
        (try literalImage (capacity + 8) |> ignore; false
         with Failure message -> message.Contains "kernel heap literals" && message.Contains "boot window")

let selftest () =
    let mutable fails = 0
    let check name ok =
        printfn "  %s: %s" (if ok then "PASS" else "FAIL") name
        if not ok then fails <- fails + 1
    let m = TestModules.hello ()
    let b1 = write m
    let m2 = read b1
    check "RBTAOTM1 write/read/write byte-identical" (write m2 = b1)
    check "round trip keeps symbols and relocations"
        (m2.Symbols = m.Symbols && m2.Relocations = m.Relocations && m2.DataRelocations = m.DataRelocations)
    // One 8-byte function and one bitmap word per object. A return PC
    // at offset 8 must not be rescued by the following object's extent.
    let gc pc =
        Array.concat [
            System.Text.Encoding.ASCII.GetBytes "RBTGCTB1"
            [| 1; 1; 1; 1; 1
               0; 8; 16; 0; 1; 0; 1
               pc; 16; -8; 1; 0; 0; 1 |] |> Array.collect (fun (x: int) -> BitConverter.GetBytes x)
            BitConverter.GetBytes 1UL
            [| byte 'f' |] ]
    let merged = GcTable.merge [ gc 4, 0, 8; gc 5, 16, 8 ]
    check "GC merge rebases return PCs and shares bitmap slices across modules"
        (GcTable.functions merged = [ "f", 0, 8; "f", 16, 24 ] &&
         BitConverter.ToInt32(merged, 20) = 1 && BitConverter.ToInt32(merged, 112) = 21)
    let rejectsGc tables =
        try GcTable.merge tables |> ignore; false
        with Failure _ -> true
    check "GC merge rejects invalid local ownership, out-of-text extents and overlapping modules"
        (rejectsGc [ gc 8, 0, 8; gc 4, 8, 8 ] && rejectsGc [ gc 4, 0, 7 ] &&
         rejectsGc [ gc 4, 0, 8; gc 4, 7, 8 ])
    let opts = { Link.defaultOptions with Entry = TestModules.helloEntry }
    let img = Link.link opts [ "hello", m ]
    let pe = img.Pe
    let u16 o = int (BitConverter.ToUInt16(pe, o))
    let u32 o = int (BitConverter.ToUInt32(pe, o))
    let peOff = u32 60
    check "PE signature + AMD64 + PE32+ + EFI application"
        (u32 peOff = 0x4550 && u16 (peOff + 4) = 0x8664 && u16 (peOff + 24) = 0x20B && u16 (peOff + 24 + 68) = 10)
    check "4 sections (.text .rdata .data .reloc)" (u16 (peOff + 6) = 4)
    let dd5 = peOff + 24 + 112 + 5 * 8
    let ft = img.Symbols |> List.find (fun p -> p.Name = "osimg_test.ft_target")
    check "Align 64 unit lands 64-aligned" (ft.Rva % 64 = 0)
    check "RBTAOTM1 v2 symbol alignment survives the round trip"
        ((m2.Symbols |> Array.find (fun s -> s.Name = "osimg_test.ft_target")).Align = 64 && m2.TextAlign = 64)
    check "base relocation directory present (2 DIR64: Imm64 + .data slot)" (u32 dd5 <> 0 && img.AbsRelocs = 2)
    // An image with no absolute relocations must still be relocatable (no
    // IMAGE_FILE_RELOCS_STRIPPED), or EDK2 only loads it at ImageBase.
    let img2 = Link.link Link.defaultOptions [ "minirt", TestModules.minirt (); "main", { empty with Text = [| 0xC3uy |]; Symbols = [| { Name = "<main>"; Section = ".text"; Offset = 0; Size = 1; IsExported = true; Align = 0 } |] } ]
    let pe2 = img2.Pe
    let peOff2 = int (BitConverter.ToUInt32(pe2, 60))
    check "image without relocations is not RELOCS_STRIPPED" (img2.AbsRelocs = 0 && (int (BitConverter.ToUInt16(pe2, peOff2 + 22)) &&& 1) = 0)
    actorTests check m (gc 5)
    (try
        Link.link { opts with Entry = "nope" } [ "hello", m ] |> ignore
        check "unresolved entry is an error" false
     with ex -> check "unresolved entry is an error" (ex.Message.Contains "unresolved symbols" && ex.Message.Contains "nope"))
    (try
        Link.link opts [ "a", m; "b", m ] |> ignore
        check "duplicate exported symbol is an error" false
     with ex -> check "duplicate exported symbol is an error" (ex.Message.Contains "exported by several"))
    (try
        let fake = { empty with Text = [| 0xC3uy |]; Symbols = [| for n in [ "rt_kernel_start"; "rt_gc" ] -> { Name = n; Section = ".text"; Offset = 0; Size = 1; IsExported = true; Align = 0 } |] }
        Link.link opts [ "minirt", TestModules.minirt (); "k.kernel", fake; "main", m ] |> ignore
        check "minirt next to a real runtime is a clear error" false
     with ex -> check "minirt next to a real runtime is a clear error" (ex.Message.Contains "stand-in runtime" && ex.Message.Contains "OUT.runtime.rbo"))
    printfn "osimg selftest: %s" (if fails = 0 then "PASS" else sprintf "FAIL (%d)" fails)
    if fails = 0 then 0 else 1

[<EntryPoint>]
let main argv =
    try
        match List.ofArray argv with
        | "link" :: rest -> linkCmd rest
        | [ "gen-hello"; out ] ->
            File.WriteAllBytes(out, write (TestModules.hello ()))
            printfn "osimg: wrote %s (link with --entry %s)" out TestModules.helloEntry
            0
        | [ "gen-minirt"; out ] ->
            File.WriteAllBytes(out, write (TestModules.minirt ()))
            printfn "osimg: wrote %s (stand-in rt_kernel_start: calls <main>(ctx))" out
            0
        | [ "dump"; f ] -> dump f
        | [ "selftest" ] -> selftest ()
        | _ -> usage ()
    with ex ->
        eprintfn "osimg: error: %s" ex.Message
        1
