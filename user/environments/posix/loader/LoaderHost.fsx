// HOST TEST ONLY: hosts the real RBT loader (rbt_dl.c) in-process. This host
// supplies memory and file callbacks only; ELF loading, relocation, symbol scope
// and lifetime all belong to the loader. Production selection lives elsewhere.
//
// #load this file, `open LoaderHost`, then call `configure` and `initialize`.
// Script arguments: /absolute/loader.so ELF_DIR [arguments of the client script]

module LoaderHost

open System
open System.Collections.Generic
open System.IO
open System.Runtime.InteropServices

let need ok message = if not ok then failwith message

let equal what expected actual =
    need (actual = expected) $"{what}: expected %A{expected}, got %A{actual}"

let usage () : 'a =
    eprintfn "usage: %s /absolute/loader.so ELF_DIR" (Path.GetFileName(fsi.CommandLineArgs[0]: string))
    exit 2

let loaderPath, elfDirectory =
    match fsi.CommandLineArgs with
    | args when args.Length >= 3 && Path.IsPathFullyQualified(args[1]) -> args[1], args[2]
    | _ -> usage ()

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

/// (image bytes, length, slot index, plan out). Interop pins both arrays for the call.
[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type SlotPlanner = delegate of byte[] * unativeint * uint32 * byte[] -> int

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

let loaderLibrary = NativeLibrary.Load loaderPath
let export name = NativeLibrary.GetExport(loaderLibrary, name)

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

// ---- Configuration ----

let mutable canonicalName = ""
let mutable images: Image[] = [||]
let mutable slotPlanner: SlotPlanner option = None

/// Fixes the catalog, once, before `initialize`. Names are exact bare SONAMEs, each
/// also a file in elfDirectory. The canonical image is mapped at most once. With
/// useSlotPlanner every physical open goes where the production musl planner says.
let configure (canonical: string) (sonames: string list) (useSlotPlanner: bool) =
    need (images.Length = 0) "loader host is already configured"

    for name in sonames do
        let bare = name <> "" && name <> "." && name <> ".." && name.IndexOfAny([| '/'; '\\'; '\000' |]) < 0
        need bare $"'{name}' is not a bare SONAME"

    need (List.distinct sonames = sonames) "duplicate SONAME in the catalog"
    need (List.contains canonical sonames) $"canonical image {canonical} is not in the catalog"

    if useSlotPlanner then
        slotPlanner <-
            Some(Marshal.GetDelegateForFunctionPointer<SlotPlanner>(export "rbt_musl_compute_so_slot_plan"))

    canonicalName <- canonical

    images <-
        sonames
        |> List.mapi (fun i name ->
            planImage name (uint64 i + 1UL) (File.ReadAllBytes(Path.Combine(elfDirectory, name))))
        |> Array.ofList

/// Consumed slots in order: (slot index, image name, load bias, RW span in bytes).
let slotPlans = List<int * string * uint64 * uint64>()

/// Reserves an image's span at exactly the planner's load bias. Slots are never recycled.
let mapPlanned (planner: SlotPlanner) (image: Image) =
    let slot = slotPlans.Count
    let plan = Array.zeroCreate<byte> 256
    let code = planner.Invoke(image.Bytes, unativeint image.Bytes.Length, uint32 slot, plan)
    need (code = 0) $"{image.Name}: slot {slot}: planner returned {code}"

    let field (at: int) = BitConverter.ToUInt64(plan, at)
    let bias, rwMin, rwMax = field 8, field 32, field 40

    need
        (bias <> 0UL
         && bias % PageSize = 0UL
         && bias <= UInt64.MaxValue - image.Span
         && image.Segments[0].Start = 0UL
         && image.Span <= 0x1000000UL) // 15 MiB RX/RO + 1 MiB RW
        $"{image.Name}: slot {slot}: invalid placement 0x{bias:x}+0x{image.Span:x}"

    // The RW bounds mean nothing for an image without writable segments.
    let rwBytes =
        if image.Segments |> Array.exists (fun s -> s.Write) then
            need
                (rwMax > rwMin && rwMax - rwMin <= 0x100000UL)
                $"{image.Name}: slot {slot}: invalid RW range 0x{rwMin:x}..0x{rwMax:x}"

            rwMax - rwMin
        else
            0UL

    slotPlans.Add((slot, image.Name, bias, rwBytes))
    printfn "slot %d: %s bias=0x%x rw=%d bytes" slot image.Name bias rwBytes

    // MAP_PRIVATE | MAP_ANONYMOUS | MAP_FIXED_NOREPLACE: never clobbers a mapping.
    let address = mmap (nativeint bias, unativeint image.Span, ProtNone, 0x100022, -1, 0L)
    let errno = Marshal.GetLastPInvokeError()
    need (address <> -1n) $"{image.Name}: slot {slot}: mmap at 0x{bias:x} failed: errno {errno}"

    if uint64 address <> bias then // a kernel that treats the address as a hint
        munmap (address, unativeint image.Span) |> ignore
        failwith $"{image.Name}: slot {slot}: 0x{bias:x} was not honoured by mmap"

    bias

// ---- Loader callbacks ----

/// Unexpected host errors. Any entry fails every later `check`.
let failures = List<string>()

/// Returns and clears the host errors, for tests that provoke one (e.g. slot exhaustion).
let takeFailures () =
    let taken = List.ofSeq failures
    failures.Clear()
    taken

// No managed exception may cross the native loader's frames.
let guardStatus name (action: unit -> int) =
    try
        action ()
    with e ->
        failures.Add($"{name}: {e.Message}")
        (-1)

let guard name (action: unit -> unit) =
    guardStatus name (fun () ->
        action ()
        0)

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
        guardStatus "open_lib" (fun () ->
            let name = Marshal.PtrToStringUTF8 name
            need loading.IsNone $"{name}: another image is still open"

            match images |> Array.tryFind (fun i -> i.Name = name) with
            | None -> -2 // outside the catalog: an ordinary denial, not a host failure
            | Some image ->
                // A fully closed facade may be mapped afresh; the canonical image never.
                // Without the planner's slot limit, one reopen is all that is allowed.
                if image.Opens > 0 then
                    let closed =
                        image.Segments
                        |> Array.forall (fun s -> s.State = (if s.Code then Sealed else Released))

                    need
                        (name <> canonicalName && closed && (slotPlanner.IsSome || image.Opens = 1))
                        $"{name}: physical reopen refused"

                // May fail, so the previous mapping's record stays intact until it succeeds.
                let mapped =
                    match slotPlanner with
                    | Some planner -> mapPlanned planner image
                    | None -> uint64 (mapAnonymous image.Span ProtNone)

                if image.Opens > 0 then
                    for segment in image.Segments do
                        if segment.Code then
                            retiredCode.Add((segment.Address, segment.Size))

                image.Base <- mapped
                image.Opens <- image.Opens + 1

                for segment in image.Segments do
                    segment.Address <- image.Base + segment.Start
                    segment.State <- Reserved

                loading <- Some image
                Marshal.WriteInt64(sizeOut, image.Bytes.LongLength)
                Marshal.WriteInt64(handleOut, int64 image.Handle)
                0))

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

let mutable initialized = false

/// Initializes the one loader context. Call once, after `configure`.
let initialize () =
    need (images.Length > 0) "configure the loader host first"
    need (not initialized) "loader is already initialized"
    initialized <- true

    callbacks
    |> Array.iteri (fun i callback ->
        let pointer =
            if isNull callback then 0n else Marshal.GetFunctionPointerForDelegate callback

        Marshal.WriteIntPtr(ops, i * 8, pointer))

    check "initialize loader" (dlInit.Invoke(context, ops, 0n, 0un) = 0)

/// Raw rbt_dl_open: 0n on failure, with nothing checked or consumed.
let tryOpen soname =
    withUtf8 soname (fun name -> dlOpen.Invoke(context, name))

let openModule soname =
    let handle = tryOpen soname
    check $"open {soname}" (handle <> 0n)
    handle

/// Requires a name outside the catalog to be denied without any host failure.
let rejectModule soname =
    need (tryOpen soname = 0n) $"{soname} must not be loadable"
    need (failures.Count = 0) $"""{soname}: denied with host errors [{String.Join("; ", failures)}]"""
    dlError.Invoke context |> ignore // consume the expected error

let closeModule soname handle =
    let result = dlClose.Invoke(context, handle)
    check $"close {soname}" (result = 0)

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
let expectLoaded stage sonames =
    let expected = List.sort sonames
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

/// Requires an address to lie in the code of the image's current mapping.
let requireCodeIn soname name (address: nativeint) =
    let image = images |> Array.find (fun i -> i.Name = soname)

    need
        (image.Segments |> Array.exists (fun s -> s.Code && s.Contains(uint64 address, 1UL)))
        $"{name} does not resolve into {soname} code"

/// Runs the client's test, reports PASS or FAIL, and exits the process with 0 or 1.
let finish (passed: string) (run: unit -> unit) : unit =
    let exitCode =
        try
            run ()
            printfn "PASS: %s" passed
            0
        with e ->
            eprintfn "FAIL: %s" e.Message
            1

    GC.KeepAlive callbacks
    exit exitCode
