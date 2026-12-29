// Hosts the real RBT loader (rbt_dl.c) in-process and runs the four environment
// libraries through it. The host supplies memory and file callbacks only; ELF
// loading, relocation, symbol scope and lifetime all belong to the loader.
// Usage: dotnet fsi --exec Loader.fsx /absolute/loader.so ELF_DIR

open System
open System.Collections.Generic
open System.IO
open System.Runtime.InteropServices

let need ok message = if not ok then failwith message

// ---- libc: memory only ----

[<DllImport("libc.so.6", SetLastError = true)>]
extern nativeint mmap(nativeint address, unativeint length, int protection, int flags, int fd, int64 offset)

[<DllImport("libc.so.6", SetLastError = true)>]
extern int mprotect(nativeint address, unativeint length, int protection)

[<DllImport("libc.so.6", SetLastError = true)>]
extern int munmap(nativeint address, unativeint length)

[<DllImport("libc.so.6")>]
extern nativeint memcpy(nativeint destination, nativeint source, unativeint length)

let PageSize = 4096UL
let ProtNone = 0
let ProtR = 1
let ProtRW = 3
let ProtRX = 5

let mapAnonymous (length: uint64) protection =
    let address = mmap (0n, unativeint length, protection, 0x22, -1, 0L) // MAP_PRIVATE | MAP_ANONYMOUS
    need (address <> -1n) $"mmap failed: errno {Marshal.GetLastPInvokeError()}"
    address

// ---- Native signatures ----

[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type OpenLib = delegate of nativeint * nativeint * nativeint * nativeint -> int
[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type Transfer = delegate of nativeint * uint64 * uint64 * nativeint * unativeint -> int
[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type HandleOp = delegate of nativeint * uint64 -> int
[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type AllocCode = delegate of nativeint * uint64 * nativeint * nativeint -> int
[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type AllocData = delegate of nativeint * uint64 * nativeint -> int
[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type DataOp = delegate of nativeint * uint64 * uint64 -> int
[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type InvokeOp = delegate of nativeint * uint64 -> unit
[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type VoidFunction = delegate of unit -> unit

[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type DlInit = delegate of nativeint * nativeint * nativeint * unativeint -> int
[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type DlError = delegate of nativeint -> nativeint
[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type DlOpen = delegate of nativeint * nativeint -> nativeint
[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type DlSym = delegate of nativeint * nativeint * nativeint -> nativeint
[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type DlClose = delegate of nativeint * nativeint -> int
[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type PhdrCallback = delegate of nativeint * unativeint * nativeint -> int
[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type DlIterate = delegate of nativeint * nativeint * nativeint -> int

[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type Native1 = delegate of int64 -> int64
[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type Native3 = delegate of int64 * int64 * int64 -> int64
[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type Native4 = delegate of int64 * int64 * int64 * int64 -> int64

let native1 address =
    let f = Marshal.GetDelegateForFunctionPointer<Native1> address
    fun a -> f.Invoke a

let native3 address =
    let f = Marshal.GetDelegateForFunctionPointer<Native3> address
    fun a b c -> f.Invoke(a, b, c)

let native4 address =
    let f = Marshal.GetDelegateForFunctionPointer<Native4> address
    fun a b c d -> f.Invoke(a, b, c, d)

// ---- Trusted images and their page plans ----

type State =
    | Reserved // PROT_NONE, not yet handed out
    | Writable // RW: live data, or code still being filled
    | ReadOnly
    | Sealed // RX, kept until process exit
    | Released // unmapped

[<ReferenceEquality>]
type Segment =
    { Start: uint64 // page-aligned offset from the load bias
      Pages: uint64
      Code: bool
      Write: bool
      mutable Address: uint64
      mutable State: State }

    member s.Size = s.Pages * PageSize

    member s.Contains(address: uint64, length: uint64) =
        address >= s.Address && length <= s.Size && address - s.Address <= s.Size - length

[<ReferenceEquality>]
type Image =
    { Name: string
      Handle: uint64
      Bytes: byte[]
      Span: uint64
      Segments: Segment[]
      mutable Base: uint64 // of the current mapping
      mutable Opens: int } // physical opens so far

let planImage name handle (bytes: byte[]) =
    let u16 (at: int) = BitConverter.ToUInt16(bytes, at)
    let u32 (at: int) = BitConverter.ToUInt32(bytes, at)
    let u64 (at: int) = BitConverter.ToUInt64(bytes, at)
    // \x7fELF, 64-bit, little-endian, x86-64
    need
        (bytes.Length >= 64 && u32 0 = 0x464C457Fu && bytes[4] = 2uy && bytes[5] = 1uy && u16 18 = 62us)
        $"{name}: not an x86-64 ELF image"
    need (u16 54 = 56us) $"{name}: unexpected program header size"

    let segments =
        [| for i in 0 .. int (u16 56) - 1 do
               let header = int (u64 32) + i * 56
               let flags, address, size = u32 (header + 4), u64 (header + 16), u64 (header + 40)

               if u32 header = 1u && size > 0UL then
                   let first = address / PageSize
                   let last = (address + size + PageSize - 1UL) / PageSize
                   need (flags &&& 3u <> 3u) $"{name}: writable and executable segment"

                   { Start = first * PageSize
                     Pages = last - first
                     Code = flags &&& 1u <> 0u
                     Write = flags &&& 2u <> 0u
                     Address = 0UL
                     State = Reserved } |]

    need (segments.Length > 0) $"{name}: no loadable segments"

    for a, b in Array.pairwise segments do
        need (a.Start + a.Size <= b.Start) $"{name}: segments share pages or are out of order"

    let last = Array.last segments

    { Name = name
      Handle = handle
      Bytes = bytes
      Span = last.Start + last.Size
      Segments = segments
      Base = 0UL
      Opens = 0 }

let soname (stem: string) = $"lib{stem}.so.1"
let Posix = "rbtx_posix" // the canonical implementation
let Mem = "rbtx_mem"
let Surface = "rbtx_surface"
let Graphics = "rbtx_graphics"

let loaderPath, elfDirectory =
    match fsi.CommandLineArgs with
    | [| _; loader; directory |] when Path.IsPathFullyQualified loader -> loader, directory
    | _ ->
        eprintfn "usage: Loader.fsx /absolute/loader.so ELF_DIR"
        exit 2

let images =
    [| Posix; Mem; Surface; Graphics |]
    |> Array.mapi (fun i stem ->
        let name = soname stem
        planImage name (uint64 i + 1UL) (File.ReadAllBytes(Path.Combine(elfDirectory, name))))

// ---- Loader callbacks ----

let failures = List<string>()

// No managed exception may cross the native loader's frames.
let guard name (action: unit -> unit) =
    try
        action ()
        0
    with e ->
        failures.Add($"{name}: {e.Message}")
        (-1)

// The loader closes each file before recursing into its dependencies, so at most
// one image is being populated at a time and every allocation belongs to it.
let mutable loading: Image option = None

let loadingImage () =
    match loading with
    | Some image -> image
    | None -> failwith "no image is being loaded"

/// Sealed code of earlier mappings (address, size): never unmapped, RX until process exit.
let retiredCode = List<uint64 * uint64>()

let findSegment what predicate =
    match images |> Array.tryPick (fun image -> Array.tryFind predicate image.Segments) with
    | Some segment -> segment
    | None -> failwith $"no matching segment for {what}"

let protect (segment: Segment) protection state =
    need
        (mprotect (nativeint segment.Address, unativeint segment.Size, protection) = 0)
        $"mprotect failed: errno {Marshal.GetLastPInvokeError()}"
    segment.State <- state

let release (segment: Segment) =
    need
        (munmap (nativeint segment.Address, unativeint segment.Size) = 0)
        $"munmap failed: errno {Marshal.GetLastPInvokeError()}"
    segment.State <- Released

/// Activates the next planned segment, which must match the loader's request.
let activate code pages =
    let image = loadingImage ()

    match image.Segments |> Array.tryFind (fun s -> s.State = Reserved) with
    | Some segment when segment.Code = code && segment.Pages = pages ->
        protect segment ProtRW Writable
        segment.Address
    | _ -> failwith $"{image.Name}: allocation (code={code}, pages={pages}) does not match the program headers"

let unsealedCode (id: uint64) =
    findSegment $"unsealed code region 0x{id:x}" (fun s -> s.Code && s.State = Writable && s.Address = id)

let liveData (address: uint64) (pages: uint64) =
    findSegment $"data 0x{address:x}+{pages} pages" (fun s ->
        not s.Code
        && (s.State = Writable || s.State = ReadOnly)
        && s.Address = address
        && s.Pages = pages)

let openLib =
    OpenLib(fun _ name sizeOut handleOut ->
        guard "open_lib" (fun () ->
            let name = Marshal.PtrToStringUTF8 name
            need loading.IsNone $"{name}: another image is still open"

            match images |> Array.tryFind (fun i -> i.Name = name) with
            | None -> failwith $"{name}: not one of the trusted images"
            | Some image ->
                // A fully closed facade may be mapped once more; the canonical image never.
                if image.Opens > 0 then
                    let closed =
                        image.Segments
                        |> Array.forall (fun s -> s.State = (if s.Code then Sealed else Released))

                    need (image.Opens = 1 && name <> soname Posix && closed) $"{name}: physical reopen refused"

                    for segment in image.Segments do
                        if segment.Code then
                            retiredCode.Add((segment.Address, segment.Size))

                image.Base <- uint64 (mapAnonymous image.Span ProtNone)
                image.Opens <- image.Opens + 1

                for segment in image.Segments do
                    segment.Address <- image.Base + segment.Start
                    segment.State <- Reserved

                loading <- Some image
                Marshal.WriteInt64(sizeOut, image.Bytes.LongLength)
                Marshal.WriteInt64(handleOut, int64 image.Handle)))

let readLib =
    Transfer(fun _ handle offset destination length ->
        guard "read_lib" (fun () ->
            let image = loadingImage ()
            let length, size = uint64 length, uint64 image.Bytes.LongLength
            need (image.Handle = handle) "stale file handle"
            need (length <= size && offset <= size - length) $"{image.Name}: read past end of file"
            Marshal.Copy(image.Bytes, int offset, destination, int length)))

let closeLib =
    HandleOp(fun _ handle ->
        guard "close_lib" (fun () ->
            let image = loadingImage ()
            need (image.Handle = handle) "stale file handle"
            loading <- None
            need (image.Segments |> Array.forall (fun s -> s.State <> Reserved)) $"{image.Name}: segments left unallocated"))

let allocCode =
    AllocCode(fun _ pages regionOut addressOut ->
        guard "alloc_dual_code" (fun () ->
            // The region id is simply the region's address.
            let address = int64 (activate true pages)
            Marshal.WriteInt64(regionOut, address)
            Marshal.WriteInt64(addressOut, address)))

let writeCode =
    Transfer(fun _ region offset source length ->
        guard "write_dual_code" (fun () ->
            let segment, length = unsealedCode region, uint64 length
            need (length <= segment.Size && offset <= segment.Size - length) "code write out of range"
            memcpy (nativeint (segment.Address + offset), source, unativeint length) |> ignore))

let sealCode =
    HandleOp(fun _ region -> guard "seal_code_rx" (fun () -> protect (unsealedCode region) ProtRX Sealed))

let freeCode =
    HandleOp(fun _ region -> guard "free_dual_code" (fun () -> release (unsealedCode region)))

let allocData =
    AllocData(fun _ pages addressOut ->
        guard "alloc_data" (fun () -> Marshal.WriteInt64(addressOut, int64 (activate false pages))))

let freeData =
    DataOp(fun _ address pages -> guard "free_data" (fun () -> release (liveData address pages)))

let protectReadOnly =
    DataOp(fun _ address pages ->
        guard "protect_ro" (fun () ->
            let segment = liveData address pages
            need (not segment.Write) "protect_ro on a writable segment"
            protect segment ProtR ReadOnly))

let invokeFunction name =
    InvokeOp(fun _ address ->
        guard name (fun () ->
            findSegment $"function 0x{address:x}" (fun s -> s.State = Sealed && s.Contains(address, 1UL))
            |> ignore

            Marshal.GetDelegateForFunctionPointer<VoidFunction>(nativeint address).Invoke())
        |> ignore)

let invokeInit = invokeFunction "invoke_init"
let invokeFini = invokeFunction "invoke_fini"

// rbt_dl_ops_t: 17 pointer-sized fields, in declaration order.
let callbacks: Delegate[] =
    [| null // ctx
       openLib
       readLib
       closeLib
       allocCode
       writeCode
       null // read_code: direct
       sealCode
       freeCode
       allocData
       freeData
       protectReadOnly
       null // write_data: direct
       null // read_data: direct
       invokeInit
       invokeFini
       null |] // is_builtin_soname: none

// ---- Loader API ----

let loaderLibrary = NativeLibrary.Load loaderPath
let export name = NativeLibrary.GetExport(loaderLibrary, name)
let dlInit = Marshal.GetDelegateForFunctionPointer<DlInit>(export "rbt_dl_init")
let dlError = Marshal.GetDelegateForFunctionPointer<DlError>(export "rbt_dl_error")
let dlOpen = Marshal.GetDelegateForFunctionPointer<DlOpen>(export "rbt_dl_open")
let dlSym = Marshal.GetDelegateForFunctionPointer<DlSym>(export "rbt_dl_sym")
let dlClose = Marshal.GetDelegateForFunctionPointer<DlClose>(export "rbt_dl_close")
let dlIterate = Marshal.GetDelegateForFunctionPointer<DlIterate>(export "rbt_dl_iterate_phdr")

// Opaque rbt_dl_ctx_t: under 32 KiB on current x64, so 64 zeroed KiB is ample.
let context = mapAnonymous 65536UL ProtRW
let ops = mapAnonymous PageSize ProtRW

let withUtf8 (text: string) action =
    let pointer = Marshal.StringToCoTaskMemUTF8 text

    try
        action pointer
    finally
        Marshal.FreeCoTaskMem pointer

let check what ok =
    if not ok || failures.Count > 0 then
        let error = Marshal.PtrToStringUTF8(dlError.Invoke context)
        let host = String.Join("; ", failures)
        failwith $"{what}: loader error [{error}], host errors [{host}]"

let openModule stem =
    let handle = withUtf8 (soname stem) (fun name -> dlOpen.Invoke(context, name))
    check $"open {stem}" (handle <> 0n)
    handle

let closeModule stem handle =
    let result = dlClose.Invoke(context, handle)
    check $"close {stem}" (result = 0)

let trySymbol handle symbol =
    withUtf8 symbol (fun name -> dlSym.Invoke(context, handle, name))

let symbol handle name =
    let address = trySymbol handle name
    check $"symbol {name}" (address <> 0n)
    address

let rejectSymbol handle scope name =
    need (trySymbol handle name = 0n) $"{name} must not be visible through {scope}"
    dlError.Invoke context |> ignore // consume the expected error

let inventory () =
    let names = List<string>()

    let callback =
        PhdrCallback(fun info _ _ ->
            guard "iterate_phdr" (fun () -> names.Add(Marshal.PtrToStringUTF8(Marshal.ReadIntPtr(info, 8)))))

    let pointer = Marshal.GetFunctionPointerForDelegate(callback: PhdrCallback)
    let result = dlIterate.Invoke(context, pointer, 0n)
    GC.KeepAlive callback
    check "iterate modules" (result = 0)
    List.sort (List.ofSeq names)

/// Requires all of [first, first + size) to be mapped with exactly this mode.
/// The maps are sorted; the kernel may have split or merged them.
let expectMode (maps: (uint64 * uint64 * string)[]) what (first: uint64) (size: uint64) mode =
    let last = first + size
    let mutable at = first

    for low, high, found in maps do
        if at < last && low <= at && at < high then
            need (found = mode) $"{what}: 0x{at:x} is {found}, expected {mode}"
            at <- high

    need (at >= last) $"{what}: 0x{at:x} is unmapped"

/// Checks the exact module inventory, then every segment's state and real permissions.
let expectLoaded stage stems =
    let expected = stems |> List.map soname |> List.sort
    let actual = inventory ()
    need (actual = expected) $"{stage}: expected modules %A{expected}, found %A{actual}"
    need loading.IsNone $"{stage}: an image file is still open"

    let maps =
        File.ReadAllLines "/proc/self/maps"
        |> Array.map (fun line ->
            let fields = line.Split ' '
            let range = fields[0].Split '-'
            Convert.ToUInt64(range[0], 16), Convert.ToUInt64(range[1], 16), fields[1])

    for address, size in retiredCode do
        expectMode maps $"{stage}: retired code" address size "r-xp"

    for image in images do
        let live = List.contains image.Name expected
        need (not live || image.Opens > 0) $"{stage}: {image.Name} was never opened"

        if image.Opens > 0 then
            let mutable gap = image.Base

            for segment in image.Segments do
                expectMode maps $"{stage}: {image.Name} gap" gap (segment.Address - gap) "---p"
                gap <- segment.Address + segment.Size

                let wanted =
                    if segment.Code then Sealed
                    elif not live then Released
                    elif segment.Write then Writable
                    else ReadOnly

                need
                    (segment.State = wanted)
                    $"{stage}: {image.Name}+0x{segment.Start:x} is {segment.State}, expected {wanted}"

                if wanted <> Released then // a released address may since have been reused
                    let mode =
                        if segment.Code then "r-xp"
                        elif segment.Write then "rw-p"
                        else "r--p"

                    expectMode maps $"{stage}: {image.Name}+0x{segment.Start:x}" segment.Address segment.Size mode

// ---- Experiment ----

type Export =
    { Stem: string
      Public: string
      Implementation: string
      Arity: int }

let exports =
    File.ReadAllLines(Path.Combine(__SOURCE_DIRECTORY__, "..", "exports.tsv"))
    |> Array.filter (fun line -> line <> "")
    |> Array.map (fun line ->
        match line.Split '\t' with
        | [| stem; _; name; implementation; arity |] ->
            { Stem = stem
              Public = name
              Implementation = implementation
              Arity = int arity }
        | _ -> failwith $"exports.tsv: malformed line: {line}")

let findExport stem name arity =
    match exports |> Array.filter (fun e -> e.Stem = stem && e.Public = name) with
    | [| found |] when found.Arity = arity -> found
    | _ -> failwith $"exports.tsv: expected exactly one {stem} {name} with arity {arity}"

let requireCodeIn stem name (address: nativeint) =
    let image = images |> Array.find (fun i -> i.Name = soname stem)

    need
        (image.Segments |> Array.exists (fun s -> s.Code && s.Contains(uint64 address, 1UL)))
        $"{name} does not resolve into {stem} code"

let equal what expected actual =
    need (actual = expected) $"{what}: expected %A{expected}, got %A{actual}"

let run () =
    callbacks
    |> Array.iteri (fun i callback ->
        let pointer =
            if isNull callback then 0n else Marshal.GetFunctionPointerForDelegate callback

        Marshal.WriteIntPtr(ops, i * 8, pointer))

    let initialized = dlInit.Invoke(context, ops, 0n, 0un)
    check "initialize loader" (initialized = 0)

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
    for stem, handle in modules do
        equal $"reopened {stem} handle" handle (openModule stem)
        closeModule stem handle

    expectLoaded "all open" [ Posix; Mem; Surface; Graphics ]

    // Public names stay in their own library; implementations are one shared copy.
    let facades = [ Mem, mem; Surface, surface; Graphics, graphics ]
    let roots = exports |> Array.map (fun e -> e.Implementation, symbol canonical e.Implementation)

    let expectSharedRoot facades =
        for name, root in roots do
            requireCodeIn Posix name root

            for stem, handle in (Posix, canonical) :: facades do
                equal $"{name} through {stem}" root (symbol handle name)

    expectSharedRoot facades

    for export in exports do
        need (facades |> List.exists (fun (stem, _) -> stem = export.Stem)) $"exports.tsv: unknown library {export.Stem}"
        rejectSymbol canonical Posix export.Public

        for stem, handle in facades do
            if exports |> Array.exists (fun e -> e.Stem = stem && e.Public = export.Public) then
                requireCodeIn stem export.Public (symbol handle export.Public)
            else
                rejectSymbol handle stem export.Public

    let publicSymbol stem handle name arity =
        findExport stem name arity |> ignore
        let address = symbol handle name
        requireCodeIn stem name address // in the current mapping, never a retired one
        address

    let expectKinds facades =
        for (stem, handle), expected in List.zip facades [ 1L; 2L; 3L ] do
            equal $"{stem} rbtx_kind" expected (native1 (publicSymbol stem handle "rbtx_kind" 1) 0L)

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
    let implementation stem name arity =
        native1 (symbol canonical (findExport stem name arity).Implementation)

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

    for stem, handle in facades do
        closeModule stem handle

    expectLoaded "root only again" [ Posix ]

    // Simulated process teardown: data is released, all sealed code stays RX.
    closeModule Posix canonical
    expectLoaded "teardown" []
    equal "physical opens" [| 1; 2; 2; 2 |] (images |> Array.map (fun image -> image.Opens))

let exitCode =
    try
        run ()

        printfn
            "PASS: RBT loader ran 4 ELF images: one canonical implementation, W^X pages, scoped kinds 1/2/3, state kept across root-only -> reopened facades; teardown released data and leaves sealed code RX until process exit"

        0
    with e ->
        eprintfn "FAIL: %s" e.Message
        1

GC.KeepAlive callbacks
exit exitCode
