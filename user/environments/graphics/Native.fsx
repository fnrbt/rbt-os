// Hosts one native image whose render submissions reach a physical GPU.
#load "Hardware.fsx"
#load "../Host.fsx"

open System
open System.Collections.Generic
open System.Runtime.InteropServices

[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type SubmitRender = delegate of frame: nativeint * length: int64 * readback: nativeint * capacity: int64 -> int64

[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type InstallRender = delegate of submit: nativeint * scratch: nativeint * bytes: int64 -> int64

let scratchBytes = 16 * 1024 * 1024

/// Written as subtractions of already ordered values so that no input can overflow.
let inScratch (scratch: nativeint) (address: nativeint) (length: int64) =
    length >= 0L
    && length <= int64 scratchBytes
    && address >= scratch
    && int64 (address - scratch) <= int64 scratchBytes - length

let submitTo
    (host: Hardware.Host)
    (scratch: nativeint)
    (failed: bool ref)
    (frame: nativeint)
    (length: int64)
    (readback: nativeint)
    (capacity: int64)
    =
    // No exception may unwind into native code.
    try
        if length < int64 Hardware.headerBytes || length > int64 Hardware.maxFrameBytes then
            failwith $"invalid native RND1 frame of {length} bytes"
        if not (inScratch scratch frame length) then
            failwith $"native frame of {length} bytes is outside scratch"
        let bytes: byte[] = Array.zeroCreate (int length)
        Marshal.Copy(frame, bytes, 0, bytes.Length)
        match host.Submit(bytes, bytes.Length) with
        | Error message -> failwith message
        | Ok pixels ->
            if pixels.Length > 0 then
                if int64 pixels.Length > capacity then
                    failwith $"readback of {pixels.Length} bytes does not fit capacity {capacity}"
                if not (inScratch scratch readback capacity) then
                    failwith $"native readback of {capacity} bytes is outside scratch"
                Marshal.Copy(pixels, 0, readback, pixels.Length)
            int64 pixels.Length
    with error ->
        failed.Value <- true
        eprintfn "submitRender: %s" error.Message
        -1L

[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type AllocPages = delegate of address: int64 * pages: int64 * protection: int64 -> int64

[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type FreePages = delegate of address: int64 * pages: int64 -> int64

[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type InstallPages = delegate of alloc: nativeint * free: nativeint -> int64

[<DllImport("libc", SetLastError = true)>]
extern nativeint mmap(nativeint address, unativeint length, int protection, int flags, int fd, int64 offset)

[<DllImport("libc", SetLastError = true)>]
extern int munmap(nativeint address, unativeint length)

let pageBytes = 4096L
/// 64 MiB, which bounds both one grant and the sum of all live grants.
let maxPages = 16384L

/// Grants `library` real anonymous pages while `consume` runs, then releases any it still holds.
let withPages (library: nativeint) (consume: unit -> unit) : unit =
    let grants = Dictionary<int64, int64>()
    let heldPages = ref 0L
    let release (address: int64) (pages: int64) =
        munmap (nativeint address, unativeint (pages * pageBytes)) = 0
    // No exception may unwind into native code.
    let alloc =
        AllocPages(fun address pages protection ->
            try
                lock grants (fun () ->
                    if address <> 0L || protection <> 2L || pages < 1L || pages > maxPages - heldPages.Value then
                        0L
                    else
                        // PROT_READ ||| PROT_WRITE, MAP_PRIVATE ||| MAP_ANONYMOUS: the kernel zeroes these pages.
                        let region = mmap (0n, unativeint (pages * pageBytes), 3, 0x22, -1, 0L)
                        if region = -1n then
                            0L
                        else
                            grants.Add(int64 region, pages)
                            heldPages.Value <- heldPages.Value + pages
                            int64 region)
            with error ->
                eprintfn "allocPages: %s" error.Message
                0L)
    let free =
        FreePages(fun address pages ->
            try
                lock grants (fun () ->
                    match grants.TryGetValue address with
                    | true, granted when granted = pages && release address pages ->
                        grants.Remove address |> ignore
                        heldPages.Value <- heldPages.Value - pages
                        0L
                    | _ -> -1L)
            with error ->
                eprintfn "freePages: %s" error.Message
                -1L)
    try
        let install =
            Marshal.GetDelegateForFunctionPointer<InstallPages>(
                NativeLibrary.GetExport(library, "rbt_env_pages"))
        let status =
            install.Invoke(
                Marshal.GetFunctionPointerForDelegate alloc,
                Marshal.GetFunctionPointerForDelegate free)
        if status <> 0L then failwith $"rbt_env_pages returned {status}"
        consume ()
    finally
        lock grants (fun () ->
            for grant in grants do
                if not (release grant.Key grant.Value) then
                    eprintfn "withPages: could not release %d pages at 0x%x" grant.Value grant.Key
            grants.Clear()
            // A late callback finds no remaining budget.
            heldPages.Value <- maxPages)
        GC.KeepAlive alloc
        GC.KeepAlive free

/// Calls `before` on the loaded image while it has no render grant, then `consumer` once it has one.
let run (path: string) (before: nativeint -> unit) (consumer: nativeint -> unit) : unit =
    use host = new Hardware.Host()
    let failed = ref false
    let scratch = Marshal.AllocHGlobal scratchBytes
    let submit =
        SubmitRender(fun frame length readback capacity ->
            submitTo host scratch failed frame length readback capacity)
    try
        let library = NativeLibrary.Load path
        try
            Host.bindHeap library
            before library
            let install =
                Marshal.GetDelegateForFunctionPointer<InstallRender>(
                    NativeLibrary.GetExport(library, "rbt_env_render"))
            let status =
                install.Invoke(Marshal.GetFunctionPointerForDelegate submit, scratch, int64 scratchBytes)
            if status <> 0L then failwith $"rbt_env_render returned {status}"
            consumer library
            if failed.Value then failwith "a render submission failed; see the log above"
            if host.Submissions = 0 || host.Readbacks = 0 then
                failwith $"expected hardware work, got {host.Submissions} submissions and {host.Readbacks} readbacks"
            printfn "PASS: %d hardware submissions, %d readbacks" host.Submissions host.Readbacks
        finally
            NativeLibrary.Free library
    finally
        Marshal.FreeHGlobal scratch
        GC.KeepAlive submit
