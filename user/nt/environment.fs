module NtEnvironment

open Units

[<Measure>] type private va

let private userStart = 0x8000000000L<va>
let private userEnd = 0x8040000000L<va>
let private environment = 0x8000050000L<va>
// Win2003 AMD64 TEB.GdiBatchCount is at +0x1740, beyond the NT_TIB page.
let private peb = 2 * pageBytes
let private parameters = peb + pageBytes
let private tls = parameters + pageBytes
let environmentSize = tls + pageBytes
let private tlsData = 16<bytes>
let private parametersHeader = 0x448<bytes>
let private terminator = 2<bytes>

let private vaLength (size: int64<bytes>) : int64<va> = size * 1L<va/bytes>

let private address (offset: int<bytes>) : int64<va> =
    environment + vaLength (bytesI64 offset)

let private isPageAligned (value: int64<va>) : bool =
    value % vaLength (pagesToBytes 1<pages>) = 0L<va>

let private store (buffer: byte[]) (offset: int<bytes>) (width: int<bytes>) (value: int64) : unit =
    let mutable i = 0<bytes>
    while i < width do
        buffer.[int (offset + i)] <- byte ((value >>> (8 * int i)) &&& 255L)
        i <- i + 1<bytes>

let private storePointer (buffer: byte[]) (offset: int<bytes>) (value: int64<va>) : unit =
    store buffer offset 8<bytes> (int64 value)

let private copy (target: byte[]) (offset: int<bytes>) (source: byte[]) (length: int<bytes>) : unit =
    let mutable i = 0<bytes>
    while i < length do
        target.[int (offset + i)] <- source.[int i]
        i <- i + 1<bytes>

let private isUtf16 (source: byte[]) (length: int<bytes>) : bool =
    let mutable i = 0<bytes>
    let mutable needLow = false
    let mutable valid = length % 2<bytes> = 0<bytes>
    while valid && i < length do
        let code = int source.[int i] ||| (int source.[int (i + 1<bytes>)] <<< 8)
        let low = code >= 0xDC00 && code <= 0xDFFF
        valid <- code <> 0 && low = needLow
        needLow <- code >= 0xD800 && code <= 0xDBFF
        i <- i + 2<bytes>
    valid && not needLow

let private storeString (buffer: byte[]) (descriptor: int<bytes>) (start: int<bytes>)
                        (source: byte[]) (length: int<bytes>) : unit =
    store buffer descriptor 2<bytes> (int64 length)
    store buffer (descriptor + 2<bytes>) 2<bytes> (int64 (length + terminator))
    storePointer buffer (descriptor + 8<bytes>) (address start)
    copy buffer start source length

/// The caller maps the startup block privately, points GS at the first page,
/// and leaves an unmapped guard immediately below the granted stack.
/// Strings are unterminated UTF-16LE; the buffer supplies their terminators.
let buildWithStack (stackPages: int<pages>) (image: int64) (stackTop: int64) (pid: int) (tid: int)
          (path: byte[]) (command: byte[]) (template: byte[]) (zero: int<bytes>) : byte[] =
    let imageVa = image * 1L<va>
    let stackTopVa = stackTop * 1L<va>
    let imageSpan = vaLength (pagesToBytes 16<pages>)
    let stackSpan = vaLength (pagesToBytes stackPages)
    let guardSpan = stackSpan + vaLength (pagesToBytes 1<pages>)
    let environmentEnd = address environmentSize
    let pathLength = path.Length * 1<bytes>
    let commandLength = command.Length * 1<bytes>
    let templateLength = template.Length * 1<bytes>
    let stringRoom = pageBytes - parametersHeader - 2 * terminator
    let tlsRoom = pageBytes - tlsData
    if stackPages <= 0<pages> || pid <= 0 || tid <= 0 || imageVa < userStart || imageVa > userEnd - imageSpan
       || not (isPageAligned imageVa) || stackTopVa < environmentEnd + guardSpan
       || stackTopVa > userEnd || not (isPageAligned stackTopVa)
       || pathLength > stringRoom || commandLength > stringRoom - pathLength
       || templateLength > tlsRoom || zero < 0<bytes> || zero > tlsRoom - templateLength then
        [||]
    else
        let imageEnd = imageVa + imageSpan
        let guardBase = stackTopVa - guardSpan
        if (imageVa < environmentEnd && environment < imageEnd)
           || (imageVa < stackTopVa && guardBase < imageEnd)
           || not (isUtf16 path pathLength) || not (isUtf16 command commandLength) then
            [||]
        else
            let buffer: byte[] = Array.zeroCreate (int environmentSize)
            // NT_TIB and the first page of the x64 TEB.
            storePointer buffer 0x08<bytes> stackTopVa
            storePointer buffer 0x10<bytes> (stackTopVa - stackSpan)
            storePointer buffer 0x30<bytes> environment
            store buffer 0x40<bytes> 8<bytes> (int64 pid)
            store buffer 0x48<bytes> 8<bytes> (int64 tid)
            storePointer buffer 0x58<bytes> (address tls)
            storePointer buffer 0x60<bytes> (address peb)
            // PEB.ImageBaseAddress and PEB.ProcessParameters.
            storePointer buffer (peb + 0x10<bytes>) imageVa
            storePointer buffer (peb + 0x20<bytes>) (address parameters)
            // Normalized RTL_USER_PROCESS_PARAMETERS uses absolute pointers.
            let pathStart = parameters + parametersHeader
            let commandStart = pathStart + pathLength + terminator
            let parametersLength = commandStart + commandLength + terminator - parameters
            store buffer parameters 4<bytes> (int64 pageBytes)
            store buffer (parameters + 4<bytes>) 4<bytes> (int64 parametersLength)
            store buffer (parameters + 8<bytes>) 4<bytes> 1L
            storeString buffer (parameters + 0x60<bytes>) pathStart path pathLength
            storeString buffer (parameters + 0x70<bytes>) commandStart command commandLength
            // Static TLS vector slot zero and its 16-byte-aligned data block.
            // The fresh zeroed page already supplies the requested zero fill.
            storePointer buffer tls (address (tls + tlsData))
            copy buffer (tls + tlsData) template templateLength
            buffer

let build image top pid tid path command template zero =
    buildWithStack 4<pages> image top pid tid path command template zero
