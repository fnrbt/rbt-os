module WebAudio

// ============================================================================
// Pure-F# WebAudio PCM Mixing/Output Node Graph
// (OscillatorNode, GainNode, AudioBufferSourceNode, and PcmRingOutput hook).
// Compiles cleanly under both rbtc (--kernel / bare-metal) and HOST_TEST.
// ============================================================================

let private audioTwoPi = 6.28318530717958647692

let private audioSin (x: float) : float =
#if RBT
    Rbt.Stdlib.Trig.sin x
#else
    System.Math.Sin x
#endif

let private audioPow2 (exp: float) : float =
#if RBT
    Rbt.Stdlib.Math.pow 2.0 exp
#else
    System.Math.Pow(2.0, exp)
#endif

let private audioFloor (x: float) : int64 =
    let i = int64 x
    if float i > x then i - 1L else i

let private audioClampF (lo: float) (hi: float) (x: float) : float =
    if x < lo then lo elif x > hi then hi else x

let private audioClampI (lo: int) (hi: int) (x: int) : int =
    if x < lo then lo elif x > hi then hi else x

let pcmSampleLeft (pair: int) : int =
    ((pair &&& 65535) ^^^ 32768) - 32768

let pcmSampleRight (pair: int) : int =
    (((pair >>> 16) &&& 65535) ^^^ 32768) - 32768

let pcmPackStereo (left: int) (right: int) : int =
    let l = audioClampI -32768 32767 left
    let r = audioClampI -32768 32767 right
    (l &&& 65535) ||| (r <<< 16)

// ---- Bounded Circular Stereo S16_LE PCM Ring Output ------------------------

type PcmRingOutput = {
    Samples: int[]
    Capacity: int
    mutable WritePos: int64
    mutable ReadPos: int64
    mutable Underruns: int64
    mutable Overruns: int64
}

let createPcmRing (capacityFrames: int) : PcmRingOutput =
    let cap = if capacityFrames < 1 then 1 else capacityFrames
    { Samples = Array.zeroCreate<int> cap
      Capacity = cap
      WritePos = 0L
      ReadPos = 0L
      Underruns = 0L
      Overruns = 0L }

let pcmRingAvailable (ring: PcmRingOutput) : int =
    let avail = ring.WritePos - ring.ReadPos
    if avail <= 0L then 0
    elif avail >= int64 ring.Capacity then ring.Capacity
    else int avail

let pcmRingSpace (ring: PcmRingOutput) : int =
    ring.Capacity - pcmRingAvailable ring

let pcmRingClear (ring: PcmRingOutput) : unit =
    ring.ReadPos <- ring.WritePos

let pcmRingWriteFrames (ring: PcmRingOutput) (stereoFrames: int[]) (offset: int) (count: int) : int =
    if count <= 0 || offset < 0 || offset >= stereoFrames.Length then 0
    else
        let n = min count (stereoFrames.Length - offset)
        let space = pcmRingSpace ring
        let toWrite = min n space
        if toWrite < n then
            ring.Overruns <- ring.Overruns + int64 (n - toWrite)
        let cap64 = int64 ring.Capacity
        for i = 0 to toWrite - 1 do
            let idx = int ((ring.WritePos + int64 i) % cap64)
            ring.Samples.[idx] <- stereoFrames.[offset + i]
        ring.WritePos <- ring.WritePos + int64 toWrite
        toWrite

let pcmRingReadFrames (ring: PcmRingOutput) (dst: int[]) (offset: int) (count: int) : int =
    if count <= 0 || offset < 0 || offset >= dst.Length then 0
    else
        let n = min count (dst.Length - offset)
        let avail = pcmRingAvailable ring
        let toRead = min n avail
        if toRead < n then
            ring.Underruns <- ring.Underruns + int64 (n - toRead)
        let cap64 = int64 ring.Capacity
        for i = 0 to toRead - 1 do
            let idx = int ((ring.ReadPos + int64 i) % cap64)
            dst.[offset + i] <- ring.Samples.[idx]
        for i = toRead to n - 1 do
            dst.[offset + i] <- 0
        ring.ReadPos <- ring.ReadPos + int64 toRead
        toRead

// ---- Audio Node Graph Types ------------------------------------------------

type Waveform =
    | Sine
    | Square
    | Sawtooth
    | Triangle

/// Connection target: 0 = unconnected, -1 = AudioDestination, >0 = GainNode Id.
[<Literal>]
let DestinationNodeId = -1

[<Literal>]
let private MaxGainChainDepth = 16

type OscillatorNode = {
    Id: int
    mutable Waveform: Waveform
    mutable Frequency: float
    mutable DetuneCents: float
    mutable Gain: float
    mutable Phase: float
    mutable Started: bool
    mutable Stopped: bool
    mutable StartFrame: int64
    mutable StopFrame: int64
    mutable ConnectedTo: int
}

type GainNode = {
    Id: int
    mutable Gain: float
    mutable ConnectedTo: int
}

type AudioBufferSourceNode = {
    Id: int
    Buffer: float[]
    Channels: int
    SampleRate: int
    mutable PlaybackRate: float
    mutable Loop: bool
    mutable LoopStart: float
    mutable LoopEnd: float
    mutable Cursor: float
    mutable Started: bool
    mutable Ended: bool
    mutable StartFrame: int64
    mutable StopFrame: int64
    mutable ConnectedTo: int
}

type AudioGraph = {
    SampleRate: int
    mutable NextNodeId: int
    mutable CurrentFrame: int64
    mutable MasterGain: float
    mutable Running: bool
    Oscillators: ResizeArray<OscillatorNode>
    GainNodes: ResizeArray<GainNode>
    BufferSources: ResizeArray<AudioBufferSourceNode>
    mutable RingHook: PcmRingOutput option
    mutable OnPeriodRendered: (int[] -> int -> unit) option
}

let createGraph (sampleRate: int) : AudioGraph =
    let sr = if sampleRate < 1000 then 48000 elif sampleRate > 192000 then 192000 else sampleRate
    { SampleRate = sr
      NextNodeId = 1
      CurrentFrame = 0L
      MasterGain = 1.0
      Running = true
      Oscillators = ResizeArray<OscillatorNode>()
      GainNodes = ResizeArray<GainNode>()
      BufferSources = ResizeArray<AudioBufferSourceNode>()
      RingHook = None
      OnPeriodRendered = None }

let private allocNodeId (g: AudioGraph) : int =
    let id = g.NextNodeId
    g.NextNodeId <- id + 1
    id

let attachRing (g: AudioGraph) (ring: PcmRingOutput) : unit =
    g.RingHook <- Some ring

let detachRing (g: AudioGraph) : unit =
    g.RingHook <- None

let setPeriodHook (g: AudioGraph) (hook: (int[] -> int -> unit) option) : unit =
    g.OnPeriodRendered <- hook

let createOscillator (g: AudioGraph) (waveform: Waveform) (freqHz: float) : OscillatorNode =
    let node =
        { Id = allocNodeId g
          Waveform = waveform
          Frequency = freqHz
          DetuneCents = 0.0
          Gain = 1.0
          Phase = 0.0
          Started = false
          Stopped = false
          StartFrame = 0L
          StopFrame = -1L
          ConnectedTo = DestinationNodeId }
    g.Oscillators.Add node
    node

let createGain (g: AudioGraph) (gain: float) : GainNode =
    let node =
        { Id = allocNodeId g
          Gain = gain
          ConnectedTo = DestinationNodeId }
    g.GainNodes.Add node
    node

let createBufferSource (g: AudioGraph) (channels: int) (sampleRate: int) (interleavedSamples: float[]) : AudioBufferSourceNode =
    let ch = if channels <= 1 then 1 else 2
    let sr = if sampleRate < 1000 then g.SampleRate else sampleRate
    let totalFrames = interleavedSamples.Length / ch
    let dur = if sr > 0 then float totalFrames / float sr else 0.0
    let node =
        { Id = allocNodeId g
          Buffer = interleavedSamples
          Channels = ch
          SampleRate = sr
          PlaybackRate = 1.0
          Loop = false
          LoopStart = 0.0
          LoopEnd = dur
          Cursor = 0.0
          Started = false
          Ended = false
          StartFrame = 0L
          StopFrame = -1L
          ConnectedTo = DestinationNodeId }
    g.BufferSources.Add node
    node

let connectOscillator (node: OscillatorNode) (destId: int) : unit =
    node.ConnectedTo <- destId

let connectGain (node: GainNode) (destId: int) : unit =
    node.ConnectedTo <- destId

let connectBufferSource (node: AudioBufferSourceNode) (destId: int) : unit =
    node.ConnectedTo <- destId

let startOscillator (node: OscillatorNode) (whenFrame: int64) : unit =
    node.Started <- true
    node.Stopped <- false
    node.StartFrame <- if whenFrame < 0L then 0L else whenFrame

let stopOscillator (node: OscillatorNode) (whenFrame: int64) : unit =
    node.StopFrame <- if whenFrame < 0L then 0L else whenFrame

let startBufferSource (node: AudioBufferSourceNode) (whenFrame: int64) (offsetSec: float) : unit =
    node.Started <- true
    node.Ended <- false
    node.StartFrame <- if whenFrame < 0L then 0L else whenFrame
    let startSamples = (if offsetSec > 0.0 then offsetSec else 0.0) * float node.SampleRate
    let frameCount = node.Buffer.Length / node.Channels
    node.Cursor <- if frameCount > 0 then min startSamples (float (frameCount - 1)) else 0.0

let stopBufferSource (node: AudioBufferSourceNode) (whenFrame: int64) : unit =
    node.StopFrame <- if whenFrame < 0L then 0L else whenFrame

let private findGainNode (g: AudioGraph) (id: int) : GainNode option =
    let mutable found = None
    let mutable i = 0
    while found.IsNone && i < g.GainNodes.Count do
        if g.GainNodes.[i].Id = id then found <- Some g.GainNodes.[i]
        i <- i + 1
    found

/// Follow a chain of GainNodes to DestinationNodeId (-1).
/// Returns (reachedDestination, accumulatedGain). Guards against cycles.
let private resolveChainGain (g: AudioGraph) (startDest: int) : bool * float =
    let mutable cur = startDest
    let mutable gain = 1.0
    let mutable depth = 0
    let mutable done_ = false
    let mutable reached = false
    while not done_ && depth < MaxGainChainDepth do
        if cur = DestinationNodeId then
            reached <- true
            done_ <- true
        elif cur <= 0 then
            done_ <- true
        else
            match findGainNode g cur with
            | None ->
                done_ <- true
            | Some gn ->
                gain <- gain * gn.Gain
                cur <- gn.ConnectedTo
                depth <- depth + 1
    (reached, gain)

let private evalWaveform (wf: Waveform) (phase01: float) : float =
    let p = phase01 - float (audioFloor phase01)
    match wf with
    | Sine -> audioSin (audioTwoPi * p)
    | Square -> if p < 0.5 then 1.0 else -1.0
    | Sawtooth -> 2.0 * p - 1.0
    | Triangle ->
        if p < 0.25 then 4.0 * p
        elif p < 0.75 then 2.0 - 4.0 * p
        else 4.0 * p - 4.0

let private sampleBufferLinear (buf: float[]) (channels: int) (frameCount: int) (pos: float) (ch: int) : float =
    if frameCount <= 0 then 0.0
    elif pos <= 0.0 then buf.[ch]
    else
        let i0 = int (audioFloor pos)
        if i0 >= frameCount - 1 then
            buf.[(frameCount - 1) * channels + ch]
        else
            let frac = pos - float i0
            let s0 = buf.[i0 * channels + ch]
            let s1 = buf.[(i0 + 1) * channels + ch]
            s0 + (s1 - s0) * frac

/// Render `frameCount` stereo S16_LE frames into `dstStereo` (packed left|right<<16).
/// Evaluates every active OscillatorNode and AudioBufferSourceNode through connected
/// GainNode chains, pushes to RingHook if attached, calls OnPeriodRendered if set,
/// and advances CurrentFrame.
let renderBlock (g: AudioGraph) (frameCount: int) (dstStereo: int[]) : int =
    let n = min (max 0 frameCount) dstStereo.Length
    if n = 0 then 0
    else
        let leftAcc = Array.zeroCreate<float> n
        let rightAcc = Array.zeroCreate<float> n
        if g.Running && g.MasterGain <> 0.0 then
            let baseFrame = g.CurrentFrame
            let srF = float g.SampleRate
            // Oscillators
            for oi = 0 to g.Oscillators.Count - 1 do
                let osc = g.Oscillators.[oi]
                if osc.Started && not osc.Stopped then
                    let (reached, chainGain) = resolveChainGain g osc.ConnectedTo
                    let totalGain = osc.Gain * chainGain * g.MasterGain
                    if reached && totalGain <> 0.0 then
                        let detuneMul = if osc.DetuneCents = 0.0 then 1.0 else audioPow2 (osc.DetuneCents / 1200.0)
                        let phaseInc = (osc.Frequency * detuneMul) / srF
                        let mutable phase = osc.Phase
                        let mutable i = 0
                        while i < n && not osc.Stopped do
                            let f = baseFrame + int64 i
                            if osc.StopFrame >= 0L && f >= osc.StopFrame then
                                osc.Stopped <- true
                            elif f >= osc.StartFrame then
                                let s = evalWaveform osc.Waveform phase * totalGain
                                leftAcc.[i] <- leftAcc.[i] + s
                                rightAcc.[i] <- rightAcc.[i] + s
                                phase <- phase + phaseInc
                                phase <- phase - float (audioFloor phase)
                            i <- i + 1
                        osc.Phase <- phase
            // AudioBufferSourceNodes
            for bi = 0 to g.BufferSources.Count - 1 do
                let src = g.BufferSources.[bi]
                let frameLen = src.Buffer.Length / src.Channels
                if src.Started && not src.Ended && frameLen > 0 then
                    let (reached, chainGain) = resolveChainGain g src.ConnectedTo
                    let totalGain = chainGain * g.MasterGain
                    if reached && totalGain <> 0.0 then
                        let step = (float src.SampleRate * src.PlaybackRate) / srF
                        let loopStartF = max 0.0 (src.LoopStart * float src.SampleRate)
                        let loopEndRaw =
                            if src.LoopEnd > src.LoopStart then src.LoopEnd * float src.SampleRate
                            else float frameLen
                        let loopEndF = min (float frameLen) (max (loopStartF + 1.0) loopEndRaw)
                        let mutable cur = src.Cursor
                        let mutable i = 0
                        while i < n && not src.Ended do
                            let f = baseFrame + int64 i
                            if src.StopFrame >= 0L && f >= src.StopFrame then
                                src.Ended <- true
                            elif f >= src.StartFrame then
                                if cur >= float frameLen || (src.Loop && cur >= loopEndF) then
                                    if src.Loop then
                                        let span = loopEndF - loopStartF
                                        if span > 0.0 then
                                            while cur >= loopEndF do
                                                cur <- cur - span
                                        else
                                            cur <- loopStartF
                                    else
                                        src.Ended <- true
                                if not src.Ended then
                                    let sl = sampleBufferLinear src.Buffer src.Channels frameLen cur 0 * totalGain
                                    let sr =
                                        if src.Channels >= 2 then
                                            sampleBufferLinear src.Buffer src.Channels frameLen cur 1 * totalGain
                                        else sl
                                    leftAcc.[i] <- leftAcc.[i] + sl
                                    rightAcc.[i] <- rightAcc.[i] + sr
                                    cur <- cur + step
                            i <- i + 1
                        src.Cursor <- cur
        // Quantize float accumulation to clamped stereo S16_LE frames.
        for i = 0 to n - 1 do
            let l = int (audioClampF -32768.0 32767.0 (leftAcc.[i] * 32767.0))
            let r = int (audioClampF -32768.0 32767.0 (rightAcc.[i] * 32767.0))
            dstStereo.[i] <- pcmPackStereo l r
        g.CurrentFrame <- g.CurrentFrame + int64 n
        match g.RingHook with
        | Some ring -> pcmRingWriteFrames ring dstStereo 0 n |> ignore
        | None -> ()
        match g.OnPeriodRendered with
        | Some hook -> hook dstStereo n
        | None -> ()
        n

let renderToRing (g: AudioGraph) (frameCount: int) : int =
    if frameCount <= 0 then 0
    else
        let buf = Array.zeroCreate<int> frameCount
        renderBlock g frameCount buf

// ---- Minimal Binary Wire Dispatcher for JS `browser_webaudio_call` ---------
// Op 1: createOscillator (u8 waveform, f64 freq) -> [i32 oscId]
// Op 2: createGain (f64 gain) -> [i32 gainId]
// Op 3: createBufferSource (i32 channels, i32 sampleRate, i32 sampleCount, f32[] samples) -> [i32 srcId]
// Op 4: connect (u8 kind: 0=osc,1=gain,2=bufSrc, i32 srcId, i32 destId) -> [i32 ok]
// Op 5: startOscillator (i32 oscId, i32 whenFrame) -> [i32 ok]
// Op 6: stopOscillator (i32 oscId, i32 whenFrame) -> [i32 ok]
// Op 7: setOscParam (i32 oscId, u8 param: 0=freq,1=detune,2=gain,3=waveform, f64 value) -> [i32 ok]
// Op 8: setGain (i32 gainId, f64 value) -> [i32 ok]
// Op 9: startBufferSource (i32 srcId, i32 whenFrame, f64 offsetSec) -> [i32 ok]
// Op 10: stopBufferSource (i32 srcId, i32 whenFrame) -> [i32 ok]
// Op 11: renderFrames (i32 frameCount) -> [i32 rendered] + S16_LE stereo bytes (4 * rendered)
// Op 12: readRingFrames (i32 frameCount) -> [i32 read] + S16_LE stereo bytes (4 * read)

let private waRdI32 (b: byte[]) (off: int) : int =
    (int b.[off] &&& 0xFF)
    ||| ((int b.[off + 1] &&& 0xFF) <<< 8)
    ||| ((int b.[off + 2] &&& 0xFF) <<< 16)
    ||| ((int b.[off + 3] &&& 0xFF) <<< 24)

let private waWrI32 (b: byte[]) (off: int) (v: int) : unit =
    b.[off] <- byte (v &&& 0xFF)
    b.[off + 1] <- byte ((v >>> 8) &&& 0xFF)
    b.[off + 2] <- byte ((v >>> 16) &&& 0xFF)
    b.[off + 3] <- byte ((v >>> 24) &&& 0xFF)

let private waRdF64 (b: byte[]) (off: int) : float =
    let lo = uint64 (uint32 (waRdI32 b off))
    let hi = uint64 (uint32 (waRdI32 b (off + 4)))
    System.BitConverter.Int64BitsToDouble (int64 (lo ||| (hi <<< 32)))

let private waF32BitsToFloat (bits: int) : float =
    let u = uint32 bits
    let sign = uint64 (u >>> 31) <<< 63
    let exp = int ((u >>> 23) &&& 0xFFu)
    let mant = uint64 (u &&& 0x7FFFFFu)
    let f64Bits =
        if exp = 0xFF then
            sign ||| (0x7FFUL <<< 52) ||| (mant <<< 29)
        elif exp = 0 then
            if mant = 0UL then sign
            else
                let mutable m = mant
                let mutable e = 897
                while (m &&& 0x800000UL) = 0UL do
                    m <- m <<< 1
                    e <- e - 1
                sign ||| (uint64 e <<< 52) ||| ((m &&& 0x7FFFFFUL) <<< 29)
        else
            sign ||| (uint64 (exp + 896) <<< 52) ||| (mant <<< 29)
    System.BitConverter.Int64BitsToDouble (int64 f64Bits)

let private waRdF32 (b: byte[]) (off: int) : float =
    waF32BitsToFloat (waRdI32 b off)

let private waWaveformOf (code: int) : Waveform =
    match code with
    | 1 -> Square
    | 2 -> Sawtooth
    | 3 -> Triangle
    | _ -> Sine

let private waReplyI32 (v: int) : byte[] =
    let out = Array.zeroCreate<byte> 4
    waWrI32 out 0 v
    out

let private waFindOsc (g: AudioGraph) (id: int) : OscillatorNode option =
    let mutable found = None
    let mutable i = 0
    while found.IsNone && i < g.Oscillators.Count do
        if g.Oscillators.[i].Id = id then found <- Some g.Oscillators.[i]
        i <- i + 1
    found

let private waFindBufSrc (g: AudioGraph) (id: int) : AudioBufferSourceNode option =
    let mutable found = None
    let mutable i = 0
    while found.IsNone && i < g.BufferSources.Count do
        if g.BufferSources.[i].Id = id then found <- Some g.BufferSources.[i]
        i <- i + 1
    found

let dispatchAudioOp (g: AudioGraph) (op: int) (payload: byte[]) : byte[] =
    match op with
    | 1 when payload.Length >= 9 ->
        let osc = createOscillator g (waWaveformOf (int payload.[0])) (waRdF64 payload 1)
        waReplyI32 osc.Id
    | 2 when payload.Length >= 8 ->
        let gn = createGain g (waRdF64 payload 0)
        waReplyI32 gn.Id
    | 3 when payload.Length >= 12 ->
        let ch = waRdI32 payload 0
        let sr = waRdI32 payload 4
        let count = waRdI32 payload 8
        if count >= 0 && 12 + count * 4 <= payload.Length then
            let samples = Array.zeroCreate<float> count
            for i = 0 to count - 1 do
                samples.[i] <- waRdF32 payload (12 + i * 4)
            let node = createBufferSource g ch sr samples
            waReplyI32 node.Id
        else waReplyI32 0
    | 4 when payload.Length >= 9 ->
        let kind = int payload.[0]
        let srcId = waRdI32 payload 1
        let destId = waRdI32 payload 5
        match kind with
        | 0 ->
            match waFindOsc g srcId with
            | Some o -> connectOscillator o destId; waReplyI32 1
            | None -> waReplyI32 0
        | 1 ->
            match findGainNode g srcId with
            | Some gn -> connectGain gn destId; waReplyI32 1
            | None -> waReplyI32 0
        | 2 ->
            match waFindBufSrc g srcId with
            | Some s -> connectBufferSource s destId; waReplyI32 1
            | None -> waReplyI32 0
        | _ -> waReplyI32 0
    | 5 when payload.Length >= 8 ->
        match waFindOsc g (waRdI32 payload 0) with
        | Some o -> startOscillator o (int64 (waRdI32 payload 4)); waReplyI32 1
        | None -> waReplyI32 0
    | 6 when payload.Length >= 8 ->
        match waFindOsc g (waRdI32 payload 0) with
        | Some o -> stopOscillator o (int64 (waRdI32 payload 4)); waReplyI32 1
        | None -> waReplyI32 0
    | 7 when payload.Length >= 13 ->
        match waFindOsc g (waRdI32 payload 0) with
        | Some o ->
            let param = int payload.[4]
            let v = waRdF64 payload 5
            if param = 0 then o.Frequency <- v
            elif param = 1 then o.DetuneCents <- v
            elif param = 2 then o.Gain <- v
            elif param = 3 then o.Waveform <- waWaveformOf (int v)
            waReplyI32 1
        | None -> waReplyI32 0
    | 8 when payload.Length >= 12 ->
        match findGainNode g (waRdI32 payload 0) with
        | Some gn -> gn.Gain <- waRdF64 payload 4; waReplyI32 1
        | None -> waReplyI32 0
    | 9 when payload.Length >= 16 ->
        match waFindBufSrc g (waRdI32 payload 0) with
        | Some s ->
            startBufferSource s (int64 (waRdI32 payload 4)) (waRdF64 payload 8)
            waReplyI32 1
        | None -> waReplyI32 0
    | 10 when payload.Length >= 8 ->
        match waFindBufSrc g (waRdI32 payload 0) with
        | Some s -> stopBufferSource s (int64 (waRdI32 payload 4)); waReplyI32 1
        | None -> waReplyI32 0
    | 11 when payload.Length >= 4 ->
        let req = audioClampI 0 16384 (waRdI32 payload 0)
        let frames = Array.zeroCreate<int> req
        let rendered = renderBlock g req frames
        let out = Array.zeroCreate<byte> (4 + rendered * 4)
        waWrI32 out 0 rendered
        for i = 0 to rendered - 1 do
            waWrI32 out (4 + i * 4) frames.[i]
        out
    | 12 when payload.Length >= 4 ->
        let req = audioClampI 0 16384 (waRdI32 payload 0)
        match g.RingHook with
        | None -> waReplyI32 0
        | Some ring ->
            let frames = Array.zeroCreate<int> req
            let got = pcmRingReadFrames ring frames 0 req
            let out = Array.zeroCreate<byte> (4 + got * 4)
            waWrI32 out 0 got
            for i = 0 to got - 1 do
                waWrI32 out (4 + i * 4) frames.[i]
            out
    | _ -> waReplyI32 0

#if !HOST_TEST
// ============================================================================
// In-OS HDA Control Endpoint Service & Delegated Playback Ports
// ============================================================================

// Only this process holds the HDA control endpoint. The launch capability
// introduces a fresh, playback-only pair for each browser. A retired browser
// cannot leave stale samples for its successor or issue device commands.
type Factory = private { Introduce: SendEndpoint }
type Port = private { Submit: SendEndpoint; Clock: RecvEndpoint; mutable Serial: int }
type private Lane = { Input: RecvEndpoint; Progress: SendEndpoint }

let private reclaim (audio: AudioClient) =
    let rx = audio.Play.Complete
    let mutable h = endpointTryRecv rx
    while h > 0 do
        let taken = pcmTakeBuf rx h
        if taken > 0 then bufRelease taken
        h <- endpointTryRecv rx

let private command (audio: AudioClient) cmd =
    if endpointTrySend audio.Control cmd <> 1 then false
    else
        let ack = syncUntil (endpointRecvEvent audio.Ack) (deadlineInMs 500L<ms>)
        if ack < 0 then endpointCloseSend audio.Control |> ignore
        ack = cmd + 32768

// Completion of a PCM buffer means it is *queued* for DMA, not audible.
// Report the driver's measured playback cursor rather than buffer returns.
let private report (audio: AudioClient) lane serial previous raw =
    let h = pcmTakeBuf audio.Status raw
    if h = 0 then -1L
    else
        let p = bufAddrPtr h
        let frames = kRd64 p (AS_FRAMES * 8<bytes>)
        let gaps = int (kRd64 p (AS_UNDERRUNS * 8<bytes>))
        bufRelease h
        // A stopped driver answers immediately instead of arming a period.
        if frames <= previous || endpointTrySend4 lane.Progress serial (int frames) (int (frames >>> 32)) gaps < 0 then -1L
        else frames

let private serve (audio: AudioClient, inbox) =
    bufCapStrict ()
    let lanes = Array.create 16 { Input = 0L<recvendpoint>; Progress = 0L<sendendpoint> }
    let mutable selected = -1
    let mutable active = -1
    let mutable serial = 0
    let mutable periods = 0
    let mutable cursor = 0L
    let mutable factory = true
    let mutable due = deadlineNever
    let mutable live = 0
    let listen () =
        let mutable events = if factory then Wrap(endpointRecvEvent inbox, fun v -> selected <- -1; v) else Never
        let watch i = Wrap(endpointRecvEvent lanes.[i].Input, fun v -> selected <- i; v)
        for i = 0 to lanes.Length - 1 do
            if lanes.[i].Input <> 0L<recvendpoint> then events <- Choose(events, watch i)
        events
    let progress = Wrap(endpointRecvEvent audio.Status, fun v -> selected <- -2; v)
    let mutable wait = listen ()
    let arm () =
        if endpointTrySend audio.Control audCmdProgress <> 1 then false
        else
            due <- deadlineInMs 250L<ms>
            true
    let stop failed =
        if active >= 0 then
            if failed then endpointTrySend4 lanes.[active].Progress serial 0 0 -1 |> ignore
            command audio audCmdStop |> ignore
            // Stop publishes a pending progress response before the ack.
            if not (deadlineIsNever due) then
                let h = pcmTakeBuf audio.Status (endpointTryRecv audio.Status)
                if h > 0 then bufRelease h
            reclaim audio
            active <- -1
            due <- deadlineNever
    while factory || live > 0 do
        let word = syncUntil (if deadlineIsNever due then wait else Choose(progress, wait)) due
        if word <> NOT_READY then
            if selected = -2 then
                due <- deadlineNever
                reclaim audio
                cursor <- report audio lanes.[active] serial cursor word
                if cursor < 0L || not (arm ()) then stop true
            elif selected < 0 then
                if word = ENDPOINT_CLOSED then factory <- false
                else
                    let struct (ok, _, req, rep) = endpointTryRead3 inbox
                    if ok = 1 then
                        let struct (tx, rx) = endpointAccept inbox req rep
                        if tx <> 0L<sendendpoint> then
                            let mutable slot = 0
                            while slot < lanes.Length && lanes.[slot].Input <> 0L<recvendpoint> do slot <- slot + 1
                            // Do not let the producer publish grants to a
                            // still-revocable, pending introduction.
                            if slot < lanes.Length && endpointTrySend tx 1 = 1 then
                                lanes.[slot] <- { Input = rx; Progress = tx }
                                live <- live + 1
                            else
                                endpointCloseRecv rx |> ignore
                                endpointCloseSend tx |> ignore
                wait <- listen ()
            elif word = ENDPOINT_CLOSED then
                if active = selected then stop false
                endpointCloseSend lanes.[selected].Progress |> ignore
                lanes.[selected] <- { Input = 0L<recvendpoint>; Progress = 0L<sendendpoint> }
                live <- live - 1
                wait <- listen ()
            elif word = 0 then
                if active = selected then stop false
            elif word < bufMax then
                // A new playback epoch supersedes all old pre-roll and DMA.
                stop (active <> selected)
                active <- selected
                serial <- word
                periods <- 0
                cursor <- 0L
            else
                let h = pcmTakeBuf lanes.[selected].Input word
                if h > 0 then
                    if active <> selected then bufRelease h
                    elif bufLen h <> audPeriodBytes || pcmSendBuf audio.Play.Submit h <> 1 then
                        bufRelease h
                        stop true
                    elif periods < audPeriods then
                        periods <- periods + 1
                        if periods = audPeriods then
                            if not (command audio audCmdStart && arm ()) then stop true
        if deadlinePassed due then stop true

let grant client =
    let struct (ctl, tx, rx) = endpointCreate 64
    let service =
        spawnWithEndpointWiring "web-audio" 0 (heapSize 1048576L<bytes>) 0L<bytes>
            (fun who ->
                let port = audioClientMove client who
                let incoming = endpointMoveRecv rx who false
                if audioClientWired port && incoming <> 0L<recvendpoint> then Some (port, incoming)
                else None) serve
    if service = 0L<procidentity> then
        endpointRevoke ctl |> ignore
        { Introduce = 0L<sendendpoint> }
    else { Introduce = tx }

let move factory who =
    let tx = endpointMoveSend factory.Introduce who true
    if tx = 0L<sendendpoint> then None else Some { Introduce = tx }

let delegatePort factory who =
    let struct (a, progress, clock) = endpointCreate 64
    let struct (b, submit, input) = endpointCreate 32
    let target = endpointMoveRecv clock who false
    let source = endpointMoveSend submit who false
    if target <> 0L<recvendpoint> && source <> 0L<sendendpoint> &&
       endpointIntroduce factory.Introduce 1 0 progress input then
        Some { Submit = source; Clock = target; Serial = 0 }
    else
        endpointRevoke a |> ignore
        endpointRevoke b |> ignore
        None

// Per-tab cursors share one delegated output. All calls on this side are
// nonblocking; an old tab cannot flush its replacement's epoch.
type Output = private {
    Port: Port; Serial: int; mutable Sent: int64; mutable Played: int64
    mutable Deadline: Deadline }

let stop output =
    if output.Port.Serial = output.Serial then endpointTrySend output.Port.Submit 0 |> ignore

let start (port: Port) =
    let serial = port.Serial % (bufMax - 1) + 1
    if port.Serial = 0 && endpointTryRecv port.Clock <> 1 then None
    elif endpointSendRoom port.Submit < 2 || endpointTrySend port.Submit serial <> 1 then None
    else
        port.Serial <- serial
        Some { Port = port; Serial = serial; Sent = 0L; Played = 0L; Deadline = deadlineInMs 1000L<ms> }

let sent output = output.Sent
let played output = output.Played
let progressEvent output = EndpointReadable output.Port.Clock
let progressDeadline output = output.Deadline
let hungry output = output.Sent - output.Played < int64 ((audPeriods + 4) * pcmPeriodFrames)

let submit output h =
    let port = output.Port
    if output.Serial <> port.Serial || endpointSendRoom port.Submit < 2 || pcmSendBuf port.Submit h <> 1 then
        bufRelease h
        false
    else
        output.Sent <- output.Sent + int64 pcmPeriodFrames
        if output.Sent = int64 (audPeriods * pcmPeriodFrames) then output.Deadline <- deadlineInMs 1000L<ms>
        true

// Negative = output lost, positive = discontinuity (restart from playhead).
let poll output =
    let mutable result = 0
    let mutable more = output.Serial = output.Port.Serial
    while more do
        let struct (serial, lo, hi, gaps) = endpointTryRecv4 output.Port.Clock
        if serial < 0 then
            more <- false
            if serial = ENDPOINT_CLOSED then result <- -1
        elif serial = output.Serial then
            if gaps < 0 then result <- -1
            else
                let n = (int64 hi <<< 32) ||| (int64 lo &&& 0xFFFFFFFFL)
                if n > output.Played then
                    output.Played <- min n output.Sent
                    output.Deadline <- deadlineInMs 1000L<ms>
                if gaps > 0 then result <- 1
    if output.Serial <> output.Port.Serial || deadlinePassed output.Deadline then -1 else result

/// Pump rendered AudioGraph periods directly into an active HDA Output while hungry.
let pumpGraphToOutput (graph: AudioGraph) (output: Output) : bool =
    let mutable pushed = false
    let mutable ok = true
    let scratch = Array.zeroCreate<int> pcmPeriodFrames
    while ok && hungry output do
        let h = bufAllocTry audPeriodBytes
        if h = 0 then ok <- false
        else
            renderBlock graph pcmPeriodFrames scratch |> ignore
            let ptr = bufAddrPtr h
            for i = 0 to pcmPeriodFrames - 1 do
                kWr32 ptr (i * pcmFrameSize) scratch.[i]
            ok <- submit output h
            if ok then pushed <- true
    pushed
#endif
