module VirglAdmission

// The two admission rules between the broker (server.fs) and its translator (Program.fs),
// compiled into both. They are pure and grant nothing. The version only excludes a peer
// that was built for another protocol: no feature follows from it.

// ---- READY -------------------------------------------------------------------
// The translator's first message, which has no answer and no payload.

let readyTag = 6u
let protocolVersion = 3u

let isReady (tag: uint32) (epoch: uint32) (serial: uint32) (value: uint32) (size: int) : bool =
    tag = readyTag && epoch = 0u && serial = 0u && value = protocolVersion && size = 0

// ---- OPEN answer -------------------------------------------------------------
// The backend in the low byte, then what the lane's provider vouches for: 0x100 stencil and
// 0x200 descriptors. All other bits are zero. The calibration's verdict is never in it.

/// Verified VirGL hardware, the only backend that a lane may have.
let hardwareBackend = 2u

let providerStencil = 0x1
let providerDescriptors = 0x2 // at least 24 descriptors
let private providerBits = 0x3

let isProvider (profile: int) : bool = profile >= 0 && profile <= providerBits

/// The value of the answer, or 0, which openProfile refuses, if this is no provider's profile.
let openAnswer (profile: int) : uint32 =
    if isProvider profile then hardwareBackend ||| (uint32 profile <<< 8) else 0u

/// The provider's profile in an answer with this value and payload size, or -1 if it is invalid.
let openProfile (value: uint32) (size: int) : int =
    if size = 0 && (value &&& 0xFFu) = hardwareBackend && (value >>> 8) <= uint32 providerBits
    then int (value >>> 8)
    else -1
