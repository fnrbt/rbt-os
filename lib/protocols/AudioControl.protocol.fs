module AudioControl

open Wire

// Slow audio control-plane for Settings and system mixers: endpoint discovery,
// default sink/source routing, master volume, per-stream mixer gain, and jack
// notifications. Never exposes raw PCM buffers or capture audio data.

[<RequireQualifiedAccess>]
type EndpointKind =
    | Speaker
    | Headphone
    | Display
    | LineOut
    | BluetoothOut
    | InternalMic
    | JackMic
    | LineIn
    | BluetoothMic

[<RequireQualifiedAccess>]
type JackState =
    | Unplugged
    | Plugged

[<RequireQualifiedAccess>]
type ControlError =
    | Ok
    | NotFound
    | Disconnected
    | Denied
    | Unsupported

type EndpointInfo =
    { Id: int
      Kind: EndpointKind
      IsOutput: bool
      IsDefault: bool
      Jack: JackState
      VolumePermille: uint16
      Muted: bool }

type StreamSummary =
    { StreamId: int
      EndpointId: int
      IsPlayback: bool
      GainPermille: uint16
      Muted: bool
      Active: bool }

[<Protocol>]
type Request =
    | [<WireId(1)>] ListEndpoints
    | [<WireId(2)>] SetDefault of endpointId: int
    | [<WireId(3)>] SetVolume of endpointId: int * permille: uint16 * muted: bool
    | [<WireId(4)>] ListStreams
    | [<WireId(5)>] SetStreamGain of streamId: int * permille: uint16 * muted: bool

[<Protocol>]
type Response =
    | [<WireId(1)>] Endpoint of index: int * total: int * info: EndpointInfo * label: SharedBuffer
    | [<WireId(2)>] Stream of index: int * total: int * info: StreamSummary * label: SharedBuffer
    | [<WireId(3)>] Changed of endpointId: int * kind: EndpointKind * jack: JackState * volumePermille: uint16 * muted: bool
    | [<WireId(4)>] Ack of status: ControlError
