/// Service 1 of NtResources: one launch's wired Xbox 360 pads, for xinput1_3.dll.
///
/// The players come from the launcher's mask and the focus from the seat; no request can name
/// either. XInputProvider.fs decides what the launch sees. This file feeds it from the driver's
/// endpoint and keeps input from before the launch or without focus from becoming keystrokes.
///
/// Op is that of XInputProvider.fs, 1 to 5. Every call passes exactly 20 bytes, as five
/// little-endian DWORDs:
///   request  index, argument, 0, 0, 0
///   reply    result, A, B, C, D
/// The result is 20, -22 for a malformed request, or -1 once closed. Without the driver there
/// is still a reply: no controller is connected.
module PadProvider

#if HOST_TEST
open NtResources.HostPages
#endif

let private wireLength = 20L
let private closed = -1L
let private malformed = -22L

/// The only launch in this provider's state
let private launch = 1

/// player generation connected buttons left right held, as from Gamepad.drain
type private Receive = int -> int -> bool -> int -> int -> int -> bool -> unit

type private Session =
    { Mask: int
      Foreground: unit -> int64
      mutable Pads: XInputProvider.State
      /// The focus epoch in which input is live, or 0 while it is hidden
      mutable Epoch: int64
      /// The last generation of each player, attached or not
      Generations: int[]
      /// The last Epoch in which each player is known to have made a report
      Current: int64[]
      /// The driver's end is there
      mutable Attached: bool
      mutable Closed: bool }

/// Generations are 24 bits and wrap.
let private isNewer generation last =
    last = 0 || (generation <> last && ((generation - last) &&& 0xFFFFFF) < 0x800000)

let private receive (s: Session) player generation connected buttons left right held : unit =
    if player >= 0 && player < XInputProvider.Players && ((s.Mask >>> player) &&& 1) <> 0 then
        let last = s.Generations.[player]
        if not connected then
            // An old pad's disconnect must not remove its successor.
            s.Pads <- XInputProvider.input player generation false 0 0 0 s.Pads
        elif isNewer generation last || (generation = last && s.Pads.Seats.[player].Device = generation) then
            s.Generations.[player] <- generation
            // The ring was empty when this epoch began, so a report that was sent at once is from
            // it. One that the driver held may be older, unless it follows such a report.
            if not held || s.Current.[player] = s.Epoch then
                s.Current.[player] <- s.Epoch
                s.Pads <- XInputProvider.input player generation true buttons left right s.Pads
            else s.Pads <- XInputProvider.inputHeld player generation buttons left right s.Pads

/// Take in the focus and all pending input. Input that was pending across a change of focus is
/// applied while hidden: it updates the pads, but presses no keys.
let private update (s: Session) (drain: Receive -> int) (receiver: Receive) : unit =
    let foreground = s.Foreground ()
    let epoch = if foreground > 0L then foreground else 0L
    if s.Epoch <> 0L && s.Epoch <> epoch then
        s.Pads <- XInputProvider.focus 0 s.Pads
        s.Epoch <- 0L
    let mutable drained = true
    if s.Attached then
        let result = drain receiver
        if result < 0 then s.Attached <- false
        else drained <- result = 0
    // Otherwise the rest of the backlog has to be hidden too, by the next call.
    if drained && s.Epoch <> epoch then
        s.Pads <- XInputProvider.focus launch s.Pads
        s.Epoch <- epoch

let private get32 (page: KPtr) (at: int) : int =
    kRd8 page (at * 1<bytes>)
    ||| (kRd8 page ((at + 1) * 1<bytes>) <<< 8)
    ||| (kRd8 page ((at + 2) * 1<bytes>) <<< 16)
    ||| (kRd8 page ((at + 3) * 1<bytes>) <<< 24)

let private put32 (page: KPtr) (at: int) (value: int) : unit =
    kWr8 page (at * 1<bytes>) (value &&& 0xFF)
    kWr8 page ((at + 1) * 1<bytes>) ((value >>> 8) &&& 0xFF)
    kWr8 page ((at + 2) * 1<bytes>) ((value >>> 16) &&& 0xFF)
    kWr8 page ((at + 3) * 1<bytes>) ((value >>> 24) &&& 0xFF)

let private call (s: Session) drain receiver (op: int64) (page: KPtr) (length: int64) : int64 =
    if s.Closed then closed
    // Op is compared in full before it is narrowed.
    elif length <> wireLength || op < int64 XInputProvider.GetState || op > int64 XInputProvider.Enable then malformed
    elif (get32 page 8 ||| get32 page 12 ||| get32 page 16) <> 0 then malformed
    else
        update s drain receiver
        let struct (pads, reply) = XInputProvider.request launch (int op) (get32 page 0) (get32 page 4) s.Pads
        s.Pads <- pads
        put32 page 0 reply.Result
        put32 page 4 reply.A
        put32 page 8 reply.B
        put32 page 12 reply.C
        put32 page 16 reply.D
        wireLength

let private serve (drain: Receive -> int) (release: unit -> unit) (mask: int) (foreground: unit -> int64)
                  : NtResources.Provider =
    let s =
        { Mask = mask &&& 15
          Foreground = foreground
          Pads = XInputProvider.grant launch mask (XInputProvider.create ())
          Epoch = 0L
          Generations = Array.create XInputProvider.Players 0
          Current = Array.create XInputProvider.Players 0L
          Attached = true
          Closed = false }
    // One closure for all calls
    let receiver : Receive =
        fun player generation connected buttons left right held ->
            receive s player generation connected buttons left right held
    { Call = (fun op page length -> call s drain receiver op page length)
      Close = (fun () ->
        if not s.Closed then
            s.Closed <- true
            s.Pads <- XInputProvider.create ()
            release ()) }

#if HOST_TEST
/// For tests/bridge.fsx, which plays the driver: `drain` behaves like Gamepad.drain.
let createWith drain release mask foreground = serve drain release mask foreground
#else
/// Serve the players in `mask` to one launch. Takes ownership of `rx`. `foreground` gives a
/// positive number that is new for every gain of the focus, or 0 without focus.
let create (rx: RecvEndpoint) (mask: int) (foreground: unit -> int64) : NtResources.Provider =
    serve (fun receiver -> Gamepad.drain rx receiver) (fun () -> endpointCloseRecv rx |> ignore) mask foreground
#endif
