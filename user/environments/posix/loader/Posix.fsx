// Gate the opt-in POSIX runtime images through the production RBT loader.
// dotnet fsi --exec Posix.fsx /absolute/loader.so /absolute/OUT MEMCPY_SLOT_HEX normal|unbound|native|denied full|libc
// dotnet fsi --exec Posix.fsx /absolute/loader.so /absolute/OUT PREFLIGHT_PLAN APP.so apps
// run.sh validates APP.so and writes its plan, which carries the selected ENTRY.
#load "LoaderHost.fsx"

open System
open System.IO
open System.Runtime.InteropServices
open System.Threading
open LoaderHost

[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type BackendCallback = delegate of nativeint -> nativeint
[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type Setup = delegate of int64 * int64 -> int64
[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type Preopen = delegate of int64 * nativeint * int64 * int64 -> int64
[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type Seal = delegate of unit -> int64
[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type ErrnoLocation = delegate of unit -> nativeint
[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type Compare = delegate of nativeint * nativeint * int64 -> int
[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type Transfer = delegate of int * nativeint * int64 -> int64
[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type IntToInt = delegate of int -> int
[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type GetError = delegate of unit -> int
[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type MatrixOperation = delegate of nativeint -> unit
[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type AllocatePages = delegate of int64 * int64 * int64 -> int64
[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type FreePages = delegate of int64 * int64 -> int64
[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type BindRoot = delegate of nativeint * nativeint * nativeint * nativeint * nativeint * nativeint -> int64

[<DllImport("libc")>]
extern int mincore(nativeint address, unativeint length, byte[] residency)

let args = fsi.CommandLineArgs
need (args.Length = 6)
    "usage: Posix.fsx LOADER OUT (MEMCPY_SLOT_HEX normal|unbound|native|denied full|libc) | (PREFLIGHT_PLAN APP.so apps)"
let profile = args[5]
need (List.contains profile [ "full"; "libc"; "apps" ]) $"unknown profile: {profile}"
let full = (profile = "full")
let apps = (profile = "apps")
let memcpySlot = if apps then 0UL else Convert.ToUInt64(args[3], 16)

/// The apps profile runs one application per process; its mode is that file name.
let mode = args[4]
need (apps || List.contains mode [ "normal"; "unbound"; "native"; "denied" ]) $"unknown mode: {mode}"

let page = 4096L
let EPERM = 1
let EBADF = 9
let EACCES = 13
let SlotLimit = 8
let PlannerInvalidSlot = -22
let EglSuccess = 0x3000
let EglBadParameter = 0x300c
let EglOpenGlEsApi = 0x30a0

// Catalog and export contract. The loader performs unversioned lookup, so the
// version and ordinal columns are not something this driver can claim to enforce;
// run.sh matches application import versions statically.
let rootSoname = "librbt_posix.so.1"
let libcSoname = "libc.musl-x86_64.so.1"
let eglSoname = "libEGL.so.1"
let glesSoname = "libGLESv2.so.2"
let vulkanSoname = "libvulkan.so.1"
let matrixSoname = "matrix.so"

type Export = { Soname: string; Public: string; Implementation: string }

let permittedSonames =
    if profile = "libc" then [ libcSoname ] else [ libcSoname; eglSoname; glesSoname; vulkanSoname ]

let exports =
    File.ReadAllLines(Path.Combine(elfDirectory, "exports.tsv"))
    |> Array.map (fun line ->
        match line.Split '\t' with
        | [| soname; name; implementation; _version; _ordinal |]
            when List.contains soname permittedSonames
                 && name <> "" && implementation <> "" ->
            { Soname = soname; Public = name; Implementation = implementation }
        | _ -> failwith $"invalid exports.tsv row: {line}")

let facadeSonames =
    permittedSonames
    |> List.filter (fun soname ->
        apps || soname <> vulkanSoname || exports |> Array.exists (fun export -> export.Soname = soname))

let publicNames soname =
    exports |> Seq.filter (fun export -> export.Soname = soname) |> Seq.map _.Public |> Set.ofSeq

for soname in facadeSonames do
    need (not (Set.isEmpty (publicNames soname))) $"exports.tsv declares nothing for {soname}"

let native<'T when 'T :> Delegate> address = Marshal.GetDelegateForFunctionPointer<'T> address

/// Raw lookup also reaches root's private entries, so public calls must be declared.
let publicSymbol soname handle name =
    need (Set.contains name (publicNames soname)) $"{soname} does not declare {name}"
    symbol handle name

let publicCall<'T when 'T :> Delegate> soname handle name =
    native<'T> (publicSymbol soname handle name)

let imageBase soname = (images |> Array.find (fun image -> image.Name = soname)).Base

// Load root first; it stays held until every client has stopped.
configure rootSoname (rootSoname :: facadeSonames @ [ (if apps then mode else matrixSoname) ]) true
initialize ()
let root = openModule rootSoname
let rootBase = imageBase rootSoname

for name in [ Path.Combine(elfDirectory, libcSoname); "./" + eglSoname; "libc.so.6" ] do
    rejectModule name
rejectSymbol root rootSoname "rbt_posix_missing_symbol"
expectLoaded "root only" [ rootSoname ]

let rootCall<'T when 'T :> Delegate> name =
    let address = symbol root name
    requireCodeIn rootSoname name address
    native<'T> address

let bindHeap = rootCall<Setup> "rbt_bind_heap"
let envStart = rootCall<Setup> "rbt_env_start"
let envPreopen = rootCall<Preopen> "rbt_env_preopen"
let envSeal = rootCall<Seal> "rbt_env_seal"
let errnoLocation = rootCall<ErrnoLocation> "rbt_posix_errno_location"
let compareBytes = rootCall<Compare> "rbt_posix_memcmp"

let scratch = mapAnonymous (uint64 page) ProtRW

// Heap binding and residency.
let heapBytes = bindHeap.Invoke(0L, 0L)
need (heapBytes > page && heapBytes <= (1L <<< 40) && heapBytes % page = 0L)
    $"unsafe heap requirement: {heapBytes}"

let residentPages (heap: nativeint) =
    let span = 1L <<< 32
    let flags = Array.zeroCreate<byte> (int (min span heapBytes / page))
    let mutable resident = 0L
    for offset in 0L .. span .. heapBytes - 1L do
        let length = min span (heapBytes - offset)
        equal "mincore" 0 (mincore(heap + nativeint offset, unativeint length, flags))
        for index in 0 .. int (length / page) - 1 do
            resident <- resident + int64 (flags[index] &&& 1uy)
    resident

let measureHeap stage heap =
    let resident = residentPages heap
    let rss = File.ReadLines "/proc/self/status" |> Seq.find (fun line -> line.StartsWith "VmRSS:")
    printfn "%s: process %s; heap resident %d/%d pages" stage (rss.Replace("\t", " ")) resident (heapBytes / page)
    resident

let checkActivated stage heap =
    let resident = measureHeap stage heap
    need (resident > 0L && resident < heapBytes / page) $"{stage}: unexpected resident heap pages: {resident}"

let bindFreshHeap () =
    let heap = mapAnonymous (uint64 heapBytes) ProtRW
    let address = int64 heap
    for label, start, bytes in
        [ "null", 0L, heapBytes
          "misaligned", address + 8L, heapBytes
          "short", address, heapBytes - page
          "past 2^47", (1L <<< 47) - page, heapBytes
          "signed wrap", Int64.MaxValue - page + 1L, heapBytes ] do
        equal $"bind heap: {label}" -1L (bindHeap.Invoke(start, bytes))
    equal "bind heap" 0L (bindHeap.Invoke(address, heapBytes))
    equal "rebind heap" -2L (bindHeap.Invoke(address, heapBytes))
    equal "heap requirement after binding" heapBytes (bindHeap.Invoke(0L, 0L))
    equal "resident pages after binding" 0L (measureHeap "bound" heap)
    heap

// Private per-thread PAL TLS: self pointer at 0, int32 errno at 8.
let tls =
    new ThreadLocal<nativeint>(
        (fun () ->
            let block = mapAnonymous (uint64 page) ProtRW
            Marshal.WriteIntPtr(block, block)
            block),
        true)

let getErrno () = Marshal.ReadInt32(tls.Value, 8)
let setErrno (value: int) = Marshal.WriteInt32(errnoLocation.Invoke(), value)
let errnoCallback = BackendCallback(fun _ -> tls.Value + 8n)
let tlsCallback = BackendCallback(fun _ -> tls.Value)
let backend = mapAnonymous (uint64 page) ProtRW

let setSlot (table: nativeint) index (callback: BackendCallback) =
    Marshal.WriteIntPtr(table, index * IntPtr.Size, Marshal.GetFunctionPointerForDelegate callback)

let setTlsSlots table =
    setSlot table 1 errnoCallback
    setSlot table 2 tlsCallback

let checkErrnoCell () =
    equal "errno location" (tls.Value + 8n) (errnoLocation.Invoke())
    setErrno 77
    equal "errno storage" 77 (getErrno ())

let startEnvironment () =
    let start (table: nativeint) vfsCap = envStart.Invoke(int64 table, vfsCap)
    equal "start: null backend" -1L (start 0n 0L)
    equal "start: empty backend" -1L (start backend 0L)
    setSlot backend 2 tlsCallback
    equal "start: missing errno callback" -1L (start backend 0L)
    setSlot backend 1 errnoCallback
    equal "start: VFS capability without callbacks" -1L (start backend 1L)
    equal "start: TLS only" 0L (start backend 0L)
    let replacement = backend + 2048n
    setTlsSlots replacement
    need (start replacement 0L < 0L) "backend replacement was accepted"
    checkErrnoCell ()

// Page callbacks for the native launcher: one exact heap allocation, owned here.
// Failures return -1; no exception may cross into native code.
let heapPages = heapBytes / page
let mutable ownedHeap = 0L
let mutable allocCalls = 0
let mutable freeCalls = 0

let allocatePages =
    AllocatePages(fun hint pages protection ->
        allocCalls <- allocCalls + 1
        if allocCalls <> 1 || hint <> 0L || pages <> heapPages || protection <> 2L then -1L
        else
            try
                ownedHeap <- int64 (mapAnonymous (uint64 heapBytes) ProtRW)
                ownedHeap
            with _ -> -1L)

let freePages =
    FreePages(fun address pages ->
        freeCalls <- freeCalls + 1
        if ownedHeap = 0L || address <> ownedHeap || pages <> heapPages then -1L
        else
            let result = munmap(nativeint address, unativeint heapBytes)
            if result = 0 then ownedHeap <- 0L
            int64 result)

/// The shared launcher binds, starts and seals; nothing here does so separately.
let launch table =
    let bindRoot = native<BindRoot> (export "rbt_posix_bind_root")
    bindRoot.Invoke(
        context, root, table,
        Marshal.GetFunctionPointerForDelegate allocatePages,
        Marshal.GetFunctionPointerForDelegate freePages,
        scratch)

let launchNative () =
    setTlsSlots backend
    equal "native launch" 0L (launch backend)
    equal "native launch: alloc/free calls" (1, 0) (allocCalls, freeCalls)
    need (ownedHeap <> 0L) "native launch succeeded without a heap"
    equal "repeat native launch" -1L (launch backend)
    equal "repeat native launch: alloc/free calls" (1, 0) (allocCalls, freeCalls)
    equal "rebind after native launch" -2L (bindHeap.Invoke(ownedHeap, heapBytes))
    checkErrnoCell ()
    let heap = nativeint ownedHeap
    checkActivated "after native launch" heap
    heap

let checkCompare () =
    let left, right = scratch, scratch + 16n
    Marshal.Copy([| 1uy; 0x80uy |], 0, left, 2)
    Marshal.Copy([| 1uy; 0x01uy |], 0, right, 2)
    equal "memcmp: equal prefix" 0 (compareBytes.Invoke(left, right, 1L))
    need (compareBytes.Invoke(left, right, 2L) > 0) "memcmp is not unsigned"
    need (compareBytes.Invoke(right, left, 2L) < 0) "memcmp is not antisymmetric"

/// The public name is facade code; its implementation is canonical root code.
let checkExport handle (export: Export) =
    requireCodeIn export.Soname export.Public (symbol handle export.Public)
    let implementation = symbol root export.Implementation
    requireCodeIn rootSoname export.Implementation implementation
    equal $"{export.Soname}: {export.Implementation}" implementation (symbol handle export.Implementation)

let checkExports facades =
    let everyPublicName = exports |> Seq.map _.Public |> Set.ofSeq
    for soname, handle in facades do
        equal $"{soname}: canonical rbt_bind_heap" (symbol root "rbt_bind_heap") (symbol handle "rbt_bind_heap")
        let foreign = Set.difference everyPublicName (publicNames soname)
        foreign |> Set.iter (rejectSymbol handle soname)
        let declared = exports |> Array.filter (fun export -> export.Soname = soname)
        declared |> Array.iter (checkExport handle)
        printfn "%s: checked %d exports, rejected %d foreign names" soname declared.Length foreign.Count

let checkRepeatOpens modules =
    let loaded = List.map fst modules
    equal "distinct module handles" modules.Length (modules |> List.distinctBy snd |> List.length)
    for soname, handle in modules do
        let mapped = imageBase soname
        let again = openModule soname
        equal $"{soname}: handle after repeat open" handle again
        equal $"{soname}: base after repeat open" mapped (imageBase soname)
        expectLoaded $"{soname} reopened" loaded
        closeModule soname again
    expectLoaded "repeat opens closed" loaded

let checkTransforms soname handle =
    let run name (input: float32[]) =
        let address = symbol handle name
        requireCodeIn soname name address
        Marshal.Copy(input, 0, scratch, 16)
        (native<MatrixOperation> address).Invoke scratch
        let output = Array.zeroCreate<float32> 16
        Marshal.Copy(scratch, output, 0, 16)
        output
    equal "mat4_identity" (Array.init 16 (fun i -> if i % 5 = 0 then 1f else 0f))
        (run "mat4_identity" (Array.create 16 7f))
    equal "mat4_transpose" (Array.init 16 (fun i -> float32 (i % 4 * 4 + i / 4)))
        (run "mat4_transpose" (Array.init 16 float32))

let checkMatrix libc matrix =
    let slot = nativeint (imageBase matrixSoname + memcpySlot)
    let target = Marshal.ReadIntPtr slot
    printfn "slot %s memcpy: 0x%x -> 0x%x" matrixSoname slot target
    equal "matrix memcpy relocation" (publicSymbol libcSoname libc "memcpy") target
    checkTransforms matrixSoname matrix

/// A dedicated, joined thread: a waited pool task could run inline on this one.
let onWorker action =
    let failure = ref None
    let thread = Thread(ThreadStart(fun () -> try action () with error -> failure.Value <- Some error))
    thread.Start()
    thread.Join()
    failure.Value |> Option.iter (fun error -> raise (Exception("worker failed", error)))

/// Root and libc facade must both name this thread's own errno cell.
let checkErrnoLocation label libc =
    let facadeErrno = publicCall<ErrnoLocation> libcSoname libc "__errno_location"
    equal $"{label}: root errno location" (tls.Value + 8n) (errnoLocation.Invoke())
    equal $"{label}: libc __errno_location" (tls.Value + 8n) (facadeErrno.Invoke())

/// `checkWorker` adds profile-specific checks on the worker thread.
let checkThreads libc checkWorker =
    checkErrnoLocation "main" libc
    setErrno 77
    let mainErrno = errnoLocation.Invoke()
    onWorker (fun () ->
        checkErrnoLocation "worker" libc
        need (errnoLocation.Invoke() <> mainErrno) "threads share errno storage"
        equal "worker initial errno" 0 (getErrno ())
        setErrno 88
        equal "worker errno" 88 (getErrno ())
        checkWorker ())
    checkErrnoLocation "main after worker" libc
    equal "main errno location after worker" mainErrno (errnoLocation.Invoke())
    equal "main errno after worker" 77 (getErrno ())

let denied label errno (call: unit -> int64) =
    setErrno 0
    equal label -1L (call ())
    equal $"{label} errno" errno (getErrno ())

let checkFileGate libc alreadySealed =
    let read = publicCall<Transfer> libcSoname libc "read"
    let write = publicCall<Transfer> libcSoname libc "write"
    let close = publicCall<IntToInt> libcSoname libc "close"
    let filesDenied stage errno =
        denied $"read {stage}" errno (fun () -> read.Invoke(3, scratch, 1L))
        denied $"write {stage}" errno (fun () -> write.Invoke(3, scratch, 1L))
        denied $"close {stage}" errno (fun () -> int64 (close.Invoke 3))
    let preopen () = envPreopen.Invoke(3L, scratch, 1L, 1L)

    Marshal.WriteByte(scratch, byte '/')
    if not alreadySealed then
        filesDenied "before seal" EPERM
        denied "preopen without VFS" EACCES preopen
        equal "seal" 0L (envSeal.Invoke())
    denied "repeat seal" EPERM envSeal.Invoke
    denied "preopen after seal" EPERM preopen
    filesDenied "after seal" EBADF

let checkEglReopen () =
    let egl = openModule eglSoname
    expectLoaded "EGL reopened" [ rootSoname; eglSoname ]
    equal "root base after EGL reopen" rootBase (imageBase rootSoname)
    let eglGetError = publicCall<GetError> eglSoname egl "eglGetError"
    equal "pending EGL error" EglBadParameter (eglGetError.Invoke())
    equal "cleared EGL error" EglSuccess (eglGetError.Invoke())
    closeModule eglSoname egl
    expectLoaded "EGL closed" [ rootSoname ]

/// The seal and this thread's errno cell live in root, so they outlast the facade.
let checkLibcReopen () =
    let libc = openModule libcSoname
    expectLoaded "libc reopened" [ rootSoname; libcSoname ]
    equal "root base after libc reopen" rootBase (imageBase rootSoname)
    let read = publicCall<Transfer> libcSoname libc "read"
    denied "read after libc reopen" EBADF (fun () -> read.Invoke(3, scratch, 1L))
    checkErrnoLocation "libc reopened" libc
    closeModule libcSoname libc
    expectLoaded "libc closed" [ rootSoname ]

/// HOST GATE POLICY: LoaderHost never recycles slots and fails the open once the
/// planner refuses one. This says nothing about the production musl wrapper's fallback.
let checkSlotExhaustion () =
    for slot in slotPlans.Count .. SlotLimit - 1 do
        checkLibcReopen ()
        equal "slots used after libc reopen" (slot + 1) slotPlans.Count
        let index, name, bias, _ = slotPlans[slot]
        equal $"slot {slot} plan" (slot, libcSoname, imageBase libcSoname) (index, name, bias)
    equal "slots used before exhaustion" SlotLimit slotPlans.Count

    let libcImage = images |> Array.find (fun image -> image.Name = libcSoname)
    let mapping = libcImage.Base, libcImage.Opens
    let handle = tryOpen libcSoname
    let hostErrors = takeFailures ()
    let loaderError = Marshal.PtrToStringUTF8(dlError.Invoke context)
    equal $"exhausted open: host errors (loader error [{loaderError}])"
        [ $"open_lib: {libcSoname}: slot {SlotLimit}: planner returned {PlannerInvalidSlot}" ] hostErrors
    equal "exhausted open: handle" 0n handle
    need (not (String.IsNullOrEmpty loaderError)) "exhausted open: no loader error"
    equal "exhausted open: slots used" SlotLimit slotPlans.Count
    equal "exhausted open: libc mapping" mapping (libcImage.Base, libcImage.Opens)
    equal "exhausted open: root base" rootBase (imageBase rootSoname)
    // Also requires every earlier mapping's code to be intact and still RX.
    expectLoaded "slots exhausted" [ rootSoname ]
    printfn "host gate policy: slot %d denied (planner %d); loader error [%s]" SlotLimit PlannerInvalidSlot loaderError

/// Requires every client closed and every caller joined, so the backing can go.
let teardown (releaseHeap: unit -> unit) =
    closeModule rootSoname root
    expectLoaded "root closed" []
    releaseHeap ()
    for block in Seq.append [ backend; scratch ] tls.Values do
        equal "unmap page" 0 (munmap(block, unativeint page))
    GC.KeepAlive errnoCallback
    GC.KeepAlive tlsCallback
    GC.KeepAlive allocatePages
    GC.KeepAlive freePages

let runUnbound () =
    checkCompare ()
    startEnvironment ()
    let activate =
        if full then
            let egl = openModule eglSoname
            let bindApi = publicCall<IntToInt> eglSoname egl "eglBindAPI"
            fun () -> int64 (bindApi.Invoke 0)
        else
            fun () -> envSeal.Invoke()
    Console.Out.WriteLine "ACTIVATING-UNBOUND"
    Console.Out.Flush()
    let result = activate ()
    failwith $"managed activation returned {result} without a bound heap"

/// Exercise every client image, then tear everything down.
let runClients heap alreadySealed (releaseHeap: unit -> unit) =
    let facades = facadeSonames |> List.map (fun soname -> soname, openModule soname)
    let handleOf soname = facades |> List.find (fun (name, _) -> name = soname) |> snd
    checkExports facades
    let matrix = openModule matrixSoname
    checkRepeatOpens ((rootSoname, root) :: facades @ [ matrixSoname, matrix ])
    let libc = handleOf libcSoname
    checkMatrix libc matrix

    // The native launcher's seal has already run managed code; otherwise still cold.
    let activate action =
        let resident = measureHeap "before activation" heap
        if not alreadySealed then equal "resident pages before managed activation" 0L resident
        action ()
        checkActivated "after activation" heap

    if full then
        let egl = handleOf eglSoname
        let bindApi = publicCall<IntToInt> eglSoname egl "eglBindAPI"
        let eglGetError = publicCall<GetError> eglSoname egl "eglGetError"
        // Leaves EGL_BAD_PARAMETER pending on this thread for the later EGL reopen.
        activate (fun () -> equal "eglBindAPI(0)" 0 (bindApi.Invoke 0))
        checkThreads libc (fun () ->
            equal "worker eglGetError" EglSuccess (eglGetError.Invoke())
            equal "worker eglBindAPI" 1 (bindApi.Invoke EglOpenGlEsApi))
        checkFileGate libc alreadySealed
        let glGetError = publicCall<GetError> glesSoname (handleOf glesSoname) "glGetError"
        equal "glGetError without a context" 0 (glGetError.Invoke())
    else
        activate (fun () -> checkFileGate libc alreadySealed)
        checkThreads libc ignore

    closeModule matrixSoname matrix
    for soname, handle in List.rev facades do
        closeModule soname handle
    expectLoaded "clients closed" [ rootSoname ]
    if full then checkEglReopen () else checkLibcReopen ()
    if mode = "normal" then checkSlotExhaustion ()
    measureHeap "before teardown" heap |> ignore
    teardown releaseHeap

let runNormal () =
    let heap = bindFreshHeap ()
    checkCompare ()
    startEnvironment ()
    equal "resident pages after setup" 0L (measureHeap "setup" heap)
    runClients heap false (fun () -> equal "unmap heap" 0 (munmap(heap, unativeint heapBytes)))

let freeNativeHeap (heap: nativeint) () =
    equal "alloc/free calls before teardown" (1, 0) (allocCalls, freeCalls)
    equal "free native heap" 0L (freePages.Invoke(int64 heap, heapPages))

let runNative () =
    checkCompare ()
    let heap = launchNative ()
    runClients heap true (freeNativeHeap heap)

/// Plan rows from run.sh: `function NAME` for functions the application defines, the
/// selected entry first; then slot offset, relocation kind, public name per import.
let readPlan () =
    let functions, imports =
        File.ReadAllLines(args[3])
        |> Array.map (fun line -> line.Split '\t')
        |> Array.partition (fun row -> row[0] = "function")
    let readFunction (row: string[]) =
        match row with
        | [| _; name |] -> name
        | _ -> failwith $"{mode}: invalid function row"
    let readImport (row: string[]) =
        match row with
        | [| offset; kind; name |] ->
            match exports |> Array.filter (fun export -> export.Public = name) with
            | [| owner |] -> Convert.ToUInt64(offset, 16), kind, owner
            | owners -> failwith $"{mode}: import {name} has {owners.Length} public owners, expected 1"
        | _ -> failwith $"{mode}: invalid import row"
    Array.map readFunction functions, Array.map readImport imports

let checkImport app facade offset (export: Export) =
    let image = images |> Array.find (fun image -> image.Name = mode)
    let slot = image.Base + offset
    need (image.Segments |> Array.exists (fun s -> s.Write && s.State = Writable && s.Contains(slot, 8UL)))
        $"{mode}: {export.Public} slot 0x{offset:x} is outside writable data"
    let target = Marshal.ReadIntPtr(nativeint slot)
    equal $"{mode}: {export.Public} slot" (publicSymbol export.Soname facade export.Public) target
    equal $"{mode}: {export.Public} lookup" target (symbol app export.Public)
    checkExport facade export

/// Link and relocate one application; its entry is resolved but never called.
let runApp () =
    let functions, imports = readPlan ()
    need (functions.Length > 0 && imports.Length > 0) $"{mode}: incomplete preflight plan"
    let owners = imports |> Seq.map (fun (_, _, export) -> export.Soname) |> Seq.distinct |> List.ofSeq
    let loaded = rootSoname :: mode :: owners

    let heap = launchNative ()
    let app = openModule mode
    expectLoaded "application opened" loaded
    let facades = owners |> List.map (fun soname -> soname, openModule soname)
    equal "slots used after facade opens" loaded.Length slotPlans.Count

    let handles = Map.ofList facades
    for offset, _, export in imports do
        checkImport app (Map.find export.Soname handles) offset export
    for name in functions do
        requireCodeIn mode name (symbol app name)
    if Array.contains "mat4_identity" functions && Array.contains "mat4_transpose" functions then
        checkTransforms mode app
        printfn "%s: mat4_identity and mat4_transpose correct" mode
    expectLoaded "application checked" loaded

    let kinds =
        imports
        |> Array.countBy (fun (_, kind, _) -> kind)
        |> Array.map (fun (kind, count) -> $"{kind} {count}")
        |> String.concat ", "
    printfn "%s: checked %d import slots, %d bytes (%s), owners %s" mode imports.Length
        (imports.Length * IntPtr.Size) kinds (String.concat " " owners)
    printfn "%s: guest claims 0 (entry %s resolved, not called; no PAL or graphics calls)" mode (Array.head functions)

    for soname, handle in List.rev facades do
        closeModule soname handle
    expectLoaded "explicit facades closed" loaded
    closeModule mode app
    expectLoaded "application closed" [ rootSoname ]
    teardown (freeNativeHeap heap)

/// A failed launch is terminal: even a correct table is refused afterwards.
let runDenied () =
    // Both tables are complete before the first launch and never change after it.
    let missingErrno = backend + 2048n
    setTlsSlots backend
    setSlot missingErrno 2 tlsCallback
    equal "get_errno slot" 0n (Marshal.ReadIntPtr(missingErrno, IntPtr.Size))
    for label, table in [ "launch without get_errno", missingErrno; "launch after denial", backend ] do
        equal label -1L (launch table)
        equal $"{label}: alloc/free calls" (0, 0) (allocCalls, freeCalls)
        expectLoaded label [ rootSoname ]
    teardown ignore

let passed, run =
    match mode with
    | _ when apps -> "application imports", runApp
    | "normal" -> "runtime images", runNormal
    | "native" -> "runtime images", runNative
    | "denied" -> "unsafe TLS launch denied, startup poisoned", runDenied
    | _ -> "runtime images", runUnbound

// `finish` reports the result and keeps the loader callbacks alive until exit.
finish $"POSIX {passed} ({mode}, {profile})" run
