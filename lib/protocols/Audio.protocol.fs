module Audio

open Wire

// Hardware-agnostic zero-copy PCM audio contract unifying Intel HDA, USB
// Audio (UAC), virtio-snd, Bluetooth LE Audio, and Mic/1.
//
// Pipeline boundary:
//   - `IAudioStream` / `StreamRequest` / `StreamEvent` form the hot zero-copy
//     PCM data-plane: a sandboxed app or VM receives only its attenuated stream
//     channel, never global volume, routing, or other streams.
//   - `ControlRequest` / `ControlResponse` form the slow control-plane
//     (device capability query, opening/delegating streams, routing, volume,
//     and jack state notifications).

[<RequireQualifiedAccess>]
type StreamDir =
    | Playback
    | Capture

[<RequireQualifiedAccess>]
type SampleFormat =
    | S16Le
    | S24Le
    | S32Le
    | F32Le

[<RequireQualifiedAccess>]
type SinkKind =
    | Speaker
    | Headphone
    | Display
    | LineOut
    | Bluetooth

[<RequireQualifiedAccess>]
type SourceKind =
    | InternalMic
    | JackMic
    | LineIn
    | BluetoothMic

[<RequireQualifiedAccess>]
type JackState =
    | Unplugged
    | Plugged

[<RequireQualifiedAccess>]
type AudioError =
    | Ok
    | Busy
    | UnsupportedFormat
    | Disconnected
    | Denied

type Caps =
    { SampleRateHz: int
      Channels: byte
      Format: SampleFormat
      PeriodFrames: int
      MaxPeriods: byte
      HasPlayback: bool
      HasCapture: bool }

type StreamFormat =
    { Dir: StreamDir
      SampleRateHz: int
      Channels: byte
      Format: SampleFormat
      PeriodFrames: int }

// Data plane: hot zero-copy PCM period ring over off-heap SharedBuffer grants.
[<Capability>]
type IAudioStream =
    [<WireId(1)>]
    abstract member SubmitPcm: frames: int * sequence: int * pcm: SharedBuffer -> unit
    [<WireId(2)>]
    abstract member Drain: unit -> unit
    [<WireId(3)>]
    abstract member Stop: unit -> unit

[<Protocol>]
type StreamRequest =
    | [<WireId(1)>] SubmitPcm of frames: int * sequence: int * pcm: SharedBuffer
    | [<WireId(2)>] Drain
    | [<WireId(3)>] Stop

[<Protocol>]
type StreamEvent =
    | [<WireId(1)>] BufferDone of sequence: int * framesTransferred: int * xruns: int
    | [<WireId(2)>] Stopped of totalFrames: int64

// Control plane: capabilities, stream creation, volume, routing, jack events.
[<Protocol>]
type ControlRequest =
    | [<WireId(1)>] QueryCaps
    | [<WireId(2)>] OpenStream of spec: StreamFormat
    | [<WireId(3)>] SetVolume of dir: StreamDir * percent: byte * muted: bool
    | [<WireId(4)>] SelectSink of sink: SinkKind

[<Protocol>]
type ControlResponse =
    | [<WireId(1)>] Capabilities of caps: Caps
    | [<WireId(2)>] StreamOpened of periodBytes: int * stream: Channel<IAudioStream>
    | [<WireId(3)>] JackChanged of sink: SinkKind * state: JackState
    | [<WireId(4)>] Ack of status: AudioError
