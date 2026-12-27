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
             [--image-base HEX] [--boot-window-mib N (8)] [--no-legacy-gop] IN.rbo...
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

let linkCmd (args: string list) =
    let mutable opts = Link.defaultOptions
    let mutable out = None
    let mutable map = None
    let inputs = ResizeArray<string>()
    let rec go =
        function
        | "-o" :: v :: rest -> out <- Some v; go rest
        | "--entry" :: v :: rest -> opts <- { opts with Entry = v }; go rest
        | "--start" :: v :: rest -> opts <- { opts with Start = v }; go rest
        | "--map" :: v :: rest -> map <- Some v; go rest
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
        let mods = [ for f in inputs -> Path.GetFileName f, read (File.ReadAllBytes f) ]
        let img = Link.link opts mods
        map |> Option.iter (fun m -> writeMap m img opts.ImageBase)
        stampBuild img.Pe map
        File.WriteAllBytes(out, img.Pe)
        printfn "osimg: %s: %d bytes, %d module(s), entry %s @rva 0x%x, start %s, %d absolute relocation(s)"
            out img.Pe.Length mods.Length opts.Entry img.EntryRva opts.Start img.AbsRelocs
        0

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
    let fails0 = fails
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
    ignore fails0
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
