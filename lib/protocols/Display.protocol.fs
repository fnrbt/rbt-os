module Display

open Wire

// Hardware-agnostic scanout and modesetting contract unifying Intel Display,
// AMD Display (Navi/Tonga/Polaris), VirtIO GPU scanout, and recursive
// compositors.
//
// Pipeline boundary:
//   - `IDisplayScanout` / `ScanoutRequest` / `ScanoutEvent` form the hot
//     per-frame scanout data-plane (zero-copy `Flip`, hardware cursor, VBlank):
//     a compositor receives only a leased scanout channel for its output,
//     never global modesetting, EDID, or unrelated connectors.
//   - `ControlRequest` / `ControlResponse` form the slow control-plane
//     (output discovery, mode query/selection, hotplug, and scanout leasing).

[<RequireQualifiedAccess>]
type PixelFormat =
    | Bgra8
    | Xrgb8
    | Rgb10A2
    | Nv12
    | P010

[<RequireQualifiedAccess>]
type ConnectorKind =
    | InternalPanel
    | DisplayPort
    | Hdmi
    | Virtual

[<RequireQualifiedAccess>]
type ConnectionState =
    | Disconnected
    | Connected

[<RequireQualifiedAccess>]
type FlipFlags =
    | Immediate
    | VSync
    | TearingAllowed

[<RequireQualifiedAccess>]
type DisplayError =
    | Ok
    | InvalidMode
    | OutOfBandwidth
    | Busy
    | Denied

type OutputInfo =
    { OutputId: int
      Kind: ConnectorKind
      State: ConnectionState
      PhysWidthMm: uint16
      PhysHeightMm: uint16
      PreferredWidth: uint16
      PreferredHeight: uint16
      PreferredRefreshMHz: int }

type Mode =
    { Width: uint16
      Height: uint16
      RefreshMHz: int
      Format: PixelFormat
      Stride: int }

type CursorSpec =
    { Width: uint16
      Height: uint16
      HotX: int16
      HotY: int16
      X: int
      Y: int
      Visible: bool }

// Data plane: per-output zero-copy page flip, cursor plane, and VBlank pacing.
[<Capability>]
type IDisplayScanout =
    [<WireId(1)>]
    abstract member Flip: serial: int * stride: int * format: PixelFormat * flags: FlipFlags * fb: SharedBuffer -> unit
    [<WireId(2)>]
    abstract member MoveCursor: x: int * y: int * visible: bool -> unit

[<Protocol>]
type ScanoutRequest =
    | [<WireId(1)>] Flip of serial: int * stride: int * format: PixelFormat * flags: FlipFlags * fb: SharedBuffer
    | [<WireId(2)>] SetCursor of cursor: CursorSpec * pixels: SharedBuffer
    | [<WireId(3)>] MoveCursor of x: int * y: int * visible: bool

[<Protocol>]
type ScanoutEvent =
    | [<WireId(1)>] VBlank of sequence: int64 * timestampNs: int64 * committedSerial: int
    | [<WireId(2)>] FlipRejected of serial: int * error: DisplayError

// Control plane: connector enumeration, mode setting, hotplug, scanout leasing.
[<Protocol>]
type ControlRequest =
    | [<WireId(1)>] QueryOutputs
    | [<WireId(2)>] QueryMode of outputId: int * modeIndex: int
    | [<WireId(3)>] SetMode of outputId: int * mode: Mode
    | [<WireId(4)>] LeaseScanout of outputId: int

[<Protocol>]
type ControlResponse =
    | [<WireId(1)>] Output of index: int * total: int * info: OutputInfo
    | [<WireId(2)>] ModeInfo of outputId: int * modeIndex: int * totalModes: int * mode: Mode
    | [<WireId(3)>] ScanoutLeased of outputId: int * scanout: Channel<IDisplayScanout>
    | [<WireId(4)>] Hotplug of outputId: int * state: ConnectionState
    | [<WireId(5)>] Ack of status: DisplayError
