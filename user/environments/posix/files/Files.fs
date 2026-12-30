/// Preopened POSIX file descriptors over the attached Vfs/1 capability.
///
/// Authority: trusted setup names every file through rbt_env_preopen, then calls
/// rbt_env_seal. From then on the set of descriptors can only shrink. Callers see
/// local descriptors 0..63 and never supply or receive a service descriptor.
/// Neither bootstrap entry point is a public library export.
///
/// The compiler runtime serializes managed code but releases that lock during every
/// foreign call, including errnoAddress and each PAL operation. Other threads and
/// nested calls can then enter. So each entry point fetches errno before it checks
/// any state, and takes its lease with no foreign call in between. A conflicting
/// call fails with EBUSY; it never waits.
///
/// Pointer checks reject only null, negative and overflowing ranges; the caller
/// keeps the range mapped and accessible for the call. No pointer is retained.
module PosixFiles

open System.Runtime.InteropServices

[<Literal>]
let private EPERM = 1
[<Literal>]
let private ENOENT = 2
[<Literal>]
let private EIO = 5
[<Literal>]
let private EBADF = 9
[<Literal>]
let private EFAULT = 14
[<Literal>]
let private EBUSY = 16
[<Literal>]
let private EEXIST = 17
[<Literal>]
let private EINVAL = 22
[<Literal>]
let private EOVERFLOW = 75
/// PAL-only code for a revoked capability; not a POSIX errno.
[<Literal>]
let private PalRevoked = 130

[<Literal>]
let private RightRead = 1L
[<Literal>]
let private RightWrite = 2L

/// Matches the Vfs/1 limit on open descriptors.
[<Literal>]
let private Capacity = 64
/// RBT_PAL_RPC_CHUNK_MAX: the longest path, and the most one PAL request moves.
[<Literal>]
let private ChunkMax = 32768L
[<Literal>]
let private MaxInt64 = 9223372036854775807L

/// Service descriptor per local descriptor; 0 marks a closed one. rights and
/// offsets are meaningful only while the matching entry is nonzero.
let private serviceFds : int64[] = Array.zeroCreate Capacity
let private rights : int64[] = Array.zeroCreate Capacity
let private offsets : int64[] = Array.zeroCreate Capacity
/// 1 while a read or write on the local descriptor is inside the PAL, else 0.
let private inFlight : int64[] = Array.zeroCreate Capacity
/// True while a preopen is inside the PAL.
let mutable private isPreopening = false
let mutable private isSealed = false

let private isOpen (fd: int) : bool =
    fd >= 0 && fd < Capacity && serviceFds.[fd] <> 0L

/// True if [address, address + length) is non-null and does not overflow int64.
/// Requires length >= 0.
let private validRange (address: int64) (length: int64) : bool =
    address > 0L && address <= MaxInt64 - length

/// Stores code in the caller's errno and returns -1.
let private fail (errno: int64) (code: int) : int64 =
    EnvironmentRuntime.ptrWrite32 errno code
    -1L

/// Clears errno before a PAL call, so that a failure which reports no code can
/// be told apart from a stale value. Returns the value to restore on success.
let private clearErrno (errno: int64) : int =
    let saved = EnvironmentRuntime.ptrRead32 errno
    EnvironmentRuntime.ptrWrite32 errno 0
    saved

/// POSIX code for a PAL call that did not succeed. Only -1 is a reported
/// failure; any other result reaching here is malformed.
let private palError (errno: int64) (result: int64) : int =
    let code = EnvironmentRuntime.ptrRead32 errno
    if result <> -1L || code <= 0 then EIO
    elif code = PalRevoked then EPERM
    else code

/// As palError, for an issued descriptor: there ENOENT means that the service no
/// longer knows the descriptor.
let private descriptorError (errno: int64) (result: int64) : int =
    let code = palError errno result
    if code = ENOENT then EBADF else code

/// One bounded transfer at the descriptor's cursor, directly on caller memory.
/// A larger request completes partially, so an error never hides earlier progress.
/// The descriptor is leased across the PAL call, which keeps it open and its cursor fixed.
let private transfer (fd: int) (buf: int64) (count: int64) (right: int64) : int64 =
    let errno = EnvironmentRuntime.errnoAddress ()
    if errno = 0L then -1L
    elif not isSealed then fail errno EPERM
    elif not (isOpen fd) || (rights.[fd] &&& right) = 0L then fail errno EBADF
    elif inFlight.[fd] <> 0L then fail errno EBUSY
    // A size_t above SSIZE_MAX arrives as a negative int64.
    elif count < 0L then fail errno EINVAL
    elif count = 0L then 0L
    elif not (validRange buf count) then fail errno EFAULT
    else
        let chunk = if count > ChunkMax then ChunkMax else count
        let offset = offsets.[fd]
        if offset > MaxInt64 - chunk then fail errno EOVERFLOW
        else
            let serviceFd = serviceFds.[fd]
            inFlight.[fd] <- 1L
            let saved = clearErrno errno
            let moved =
                if right = RightRead then EnvironmentRuntime.vfsRead serviceFd offset buf chunk
                else EnvironmentRuntime.vfsWrite serviceFd offset buf chunk
            inFlight.[fd] <- 0L
            if moved < 0L then fail errno (descriptorError errno moved)
            // Zero is end of file for a read, but no valid result for a write.
            elif moved > chunk || (moved = 0L && right = RightWrite) then fail errno EIO
            else
                EnvironmentRuntime.ptrWrite32 errno saved
                offsets.[fd] <- offset + moved
                moved

// ---- Trusted bootstrap ----

/// Opens path with rights 1 (read), 2 (write) or 3 (both) as localFd.
/// Returns 0, or -1 with errno set. Only one preopen may be in progress.
[<UnmanagedCallersOnly(EntryPoint = "rbt_env_preopen")>]
let preopen (localFd: int64) (path: int64) (length: int64) (requested: int64) : int64 =
    let errno = EnvironmentRuntime.errnoAddress ()
    if errno = 0L then -1L
    elif isSealed then fail errno EPERM
    elif isPreopening then fail errno EBUSY
    elif localFd < 0L || localFd >= int64 Capacity then fail errno EBADF
    elif serviceFds.[int localFd] <> 0L then fail errno EEXIST
    elif requested < RightRead || requested > (RightRead ||| RightWrite) then fail errno EINVAL
    elif length <= 0L || length > ChunkMax then fail errno EINVAL
    elif not (validRange path length) then fail errno EFAULT
    else
        isPreopening <- true
        let saved = clearErrno errno
        let serviceFd = EnvironmentRuntime.vfsOpen path length requested
        isPreopening <- false
        if serviceFd <= 0L then fail errno (palError errno serviceFd)
        else
            EnvironmentRuntime.ptrWrite32 errno saved
            let fd = int localFd
            rights.[fd] <- requested
            offsets.[fd] <- 0L
            serviceFds.[fd] <- serviceFd
            0L

/// Ends setup permanently and enables the public entry points. Refused while a
/// preopen is in progress, so no descriptor can appear after the seal.
[<UnmanagedCallersOnly(EntryPoint = "rbt_env_seal")>]
let seal () : int64 =
    let errno = EnvironmentRuntime.errnoAddress ()
    if errno = 0L then -1L
    elif isSealed then fail errno EPERM
    elif isPreopening then fail errno EBUSY
    else
        isSealed <- true
        0L

// ---- Public library ----

[<UnmanagedCallersOnly(EntryPoint = "rbt_posix_read")>]
let read (fd: int) (buf: int64) (count: int64) : int64 = transfer fd buf count RightRead

[<UnmanagedCallersOnly(EntryPoint = "rbt_posix_write")>]
let write (fd: int) (buf: int64) (count: int64) : int64 = transfer fd buf count RightWrite

/// Fails with EBUSY, leaving the descriptor open, while a read or write is in flight.
/// Otherwise the local descriptor is gone before the PAL call, even if the service
/// then reports an error.
[<UnmanagedCallersOnly(EntryPoint = "rbt_posix_close")>]
let close (fd: int) : int =
    let errno = EnvironmentRuntime.errnoAddress ()
    if errno = 0L then -1
    elif not isSealed then int (fail errno EPERM)
    elif not (isOpen fd) then int (fail errno EBADF)
    elif inFlight.[fd] <> 0L then int (fail errno EBUSY)
    else
        let serviceFd = serviceFds.[fd]
        serviceFds.[fd] <- 0L
        let saved = clearErrno errno
        let result = EnvironmentRuntime.vfsClose serviceFd
        if result <> 0L then int (fail errno (descriptorError errno result))
        else
            EnvironmentRuntime.ptrWrite32 errno saved
            0

/// Address of the calling thread's PAL errno, or 0 if the thread is detached.
[<UnmanagedCallersOnly(EntryPoint = "rbt_posix_errno_location")>]
let errnoLocation () : int64 = EnvironmentRuntime.errnoAddress ()
