/// Certificate contexts, stores and chains for crypt32.dll, without a managed heap.
///
/// The DLL decides no trust and does no cryptography. The roots and every verdict come from the
/// process's grant, through RbtResourceCall (NtTrustProvider.fs); without a grant there is no root
/// store and no chain. The DER walk here only fills in CERT_INFO.
///
/// crypt32.c holds the Win64 signatures and serializes every entry, so nothing here locks. `s` is
/// the address of its state block. An entry returns a result >= 0, or a negated Win32 error.
///
/// Every object is on one list. A handle is looked up there before it is used, so one that is
/// stale or invented is refused instead of followed.
module Crypt32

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
[<CompilerIntrinsic("ptr_write32")>]
let private ptrWrite32 (address: int64) (value: int) : unit = failwith "intrinsic"
[<CompilerIntrinsic("ptr_write64")>]
let private ptrWrite64 (address: int64) (value: int64) : unit = failwith "intrinsic"

/// ../resources/transport.S
[<CompilerIntrinsic("win64:RbtResourceCall")>]
let private resource (service: int64) (op: int64) (buffer: int64) (length: int64) : int64 = failwith "intrinsic"
/// crypt32.c: zeroed memory, or 0.
[<CompilerIntrinsic("win64:RbtCertAlloc")>]
let private alloc (size: int64) : int64 = failwith "intrinsic"
[<CompilerIntrinsic("win64:RbtCertRelease")>]
let private free (address: int64) : int64 = failwith "intrinsic"

// --- state block (crypt32.c reserves StateBytes) -------------------------------

let [<Literal>] Objects = 0L // The first object.
let [<Literal>] LastSeq = 8L
// The DER walk
let [<Literal>] Body = 16L // The contents of the last element read.
let [<Literal>] BodyEnd = 24L
let [<Literal>] Bad = 32L // Something did not parse. Sticky.
let [<Literal>] Info = 40L // The CERT_INFO to fill in, or 0 to only measure.
let [<Literal>] Extensions = 48L // How many so far.
let [<Literal>] Text = 56L // Where the next text goes when filling in, or the bytes needed so far.
// Staging
let [<Literal>] StageTotal = 64L
let [<Literal>] StageOffset = 72L
let [<Literal>] StageFill = 80L
// Certificates considered for one chain, the leaf first
let [<Literal>] PoolCount = 88L
let [<Literal>] Pool = 96L
let [<Literal>] PoolMax = 16L
/// The buffer for every service call
let [<Literal>] Page = 256L
let [<Literal>] PageBytes = 4096L

// --- objects -------------------------------------------------------------------

let [<Literal>] Next = 0L
let [<Literal>] Kind = 8L
let [<Literal>] Refs = 16L // The application's references.

let [<Literal>] KindStore = 1L
let [<Literal>] KindContext = 2L
let [<Literal>] KindChain = 3L

// A store. Its handle is its address.
let [<Literal>] ReadOnly = 24L // Nonzero for the root store.
let [<Literal>] Pins = 32L // Its contexts that the application holds. They keep the store.
let [<Literal>] First = 40L
let [<Literal>] Last = 48L
let [<Literal>] StoreBytes = 56L

// A certificate context. Its handle is the address of the CERT_CONTEXT in it. The CERT_INFO, the
// extensions, the DER and the text follow in the same allocation.
let [<Literal>] Store = 24L // The store it came from, or 0. Remains after a delete.
let [<Literal>] NextMember = 32L
let [<Literal>] Seq = 40L // Position in the store: rises along the list.
let [<Literal>] Member = 48L // Nonzero while the store holds it.
let [<Literal>] Handle = 64L // Of the public part, for chains too.
let [<Literal>] ContextInfo = 112L
let [<Literal>] ContextExtensions = 320L

// CERT_CONTEXT, from the handle
let [<Literal>] PublicDer = 8L
let [<Literal>] PublicSize = 16L
let [<Literal>] PublicInfo = 24L
let [<Literal>] PublicStore = 32L

// CERT_INFO
let [<Literal>] InfoSerial = 8L
let [<Literal>] InfoSignature = 24L
let [<Literal>] InfoIssuer = 48L
let [<Literal>] InfoNotBefore = 64L
let [<Literal>] InfoNotAfter = 72L
let [<Literal>] InfoSubject = 80L
let [<Literal>] InfoKeyAlgorithm = 96L
let [<Literal>] InfoKey = 120L
let [<Literal>] InfoIssuerId = 144L
let [<Literal>] InfoSubjectId = 168L
let [<Literal>] InfoExtensionCount = 192L
let [<Literal>] InfoExtensionArray = 200L
let [<Literal>] ExtensionBytes = 32L

// A chain. The public CERT_CHAIN_CONTEXT is followed by its one CERT_SIMPLE_CHAIN and the elements.
let [<Literal>] Verdict = 24L
let [<Literal>] PathCount = 32L // Elements before the root.
let [<Literal>] ElementCount = 40L
let [<Literal>] RevocationMask = 48L // Policy flags needed to accept that revocation is unknown.
let [<Literal>] SimpleArray = 136L
let [<Literal>] Simple = 144L
let [<Literal>] ElementArray = 184L
let [<Literal>] Elements = 328L
let [<Literal>] ElementBytes = 56L
let [<Literal>] ChainBytes = 1336L // PoolMax + 2 elements

// --- service (NtTrustProvider.fs) ----------------------------------------------

let [<Literal>] Service = 4L
let [<Literal>] OpInfo = 1L
let [<Literal>] OpRoot = 2L
let [<Literal>] OpStage = 3L
let [<Literal>] OpVerify = 4L
let [<Literal>] Version = 1L

let [<Literal>] Trusted = 1L
let [<Literal>] Untrusted = 2L
let [<Literal>] WrongName = 3L
let [<Literal>] WrongUsage = 4L

let [<Literal>] MaxCertBytes = 32768L
let [<Literal>] MaxStaged = 65536L
let [<Literal>] MaxRoots = 1024L

// --- errors, negated -----------------------------------------------------------

let [<Literal>] AccessDenied = -5L
let [<Literal>] InvalidHandle = -6L
let [<Literal>] NoMemory = -8L
let [<Literal>] InvalidArgument = -0x80070057L
let [<Literal>] StoreDenied = -0x80070005L // E_ACCESSDENIED
let [<Literal>] NotFound = -0x80092004L
let [<Literal>] Exists = -0x80092005L
let [<Literal>] PendingClose = -0x8009200FL
let [<Literal>] Corrupt = -0x80093103L

// Policy results, which are not negated
let [<Literal>] RevocationOffline = 0x80092013L
let [<Literal>] UntrustedRoot = 0x800B0109L
let [<Literal>] Chaining = 0x800B010AL
let [<Literal>] NameMismatch = 0x800B010FL
let [<Literal>] UsageMismatch = 0x800B0110L

// CERT_TRUST_STATUS
let [<Literal>] NotValidForUsage = 0x10L
let [<Literal>] RevocationUnknown = 0x1000040L // REVOCATION_STATUS_UNKNOWN | IS_OFFLINE_REVOCATION
let [<Literal>] PartialChain = 0x10000L
let [<Literal>] NameMatchIssuer = 4L
let [<Literal>] SelfSigned = 8L

// --- memory --------------------------------------------------------------------

let private load (at: int64) (field: int64) : int64 = ptrRead64 (at + field)
let private store (at: int64) (field: int64) (value: int64) : unit = ptrWrite64 (at + field) value
let private byte8 (address: int64) : int64 = int64 (ptrRead8 address) &&& 0xFFL
let private read32 (address: int64) : int64 = int64 (ptrRead32 address) &&& 0xFFFFFFFFL
let private write32 (address: int64) (value: int64) : unit = ptrWrite32 address (int value)

let private copy (dst: int64) (src: int64) (size: int64) : unit =
    let mutable i = 0L
    while i < size do
        ptrWrite8 (dst + i) (ptrRead8 (src + i))
        i <- i + 1L

let private equal (a: int64) (aSize: int64) (b: int64) (bSize: int64) : bool =
    let mutable i = if aSize = bSize then 0L else -1L
    while i >= 0L && i < aSize do
        if ptrRead8 (a + i) = ptrRead8 (b + i) then i <- i + 1L else i <- -1L
    i = aSize

/// Compare two blobs, each a DWORD size and a pointer.
let private sameBlob (a: int64) (b: int64) : bool = equal (load a 8L) (read32 a) (load b 8L) (read32 b)

// --- DER -----------------------------------------------------------------------

let private body (s: int64) : int64 = load s Body
let private bodyEnd (s: int64) : int64 = load s BodyEnd

let private require (s: int64) (condition: bool) : unit =
    if not condition then store s Bad 1L

/// Read the element at `at`, which must have this tag. Returns the address after it. A failure
/// sets Bad and leaves an empty body at 0, on which every further read fails too.
let private element (s: int64) (at: int64) (limit: int64) (tag: int64) : int64 =
    let mutable start = 0L
    let mutable size = 0L
    if at > 0L && limit - at >= 2L && byte8 at = tag then
        let first = byte8 (at + 1L)
        if first < 0x80L then
            start <- at + 2L
            size <- first
        elif first >= 0x81L && first <= 0x83L && limit - at >= 2L + (first - 0x80L) then
            let count = first - 0x80L
            let mutable i = 0L
            while i < count do
                size <- (size <<< 8) ||| byte8 (at + 2L + i)
                i <- i + 1L
            // DER allows only the shortest form.
            if size >= 0x80L && (count = 1L || (size >>> int (8L * (count - 1L))) <> 0L) then start <- at + 2L + count
    if start = 0L || size > limit - start then
        store s Bad 1L
        store s Body 0L
        store s BodyEnd 0L
        0L
    else
        store s Body start
        store s BodyEnd (start + size)
        start + size

/// The tag at `at`, or -1 at the end.
let private peek (at: int64) (limit: int64) : int64 = if at > 0L && at < limit then byte8 at else -1L

let private set32 (s: int64) (field: int64) (value: int64) : unit =
    if load s Info <> 0L then write32 (load s Info + field) value
let private set64 (s: int64) (field: int64) (value: int64) : unit =
    if load s Info <> 0L then store (load s Info) field value
let private setBlob (s: int64) (field: int64) (start: int64) (finish: int64) : unit =
    set32 s field (finish - start)
    set64 s (field + 8L) (if finish > start then start else 0L)

/// Append the decimal digits of `value`. Returns the address after them. Dividing by anything but a
/// constant could raise, which needs the heap.
let private decimal (at: int64) (value: int64) : int64 =
    let mutable finish = at + 1L
    let mutable rest = value / 10L
    while rest > 0L do
        finish <- finish + 1L
        rest <- rest / 10L
    let mutable p = finish
    rest <- value
    while p > at do
        p <- p - 1L
        ptrWrite8 p (int (48L + rest % 10L))
        rest <- rest / 10L
    finish

/// Turn the object identifier in the body into dotted text, and store its address in a field.
let private identifier (s: int64) (field: int64) : unit =
    let start = body s
    let finish = bodyEnd s
    require s (finish > start && byte8 (finish - 1L) < 0x80L)
    if load s Bad = 0L then
        if load s Info = 0L then
            // An arc of n bytes has at most 3n digits and a dot; the first one makes two arcs.
            store s Text (load s Text + 4L * (finish - start) + 4L)
        else
            let text = load s Text
            let mutable p = text
            let mutable at = start
            while at < finish do
                let mutable arc = 0L
                let mutable more = true
                while more do
                    let b = byte8 at
                    require s (arc < (1L <<< 55) && (arc <> 0L || b <> 0x80L))
                    arc <- if load s Bad = 0L then (arc <<< 7) ||| (b &&& 0x7FL) else 0L
                    at <- at + 1L
                    more <- b >= 0x80L
                if p = text then
                    let root = if arc < 40L then 0L elif arc < 80L then 1L else 2L
                    p <- decimal p root
                    arc <- arc - 40L * root
                ptrWrite8 p 46
                p <- decimal (p + 1L) arc
            ptrWrite8 p 0
            set64 s field text
            store s Text (p + 1L)

/// An AlgorithmIdentifier
let private algorithm (s: int64) (at: int64) (limit: int64) (field: int64) : int64 =
    let next = element s at limit 0x30L
    let finish = bodyEnd s
    let parameters = element s (body s) finish 0x06L
    identifier s field
    setBlob s (field + 8L) parameters finish
    next

/// A BIT STRING as a CRYPT_BIT_BLOB. `tag` differs for the implicit ones.
let private bits (s: int64) (at: int64) (limit: int64) (tag: int64) (field: int64) : int64 =
    let next = element s at limit tag
    let start = body s
    let unused = if bodyEnd s > start then byte8 start else 8L
    require s (unused < 8L && (unused = 0L || bodyEnd s > start + 1L))
    if load s Bad = 0L then
        setBlob s field (start + 1L) (bodyEnd s)
        set32 s (field + 16L) unused
    next

let private digits (s: int64) (at: int64) : int64 =
    let tens = byte8 at - 48L
    let ones = byte8 (at + 1L) - 48L
    require s (tens >= 0L && tens <= 9L && ones >= 0L && ones <= 9L)
    tens * 10L + ones

/// A UTCTime or GeneralizedTime as a FILETIME
let private time (s: int64) (at: int64) (limit: int64) (field: int64) : int64 =
    let tag = peek at limit
    let next = element s at limit (if tag = 0x18L then 0x18L else 0x17L)
    let start = body s
    let size = bodyEnd s - start
    require s (size = (if tag = 0x18L then 15L else 13L))
    if load s Bad = 0L then
        require s (byte8 (start + size - 1L) = 0x5AL)
        let short = digits s start
        let year =
            if tag = 0x18L then short * 100L + digits s (start + 2L)
            elif short >= 50L then 1900L + short
            else 2000L + short
        let p = start + size - 11L
        let month = digits s p
        let day = digits s (p + 2L)
        let hour = digits s (p + 4L)
        let minute = digits s (p + 6L)
        let second = digits s (p + 8L)
        let leap = year % 4L = 0L && (year % 100L <> 0L || year % 400L = 0L)
        let days =
            if month = 2L then (if leap then 29L else 28L)
            elif month = 4L || month = 6L || month = 9L || month = 11L then 30L
            else 31L
        require s (year >= 1601L && month >= 1L && month <= 12L && day >= 1L && day <= days
                   && hour <= 23L && minute <= 59L && second <= 59L)
        if load s Bad = 0L then
            // Days since 1601-01-01, counting years from March.
            let y = if month <= 2L then year - 1L else year
            let m = if month <= 2L then month + 9L else month - 3L
            let count = 365L * y + y / 4L - y / 100L + y / 400L + (153L * m + 2L) / 5L + day - 584695L
            set64 s field ((((count * 24L + hour) * 60L + minute) * 60L + second) * 10000000L)
    next

/// The serial number: least significant byte first, without a leading zero
let private serial (s: int64) (at: int64) (limit: int64) : int64 =
    let next = element s at limit 0x02L
    let start = body s
    let size = bodyEnd s - start
    require s (size > 0L && size <= 64L)
    if load s Bad = 0L then
        if load s Info = 0L then store s Text (load s Text + size)
        else
            let count = if size > 1L && byte8 start = 0L then size - 1L else size
            let text = load s Text
            let mutable i = 0L
            while i < count do
                ptrWrite8 (text + i) (ptrRead8 (start + size - 1L - i))
                i <- i + 1L
            setBlob s InfoSerial text (text + count)
            store s Text (text + count)
    next

let private extension (s: int64) (at: int64) (limit: int64) : int64 =
    let next = element s at limit 0x30L
    let finish = bodyEnd s
    let field = ContextExtensions - ContextInfo + ExtensionBytes * load s Extensions
    let mutable p = element s (body s) finish 0x06L
    identifier s field
    if peek p finish = 0x01L then
        p <- element s p finish 0x01L
        require s (bodyEnd s - body s = 1L)
        if load s Bad = 0L then
            let value = byte8 (body s)
            require s (value = 0L || value = 0xFFL)
            set32 s (field + 8L) (if value = 0L then 0L else 1L)
    p <- element s p finish 0x04L
    require s (p = finish)
    setBlob s (field + 16L) (body s) (bodyEnd s)
    store s Extensions (load s Extensions + 1L)
    next

/// Walk a certificate. With `info` = 0 this measures: Extensions and Text receive the number of
/// extensions and the room for text. Otherwise it fills in the CERT_INFO and what follows it, with
/// the text from `text`. Returns whether the certificate is well formed.
let private walk (s: int64) (der: int64) (size: int64) (info: int64) (text: int64) : bool =
    store s Bad 0L
    store s Info info
    store s Text text
    store s Extensions 0L
    let limit = der + size
    require s (element s der limit 0x30L = limit)
    let outer = element s (body s) limit 0x30L
    let finish = bodyEnd s
    let mutable p = body s
    if peek p finish = 0xA0L then
        let next = element s p finish 0xA0L
        require s (element s (body s) next 0x02L = next && bodyEnd s - body s = 1L)
        if load s Bad = 0L then
            require s (byte8 (body s) <= 2L)
            set32 s 0L (byte8 (body s))
        p <- next
    p <- serial s p finish
    p <- algorithm s p finish InfoSignature
    let issuer = p
    p <- element s p finish 0x30L
    setBlob s InfoIssuer issuer p
    let validity = element s p finish 0x30L
    p <- time s (body s) validity InfoNotBefore
    p <- time s p validity InfoNotAfter
    require s (p = validity)
    p <- element s validity finish 0x30L
    setBlob s InfoSubject validity p
    let keyEnd = element s p finish 0x30L
    p <- algorithm s (body s) keyEnd InfoKeyAlgorithm
    p <- bits s p keyEnd 0x03L InfoKey
    require s (p = keyEnd)
    if peek p finish = 0x81L then p <- bits s p finish 0x81L InfoIssuerId
    if peek p finish = 0x82L then p <- bits s p finish 0x82L InfoSubjectId
    if peek p finish = 0xA3L then
        let next = element s p finish 0xA3L
        require s (element s (body s) next 0x30L = next)
        p <- body s
        while load s Bad = 0L && p < next do p <- extension s p next
        p <- next
    require s (p = finish)
    // The signature: its algorithm must repeat the one above, but only the service looks further.
    let mutable q = element s outer limit 0x30L
    q <- element s q limit 0x03L
    require s (q = limit)
    set32 s InfoExtensionCount (load s Extensions)
    if info <> 0L && load s Extensions > 0L then
        set64 s InfoExtensionArray (info + ContextExtensions - ContextInfo)
    load s Bad = 0L

// --- objects -------------------------------------------------------------------

let private track (s: int64) (kind: int64) (size: int64) : int64 =
    let o = alloc size
    if o <> 0L then
        store o Kind kind
        store o Next (load s Objects)
        store s Objects o
    o

let private destroy (s: int64) (o: int64) : unit =
    let mutable link = s + Objects
    while ptrRead64 link <> o && ptrRead64 link <> 0L do link <- ptrRead64 link + Next
    if ptrRead64 link = o then
        ptrWrite64 link (load o Next)
        free o |> ignore

/// `o` if it is an object of this kind, else 0.
let private known (s: int64) (o: int64) (kind: int64) : int64 =
    let mutable at = load s Objects
    while at <> 0L && at <> o do at <- load at Next
    if at <> 0L && load at Kind = kind then at else 0L

/// The object behind a handle that the application still holds, else 0.
let private held (s: int64) (handle: int64) (kind: int64) : int64 =
    let o = known s (handle - Handle) kind
    if o <> 0L && load o Refs > 0L then o else 0L

/// A store stays usable through the contexts that still name it.
let private openStore (s: int64) (handle: int64) : int64 =
    let o = known s handle KindStore
    if o <> 0L && (load o Refs > 0L || load o Pins > 0L) then o else 0L

let private hold (context: int64) : unit =
    let owner = load context Store
    if load context Refs = 0L && owner <> 0L then store owner Pins (load owner Pins + 1L)
    store context Refs (load context Refs + 1L)

/// Free a store that nothing refers to any more.
let private settle (s: int64) (o: int64) : unit =
    if load o Refs = 0L && load o Pins = 0L then
        let mutable context = load o First
        while context <> 0L do
            let next = load context NextMember
            destroy s context
            context <- next
        destroy s o

let private drop (s: int64) (context: int64) : unit =
    store context Refs (load context Refs - 1L)
    if load context Refs = 0L then
        let owner = load context Store
        if load context Member = 0L then destroy s context
        if owner <> 0L then
            store owner Pins (load owner Pins - 1L)
            settle s owner

let private derOf (context: int64) : int64 = load context (Handle + PublicDer)
let private sizeOf (context: int64) : int64 = read32 (context + Handle + PublicSize)
let private infoOf (context: int64) : int64 = context + ContextInfo

let private sameCert (a: int64) (b: int64) : bool = equal (derOf a) (sizeOf a) (derOf b) (sizeOf b)
let private issuedBy (subject: int64) (issuer: int64) : bool =
    sameBlob (infoOf subject + InfoIssuer) (infoOf issuer + InfoSubject)

/// A context without a store or references, or a negated error.
let private makeContext (s: int64) (der: int64) (size: int64) : int64 =
    if der = 0L || size <= 0L then InvalidArgument
    elif size > MaxCertBytes || not (walk s der size 0L 0L) then Corrupt
    else
        let extensions = ExtensionBytes * load s Extensions
        let context = track s KindContext (ContextExtensions + extensions + size + load s Text)
        if context = 0L then NoMemory
        else
            let own = context + ContextExtensions + extensions
            copy own der size
            // Reads the copy, so the text fits even if the caller changes its buffer.
            if not (walk s own size (infoOf context) (own + size)) then
                destroy s context
                Corrupt
            else
                write32 (context + Handle) 1L // X509_ASN_ENCODING
                store context (Handle + PublicDer) own
                write32 (context + Handle + PublicSize) size
                store context (Handle + PublicInfo) (infoOf context)
                context

let private append (s: int64) (owner: int64) (context: int64) : unit =
    store s LastSeq (load s LastSeq + 1L)
    store context Seq (load s LastSeq)
    store context Store owner
    store context Member 1L
    store context (Handle + PublicStore) owner
    if load owner Last = 0L then store owner First context
    else store (load owner Last) NextMember context
    store owner Last context

let private unlink (owner: int64) (context: int64) : unit =
    let mutable before = 0L
    let mutable at = load owner First
    while at <> 0L && at <> context do
        before <- at
        at <- load at NextMember
    if at <> 0L then
        if before = 0L then store owner First (load at NextMember)
        else store before NextMember (load at NextMember)
        if load owner Last = at then store owner Last before
        store at NextMember 0L
        store at Member 0L

let private memberLike (owner: int64) (context: int64) : int64 =
    let mutable at = load owner First
    while at <> 0L && not (sameCert at context) do at <- load at NextMember
    at

// --- service calls -------------------------------------------------------------

let private argument (s: int64) (index: int64) (value: int64) : unit = write32 (s + Page + 4L * index) value
let private reply (s: int64) (index: int64) : int64 = read32 (s + Page + 4L * index)

let private ask (s: int64) (op: int64) : int64 = resource Service op (s + Page) PageBytes

/// How many roots the process is granted, or AccessDenied.
let private rootCount (s: int64) : int64 =
    if ask s OpInfo <> 8L || reply s 0L <> Version || reply s 1L = 0L || reply s 1L > MaxRoots then AccessDenied
    else reply s 1L

/// A new context for a granted root.
let private readRoot (s: int64) (index: int64) : int64 =
    let mutable buffer = 0L
    let mutable total = 0L
    let mutable offset = 0L
    let mutable result = 0L
    while result = 0L && (total = 0L || offset < total) do
        argument s 0L index
        argument s 1L offset
        let got = ask s OpRoot
        let size = reply s 0L
        let count = reply s 1L
        if got <= 8L || count <> got - 8L || size > MaxCertBytes || (total <> 0L && size <> total)
           || count > size - offset then result <- AccessDenied
        else
            if total = 0L then
                total <- size
                buffer <- alloc size
            if buffer = 0L then result <- NoMemory
            else
                copy (buffer + offset) (s + Page + 8L) count
                offset <- offset + count
    if result = 0L then result <- makeContext s buffer total
    if buffer <> 0L then free buffer |> ignore
    result

let private flush (s: int64) : bool =
    let fill = load s StageFill
    argument s 0L (load s StageTotal)
    argument s 1L (load s StageOffset)
    argument s 2L fill
    store s StageOffset (load s StageOffset + fill)
    store s StageFill 0L
    ask s OpStage = 0L

let private stageBytes (s: int64) (source: int64) (size: int64) : bool =
    let mutable ok = true
    let mutable done_ = 0L
    while ok && done_ < size do
        let room = PageBytes - 12L - load s StageFill
        let count = if size - done_ < room then size - done_ else room
        copy (s + Page + 12L + load s StageFill) (source + done_) count
        store s StageFill (load s StageFill + count)
        done_ <- done_ + count
        if load s StageFill = PageBytes - 12L then ok <- flush s
    ok

/// Verify the pool, leaf first, for a host of `hostSize` UTF-16 units already known to be ASCII.
/// Returns the verdict and leaves the reply in the page, or AccessDenied.
let private judge (s: int64) (host: int64) (hostSize: int64) (flags: int64) : int64 =
    let count = load s PoolCount
    let mutable total = 0L
    let mutable i = 0L
    while i < count do
        total <- total + 4L + sizeOf (load s (Pool + 8L * i))
        i <- i + 1L
    if total > MaxStaged then Untrusted
    else
        store s StageTotal total
        store s StageOffset 0L
        store s StageFill 0L
        let mutable ok = true
        i <- 0L
        while ok && i < count do
            let context = load s (Pool + 8L * i)
            // cbCertEncoded is itself a little-endian length.
            ok <- stageBytes s (context + Handle + PublicSize) 4L && stageBytes s (derOf context) (sizeOf context)
            i <- i + 1L
        if ok && load s StageFill > 0L then ok <- flush s
        if not ok then AccessDenied
        else
            argument s 0L total
            argument s 1L count
            argument s 2L hostSize
            argument s 3L flags
            i <- 0L
            while i < hostSize do
                ptrWrite8 (s + Page + 16L + i) (ptrRead16 (host + 2L * i))
                i <- i + 1L
            let got = ask s OpVerify
            let verdict = reply s 0L
            let path = reply s 2L
            if got < 12L || path > count || got <> 12L + 4L * path || verdict < Trusted || verdict > WrongUsage
               || (verdict = Trusted && path = 0L) then AccessDenied
            else verdict

// --- stores --------------------------------------------------------------------

/// A memory store, or with `roots` a snapshot of the granted roots.
[<UnmanagedCallersOnly(EntryPoint = "RbtCertOpenStore")>]
let openAny (s: int64) (roots: int64) : int64 =
    let count = if roots = 0L then 0L else rootCount s
    if count < 0L then count
    else
        let o = track s KindStore StoreBytes
        if o = 0L then NoMemory
        else
            store o ReadOnly roots
            let mutable result = o
            let mutable index = 0L
            while result > 0L && index < count do
                let context = readRoot s index
                if context < 0L then result <- context else append s o context
                index <- index + 1L
            if result > 0L then store o Refs 1L else settle s o
            result

[<UnmanagedCallersOnly(EntryPoint = "RbtCertDuplicateStore")>]
let duplicateStore (s: int64) (handle: int64) : int64 =
    let o = openStore s handle
    if o = 0L then InvalidHandle
    else
        store o Refs (load o Refs + 1L)
        o

/// Contexts always keep their store's memory. With `check`, report whether any did.
[<UnmanagedCallersOnly(EntryPoint = "RbtCertCloseStore")>]
let closeStore (s: int64) (handle: int64) (check: int64) : int64 =
    let o = known s handle KindStore
    if o = 0L || load o Refs = 0L then InvalidHandle
    else
        store o Refs (load o Refs - 1L)
        let pending = load o Refs = 0L && load o Pins > 0L
        settle s o
        if check <> 0L && pending then PendingClose else 0L

// Find types
let [<Literal>] FindAny = 0L
let [<Literal>] FindIssuerName = 0x20004L
let [<Literal>] FindSubjectName = 0x20007L
let [<Literal>] FindSubjectCert = 0xB0000L
let [<Literal>] FindIssuerOf = 0xC0000L
let [<Literal>] FindExisting = 0xD0000L

let private matches (context: int64) (kind: int64) (wanted: int64) : bool =
    let info = infoOf context
    if kind = FindAny then true
    elif kind = FindIssuerName then sameBlob (info + InfoIssuer) wanted
    elif kind = FindSubjectName then sameBlob (info + InfoSubject) wanted
    elif kind = FindSubjectCert then
        sameBlob (info + InfoIssuer) (wanted + InfoIssuer) && sameBlob (info + InfoSerial) (wanted + InfoSerial)
    elif kind = FindIssuerOf then issuedBy wanted context
    else sameCert context wanted

/// The next match after `previous`, which is always released.
[<UnmanagedCallersOnly(EntryPoint = "RbtCertFind")>]
let find (s: int64) (handle: int64) (kind: int64) (para: int64) (previous: int64) : int64 =
    let o = openStore s handle
    let before = if previous = 0L then 0L else held s previous KindContext
    let byContext = kind = FindIssuerOf || kind = FindExisting
    let wanted = if byContext then held s para KindContext else para
    let result =
        if o = 0L then InvalidHandle
        elif previous <> 0L && (before = 0L || load before Store <> o) then InvalidArgument
        elif not (kind = FindAny || kind = FindIssuerName || kind = FindSubjectName || kind = FindSubjectCert || byContext)
        then InvalidArgument
        elif kind <> FindAny && wanted = 0L then InvalidArgument
        else
            // By position, so that the walk survives deleting `previous`.
            let after = if before = 0L then 0L else load before Seq
            let mutable at = load o First
            while at <> 0L && (load at Seq <= after || not (matches at kind wanted)) do at <- load at NextMember
            if at = 0L then NotFound
            else
                hold at
                at + Handle
    if before <> 0L then drop s before
    result

// Dispositions
let [<Literal>] AddNew = 1L
let [<Literal>] AddUseExisting = 2L
let [<Literal>] AddReplaceExisting = 3L
let [<Literal>] AddAlways = 4L

/// Add a copy of a certificate to a memory store. With `want`, return a context for it, else 0.
/// Two entries are the same only if all their bytes are, so replacing one keeps it.
[<UnmanagedCallersOnly(EntryPoint = "RbtCertAdd")>]
let add (s: int64) (handle: int64) (der: int64) (size: int64) (disposition: int64) (want: int64) : int64 =
    let o = openStore s handle
    if o = 0L then InvalidHandle
    elif load o ReadOnly <> 0L then StoreDenied
    elif disposition < AddNew || disposition > AddAlways then InvalidArgument
    else
        let context = makeContext s der size
        let existing = if context < 0L || disposition = AddAlways then 0L else memberLike o context
        if context < 0L then context
        elif existing <> 0L && disposition = AddNew then
            destroy s context
            Exists
        else
            if existing <> 0L then destroy s context else append s o context
            let result = if existing <> 0L then existing else context
            if want = 0L then 0L
            else
                hold result
                result + Handle

/// Take a certificate out of its store. The context is released even on failure.
[<UnmanagedCallersOnly(EntryPoint = "RbtCertDelete")>]
let delete (s: int64) (handle: int64) : int64 =
    let context = held s handle KindContext
    if context = 0L then InvalidArgument
    else
        let owner = load context Store
        let result =
            if owner = 0L then InvalidArgument
            elif load owner ReadOnly <> 0L then StoreDenied
            else
                if load context Member <> 0L then unlink owner context
                0L
        drop s context
        result

// --- contexts ------------------------------------------------------------------

[<UnmanagedCallersOnly(EntryPoint = "RbtCertCreateContext")>]
let createContext (s: int64) (der: int64) (size: int64) : int64 =
    let context = makeContext s der size
    if context < 0L then context
    else
        hold context
        context + Handle

[<UnmanagedCallersOnly(EntryPoint = "RbtCertDuplicateContext")>]
let duplicateContext (s: int64) (handle: int64) : int64 =
    let context = held s handle KindContext
    if context = 0L then InvalidArgument
    else
        hold context
        handle

[<UnmanagedCallersOnly(EntryPoint = "RbtCertFreeContext")>]
let freeContext (s: int64) (handle: int64) : int64 =
    let context = held s handle KindContext
    if context = 0L then InvalidArgument
    else
        drop s context
        0L

/// Whether two CERT_INFOs have the same issuer and serial number
[<UnmanagedCallersOnly(EntryPoint = "RbtCertSameId")>]
let sameId (a: int64) (b: int64) : int64 =
    if sameBlob (a + InfoIssuer) (b + InfoIssuer) && sameBlob (a + InfoSerial) (b + InfoSerial) then 1L else 0L

[<UnmanagedCallersOnly(EntryPoint = "RbtCertSameBlob")>]
let sameName (a: int64) (b: int64) : int64 = if sameBlob a b then 1L else 0L

// --- chains --------------------------------------------------------------------

let private poolAt (s: int64) (index: int64) : int64 = load s (Pool + 8L * index)

/// Pool the certificates of a store that carry the name `subject` was issued under.
let private poolIssuers (s: int64) (subject: int64) (o: int64) : unit =
    let mutable at = if o = 0L then 0L else load o First
    while at <> 0L && load s PoolCount < PoolMax do
        if issuedBy subject at then
            let count = load s PoolCount
            let mutable i = 0L
            while i < count && not (sameCert (poolAt s i) at) do i <- i + 1L
            if i = count then
                store s (Pool + 8L * count) at
                store s PoolCount (count + 1L)
        at <- load at NextMember

let private releaseChain (s: int64) (chain: int64) : unit =
    let count = load chain ElementCount
    let mutable i = 0L
    while i < count do
        drop s (load chain (Elements + ElementBytes * i + 8L) - Handle)
        i <- i + 1L
    destroy s chain

/// Put a context, which the chain now holds, at the end of the chain.
let private addElement (chain: int64) (context: int64) (error: int64) (info: int64) : unit =
    let count = load chain ElementCount
    let e = chain + Elements + ElementBytes * count
    write32 e ElementBytes
    store e 8L (context + Handle)
    write32 (e + 16L) error
    write32 (e + 20L) info
    store chain (ElementArray + 8L * count) e
    store chain ElementCount (count + 1L)

/// Build the chain for a leaf from the granted roots, the certificates of its own store and those
/// of `additional`. An untrusted chain holds the leaf alone: only a verified path is ever shown.
/// `revocation` is not 0 if the caller asked for a revocation check, which is not possible here.
[<UnmanagedCallersOnly(EntryPoint = "RbtCertGetChain")>]
let getChain (s: int64) (handle: int64) (additional: int64) (flags: int64) (revocation: int64) : int64 =
    let leaf = held s handle KindContext
    let extra = if additional = 0L then 0L else openStore s additional
    if leaf = 0L then InvalidArgument
    elif additional <> 0L && extra = 0L then InvalidHandle
    else
        store s Pool leaf
        store s PoolCount 1L
        let mutable i = 0L
        while i < load s PoolCount do
            poolIssuers s (poolAt s i) extra
            poolIssuers s (poolAt s i) (load leaf Store)
            i <- i + 1L
        let verdict = judge s 0L 0L flags
        let chain = if verdict < 0L then verdict else track s KindChain ChainBytes
        if chain < 0L then chain
        elif chain = 0L then NoMemory
        else
            store chain Refs 1L
            store chain Verdict verdict
            store chain RevocationMask revocation
            let unknown = if revocation <> 0L then RevocationUnknown else 0L
            let mutable error = unknown
            let mutable result = chain
            if verdict = Trusted then
                let index = reply s 1L
                let count = reply s 2L
                i <- 0L
                while i < count do
                    let position = reply s (3L + i)
                    if position < load s PoolCount then
                        hold (poolAt s position)
                        addElement chain (poolAt s position) unknown NameMatchIssuer
                    else result <- AccessDenied
                    i <- i + 1L
                store chain PathCount (load chain ElementCount)
                // Overwrites the page.
                let root = if result < 0L then result else readRoot s index
                if root < 0L then result <- root
                elif count = 1L && sameCert root leaf then
                    destroy s root
                    write32 (chain + Elements + 20L) SelfSigned
                else
                    hold root
                    addElement chain root 0L SelfSigned
            else
                error <- error ||| (if verdict = WrongUsage then NotValidForUsage else PartialChain)
                hold leaf
                addElement chain leaf error 0L
                store chain PathCount 1L
            if result < 0L then
                releaseChain s chain
                result
            else
                let context = chain + Handle
                write32 context 72L
                write32 (context + 4L) error
                write32 (context + 12L) 1L
                store context 16L (chain + SimpleArray)
                store chain SimpleArray (chain + Simple)
                write32 (chain + Simple) 40L
                write32 (chain + Simple + 4L) error
                write32 (chain + Simple + 12L) (load chain ElementCount)
                store chain (Simple + 16L) (chain + ElementArray)
                context

[<UnmanagedCallersOnly(EntryPoint = "RbtCertDuplicateChain")>]
let duplicateChain (s: int64) (handle: int64) : int64 =
    let chain = held s handle KindChain
    if chain = 0L then InvalidArgument
    else
        store chain Refs (load chain Refs + 1L)
        handle

[<UnmanagedCallersOnly(EntryPoint = "RbtCertFreeChain")>]
let freeChain (s: int64) (handle: int64) : int64 =
    let chain = held s handle KindChain
    if chain = 0L then InvalidArgument
    else
        store chain Refs (load chain Refs - 1L)
        if load chain Refs = 0L then releaseChain s chain
        0L

/// The length of a host name that the service can judge, or -1.
let private hostLength (host: int64) : int64 =
    let mutable size = 0L
    let mutable c = int64 (ptrRead16 host) &&& 0xFFFFL
    while c > 0x20L && c < 0x7FL && size < 254L do
        size <- size + 1L
        c <- int64 (ptrRead16 (host + 2L * size)) &&& 0xFFFFL
    if c = 0L && size > 0L && size < 254L then size else -1L

/// Judge a chain again, now for a host unless `host` is 0. Returns 0 or the policy's error. This
/// asks the service each time, so a chain is worth nothing once the grant is revoked.
[<UnmanagedCallersOnly(EntryPoint = "RbtCertPolicy")>]
let policy (s: int64) (handle: int64) (host: int64) (ignored: int64) : int64 =
    let chain = held s handle KindChain
    let size = if host = 0L then 0L else hostLength host
    if chain = 0L then InvalidArgument
    elif load chain Verdict = WrongUsage then UsageMismatch
    elif load chain Verdict <> Trusted then Chaining
    elif size < 0L then NameMismatch
    else
        let count = load chain PathCount
        let mutable i = 0L
        while i < count do
            store s (Pool + 8L * i) (load chain (Elements + ElementBytes * i + 8L) - Handle)
            i <- i + 1L
        store s PoolCount count
        let verdict = judge s host size 0L
        let mask = load chain RevocationMask
        if verdict = Trusted then (if (ignored &&& mask) = mask then 0L else RevocationOffline)
        elif verdict = WrongName then NameMismatch
        elif verdict = WrongUsage then UsageMismatch
        elif verdict = Untrusted then Chaining
        else UntrustedRoot

/// Free everything, whoever still refers to it: the DLL is being unloaded.
[<UnmanagedCallersOnly(EntryPoint = "RbtCertTeardown")>]
let teardown (s: int64) : int64 =
    while load s Objects <> 0L do
        let o = load s Objects
        store s Objects (load o Next)
        free o |> ignore
    0L
