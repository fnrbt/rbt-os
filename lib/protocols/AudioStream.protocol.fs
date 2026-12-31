module AudioStream

open Wire

// Hot zero-copy PCM stream data-plane unifying HDA, UAC, virtio-snd, BT LE
// Audio, and Mic/1. An application or VM receives only its own attenuated
// stream endpoint, never global routing, device enumeration, or other streams.

[<RequireQualifiedAccess>]
type PcmFormat =
    | S16Le
    | S24Le
    | S32Le
    | F32Le

[<RequireQualifiedAccess>]
type StreamDir =
    | Playback
    | Capture

[<RequireQualifiedAccess>]
type StreamError =
    | Ok
    | Busy
    | UnsupportedFormat
    | Disconnected
    | Denied

[<Capability>]
type IAudioStream =
    [<WireId(1)>]
    abstract member Start: unit -> unit
    [<WireId(2)>]
    abstract member Stop: unit -> unit
    [<WireId(3)>]
    abstract member SetGain: permille: uint16 * muted: bool -> unit
    [<WireId(4)>]
    abstract member SubmitPcm: frames: int * sequence: int * pcm: SharedBuffer -> unit

[<Protocol>]
type Request =
    | [<WireId(1)>] Open of dir: StreamDir * rateHz: int * channels: byte * fmt: PcmFormat * ring: SharedBuffer
    | [<WireId(2)>] Start
    | [<WireId(3)>] Stop
    | [<WireId(4)>] SetGain of permille: uint16 * muted: bool
    | [<WireId(5)>] SubmitPcm of frames: int * sequence: int * pcm: SharedBuffer

[<Protocol>]
type Event =
    | [<WireId(1)>] BufferDone of sequence: int * framesTransferred: int * xruns: int
    | [<WireId(2)>] Closed of status: StreamError * totalFrames: int64
