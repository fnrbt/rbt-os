// Runs the four environment libraries through the real RBT loader (rbt_dl.c),
// hosted in-process by the shared test backend LoaderHost.fsx.
// Usage: dotnet fsi --exec Loader.fsx /absolute/loader.so ELF_DIR

#load "../../../user/environments/posix/loader/LoaderHost.fsx"

open System
open System.IO
open System.Runtime.InteropServices
open LoaderHost

if fsi.CommandLineArgs.Length <> 3 then
    usage ()

let soname (stem: string) = $"lib{stem}.so.1"
let Posix = soname "rbtx_posix" // the canonical implementation
let Mem = soname "rbtx_mem"
let Surface = soname "rbtx_surface"
let Graphics = soname "rbtx_graphics"

// No slot planner: these images carry a BSS larger than a production slot allows.
configure Posix [ Posix; Mem; Surface; Graphics ] false

type Export =
    { Library: string
      Public: string
      Implementation: string
      Arity: int }

let exports =
    File.ReadAllLines(Path.Combine(__SOURCE_DIRECTORY__, "..", "exports.tsv"))
    |> Array.filter (fun line -> line <> "")
    |> Array.map (fun line ->
        match line.Split '\t' with
        | [| stem; _; name; implementation; arity |] ->
            { Library = soname stem
              Public = name
              Implementation = implementation
              Arity = int arity }
        | _ -> failwith $"exports.tsv: malformed line: {line}")

let findExport library name arity =
    match exports |> Array.filter (fun e -> e.Library = library && e.Public = name) with
    | [| found |] when found.Arity = arity -> found
    | _ -> failwith $"exports.tsv: expected exactly one {library} {name} with arity {arity}"

let run () =
    initialize ()

    // Surface comes first, so the canonical image arrives as its dependency. It is
    // then pinned explicitly, before any library call, until the final teardown.
    let surface = openModule Surface
    expectLoaded "surface open" [ Posix; Surface ]
    let canonical = openModule Posix
    let graphics = openModule Graphics
    let mem = openModule Mem
    let modules = [ Surface, surface; Graphics, graphics; Mem, mem; Posix, canonical ]
    equal "distinct handles" 4 (modules |> List.distinctBy snd |> List.length)

    // open_lib refuses to map a live image again, so these must coalesce.
    for library, handle in modules do
        equal $"reopened {library} handle" handle (openModule library)
        closeModule library handle

    expectLoaded "all open" [ Posix; Mem; Surface; Graphics ]

    // Public names stay in their own library; implementations are one shared copy.
    let facades = [ Mem, mem; Surface, surface; Graphics, graphics ]
    let roots = exports |> Array.map (fun e -> e.Implementation, symbol canonical e.Implementation)

    let expectSharedRoot facades =
        for name, root in roots do
            requireCodeIn Posix name root

            for library, handle in (Posix, canonical) :: facades do
                equal $"{name} through {library}" root (symbol handle name)

    expectSharedRoot facades

    for export in exports do
        need
            (facades |> List.exists (fun (library, _) -> library = export.Library))
            $"exports.tsv: unknown library {export.Library}"

        rejectSymbol canonical Posix export.Public

        for library, handle in facades do
            if exports |> Array.exists (fun e -> e.Library = library && e.Public = export.Public) then
                requireCodeIn library export.Public (symbol handle export.Public)
            else
                rejectSymbol handle library export.Public

    let publicSymbol library handle name arity =
        findExport library name arity |> ignore
        let address = symbol handle name
        requireCodeIn library name address // in the current mapping, never a retired one
        address

    let expectKinds facades =
        for (library, handle), expected in List.zip facades [ 1L; 2L; 3L ] do
            equal $"{library} rbtx_kind" expected (native1 (publicSymbol library handle "rbtx_kind" 1) 0L)

    expectKinds facades

    let memcmp = native3 (publicSymbol Mem mem "rbtx_memcmp" 3)
    let create = native3 (publicSymbol Surface surface "rbtx_create" 3)
    let tint = native1 (publicSymbol Surface surface "rbtx_tint" 1)
    let destroy = native1 (publicSymbol Surface surface "rbtx_destroy" 1)
    let paint = native4 (publicSymbol Graphics graphics "rbtx_paint" 4)

    let scratch = mapAnonymous PageSize ProtRW
    let left, right = int64 scratch, int64 scratch + 16L
    Marshal.Copy([| 1uy; 0xFFuy; 3uy |], 0, nativeint left, 3)
    Marshal.Copy([| 1uy; 0x01uy; 3uy |], 0, nativeint right, 3)
    equal "memcmp greater" 254L (memcmp left right 3L)
    equal "memcmp less" -254L (memcmp right left 3L)
    equal "memcmp equal prefix" 0L (memcmp left right 1L)

    // A 2x2 pixel buffer with a 16-byte guard on each side.
    let guardBytes = Array.create 16 0xA5uy
    let buffer = scratch + 64n
    let pixels = int64 buffer + 16L
    let pixelBytes = 16L

    let framed (color: int64) =
        Array.concat [ guardBytes; Array.concat (Array.replicate 4 (BitConverter.GetBytes(uint32 color))); guardBytes ]

    let expectPixels what color =
        let actual = Array.zeroCreate<byte> 48
        Marshal.Copy(buffer, actual, 0, actual.Length)
        equal what (framed color) actual

    // Two live surfaces, created by one library and painted by another.
    let firstTint, secondTint, painted, unused = 0x01020304L, 0x80000001L, 0xF1E2D3C4L, 0x0BADF00DL
    let first = create 2L 2L firstTint
    let second = create 2L 2L secondTint
    equal "first surface id" 1L first
    need (second > 0L && second <> first) $"second surface id {second} is not a new positive id"
    equal "first tint" firstTint (tint first)
    equal "second tint" secondTint (tint second)

    Marshal.Copy(framed 0L, 0, buffer, 48)
    equal "paint returns previous tint" secondTint (paint second painted pixels pixelBytes)
    expectPixels "painted pixels" painted
    equal "paint visible to surface" painted (tint second)
    equal "other surface unaffected" firstTint (tint first)

    equal "paint with short buffer" -1L (paint second unused pixels (pixelBytes - 1L))
    equal "paint with null buffer" -1L (paint second unused 0L pixelBytes)
    equal "tint after rejected paints" painted (tint second)
    equal "destroy" 1L (destroy second)
    equal "destroy twice" 0L (destroy second)
    equal "destroyed tint" -1L (tint second)
    equal "paint destroyed surface" -1L (paint second unused pixels pixelBytes)
    expectPixels "pixels after rejected paints" painted

    let replacement = create 2L 2L secondTint
    need (replacement > 0L && replacement <> first && replacement <> second) $"replacement id {replacement} is not fresh"
    equal "paint stale id" -1L (paint second unused pixels pixelBytes)
    equal "destroy stale id" 0L (destroy second)
    equal "stale tint" -1L (tint second)
    expectPixels "pixels after stale paint" painted
    equal "replacement tint" secondTint (tint replacement)
    equal "first tint after reuse" firstTint (tint first)
    equal "destroy replacement" 1L (destroy replacement)

    // The registry must outlive every facade, held only by the canonical pin.
    let implementation library name arity =
        native1 (symbol canonical (findExport library name arity).Implementation)

    let canonicalTint = implementation Surface "rbtx_tint" 1

    closeModule Surface surface
    closeModule Mem mem
    expectLoaded "surface and mem closed" [ Posix; Graphics ]
    equal "graphics alone paints surviving surface" firstTint (paint first painted pixels pixelBytes)
    closeModule Graphics graphics
    expectLoaded "root only" [ Posix ]
    equal "surviving tint through root" painted (canonicalTint first)

    // Map every facade afresh. Shadowing puts the stale handles and pointers out of reach.
    let surface = openModule Surface
    let graphics = openModule Graphics
    let mem = openModule Mem
    let facades = [ Mem, mem; Surface, surface; Graphics, graphics ]
    expectLoaded "facades reopened" [ Posix; Mem; Surface; Graphics ]
    expectSharedRoot facades
    expectKinds facades

    let memcmp = native3 (publicSymbol Mem mem "rbtx_memcmp" 3)
    let tint = native1 (publicSymbol Surface surface "rbtx_tint" 1)
    let destroy = native1 (publicSymbol Surface surface "rbtx_destroy" 1)
    let paint = native4 (publicSymbol Graphics graphics "rbtx_paint" 4)
    let repainted = 0x55667788L
    equal "reopened memcmp" 254L (memcmp left right 3L)
    equal "reopened paint returns surviving tint" painted (paint first repainted pixels pixelBytes)
    expectPixels "repainted pixels" repainted
    equal "reopened surface sees repaint" repainted (tint first)
    equal "reopened destroy" 1L (destroy first)
    equal "destroyed through root" -1L (canonicalTint first)

    for library, handle in facades do
        closeModule library handle

    expectLoaded "root only again" [ Posix ]

    // Simulated process teardown: data is released, all sealed code stays RX.
    closeModule Posix canonical
    expectLoaded "teardown" []
    equal "physical opens" [| 1; 2; 2; 2 |] (images |> Array.map (fun image -> image.Opens))

finish
    "RBT loader ran 4 ELF images: one canonical implementation, W^X pages, scoped kinds 1/2/3, state kept across root-only -> reopened facades; teardown released data and leaves sealed code RX until process exit"
    run
