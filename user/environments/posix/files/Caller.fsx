// Calls the built POSIX image through its public C ABI. Its PAL callbacks speak
// Vfs/1 over a real CapRpc connection to an in-memory provider on another thread.
// No file data touches the host file system.
// Run: bash test.sh OUT
#load "../../../../lib/storage/VfsScope.fs"
#load "../../../../services/storage/blob.fs"
#load "../../../../os/cap_rpc.fs"
#load "../../../../scripts/CapRpcPair.fs"
#load "../../../../services/storage/vfs_scope.fs"
#load "../../Host.fsx"

// The loaded modules stay qualified; bare Ok/Error are FSharp.Core's Result.
open System
open System.Collections.Concurrent
open System.IO
open System.Runtime.InteropServices
open System.Text
open System.Threading

let check label condition = if not condition then failwithf "FAIL [%s]" label

let EPERM = 1
let ENOENT = 2
let EBADF = 9
let ENOMEM = 12
let EFAULT = 14
let EBUSY = 16
let EEXIST = 17
let EINVAL = 22
let maxInt64 = uint64 Int64.MaxValue

// ------------------------------------------------------------- PAL client

/// RBT_PAL_VFS_CAP_DEFAULT, the only ticket with a connection behind it.
let vfsTicket = 3L
/// RBT_PAL_RPC_CHUNK_MAX
let chunkMax = 32768
/// sizeof(rbt_pal_tls_t) on x64. The self pointer is at offset 0.
let tlsSize = 408
/// offsetof(rbt_pal_tls_t, err)
let tlsErrno = 8n

/// get_errno and current_tls: both return an address in the calling thread's block.
[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type PalThread = delegate of nativeint -> nativeint
[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type PalOpen = delegate of nativeint * uint64 * nativeint * uint64 * uint32 -> int64
[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type PalTransfer = delegate of nativeint * uint64 * int64 * uint64 * nativeint * uint64 -> int64
[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type PalClose = delegate of nativeint * uint64 * int64 -> int

/// The errno rbt_pal.c reports for a reply that is not the expected result.
let replyErrno reply =
    match reply with
    | CapRpc.Error code when code = CapRpc.unknown -> ENOENT
    | CapRpc.Error code when code = CapRpc.badType -> EINVAL
    | CapRpc.Error code when code = CapRpc.exhausted -> ENOMEM
    | CapRpc.Error _ -> EPERM
    | _ -> EINVAL

/// A zeroed rbt_pal_tls_t with its self pointer set.
let allocTls () =
    let block = Marshal.AllocHGlobal tlsSize
    Marshal.Copy (Array.zeroCreate<byte> tlsSize, 0, block, tlsSize)
    Marshal.WriteIntPtr (block, block)
    block

/// An rbt_pal_backend_t with the thread and file slots filled in. It only marshals:
/// every file decision is the service's.
type Pal(connection: CapRpc.Value) =
    let slots = 24
    let table = Marshal.AllocHGlobal (slots * 8)
    let tls = new ThreadLocal<nativeint>(Func<nativeint>(allocTls), true)
    let faults = ConcurrentQueue<exn>()
    let opened = ResizeArray<int64>()
    let mutable onTransfer: (unit -> unit) option = None

    // The connection serves one thread at a time.
    let send ticket methodId argument =
        if ticket <> uint64 vfsTicket then CapRpc.Error CapRpc.unknown
        else lock faults (fun () -> CapRpc.invoke connection methodId argument)

    let fail (code: int) =
        Marshal.WriteInt32 (tls.Value + tlsErrno, code)
        -1L

    /// Exceptions must not unwind native frames. RaiseFaults rethrows them.
    let guarded user fallback body =
        try
            check "PAL user pointer" (user = table)
            body ()
        with error ->
            faults.Enqueue error
            fallback

    let validRange offset address length =
        offset <= maxInt64 && length <= maxInt64 && (length = 0UL || address <> 0n)

    /// Move `length` bytes in chunks, stopping early at a short one.
    let transfer (length: uint64) (step: int64 -> int -> Result<int64, int>) =
        match onTransfer with
        | Some action ->
            // Disarm first: a nested call that wrongly gets here must not recurse.
            onTransfer <- None
            action ()
        | None -> ()
        let rec next total =
            let want = min (int64 length - total) (int64 chunkMax)
            match step total (int want) with
            | Error code -> fail code
            | Ok moved when moved < 0L || moved > want -> fail EINVAL
            | Ok moved when moved = want && total + moved < int64 length -> next (total + moved)
            | Ok moved -> total + moved
        next 0L

    let getErrno = PalThread(fun user -> guarded user 0n (fun () -> tls.Value + tlsErrno))
    let currentTls = PalThread(fun user -> guarded user 0n (fun () -> tls.Value))

    let vfsOpen =
        PalOpen(fun user ticket path length rights ->
            guarded user -1L (fun () ->
                if length > uint64 chunkMax || not (validRange 0UL path length) then fail EINVAL
                else
                    let name = if length = 0UL then "" else Marshal.PtrToStringUTF8 (path, int length)
                    match send ticket 2 (CapRpc.Tuple [| CapRpc.Text name; CapRpc.Word (int64 rights) |]) with
                    | CapRpc.Word fd ->
                        opened.Add fd
                        fd
                    | reply -> fail (replyErrno reply)))

    let vfsRead =
        PalTransfer(fun user ticket fd offset target length ->
            guarded user -1L (fun () ->
                if not (validRange offset target length) then fail EINVAL
                elif length = 0UL then 0L
                else
                    transfer length (fun total want ->
                        let at = CapRpc.Word (int64 offset + total)
                        match send ticket 3 (CapRpc.Tuple [| CapRpc.Word fd; at; CapRpc.Word (int64 want) |]) with
                        | CapRpc.Bytes data when data.Length <= want ->
                            Marshal.Copy (data, 0, target + nativeint total, data.Length)
                            Ok (int64 data.Length)
                        | reply -> Error (replyErrno reply))))

    let vfsWrite =
        PalTransfer(fun user ticket fd offset source length ->
            guarded user -1L (fun () ->
                if not (validRange offset source length) then fail EINVAL
                else
                    transfer length (fun total want ->
                        let data = Array.zeroCreate<byte> want
                        if want > 0 then Marshal.Copy (source + nativeint total, data, 0, want)
                        let at = CapRpc.Word (int64 offset + total)
                        match send ticket 4 (CapRpc.Tuple [| CapRpc.Word fd; at; CapRpc.Bytes data |]) with
                        | CapRpc.Word written -> Ok written
                        | reply -> Error (replyErrno reply))))

    let vfsClose =
        PalClose(fun user ticket fd ->
            guarded user -1 (fun () ->
                match send ticket 6 (CapRpc.Word fd) with
                | CapRpc.Empty -> 0
                | reply -> int (fail (replyErrno reply))))

    let install slot (callback: Delegate) =
        Marshal.WriteIntPtr (table, slot * 8, Marshal.GetFunctionPointerForDelegate callback)

    do
        for slot in 0 .. slots - 1 do Marshal.WriteIntPtr (table, slot * 8, 0n)
        Marshal.WriteIntPtr (table, 0, table) // user
        install 1 getErrno
        install 2 currentTls
        install 14 vfsOpen
        install 15 vfsRead
        install 16 vfsWrite
        install 18 vfsClose

    member _.Backend = table
    /// The calling thread's rbt_pal_tls_t.
    member _.Tls = tls.Value
    /// Service descriptors in the order they were issued.
    member _.Opened = opened
    /// Runs once, inside the next read or write callback, before any data moves.
    member _.OnTransfer with get () = onTransfer and set action = onTransfer <- action
    /// Call the service behind the image's back, on the same connection.
    member _.Direct methodId argument = send (uint64 vfsTicket) methodId argument

    member _.RaiseFaults () =
        match faults.TryDequeue () with
        | true, error -> raise (Exception ("PAL callback failed: " + error.Message, error))
        | _ -> ()

    /// Only after the image is unloaded. Mentioning the callbacks here also roots them until then.
    member _.Release () =
        GC.KeepAlive getErrno
        GC.KeepAlive currentTls
        GC.KeepAlive vfsOpen
        GC.KeepAlive vfsRead
        GC.KeepAlive vfsWrite
        GC.KeepAlive vfsClose
        for block in tls.Values do Marshal.FreeHGlobal block
        tls.Dispose ()
        Marshal.FreeHGlobal table

// ------------------------------------------------------------------ image

[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type EnvStart = delegate of nativeint * int64 -> int64
[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type EnvPreopen = delegate of int64 * nativeint * int64 * int64 -> int64
[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type EnvSeal = delegate of unit -> int64
[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type LibcTransfer = delegate of int * nativeint * uint64 -> int64
[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type LibcClose = delegate of int -> int
[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type LibcErrno = delegate of unit -> nativeint

let out =
    match fsi.CommandLineArgs with
    | [| _; path |] when Path.IsPathRooted path -> path
    | _ -> failwith "usage: Caller.fsx OUT (absolute directory)"

let bind<'D> address = Marshal.GetDelegateForFunctionPointer<'D> address

// The root keeps the backend pointer, so it is unloaded last, just before the backend is
// freed. The facade is reopened once.
let rootName = "librbt_posix.so.1"
let root = NativeLibrary.Load (Path.Combine (out, rootName))
Host.bindHeap root
let hostLibc = NativeLibrary.Load "libc.so.6"
let facadeName = "libc.musl-x86_64.so.1"
let mapped (name: string) = (File.ReadAllText "/proc/self/maps").Contains ("/" + name)

type Libc =
    { Read: LibcTransfer
      Write: LibcTransfer
      Close: LibcClose
      Errno: LibcErrno }

/// The loaded facade, or 0. Set before binding, so a failed bind is still unloaded.
let mutable facade = 0n
/// Null whenever no facade is bound.
let mutable libc = Unchecked.defaultof<Libc>

let closeLibc () =
    let image = facade
    libc <- Unchecked.defaultof<Libc>
    facade <- 0n
    if image <> 0n then NativeLibrary.Free image
    check "facade is unmapped" (not (mapped facadeName))

let openLibc () =
    let image = NativeLibrary.Load (Path.Combine (out, facadeName))
    facade <- image
    /// Symbol lookup also searches dependencies, so rule out the host's own libc.
    let publicAddress name =
        let address = NativeLibrary.GetExport (image, name)
        check (name + " is not the host's") (address <> NativeLibrary.GetExport (hostLibc, name))
        address
    libc <-
        { Read = bind<LibcTransfer> (publicAddress "read")
          Write = bind<LibcTransfer> (publicAddress "write")
          Close = bind<LibcClose> (publicAddress "close")
          Errno = bind<LibcErrno> (publicAddress "__errno_location") }

openLibc ()

let envStart = bind<EnvStart> (NativeLibrary.GetExport (root, "rbt_env_start"))
let envPreopen = bind<EnvPreopen> (NativeLibrary.GetExport (root, "rbt_env_preopen"))
let envSeal = bind<EnvSeal> (NativeLibrary.GetExport (root, "rbt_env_seal"))

// ---------------------------------------------------------------- service

let granted label result =
    match result with
    | VfsScope.Ok value -> value
    | VfsScope.Err error -> failwithf "FAIL [%s]: %A" label error

/// One full chunk and three bytes more.
let quota = chunkMax + 3
let secret = Encoding.ASCII.GetBytes "outside the grant"

let owner =
    VfsScope.issueRootGrant (VfsScope.createMemProvider ()) 1L "" VfsScope.ReadWrite 1048576L 64
    |> granted "owner"

granted "mkdir" (VfsScope.mkdir owner "app")
granted "secret" (VfsScope.write owner "secret.txt" secret)
for name in [ "app/data.bin"; "app/stale.bin" ] do granted name (VfsScope.write owner name [||])

let child = granted "narrow" (VfsScope.narrow owner 2L "app" VfsScope.ReadWrite (int64 quota) 16)
let contents () = granted "owner read" (VfsScope.read owner "app/data.bin")

let connection, disconnect = CapRpcPair.openPair (VfsTransport.capRpcService child)
let pal = Pal connection

// ---------------------------------------------------------------- helpers

let guardSize = 64
let guard = Array.create guardSize 0xCCuy
/// What a target buffer holds before a read.
let blank size = Array.create size 0xA5uy

let bytesAt (address: nativeint) size =
    let copy = Array.zeroCreate<byte> size
    Marshal.Copy (address, copy, 0, size)
    copy

/// Run `body` on a native copy of `bytes` and check the guards around it.
let withNative (bytes: byte[]) (body: nativeint -> 'T) : 'T =
    let block = Marshal.AllocHGlobal (bytes.Length + 2 * guardSize)
    try
        let data = block + nativeint guardSize
        Marshal.Copy (guard, 0, block, guardSize)
        Marshal.Copy (bytes, 0, data, bytes.Length)
        Marshal.Copy (guard, 0, data + nativeint bytes.Length, guardSize)
        let result = body data
        check "guard before buffer" (bytesAt block guardSize = guard)
        check "guard after buffer" (bytesAt (data + nativeint bytes.Length) guardSize = guard)
        result
    finally
        Marshal.FreeHGlobal block

let errnoAddress () =
    let address = libc.Errno.Invoke ()
    pal.RaiseFaults ()
    check "errno address is in this thread's TLS block" (address = pal.Tls + tlsErrno)
    address

let readErrno () = Marshal.ReadInt32 (errnoAddress ())

/// Not an errno the image uses, so any change shows.
let untouched = 1234

/// The result of one native call and the errno it left.
let observe (operation: unit -> int64) =
    Marshal.WriteInt32 (errnoAddress (), untouched)
    let result = operation ()
    pal.RaiseFaults ()
    result, readErrno ()

let expect label expected operation =
    let actual = observe operation
    if actual <> expected then failwithf "FAIL [%s]: (result, errno) %A instead of %A" label actual expected

let succeeds label (result: int64) operation = expect label (result, untouched) operation
let fails label (errno: int) operation = expect label (-1L, errno) operation

let read fd buffer size () = libc.Read.Invoke (fd, buffer, size)
let write fd buffer size () = libc.Write.Invoke (fd, buffer, size)
let close fd () = int64 (libc.Close.Invoke fd)

let preopen (fd: int) (path: string) (rights: int) () =
    let name = Encoding.UTF8.GetBytes path
    withNative name (fun address -> envPreopen.Invoke (int64 fd, address, int64 name.Length, int64 rights))

/// Read into a larger buffer; everything past the result must stay as it was.
let reads label fd capacity (expected: byte[]) =
    withNative (blank capacity) (fun buffer ->
        succeeds label (int64 expected.Length) (read fd buffer (uint64 capacity))
        check (label + ": bytes") (bytesAt buffer capacity = Array.append expected (blank (capacity - expected.Length))))

let readFails label errno fd size =
    withNative (blank 16) (fun buffer ->
        fails label errno (read fd buffer size)
        check (label + ": buffer untouched") (bytesAt buffer 16 = blank 16))

let writes label fd (bytes: byte[]) count =
    withNative bytes (fun buffer ->
        succeeds label (int64 count) (write fd buffer (uint64 bytes.Length))
        check (label + ": source untouched") (bytesAt buffer bytes.Length = bytes))

let writeFails label errno fd (bytes: byte[]) size =
    let before = contents ()
    withNative bytes (fun buffer -> fails label errno (write fd buffer size))
    check (label + ": file untouched") (contents () = before)

let refusedDirectly label code reply =
    match reply with
    | CapRpc.Error actual when actual = code -> ()
    | other -> failwithf "FAIL [%s]: %A" label other

// ------------------------------------------------------------------ tests

let writer, reader, both, stale, closing, ungranted = 0, 1, 63, 2, 40, 62

/// Grant a local descriptor and return the service descriptor behind it.
let grantFile fd path rights =
    let issued = pal.Opened.Count
    succeeds (sprintf "preopen %d" fd) 0L (preopen fd path rights)
    check "one service descriptor" (pal.Opened.Count = issued + 1)
    let service = pal.Opened.[issued]
    check "service descriptor is not the local one" (service <> int64 fd)
    service

let rejectedSetup () =
    let issued = pal.Opened.Count
    fails "traversal" EINVAL (preopen ungranted "../secret.txt" 1)
    fails "absolute path" EINVAL (preopen ungranted "/data.bin" 1)
    fails "embedded NUL" EINVAL (preopen ungranted "data.bin\000x" 1)
    fails "missing file" ENOENT (preopen ungranted "missing.bin" 1)
    fails "empty path" EINVAL (preopen ungranted "" 1)
    fails "null path" EFAULT (fun () -> envPreopen.Invoke (int64 ungranted, 0n, 8L, 1L))
    fails "duplicate descriptor" EEXIST (preopen writer "data.bin" 1)
    for fd in [ -1; 64 ] do fails (sprintf "descriptor %d" fd) EBADF (preopen fd "data.bin" 1)
    for rights in [ 0; 4 ] do fails (sprintf "rights %d" rights) EINVAL (preopen ungranted "data.bin" rights)

    readFails "read before seal" EPERM reader 1UL
    writeFails "write before seal" EPERM writer [| 1uy |] 1UL
    fails "close before seal" EPERM (close reader)
    check "rejections open nothing" (pal.Opened.Count = issued)

let sealSetup () =
    succeeds "seal" 0L (fun () -> envSeal.Invoke ())
    let issued = pal.Opened.Count
    fails "second seal" EPERM (fun () -> envSeal.Invoke ())
    fails "preopen after seal" EPERM (preopen ungranted "data.bin" 1)
    check "sealed setup opens nothing" (pal.Opened.Count = issued)

let badArguments () =
    for fd in [ -1; ungranted; 64 ] do
        readFails (sprintf "read %d" fd) EBADF fd 1UL
        writeFails (sprintf "write %d" fd) EBADF fd [| 1uy |] 1UL
        fails (sprintf "close %d" fd) EBADF (close fd)
    for size in [ 0UL; 1UL ] do
        readFails "read a writer" EBADF writer size
        writeFails "write a reader" EBADF reader [| 1uy |] size
    for size in [ maxInt64 + 1UL; UInt64.MaxValue ] do
        readFails "oversized read" EINVAL reader size
        writeFails "oversized write" EINVAL writer [| 1uy |] size
    fails "null read" EFAULT (read reader 0n 1UL)
    fails "null write" EFAULT (write writer 0n 1UL)
    succeeds "empty null read" 0L (read reader 0n 0UL)
    succeeds "empty null write" 0L (write writer 0n 0UL)
    check "nothing written" (contents () = [||])

let partialTransfers () =
    let payload = Array.init (quota + 1) (fun i -> byte (i % 251))
    let tail count = Array.sub payload chunkMax count
    reads "empty file" reader 16 [||]
    writes "bounded write" writer payload chunkMax
    check "first chunk" (contents () = Array.sub payload 0 chunkMax)
    writeFails "over quota" ENOMEM writer (tail 4) 4UL
    writes "retry at the same offset" writer (tail 3) 3
    check "exact file" (contents () = Array.sub payload 0 quota)

    // The reader has its own cursor, still at the start.
    reads "bounded read" reader payload.Length (Array.sub payload 0 chunkMax)
    reads "rest" reader payload.Length (tail 3)
    reads "end of file" reader payload.Length [||]

    // One descriptor shares its cursor between reads and writes.
    writes "write and read descriptor" both [| 0xFEuy; 0xFFuy |] 2
    reads "read after own write" both 2 payload.[2..3]
    check "overwritten in place" (contents () = Array.append [| 0xFEuy; 0xFFuy |] payload.[2 .. quota - 1])

/// Descriptors live in the root, so they outlast the facade. `both` is at offset 4.
let reopenFacade () =
    check "facade is mapped" (mapped facadeName)
    closeLibc ()
    openLibc ()
    reads "cursor after reopening" both 2 (contents ()).[4..5]

/// Calls made from inside a transfer on the same descriptor. `both` is at offset 6.
let nestedCalls () =
    let before = contents ()
    let fresh = [| 0xF0uy; 0xF1uy; 0xF2uy |]
    let during nested outer =
        pal.OnTransfer <-
            Some (fun () ->
                withNative (blank 2) (fun buffer ->
                    fails "nested transfer" EBUSY (nested both buffer 2UL)
                    check "nested buffer untouched" (bytesAt buffer 2 = blank 2))
                fails "nested close" EBUSY (close both))
        outer ()
        check "nested calls ran" pal.OnTransfer.IsNone
    // The outer calls must also restore the errno that the nested ones set.
    during read (fun () -> writes "write around nested calls" both fresh fresh.Length)
    during write (fun () -> reads "read around nested calls" both 4 before.[9..12])
    reads "cursor after nested calls" both 2 before.[13..14]
    check "only the outer write landed" (contents () = Array.concat [ before.[..5]; fresh; before.[9..] ])

/// One thread fails inside the image, the other in the service.
let errnoPerThread () =
    use barrier = new Barrier 2
    let meet () = check "threads meet" (barrier.SignalAndWait 30000)
    let failures = ConcurrentQueue<exn>()
    let addresses = Array.zeroCreate<nativeint> 2
    let worker index errno operation =
        let body () =
            try
                addresses.[index] <- errnoAddress ()
                meet ()
                withNative [| 1uy |] (fun buffer -> fails "error on a thread" errno (operation buffer))
                meet ()
                check "errno survives the other thread's error" (readErrno () = errno)
            with error -> failures.Enqueue error
        Thread (ThreadStart body, IsBackground = true)

    Marshal.WriteInt32 (errnoAddress (), untouched)
    let threads =
        [ worker 0 EBADF (fun buffer -> read ungranted buffer 1UL)
          worker 1 ENOMEM (fun buffer -> write writer buffer 1UL) ]
    for thread in threads do thread.Start ()
    for thread in threads do
        // Cleanup would free memory that a stuck native call still uses.
        if not (thread.Join 120000) then
            eprintfn "FAIL [errno per thread]: a thread is stuck"
            exit 1
    if not failures.IsEmpty then raise (AggregateException failures)
    check "main thread's errno untouched" (readErrno () = untouched)
    let distinct = Array.distinct (Array.append addresses [| errnoAddress () |])
    check "one errno per thread" (distinct.Length = 3)

let staleDescriptors staleService closingService =
    match pal.Direct 6 (CapRpc.Word staleService) with
    | CapRpc.Empty -> ()
    | other -> failwithf "FAIL [close behind the image]: %A" other
    readFails "read a stale service descriptor" EBADF stale 1UL
    fails "close a stale service descriptor" EBADF (close stale)

    succeeds "close" 0L (close closing)
    refusedDirectly "the service closed it too" CapRpc.unknown (pal.Direct 6 (CapRpc.Word closingService))
    writeFails "write after close" EBADF closing [| 1uy |] 1UL
    fails "second close" EBADF (close closing)

let revocation () =
    VfsScope.revoke child
    readFails "revoked read" EPERM reader 1UL
    writeFails "revoked write" EPERM writer [| 1uy |] 1UL
    for fd in [ reader; writer; both ] do
        fails (sprintf "revoked close %d" fd) EPERM (close fd)
        fails (sprintf "close %d again" fd) EBADF (close fd)
    readFails "read after revoked close" EBADF reader 1UL

let run () =
    check "start without a backend" (envStart.Invoke (0n, vfsTicket) = -1L)
    check "start" (envStart.Invoke (pal.Backend, vfsTicket) = 0L)
    check "second start" (envStart.Invoke (pal.Backend, vfsTicket) = -1L)

    let writerService = grantFile writer "data.bin" 2
    let readerService = grantFile reader "data.bin" 1
    rejectedSetup ()
    grantFile both "data.bin" 3 |> ignore
    let staleService = grantFile stale "stale.bin" 1
    let closingService = grantFile closing "new.bin" 2
    check "write access creates the file" ((granted "stat" (VfsScope.stat owner "app/new.bin")).Size = 0L)
    sealSetup ()

    // The service holds each descriptor to the rights it was opened with.
    let zero = CapRpc.Word 0L
    pal.Direct 3 (CapRpc.Tuple [| CapRpc.Word writerService; zero; CapRpc.Word 1L |])
    |> refusedDirectly "service read of a writer" CapRpc.denied
    pal.Direct 4 (CapRpc.Tuple [| CapRpc.Word readerService; zero; CapRpc.Bytes [| 1uy |] |])
    |> refusedDirectly "service write of a reader" CapRpc.denied

    badArguments ()
    partialTransfers ()
    reopenFacade ()
    nestedCalls ()
    errnoPerThread ()
    staleDescriptors staleService closingService
    revocation ()
    check "outside the grant" (granted "secret" (VfsScope.read owner "secret.txt") = secret)

try run ()
finally
    // Every worker has been joined. If an unload fails, the backend is deliberately leaked.
    closeLibc ()
    NativeLibrary.Free root
    check "root is unmapped" (not (mapped rootName))
    disconnect ()
    pal.Release ()
printfn "POSIX files: PASS"
