module Actor

open HdaWire

// Map discovered HDA pin sets onto hardware-agnostic AudioControl endpoints.
let primarySink (pins: int64) : AudioControl.EndpointKind =
    if node pins 0 <> 0 then AudioControl.EndpointKind.Speaker
    elif node pins 6 <> 0 then AudioControl.EndpointKind.Headphone
    else AudioControl.EndpointKind.LineOut

let primarySource (pins: int64) : AudioControl.EndpointKind =
    if node pins 12 <> 0 then AudioControl.EndpointKind.InternalMic
    elif node pins 18 <> 0 then AudioControl.EndpointKind.JackMic
    else AudioControl.EndpointKind.LineIn

// NID zero denotes a missing endpoint. Keep the first connected analog
// pin of each class; line-out substitutes only for a missing speaker.
let private choosePins (widgets: int[]) =
    let mutable speaker = 0
    let mutable headphone = 0
    let mutable lineOut = 0
    let mutable fixedMic = 0
    let mutable jackMic = 0
    let mutable lineIn = 0
    for w = 1 to 63 do
        let facts = widgets.[w]
        let conn = facts >>> 15
        if (facts >>> 6) &&& 31 = 4 && conn <> 1 then
            let dev = (facts >>> 11) &&& 15
            if dev = 0 && lineOut = 0 then lineOut <- w
            elif dev = 1 && speaker = 0 then speaker <- w
            elif dev = 2 && headphone = 0 then headphone <- w
            elif dev = 8 && lineIn = 0 then lineIn <- w
            elif dev = 10 then
                if conn = 2 then
                    if fixedMic = 0 then fixedMic <- w
                elif jackMic = 0 then jackMic <- w
    pinSet (if speaker = 0 then lineOut else speaker) headphone fixedMic jackMic lineIn

// Prefer a dedicated headphone DAC but allow both pins to share one.
let private chooseDac (widgets: int[]) previous avoid inputs =
    let mutable pick = previous
    let mutable i = 0
    while i < 8 && (pick = 0 || pick = avoid) do
        let w = node inputs (i * 6)
        if widgets.[w] <> 0 && (widgets.[w] >>> 6) &&& 31 = 0 then pick <- w
        i <- i + 1
    pick

let private pathRank (widgets: int[]) request =
    let adc = node request 6
    let via = node request 12
    let count = int (request >>> 18)
    if (widgets.[adc] >>> 6) &&& 31 <> 1 then 0
    elif via = 0 then (if count = 0 then 1 else 0)
    elif count < 1 || count > 256 then 0
    else
        // Mixer input amp indices have only four bits. A selector uses
        // SET_CONNECT_SEL instead, so the full eight bits are available.
        let kind = (widgets.[via] >>> 6) &&& 15
        if kind = 2 && count <= 16 then 3 elif kind = 3 then 2 else 0

let create () =
    let widgets = Array.zeroCreate<int> 64
    let mutable selected = 0L
    let mutable sealedPins = false
    let mutable speakerDac = 0
    let mutable headphoneDac = 0
    let mutable best = 0
    fun word ->
        let op = operation word
        let v = body word
        let nid = node v 0
        let mutable result = 0L
        if op = widget && not sealedPins && nid <> 0 && v < 0x20000L && widgets.[nid] = 0 then
            widgets.[nid] <- int v
            result <- 1L
        elif op = pins && v = 0L then
            if not sealedPins then
                selected <- choosePins widgets
                sealedPins <- true
            result <- selected
        elif op = playback && sealedPins then
            let pin = int (v >>> 48)
            if pin <> 0 && pin = node selected 0 then
                speakerDac <- chooseDac widgets speakerDac 0 v
                result <- int64 speakerDac
            elif pin <> 0 && pin = node selected 6 then
                headphoneDac <- chooseDac widgets headphoneDac speakerDac v
                result <- int64 headphoneDac
        elif op = capture && sealedPins && v < (1L <<< 27) && nid <> 0 &&
             (nid = node selected 12 || nid = node selected 18 || nid = node selected 24) then
            let rank = pathRank widgets v
            if rank > best then
                best <- rank
                result <- if rank = 3 then complete else prefer
        message op result
