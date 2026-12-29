/// Capability client: validates requests, sequences the device I/O and checks replies.
/// Built with --no-heap. All working memory is one Frame on the calling C stack (ntio.c).
module RbtCapClient

open System.Runtime.InteropServices

type CompilerIntrinsicAttribute(name: string) =
    inherit System.Attribute()

[<CompilerIntrinsic("ptr_read64")>]
let private ptrRead64 (addr: int64) : int64 = 0L
[<CompilerIntrinsic("ptr_write64")>]
let private ptrWrite64 (addr: int64) (value: int64) : unit = ()
[<CompilerIntrinsic("ptr_read32")>]
let private ptrRead32 (addr: int64) : int = 0
[<CompilerIntrinsic("ptr_write32")>]
let private ptrWrite32 (addr: int64) (value: int) : unit = ()
[<CompilerIntrinsic("ptr_read16")>]
let private ptrRead16 (addr: int64) : int = 0
[<CompilerIntrinsic("ptr_write16")>]
let private ptrWrite16 (addr: int64) (value: int) : unit = ()
[<CompilerIntrinsic("ptr_read8")>]
let private ptrRead8 (addr: int64) : int = 0
[<CompilerIntrinsic("ptr_write8")>]
let private ptrWrite8 (addr: int64) (value: int) : unit = ()

// ntio.c. Each returns a sign-extended NTSTATUS.
[<CompilerIntrinsic("win64:RbtIoOpen")>]
let private ioOpen (frame: int64) (service: int64) : int64 = failwith "intrinsic"
[<CompilerIntrinsic("win64:RbtIoControl")>]
let private ioControl (frame: int64) (code: int64) (inputBytes: int64) (outputBytes: int64) : int64 =
    failwith "intrinsic"
[<CompilerIntrinsic("win64:RbtIoClose")>]
let private ioClose (frame: int64) : int64 = failwith "intrinsic"

// Frame offsets, asserted in ntio.c.
[<Literal>]
let private frameHandle = 0L
[<Literal>]
let private frameStatus = 8L
[<Literal>]
let private frameInformation = 16L
[<Literal>]
let private frameInput = 24L
[<Literal>]
let private frameOutput = 280L
[<Literal>]
let private frameBytes = 408L

// Service numbers, asserted in ntio.c.
[<Literal>]
let private clockService = 0L
[<Literal>]
let private pickerService = 1L

[<Literal>]
let private ioctlInfo = 0x222004L
[<Literal>]
let private ioctlClock = 0x222008L
[<Literal>]
let private ioctlLog = 0x22200CL
[<Literal>]
let private ioctlPick = 0x222010L
[<Literal>]
let private ioctlEnumPick = 0x222014L
[<Literal>]
let private ioctlChoose = 0x222018L

[<Literal>]
let private infoBytes = 88L
[<Literal>]
let private pickBytes = 132L
[<Literal>]
let private logMax = 256L
[<Literal>]
let private aliasMax = 64L
[<Literal>]
let private aliasBytes = 128L
/// The kernel's grant table size, so the last ordinal always reports the end.
[<Literal>]
let private ordinalMax = 16L

// NTSTATUS values, sign-extended.
[<Literal>]
let private invalidParameter = -1073741811L // 0xC000000D
[<Literal>]
let private invalidName = -1073741773L // 0xC0000033
[<Literal>]
let private badReply = -1073741437L // 0xC0000183 STATUS_DRIVER_INTERNAL_ERROR

let private clear (frame: int64) : unit =
    let mutable offset = 0L
    while offset < frameBytes do
        ptrWrite64 (frame + offset) 0L
        offset <- offset + 8L

/// Only an exact zero is success; other nonnegative statuses are not a completed request.
let private strict (status: int64) : int64 =
    if status > 0L then badReply else status

let private control (frame: int64) (code: int64) (inputBytes: int64) (outputBytes: int64) (replyBytes: int64) : int64 =
    let status = strict (ioControl frame code inputBytes outputBytes)
    if status <> 0L then status
    elif ptrRead64 (frame + frameStatus) <> 0L then badReply
    elif ptrRead64 (frame + frameInformation) <> replyBytes then badReply
    else 0L

/// Open, one request, close. The handle is closed on every path that obtained one.
let private transact (frame: int64) (service: int64) (code: int64) (inputBytes: int64) (outputBytes: int64) (replyBytes: int64) : int64 =
    let opened = ioOpen frame service
    if opened < 0L then opened
    elif ptrRead64 (frame + frameHandle) = 0L then badReply
    else
        let result =
            if opened <> 0L then badReply
            else control frame code inputBytes outputBytes replyBytes
        let closed = strict (ioClose frame)
        if result <> 0L then result else closed

/// The kernel's flat-name rule: no control characters, separators or wildcards.
let private validAliasChar (c: int) : bool =
    c >= 0x20
    && c <> 0x5C // \
    && c <> 0x2F // /
    && c <> 0x3A // :
    && c <> 0x2A // *
    && c <> 0x3F // ?
    && c <> 0x22 // "
    && c <> 0x3C // <
    && c <> 0x3E // >
    && c <> 0x7C // |

/// Copy each character once and judge the copy, so the caller cannot change it afterwards.
/// Rejecting a trailing dot also rejects "." and "..".
let private copyAlias (target: int64) (alias: int64) (chars: int64) : bool =
    let mutable valid = true
    let mutable last = 0
    let mutable i = 0L
    while valid && i < chars do
        last <- ptrRead16 (alias + i * 2L)
        valid <- validAliasChar last
        ptrWrite16 (target + i * 2L) last
        i <- i + 1L
    valid && last <> 0x2E && last <> 0x20

/// A reply must be a nonempty flat name, terminated within the buffer and zero padded.
let private validAliasReply (alias: int64) : bool =
    let mutable valid = true
    let mutable ended = false
    let mutable last = 0
    let mutable i = 0L
    while valid && i < aliasMax do
        let c = ptrRead16 (alias + i * 2L)
        if c = 0 then ended <- true
        elif ended then valid <- false
        else
            valid <- validAliasChar c
            last <- c
        i <- i + 1L
    valid && ended && last <> 0 && last <> 0x2E && last <> 0x20

/// One ULONG in, one alias out. The caller's buffer is written only for a valid reply.
let private requestAlias (frame: int64) (code: int64) (request: int64) (alias: int64) : int64 =
    clear frame
    ptrWrite32 (frame + frameInput) (int request)
    let result = transact frame pickerService code 4L aliasBytes aliasBytes
    if result <> 0L then result
    elif not (validAliasReply (frame + frameOutput)) then badReply
    else
        let mutable i = 0L
        while i < aliasMax do
            ptrWrite16 (alias + i * 2L) (ptrRead16 (frame + frameOutput + i * 2L))
            i <- i + 1L
        0L

let private copyText (target: int64) (text: int64) (bytes: int64) : bool =
    let mutable valid = true
    let mutable i = 0L
    while valid && i < bytes do
        let c = ptrRead8 (text + i)
        valid <- c <> 0
        ptrWrite8 (target + i) c
        i <- i + 1L
    valid

let private letterAt (name: int64) (index: int64) (lower: int) : bool =
    (ptrRead16 (name + index * 2L) ||| 0x20) = lower

/// Service names are matched without case by the kernel.
let private isClock (name: int64) : bool =
    letterAt name 0L 0x63
    && letterAt name 1L 0x6C
    && letterAt name 2L 0x6F
    && letterAt name 3L 0x63
    && letterAt name 4L 0x6B
    && ptrRead16 (name + 10L) = 0

/// RBTCAP_INFO: Version 0, GrantId 4, OwnerPid 8, AllowedIoctlMask 16, Service 20.
let private validInfo (info: int64) : bool =
    ptrRead32 info = 1
    && ptrRead32 (info + 4L) <> 0
    && ptrRead64 (info + 8L) <> 0L
    && (ptrRead32 (info + 16L) &&& 1) <> 0
    && isClock (info + 20L)

[<UnmanagedCallersOnly(EntryPoint = "RbtCoreClock")>]
let coreClock (frame: int64) (milliseconds: int64) : int64 =
    if milliseconds = 0L then invalidParameter
    else
        clear frame
        let result = transact frame clockService ioctlClock 0L 8L 8L
        if result = 0L then ptrWrite64 milliseconds (ptrRead64 (frame + frameOutput))
        result

[<UnmanagedCallersOnly(EntryPoint = "RbtCoreInfo")>]
let coreInfo (frame: int64) (info: int64) (bytes: int64) : int64 =
    if info = 0L || bytes <> infoBytes then invalidParameter
    else
        clear frame
        let result = transact frame clockService ioctlInfo 0L infoBytes infoBytes
        if result <> 0L then result
        elif not (validInfo (frame + frameOutput)) then badReply
        else
            let mutable offset = 0L
            while offset < infoBytes do
                ptrWrite64 (info + offset) (ptrRead64 (frame + frameOutput + offset))
                offset <- offset + 8L
            0L

[<UnmanagedCallersOnly(EntryPoint = "RbtCoreLog")>]
let coreLog (frame: int64) (text: int64) (bytes: int64) : int64 =
    if text = 0L || bytes < 1L || bytes > logMax then invalidParameter
    else
        clear frame
        if not (copyText (frame + frameInput) text bytes) then invalidParameter
        else transact frame clockService ioctlLog bytes 0L bytes

/// RBTCAP_PICK: Save 0, Alias 4. The cleared frame supplies the terminator and padding.
[<UnmanagedCallersOnly(EntryPoint = "RbtCorePick")>]
let corePick (frame: int64) (alias: int64) (chars: int64) (save: int64) : int64 =
    if alias = 0L || (save <> 0L && save <> 1L) then invalidParameter
    elif chars < 1L || chars >= aliasMax then invalidName
    else
        clear frame
        if not (copyAlias (frame + frameInput + 4L) alias chars) then invalidName
        else
            ptrWrite32 (frame + frameInput) (if save = 1L then 1 else 0)
            let result = transact frame pickerService ioctlPick pickBytes 4L 4L
            if result <> 0L then result
            elif ptrRead32 (frame + frameOutput) = 0 then badReply
            else 0L

/// The request is a ULONG ordinal and the reply RBTCAP_ENUM_PICK: Alias 0.
[<UnmanagedCallersOnly(EntryPoint = "RbtCoreEnumPick")>]
let coreEnumPick (frame: int64) (ordinal: int64) (alias: int64) (chars: int64) : int64 =
    if alias = 0L || ordinal < 0L || ordinal > ordinalMax || chars < aliasMax then invalidParameter
    else requestAlias frame ioctlEnumPick ordinal alias

/// The request is a ULONG, 0 open or 1 save, and the reply RBTCAP_ENUM_PICK.
/// A null alias with no capacity sends an empty request, which no Picker may accept:
/// the refusal tells whether it has a chooser without showing one.
[<UnmanagedCallersOnly(EntryPoint = "RbtCoreChoose")>]
let coreChoose (frame: int64) (save: int64) (alias: int64) (chars: int64) : int64 =
    if save <> 0L && save <> 1L then invalidParameter
    elif alias = 0L && chars = 0L then
        clear frame
        let result = transact frame pickerService ioctlChoose 0L 0L 0L
        if result = 0L then badReply else result
    elif alias = 0L || chars < aliasMax then invalidParameter
    else requestAlias frame ioctlChoose save alias
