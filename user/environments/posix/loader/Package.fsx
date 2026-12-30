// Gate the package file policy of the opt-in POSIX launcher, on the host.
// dotnet fsi --exec Package.fsx /absolute/package.so /absolute/librbt_posix.so.1
//
// The binder, adapter, VFS and loader file callbacks are production code. This
// script is only the asset provider beneath them, serving one in-memory snapshot
// of the real image. No guest memory callback is supplied and no library is opened.

open System
open System.Collections.Generic
open System.IO
open System.Runtime.InteropServices
open System.Security.Cryptography

// ---- Provider callbacks (rbt_pal_backend_t) ----
[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type  AssetOpen = delegate of nativeint * uint64 * uint64 * uint64 * nativeint -> int64
[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type  AssetRead = delegate of nativeint * int64 * uint64 * nativeint * unativeint -> int64
[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type  AssetClose = delegate of nativeint * int64 -> int

// ---- Production entries and loader file callbacks (rbt_dl_ops_t) ----
[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type  AdapterInit = delegate of nativeint * nativeint * uint64 -> int
[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type  AdapterRegister = delegate of nativeint * nativeint * uint64 * uint64 -> int
[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type  PreparePackage = delegate of nativeint * nativeint * nativeint * nativeint -> nativeint
[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type  QueryBool = delegate of unit -> byte // C bool
[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type  PosixOpen = delegate of nativeint * nativeint * int * int -> int
[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type  Destroy = delegate of nativeint -> unit
[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type  Reset = delegate of unit -> unit
[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type  OpenLib = delegate of nativeint * nativeint * nativeint * nativeint -> int
[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type  ReadLib = delegate of nativeint * uint64 * uint64 * nativeint * unativeint -> int
[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type  CloseLib = delegate of nativeint * uint64 -> int

[<DllImport("libc")>]
extern nativeint mmap(nativeint address, unativeint length, int protection, int flags, int fd, nativeint offset)
[<DllImport("libc")>]
extern int munmap(nativeint address, unativeint length)

let need ok message =if not ok then failwith message

let withUtf8 (text: string) action =
    let pointer = Marshal.StringToCoTaskMemUTF8 text
    try action pointer finally Marshal.FreeCoTaskMem pointer

let run (libraryPath: string) (imagePath: string) =
    let soname = "librbt_posix.so.1"
    let image = File.ReadAllBytes imagePath // the only read of the image file
    need (image.Length > 0) "empty image"
    let digest = SHA256.HashData image
    let keyHi, keyLo = BitConverter.ToUInt64(digest, 0), BitConverter.ToUInt64(digest, 8)

    // ---- Asset provider: exact token and key, distinct handles, checked ranges ----
    let snapshot = GCHandle.Alloc image
    let token = uint64 (GCHandle.ToIntPtr snapshot)
    let live = HashSet<int64>()
    let faults = List<string>()
    let opens = ref 0 // every open attempt, granted or not
    let lastHandle = ref 0L // handles are never reused

    // No managed exception may cross native frames.
    let guarded failure action =
        try action ()
        with e -> faults.Add e.Message; failure
    let assetOpen =
        AssetOpen(fun _ cap hi lo sizeOut ->
            guarded -1L (fun () ->
                opens.Value <- opens.Value + 1
                if cap <> token || hi <> keyHi || lo <> keyLo || sizeOut = 0n then -1L
                else
                    lastHandle.Value <- lastHandle.Value + 1L
                    live.Add lastHandle.Value |> ignore
                    Marshal.WriteInt64(sizeOut, image.LongLength)
                    lastHandle.Value))
    let assetRead =
        AssetRead(fun _ handle offset destination length ->
            guarded -1L (fun () ->
                let size = uint64 image.LongLength
                if not (live.Contains handle) || destination = 0n || offset > size then -1L
                else
                    let count = int (min (uint64 length) (size - offset))
                    Marshal.Copy(image, int offset, destination, count)
                    int64 count))
    let assetClose =
        AssetClose(fun _ handle ->
            guarded -1 (fun () -> need (live.Remove handle) $"provider close of dead handle {handle}"; 0))

    // ---- Zeroed, page-aligned native storage ----
    let blocks = List<struct (nativeint * unativeint)>()
    let allocate (size: int) =
        let length = unativeint size
        // PROT_READ|PROT_WRITE, Linux MAP_PRIVATE|MAP_ANONYMOUS
        let block = mmap(0n, length, 3, 0x22, -1, 0n)
        need (block <> -1n) "mmap failed"
        blocks.Add(struct (block, length))
        block

    let backend = allocate (24 * 8)
    let callbacks = [ assetOpen :> Delegate; assetRead :> Delegate; assetClose :> Delegate ]
    callbacks |> List.iteri (fun i callback -> // fields 11, 12 and 13; all others stay null
        Marshal.WriteIntPtr(backend, (11 + i) * 8, Marshal.GetFunctionPointerForDelegate callback))
    let adapter, scratch = allocate (320 * 1024), allocate 4096
    let storage, spare = allocate 65536, allocate 65536

    // ---- Bind the sealed package through the production launcher function ----
    let library = NativeLibrary.Load libraryPath
    let entry name = NativeLibrary.GetExport(library, name)
    let init = Marshal.GetDelegateForFunctionPointer<AdapterInit>(entry "rbt_pal_pkg_adapter_init")
    let register = Marshal.GetDelegateForFunctionPointer<AdapterRegister>(entry "rbt_pal_pkg_adapter_register")
    let prepare = Marshal.GetDelegateForFunctionPointer<PreparePackage>(entry "rbt_posix_prepare_package")
    let usingShared = Marshal.GetDelegateForFunctionPointer<QueryBool>(entry "rbt_musl_dl_using_shared_libc")
    let posixOpen = Marshal.GetDelegateForFunctionPointer<PosixOpen>(entry "rbt_posix_open")
    let destroy = Marshal.GetDelegateForFunctionPointer<Destroy>(entry "rbt_posix_destroy")
    let reset = Marshal.GetDelegateForFunctionPointer<Reset>(entry "rbt_musl_dl_reset")

    need (init.Invoke(adapter, backend, token) = 0) "adapter init failed"
    need (withUtf8 soname (fun name -> register.Invoke(adapter, name, keyHi, keyLo)) = 0) "register failed"
    let ctx = prepare.Invoke(storage, adapter, backend, scratch)
    need (ctx <> 0n) "package preparation failed"
    need (usingShared.Invoke() = 1uy) "shared libc policy is not enabled"
    // Fresh storage, so only the existing binding can be the reason for refusal.
    need (prepare.Invoke(spare, adapter, backend, scratch) = 0n) "repeat preparation was accepted"

    let field offset =
        let pointer = Marshal.ReadIntPtr(ctx, offset)
        need (pointer <> 0n) $"loader file callback at +{offset} is null"
        pointer
    let ops = Marshal.ReadIntPtr ctx // opaque callback context
    let openLib = Marshal.GetDelegateForFunctionPointer<OpenLib>(field 8)
    let readLib = Marshal.GetDelegateForFunctionPointer<ReadLib>(field 16)
    let closeLib = Marshal.GetDelegateForFunctionPointer<CloseLib>(field 24)

    // ---- The registered image is served exactly, then released ----
    let results = allocate 16 // size, handle
    let tryOpen name = withUtf8 name (fun name -> openLib.Invoke(ops, name, results, results + 8n))
    let status = tryOpen soname
    need (status = 0) $"open {soname}: status {status}"
    let size, handle = Marshal.ReadInt64 results, uint64 (Marshal.ReadInt64(results, 8))
    need (size = image.LongLength) $"size {size}, expected {image.Length}"
    need (opens.Value > 0 && live.Count > 0) "image was not opened through the provider"

    let chunk = 4093 // odd, so chunks straddle page boundaries
    let buffer = allocate chunk
    let poison = Array.create chunk 0xA5uy
    let received = Array.zeroCreate<byte> image.Length
    for offset in 0 .. chunk .. image.Length - 1 do
        let count = min chunk (image.Length - offset)
        Marshal.Copy(poison, 0, buffer, chunk)
        let status = readLib.Invoke(ops, handle, uint64 offset, buffer, unativeint count)
        need (status = 0) $"read {count} bytes at {offset}: status {status}"
        Marshal.Copy(buffer, received, offset, count)
    need (received = image) "loader bytes differ from the trusted image"
    need (closeLib.Invoke(ops, handle) = 0) "close failed"
    need (live.Count = 0) $"{live.Count} provider handles leaked"
    need (readLib.Invoke(ops, handle, 0UL, buffer, 1un) <> 0) "read through a closed handle was accepted"

    // ---- Everything else is denied before the provider ----
    // package.so really exists in the current directory: a decoy for ambient lookup.
    Environment.CurrentDirectory <- Path.GetDirectoryName libraryPath
    let granted = opens.Value
    let denied what refused =
        need refused $"{what} was accepted"
        need (opens.Value = granted && live.Count = 0) $"{what} reached the provider"

    let badNames =
        [ ""; imagePath; libraryPath; Path.GetFileName libraryPath; "libc.so.6"; "librbt_missing.so.1"
          $"/{soname}"; $"//{soname}"; $"/pkg/{soname}"; $"/usr/lib/{soname}"; $"usr/lib/{soname}"
          $"pkg/{soname}"; $"pkg//{soname}"; $"./{soname}"; $"../{soname}"; $"../pkg/{soname}"
          $"x/../{soname}"; $"{soname}/"; $"{soname}/."; $"{soname}\n"; $" {soname}"; $"x\\{soname}" ]
    for name in badNames do
        denied $"open_lib %A{name}" (tryOpen name <> 0)

    let refusesPath (path: string) flags =
        withUtf8 path (fun path -> posixOpen.Invoke(storage, path, flags, 0)) < 0
    denied "O_WRONLY package open" (refusesPath $"/pkg/{soname}" 1)
    for path in [ "/pkg/librbt_missing.so.1"; $"/usr/lib/{soname}"; imagePath; libraryPath; "/etc/passwd" ] do
        denied $"posix open {path}" (refusesPath path 0)

    // ---- Teardown; after a failure above, process exit reclaims everything ----
    reset.Invoke()
    destroy.Invoke storage
    need (live.Count = 0) "provider handles leaked at teardown"
    need (faults.Count = 0) $"""provider faults: {String.Join("; ", faults)}"""
    GC.KeepAlive callbacks
    for struct (block, length) in blocks do
        need (munmap(block, length) = 0) "munmap failed"
    snapshot.Free()
    printfn "PASS: package file policy (host routing only): %d bytes exact, %d names denied" image.Length badNames.Length

let exitCode =
    try
        match fsi.CommandLineArgs with
        | [| _; library; image |] when Path.IsPathFullyQualified library && Path.IsPathFullyQualified image ->
            run library image
            0
        | _ -> failwith "usage: Package.fsx /absolute/package.so /absolute/librbt_posix.so.1"
    with e ->
        eprintfn "FAIL: %s" e.Message
        1

exit exitCode
