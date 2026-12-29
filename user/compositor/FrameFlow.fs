/// One hosted output per display. The transport retains the actual wait
/// event and damage region; this state never holds either capability.
module FrameFlow

open FrameWire

type private Phase = Ready | Waiting | Sending | Backoff | Expired | Stopped

type State = private {
    mutable Phase: Phase
    mutable Stamp: int
    mutable Rejections: int
}

let create () = { Phase = Ready; Stamp = 0; Rejections = 0 }

// Only measure from submission or rejection, never across idle or blocked
// periods. Both timed waits are much shorter than one 32-bit clock cycle.
let private elapsed state (now: int) =
    (int64 now - int64 state.Stamp) &&& 0xFFFFFFFFL

let private poll state now dirty =
    match state.Phase with
    | Sending ->
        let left = 12000000L - elapsed state now
        if left > 0L then left
        else
            state.Phase <- Expired
            TimedOut
    | Expired -> TimedOut
    | Waiting | Stopped -> Sleep
    | _ when not dirty -> Sleep
    | Backoff -> max 0L (16000L - elapsed state now)
    | Ready -> 0L

let private notify state now event =
    match event with
    | Closed ->
        let latency = if state.Phase = Sending then elapsed state now else 0L
        state.Phase <- Stopped
        (latency <<< 32) ||| int64 Disconnect
    | Submitted | Blocked when poll state now true = 0L ->
        state.Stamp <- now
        state.Phase <- if event = Submitted then Sending else Waiting
        0L
    | Writable when state.Phase = Waiting ->
        state.Phase <- Ready
        0L
    | Accepted | Rejected when state.Phase = Sending ->
        let latency = elapsed state now <<< 32
        if event = Accepted then
            state.Rejections <- 0
            state.Phase <- Ready
            latency
        else
            state.Rejections <- state.Rejections + 1
            if state.Rejections >= 3 then
                state.Phase <- Stopped
                latency ||| int64 Retire
            else
                state.Stamp <- now
                state.Phase <- Backoff
                latency ||| int64 Redamage
    | _ -> 0L

let dispatch state op arg extra =
    match op with
    | Poll -> poll state arg (extra <> 0)
    | Notify -> notify state arg extra
    | _ -> -1L
