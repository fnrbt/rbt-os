/// Private input sessions between a compositor and a window's trusted NativeInput
/// adapter. A session is one grant of the focus with one input source, and its lease
/// also authorizes the adapter's candidate panel.
///
/// This is not a window event. A compositor sends it only where the composer has set
/// CanPresentCandidates on the server half of the connection. No flag, request or title
/// of a client can ask for it, and no relay passes it on, because windowEventSize does
/// not know it. It shares the connection's event lane, which keeps it in order with
/// focus and keys.
module InputSession

// Record: header, surface token, source, lease.
let private header = compHdr 0x0460 24 0x5E551049
let recordSize = 24
let private lastSource = 4

/// The present session of one connection. Its adapter owns it, and shows it to no app.
type Binding = private { mutable Id: int; mutable Lease: int64 }

let create () : Binding = { Id = 0; Lease = 0L }

let write (target: KPtr) (token: int) (source: int) (lease: int64) : unit =
    kWr64 target 0<bytes> header
    kWr32 target 8<bytes> token
    kWr32 target 12<bytes> source
    kWr64 target 16<bytes> lease

/// True if this record began a session for the window `sid`.
let accept (binding: Binding) (record: KPtr) (length: int) (sid: int) : bool =
    if length <> recordSize || compMsgOk record header <> 1 || kRd32 record 8<bytes> <> sid then false
    else
        let source = kRd32 record 12<bytes>
        let valid = source >= 0 && source <= lastSource
        if valid then
            binding.Id <- source
            binding.Lease <- kRd64 record 16<bytes>
        valid

/// The session ended with the focus or the window. The next grant brings its own.
let clear (binding: Binding) : unit =
    binding.Id <- 0
    binding.Lease <- 0L

/// The source and lease of the present session, zeros without one.
let current (binding: Binding) : struct (int * int64) = struct (binding.Id, binding.Lease)
