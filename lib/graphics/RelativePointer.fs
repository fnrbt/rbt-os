/// Raw relative pointer capture for one physical seat. Pure transitions only:
/// the compositor supplies identities, clocks and its own policy decisions.
module RelativePointer

[<Literal>]
let Release = 0
[<Literal>]
let Acquire = 1
[<Literal>]
let Poll = 2

/// Distinguishes a live reply, even an idle one, from zero (capture lost).
[<Literal>]
let Live = 0x10000000

/// A client which stops polling loses the pointer after this long.
[<Literal>]
let LeaseUs = 1000000L

/// Capability code for X/Y motion, equal to INPUT_CAP_REL_XY in Input. This
/// module has no dependencies, so its checks can load it alone.
[<Literal>]
let RelativeXY = 1

// Lanes are bits of an int. A lane beyond them can never offer capture.
[<Literal>]
let private MaxLanes = 32

// One signed 14-bit field per axis in a poll reply.
[<Literal>]
let private Low = -8192
[<Literal>]
let private High = 8191

[<Struct>]
type State =
    { /// Bit set of open physical input lanes.
      Lanes: int
      /// The open lanes which announced a relative X/Y device. Zero means
      /// capture is unsupported.
      Sources: int
      /// Client lane, never zero while captured. Zero means no capture.
      Owner: int
      Slot: int
      Token: int
      Serial: int
      Dx: int
      Dy: int
      /// Monotonic microseconds.
      Deadline: int64
      /// Input timestamp of the acquisition. Older queued motion is not ours.
      Since: int64 }

/// Start with this many open physical lanes, none of which has announced a
/// relative device yet.
let create lanes =
    { Lanes = (if lanes <= 0 then 0 elif lanes >= MaxLanes then -1 else (1 <<< lanes) - 1)
      Sources = 0; Owner = 0; Slot = -1; Token = -1; Serial = -1
      Dx = 0; Dy = 0; Deadline = 0L; Since = 0L }

let active state = state.Owner <> 0

/// Forget the owner and every pending delta. Announced lanes stay available.
let revoke state =
    { state with Owner = 0; Slot = -1; Token = -1; Serial = -1; Dx = 0; Dy = 0; Deadline = 0L; Since = 0L }

let revokeSlot slot state = if active state && state.Slot = slot then revoke state else state

let private bit lane = if lane >= 0 && lane < MaxLanes then 1 <<< lane else 0

/// Whether this lane currently has a relative X/Y device.
let announced lane state = (state.Sources &&& bit lane) <> 0

// Losing the last source ends capture, whatever other lanes remain open.
let private withSources sources state =
    let next = { state with Sources = sources }
    if sources = 0 then revoke next else next

/// Apply a capability record: 1 on the lane's first attach, 0 on its last
/// detach. Repeats are harmless; unknown lanes, codes and values are ignored.
let announce lane code value state =
    let mask = state.Lanes &&& bit lane
    if mask = 0 || code <> RelativeXY then state
    elif value = 1 then { state with Sources = state.Sources ||| mask }
    elif value = 0 then withSources (state.Sources &&& ~~~mask) state
    else state

/// The lane's endpoint is gone, so nothing can announce on it again.
let sourceClosed lane state =
    let mask = bit lane
    withSources (state.Sources &&& ~~~mask) { state with Lanes = state.Lanes &&& ~~~mask }

let expired now state = active state && now >= state.Deadline
let expire now state = if expired now state then revoke state else state

let owns owner token serial state =
    owner > 0 && state.Owner = owner && state.Token = token && state.Serial = serial

/// Renewal by the owner also starts from zero. A denied request changes nothing
/// except an expired lease, which no longer excludes anyone.
let acquire now since allowed owner slot token serial state : struct (State * int) =
    let current = expire now state
    if not allowed || owner <= 0 || current.Sources = 0 ||
       (active current && not (owns owner token serial current)) then struct (current, 0)
    else
        struct ({ current with Owner = owner; Slot = slot; Token = token; Serial = serial
                               Dx = 0; Dy = 0; Deadline = now + LeaseUs; Since = since }, 1)

let release now owner token serial state : struct (State * int) =
    let current = expire now state
    if owns owner token serial current then struct (revoke current, 1) else struct (current, 0)

let private add (a: int) (b: int) =
    let sum = int64 a + int64 b
    if sum > 2147483647L then 2147483647
    elif sum < -2147483648L then -2147483648
    else int sum

/// Axis 0 is X and axis 1 is Y. A zero stamp means the producer has no clock.
/// Only a lane with an announced relative device contributes.
let motion lane axis value stamp state =
    if not (active state) || not (announced lane state) || (stamp > 0L && stamp < state.Since) then state
    elif axis = 0 then { state with Dx = add state.Dx value }
    elif axis = 1 then { state with Dy = add state.Dy value }
    else state

let private field value = if value < Low then Low elif value > High then High else value

/// Return what fits in one reply and keep the excess for later polls.
let poll now owner token serial state : struct (State * int) =
    let current = expire now state
    if not (owns owner token serial current) then struct (current, 0)
    else
        let dx = field current.Dx
        let dy = field current.Dy
        struct ({ current with Dx = current.Dx - dx; Dy = current.Dy - dy; Deadline = now + LeaseUs },
                Live ||| (dx &&& 0x3fff) ||| ((dy &&& 0x3fff) <<< 14))
