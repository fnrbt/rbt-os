module Input

open Wire

// Hardware-agnostic input contract unifying PS/2, USB HID, I2C-HID/ELAN
// touchpads, ACPI buttons, virtio-input, touchscreens, and BT HOGP.
//
// Pipeline boundary:
//   - `Event` is the hot, read-only data-plane stream handed to seats,
//     compositors, and guests (zero hardware or LED control authority).
//   - `Control` is the optional device control-plane (LEDs, capability query)
//     retained by the composer or device owner.

[<RequireQualifiedAccess>]
type KeyAction =
    | Down
    | Up
    | Repeat

[<RequireQualifiedAccess>]
type ButtonId =
    | Left
    | Right
    | Middle
    | Side
    | Extra

[<RequireQualifiedAccess>]
type ButtonAction =
    | Pressed
    | Released

[<RequireQualifiedAccess>]
type ScrollAxis =
    | Vertical
    | Horizontal

[<RequireQualifiedAccess>]
type TouchPhase =
    | Down
    | Move
    | Up
    | Cancel

[<RequireQualifiedAccess>]
type TouchTool =
    | Finger
    | Palm
    | Pen

[<RequireQualifiedAccess>]
type GestureKind =
    | Tap
    | TwoFingerScroll
    | Pinch
    | Swipe
    | Hold

[<RequireQualifiedAccess>]
type SwitchKind =
    | Lid
    | TabletMode
    | HeadphoneJack
    | MicMute

[<RequireQualifiedAccess>]
type LedKind =
    | NumLock
    | CapsLock
    | ScrollLock
    | Compose
    | Kana

[<RequireQualifiedAccess>]
type DeviceClass =
    | Keyboard
    | Pointer
    | Touchpad
    | Touchscreen
    | Button
    | Gamepad

// Data plane: one-way typed input events from any producer to a seat.
// Key codes are USB HID usages (page 7, or 0x0C00 ||| consumer usage).
[<Protocol>]
type Event =
    | [<WireId(1)>] Key of code: int * action: KeyAction
    | [<WireId(2)>] PointerAbs of x: int * y: int * maxX: int * maxY: int
    | [<WireId(3)>] PointerRel of dx: int * dy: int
    | [<WireId(4)>] Scroll of axis: ScrollAxis * delta: int
    | [<WireId(5)>] Touch of slot: int * trackingId: int * phase: TouchPhase * tool: TouchTool * x: int * y: int
    | [<WireId(6)>] Gesture of kind: GestureKind * fingers: int * dx: int * dy: int
    | [<WireId(7)>] Button of button: ButtonId * action: ButtonAction
    | [<WireId(8)>] Switch of kind: SwitchKind * active: bool
    | [<WireId(9)>] LedState of mask: uint32
    | [<WireId(10)>] Sync of timestampUs: int64

// Control plane: LED updates and static capability queries, isolated from
// the read-only event stream.
[<Protocol>]
type Control =
    | [<WireId(1)>] SetLed of led: LedKind * lit: bool
    | [<WireId(2)>] QueryCaps
    | [<WireId(3)>] Caps of deviceClass: DeviceClass * maxContacts: int * hasRelative: bool * hasAbsolute: bool
