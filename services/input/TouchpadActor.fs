module Actor

open TouchpadWire
open TouchpadGesture

// Project touchpad contact fields onto the hardware-agnostic Input contract.
let touchTool (confidence: bool) : Input.TouchTool =
    if confidence then Input.TouchTool.Finger else Input.TouchTool.Palm

let touchPhase (tip: bool) : Input.TouchPhase =
    if tip then Input.TouchPhase.Move else Input.TouchPhase.Up

type private State =
    { Gesture: PadGesture
      mutable MaxX: int
      mutable MaxY: int
      mutable Fingers: int
      Fields: int64[]
      mutable Required: int
      Payload: int64[]
      mutable Bytes: int
      Contacts: int64[]
      Last: int64[]
      mutable Count: int
      mutable Expected: int
      mutable Received: int
      mutable Scan: int
      mutable Button: int }

let private discard s =
    s.Bytes <- 0
    s.Expected <- 0
    s.Count <- 0
    padDiscontinuity s.Gesture
    badReport

// Payload words have 56 useful bits. Even a straddling 32-bit field
// requires only two reads, both covered by the required-length check.
let private extract s offset size =
    let i = offset / 56
    let shift = offset % 56
    let mutable data = s.Payload.[i] >>> shift
    if shift + size > 56 then data <- data ||| (s.Payload.[i + 1] <<< (56 - shift))
    data &&& ((1L <<< size) - 1L)

let private readField s index =
    let f = s.Fields.[index]
    extract s (bits f 16 65535L) (bits f 32 63L)

let private finish s now count active button =
    s.Count <- count
    let m = padFinish s.Gesture now button
    let motion =
        if m.HWheel <> 0 || m.Wheel <> 0 then vector m.HWheel m.Wheel true
        else vector m.X m.Y false
    pad count active button m.ButtonEdge m.TapButton motion

// Hybrid PTP reports announce the total in the first packet. Buffer all
// contacts until the final continuation, including confidence on liftoff.
let private decodeHid s now =
    let cc = readField s 0
    let scan = int (readField s 1)
    if cc > 10L then discard s
    else
        let mutable flags = 0L
        if s.Expected > 0 && (cc <> 0L || scan <> s.Scan) then
            discard s |> ignore
            flags <- droppedScan
        if s.Expected = 0 then
            s.Scan <- scan
            s.Expected <- int cc
            s.Received <- 0
            s.Button <- int (readField s 2)
        let n = min s.Fingers (s.Expected - s.Received)
        let mutable valid = true
        for i = 0 to n - 1 do
            let f = fingerBase i
            let down = int (readField s f)
            let trusted = if s.Fields.[f + 1] = 0L then 1 else int (readField s (f + 1))
            let id = readField s (f + 2)
            let x = readField s (f + 3)
            let y = readField s (f + 4)
            if id > 0x1FFFFFFFL || x > 65535L || y > 65535L then valid <- false
            else s.Contacts.[s.Received + i] <- rawContact (int id) down trusted (int x) (int y)
        s.Received <- s.Received + n
        if not valid then discard s
        elif s.Received < s.Expected then partial ||| flags
        else
            for i = 0 to s.Received - 1 do
                let c = s.Contacts.[i]
                let x = posX c
                let y = posY c
                let trusted = confidence c = 1 && x <= s.MaxX && y <= s.MaxY
                padHidContact s.Gesture (tracking c) x y (tip c = 1) trusted
            s.Expected <- 0
            finish s now s.Received s.Received s.Button ||| flags

// ELAN packs only present fingers, in slot order. A cleared slot reports
// a single lift at the last position to the raw diagnostic monitor.
let private decodeElan s now =
    let info = int (extract s 0 8)
    let mutable active = 0
    let mutable count = 0
    for i = 0 to 4 do
        if info &&& (8 <<< i) <> 0 then
            let data = int (extract s (8 + 40 * active) 24)
            let x = ((data &&& 240) <<< 4) ||| ((data >>> 8) &&& 255)
            let y = s.MaxY - (((data &&& 15) <<< 8) ||| (data >>> 16))
            if x > s.MaxX || y < 0 then s.Gesture.Palm <- true
            else padFinger s.Gesture i x y
            let c = rawContact i 1 1 x (y &&& 65535)
            s.Last.[i] <- c
            s.Contacts.[count] <- c
            active <- active + 1
            count <- count + 1
        elif s.Last.[i] <> 0L then
            s.Contacts.[count] <- s.Last.[i] &&& ~~~(1L <<< 29)
            s.Last.[i] <- 0L
            count <- count + 1
    finish s now count active (info &&& 1)

let private decodeStick s word =
    let struct (buttons, dx, dy) =
        elanStickPacket (bits word 8 255L) (bits word 16 255L) (bits word 24 255L)
                        (bits word 32 255L) (bits word 40 255L) (bits word 48 255L)
    let changed = s.Gesture.StickButtons ^^^ buttons
    let struct (edges, x, y, h, v, click) = TouchpadGesture.stickFrame s.Gesture buttons dx dy
    stickResult buttons changed edges click dx dy (x + h) (y + v)

let private layoutValid s =
    let mutable ok = s.Fields.[0] <> 0L
    for i = 0 to s.Fingers - 1 do
        let f = fingerBase i
        if s.Fields.[f] = 0L || s.Fields.[f + 2] = 0L || s.Fields.[f + 3] = 0L || s.Fields.[f + 4] = 0L then ok <- false
    ok

let create () : (int64 -> int64) =
    let s =
        { Gesture = padGesture (); MaxX = 0; MaxY = 0; Fingers = 0
          Fields = Array.zeroCreate 53; Required = 0; Payload = Array.zeroCreate 1171; Bytes = 0
          Contacts = Array.zeroCreate 10; Last = Array.zeroCreate 5; Count = 0
          Expected = 0; Received = 0; Scan = 0; Button = 0 }
    fun word ->
        let op = bits word 0 255L
        let arg = bits word 8 255L
        if s.MaxX = 0 then
            let x = bits word 16 65535L
            let y = bits word 32 65535L
            if op <> 1 || arg > 10 || x = 0 || y = 0 then 0L
            else
                s.Fingers <- arg
                s.MaxX <- x
                s.MaxY <- y
                ack
        elif s.Gesture.UnitsX = 0 then
            if op = 3 && s.Fingers > 0 && arg < fingerBase s.Fingers then
                let size = bits word 32 255L
                let last = bits word 16 65535L + size
                let flag = arg = 2 || (arg >= 3 && (arg - 3) % 5 < 2)
                if size < 1 || size > 32 || last > 65536 || (flag && size <> 1) then 0L
                else
                    s.Fields.[arg] <- word
                    s.Required <- max s.Required last
                    ack
            elif op = 2 && (s.Fingers = 0 || layoutValid s) then
                padConfigure s.Gesture s.MaxX s.MaxY (bits word 8 0xFFFFFFL) (bits word 32 0xFFFFFFL)
                int64 s.Gesture.UnitsX
            else 0L
        elif word = lost then discard s
        elif op = 19 && arg < s.Count then s.Contacts.[arg]
        elif op >= 9 && op <= 15 && s.Bytes % 7 = 0 && s.Bytes + op - 8 <= 8192 then
            s.Payload.[s.Bytes / 7] <- (word >>> 8) &&& 0xFFFFFFFFFFFFFFL
            s.Bytes <- s.Bytes + op - 8
            s.Count <- 0
            ack
        elif op = 16 && s.Fingers > 0 && s.Bytes * 8 >= s.Required then
            s.Bytes <- 0
            decodeHid s (word >>> 8)
        elif op = 17 && s.Fingers = 0 && s.Bytes = 26 then
            s.Bytes <- 0
            decodeElan s (word >>> 8)
        elif op = 18 && s.Fingers = 0 && s.Bytes = 0 then decodeStick s word
        else discard s
