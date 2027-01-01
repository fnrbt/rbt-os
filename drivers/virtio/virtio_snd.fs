module VirtioSnd

// ============================================================================
// Guest-Side VirtIO 1.2 Sound Driver (PCI 0x1AF4:0x1059, Device ID 25)
// OASIS VirtIO 1.2 §5.14 (Sound Device).
//
// Virtqueues:
//   - controlq (0): JACK_INFO, PCM_INFO, PCM_SET_PARAMS, PCM_PREPARE,
//                   PCM_RELEASE, PCM_START, PCM_STOP
//   - eventq   (1): JACK_CONNECTED, JACK_DISCONNECTED, PCM_PERIOD_ELAPSED, XRUN
//   - txq      (2): zero-copy PCM playback from caller SharedBuffer/OwnedBuf
//   - rxq      (3): zero-copy PCM capture directly into caller SharedBuffer/OwnedBuf
//
// Architecture compliance (os/ARCHITECTURE.md):
//   - Zero ambient authority: takes an explicit attenuated VirtioTransport.
//   - Zero globals, zero [<NoAlloc>], zero manual free/bail ladders.
//   - Speaks generic Rbt.Contracts AudioControl.protocol.fs (Settings/Mixer)
//     and AudioStream.protocol.fs (attenuated per-stream PCM data-plane).
// ============================================================================

open VirtioRng.Transport

[<Literal>]
let VIRTIO_ID_SND = 25

[<Literal>]
let VIRTIO_PCI_DEVICE_SND = 0x1059

// Virtqueue indices (OASIS VirtIO 1.2 §5.14.2)
[<Literal>]
let Q_CONTROL = 0

[<Literal>]
let Q_EVENT = 1

[<Literal>]
let Q_TX = 2

[<Literal>]
let Q_RX = 3

// Device config offsets (OASIS VirtIO 1.2 §5.14.4, 12 bytes)
[<Literal>]
let CFG_JACKS = 0

[<Literal>]
let CFG_STREAMS = 4

[<Literal>]
let CFG_CHMAPS = 8

// Control request codes (OASIS VirtIO 1.2 §5.14.6.1)
[<Literal>]
let VIRTIO_SND_R_JACK_INFO = 0x0001u

[<Literal>]
let VIRTIO_SND_R_JACK_REMAP = 0x0002u

[<Literal>]
let VIRTIO_SND_R_PCM_INFO = 0x0100u

[<Literal>]
let VIRTIO_SND_R_PCM_SET_PARAMS = 0x0101u

[<Literal>]
let VIRTIO_SND_R_PCM_PREPARE = 0x0102u

[<Literal>]
let VIRTIO_SND_R_PCM_RELEASE = 0x0103u

[<Literal>]
let VIRTIO_SND_R_PCM_START = 0x0104u

[<Literal>]
let VIRTIO_SND_R_PCM_STOP = 0x0105u

// Event codes (OASIS VirtIO 1.2 §5.14.6.3)
[<Literal>]
let VIRTIO_SND_EVT_JACK_CONNECTED = 0x1000u

[<Literal>]
let VIRTIO_SND_EVT_JACK_DISCONNECTED = 0x1001u

[<Literal>]
let VIRTIO_SND_EVT_PCM_PERIOD_ELAPSED = 0x1100u

[<Literal>]
let VIRTIO_SND_EVT_PCM_XRUN = 0x1101u

// Status codes
[<Literal>]
let VIRTIO_SND_S_OK = 0x8000u

[<Literal>]
let VIRTIO_SND_S_BAD_MSG = 0x8001u

[<Literal>]
let VIRTIO_SND_S_NOT_SUPP = 0x8002u

[<Literal>]
let VIRTIO_SND_S_IO_ERR = 0x8003u

// PCM directions (OASIS VirtIO 1.2 §5.14.6.6)
[<Literal>]
let VIRTIO_SND_D_OUTPUT = 0uy

[<Literal>]
let VIRTIO_SND_D_INPUT = 1uy

// PCM formats (OASIS VirtIO 1.2 §5.14.6.6)
[<Literal>]
let VIRTIO_SND_PCM_FMT_S16 = 5uy

[<Literal>]
let VIRTIO_SND_PCM_FMT_S24 = 15uy

[<Literal>]
let VIRTIO_SND_PCM_FMT_S32 = 17uy

[<Literal>]
let VIRTIO_SND_PCM_FMT_FLOAT = 19uy

// PCM sample rates (OASIS VirtIO 1.2 §5.14.6.6)
[<Literal>]
let VIRTIO_SND_PCM_RATE_8000 = 1uy

[<Literal>]
let VIRTIO_SND_PCM_RATE_16000 = 3uy

[<Literal>]
let VIRTIO_SND_PCM_RATE_22050 = 4uy

[<Literal>]
let VIRTIO_SND_PCM_RATE_32000 = 5uy

[<Literal>]
let VIRTIO_SND_PCM_RATE_44100 = 6uy

[<Literal>]
let VIRTIO_SND_PCM_RATE_48000 = 7uy

[<Literal>]
let VIRTIO_SND_PCM_RATE_64000 = 8uy

[<Literal>]
let VIRTIO_SND_PCM_RATE_88200 = 9uy

[<Literal>]
let VIRTIO_SND_PCM_RATE_96000 = 10uy

[<Literal>]
let VIRTIO_SND_PCM_RATE_176400 = 11uy

[<Literal>]
let VIRTIO_SND_PCM_RATE_192000 = 12uy

[<Literal>]
let private JACK_INFO_SIZE = 24

[<Literal>]
let private PCM_INFO_SIZE = 32

[<Literal>]
let private EVENT_SLOT_COUNT = 8

type JackInfo =
    { JackId: int
      HdaFnNid: uint32
      Features: uint32
      HdaDefConf: uint32
      HdaCaps: uint32
      mutable Connected: bool }

type PcmStreamPhase =
    | Idle
    | ParamsSet
    | Prepared
    | Running

type PcmStreamInfo =
    { StreamId: int
      HdaFnNid: uint32
      Features: uint32
      FormatsMask: uint64
      RatesMask: uint64
      Direction: byte
      ChannelsMin: byte
      ChannelsMax: byte
      mutable Phase: PcmStreamPhase
      mutable RateHz: int
      mutable Channels: byte
      mutable Format: AudioStream.PcmFormat
      mutable PeriodBytes: int
      mutable BufferBytes: int
      mutable VolumePermille: uint16
      mutable Muted: bool
      mutable Xruns: int
      mutable TotalFrames: int64 }

[<NoEquality; NoComparison>]
type EventSlot =
    { Buffer: OwnedBuf
      mutable Token: int }

[<NoEquality; NoComparison>]
type SndDevice =
    { Transport: VirtioTransport
      ControlQSize: int
      EventQSize: int
      TxQSize: int
      RxQSize: int
      JackCount: int
      StreamCount: int
      ChmapCount: int
      Jacks: JackInfo[]
      Streams: PcmStreamInfo[]
      EventSlots: EventSlot[]
      mutable DefaultOutputId: int
      mutable DefaultInputId: int }

/// Attenuated capability for one PCM stream (never exposes global routing or sibling streams).
[<NoEquality; NoComparison>]
type SndStreamCap =
    private
        { Device: SndDevice
          StreamId: int
          mutable Closed: bool }

let private pcmFormatToVirtio (fmt: AudioStream.PcmFormat) : byte =
    match fmt with
    | AudioStream.PcmFormat.S16Le -> VIRTIO_SND_PCM_FMT_S16
    | AudioStream.PcmFormat.S24Le -> VIRTIO_SND_PCM_FMT_S24
    | AudioStream.PcmFormat.S32Le -> VIRTIO_SND_PCM_FMT_S32
    | AudioStream.PcmFormat.F32Le -> VIRTIO_SND_PCM_FMT_FLOAT

let private bytesPerSample (fmt: AudioStream.PcmFormat) : int =
    match fmt with
    | AudioStream.PcmFormat.S16Le -> 2
    | AudioStream.PcmFormat.S24Le -> 4
    | AudioStream.PcmFormat.S32Le -> 4
    | AudioStream.PcmFormat.F32Le -> 4

let private rateHzToVirtio (rateHz: int) : byte option =
    match rateHz with
    | 8000 -> Some VIRTIO_SND_PCM_RATE_8000
    | 16000 -> Some VIRTIO_SND_PCM_RATE_16000
    | 22050 -> Some VIRTIO_SND_PCM_RATE_22050
    | 32000 -> Some VIRTIO_SND_PCM_RATE_32000
    | 44100 -> Some VIRTIO_SND_PCM_RATE_44100
    | 48000 -> Some VIRTIO_SND_PCM_RATE_48000
    | 64000 -> Some VIRTIO_SND_PCM_RATE_64000
    | 88200 -> Some VIRTIO_SND_PCM_RATE_88200
    | 96000 -> Some VIRTIO_SND_PCM_RATE_96000
    | 176400 -> Some VIRTIO_SND_PCM_RATE_176400
    | 192000 -> Some VIRTIO_SND_PCM_RATE_192000
    | _ -> None

let private controlSimpleCmd (transport: VirtioTransport) (code: uint32) (streamId: int) : VirtioResult<unit> =
    match transport.AllocBuf 8, transport.AllocBuf 4 with
    | Some req, Some resp ->
        bufWrite32 req 0 code
        bufWrite32 req 4 (uint32 streamId)
        bufWrite32 resp 0 0u
        match transport.Transact Q_CONTROL [| ReadSeg (req, 0, 8); WriteSeg (resp, 0, 4) |] 500000 with
        | None -> Err "virtio-snd: controlq timeout"
        | Some _ ->
            let status = bufRead32 resp 0
            if status = VIRTIO_SND_S_OK then Ok ()
            elif status = VIRTIO_SND_S_NOT_SUPP then Err "virtio-snd: command unsupported"
            elif status = VIRTIO_SND_S_BAD_MSG then Err "virtio-snd: bad control message"
            else Err "virtio-snd: control I/O error"
    | _ -> Err "virtio-snd: OwnedBuf alloc failed"

let private queryJackInfo (transport: VirtioTransport) (count: int) : VirtioResult<JackInfo[]> =
    if count <= 0 then Ok [||]
    else
        let respLen = 4 + count * JACK_INFO_SIZE
        match transport.AllocBuf 16, transport.AllocBuf respLen with
        | Some req, Some resp ->
            bufWrite32 req 0 VIRTIO_SND_R_JACK_INFO
            bufWrite32 req 4 0u
            bufWrite32 req 8 (uint32 count)
            bufWrite32 req 12 (uint32 JACK_INFO_SIZE)
            bufZero resp 0 respLen
            match transport.Transact Q_CONTROL [| ReadSeg (req, 0, 16); WriteSeg (resp, 0, respLen) |] 500000 with
            | None -> Err "virtio-snd: JACK_INFO timeout"
            | Some _ ->
                let status = bufRead32 resp 0
                if status = VIRTIO_SND_S_NOT_SUPP then Ok [||]
                elif status <> VIRTIO_SND_S_OK then Err "virtio-snd: JACK_INFO rejected"
                else
                    let jacks =
                        Array.init count (fun i ->
                            let off = 4 + i * JACK_INFO_SIZE
                            { JackId = i
                              HdaFnNid = bufRead32 resp off
                              Features = bufRead32 resp (off + 4)
                              HdaDefConf = bufRead32 resp (off + 8)
                              HdaCaps = bufRead32 resp (off + 12)
                              Connected = bufRead8 resp (off + 16) <> 0uy })
                    Ok jacks
        | _ -> Err "virtio-snd: JACK_INFO OwnedBuf alloc failed"

let private queryPcmInfo (transport: VirtioTransport) (count: int) : VirtioResult<PcmStreamInfo[]> =
    if count <= 0 then Ok [||]
    else
        let respLen = 4 + count * PCM_INFO_SIZE
        match transport.AllocBuf 16, transport.AllocBuf respLen with
        | Some req, Some resp ->
            bufWrite32 req 0 VIRTIO_SND_R_PCM_INFO
            bufWrite32 req 4 0u
            bufWrite32 req 8 (uint32 count)
            bufWrite32 req 12 (uint32 PCM_INFO_SIZE)
            bufZero resp 0 respLen
            match transport.Transact Q_CONTROL [| ReadSeg (req, 0, 16); WriteSeg (resp, 0, respLen) |] 500000 with
            | None -> Err "virtio-snd: PCM_INFO timeout"
            | Some _ ->
                let status = bufRead32 resp 0
                if status <> VIRTIO_SND_S_OK then Err "virtio-snd: PCM_INFO rejected"
                else
                    let streams =
                        Array.init count (fun i ->
                            let off = 4 + i * PCM_INFO_SIZE
                            { StreamId = i
                              HdaFnNid = bufRead32 resp off
                              Features = bufRead32 resp (off + 4)
                              FormatsMask = bufRead64 resp (off + 8)
                              RatesMask = bufRead64 resp (off + 16)
                              Direction = bufRead8 resp (off + 24)
                              ChannelsMin = bufRead8 resp (off + 25)
                              ChannelsMax = bufRead8 resp (off + 26)
                              Phase = Idle
                              RateHz = 48000
                              Channels = 2uy
                              Format = AudioStream.PcmFormat.S16Le
                              PeriodBytes = 0
                              BufferBytes = 0
                              VolumePermille = 1000us
                              Muted = false
                              Xruns = 0
                              TotalFrames = 0L })
                    Ok streams
        | _ -> Err "virtio-snd: PCM_INFO OwnedBuf alloc failed"

let private postEventSlots (transport: VirtioTransport) (slots: EventSlot[]) : unit =
    let mutable posted = 0
    for i = 0 to slots.Length - 1 do
        if slots.[i].Token < 0 then
            bufZero slots.[i].Buffer 0 8
            let tok = transport.Submit Q_EVENT [| WriteSeg (slots.[i].Buffer, 0, 8) |]
            if tok >= 0 then
                slots.[i].Token <- tok
                posted <- posted + 1
    if posted > 0 then
        transport.Kick Q_EVENT

/// Initialize a guest VirtIO 1.2 Sound device over an attenuated transport:
/// negotiates VERSION_1, sets up controlq/eventq/txq/rxq, pre-posts event buffers,
/// and queries JACK_INFO and PCM_INFO.
let init (transport: VirtioTransport) : VirtioResult<SndDevice> =
    if transport.DeviceId <> VIRTIO_ID_SND then
        Err "virtio-snd: unexpected VirtIO device ID"
    else
        match transport.NegotiateFeatures VIRTIO_F_VERSION_1 with
        | None ->
            transport.SetFailed ()
            Err "virtio-snd: VIRTIO_F_VERSION_1 negotiation failed"
        | Some _ ->
            let ctlSz = transport.SetupQueue Q_CONTROL
            let evtSz = transport.SetupQueue Q_EVENT
            let txSz = transport.SetupQueue Q_TX
            let rxSz = transport.SetupQueue Q_RX
            if ctlSz <= 0 || evtSz <= 0 || txSz <= 0 || rxSz <= 0 then
                transport.SetFailed ()
                Err "virtio-snd: queue setup failed"
            else
                transport.SetDriverOk ()
                let jackCount = min 32 (int (transport.ReadConfig32 CFG_JACKS))
                let streamCount = min 32 (int (transport.ReadConfig32 CFG_STREAMS))
                let chmapCount = int (transport.ReadConfig32 CFG_CHMAPS)
                let evtCount = min EVENT_SLOT_COUNT evtSz
                let evtSlots = ResizeArray<EventSlot>()
                for _ = 0 to evtCount - 1 do
                    match transport.AllocBuf 8 with
                    | Some b -> evtSlots.Add { Buffer = b; Token = -1 }
                    | None -> ()
                let slotsArr = evtSlots.ToArray()
                postEventSlots transport slotsArr
                match queryJackInfo transport jackCount with
                | Err e ->
                    transport.SetFailed ()
                    Err e
                | Ok jacks ->
                    match queryPcmInfo transport streamCount with
                    | Err e ->
                        transport.SetFailed ()
                        Err e
                    | Ok streams ->
                        let mutable defOut = -1
                        let mutable defIn = -1
                        for i = 0 to streams.Length - 1 do
                            if streams.[i].Direction = VIRTIO_SND_D_OUTPUT && defOut < 0 then defOut <- i
                            elif streams.[i].Direction = VIRTIO_SND_D_INPUT && defIn < 0 then defIn <- i
                        Ok
                            { Transport = transport
                              ControlQSize = ctlSz
                              EventQSize = evtSz
                              TxQSize = txSz
                              RxQSize = rxSz
                              JackCount = jackCount
                              StreamCount = streamCount
                              ChmapCount = chmapCount
                              Jacks = jacks
                              Streams = streams
                              EventSlots = slotsArr
                              DefaultOutputId = defOut
                              DefaultInputId = defIn }

// ============================================================================
// OASIS VirtIO 1.2 PCM Lifecycle & Zero-Copy TX/RX Transfers
// ============================================================================

let pcmSetParams
    (dev: SndDevice)
    (streamId: int)
    (rateHz: int)
    (channels: byte)
    (fmt: AudioStream.PcmFormat)
    (bufferBytes: int)
    (periodBytes: int)
    : VirtioResult<unit> =
    if streamId < 0 || streamId >= dev.Streams.Length then
        Err "virtio-snd: invalid stream id"
    else
        let s = dev.Streams.[streamId]
        let vFmt = pcmFormatToVirtio fmt
        match rateHzToVirtio rateHz with
        | None -> Err "virtio-snd: unsupported sample rate"
        | Some vRate ->
            let fmtOk = (s.FormatsMask &&& (1UL <<< int vFmt)) <> 0UL
            let rateOk = (s.RatesMask &&& (1UL <<< int vRate)) <> 0UL
            let chOk = channels >= s.ChannelsMin && channels <= s.ChannelsMax && channels > 0uy
            if not fmtOk || not rateOk || not chOk || periodBytes <= 0 || bufferBytes < periodBytes then
                Err "virtio-snd: parameters unsupported by stream"
            else
                match dev.Transport.AllocBuf 24, dev.Transport.AllocBuf 4 with
                | Some req, Some resp ->
                    bufWrite32 req 0 VIRTIO_SND_R_PCM_SET_PARAMS
                    bufWrite32 req 4 (uint32 streamId)
                    bufWrite32 req 8 (uint32 bufferBytes)
                    bufWrite32 req 12 (uint32 periodBytes)
                    bufWrite32 req 16 0u // features
                    bufWrite8 req 20 channels
                    bufWrite8 req 21 vFmt
                    bufWrite8 req 22 vRate
                    bufWrite8 req 23 0uy
                    bufWrite32 resp 0 0u
                    match dev.Transport.Transact Q_CONTROL [| ReadSeg (req, 0, 24); WriteSeg (resp, 0, 4) |] 500000 with
                    | None -> Err "virtio-snd: PCM_SET_PARAMS timeout"
                    | Some _ ->
                        if bufRead32 resp 0 <> VIRTIO_SND_S_OK then Err "virtio-snd: PCM_SET_PARAMS rejected"
                        else
                            s.RateHz <- rateHz
                            s.Channels <- channels
                            s.Format <- fmt
                            s.PeriodBytes <- periodBytes
                            s.BufferBytes <- bufferBytes
                            s.Phase <- ParamsSet
                            Ok ()
                | _ -> Err "virtio-snd: PCM_SET_PARAMS OwnedBuf alloc failed"

let pcmPrepare (dev: SndDevice) (streamId: int) : VirtioResult<unit> =
    if streamId < 0 || streamId >= dev.Streams.Length then Err "virtio-snd: invalid stream id"
    else
        match controlSimpleCmd dev.Transport VIRTIO_SND_R_PCM_PREPARE streamId with
        | Ok () ->
            dev.Streams.[streamId].Phase <- Prepared
            Ok ()
        | Err e -> Err e

let pcmStart (dev: SndDevice) (streamId: int) : VirtioResult<unit> =
    if streamId < 0 || streamId >= dev.Streams.Length then Err "virtio-snd: invalid stream id"
    else
        match controlSimpleCmd dev.Transport VIRTIO_SND_R_PCM_START streamId with
        | Ok () ->
            dev.Streams.[streamId].Phase <- Running
            Ok ()
        | Err e -> Err e

let pcmStop (dev: SndDevice) (streamId: int) : VirtioResult<unit> =
    if streamId < 0 || streamId >= dev.Streams.Length then Err "virtio-snd: invalid stream id"
    else
        match controlSimpleCmd dev.Transport VIRTIO_SND_R_PCM_STOP streamId with
        | Ok () ->
            dev.Streams.[streamId].Phase <- Prepared
            Ok ()
        | Err e -> Err e

let pcmRelease (dev: SndDevice) (streamId: int) : VirtioResult<unit> =
    if streamId < 0 || streamId >= dev.Streams.Length then Err "virtio-snd: invalid stream id"
    else
        match controlSimpleCmd dev.Transport VIRTIO_SND_R_PCM_RELEASE streamId with
        | Ok () ->
            dev.Streams.[streamId].Phase <- ParamsSet
            Ok ()
        | Err e -> Err e

/// Zero-copy playback transfer on `txq (2)`: chains [hdr4 (RO), pcmBuf (RO), status8 (WO)].
let submitPlayback (dev: SndDevice) (streamId: int) (pcmBuf: OwnedBuf) (byteLen: int) : VirtioResult<uint32> =
    if streamId < 0 || streamId >= dev.Streams.Length then Err "virtio-snd: invalid stream id"
    elif dev.Streams.[streamId].Direction <> VIRTIO_SND_D_OUTPUT then Err "virtio-snd: stream is not playback"
    elif byteLen <= 0 || byteLen > bufCapacity pcmBuf then Err "virtio-snd: invalid playback buffer length"
    else
        match dev.Transport.AllocBuf 4, dev.Transport.AllocBuf 8 with
        | Some hdr, Some statusBuf ->
            bufWrite32 hdr 0 (uint32 streamId)
            bufZero statusBuf 0 8
            let segs = [| ReadSeg (hdr, 0, 4); ReadSeg (pcmBuf, 0, byteLen); WriteSeg (statusBuf, 0, 8) |]
            match dev.Transport.Transact Q_TX segs 500000 with
            | None -> Err "virtio-snd: txq timeout"
            | Some _ ->
                let st = bufRead32 statusBuf 0
                let latency = bufRead32 statusBuf 4
                if st = VIRTIO_SND_S_OK then Ok latency
                else Err "virtio-snd: txq I/O error"
        | _ -> Err "virtio-snd: txq OwnedBuf alloc failed"

/// Zero-copy capture transfer on `rxq (3)`: chains [hdr4 (RO), pcmBuf (WO), status8 (WO)].
let submitCapture (dev: SndDevice) (streamId: int) (pcmBuf: OwnedBuf) (byteLen: int) : VirtioResult<uint32> =
    if streamId < 0 || streamId >= dev.Streams.Length then Err "virtio-snd: invalid stream id"
    elif dev.Streams.[streamId].Direction <> VIRTIO_SND_D_INPUT then Err "virtio-snd: stream is not capture"
    elif byteLen <= 0 || byteLen > bufCapacity pcmBuf then Err "virtio-snd: invalid capture buffer length"
    else
        match dev.Transport.AllocBuf 4, dev.Transport.AllocBuf 8 with
        | Some hdr, Some statusBuf ->
            bufWrite32 hdr 0 (uint32 streamId)
            bufZero statusBuf 0 8
            let segs = [| ReadSeg (hdr, 0, 4); WriteSeg (pcmBuf, 0, byteLen); WriteSeg (statusBuf, 0, 8) |]
            match dev.Transport.Transact Q_RX segs 500000 with
            | None -> Err "virtio-snd: rxq timeout"
            | Some _ ->
                let st = bufRead32 statusBuf 0
                let latency = bufRead32 statusBuf 4
                if st = VIRTIO_SND_S_OK then Ok latency
                else Err "virtio-snd: rxq I/O error"
        | _ -> Err "virtio-snd: rxq OwnedBuf alloc failed"

// ============================================================================
// Rbt.Contracts AudioControl & AudioStream Adapters
// ============================================================================

let private endpointKindForStream (s: PcmStreamInfo) : AudioControl.EndpointKind =
    if s.Direction = VIRTIO_SND_D_OUTPUT then AudioControl.EndpointKind.Speaker
    else AudioControl.EndpointKind.InternalMic

let private jackStateForStream (dev: SndDevice) (streamId: int) : AudioControl.JackState =
    let mutable foundJack = false
    let mutable plugged = true
    if streamId >= 0 && streamId < dev.Streams.Length then
        let nid = dev.Streams.[streamId].HdaFnNid
        for i = 0 to dev.Jacks.Length - 1 do
            if dev.Jacks.[i].HdaFnNid = nid then
                foundJack <- true
                plugged <- dev.Jacks.[i].Connected
    if not foundJack || plugged then AudioControl.JackState.Plugged
    else AudioControl.JackState.Unplugged

let private endpointInfoOf (dev: SndDevice) (id: int) : AudioControl.EndpointInfo =
    let s = dev.Streams.[id]
    let isOut = s.Direction = VIRTIO_SND_D_OUTPUT
    let isDef = if isOut then dev.DefaultOutputId = id else dev.DefaultInputId = id
    { Id = id
      Kind = endpointKindForStream s
      IsOutput = isOut
      IsDefault = isDef
      Jack = jackStateForStream dev id
      VolumePermille = s.VolumePermille
      Muted = s.Muted }

let private makeLabelShared (transport: VirtioTransport) (prefix: string) (index: int) : Wire.SharedBuffer option =
    let d0 = char (int '0' + ((index / 10) % 10))
    let d1 = char (int '0' + (index % 10))
    let suffix =
        if index >= 10 then System.String([| d0; d1 |])
        else System.String([| d1 |])
    let label = prefix + suffix
    match transport.AllocBuf (max 1 label.Length) with
    | None -> None
    | Some b ->
        bufWriteAscii b 0 label |> ignore
        Some (transport.ExportShared b)

/// Drain completed `eventq` notifications, update jack/xrun state, re-post event
/// buffers, and return `AudioControl.Response.Changed` frames for jack transitions.
let pollEvents (dev: SndDevice) : Wire.Frame[] =
    let out = ResizeArray<Wire.Frame>()
    let mutable more = true
    while more do
        match dev.Transport.PollUsed Q_EVENT with
        | None -> more <- false
        | Some (tok, usedLen) ->
            for i = 0 to dev.EventSlots.Length - 1 do
                if dev.EventSlots.[i].Token = tok then
                    dev.EventSlots.[i].Token <- -1
                    if usedLen >= 8 then
                        let evType = bufRead32 dev.EventSlots.[i].Buffer 0
                        let data = int (bufRead32 dev.EventSlots.[i].Buffer 4)
                        if evType = VIRTIO_SND_EVT_JACK_CONNECTED || evType = VIRTIO_SND_EVT_JACK_DISCONNECTED then
                            let connected = evType = VIRTIO_SND_EVT_JACK_CONNECTED
                            if data >= 0 && data < dev.Jacks.Length then
                                dev.Jacks.[data].Connected <- connected
                                let nid = dev.Jacks.[data].HdaFnNid
                                for si = 0 to dev.Streams.Length - 1 do
                                    if dev.Streams.[si].HdaFnNid = nid then
                                        let info = endpointInfoOf dev si
                                        let frame =
                                            AudioControl.ResponseCodec.encode
                                                (AudioControl.Response.Changed
                                                    (si, info.Kind, info.Jack, info.VolumePermille, info.Muted))
                                        out.Add frame
                        elif evType = VIRTIO_SND_EVT_PCM_XRUN then
                            if data >= 0 && data < dev.Streams.Length then
                                dev.Streams.[data].Xruns <- dev.Streams.[data].Xruns + 1
    postEventSlots dev.Transport dev.EventSlots
    out.ToArray()

/// Dispatch a generic `AudioControl.Request` wire frame (Settings / system mixer plane).
let handleControlFrame (dev: SndDevice) (frame: Wire.Frame) : Wire.Frame[] =
    match AudioControl.RequestCodec.tryDecode frame with
    | Some AudioControl.Request.ListEndpoints ->
        let total = dev.Streams.Length
        if total = 0 then
            [| AudioControl.ResponseCodec.encode (AudioControl.Response.Ack AudioControl.ControlError.Ok) |]
        else
            let frames = ResizeArray<Wire.Frame>()
            for i = 0 to total - 1 do
                let info = endpointInfoOf dev i
                let prefix = if info.IsOutput then "VirtIO Audio Out " else "VirtIO Audio In "
                match makeLabelShared dev.Transport prefix i with
                | Some lbl ->
                    frames.Add (AudioControl.ResponseCodec.encode (AudioControl.Response.Endpoint (i, total, info, lbl)))
                | None -> ()
            frames.ToArray()
    | Some (AudioControl.Request.SetDefault endpointId) ->
        let status =
            if endpointId < 0 || endpointId >= dev.Streams.Length then AudioControl.ControlError.NotFound
            elif jackStateForStream dev endpointId = AudioControl.JackState.Unplugged then AudioControl.ControlError.Disconnected
            else
                if dev.Streams.[endpointId].Direction = VIRTIO_SND_D_OUTPUT then dev.DefaultOutputId <- endpointId
                else dev.DefaultInputId <- endpointId
                AudioControl.ControlError.Ok
        [| AudioControl.ResponseCodec.encode (AudioControl.Response.Ack status) |]
    | Some (AudioControl.Request.SetVolume (endpointId, permille, muted)) ->
        if permille > 1000us then
            [| AudioControl.ResponseCodec.encode (AudioControl.Response.Ack AudioControl.ControlError.Denied) |]
        elif endpointId < 0 || endpointId >= dev.Streams.Length then
            [| AudioControl.ResponseCodec.encode (AudioControl.Response.Ack AudioControl.ControlError.NotFound) |]
        else
            dev.Streams.[endpointId].VolumePermille <- permille
            dev.Streams.[endpointId].Muted <- muted
            let info = endpointInfoOf dev endpointId
            [| AudioControl.ResponseCodec.encode
                   (AudioControl.Response.Changed (endpointId, info.Kind, info.Jack, permille, muted)) |]
    | Some AudioControl.Request.ListStreams ->
        let total = dev.Streams.Length
        if total = 0 then
            [| AudioControl.ResponseCodec.encode (AudioControl.Response.Ack AudioControl.ControlError.Ok) |]
        else
            let frames = ResizeArray<Wire.Frame>()
            for i = 0 to total - 1 do
                let s = dev.Streams.[i]
                let summary : AudioControl.StreamSummary =
                    { StreamId = i
                      EndpointId = i
                      IsPlayback = s.Direction = VIRTIO_SND_D_OUTPUT
                      GainPermille = s.VolumePermille
                      Muted = s.Muted
                      Active = s.Phase = Running }
                match makeLabelShared dev.Transport "VirtIO PCM " i with
                | Some lbl ->
                    frames.Add (AudioControl.ResponseCodec.encode (AudioControl.Response.Stream (i, total, summary, lbl)))
                | None -> ()
            frames.ToArray()
    | Some (AudioControl.Request.SetStreamGain (streamId, permille, muted)) ->
        let status =
            if permille > 1000us then AudioControl.ControlError.Denied
            elif streamId < 0 || streamId >= dev.Streams.Length then AudioControl.ControlError.NotFound
            else
                dev.Streams.[streamId].VolumePermille <- permille
                dev.Streams.[streamId].Muted <- muted
                AudioControl.ControlError.Ok
        [| AudioControl.ResponseCodec.encode (AudioControl.Response.Ack status) |]
    | None ->
        [| AudioControl.ResponseCodec.encode (AudioControl.Response.Ack AudioControl.ControlError.Denied) |]

/// Mint an attenuated single-stream capability bound strictly to `streamId`.
let openStream (dev: SndDevice) (streamId: int) : VirtioResult<SndStreamCap> =
    if streamId < 0 || streamId >= dev.Streams.Length then Err "virtio-snd: invalid stream id"
    else Ok { Device = dev; StreamId = streamId; Closed = false }

let private submitPcmForCap (cap: SndStreamCap) (frames: int) (sequence: int) (pcm: Wire.SharedBuffer) : Wire.Frame =
    let dev = cap.Device
    let s = dev.Streams.[cap.StreamId]
    if cap.Closed || s.Phase <> Running || frames <= 0 then
        AudioStream.EventCodec.encode (AudioStream.Event.Closed (AudioStream.StreamError.Denied, s.TotalFrames))
    else
        let frameBytes = int s.Channels * bytesPerSample s.Format
        let byteLen = frames * frameBytes
        match dev.Transport.ImportShared pcm with
        | None ->
            AudioStream.EventCodec.encode (AudioStream.Event.Closed (AudioStream.StreamError.Denied, s.TotalFrames))
        | Some ownedPcm ->
            let res =
                if s.Direction = VIRTIO_SND_D_OUTPUT then
                    submitPlayback dev cap.StreamId ownedPcm byteLen
                else
                    submitCapture dev cap.StreamId ownedPcm byteLen
            match res with
            | Ok _ ->
                s.TotalFrames <- s.TotalFrames + int64 frames
                AudioStream.EventCodec.encode (AudioStream.Event.BufferDone (sequence, frames, s.Xruns))
            | Err _ ->
                cap.Closed <- true
                AudioStream.EventCodec.encode (AudioStream.Event.Closed (AudioStream.StreamError.Disconnected, s.TotalFrames))

/// Handle an `AudioStream.Request` wire frame on an attenuated single-stream capability.
let handleStreamFrame (cap: SndStreamCap) (frame: Wire.Frame) : Wire.Frame option =
    let dev = cap.Device
    let s = dev.Streams.[cap.StreamId]
    match AudioStream.RequestCodec.tryDecode frame with
    | Some (AudioStream.Request.Open (dir, rateHz, channels, fmt, _ring)) ->
        let expectedDir =
            if s.Direction = VIRTIO_SND_D_OUTPUT then AudioStream.StreamDir.Playback
            else AudioStream.StreamDir.Capture
        if cap.Closed || dir <> expectedDir then
            Some (AudioStream.EventCodec.encode (AudioStream.Event.Closed (AudioStream.StreamError.UnsupportedFormat, s.TotalFrames)))
        else
            let frameBytes = max 1 (int channels * bytesPerSample fmt)
            let periodFrames = max 64 (rateHz / 100) // 10 ms period
            let periodBytes = periodFrames * frameBytes
            let bufferBytes = periodBytes * 4
            match pcmSetParams dev cap.StreamId rateHz channels fmt bufferBytes periodBytes with
            | Err _ ->
                Some (AudioStream.EventCodec.encode (AudioStream.Event.Closed (AudioStream.StreamError.UnsupportedFormat, s.TotalFrames)))
            | Ok () ->
                match pcmPrepare dev cap.StreamId with
                | Ok () -> None
                | Err _ ->
                    Some (AudioStream.EventCodec.encode (AudioStream.Event.Closed (AudioStream.StreamError.Disconnected, s.TotalFrames)))
    | Some AudioStream.Request.Start ->
        match pcmStart dev cap.StreamId with
        | Ok () -> None
        | Err _ -> Some (AudioStream.EventCodec.encode (AudioStream.Event.Closed (AudioStream.StreamError.Disconnected, s.TotalFrames)))
    | Some AudioStream.Request.Stop ->
        pcmStop dev cap.StreamId |> ignore
        pcmRelease dev cap.StreamId |> ignore
        cap.Closed <- true
        Some (AudioStream.EventCodec.encode (AudioStream.Event.Closed (AudioStream.StreamError.Ok, s.TotalFrames)))
    | Some (AudioStream.Request.SetGain (permille, muted)) ->
        if permille <= 1000us then
            s.VolumePermille <- permille
            s.Muted <- muted
        None
    | Some (AudioStream.Request.SubmitPcm (frames, sequence, pcm)) ->
        Some (submitPcmForCap cap frames sequence pcm)
    | None ->
        Some (AudioStream.EventCodec.encode (AudioStream.Event.Closed (AudioStream.StreamError.Denied, s.TotalFrames)))

/// Expose an attenuated single-stream capability as `AudioStream.IAudioStream`.
let asAudioStream (cap: SndStreamCap) (onEvent: Wire.Frame -> unit) : AudioStream.IAudioStream =
    { new AudioStream.IAudioStream with
        member _.Start() =
            match pcmStart cap.Device cap.StreamId with
            | Ok () -> ()
            | Err _ ->
                let s = cap.Device.Streams.[cap.StreamId]
                onEvent (AudioStream.EventCodec.encode (AudioStream.Event.Closed (AudioStream.StreamError.Disconnected, s.TotalFrames)))
        member _.Stop() =
            pcmStop cap.Device cap.StreamId |> ignore
            pcmRelease cap.Device cap.StreamId |> ignore
            cap.Closed <- true
            let s = cap.Device.Streams.[cap.StreamId]
            onEvent (AudioStream.EventCodec.encode (AudioStream.Event.Closed (AudioStream.StreamError.Ok, s.TotalFrames)))
        member _.SetGain(permille, muted) =
            if permille <= 1000us then
                let s = cap.Device.Streams.[cap.StreamId]
                s.VolumePermille <- permille
                s.Muted <- muted
        member _.SubmitPcm(frames, sequence, pcm) =
            onEvent (submitPcmForCap cap frames sequence pcm) }
