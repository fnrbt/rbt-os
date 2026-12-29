module Gamepad

// ============================================================================
// Wired Xbox 360 controller input (045e:028e). The xHCI owner validates the
// vendor interface, polls its interrupt IN endpoint and publishes whole
// reports on one private endpoint. Nothing here can send to the device.
//
// One frame = 4 ring words, written atomically:
//   w0 = held <<< 30 ||| kind <<< 28 ||| generation <<< 4 ||| player (0..3)
//   w1..w3 = bytes 2..13 of the 20-byte report, little endian (report frame)
//            or zero (disconnect frame)
// Held marks a report that could not be sent as soon as it arrived, so it says
// nothing about when its buttons were pressed. Bit 31 stays clear: a negative
// w0 is an endpoint status.
// ============================================================================

let private inputAddress = 0x81
let private outputAddress = 0x01
let private packetBytes = 32

let isWired360 vid pid = vid = 0x045E && pid = 0x028E

// Offset of the interrupt IN endpoint descriptor in a complete configuration,
// or -1. Interface 0 must have only alternate 0, class ff/5d/01, and exactly
// endpoints 0x81 and 0x01, each interrupt with 32-byte packets. The OUT
// endpoint only identifies the device; it is never configured. The headset
// and security interfaces are skipped, but the walk must end exactly.
let inputEndpoint (read: int -> int) length =
    let word at = read at ||| (read (at + 1) <<< 8)
    if length < 9 || read 0 <> 9 || read 1 <> 2 || word 2 <> length then -1
    else
        let mutable pos = 9
        let mutable valid = true
        let mutable claimed = false
        let mutable ours = false
        let mutable input = -1
        let mutable output = -1
        while valid && pos < length do
            let size = if length - pos >= 2 then read pos else 0
            if size < 2 || size > length - pos then valid <- false
            else
                let kind = read (pos + 1)
                if kind = 4 then
                    if size <> 9 then valid <- false
                    else
                        ours <- read (pos + 2) = 0
                        if ours then
                            valid <- not claimed && read (pos + 3) = 0 && read (pos + 4) = 2 &&
                                     read (pos + 5) = 0xFF && read (pos + 6) = 0x5D && read (pos + 7) = 1
                            claimed <- true
                elif kind = 5 && ours then
                    if size <> 7 || read (pos + 3) <> 3 || word (pos + 4) <> packetBytes || read (pos + 6) = 0 then
                        valid <- false
                    else
                        let address = read (pos + 2)
                        if address = inputAddress && input < 0 then input <- pos
                        elif address = outputAddress && output < 0 then output <- pos
                        else valid <- false
                pos <- pos + size
        if valid && input >= 0 && output >= 0 then input else -1

#if HOST_TEST
// Stands in for os/ipc.fs in user/win/xinput/tests/bridge.fsx: a single ring.
module HostEndpoint =
    [<Measure>] type bytes
    [<Measure>] type sendendpoint
    [<Measure>] type recvendpoint
    type SendEndpoint = int64<sendendpoint>
    type RecvEndpoint = int64<recvendpoint>
    type KPtr = byte[]

    let ENDPOINT_CLOSED = -2
    let ring = System.Collections.Generic.Queue<struct (int * int * int * int)>()
    let mutable room = 63
    let mutable receiver = 0
    let mutable closed = false
    let reset frames =
        ring.Clear ()
        room <- frames
        receiver <- 0
        closed <- false

    let kRd8 (k: KPtr) (off: int<bytes>) = int k.[int off]
    let kRd32 (k: KPtr) (off: int<bytes>) = System.BitConverter.ToInt32 (k, int off)
    let endpointReceiverForSend (_: SendEndpoint) = if closed then 0 else receiver
    let endpointSendRoom (_: SendEndpoint) = if closed then ENDPOINT_CLOSED else 4 * (room - ring.Count)
    let endpointTrySend4 (_: SendEndpoint) a b c d =
        if a < 0 || closed then ENDPOINT_CLOSED
        elif ring.Count >= room then 0
        else
            ring.Enqueue (struct (a, b, c, d))
            1
    let endpointTryRecv4 (_: RecvEndpoint) =
        if ring.Count > 0 then ring.Dequeue ()
        else struct ((if closed then ENDPOINT_CLOSED else -1), 0, 0, 0)
    let endpointCloseRecv (_: RecvEndpoint) =
        closed <- true
        true

open HostEndpoint
#endif

#if !INTERACTIVE || HOST_TEST
let noSend = 0L<sendendpoint>
let noRecv = 0L<recvendpoint>
let packetSize = packetBytes * 1<bytes>

let private frameReport = 1
let private frameDisconnect = 2
let private frameHeld = 1 <<< 30
let private maxGeneration = 0xFFFFFF
// 63 complete frames; one drain can always empty a full ring.
let private ringWords = 256
let private drainFrames = 64

// --- Producer: owned by one xHCI process -----------------------------------

// Live is the attached generation and Seen the one the consumer last heard
// from; zero means none. Every difference is still to be published, so a full
// ring can delay a disconnect but never lose it.
type private Player =
    { mutable Live: int
      mutable Seen: int
      mutable Dirty: bool
      /// The dirty report has waited, or replaced one that had
      mutable Held: bool
      mutable Buttons: int
      mutable Left: int
      mutable Right: int }

type Lane =
    private { Output: SendEndpoint
              mutable Open: bool
              mutable Bound: bool
              mutable Generation: int
              mutable Next: int
              Players: Player[] }

let lane output =
    { Output = output; Open = output <> noSend; Bound = false; Generation = 0; Next = 0
      Players = Array.init 4 (fun _ -> { Live = 0; Seen = 0; Dirty = false; Held = false; Buttons = 0; Left = 0; Right = 0 }) }

let enabled (lane: Lane) = lane.Open

let private departed (p: Player) = p.Seen <> 0 && p.Seen <> p.Live

let pending (lane: Lane) =
    let mutable found = false
    if lane.Open then
        for p in lane.Players do
            if departed p || p.Dirty then found <- true
    found

let private send (lane: Lane) kind flags generation player a b c =
    let header = flags ||| (kind <<< 28) ||| (generation <<< 4) ||| player
    let sent = endpointTrySend4 lane.Output header a b c
    if sent < 0 then lane.Open <- false
    sent = 1

// Never blocks. Disconnects go first; then the latest report of each player,
// resuming after the last one sent so a slow consumer can't starve a player.
let flush (lane: Lane) =
    if pending lane then
        // A nonempty ring can't be handed to its consumer. Hold everything
        // until boot has moved the receive end to a real process.
        if not lane.Bound then
            if endpointReceiverForSend lane.Output > 0 then lane.Bound <- true
            elif endpointSendRoom lane.Output = ENDPOINT_CLOSED then lane.Open <- false
        if lane.Open && lane.Bound then
            let mutable room = true
            for i = 0 to 3 do
                let p = lane.Players.[i]
                if room && departed p then
                    room <- send lane frameDisconnect 0 p.Seen i 0 0 0
                    if room then p.Seen <- 0
            let first = lane.Next
            for k = 0 to 3 do
                let i = (first + k) &&& 3
                let p = lane.Players.[i]
                if room && p.Dirty then
                    let flags = if p.Held then frameHeld else 0
                    room <- send lane frameReport flags p.Live i p.Buttons p.Left p.Right
                    if room then
                        p.Seen <- p.Live
                        p.Dirty <- false
                        lane.Next <- (i + 1) &&& 3

#if !HOST_TEST
// Wait for this only while pending, after a flush.
let writable (lane: Lane) =
    if lane.Bound then EndpointWritable (lane.Output, 4) else EndpointReceiverInstalled lane.Output
#endif

// Lowest free player, or -1.
let freePlayer (lane: Lane) =
    let mutable found = -1
    if lane.Open then
        for i = 3 downto 0 do
            if lane.Players.[i].Live = 0 then found <- i
    found

// Reserve a player and return its attach generation. The consumer hears
// nothing until the first valid report.
let attach (lane: Lane) player =
    lane.Generation <- if lane.Generation >= maxGeneration then 1 else lane.Generation + 1
    let p = lane.Players.[player]
    p.Live <- lane.Generation
    p.Dirty <- false
    lane.Generation

let detach (lane: Lane) player generation =
    let p = lane.Players.[player]
    if p.Live = generation then
        p.Live <- 0
        p.Dirty <- false
        flush lane

let detachAll (lane: Lane) =
    for p in lane.Players do
        p.Live <- 0
        p.Dirty <- false
    flush lane

// The device also sends LED, rumble and headset status; only a complete
// input report counts.
let report (lane: Lane) player generation (buffer: KPtr) length =
    let p = lane.Players.[player]
    if lane.Open && p.Live = generation && length = 20 &&
       kRd8 buffer 0<bytes> = 0 && kRd8 buffer 1<bytes> = 20 then
        // Send a waiting report by itself if there is room by now, so that this
        // one replaces it, and is held too, only if it has to.
        if p.Dirty then flush lane
        p.Held <- p.Dirty
        p.Buttons <- kRd32 buffer 2<bytes>
        p.Left <- kRd32 buffer 6<bytes>
        p.Right <- kRd32 buffer 10<bytes>
        p.Dirty <- true
        flush lane
        if p.Dirty then p.Held <- true

// --- Consumer --------------------------------------------------------------

// callback player generation connected buttons left right held
//   buttons = wButtons ||| LT <<< 16 ||| RT <<< 24
//   left    = LX ||| LY <<< 16, right = RX ||| RY <<< 16 (signed 16-bit each)
// The three words are byte for byte an XINPUT_GAMEPAD, plus the Guide button
// as 0x0400. Held means that the driver could not send the report when it came
// from the device: its buttons may have been pressed at any time since the
// player's previous report. Reports of one player are always in order.
// The first report of a generation is its attachment. A disconnect
// has zero words; generation 0 disconnects the player whatever its generation.
//
// Returns 0 when empty (wait on EndpointReadable rx), 1 when the frame budget
// ran out (yield, then call again), or ENDPOINT_CLOSED. Closed is final and
// has already disconnected all four players. A malformed frame closes rx.
let drain (rx: RecvEndpoint) (callback: int -> int -> bool -> int -> int -> int -> bool -> unit) =
    let mutable result = if rx = noRecv then ENDPOINT_CLOSED else 1
    let mutable budget = drainFrames
    while result = 1 && budget > 0 do
        let struct (header, buttons, left, right) = endpointTryRecv4 rx
        if header >= 0 then
            budget <- budget - 1
            let held = (header &&& frameHeld) <> 0
            let kind = (header &&& ~~~frameHeld) >>> 28
            let generation = (header >>> 4) &&& maxGeneration
            let player = header &&& 15
            if generation = 0 || player > 3 || (kind <> frameReport && (kind <> frameDisconnect || held)) then
                endpointCloseRecv rx |> ignore
                result <- ENDPOINT_CLOSED
            elif kind = frameReport then callback player generation true buttons left right held
            else callback player generation false 0 0 0 false
        elif header = ENDPOINT_CLOSED then result <- ENDPOINT_CLOSED
        else result <- 0
    if result = ENDPOINT_CLOSED then
        for player = 0 to 3 do callback player 0 false 0 0 0 false
    result

#if !HOST_TEST
// --- Boot wiring -----------------------------------------------------------

// Exactly one raw byte, 1..15; anything else leaves the transport off.
let private bootMask () =
    let mutable selector = 0
    if fwcfgPresent () <> 0 then
        fwcfgSel 0x19
        let count = fwcfgBE 4
        let mutable i = 0
        while i < count && i < 4096 && selector = 0 do
            let size = fwcfgBE 4
            let candidate = fwcfgBE 2
            let _ = fwcfgBE 2
            if fwcfgNameIs "opt/fsc/engine-pad" = 1 && size = 1 then selector <- candidate
            i <- i + 1
    if selector = 0 then 0
    else
        fwcfgSel selector
        let mask = fwcfgByte ()
        if mask >= 1 && mask <= 15 then mask else 0

// The mask names the players granted to the consumer. Zero means disabled,
// with no endpoint behind either end.
let openBoot () : struct (SendEndpoint * RecvEndpoint * int) =
    let mask = bootMask ()
    if mask = 0 then struct (noSend, noRecv, 0)
    else
        let struct (ctl, tx, rx) = endpointCreate ringWords
        if ctl = 0L<endpointctl> then
            putS "[USB] Gamepad endpoint unavailable\n"
            struct (noSend, noRecv, 0)
        else struct (tx, rx, mask)
#endif
#endif
