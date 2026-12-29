/// Validation of uncompressed AVI files for avifil32.dll, without a heap.
///
/// The C side owns the file's bytes, which must not change between calls, and all output. Every
/// argument is an int64. Positions are byte offsets in the file, and no chunk is read before it is
/// known to lie within its parent.
module Avi

open System.Runtime.InteropServices

type CompilerIntrinsicAttribute(name: string) =
    inherit System.Attribute()

[<CompilerIntrinsic("ptr_read8")>]
let private ptrRead8 (address: int64) : int = failwith "intrinsic"
[<CompilerIntrinsic("ptr_read32")>]
let private ptrRead32 (address: int64) : int = failwith "intrinsic"
[<CompilerIntrinsic("ptr_write32")>]
let private ptrWrite32 (address: int64) (value: int) : unit = failwith "intrinsic"

let private read32 (address: int64) : int64 = int64 (ptrRead32 address) &&& 0xFFFFFFFFL
let private write32 (address: int64) (value: int64) : unit = ptrWrite32 address (int value)
let private signed32 (value: int64) : int64 = (value <<< 32) >>> 32

// --- results ----------------------------------------------------------------

let [<Literal>] Ok = 0L
let [<Literal>] Invalid = 1L
let [<Literal>] Unsupported = 2L

/// Byte offsets of the uint32_t fields of `meta`. The first two and the last are file positions of
/// chunk payloads, 0 if there is none.
let [<Literal>] VideoHeader = 0L
let [<Literal>] VideoFormat = 4L
let [<Literal>] VideoOrdinal = 8L
let [<Literal>] FrameCount = 12L
let [<Literal>] FrameBytes = 16L
let [<Literal>] VideoName = 20L
let [<Literal>] MetaBytes = 24L

// --- limits -----------------------------------------------------------------

let [<Literal>] MaxFileBytes = 268435456L
let [<Literal>] MaxFrames = 1048576L
let [<Literal>] MaxSide = 32767L // Bytes of a 32-bit frame still fit a uint32_t.
let [<Literal>] MaxStreams = 10L // Beyond this, writers disagree on whether chunk ids are decimal.

// --- chunks -----------------------------------------------------------------

let [<Literal>] Riff = 0x46464952L
let [<Literal>] AviForm = 0x20495641L
let [<Literal>] ListChunk = 0x5453494CL
let [<Literal>] Hdrl = 0x6C726468L
let [<Literal>] Avih = 0x68697661L
let [<Literal>] Strl = 0x6C727473L
let [<Literal>] Strh = 0x68727473L
let [<Literal>] Strf = 0x66727473L
let [<Literal>] Strn = 0x6E727473L
let [<Literal>] Vids = 0x73646976L
let [<Literal>] Auds = 0x73647561L
let [<Literal>] Movi = 0x69766F6DL
let [<Literal>] Rec = 0x20636572L

/// The position after the chunk at `at` and its padding, or -1 if that is beyond `limit`. A LIST must
/// have a type, and an even size since all it contains is padded.
let private chunkNext (data: int64) (at: int64) (limit: int64) : int64 =
    if limit - at < 8L then -1L
    else
        let size = read32 (data + at + 4L)
        let next = at + 8L + size + (size &&& 1L)
        if next > limit then -1L
        elif read32 (data + at) = ListChunk && (size < 4L || (size &&& 1L) <> 0L) then -1L
        else next

/// The size of a chunk, given the position of its payload
let private payloadSize (data: int64) (payload: int64) : int64 = read32 (data + payload - 4L)

/// The type of the LIST at `at`, or 0 for any other chunk
let private listType (data: int64) (at: int64) : int64 =
    if read32 (data + at) = ListChunk then read32 (data + at + 8L) else 0L

let private hasNul (data: int64) (payload: int64) : bool =
    let size = payloadSize data payload
    let mutable i = 0L
    while i < size && ptrRead8 (data + payload + i) <> 0 do
        i <- i + 1L
    i < size

// --- headers ----------------------------------------------------------------

/// Check a BITMAPINFOHEADER and store the bytes of a frame.
let private parseFormat (data: int64) (strf: int64) (meta: int64) : int64 =
    let format = data + strf
    if payloadSize data strf < 40L || read32 format < 40L then Invalid
    // A later header version, anything but BI_RGB, or a palette
    elif read32 format <> 40L || read32 (format + 16L) <> 0L || read32 (format + 32L) <> 0L then Unsupported
    else
        let width = signed32 (read32 (format + 4L))
        let signedHeight = signed32 (read32 (format + 8L))
        let height = if signedHeight < 0L then 0L - signedHeight else signedHeight
        let planes = read32 (format + 12L) &&& 0xFFFFL
        let bits = read32 (format + 12L) >>> 16
        if width <= 0L || height = 0L || planes <> 1L then Invalid
        elif width > MaxSide || height > MaxSide || (bits <> 24L && bits <> 32L) then Unsupported
        else
            let imageBytes = read32 (format + 20L)
            let frameBytes = ((width * bits + 31L) >>> 5) * 4L * height
            // FFmpeg pads the rows in each chunk, but leaves the padding out of biSizeImage.
            let packedBytes = width * (bits >>> 3) * height
            if imageBytes <> 0L && imageBytes <> frameBytes && imageBytes <> packedBytes then Invalid
            else
                write32 (meta + FrameBytes) frameBytes
                Ok

let private parseVideo (data: int64) (strh: int64) (strf: int64) (strn: int64) (ordinal: int64) (meta: int64) : int64 =
    let flags = read32 (data + strh + 8L)
    let scale = read32 (data + strh + 20L)
    let rate = read32 (data + strh + 24L)
    let start = read32 (data + strh + 28L)
    let frames = read32 (data + strh + 32L)
    let sampleBytes = read32 (data + strh + 44L) // 0 if samples may vary in size
    let status = parseFormat data strf meta
    if status <> Ok then status
    elif scale = 0L || rate = 0L || frames = 0L || start + frames > 0x7FFFFFFFL then Invalid
    elif sampleBytes <> 0L && sampleBytes <> read32 (meta + FrameBytes) then Invalid
    elif strn <> 0L && not (hasNul data strn) then Invalid
    // AVISF_VIDEO_PALCHANGES: the format changes during the stream.
    elif (flags &&& 0x10000L) <> 0L || frames > MaxFrames then Unsupported
    else
        write32 (meta + VideoHeader) strh
        write32 (meta + VideoFormat) strf
        write32 (meta + VideoOrdinal) ordinal
        write32 (meta + FrameCount) frames
        write32 (meta + VideoName) strn
        Ok

/// Parse the contents of a LIST strl. Of an audio stream, only the chunks are checked.
let private parseStream (data: int64) (first: int64) (limit: int64) (ordinal: int64) (meta: int64) : int64 =
    let mutable strh = 0L
    let mutable strf = 0L
    let mutable strn = 0L
    let mutable status = Ok
    let mutable at = first
    while status = Ok && at < limit do
        let next = chunkNext data at limit
        if next < 0L then status <- Invalid
        else
            let id = read32 (data + at)
            if id = Strh then
                if strh <> 0L || payloadSize data (at + 8L) < 56L then status <- Invalid
                strh <- at + 8L
            elif id = Strf then
                if strf <> 0L then status <- Invalid
                strf <- at + 8L
            elif id = Strn then
                if strn <> 0L then status <- Invalid
                strn <- at + 8L
            at <- next
    if status <> Ok then status
    elif strh = 0L || strf = 0L then Invalid
    else
        let kind = read32 (data + strh)
        if kind = Auds then Ok
        elif kind <> Vids || read32 (meta + VideoHeader) <> 0L then Unsupported // Only one video stream
        else parseVideo data strh strf strn ordinal meta

/// Compare the main header, 0 if missing, with the streams.
let private checkMainHeader (data: int64) (avih: int64) (streams: int64) (meta: int64) : int64 =
    if avih = 0L || read32 (data + avih + 24L) <> streams then Invalid
    // AVIF_MUSTUSEINDEX, or no video
    elif (read32 (data + avih + 12L) &&& 0x20L) <> 0L || read32 (meta + VideoHeader) = 0L then Unsupported
    elif read32 (data + avih + 16L) <> read32 (meta + FrameCount) then Invalid
    else Ok

/// Parse the contents of the LIST hdrl. Returns the number of streams, or a negated error.
let private parseHeaders (data: int64) (first: int64) (limit: int64) (meta: int64) : int64 =
    let mutable avih = 0L
    let mutable streams = 0L
    let mutable status = Ok
    let mutable at = first
    while status = Ok && at < limit do
        let next = chunkNext data at limit
        if next < 0L then status <- Invalid
        else
            if read32 (data + at) = Avih then
                if avih <> 0L || payloadSize data (at + 8L) < 56L then status <- Invalid
                avih <- at + 8L
            elif listType data at = Strl then
                status <- (if streams = MaxStreams then Unsupported
                           else parseStream data (at + 12L) next streams meta)
                streams <- streams + 1L
            at <- next
    if status = Ok then status <- checkMainHeader data avih streams meta
    if status = Ok then streams else 0L - status

// --- frames -----------------------------------------------------------------

/// The stream number that starts the id of a data chunk, or -1 for any other chunk
let private streamOf (id: int64) : int64 =
    let tens = (id &&& 0xFFL) - 48L
    let ones = ((id >>> 8) &&& 0xFFL) - 48L
    if tens < 0L || tens > 9L || ones < 0L || ones > 9L then -1L else tens * 10L + ones

/// Whether a data chunk is a frame: "db" or "dc", which writers use interchangeably
let private isFrame (id: int64) : bool =
    let kind = id >>> 16
    kind = 0x6264L || kind = 0x6364L

/// Walk the contents of the LIST movi, and of each LIST rec in it. Store the positions of all frames
/// unless `offsets` is 0.
let private parseMovie (data: int64) (first: int64) (limit: int64) (streams: int64) (meta: int64)
                       (offsets: int64) : int64 =
    let video = read32 (meta + VideoOrdinal)
    let frames = read32 (meta + FrameCount)
    let frameBytes = read32 (meta + FrameBytes)
    let mutable count = 0L
    let mutable recordEnd = 0L // 0 outside of a LIST rec
    let mutable status = Ok
    let mutable at = first
    while status = Ok && at < limit do
        let next = chunkNext data at (if recordEnd <> 0L then recordEnd else limit)
        if next < 0L then status <- Invalid
        elif listType data at = Rec then
            if recordEnd <> 0L then status <- Invalid // They do not nest.
            recordEnd <- next
            at <- at + 12L
        else
            let id = read32 (data + at)
            let stream = streamOf id
            if stream >= streams then status <- Invalid
            elif stream = video then
                if not (isFrame id) || read32 (data + at + 4L) <> frameBytes || count = frames then status <- Invalid
                else
                    if offsets <> 0L then write32 (offsets + count * 4L) (at + 8L)
                    count <- count + 1L
            elif stream >= 0L && isFrame id then status <- Invalid
            at <- next
        if at = recordEnd then recordEnd <- 0L
    if status = Ok && count <> frames then Invalid else status

// --- file -------------------------------------------------------------------

/// Parse the contents of the RIFF. Chunks other than the two required lists, such as idx1, are skipped.
let private parseContents (data: int64) (limit: int64) (meta: int64) (offsets: int64) : int64 =
    let mutable streams = 0L // 0 before the headers
    let mutable movie = false
    let mutable status = Ok
    let mutable at = 12L
    while status = Ok && at < limit do
        let next = chunkNext data at limit
        if next < 0L then status <- Invalid
        else
            let kind = listType data at
            if kind = Hdrl then
                if streams <> 0L then status <- Invalid
                else
                    streams <- parseHeaders data (at + 12L) next meta
                    if streams < 0L then status <- 0L - streams
            elif kind = Movi then
                if streams = 0L || movie then status <- Invalid
                else
                    status <- parseMovie data (at + 12L) next streams meta offsets
                    movie <- true
            at <- next
    if status = Ok && not movie then Invalid else status

/// Validate a whole file and describe its video stream in `meta`, which is meaningful only if this
/// returns Ok. Unless `offsets` is 0, also store the position of each frame there: it has room for as
/// many uint32_t as the frame count from an earlier call.
[<UnmanagedCallersOnly(EntryPoint = "AviParse")>]
let parse (data: int64) (length: int64) (meta: int64) (offsets: int64) : int64 =
    let mutable i = 0L
    while i < MetaBytes do
        write32 (meta + i) 0L
        i <- i + 4L
    if length > MaxFileBytes then Unsupported
    elif length < 12L || read32 data <> Riff || read32 (data + 8L) <> AviForm then Invalid
    else
        let size = read32 (data + 4L)
        let limit = size + 8L
        if size < 4L || (size &&& 1L) <> 0L || limit > length then Invalid
        elif limit = length then parseContents data limit meta offsets
        // OpenDML continues in further RIFFs. Nothing else may follow.
        elif length - limit >= 4L && read32 (data + limit) = Riff then Unsupported
        else Invalid
