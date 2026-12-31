/// Admission of the immutable pair packaged by tools/osimg/arm64.fsx. The caller owns the same
/// two full extents from the kernel image on every launch; EL0 never supplies a source address.
module ArmUserImage

open ArmUserLayout

let private read (at: uint64) : uint64 =
    uint64 (Addr.kRd64 (Addr.kvaOfPaddr (Addr.paddrOf (int64 at))) 0<bytes>)

let private write (at: uint64) (value: uint64) : unit =
    Addr.kWr64 (Addr.kvaOfPaddr (Addr.paddrOf (int64 at))) 0<bytes> (int64 value)

let serviceSource (client: uint64) : uint64 = client + ImageStride

let fingerprint (image: uint64) : uint64 =
    let mutable hash = Initial
    let mutable offset = 0UL
    while offset < ImageBytes do
        let mutable word = read (image + offset)
        let mutable left = 8
        while left > 0 do
            hash <- update hash (word &&& 255UL)
            word <- word >>> 8
            left <- left - 1
        offset <- offset + 8UL
    hash

let private valid (image: uint64) (marker: uint64) : bool =
    let meta = image + ImageBytes
    let textEnd = read meta
    if read (meta + 16UL) <> marker
       || not (validEntries textEnd (read (meta + 8UL)) (read image) (read (image + 8UL))) then false
    else
        let mutable i = textEnd
        let mutable clean = true
        while clean && i < TextLimit do
            clean <- Addr.kRd32 (Addr.kvaOfPaddr (Addr.paddrOf (int64 (image + i)))) 0<bytes> = 0
            i <- i + 4UL
        clean && read (meta + 24UL) = fingerprint image

/// A different runtime or data page alone does not make a different program.
let private distinctPrograms (client: uint64) (service: uint64) : bool =
    let size = read (client + ImageBytes + 8UL)
    if size <> read (service + ImageBytes + 8UL) then true
    else
        let mutable offset = HeaderBytes
        while offset < HeaderBytes + size
              && Addr.kRd32 (Addr.kvaOfPaddr (Addr.paddrOf (int64 (client + offset)))) 0<bytes>
                 = Addr.kRd32 (Addr.kvaOfPaddr (Addr.paddrOf (int64 (service + offset)))) 0<bytes> do
            offset <- offset + 4UL
        offset < HeaderBytes + size

/// Check the two descriptors before allocating, including the bootstrap bounds read by virt.S.
let admit (boot: uint64) : bool =
    let client = read (boot + 0x900UL)
    let service = serviceSource client
    client <> 0UL && (client &&& 0xFFFUL) = 0UL && client <= 0x8000000000UL - 2UL * ImageStride
    && read (client + ImageBytes) = read (boot + 0x938UL)
    && read (client + ImageBytes + 8UL) = read (boot + 0x940UL)
    && valid client ClientMarker && valid service ServiceMarker
    && read (client + ImageBytes + 24UL) <> read (service + ImageBytes + 24UL)
    && distinctPrograms client service

/// The PC checks and UART evidence use task-specific bounds. Measure the private copies before
/// either process runs and changes its data page, not the sources used to seed them.
let private record (at: uint64) (source: uint64) (copy: uint64) : unit =
    write at (read (source + ImageBytes))
    write (at + 8UL) (read (source + ImageBytes + 8UL))
    write (at + 16UL) (fingerprint copy)

let publish (boot: uint64) (clientCopy: uint64) (serviceCopy: uint64) : unit =
    let client = read (boot + 0x900UL)
    let service = serviceSource client
    write (boot + 0x8F8UL) service
    record (boot + 0xC00UL) client clientCopy
    record (boot + 0xC18UL) service serviceCopy
