/// Heap-free startup for a static x64 SysV executable.
/// Compiled only with NativeRender.fs, using --shared --no-heap --emit-obj.
/// rbt_crt0 initializes PAL TLS before main and exits as soon as main returns, so every
/// allocation here lives until the kernel reclaims the process.
module PosixStart

type CompilerIntrinsicAttribute(name: string) =
    inherit System.Attribute()

type NativeCallableAttribute() =
    inherit System.Attribute()

[<CompilerIntrinsic("nativeFunctionPointer")>]
let nativeFunctionPointer (fn: 'T) : nativeint = failwith "intrinsic"

[<CompilerIntrinsic("sysv:rbt_pal_default_backend")>]
let palDefaultBackend () : int64 = failwith "intrinsic"

[<CompilerIntrinsic("sysv:rbt_pal_alloc_pages")>]
let palAllocPages (hint: int64) (pages: int64) (prot: int64) : int64 = failwith "intrinsic"

[<CompilerIntrinsic("sysv:rbt_pal_free_pages")>]
let palFreePages (address: int64) (pages: int64) : int64 = failwith "intrinsic"

[<CompilerIntrinsic("sysv:rbt_env_start")>]
let envStart (backend: int64) (vfsCap: int64) : int64 = failwith "intrinsic"

[<CompilerIntrinsic("sysv:rbt_env_pages")>]
let envPages (allocFn: int64) (freeFn: int64) : int64 = failwith "intrinsic"

[<CompilerIntrinsic("sysv:rbt_env_seal")>]
let envSeal () : int64 = failwith "intrinsic"

#if RBT_WINDOW
[<CompilerIntrinsic("sysv:rbt_env_render_present")>]
let envRenderPresent (submitFn: int64) (scratch: int64) (bytes: int64) (width: int64) (height: int64) : int64 =
    failwith "intrinsic"
#else
[<CompilerIntrinsic("sysv:rbt_env_render")>]
let envRender (submitFn: int64) (scratch: int64) (bytes: int64) : int64 = failwith "intrinsic"
#endif

[<CompilerIntrinsic("sysv:rbt_demo_main")>]
let demoMain () : int64 = failwith "intrinsic"

[<CompilerIntrinsic("ptr_write8")>]
let ptrWrite8 (addr: int64) (value: int) : unit = failwith "intrinsic"

[<CompilerIntrinsic("ptr_write64")>]
let ptrWrite64 (addr: int64) (value: int64) : unit = failwith "intrinsic"

[<CompilerIntrinsic("sysv:rbt_pal_write_log")>]
let palWriteLog (cap: int64) (address: int64) (length: int64) : int64 = failwith "intrinsic"

[<NativeCallable>]
let allocPagesCallback(hint: int64) (pages: int64) (prot: int64) : int64 =
    palAllocPages hint pages prot

[<NativeCallable>]
let freePagesCallback (address: int64) (pages: int64) : int64 =
    int64 (int (palFreePages address pages)) // C int result

#if RBT_EXTERNAL_HEAP
[<CompilerIntrinsic("sysv:rbt_bind_heap")>]
let bindHeap (address: int64) (bytes: int64) : int64 = failwith "intrinsic"

/// Binds the canonical heap once. The query (0, 0) returns its exact page-rounded size.
/// PAL pages are zeroed on demand, so nothing is cleared here.
let startHeap () : bool =
    let bytes = bindHeap 0L 0L
    if bytes <= 0L || (bytes &&& 4095L) <> 0L then
        false
    else
        let address = palAllocPages 0L (bytes / 4096L) 2L // RBT_PROT_READWRITE
        address > 0L && (address &&& 4095L) = 0L && bindHeap address bytes = 0L
#endif

/// Registers the connected lane in the one mode chosen at build time.
/// RBT_WINDOW requires two positive dimensions; otherwise both must be zero (headless).
let registerRender (submitFn: int64) (scratch: int64) (bytes: int64) : bool =
    let width = NativeRender.presentWidth ()
    let height = NativeRender.presentHeight ()
#if RBT_WINDOW
    width > 0 && height > 0
    && envRenderPresent submitFn scratch bytes (int64 width) (int64 height) = 0L
#else
    width = 0 && height = 0 && envRender submitFn scratch bytes = 0L
#endif

#if RBT_VULKAN
[<CompilerIntrinsic("sysv:rbt_env_bind_vulkan")>]
let envBindVulkan (arena: int64) (bytes: int64) : int64 = failwith "intrinsic"

/// Grants the Vulkan fragments their own 16 MiB arena, once, after render registration.
/// PAL pages are zeroed on demand, so nothing is cleared here.
let grantVulkan () : bool =
    let arena = palAllocPages 0L 4096L 2L // RBT_PROT_READWRITE
    arena > 0L && (arena &&& 4095L) = 0L && envBindVulkan arena 16777216L = 0L
#endif

/// Logs "[SDK-CLIENT] backend=N\n" when a validated submit observed backend 1 or 2.
/// This is untrusted telemetry: it grants nothing, and its delivery result is ignored.
/// NativeRender reserves privatePage bytes 4000..4023 for the launcher; 23 are used.
let reportBackend (privatePage: int64) : unit =
    let backend = NativeRender.observedBackend ()
    if backend = 1L || backend = 2L then
        let message = privatePage + 4000L
        // Little-endian ASCII chunks, so no string literal is needed.
        ptrWrite64 message 0x494c432d4b44535bL        // "[SDK-CLI"
        ptrWrite64 (message + 8L) 0x636162205d544e45L // "ENT] bac"
        ptrWrite8 (message + 16L) 0x6b                // 'k'
        ptrWrite8 (message + 17L) 0x65                // 'e'
        ptrWrite8 (message + 18L) 0x6e                // 'n'
        ptrWrite8 (message + 19L) 0x64                // 'd'
        ptrWrite8 (message + 20L) 0x3d                // '='
        ptrWrite8 (message + 21L) (0x30 + int backend) // '1' or '2'
        ptrWrite8 (message + 22L) 0x0a                // '\n'
        let _ = palWriteLog 2L message 23L // RBT_PAL_LOG_CAP_DEFAULT
        ()

/// Connects the render lane, runs the demo and closes the lane. Returns 125 on failure.
let runDemo () : int64 =
    // One private NativeRender page, then 1025 pages (4 MiB + 4 KiB) of shared scratch.
    let privatePage = palAllocPages 0L 1026L 2L // RBT_PROT_READWRITE
    if privatePage <= 0L then
        125L
    else
        let submitFn = NativeRender.connect privatePage
        if submitFn = 0L then
            125L
        else
            let status =
                if not (registerRender submitFn (privatePage + 4096L) 4198400L) then 125L
#if RBT_VULKAN
                elif not (grantVulkan ()) then 125L
#endif
                else
                    let result = int64 (int (demoMain ())) // C int result
                    reportBackend privatePage
                    result
            NativeRender.close ()
            status

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "main")>]
let main (argc: int64) (argv: int64) : int64 =
    let backend = palDefaultBackend ()
    if backend = 0L then
        125L
#if RBT_EXTERNAL_HEAP
    // The canonical runtime needs its heap before any other entry is called.
    elif not (startHeap ()) then
        125L
#endif
    // Zero grants no VFS capability.
    elif envStart backend 0L <> 0L then
        125L
    elif envPages (int64 (nativeFunctionPointer allocPagesCallback))
                  (int64 (nativeFunctionPointer freePagesCallback)) <> 0L then
        125L
    elif envSeal () <> 0L then
        125L
    else
        runDemo ()
