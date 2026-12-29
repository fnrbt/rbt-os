module NtFileNativeTest

// One path through the NT file service on real CowFs, compiled by rbtc:
//   RBTC_RUN_HEAP_MB=128 "${RBTC:-$(tools/build/b path rbtc)}" --run \
//     --define HOST_TEST --define RBT --entry main \
//     lib/storage/{BlockClient,VfsScope,block_tree,CowFs}.fs \
//     user/nt/{NtFileNames,NtFileService,nt_file_native_test}.fs
// Prints "result 42", or the number of the first failed check. Later checks
// still run after a failure, on whatever handles they have.

[<Literal>]
let private Blocks = 1024
[<Literal>]
let private BlockBytes = 4096

// NTSTATUS
[<Literal>]
let private Success = 0u
[<Literal>]
let private NoMoreFiles = 0x80000006u
[<Literal>]
let private InvalidHandle = 0xC0000008u
[<Literal>]
let private EndOfFile = 0xC0000011u
[<Literal>]
let private AccessDenied = 0xC0000022u
[<Literal>]
let private NameInvalid = 0xC0000033u
[<Literal>]
let private NameNotFound = 0xC0000034u
[<Literal>]
let private NameCollision = 0xC0000035u
[<Literal>]
let private PathNotFound = 0xC000003Au
[<Literal>]
let private SharingViolation = 0xC0000043u
[<Literal>]
let private Pending = 0x103u
[<Literal>]
let private BreakInProgress = 0x108u
[<Literal>]
let private LockConflict = 0xC0000054u
[<Literal>]
let private LockNotGranted = 0xC0000055u
[<Literal>]
let private RangeNotLocked = 0xC000007Eu
[<Literal>]
let private Cancelled = 0xC0000120u
[<Literal>]
let private NotFound = 0xC0000225u
[<Literal>]
let private UserMappedFile = 0xC0000243u
[<Literal>]
let private NotAReparsePoint = 0xC0000275u

// FILE_ALL_ACCESS, FILE_GENERIC_READ, then read, write and DELETE.
[<Literal>]
let private AllAccess = 0x001F01FFu
[<Literal>]
let private ReadAccess = 0x00120089u
[<Literal>]
let private EditAccess = 0x0013019Fu
// FILE_WRITE_DATA | SYNCHRONIZE, as the I/O manager opens a rename target.
[<Literal>]
let private TargetAccess = 0x00100002u

[<Literal>]
let private ShareAll = 7u
[<Literal>]
let private OpenExisting = 1u
[<Literal>]
let private CreateNew = 2u
// FILE_SYNCHRONOUS_IO_NONALERT with FILE_DIRECTORY_FILE or FILE_NON_DIRECTORY_FILE.
[<Literal>]
let private DirectoryOption = 0x21u
[<Literal>]
let private FileOption = 0x60u

let private memoryDevice (blocks: byte[][]) : BlockClient.Device =
    { Capacity = int64 Blocks
      BlockSize = BlockBytes
      Writable = true
      IsLive = fun () -> true
      Read = fun index data ->
        if index < 0L || index >= int64 Blocks then Error BlockClient.OutOfBounds
        elif data.Length <> BlockBytes then Error BlockClient.InvalidArg
        else
            Array.blit blocks.[int index] 0 data 0 BlockBytes
            Ok ()
      Write = fun index data ->
        if index < 0L || index >= int64 Blocks then Error BlockClient.OutOfBounds
        elif data.Length <> BlockBytes then Error BlockClient.InvalidArg
        else
            Array.blit data 0 blocks.[int index] 0 BlockBytes
            Ok ()
      Flush = fun () -> Ok () }

/// Counted UTF-16LE without a terminator. Each ~ stands for the given code unit,
/// so the test does not depend on how the compiler stores non-ASCII literals.
let private wide (text: string) (accent: int) : byte[] =
    let name = Array.zeroCreate<byte> (2 * text.Length)
    for i = 0 to text.Length - 1 do
        let c = if int text.[i] = 126 then accent else int text.[i]
        name.[2 * i] <- byte (c &&& 255)
        name.[2 * i + 1] <- byte (c >>> 8)
    name

// e with acute: these two match only if folding goes beyond ASCII.
let private lower (text: string) : byte[] = wide text 0xE9
let private upper (text: string) : byte[] = wide text 0xC9

/// Record the first failure only.
let private check (failed: int64[]) (code: int64) (passed: bool) : unit =
    if failed.[0] = 0L && not passed then failed.[0] <- code

let private openName (client: NtFileService.Client) (name: byte[]) (access: uint32) (share: uint32)
                     (disposition: uint32) (options: uint32) : NtFileService.Reply =
    let blank = NtFileService.request 1
    let request: NtFileService.Request =
        { blank with
            Name = name; Access = access; Share = share
            Disposition = disposition; Options = options }
    NtFileService.dispatch client request

/// SL_OPEN_TARGET_DIRECTORY: opens the parent and reports whether the leaf exists.
let private openTarget (client: NtFileService.Client) (name: byte[]) : NtFileService.Reply =
    let blank = NtFileService.request 1
    let request: NtFileService.Request =
        { blank with
            Name = name; Access = TargetAccess; Share = 3u
            Disposition = OpenExisting; Options = 0x4000u; Flag = true }
    NtFileService.dispatch client request

/// An operation which needs only a handle.
let private onHandle (client: NtFileService.Client) (op: int) (handle: uint64) : NtFileService.Reply =
    let blank = NtFileService.request op
    let request: NtFileService.Request = { blank with Handle = handle }
    NtFileService.dispatch client request

let private readAt (client: NtFileService.Client) (handle: uint64) (offset: uint64) (length: int)
                   : NtFileService.Reply =
    let blank = NtFileService.request 3
    let request: NtFileService.Request =
        { blank with Handle = handle; Offset = offset; Length = length }
    NtFileService.dispatch client request

let private writeAt (client: NtFileService.Client) (handle: uint64) (offset: uint64) (data: byte[])
                    : NtFileService.Reply =
    let blank = NtFileService.request 4
    let request: NtFileService.Request =
        { blank with Handle = handle; Offset = offset; Data = data }
    NtFileService.dispatch client request

let private rename (client: NtFileService.Client) (handle: uint64) (directory: uint64) (name: byte[])
                   : NtFileService.Reply =
    let blank = NtFileService.request 9
    let request: NtFileService.Request =
        { blank with Handle = handle; Related = directory; Name = name }
    NtFileService.dispatch client request

let private entryAt (client: NtFileService.Client) (directory: uint64) (index: uint64) : NtFileService.Reply =
    let blank = NtFileService.request 11
    let request: NtFileService.Request =
        { blank with Handle = directory; Offset = index }
    NtFileService.dispatch client request

// The file is 5003 bytes: a hole across a block boundary, then 7 8 9.
let private holdsTail (reply: NtFileService.Reply) : bool =
    reply.Status = Success && reply.Information = 5u && reply.Data.Length = 5 &&
    reply.Data.[0] = 0uy && reply.Data.[1] = 0uy &&
    reply.Data.[2] = 7uy && reply.Data.[3] = 8uy && reply.Data.[4] = 9uy

/// A third holder, confined to reading one directory.
let private checkScope (failed: int64[]) (volume: NtFileService.Volume) (foreign: uint64) (id: uint64) : unit =
    let live = [| true |]
    match NtFileService.grant volume 3UL 1UL (fun () -> live.[0]) (upper "CAF~") ReadAccess with
    | Error _ -> check failed 20L false
    | Ok reader ->
        // The reader has no handles yet, so another client's handle means nothing.
        check failed 21L ((onHandle reader 2 foreign).Status = InvalidHandle)
        let inside = openName reader (lower "\\old.bin") ReadAccess ShareAll OpenExisting FileOption
        check failed 22L (inside.Status = Success && inside.Id = id)
        let write = openName reader (lower "old.bin") EditAccess ShareAll OpenExisting FileOption
        check failed 23L (write.Status = AccessDenied)
        let outside = openName reader (lower "\\Caf~\\Old.bin") ReadAccess ShareAll OpenExisting FileOption
        check failed 24L (outside.Status = PathNotFound)
        let parent = openName reader (lower "..") ReadAccess ShareAll OpenExisting DirectoryOption
        check failed 25L (parent.Status = NameInvalid)
        live.[0] <- false
        check failed 26L ((readAt reader inside.Handle 0UL 1).Status <> Success)
        NtFileService.revoke reader

/// The operations from 19 on. span is their length, which travels in Creation.
/// Only notify and set sparse are given the flag.
let private control (client: NtFileService.Client) (op: int) (handle: uint64) (access: uint32)
                    (options: uint32) (offset: uint64) (span: uint64) : NtFileService.Reply =
    let blank = NtFileService.request op
    let request: NtFileService.Request =
        { blank with
            Handle = handle; Access = access; Options = options; Offset = offset
            Creation = span; Length = 4096; Flag = (op = 21 || op = 29) }
    NtFileService.dispatch client request

/// Poll (24) or cancel (25) an earlier request.
let private follow (client: NtFileService.Client) (op: int) (handle: uint64) (ticket: uint64) : NtFileService.Reply =
    let blank = NtFileService.request op
    let request: NtFileService.Request = { blank with Handle = handle; Related = ticket }
    NtFileService.dispatch client request

/// FILE_TRAVERSE and FILE_EXECUTE are one bit. A traversable grant to read adds it
/// for directories only.
let private checkTraverse (failed: int64[]) (volume: NtFileService.Volume) : unit =
    match NtFileService.grantTraversable volume 4UL 1UL (fun () -> true) (lower "") ReadAccess,
          NtFileService.grant volume 5UL 1UL (fun () -> true) (lower "") ReadAccess with
    | Ok walker, Ok plain ->
        // FILE_EXECUTE | SYNCHRONIZE
        let execute = 0x00100020u
        let dir = openName walker (lower "Caf~") execute ShareAll OpenExisting DirectoryOption
        check failed 142L (dir.Status = Success)
        let file = openName walker (lower "Caf~\\Old.bin") execute ShareAll OpenExisting FileOption
        check failed 143L (file.Status = AccessDenied)
        let refused = openName plain (lower "Caf~") execute ShareAll OpenExisting DirectoryOption
        check failed 144L (refused.Status = AccessDenied)
        // MAXIMUM_ALLOWED
        let most = openName walker (lower "Caf~\\Old.bin") 0x02000000u ShareAll OpenExisting FileOption
        check failed 145L (most.Status = Success)
        check failed 146L ((control walker 40 most.Handle 2u 0u 0UL 0UL).Status = AccessDenied)
        check failed 147L ((control walker 14 most.Handle 0x20u 0u 0UL 0UL).Status = AccessDenied)
        NtFileService.revoke walker
        NtFileService.revoke plain
    | _ -> check failed 141L false

/// A little-endian u64 of a reply.
let private long (data: byte[]) (at: int) : uint64 =
    let mutable n = 0UL
    for i = 7 downto 0 do n <- (n <<< 8) ||| uint64 data.[at + i]
    n

let private withData (client: NtFileService.Client) (op: int) (handle: uint64) (access: uint32)
                     (data: byte[]) : NtFileService.Reply =
    let blank = NtFileService.request op
    let request: NtFileService.Request =
        { blank with Handle = handle; Access = access; Data = data }
    NtFileService.dispatch client request

let private isPending (reply: NtFileService.Reply) : bool = reply.Status = Pending && reply.Id <> 0UL
let private isError (reply: NtFileService.Reply) : bool = reply.Status >= 0xC0000000u

let private checkLocks (failed: int64[]) (a: NtFileService.Client) (b: NtFileService.Client)
                       (mine: uint64) (other: uint64) : unit =
    // Exclusive under key 0, beyond 4 GiB, so that truncated offsets show.
    let far = 0x100000000UL
    check failed 71L ((control a 19 mine 0u 3u far 8UL).Status = Success)
    check failed 72L ((control b 19 other 0u 1u (far + 7UL) 1UL).Status = LockNotGranted)
    check failed 73L ((control b 19 other 0u 3u 0UL 8UL).Status = Success)
    check failed 74L ((readAt a mine 0UL 1).Status = LockConflict)
    check failed 75L ((control b 20 other 0u 0u 0UL 8UL).Status = Success)
    let waiter = control b 19 other 0u 2u far 8UL
    check failed 76L (isPending waiter && (follow b 24 other waiter.Id).Status = Pending)
    check failed 77L ((control a 20 mine 0u 0u far 8UL).Status = Success)
    // Too late to cancel, which leaves the result to be polled.
    check failed 133L ((follow b 25 other waiter.Id).Status = NotFound)
    check failed 78L ((follow b 24 other waiter.Id).Status = Success)
    check failed 79L (isError (follow b 24 other waiter.Id))
    check failed 80L ((control a 19 mine 0u 1u far 8UL).Status = LockNotGranted)
    // The cancel succeeds, and the next poll gives STATUS_CANCELLED.
    let quitter = control a 19 mine 0u 2u far 8UL
    check failed 134L (isPending quitter && (follow a 25 mine quitter.Id).Status = Success)
    check failed 81L ((follow a 24 mine quitter.Id).Status = Cancelled)
    check failed 82L ((control b 20 other 0u 0u far 8UL).Status = Success)
    check failed 83L ((control b 20 other 0u 0u far 8UL).Status = RangeNotLocked)

/// Expects Sem to be empty, and leaves it so.
let private checkNotify (failed: int64[]) (a: NtFileService.Client) (b: NtFileService.Client) : unit =
    let dir = openName a (lower "Sem") ReadAccess ShareAll OpenExisting DirectoryOption
    // FILE_NOTIFY_CHANGE_FILE_NAME
    let watch = control a 21 dir.Handle 1u 0u 0UL 0UL
    check failed 85L (isPending watch && (follow a 24 dir.Handle watch.Id).Status = Pending)
    let made = openName b (lower "Sem\\n") AllAccess ShareAll CreateNew FileOption
    let told = follow a 24 dir.Handle watch.Id
    // One record: no next, FILE_ACTION_ADDED, two bytes of name.
    check failed 86L (told.Status = Success && told.Data.Length >= 14 && int told.Information = told.Data.Length)
    if told.Data.Length >= 14 then
        check failed 87L (told.Data.[0] = 0uy && told.Data.[4] = 1uy && told.Data.[8] = 2uy
                          && told.Data.[12] = 110uy && told.Data.[13] = 0uy)
    let blank = NtFileService.request 8
    let doom: NtFileService.Request = { blank with Handle = made.Handle; Flag = true }
    check failed 88L ((NtFileService.dispatch b doom).Status = Success)
    // A link about to go no longer counts.
    let doomed = onHandle b 2 made.Handle
    check failed 148L (doomed.Pending && doomed.Links = 0u)
    check failed 89L ((onHandle b 13 made.Handle).Status = Success && (onHandle a 13 dir.Handle).Status = Success)

let private checkOplock (failed: int64[]) (a: NtFileService.Client) (b: NtFileService.Client) (name: byte[]) : unit =
    let holder = openName a name EditAccess ShareAll OpenExisting FileOption
    let batch = control a 22 holder.Handle 3u 0u 0UL 0UL
    check failed 91L (holder.Status = Success && isPending batch)
    check failed 92L ((openName b name ReadAccess ShareAll OpenExisting FileOption).Status = BreakInProgress)
    // FILE_OPLOCK_BROKEN_TO_LEVEL_2
    let broken = follow a 24 holder.Handle batch.Id
    check failed 93L (broken.Status = Success && broken.Information = 7u)
    check failed 94L ((openName b name ReadAccess ShareAll OpenExisting FileOption).Status = BreakInProgress)
    // Options 0 keeps level 2 under a new ticket; 3 means nothing.
    check failed 135L (isError (control a 23 holder.Handle 0u 3u 0UL 0UL))
    let kept = control a 23 holder.Handle 0u 0u 0UL 0UL
    check failed 95L (isPending kept && kept.Id <> batch.Id && (follow a 24 holder.Handle kept.Id).Status = Pending)
    let entered = openName b name ReadAccess ShareAll OpenExisting FileOption
    check failed 96L (entered.Status = Success)
    check failed 97L ((onHandle b 13 entered.Handle).Status = Success && (onHandle a 13 holder.Handle).Status = Success)
    // Options 1 releases at once, and 2 only when the holder has closed.
    let again = openName a name EditAccess ShareAll OpenExisting FileOption
    for options = 1 to 2 do
        check failed 136L (isPending (control a 22 again.Handle 3u 0u 0UL 0UL))
        check failed 137L ((openName b name ReadAccess ShareAll OpenExisting FileOption).Status = BreakInProgress)
        check failed 138L ((control a 23 again.Handle 0u (uint32 options) 0UL 0UL).Status = Success)
        if options = 2 then
            check failed 139L ((openName b name ReadAccess ShareAll OpenExisting FileOption).Status = BreakInProgress)
            check failed 98L ((onHandle a 13 again.Handle).Status = Success)
        let next = openName b name ReadAccess ShareAll OpenExisting FileOption
        check failed 99L (next.Status = Success && (onHandle b 13 next.Handle).Status = Success)

/// REPARSE_DATA_BUFFER of a mount point, with the same name twice.
let private junction (target: byte[]) : byte[] =
    let n = target.Length
    let data = Array.zeroCreate<byte> (20 + 2 * n)
    let put (at: int) (value: int) : unit =
        data.[at] <- byte (value &&& 255)
        data.[at + 1] <- byte (value >>> 8)
    put 0 3
    put 2 0xA000
    put 4 (12 + 2 * n)
    put 10 n
    put 12 (n + 2)
    put 14 n
    Array.blit target 0 data 16 n
    Array.blit target 0 data (18 + n) n
    data

let private checkReparse (failed: int64[]) (a: NtFileService.Client) (id: uint64) : unit =
    let link = openName a (lower "Link") AllAccess ShareAll CreateNew DirectoryOption
    let data = junction (lower "\\Caf~")
    let torn = Array.sub data 0 (data.Length - 4)
    check failed 101L (isError (withData a 26 link.Handle 0u torn))
    check failed 102L ((withData a 26 link.Handle 0u data).Status = Success)
    let stored = control a 27 link.Handle 0u 0u 0UL 0UL
    check failed 103L (stored.Status = Success && NtFileNames.same stored.Data data)
    let through = openName a (upper "\\LINK\\new.txt") ReadAccess ShareAll OpenExisting FileOption
    check failed 104L (through.Status = Success && through.Id = id)
    check failed 105L ((onHandle a 13 through.Handle).Status = Success)
    // FILE_OPEN_REPARSE_POINT
    let itself = openName a (lower "Link") ReadAccess ShareAll OpenExisting (DirectoryOption ||| 0x200000u)
    check failed 106L (itself.Status = Success && itself.Id = link.Id && (itself.Attributes &&& 0x400u) <> 0u)
    check failed 107L ((onHandle a 13 itself.Handle).Status = Success)
    // Its tag and an empty body delete it.
    let header = Array.zeroCreate<byte> 8
    Array.blit data 0 header 0 4
    check failed 108L ((withData a 28 link.Handle 0u header).Status = Success)
    check failed 109L ((control a 27 link.Handle 0u 0u 0UL 0UL).Status = NotAReparsePoint)
    // A cycle ends in an error, not in a hang.
    check failed 110L (isError (withData a 26 link.Handle 0u (junction (lower "\\Link")))
                       || isError (openName a (lower "Link\\x") ReadAccess ShareAll OpenExisting FileOption))
    check failed 111L ((onHandle a 13 link.Handle).Status = Success)

/// The file has two bytes, and keeps them.
let private checkAllocation (failed: int64[]) (a: NtFileService.Client) (mine: uint64) : unit =
    let holds (allocation: uint64) : bool =
        let found = onHandle a 2 mine
        found.Status = Success && found.Size = 2UL && found.Allocation = allocation
    check failed 149L (holds 4096UL)
    check failed 150L ((control a 32 mine 0u 0u 65535UL 0UL).Status = Success && holds 65536UL)
    // More than the volume has, and more than a signed size can tell.
    check failed 151L (isError (control a 32 mine 0u 0u 0x10000000000UL 0UL)
                       && isError (control a 32 mine 0u 0u 0x7FFFFFFFFFFFFFFFUL 0UL)
                       && isError (control a 32 mine 0u 0u 0xFFFFFFFFFFFFFFFFUL 0UL) && holds 65536UL)
    check failed 152L ((control a 32 mine 0u 0u 1UL 0UL).Status = Success && holds 4096UL)

let private checkSparse (failed: int64[]) (a: NtFileService.Client) (mine: uint64) : unit =
    // Not sparse yet: one range, from the request's start to the end of the file.
    let dense = control a 31 mine 0u 0u 1UL 100UL
    check failed 112L (dense.Status = Success && dense.Data.Length = 16)
    if dense.Data.Length = 16 then
        check failed 140L (long dense.Data 0 = 1UL && long dense.Data 8 = 1UL)
    check failed 113L ((control a 29 mine 0u 0u 0UL 0UL).Status = Success)
    check failed 114L (((onHandle a 2 mine).Attributes &&& 0x200u) <> 0u)
    // One unit of data beyond 4 GiB, of which the first byte is then zeroed.
    let far = 0x140000000UL
    check failed 115L ((writeAt a mine far [| 1uy; 2uy |]).Status = Success)
    check failed 116L ((control a 30 mine 0u 0u far 1UL).Status = Success)
    let tail = readAt a mine far 4
    check failed 117L (tail.Status = Success && tail.Data.Length = 2 && tail.Data.[0] = 0uy && tail.Data.[1] = 2uy)
    let hole = control a 31 mine 0u 0u 0x80000000UL 0x80000000UL
    check failed 118L (hole.Status = Success && hole.Data.Length = 0)
    // One range, from the start of the 4056-byte extent which holds the data to
    // the end of the file.
    let start = far - far % 4056UL
    let used = control a 31 mine 0u 0u 0x80000000UL 0x100000000UL
    check failed 119L (used.Status = Success && used.Data.Length = 16)
    if used.Data.Length = 16 then
        check failed 120L (long used.Data 0 = start && long used.Data 8 = far + 2UL - start)
    check failed 121L (isError (control a 30 mine 0u 0u 0x7FFFFFFFFFFFFFFFUL 2UL))

let private checkPins (failed: int64[]) (a: NtFileService.Client) (b: NtFileService.Client)
                      (mine: uint64) (other: uint64) : unit =
    let resize (size: uint64) : NtFileService.Reply = control b 6 other 0u 0u size 0UL
    check failed 123L ((resize 4096UL).Status = Success)
    // An image needs execute access, which only the first handle has.
    check failed 124L ((control a 40 mine 2u 0u 4096UL 0UL).Status = Success
                       && (control a 41 mine 2u 0u 0UL 0UL).Status = Success
                       && (control b 40 other 2u 0u 4096UL 0UL).Status = AccessDenied)
    // Pins are counted, so one of two is left.
    check failed 125L ((control a 40 mine 1u 0u 4096UL 0UL).Status = Success
                       && (control a 40 mine 1u 0u 4096UL 0UL).Status = Success)
    check failed 126L ((control a 41 mine 1u 0u 0UL 0UL).Status = Success && isError (resize 1UL))
    check failed 122L ((control a 30 mine 0u 0u 0UL 4096UL).Status = UserMappedFile)
    // Paging goes on after cleanup, when ordinary I/O has ended.
    check failed 127L ((onHandle a 12 mine).Status = Success && isError (readAt a mine 0UL 1))
    check failed 128L ((withData a 43 mine 1u [| 5uy; 6uy |]).Status = Success)
    let paged = control a 42 mine 1u 0u 0UL 0UL
    check failed 129L (paged.Status = Success && paged.Data.Length = 4096 && paged.Data.[1] = 6uy
                       && paged.Size = 4096UL)
    let beyond = control a 42 mine 1u 0u 4096UL 0UL
    check failed 100L (beyond.Status = EndOfFile && beyond.Size = 4096UL && beyond.Data.Length = 0)
    check failed 130L (isError (resize 1UL))
    check failed 131L ((onHandle a 13 mine).Status = Success && (resize 1UL).Status = Success)

/// Locks, notification, oplocks, reparse points, sparse files and section pins.
/// id is that of Caf~\New.txt.
let private checkSemantics (failed: int64[]) (a: NtFileService.Client) (b: NtFileService.Client) (id: uint64) : unit =
    let dir = openName a (lower "Sem") ReadAccess ShareAll CreateNew DirectoryOption
    check failed 70L (dir.Status = Success && (onHandle a 13 dir.Handle).Status = Success)
    checkNotify failed a b
    let name = lower "Sem\\Data"
    let mine = openName a name AllAccess ShareAll CreateNew FileOption
    // Without execute access.
    let other = openName b name EditAccess ShareAll OpenExisting FileOption
    check failed 90L (mine.Status = Success && other.Status = Success)
    check failed 84L ((writeAt a mine.Handle 0UL [| 3uy; 4uy |]).Status = Success)
    checkLocks failed a b mine.Handle other.Handle
    checkAllocation failed a mine.Handle
    checkSparse failed a mine.Handle
    checkPins failed a b mine.Handle other.Handle
    check failed 132L ((onHandle b 13 other.Handle).Status = Success)
    checkOplock failed a b name
    checkReparse failed a id

/// Leaves Caf~\New.txt and Caf~\Taken on the volume, and returns the reply to
/// the last query of New.txt.
let private exercise (failed: int64[]) (volume: NtFileService.Volume) (a: NtFileService.Client)
                     (b: NtFileService.Client) : NtFileService.Reply =
    let dir = openName a (lower "Caf~") ReadAccess ShareAll CreateNew DirectoryOption
    check failed 5L (dir.Status = Success && dir.Information = 2u)

    // Cleanup, not close, ends the first holder's claim to the file.
    let first = openName a (upper "\\cAF~\\Old.bin") EditAccess 0u CreateNew FileOption
    check failed 6L (first.Status = Success && first.Information = 2u)
    let blocked = openName b (lower "Caf~\\OLD.BIN") ReadAccess ShareAll OpenExisting FileOption
    check failed 7L (blocked.Status = SharingViolation)
    check failed 8L ((onHandle a 12 first.Handle).Status = Success)
    let reader = openName b (lower "Caf~\\OLD.BIN") ReadAccess ShareAll OpenExisting FileOption
    check failed 9L (reader.Status = Success && reader.Information = 1u && reader.Id = first.Id)
    check failed 10L ((onHandle a 13 first.Handle).Status = Success)
    check failed 11L ((onHandle a 2 first.Handle).Status = InvalidHandle)

    // The reader's existing handle sees a sparse write at once.
    let editor = openName a (upper "CAF~\\old.bin") EditAccess ShareAll OpenExisting FileOption
    check failed 12L (editor.Status = Success)
    let written = writeAt a editor.Handle 5000UL [| 7uy; 8uy; 9uy |]
    check failed 13L (written.Status = Success && written.Information = 3u)
    check failed 14L (holdsTail (readAt b reader.Handle 4998UL 16))
    check failed 15L ((readAt b reader.Handle 5003UL 1).Status = EndOfFile)
    check failed 16L ((writeAt b reader.Handle 0UL [| 1uy |]).Status = AccessDenied)
    let seen = onHandle b 2 reader.Handle
    check failed 17L (seen.Status = Success && seen.Size = 5003UL)

    checkScope failed volume editor.Handle first.Id
    checkTraverse failed volume

    // Rename as the I/O manager does it, through a handle to the target's parent.
    let taken = openName a (lower "Caf~\\Taken") EditAccess ShareAll CreateNew FileOption
    check failed 30L (taken.Status = Success && (onHandle a 13 taken.Handle).Status = Success)
    let occupied = openTarget a (upper "\\CAF~\\TAKEN")
    check failed 31L (occupied.Status = Success && occupied.Information = 4u)
    check failed 32L ((rename a editor.Handle occupied.Handle (lower "TAKEN")).Status = NameCollision)
    check failed 33L ((onHandle a 13 occupied.Handle).Status = Success)
    let target = openTarget a (upper "\\CAF~\\New.txt")
    check failed 34L (target.Status = Success && target.Information = 5u && target.Id = dir.Id)
    check failed 35L ((rename a editor.Handle target.Handle (lower "New.txt")).Status = Success)
    check failed 36L ((onHandle a 13 target.Handle).Status = Success)
    check failed 37L (holdsTail (readAt b reader.Handle 4998UL 16))
    let old = openName b (lower "Caf~\\Old.bin") ReadAccess ShareAll OpenExisting FileOption
    check failed 38L (old.Status = NameNotFound)

    // Without a directory, a bare name stays in the source's own.
    check failed 51L ((rename a editor.Handle 0UL (lower "taken")).Status = NameCollision)
    check failed 52L ((rename a editor.Handle 0UL (lower "Bare.txt")).Status = Success)
    check failed 53L (NtFileNames.same (onHandle a 2 editor.Handle).Name (lower "\\Caf~\\Bare.txt"))
    check failed 54L ((rename a editor.Handle 0UL (lower "New.txt")).Status = Success)
    let atRoot = openTarget a (lower "\\None")
    check failed 55L (atRoot.Status = Success && atRoot.Information = 5u && atRoot.Id <> dir.Id)
    check failed 56L ((onHandle a 13 atRoot.Handle).Status = Success)

    // The directory lists the new name as it was spelled, in either order.
    let x = entryAt a dir.Handle 0UL
    let y = entryAt a dir.Handle 1UL
    check failed 39L (x.Status = Success && y.Status = Success)
    let spelled = lower "New.txt"
    check failed 40L (NtFileNames.same x.Name spelled || NtFileNames.same y.Name spelled)
    check failed 41L ((entryAt a dir.Handle 2UL).Status = NoMoreFiles)

    let space = NtFileService.dispatch a (NtFileService.request 18)
    check failed 43L (space.Status = Success && space.Size <= uint64 (Blocks * BlockBytes))
    check failed 44L (space.Allocation > 0UL && space.Allocation < space.Size)

    check failed 45L ((onHandle a 5 editor.Handle).Status = Success)
    let last = onHandle a 2 editor.Handle
    check failed 46L (last.Status = Success && last.Id = first.Id)
    check failed 47L ((onHandle b 13 reader.Handle).Status = Success)
    check failed 48L ((onHandle a 13 editor.Handle).Status = Success)
    check failed 49L ((onHandle a 13 dir.Handle).Status = Success)
    last

/// Nothing but the blocks survives from the first mount.
let private checkReopened (failed: int64[]) (blocks: byte[][]) (now: unit -> uint64)
                          (before: NtFileService.Reply) : unit =
    match CowFs.openVolume (memoryDevice blocks) with
    | VfsScope.Err _ -> check failed 60L false
    | VfsScope.Ok cow ->
        match NtFileService.mount cow now with
        | Error _ -> check failed 61L false
        | Ok volume ->
            match NtFileService.grant volume 1UL 2UL (fun () -> true) (lower "") AllAccess with
            | Error _ -> check failed 62L false
            | Ok client ->
                let file = openName client (upper "\\cAF~\\NEW.TXT") ReadAccess ShareAll OpenExisting FileOption
                check failed 63L (file.Status = Success && file.Id = before.Id)
                check failed 64L (file.Size = 5003UL && file.Creation = before.Creation
                                  && file.LastWrite = before.LastWrite)
                check failed 65L (holdsTail (readAt client file.Handle 4998UL 16))
                check failed 66L ((onHandle client 13 file.Handle).Status = Success)
                NtFileService.revoke client
        CowFs.close cow

let private run (failed: int64[]) : unit =
    let blocks = Array.init Blocks (fun _ -> Array.zeroCreate<byte> BlockBytes)
    // Every reading of the clock is one millisecond later, so times are distinct.
    let clock = [| 0x01DC000000000000UL |]
    let now () : uint64 =
        clock.[0] <- clock.[0] + 10000UL
        clock.[0]
    match CowFs.format (memoryDevice blocks) with
    | VfsScope.Err _ -> check failed 1L false
    | VfsScope.Ok cow ->
        match NtFileService.mount cow now with
        | Error _ -> check failed 2L false
        | Ok volume ->
            // Holder zero is nobody.
            match NtFileService.grant volume 0UL 1UL (fun () -> true) (lower "") AllAccess with
            | Ok _ -> check failed 3L false
            | Error _ -> ()
            match NtFileService.grant volume 1UL 1UL (fun () -> true) (lower "") AllAccess,
                  NtFileService.grant volume 2UL 1UL (fun () -> true) (lower "") AllAccess with
            | Ok a, Ok b ->
                let before = exercise failed volume a b
                checkSemantics failed a b before.Id
                NtFileService.revoke a
                NtFileService.revoke b
                let late = openName a (lower "Caf~") ReadAccess ShareAll OpenExisting DirectoryOption
                check failed 50L (late.Status <> Success)
                CowFs.close cow
                checkReopened failed blocks now before
            | _ -> check failed 4L false

let main () : int64 =
    let failed = [| 0L |]
    run failed
    if failed.[0] = 0L then 42L else failed.[0]
