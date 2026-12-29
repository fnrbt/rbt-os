// dotnet fsi scripts/test_frame_flow.fsx
#load "../lib/protocols/composit_wire.fs"
#load "../lib/protocols/FrameWire.fs"
#load "../user/compositor/FrameFlow.fs"

open FrameWire

let check name expected actual =
    if expected <> actual then failwithf "%s: expected %A, got %A" name expected actual

let call state op (now: int64) extra =
    let word = CompositWire.request op (int now) extra
    FrameFlow.dispatch state (int (word >>> 56)) (int word) (int (word >>> 32) &&& 0xFFFFFF)

let poll state now dirty = call state Poll now (if dirty then 1 else 0)
let send state now event = call state Notify now event
let step state now event = send state now event |> ignore
let output = FrameFlow.create ()
let other = FrameFlow.create ()
let start = 0xFFFFFFF0L
check "idle" Sleep (poll output start false)
step output start Submitted
check "independent display" 0L (poll other start true)
check "deadline even without damage" 12000000L (poll output start false)
check "new damage cannot bypass ack" 11999968L (poll output (start + 32L) true)
step output (start + 33L) Submitted
step output (start + 34L) Writable
check "ack latency across wrap" (40L <<< 32) (send output (start + 40L) Accepted)
check "duplicate reply" 0L (send output (start + 41L) Rejected)
check "ready after ack" 0L (poll output (start + 41L) true)

let retry = FrameFlow.create ()
step retry (start - 7L) Submitted
check "repair and report" ((7L <<< 32) ||| int64 Redamage) (send retry start Rejected)
check "backoff across wrap" 1L (poll retry (start + 15999L) true)
check "no clean retry" Sleep (poll retry (start + 16000L) false)
check "retry boundary" 0L (poll retry (start + 16000L) true)
step retry (start + 16000L) Blocked
check "blocked past another wrap" Sleep (poll retry (start + 0x100005000L) true)
step retry (start + 0x100005000L) Writable
check "writable" 0L (poll retry (start + 0x100005000L) true)
let next = start + 0x100005001L
step retry next Submitted
check "second rejection" Redamage (int (send retry next Rejected))
step retry (next + 16000L) Submitted
step retry (next + 16001L) Accepted
for n = 1 to 3 do
    let now = next + int64 n * 20000L
    step retry now Submitted
    check "consecutive failures only" (if n = 3 then Retire else Redamage) (int (send retry now Rejected))
check "retired" Sleep (poll retry (next + 90000L) true)

step other start Submitted
check "timeout boundary - 1" 1L (poll other (start + 11999999L) true)
check "timeout without damage" TimedOut (poll other (start + 12000000L) false)
step other (start + 12000001L) Accepted
check "late ack cannot reopen" TimedOut (poll other (start + 12000002L) true)
step output 0x17FFFFFF0L Submitted
check "signed boundary" 11999968L (poll output 0x180000010L true)
check "closed with latency" ((32L <<< 32) ||| int64 Disconnect) (send output 0x180000010L Closed)
check "closed" Sleep (poll output 0x180000011L true)
