/// Flat EL0 executable format shared by the static packager and the freestanding loader.
/// Each process sees the same virtual layout. The metadata page is never copied to EL0.
module ArmUserLayout

[<Literal>]
let ImageBase = 0x4000020000UL
[<Literal>]
let HeaderBytes = 16UL
[<Literal>]
let TextLimit = 0x8000UL
[<Literal>]
let ImageBytes = 0xA000UL
[<Literal>]
let ImageStride = 0xB000UL
[<Literal>]
let ClientMarker = 0x3156304C45544252UL  // RBTEL0V1
[<Literal>]
let ServiceMarker = 0x3256304C45544252UL // RBTEL0V2

/// The header precedes compiled F#, which is followed by the runtime. Neither may be empty.
let validSizes (textEnd: uint64) (programBytes: uint64) : bool =
    ((textEnd ||| programBytes) &&& 3UL) = 0UL
    && textEnd > HeaderBytes && textEnd <= TextLimit
    && programBytes > 0UL && programBytes < textEnd - HeaderBytes

let validEntries (textEnd: uint64) (programBytes: uint64) (runtime: uint64) (main: uint64) : bool =
    let start = ImageBase + HeaderBytes
    let split = start + programBytes
    validSizes textEnd programBytes
    && ((runtime ||| main) &&& 3UL) = 0UL
    && main >= start && main < split
    && runtime >= split && runtime < ImageBase + textEnd

// FNV-1a for identifying the bytes copied at launch, not authentication or authority.
[<Literal>]
let Initial = 14695981039346656037UL
let update (hash: uint64) (octet: uint64) : uint64 = (hash ^^^ octet) * 1099511628211UL
