/// Acceptance-test host support for a canonical POSIX root built with rbtc --external-heap.
module Host

open System.Runtime.InteropServices

[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type BindHeap = delegate of address: int64 * bytes: int64 -> int64

module private Native =
    [<Literal>]
    let ReadWrite = 0x3 // PROT_READ | PROT_WRITE

    [<Literal>]
    let PrivateAnonymous = 0x22 // MAP_PRIVATE | MAP_ANONYMOUS

    [<DllImport("libc", SetLastError = true)>]
    extern nativeint mmap(nativeint address, unativeint length, int protection, int flags, int fd, int64 offset)

    [<DllImport("libc", SetLastError = true)>]
    extern int munmap(nativeint address, unativeint length)

/// Bind demand-zero memory as the root's heap, or do nothing if its heap is in the image.
/// Call once, before any managed export. The caller holds the handle until the process exits;
/// the mapping is deliberately never released, so it outlives every caller and callback.
let bindHeap (handle: nativeint) : unit =
    match NativeLibrary.TryGetExport(handle, "rbt_bind_heap") with
    | false, _ -> ()
    | true, export ->
        let bind = Marshal.GetDelegateForFunctionPointer<BindHeap> export
        let bytes = bind.Invoke(0L, 0L)

        if bytes <= 0L || bytes % 4096L <> 0L then
            failwithf "rbt_bind_heap: invalid required size %d" bytes

        let length = unativeint bytes
        let address = Native.mmap (0n, length, Native.ReadWrite, Native.PrivateAnonymous, -1, 0L)

        if address = -1n then
            failwithf "rbt_bind_heap: mmap of %d bytes failed, errno %d" bytes (Marshal.GetLastPInvokeError())

        let status = bind.Invoke(int64 address, bytes)

        if status <> 0L then
            let cleanup =
                if Native.munmap (address, length) = 0 then
                    ""
                else
                    sprintf "; munmap failed, errno %d" (Marshal.GetLastPInvokeError())

            failwithf "rbt_bind_heap: binding %d bytes returned %d%s" bytes status cleanup
