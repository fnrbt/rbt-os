/// winspool.drv: one virtual RAW print queue, "RBT RAW Output", without a heap.
///
/// winspool.c holds the Win32 signatures, the state block and the lock, and calls every entry here
/// with the lock held. The DLL has no authority: the transport checks each request against the
/// process's print grant. Entries return a Win32 error, 0 for success.
///
/// Every C argument arrives as int64: pointers and handles as such, DWORDs zero-extended. `width` is
/// the size of a character: 1 for the A functions, 2 for W. All names compared here are ASCII, so
/// ANSI text needs no code page.
module Winspool

open System.Runtime.InteropServices

type CompilerIntrinsicAttribute(name: string) =
    inherit System.Attribute()

[<CompilerIntrinsic("ptr_read8")>]
let private ptrRead8 (address: int64) : int = failwith "intrinsic"
[<CompilerIntrinsic("ptr_read16")>]
let private ptrRead16 (address: int64) : int = failwith "intrinsic"
[<CompilerIntrinsic("ptr_read32")>]
let private ptrRead32 (address: int64) : int = failwith "intrinsic"
[<CompilerIntrinsic("ptr_read64")>]
let private ptrRead64 (address: int64) : int64 = failwith "intrinsic"
[<CompilerIntrinsic("ptr_write8")>]
let private ptrWrite8 (address: int64) (value: int) : unit = failwith "intrinsic"
[<CompilerIntrinsic("ptr_write16")>]
let private ptrWrite16 (address: int64) (value: int) : unit = failwith "intrinsic"
[<CompilerIntrinsic("ptr_write32")>]
let private ptrWrite32 (address: int64) (value: int) : unit = failwith "intrinsic"
[<CompilerIntrinsic("ptr_write64")>]
let private ptrWrite64 (address: int64) (value: int64) : unit = failwith "intrinsic"

/// PrintRequest, through winspool.c. Returns a Win32 error.
[<CompilerIntrinsic("win64:RbtSpoolRequest")>]
let private request (op: int64) (job: int64) (data: int64) (bytes: int64) : int64 = failwith "intrinsic"

let [<Literal>] OpAvailable = 1L
let [<Literal>] OpBegin = 2L
let [<Literal>] OpAppend = 3L
let [<Literal>] OpCommit = 4L
let [<Literal>] OpCancel = 5L

// --- struct Spool -------------------------------------------------------------

let [<Literal>] Handle = 0L // The open printer, or 0.
let [<Literal>] Generation = 8L // Printers opened so far. Handles are made from it and never recur.
let [<Literal>] Phase = 16L
let [<Literal>] Reason = 24L // The error for which the document Failed.
let [<Literal>] Job = 32L // u32. Nonzero exactly while the transport holds an uncommitted job.

// Phase
let [<Literal>] Idle = 0L
let [<Literal>] Document = 1L
let [<Literal>] Page = 2L
/// A write failed. The job is already canceled, but the application has yet to end the document.
let [<Literal>] Failed = 3L

// --- errors -------------------------------------------------------------------

let [<Literal>] AccessDenied = 5L
let [<Literal>] InvalidHandle = 6L
let [<Literal>] GeneralFailure = 31L
let [<Literal>] InvalidParameter = 87L
let [<Literal>] InsufficientBuffer = 122L
let [<Literal>] InvalidLevel = 124L
let [<Literal>] Busy = 170L
let [<Literal>] InvalidFlags = 1004L
let [<Literal>] InvalidUserBuffer = 1784L
let [<Literal>] InvalidPrinterName = 1801L
let [<Literal>] InvalidDatatype = 1804L
let [<Literal>] InvalidPrinterState = 1906L
let [<Literal>] NoStartDoc = 3003L

// --- text ---------------------------------------------------------------------

// Strings would need the heap's runtime, so these are ASCII, eight characters to a word.
let [<Literal>] QueueLow = 0x2057415220544252L // "RBT RAW "
let [<Literal>] QueueHigh = 0x000074757074754FL // "Output"
let [<Literal>] QueueLength = 14L
let [<Literal>] RawLow = 0x0000000000574152L // "RAW"

/// Character `index` of a packed text, which ends in at least one 0.
let private packed (low: int64) (high: int64) (index: int64) : int64 =
    if index < 8L then (low >>> int (index * 8L)) &&& 0xFFL
    else (high >>> int ((index - 8L) * 8L)) &&& 0xFFL

let private character (text: int64) (width: int64) (index: int64) : int64 =
    if width = 2L then int64 (ptrRead16 (text + index * 2L)) &&& 0xFFFFL
    else int64 (ptrRead8 (text + index)) &&& 0xFFL

let private upper (c: int64) : int64 = if c >= 0x61L && c <= 0x7AL then c - 0x20L else c

/// Does `text` equal a packed text, ignoring ASCII case? Reads no further than the first difference.
let private matches (text: int64) (width: int64) (low: int64) (high: int64) : bool =
    let mutable index = 0L
    let mutable going = true
    let mutable equal = false
    while going do
        let want = packed low high index
        if upper (character text width index) <> upper want then going <- false
        elif want = 0L then
            equal <- true
            going <- false
        else index <- index + 1L
    equal

/// No datatype means the queue's default, which is RAW too.
let private isRaw (datatype: int64) (width: int64) : bool =
    datatype = 0L || matches datatype width RawLow 0L

// --- helpers ------------------------------------------------------------------

let private get (s: int64) (field: int64) : int64 = ptrRead64 (s + field)
let private put (s: int64) (field: int64) (value: int64) : unit = ptrWrite64 (s + field) value
let private read32 (address: int64) : int64 = int64 (ptrRead32 address) &&& 0xFFFFFFFFL
let private write32 (address: int64) (value: int64) : unit = ptrWrite32 address (int value)

let private isOpen (s: int64) (handle: int64) : bool = handle <> 0L && get s Handle = handle

/// Discard the transport's job, if there is one. It is asked once: an uncommitted job is never
/// published, so there is nothing to gain from holding on to one that it will not cancel.
let private cancel (s: int64) : int64 =
    if read32 (s + Job) = 0L then 0L
    else
        let error = request OpCancel (s + Job) 0L 0L
        write32 (s + Job) 0L
        error

/// Why a document call that needs phase `wanted` cannot go ahead, or 0.
let private check (s: int64) (handle: int64) (wanted: int64) : int64 =
    if not (isOpen s handle) then InvalidHandle
    else
        let phase = get s Phase
        if phase = wanted then 0L
        elif phase = Idle then NoStartDoc
        elif phase = Failed then get s Reason
        else InvalidPrinterState

// --- printers -----------------------------------------------------------------

/// EnumPrinters for PRINTER_ENUM_LOCAL, which ignores the name, at level 4. PRINTER_INFO_4 is Name 0,
/// Server 8, Attributes 16. The size it asks for is exact, and nothing is written to a smaller buffer.
[<UnmanagedCallersOnly(EntryPoint = "RbtSpoolEnum")>]
let enumPrinters (flags: int64) (level: int64) (buffer: int64) (size: int64) (needed: int64) (returned: int64)
                 (width: int64) (scratch: int64) : int64 =
    if needed = 0L || returned = 0L then InvalidParameter
    else
        write32 needed 0L
        write32 returned 0L
        if flags <> 2L then InvalidFlags
        elif level <> 4L then InvalidLevel
        elif buffer = 0L && size <> 0L then InvalidUserBuffer
        else
            let error = request OpAvailable scratch 0L 0L
            if error = AccessDenied then 0L // Without a grant there is no queue, which is no failure.
            elif error <> 0L then error
            else
                let total = 24L + (QueueLength + 1L) * width
                write32 needed total
                if size < total then InsufficientBuffer
                else
                    let name = buffer + 24L
                    let mutable i = 0L
                    while i <= QueueLength do
                        let c = int (packed QueueLow QueueHigh i)
                        if width = 2L then ptrWrite16 (name + i * 2L) c else ptrWrite8 (name + i) c
                        i <- i + 1L
                    ptrWrite64 buffer name
                    ptrWrite64 (buffer + 8L) 0L
                    ptrWrite64 (buffer + 16L) 0x40L // PRINTER_ATTRIBUTE_LOCAL, and the padding
                    write32 returned 1L
                    0L

/// The access an application may ask for: PRINTER_ACCESS_USE, READ_CONTROL, SYNCHRONIZE,
/// MAXIMUM_ALLOWED, and generic read, write and execute. The rest is administration.
let [<Literal>] UsableAccess = 0xE2120008L

/// PRINTER_DEFAULTS: Datatype 0, DevMode 8, DesiredAccess 16. A RAW job has no use for a DEVMODE.
let private checkDefaults (defaults: int64) (width: int64) : int64 =
    if defaults = 0L then 0L
    elif not (isRaw (ptrRead64 defaults) width) then InvalidDatatype
    elif (read32 (defaults + 16L) &&& (0xFFFFFFFFL - UsableAccess)) <> 0L then AccessDenied
    else 0L

[<UnmanagedCallersOnly(EntryPoint = "RbtSpoolOpen")>]
let openPrinter (s: int64) (name: int64) (out: int64) (defaults: int64) (width: int64) (scratch: int64) : int64 =
    if out = 0L then InvalidParameter
    else
        ptrWrite64 out 0L
        // No name would mean the print server itself, which does not exist.
        if name = 0L || not (matches name width QueueLow QueueHigh) then InvalidPrinterName
        else
            let refusal = checkDefaults defaults width
            let error = if refusal <> 0L then refusal else request OpAvailable scratch 0L 0L
            if error <> 0L then error
            elif get s Handle <> 0L then Busy
            else
                let generation = get s Generation + 1L
                // Neither 0, nor INVALID_HANDLE_VALUE, nor a multiple of 4 as kernel handles are.
                let handle = generation * 16L + 13L
                put s Generation generation
                put s Handle handle
                put s Phase Idle
                ptrWrite64 out handle
                0L

/// Closing always succeeds on an open printer, and cancels a document that was not ended.
[<UnmanagedCallersOnly(EntryPoint = "RbtSpoolClose")>]
let closePrinter (s: int64) (handle: int64) : int64 =
    if not (isOpen s handle) then InvalidHandle
    else
        cancel s |> ignore
        put s Phase Idle
        put s Handle 0L
        0L

/// The DLL is being unloaded.
[<UnmanagedCallersOnly(EntryPoint = "RbtSpoolUnload")>]
let unload (s: int64) : int64 =
    put s Handle 0L
    put s Phase Idle
    cancel s

// --- documents and pages --------------------------------------------------------

/// DOC_INFO_1: DocName 0, OutputFile 8, Datatype 16. The transport takes no document name. Where the
/// output goes is up to the grant, so any output file is refused, even an empty one. `out` receives
/// the job identifier, and only on success.
[<UnmanagedCallersOnly(EntryPoint = "RbtSpoolStartDoc")>]
let startDoc (s: int64) (handle: int64) (level: int64) (info: int64) (width: int64) (out: int64) : int64 =
    if not (isOpen s handle) then InvalidHandle
    elif level <> 1L then InvalidLevel
    elif info = 0L || ptrRead64 (info + 8L) <> 0L then InvalidParameter
    elif not (isRaw (ptrRead64 (info + 16L)) width) then InvalidDatatype
    elif get s Phase <> Idle then InvalidPrinterState
    else
        write32 (s + Job) 0L
        let error = request OpBegin (s + Job) 0L 0L
        if error <> 0L then
            write32 (s + Job) 0L
            error
        elif read32 (s + Job) = 0L then GeneralFailure // A broken transport: 0 is no job.
        else
            put s Phase Document
            write32 out (read32 (s + Job))
            0L

[<UnmanagedCallersOnly(EntryPoint = "RbtSpoolStartPage")>]
let startPage (s: int64) (handle: int64) : int64 =
    let error = check s handle Document
    if error = 0L then put s Phase Page
    error

[<UnmanagedCallersOnly(EntryPoint = "RbtSpoolEndPage")>]
let endPage (s: int64) (handle: int64) : int64 =
    let error = check s handle Page
    if error = 0L then put s Phase Document
    error

/// All or nothing. After a failure, such as an exhausted quota, the document has a hole, so its job is
/// canceled at once and every later call but AbortPrinter and ClosePrinter fails with the same error.
[<UnmanagedCallersOnly(EntryPoint = "RbtSpoolWrite")>]
let write (s: int64) (handle: int64) (data: int64) (bytes: int64) (written: int64) : int64 =
    if written = 0L then InvalidParameter
    else
        write32 written 0L
        let refusal = check s handle Page
        if refusal <> 0L then refusal
        elif bytes = 0L then 0L
        elif data = 0L then InvalidUserBuffer
        else
            let error = request OpAppend (s + Job) data bytes
            if error = 0L then write32 written bytes
            else
                cancel s |> ignore
                put s Reason error
                put s Phase Failed
            error

/// Publish the document. A page that is still open must be ended first, and the document stays open
/// for that. A document that failed, or that the transport does not commit, is over and unpublished.
[<UnmanagedCallersOnly(EntryPoint = "RbtSpoolEndDoc")>]
let endDoc (s: int64) (handle: int64) : int64 =
    let refusal = check s handle Document
    if refusal = 0L then
        let error = request OpCommit (s + Job) 0L 0L
        if error = 0L then write32 (s + Job) 0L
        else cancel s |> ignore
        put s Phase Idle
        error
    else
        if isOpen s handle && get s Phase = Failed then put s Phase Idle
        refusal

/// Drop the document. It is over even if the transport reports an error.
[<UnmanagedCallersOnly(EntryPoint = "RbtSpoolAbort")>]
let abort (s: int64) (handle: int64) : int64 =
    if not (isOpen s handle) then InvalidHandle
    elif get s Phase = Idle then NoStartDoc
    else
        put s Phase Idle
        cancel s
