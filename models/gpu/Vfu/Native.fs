/// P/Invoke bindings for the subset of libvfio-user (include/vfio-user/libvfio-user.h)
/// and libc used by the frontend.
module FakeGpu.Vfu.Native

open System
open System.IO
open System.Reflection
open System.Runtime.InteropServices

[<Literal>]
let Lib = "vfio-user"

[<Literal>]
let LibC = "libc"

// ---- constants (libvfio-user.h) ----
let LIBVFIO_USER_FLAG_ATTACH_NB = 1
let LIBVFIO_USER_FLAG_RUN_CTX_NB = 2

let VFU_TRANS_SOCK = 0
let VFU_DEV_TYPE_PCI = 0

let VFU_PCI_TYPE_CONVENTIONAL = 0
let VFU_PCI_TYPE_EXPRESS = 3
let PCI_HEADER_TYPE_NORMAL = 0

let VFU_REGION_FLAG_READ = 1
let VFU_REGION_FLAG_WRITE = 2
let VFU_REGION_FLAG_RW = 3
let VFU_REGION_FLAG_MEM = 4
let VFU_REGION_FLAG_ALWAYS_CB = 8
let VFU_REGION_FLAG_64_BITS = 16
let VFU_REGION_FLAG_PREFETCH = 32

let VFU_PCI_DEV_BAR0_REGION_IDX = 0
let VFU_PCI_DEV_ROM_REGION_IDX = 6
let VFU_PCI_DEV_CFG_REGION_IDX = 7

let VFU_DEV_INTX_IRQ = 0
let VFU_DEV_MSI_IRQ = 1
let VFU_DEV_MSIX_IRQ = 2
let VFU_DEV_ERR_IRQ = 3
let VFU_DEV_REQ_IRQ = 4

let VFU_RESET_DEVICE = 0
let VFU_RESET_LOST_CONN = 1
let VFU_RESET_PCI_FLR = 2

let VFU_SGL_DIRECT_ACCESS = 1

let LIBVFIO_USER_MAX_DMA_REGIONS = unativeint (1000 * 1000)

let PROT_READ = 1
let PROT_WRITE = 2

// syslog levels
let LOG_ERR = 3
let LOG_WARNING = 4
let LOG_NOTICE = 5
let LOG_INFO = 6
let LOG_DEBUG = 7

// errno
let EAGAIN = 11
let EINVAL = 22
let ENOENT = 2
let ENOTCONN = 107
let EINTR = 4
let EIO = 5
let EBUSY = 16
let ECONNRESET = 104

// ---- structs ----
[<Struct; StructLayout(LayoutKind.Sequential)>]
type IoVec =
    val mutable Base: nativeint
    val mutable Len: unativeint

/// vfu_dma_info_t
[<Struct; StructLayout(LayoutKind.Sequential)>]
type VfuDmaInfo =
    val mutable Iova: IoVec
    val mutable Vaddr: nativeint
    val mutable Mapping: IoVec
    val mutable PageSize: unativeint
    val mutable Prot: uint32

[<Struct; StructLayout(LayoutKind.Sequential)>]
type PollFd =
    val mutable Fd: int
    val mutable Events: int16
    val mutable REvents: int16

let POLLIN = 1s
let POLLERR = 8s
let POLLHUP = 16s

// ---- callback delegate types ----
[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type VfuLogFn = delegate of ctx: nativeint * level: int * msg: nativeint -> unit

/// ssize_t (vfu_ctx_t*, char *buf, size_t count, loff_t offset, bool is_write)
[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type VfuRegionAccessCb =
    delegate of ctx: nativeint * buf: nativeint * count: unativeint * offset: int64 * [<MarshalAs(UnmanagedType.U1)>] isWrite: bool -> nativeint

[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type VfuDmaCb = delegate of ctx: nativeint * info: nativeint -> unit

/// FAKEGPU patch: void (vfu_ctx_t*, uint16_t cmd, const void *payload, size_t len, size_t nr_fds)
[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type VfuMsgHook = delegate of ctx: nativeint * cmd: uint16 * payload: nativeint * len: unativeint * nfds: unativeint -> unit

[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type VfuResetCb = delegate of ctx: nativeint * resetType: int -> int

// ---- libvfio-user ----
[<DllImport(Lib, CallingConvention = CallingConvention.Cdecl)>]
extern unativeint dma_sg_size()

[<DllImport(Lib, CallingConvention = CallingConvention.Cdecl, SetLastError = true)>]
extern nativeint vfu_create_ctx(int trans, [<MarshalAs(UnmanagedType.LPUTF8Str)>] string path, int flags, nativeint pvt, int devType)

[<DllImport(Lib, CallingConvention = CallingConvention.Cdecl, SetLastError = true)>]
extern int vfu_realize_ctx(nativeint ctx)

[<DllImport(Lib, CallingConvention = CallingConvention.Cdecl, SetLastError = true)>]
extern int vfu_attach_ctx(nativeint ctx)

[<DllImport(Lib, CallingConvention = CallingConvention.Cdecl, SetLastError = true)>]
extern int vfu_get_poll_fd(nativeint ctx)

[<DllImport(Lib, CallingConvention = CallingConvention.Cdecl, SetLastError = true)>]
extern int vfu_run_ctx(nativeint ctx)

[<DllImport(Lib, CallingConvention = CallingConvention.Cdecl)>]
extern void vfu_destroy_ctx(nativeint ctx)

[<DllImport(Lib, CallingConvention = CallingConvention.Cdecl, SetLastError = true)>]
extern int vfu_setup_log(nativeint ctx, nativeint logFn, int level)

[<DllImport(Lib, CallingConvention = CallingConvention.Cdecl, SetLastError = true)>]
extern int vfu_setup_region(nativeint ctx, int regionIdx, unativeint size, nativeint cb, int flags, nativeint mmapAreas, uint32 nrMmapAreas, int fd, uint64 offset)

[<DllImport(Lib, CallingConvention = CallingConvention.Cdecl, SetLastError = true)>]
extern int vfu_setup_device_reset_cb(nativeint ctx, nativeint reset)

[<DllImport(Lib, CallingConvention = CallingConvention.Cdecl, SetLastError = true)>]
extern int vfu_setup_device_dma(nativeint ctx, unativeint maxRegions, nativeint dmaRegister, nativeint dmaUnregister)

[<DllImport(Lib, CallingConvention = CallingConvention.Cdecl, SetLastError = true)>]
extern int vfu_setup_device_nr_irqs(nativeint ctx, int irqType, uint32 count)

[<DllImport(Lib, CallingConvention = CallingConvention.Cdecl, SetLastError = true)>]
extern int vfu_irq_trigger(nativeint ctx, uint32 subindex)

[<DllImport(Lib, CallingConvention = CallingConvention.Cdecl, SetLastError = true)>]
extern int vfu_addr_to_sgl(nativeint ctx, nativeint dmaAddr, unativeint len, nativeint sgl, unativeint maxNrSgs, int prot)

[<DllImport(Lib, CallingConvention = CallingConvention.Cdecl, SetLastError = true)>]
extern int vfu_sgl_read(nativeint ctx, nativeint sg, unativeint sgCnt, nativeint data, int flags)

[<DllImport(Lib, CallingConvention = CallingConvention.Cdecl, SetLastError = true)>]
extern int vfu_sgl_write(nativeint ctx, nativeint sg, unativeint sgCnt, nativeint data, int flags)

[<DllImport(Lib, CallingConvention = CallingConvention.Cdecl, SetLastError = true)>]
extern int vfu_pci_init(nativeint ctx, int pciType, int hdrType, int revision)

[<DllImport(Lib, CallingConvention = CallingConvention.Cdecl)>]
extern void vfu_pci_set_id(nativeint ctx, uint16 vid, uint16 did, uint16 ssvid, uint16 ssid)

[<DllImport(Lib, CallingConvention = CallingConvention.Cdecl)>]
extern void vfu_pci_set_class(nativeint ctx, byte baseCls, byte subCls, byte progIf)

[<DllImport(Lib, CallingConvention = CallingConvention.Cdecl)>]
extern nativeint vfu_pci_get_config_space(nativeint ctx)

[<DllImport(Lib, CallingConvention = CallingConvention.Cdecl, SetLastError = true)>]
extern nativeint vfu_pci_add_capability(nativeint ctx, unativeint pos, int flags, nativeint data)

[<DllImport(Lib, CallingConvention = CallingConvention.Cdecl)>]
extern void vfu_fakegpu_set_msg_hook(nativeint ctx, nativeint hook)

[<DllImport(Lib, CallingConvention = CallingConvention.Cdecl)>]
extern void vfu_fakegpu_set_dma_layout(nativeint ctx, int layout)

let VFU_FAKEGPU_DMA_LAYOUT_SPEC = 0
let VFU_FAKEGPU_DMA_LAYOUT_QEMU10 = 1

// ---- libc ----
[<DllImport(LibC, SetLastError = true)>]
extern int poll([<In; Out>] PollFd[] fds, unativeint nfds, int timeout)

[<DllImport(LibC, SetLastError = true)>]
extern int eventfd(uint32 initval, int flags)

[<DllImport(LibC, SetLastError = true)>]
extern nativeint read(int fd, byte[] buf, unativeint count)

[<DllImport(LibC, SetLastError = true)>]
extern nativeint write(int fd, byte[] buf, unativeint count)

[<DllImport(LibC, SetLastError = true)>]
extern int close(int fd)

[<DllImport(LibC)>]
extern nativeint __errno_location()

let EFD_NONBLOCK = 0o4000
let EFD_CLOEXEC = 0o2000000

/// Set the C errno of the calling thread (used to report errors from callbacks).
let setErrno (e: int) = Marshal.WriteInt32(__errno_location (), e)

let lastErrno () = Marshal.GetLastPInvokeError()

let strerror (e: int) =
    try (System.ComponentModel.Win32Exception e).Message with _ -> sprintf "errno %d" e

// ---- library resolution ----
let private candidateDirs () =
    [ match Environment.GetEnvironmentVariable "FAKEGPU_LIBVFIO_USER_DIR" with
      | null | "" -> ()
      | d -> yield d
      yield AppContext.BaseDirectory
      // running from the source tree: models/gpu/Vfu/bin/<cfg>/<tfm>/ -> models/gpu/native/prefix/lib
      yield Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../native/prefix/lib"))
      yield Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../native/prefix/lib")) ]

let mutable private resolverInstalled = false

let installResolver () =
    if not resolverInstalled then
        resolverInstalled <- true
        NativeLibrary.SetDllImportResolver(
            Assembly.GetExecutingAssembly(),
            DllImportResolver(fun name asm searchPath ->
                if name = Lib then
                    let found =
                        candidateDirs ()
                        |> List.tryPick (fun d ->
                            let p = Path.Combine(d, "libvfio-user.so.0")
                            match NativeLibrary.TryLoad p with
                            | true, h -> Some h
                            | _ -> None)
                    match found with
                    | Some h -> h
                    | None ->
                        match NativeLibrary.TryLoad("libvfio-user.so.0") with
                        | true, h -> h
                        | _ -> IntPtr.Zero
                elif name = LibC then
                    match NativeLibrary.TryLoad("libc.so.6") with
                    | true, h -> h
                    | _ -> IntPtr.Zero
                else IntPtr.Zero))
