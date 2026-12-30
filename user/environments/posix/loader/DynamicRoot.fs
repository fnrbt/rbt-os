/// Opt-in, no-heap launcher for the loader-held canonical POSIX process root.
///
/// Startup is serialized and runs once, before app threads or callbacks. Any
/// failure is terminal: the caller must not expose the root to the app.
///
/// Prerequisite: the PAL backend is built WITHOUT RBT_PAL_USE_LIBC_ERRNO. Its
/// errno callback must return the TLS slot itself, not recurse into libc.
///
/// Builds: RBT_PACKAGE + RBT_GUEST = guest launcher; RBT_PACKAGE + RBT_SCOPE =
/// test-only package binder; neither = host activation over a supplied rbt_dl.
module DynamicRoot

type CompilerIntrinsicAttribute(name: string) =
    inherit System.Attribute()

type NativeCallableAttribute() =
    inherit System.Attribute()

[<CompilerIntrinsic("nativeFunctionPointer")>]
let nativeFunctionPointer (fn: 'T) : nativeint = failwith "intrinsic"

[<CompilerIntrinsic("ptr_read64")>]
let ptrRead64 (address: int64) : int64 = failwith "intrinsic"

[<CompilerIntrinsic("ptr_write64")>]
let ptrWrite64 (address: int64) (value: int64) : unit = failwith "intrinsic"

/// Address of a private cell: 0 = unused, -1 = staging or failed,
/// otherwise the root handle, retained until process exit.
[<CompilerIntrinsic("nativeCell:rootState")>]
let rootState () : int64 = failwith "intrinsic"

[<CompilerIntrinsic("call_raw0")>]
let callRaw0 (fn: int64) : int64 = failwith "intrinsic"

[<CompilerIntrinsic("call_raw1")>]
let callRaw1 (fn: int64) (a: int64) : int64 = failwith "intrinsic"

[<CompilerIntrinsic("call_raw2")>]
let callRaw2 (fn: int64) (a: int64) (b: int64) : int64 = failwith "intrinsic"

[<CompilerIntrinsic("call_raw3")>]
let callRaw3 (fn: int64) (a: int64) (b: int64) (c: int64) : int64 = failwith "intrinsic"

[<CompilerIntrinsic("sysv:rbt_dl_sym")>]
let lookup (ctx: int64) (handle: int64) (name: int64) : int64 = failwith "intrinsic"

/// Consumes the single startup attempt.
let claim () : int64 =
    let cell = rootState ()
    if ptrRead64 cell <> 0L then
        -1L
    else
        ptrWrite64 cell (-1L)
        0L

/// Requires a self-referential TLS block whose errno slot is at TLS+8.
let checkTls (backend: int64) : int64 =
    let user = ptrRead64 backend
    let getErrno = ptrRead64 (backend + 8L)
    let currentTls = ptrRead64 (backend + 16L)
    if getErrno <= 0L || currentTls <= 0L then
        -1L
    else
        let tls = callRaw1 currentTls user
        if tls <= 0L || (tls &&& 7L) <> 0L then -1L
        elif ptrRead64 tls <> tls then -1L
        elif callRaw1 getErrno user <> tls + 8L then -1L
        else 0L

/// Gives the root its lazy heap mapping, which is never freed once bound.
let bindHeap (bind: int64) (allocFn: int64) (freeFn: int64) : int64 =
    let limit = 0x0000800000000000L // 2^47
    let bytes = callRaw2 bind 0L 0L
    if bytes <= 0L || (bytes &&& 4095L) <> 0L || bytes >= limit then
        -1L
    else
        let pages = bytes >>> 12
        let address = callRaw3 allocFn 0L pages 2L // RBT_PROT_READWRITE
        if address <= 0L || (address &&& 4095L) <> 0L || address > limit - bytes then
            -1L
        elif callRaw2 bind address bytes <> 0L then
            // Still unbound, so ours to release; startup fails either way.
            let _released = callRaw2 freeFn address pages
            -1L
        else
            0L

/// Common activation. The caller has claimed startup, and owns ctx, a pinned
/// root handle, an immutable backend table and one scratch page for the call.
let activate (ctx: int64) (rootHandle: int64) (backend: int64)
             (allocFn: int64) (freeFn: int64) (scratch: int64) : int64 =
    if ctx <= 0L || rootHandle <= 0L || backend <= 0L
       || allocFn <= 0L || freeFn <= 0L
       || scratch <= 0L || (scratch &&& 4095L) <> 0L then
        -1L
    elif checkTls backend <> 0L then
        -1L
    else
        // Resolve everything before the first call into the root. Each name
        // is consumed synchronously, so they share the scratch page.
        let bind = lookup ctx rootHandle (Names.bindHeap scratch)
        let start = lookup ctx rootHandle (Names.envStart scratch)
        let setPages = lookup ctx rootHandle (Names.envPages scratch)
        let seal = lookup ctx rootHandle (Names.envSeal scratch)
        if bind <= 0L || start <= 0L || setPages <= 0L || seal <= 0L then -1L
        elif bindHeap bind allocFn freeFn <> 0L then -1L
        elif callRaw2 start backend 0L <> 0L then -1L // 0: no VFS granted
        elif callRaw2 setPages allocFn freeFn <> 0L then -1L
        elif callRaw0 seal <> 0L then -1L
        else 0L

#if RBT_PACKAGE

[<CompilerIntrinsic("sysv:rbt_musl_dl_ctx")>]
let loaderContext () : int64 = failwith "intrinsic"

[<CompilerIntrinsic("sysv:rbt_musl_get_host_syms")>]
let hostSymbols (outCount: int64) : int64 = failwith "intrinsic"

[<CompilerIntrinsic("sysv:rbt_musl_dl_set_shared_libc")>]
let setSharedLibc (enabled: int64) : unit = failwith "intrinsic"

[<CompilerIntrinsic("sysv:rbt_posix_init")>]
let posixInit (ctxStorage: int64) (config: int64) : int = failwith "intrinsic"

[<CompilerIntrinsic("sysv:rbt_posix_mount_pal_pkg")>]
let mountPackage (ctxStorage: int64) (dir: int64) (package: int64) : int = failwith "intrinsic"

[<CompilerIntrinsic("sysv:rbt_musl_dl_bind")>]
let bindLoader (ctxStorage: int64) (backend: int64) (mem: int64) (dir: int64) : int =
    failwith "intrinsic"

/// Binds a fresh loader to one sealed package, with no fallback search and no
/// ambient host symbols. Returns the loader context, or 0 on failure. Failure
/// is terminal: nothing is unwound, and the caller must not retry.
///
/// ctxStorage: fresh, suitably sized and aligned rbt_posix_ctx_t storage.
/// package: initialized, immutable, registered rbt_pal_pkg_adapter_t.
/// Both, and backend, must stay valid until process exit. scratch is one
/// writable page for this call only: mount and bind must copy the directory.
let preparePackage (ctxStorage: int64) (package: int64)
                   (backend: int64) (scratch: int64) : int64 =
    if ctxStorage <= 0L || package <= 0L || backend <= 0L || scratch <= 0L then
        0L
    elif loaderContext () <> 0L then
        0L
    else
        ptrWrite64 scratch 0L
        let symbols = hostSymbols scratch
        if symbols <> 0L || ptrRead64 scratch <> 0L then 0L
        elif posixInit ctxStorage 0L <> 0 then 0L // 0: default config
        elif mountPackage ctxStorage (Names.packageDir scratch) package <> 0 then 0L
        // mem 0: the PAL slot policy. A custom dir disables fallback search.
        elif bindLoader ctxStorage backend 0L (Names.packageDir scratch) <> 0 then 0L
        else
            setSharedLibc 1L
            loaderContext ()

#endif

#if RBT_SCOPE

/// Test-only: validates package file policy; opens and runs no library.
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_posix_prepare_package")>]
let preparePackageEntry (ctxStorage: int64) (package: int64)
                        (backend: int64) (scratch: int64) : int64 =
    preparePackage ctxStorage package backend scratch

#endif

#if RBT_GUEST

[<CompilerIntrinsic("sysv:rbt_pal_default_backend")>]
let defaultBackend () : int64 = failwith "intrinsic"

[<CompilerIntrinsic("sysv:rbt_pal_alloc_pages")>]
let palAllocPages (hint: int64) (pages: int64) (prot: int64) : int64 = failwith "intrinsic"

[<CompilerIntrinsic("sysv:rbt_pal_free_pages")>]
let palFreePages (address: int64) (pages: int64) : int = failwith "intrinsic"

[<CompilerIntrinsic("sysv:rbt_musl_dlopen")>]
let openLibrary (name: int64) (flags: int64) : int64 = failwith "intrinsic"

[<NativeCallable>]
let allocPages (hint: int64) (pages: int64) (prot: int64) : int64 =
    palAllocPages hint pages prot

[<NativeCallable>]
let freePages (address: int64) (pages: int64) : int64 =
    int64 (palFreePages address pages)

/// Call once from crt0, after it has set up PAL TLS but not the loader, and
/// before any app code. Both pointers follow the preparePackage contract.
/// 0 success, -1 failure.
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_posix_dynamic_start")>]
let dynamicStart (posixStorage: int64) (package: int64) : int64 =
    if claim () <> 0L then
        -1L
    else
        let backend = defaultBackend ()
        if posixStorage <= 0L || package <= 0L || backend <= 0L then
            -1L
        else
            let scratch = palAllocPages 0L 1L 2L
            if scratch <= 0L || (scratch &&& 4095L) <> 0L then
                -1L
            else
                let ctx = preparePackage posixStorage package backend scratch
                // Never dlclosed: a failed start is terminal for the process.
                let root =
                    if ctx <= 0L then 0L
                    else openLibrary (Names.rootName scratch) 2L // RTLD_NOW
                let result =
                    if root <= 0L then
                        -1L
                    else
                        activate ctx root backend
                            (int64 (nativeFunctionPointer allocPages))
                            (int64 (nativeFunctionPointer freePages))
                            scratch
                let released = palFreePages scratch 1L
                if result <> 0L || released <> 0 then
                    -1L
                else
                    ptrWrite64 (rootState ()) root
                    0L

#endif

#if RBT_PACKAGE
#else

/// Host validation entry over a real rbt_dl. 0 success, -1 failure.
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_posix_bind_root")>]
let bindRoot (ctx: int64) (rootHandle: int64) (backend: int64)
             (allocFn: int64) (freeFn: int64) (scratch: int64) : int64 =
    if claim () <> 0L then
        -1L
    elif activate ctx rootHandle backend allocFn freeFn scratch <> 0L then
        -1L
    else
        ptrWrite64 (rootState ()) rootHandle
        0L

#endif
