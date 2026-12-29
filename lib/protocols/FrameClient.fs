/// Transport adapter for the hosted output actor. Times are in microseconds.
module FrameClient

let poll instance (now: int64) dirty =
    CompositImage.invoke instance (CompositWire.request FrameWire.Poll (int now) (if dirty then 1 else 0))

let notify instance (now: int64) event =
    CompositImage.invoke instance (CompositWire.request FrameWire.Notify (int now) event)

let latency (reply: int64) = (reply >>> 32) &&& 0xFFFFFFFFL
