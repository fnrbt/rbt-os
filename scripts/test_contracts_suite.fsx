// End-to-end verification suite for the generic RBT-OS capability contracts:
//   Input, InputPrefs, Net (+WiFi), Bluetooth (+GATT), AudioStream, AudioControl,
//   Display, Battery, Backlight, PowerPolicy, Memory, ClockControl, GrantAudit,
//   and GenerationControl.
//
// Run after `dotnet build lib/protocols/Rbt.Contracts.fsproj -c Release`:
//   dotnet fsi --exec scripts/test_contracts_suite.fsx

#load "../lib/protocols/Wire.fs"
#load "../lib/protocols/obj/Release/net10.0/Input.protocol.g.fs"
#load "../lib/protocols/obj/Release/net10.0/Net.protocol.g.fs"
#load "../lib/protocols/obj/Release/net10.0/AudioStream.protocol.g.fs"
#load "../lib/protocols/obj/Release/net10.0/AudioControl.protocol.g.fs"
#load "../lib/protocols/obj/Release/net10.0/Display.protocol.g.fs"
#load "../lib/protocols/obj/Release/net10.0/Battery.protocol.g.fs"
#load "../lib/protocols/obj/Release/net10.0/Backlight.protocol.g.fs"
#load "../lib/protocols/obj/Release/net10.0/PowerPolicy.protocol.g.fs"
#load "../lib/protocols/obj/Release/net10.0/Memory.protocol.g.fs"
#load "../lib/protocols/obj/Release/net10.0/Bluetooth.protocol.g.fs"
#load "../lib/protocols/obj/Release/net10.0/InputPrefs.protocol.g.fs"
#load "../lib/protocols/obj/Release/net10.0/ClockControl.protocol.g.fs"
#load "../lib/protocols/obj/Release/net10.0/GrantAudit.protocol.g.fs"
#load "../lib/protocols/obj/Release/net10.0/GenerationControl.protocol.g.fs"
#load "../lib/protocols/obj/Release/net10.0/DeviceWatch.protocol.g.fs"
#load "../lib/protocols/obj/Release/net10.0/Clipboard.protocol.g.fs"
#load "../lib/protocols/obj/Release/net10.0/Theme.protocol.g.fs"
#load "../lib/protocols/obj/Release/net10.0/Notify.protocol.g.fs"
#load "../lib/protocols/obj/Release/net10.0/Volume.protocol.g.fs"
#load "../lib/protocols/obj/Release/net10.0/Vpn.protocol.g.fs"
#load "../lib/protocols/obj/Release/net10.0/Compartment.protocol.g.fs"
#load "../lib/protocols/ButtonWire.fs"
#load "../lib/protocols/Ps2Wire.fs"
#load "../lib/protocols/UsbHidWire.fs"
#load "../lib/protocols/TouchpadWire.fs"

let mutable checks = 0

let check name cond =
    checks <- checks + 1
    if not cond then failwithf "FAIL [%s]" name

let roundTrip name encode (tryDecode: Wire.Frame -> 'T option) value =
    let frame = encode value
    check (name + ": decode") (tryDecode frame = Some value)
    // Flipping any ABI bit must fail closed without consuming attachments.
    let badAbi = Wire.create (Wire.abi frame ^^^ 1L) (Wire.id frame) (Wire.count frame)
    for i = 0 to Wire.count frame - 1 do
        Wire.put badAbi i (Wire.word frame i)
    match Wire.kind frame with
    | 1 -> Wire.attachBuffer badAbi (Wire.buffer frame)
    | 2 -> Wire.attachChannel badAbi (Wire.channel<unit> frame)
    | _ -> ()
    check (name + ": abi mismatch rejected") (Option.isNone (tryDecode badAbi))
    check (name + ": abi mismatch keeps grant") (Wire.kind badAbi = Wire.kind frame)
    frame

let checkEnumBounds name encode (tryDecode: Wire.Frame -> 'T option) value wordIndex validCount =
    let frame = encode value
    for bad in [-1; validCount; validCount + 7; System.Int32.MinValue; System.Int32.MaxValue] do
        let saved = Wire.word frame wordIndex
        Wire.put frame wordIndex bad
        check (sprintf "%s: enum word %d=%d rejected" name wordIndex bad) (Option.isNone (tryDecode frame))
        Wire.put frame wordIndex saved
    check (name + ": restored valid") (tryDecode frame = Some value)

let checkAttachmentRequired name abi opId words (tryDecode: Wire.Frame -> 'T option) expectKind =
    let missing = Wire.create abi opId words
    check (name + ": missing attachment rejected") (Option.isNone (tryDecode missing))
    let wrong = Wire.create abi opId words
    if expectKind = 1 then Wire.attachChannel wrong (Wire.wrapChannel<unit> 1L 2L)
    else Wire.attachBuffer wrong (Wire.wrapBuffer 3)
    check (name + ": wrong attachment kind rejected") (Option.isNone (tryDecode wrong))
    check (name + ": wrong attachment not consumed") (Wire.kind wrong = (if expectKind = 1 then 2 else 1))

let makeTransport dispatch =
    let mutable discarded = 0
    let transport : Wire.Transport =
        { Send = fun f -> match dispatch f with Wire.Delivered -> true | _ -> false
          Request = fun f -> match dispatch f with Wire.Reply r -> Some r | _ -> None
          Discard = fun _ -> discarded <- discarded + 1 }
    transport, fun () -> discarded

// ============================================================================
// 1. Input.protocol.fs + Multi-Driver Interchangeability Proof
// ============================================================================
for ev in [
    Input.Event.Key (0x04, Input.KeyAction.Down)
    Input.Event.Key (0x04, Input.KeyAction.Repeat)
    Input.Event.Key (0x04, Input.KeyAction.Up)
    Input.Event.PointerAbs (16384, 8192, 32767, 32767)
    Input.Event.PointerRel (-12, 34)
    Input.Event.Scroll (Input.ScrollAxis.Vertical, -3)
    Input.Event.Scroll (Input.ScrollAxis.Horizontal, 2)
    Input.Event.Touch (1, 42, Input.TouchPhase.Down, Input.TouchTool.Finger, 1200, 800)
    Input.Event.Touch (1, 42, Input.TouchPhase.Cancel, Input.TouchTool.Palm, 1200, 800)
    Input.Event.Gesture (Input.GestureKind.Pinch, 2, -5, 10)
    Input.Event.Button (Input.ButtonId.Left, Input.ButtonAction.Pressed)
    Input.Event.Button (Input.ButtonId.Extra, Input.ButtonAction.Released)
    Input.Event.Switch (Input.SwitchKind.Lid, true)
    Input.Event.LedState 0x07u
    Input.Event.Sync 1234567890123L
] do
    roundTrip "Input.Event" Input.EventCodec.encode Input.EventCodec.tryDecode ev |> ignore

for ctl in [
    Input.Control.SetLed (Input.LedKind.CapsLock, true)
    Input.Control.QueryCaps
    Input.Control.Caps (Input.DeviceClass.Touchpad, 5, true, true)
] do
    roundTrip "Input.Control" Input.ControlCodec.encode Input.ControlCodec.tryDecode ctl |> ignore

checkEnumBounds "Input.KeyAction" Input.EventCodec.encode Input.EventCodec.tryDecode (Input.Event.Key (4, Input.KeyAction.Down)) 1 3
checkEnumBounds "Input.ScrollAxis" Input.EventCodec.encode Input.EventCodec.tryDecode (Input.Event.Scroll (Input.ScrollAxis.Vertical, 1)) 0 2
checkEnumBounds "Input.TouchPhase" Input.EventCodec.encode Input.EventCodec.tryDecode (Input.Event.Touch (0, 1, Input.TouchPhase.Move, Input.TouchTool.Pen, 10, 20)) 2 4
checkEnumBounds "Input.TouchTool" Input.EventCodec.encode Input.EventCodec.tryDecode (Input.Event.Touch (0, 1, Input.TouchPhase.Move, Input.TouchTool.Pen, 10, 20)) 3 3
checkEnumBounds "Input.GestureKind" Input.EventCodec.encode Input.EventCodec.tryDecode (Input.Event.Gesture (Input.GestureKind.Swipe, 3, 10, 0)) 0 5
checkEnumBounds "Input.ButtonId" Input.EventCodec.encode Input.EventCodec.tryDecode (Input.Event.Button (Input.ButtonId.Middle, Input.ButtonAction.Pressed)) 0 5
checkEnumBounds "Input.ButtonAction" Input.EventCodec.encode Input.EventCodec.tryDecode (Input.Event.Button (Input.ButtonId.Middle, Input.ButtonAction.Pressed)) 1 2
checkEnumBounds "Input.SwitchKind" Input.EventCodec.encode Input.EventCodec.tryDecode (Input.Event.Switch (Input.SwitchKind.MicMute, false)) 0 4
checkEnumBounds "Input.LedKind" Input.ControlCodec.encode Input.ControlCodec.tryDecode (Input.Control.SetLed (Input.LedKind.Kana, true)) 0 5
checkEnumBounds "Input.DeviceClass" Input.ControlCodec.encode Input.ControlCodec.tryDecode (Input.Control.Caps (Input.DeviceClass.Gamepad, 0, false, true)) 0 6
check "Input plane ABI separation" (Input.EventCodec.abi <> Input.ControlCodec.abi)
check "Input cross-plane rejected" (Option.isNone (Input.ControlCodec.tryDecode (Input.EventCodec.encode (Input.Event.Sync 0L))))

// Multi-driver interchangeability proof: 4 completely different hardware
// producers (PS/2, USB HID, Touchpad, ACPI Buttons) encode onto Input.EventCodec
// and are consumed identically by ONE hardware-agnostic seat consumer.
let ps2Producer () =
    let k = Ps2Wire.key 0x04 1
    let p = Ps2Wire.pointer -5 12 1 false 1
    [ Input.Event.Key (int k &&& 32767, if (int (k >>> 15) &&& 1) <> 0 then Input.KeyAction.Down else Input.KeyAction.Up)
      Input.Event.PointerRel (Ps2Wire.axis p 0, Ps2Wire.axis p 10)
      Input.Event.Scroll (Input.ScrollAxis.Vertical, Ps2Wire.axis p 20)
      Input.Event.Button (Input.ButtonId.Left, Input.ButtonAction.Pressed) ]
    |> List.map Input.EventCodec.encode

let usbHidProducer () =
    let m = UsbHidWire.motion 2 -8 4 -1
    [ Input.Event.Key (0x04, Input.KeyAction.Up)
      Input.Event.PointerRel (UsbHidWire.delta m 8, UsbHidWire.delta m 24)
      Input.Event.Scroll (Input.ScrollAxis.Vertical, UsbHidWire.delta m 40)
      Input.Event.Button (Input.ButtonId.Right, Input.ButtonAction.Pressed) ]
    |> List.map Input.EventCodec.encode

let touchpadProducer () =
    let w = TouchpadWire.pad 1 1 0 1 -1 (TouchpadWire.vector 6 -3 true)
    [ Input.Event.Scroll (Input.ScrollAxis.Horizontal, TouchpadWire.motionX w)
      Input.Event.Scroll (Input.ScrollAxis.Vertical, TouchpadWire.motionY w)
      Input.Event.Gesture (Input.GestureKind.Tap, 2, 0, 0) ]
    |> List.map Input.EventCodec.encode

let buttonProducer () =
    let lid = ButtonWire.lidSwitch 1
    let pwr = ButtonWire.keyDown 0x0C30
    [ Input.Event.Switch (Input.SwitchKind.Lid, ButtonWire.arg lid = 1)
      Input.Event.Key (ButtonWire.arg pwr, Input.KeyAction.Down) ]
    |> List.map Input.EventCodec.encode

let mutable keysSeen = 0
let mutable relX = 0
let mutable relY = 0
let mutable scrollEvents = 0
let mutable buttonsSeen = 0
let mutable switchesSeen = 0
let mutable gesturesSeen = 0

let genericSeatConsume (frame: Wire.Frame) =
    match Input.EventCodec.tryDecode frame with
    | Some (Input.Event.Key _) -> keysSeen <- keysSeen + 1
    | Some (Input.Event.PointerRel (dx, dy)) -> relX <- relX + dx; relY <- relY + dy
    | Some (Input.Event.Scroll _) -> scrollEvents <- scrollEvents + 1
    | Some (Input.Event.Button _) -> buttonsSeen <- buttonsSeen + 1
    | Some (Input.Event.Switch _) -> switchesSeen <- switchesSeen + 1
    | Some (Input.Event.Gesture _) -> gesturesSeen <- gesturesSeen + 1
    | Some _ -> ()
    | None -> failwith "generic seat failed to decode valid Input.Event"

for stream in [ps2Producer (); usbHidProducer (); touchpadProducer (); buttonProducer ()] do
    for frame in stream do genericSeatConsume frame

check "interchangeability: keys" (keysSeen = 3)
check "interchangeability: rel" (relX = -13 && relY = 16)
check "interchangeability: scroll" (scrollEvents = 4)
check "interchangeability: buttons" (buttonsSeen = 2)
check "interchangeability: switches" (switchesSeen = 1)
check "interchangeability: gestures" (gesturesSeen = 1)

// ============================================================================
// 2. Net.protocol.fs (NIC Control + Wi-Fi Settings Control + Zero-Copy Data)
// ============================================================================
let netBuf = Wire.wrapBuffer 11
let netDataChan = Wire.wrapChannel<Net.INetData> 101L 102L
let netInfo : Net.DeviceInfo =
    { MacLo = 0x11223344u; MacHi = 0x5566us; Mtu = 1500; SpeedMbps = 10000
      Link = Net.LinkState.Up; Duplex = Net.Duplex.Full }
let bss : Net.BssSummary =
    { BssidLo = 0xAABBCCDDu; BssidHi = 0xEEFFus; Channel = 36us; Rssi = -54s
      Security = Net.WifiSecurity.Wpa3Sae; Connected = true; Saved = true }

let vpnPolicy : Net.NetPolicy =
    { Proto = Net.ProtoPolicy.UdpOnly; CidrIpv4 = 0xCB007101u; CidrPrefix = 32uy
      PortMin = 51820us; PortMax = 51820us; AllowDns = false; RateKbps = 100000 }
for r in [Net.ControlRequest.QueryInfo; Net.ControlRequest.SetLinkState Net.LinkState.Up; Net.ControlRequest.SetMtu 9000; Net.ControlRequest.OpenData; Net.ControlRequest.Attenuate vpnPolicy] do
    roundTrip "Net.ControlRequest" Net.ControlRequestCodec.encode Net.ControlRequestCodec.tryDecode r |> ignore
for r in [Net.ControlResponse.Info netInfo; Net.ControlResponse.DataChannel netDataChan; Net.ControlResponse.LinkChanged (Net.LinkState.Up, 10000, Net.Duplex.Full); Net.ControlResponse.Ack Net.NetError.Ok] do
    roundTrip "Net.ControlResponse" Net.ControlResponseCodec.encode Net.ControlResponseCodec.tryDecode r |> ignore
for r in [Net.DataRequest.SubmitRx (2048, netBuf); Net.DataRequest.SubmitTx (12, 1500, Net.ChecksumMode.Partial, netBuf)] do
    roundTrip "Net.DataRequest" Net.DataRequestCodec.encode Net.DataRequestCodec.tryDecode r |> ignore
for r in [Net.DataEvent.RxReady (12, 64, Net.ChecksumMode.Complete, netBuf); Net.DataEvent.TxComplete (99, Net.TxStatus.Sent)] do
    roundTrip "Net.DataEvent" Net.DataEventCodec.encode Net.DataEventCodec.tryDecode r |> ignore
for r in [Net.WifiRequest.SetRadioPower Net.RadioState.On; Net.WifiRequest.Scan; Net.WifiRequest.Connect (Net.WifiSecurity.Wpa3Sae, 48, netBuf); Net.WifiRequest.Disconnect; Net.WifiRequest.Forget (16, netBuf)] do
    roundTrip "Net.WifiRequest" Net.WifiRequestCodec.encode Net.WifiRequestCodec.tryDecode r |> ignore
for r in [Net.WifiResponse.ScanResult (0, 3, bss, netBuf); Net.WifiResponse.StateChanged (Net.WifiState.Connected, 36us, -54s); Net.WifiResponse.RadioChanged Net.RadioState.On; Net.WifiResponse.Ack Net.NetError.Ok] do
    roundTrip "Net.WifiResponse" Net.WifiResponseCodec.encode Net.WifiResponseCodec.tryDecode r |> ignore

checkEnumBounds "Net.LinkState" Net.ControlRequestCodec.encode Net.ControlRequestCodec.tryDecode (Net.ControlRequest.SetLinkState Net.LinkState.Up) 0 2
checkEnumBounds "Net.ProtoPolicy" Net.ControlRequestCodec.encode Net.ControlRequestCodec.tryDecode (Net.ControlRequest.Attenuate vpnPolicy) 0 5
checkEnumBounds "Net.ChecksumMode" Net.DataRequestCodec.encode Net.DataRequestCodec.tryDecode (Net.DataRequest.SubmitTx (0, 60, Net.ChecksumMode.Complete, netBuf)) 2 3
checkEnumBounds "Net.TxStatus" Net.DataEventCodec.encode Net.DataEventCodec.tryDecode (Net.DataEvent.TxComplete (1, Net.TxStatus.Oversize)) 1 4
checkEnumBounds "Net.WifiSecurity" Net.WifiRequestCodec.encode Net.WifiRequestCodec.tryDecode (Net.WifiRequest.Connect (Net.WifiSecurity.Wpa2Psk, 32, netBuf)) 0 4
checkEnumBounds "Net.WifiState" Net.WifiResponseCodec.encode Net.WifiResponseCodec.tryDecode (Net.WifiResponse.StateChanged (Net.WifiState.Scanning, 6us, -60s)) 0 4
checkAttachmentRequired "Net.SubmitTx" Net.DataRequestCodec.abi 2 3 Net.DataRequestCodec.tryDecode 1
checkAttachmentRequired "Net.DataChannel" Net.ControlResponseCodec.abi 2 0 Net.ControlResponseCodec.tryDecode 2
check "Net plane ABI separation" (Net.ControlRequestCodec.abi <> Net.DataRequestCodec.abi && Net.WifiRequestCodec.abi <> Net.DataRequestCodec.abi)

let mutable rxPosted = 0
let mutable txBytes = 0
let netDataProvider =
    { new Net.INetData with
        member _.SubmitRx (cap, buf) = rxPosted <- cap + Wire.handle buf
        member _.SubmitTx (_, len, _, buf) = txBytes <- len + Wire.handle buf }
let netTx, _ = makeTransport (Net.INetDataCodec.dispatch netDataProvider)
let netClient = Net.INetDataCodec.client netTx
netClient.SubmitRx (2048, netBuf)
netClient.SubmitTx (0, 1500, Net.ChecksumMode.Partial, netBuf)
check "Net.INetData capability dispatch" (rxPosted = 2059 && txBytes = 1511)

// ============================================================================
// 3. AudioStream.protocol.fs + AudioControl.protocol.fs (Data vs Control Split)
// ============================================================================
let pcmBuf = Wire.wrapBuffer 22
let labelBuf = Wire.wrapBuffer 23

for r in [
    AudioStream.Request.Open (AudioStream.StreamDir.Playback, 48000, 2uy, AudioStream.PcmFormat.S16Le, pcmBuf)
    AudioStream.Request.Start
    AudioStream.Request.Stop
    AudioStream.Request.SetGain (850us, false)
    AudioStream.Request.SubmitPcm (1024, 7, pcmBuf)
] do
    roundTrip "AudioStream.Request" AudioStream.RequestCodec.encode AudioStream.RequestCodec.tryDecode r |> ignore

for e in [
    AudioStream.Event.BufferDone (7, 1024, 0)
    AudioStream.Event.Closed (AudioStream.StreamError.Ok, 480000L)
] do
    roundTrip "AudioStream.Event" AudioStream.EventCodec.encode AudioStream.EventCodec.tryDecode e |> ignore

let epInfo : AudioControl.EndpointInfo =
    { Id = 0; Kind = AudioControl.EndpointKind.Headphone; IsOutput = true; IsDefault = true
      Jack = AudioControl.JackState.Plugged; VolumePermille = 750us; Muted = false }
let stSum : AudioControl.StreamSummary =
    { StreamId = 4; EndpointId = 0; IsPlayback = true; GainPermille = 1000us; Muted = false; Active = true }

for r in [
    AudioControl.Request.ListEndpoints
    AudioControl.Request.SetDefault 0
    AudioControl.Request.SetVolume (0, 750us, false)
    AudioControl.Request.ListStreams
    AudioControl.Request.SetStreamGain (4, 500us, true)
] do
    roundTrip "AudioControl.Request" AudioControl.RequestCodec.encode AudioControl.RequestCodec.tryDecode r |> ignore

for r in [
    AudioControl.Response.Endpoint (0, 2, epInfo, labelBuf)
    AudioControl.Response.Stream (0, 1, stSum, labelBuf)
    AudioControl.Response.Changed (0, AudioControl.EndpointKind.Display, AudioControl.JackState.Plugged, 1000us, false)
    AudioControl.Response.Ack AudioControl.ControlError.Ok
] do
    roundTrip "AudioControl.Response" AudioControl.ResponseCodec.encode AudioControl.ResponseCodec.tryDecode r |> ignore

checkEnumBounds "AudioStream.StreamDir" AudioStream.RequestCodec.encode AudioStream.RequestCodec.tryDecode (AudioStream.Request.Open (AudioStream.StreamDir.Capture, 48000, 1uy, AudioStream.PcmFormat.F32Le, pcmBuf)) 0 2
checkEnumBounds "AudioStream.PcmFormat" AudioStream.RequestCodec.encode AudioStream.RequestCodec.tryDecode (AudioStream.Request.Open (AudioStream.StreamDir.Capture, 48000, 1uy, AudioStream.PcmFormat.F32Le, pcmBuf)) 3 4
checkEnumBounds "AudioControl.EndpointKind" AudioControl.ResponseCodec.encode AudioControl.ResponseCodec.tryDecode (AudioControl.Response.Changed (0, AudioControl.EndpointKind.BluetoothMic, AudioControl.JackState.Plugged, 500us, false)) 1 9
checkEnumBounds "AudioControl.JackState" AudioControl.ResponseCodec.encode AudioControl.ResponseCodec.tryDecode (AudioControl.Response.Changed (0, AudioControl.EndpointKind.Speaker, AudioControl.JackState.Unplugged, 500us, false)) 2 2
checkAttachmentRequired "AudioStream.Open" AudioStream.RequestCodec.abi 1 4 AudioStream.RequestCodec.tryDecode 1
checkAttachmentRequired "AudioStream.SubmitPcm" AudioStream.RequestCodec.abi 5 2 AudioStream.RequestCodec.tryDecode 1
checkAttachmentRequired "AudioControl.Endpoint" AudioControl.ResponseCodec.abi 1 9 AudioControl.ResponseCodec.tryDecode 1
check "Audio stream vs control ABI separation" (AudioStream.RequestCodec.abi <> AudioControl.RequestCodec.abi)

let mutable pcmSubmitted = 0
let mutable streamGain = 0us
let mutable audioStopped = false
let audioProvider =
    { new AudioStream.IAudioStream with
        member _.Start () = ()
        member _.Stop () = audioStopped <- true
        member _.SetGain (p, _) = streamGain <- p
        member _.SubmitPcm (frames, seqNo, buf) = pcmSubmitted <- frames + seqNo + Wire.handle buf }
let audioTx, _ = makeTransport (AudioStream.IAudioStreamCodec.dispatch audioProvider)
let audioClient = AudioStream.IAudioStreamCodec.client audioTx
audioClient.SetGain (650us, false)
audioClient.SubmitPcm (1024, 3, pcmBuf)
audioClient.Stop ()
check "AudioStream.IAudioStream capability dispatch" (pcmSubmitted = 1049 && streamGain = 650us && audioStopped)

// ============================================================================
// 4. Display.protocol.fs (Modeset Control Plane + Scanout Data Plane)
// ============================================================================
let fbBuf = Wire.wrapBuffer 33
let curBuf = Wire.wrapBuffer 34
let scanoutChan = Wire.wrapChannel<Display.IDisplayScanout> 301L 302L
let outputInfo : Display.OutputInfo =
    { OutputId = 0; Kind = Display.ConnectorKind.InternalPanel; State = Display.ConnectionState.Connected
      PhysWidthMm = 309us; PhysHeightMm = 174us; PreferredWidth = 2560us; PreferredHeight = 1600us; PreferredRefreshMHz = 60000 }
let mode : Display.Mode =
    { Width = 2560us; Height = 1600us; RefreshMHz = 60000; Format = Display.PixelFormat.Bgra8; Stride = 10240 }
let cursor : Display.CursorSpec =
    { Width = 64us; Height = 64us; HotX = 4s; HotY = 4s; X = 500; Y = 300; Visible = true }

for r in [Display.ControlRequest.QueryOutputs; Display.ControlRequest.QueryMode (0, 1); Display.ControlRequest.SetMode (0, mode); Display.ControlRequest.LeaseScanout 0] do
    roundTrip "Display.ControlRequest" Display.ControlRequestCodec.encode Display.ControlRequestCodec.tryDecode r |> ignore
for r in [Display.ControlResponse.Output (0, 2, outputInfo); Display.ControlResponse.ModeInfo (0, 0, 8, mode); Display.ControlResponse.ScanoutLeased (0, scanoutChan); Display.ControlResponse.Hotplug (1, Display.ConnectionState.Connected); Display.ControlResponse.Ack Display.DisplayError.Ok] do
    roundTrip "Display.ControlResponse" Display.ControlResponseCodec.encode Display.ControlResponseCodec.tryDecode r |> ignore
for r in [Display.ScanoutRequest.Flip (19, 10240, Display.PixelFormat.Bgra8, Display.FlipFlags.VSync, fbBuf); Display.ScanoutRequest.SetCursor (cursor, curBuf); Display.ScanoutRequest.MoveCursor (512, 320, true)] do
    roundTrip "Display.ScanoutRequest" Display.ScanoutRequestCodec.encode Display.ScanoutRequestCodec.tryDecode r |> ignore
for r in [Display.ScanoutEvent.VBlank (1000L, 16666666000L, 19); Display.ScanoutEvent.FlipRejected (20, Display.DisplayError.Busy)] do
    roundTrip "Display.ScanoutEvent" Display.ScanoutEventCodec.encode Display.ScanoutEventCodec.tryDecode r |> ignore

checkEnumBounds "Display.PixelFormat" Display.ScanoutRequestCodec.encode Display.ScanoutRequestCodec.tryDecode (Display.ScanoutRequest.Flip (1, 7680, Display.PixelFormat.P010, Display.FlipFlags.VSync, fbBuf)) 2 5
checkEnumBounds "Display.FlipFlags" Display.ScanoutRequestCodec.encode Display.ScanoutRequestCodec.tryDecode (Display.ScanoutRequest.Flip (1, 7680, Display.PixelFormat.P010, Display.FlipFlags.VSync, fbBuf)) 3 3
checkEnumBounds "Display.ConnectorKind" Display.ControlResponseCodec.encode Display.ControlResponseCodec.tryDecode (Display.ControlResponse.Output (0, 1, outputInfo)) 3 4
checkAttachmentRequired "Display.Flip" Display.ScanoutRequestCodec.abi 1 4 Display.ScanoutRequestCodec.tryDecode 1
checkAttachmentRequired "Display.ScanoutLeased" Display.ControlResponseCodec.abi 3 1 Display.ControlResponseCodec.tryDecode 2
check "Display plane ABI separation" (Display.ControlRequestCodec.abi <> Display.ScanoutRequestCodec.abi)

let mutable flippedSerial = 0
let scanoutProvider =
    { new Display.IDisplayScanout with
        member _.Flip (serial, _, _, _, buf) = flippedSerial <- serial + Wire.handle buf
        member _.MoveCursor (_, _, _) = () }
let dispTx, _ = makeTransport (Display.IDisplayScanoutCodec.dispatch scanoutProvider)
(Display.IDisplayScanoutCodec.client dispTx).Flip (42, 7680, Display.PixelFormat.Bgra8, Display.FlipFlags.VSync, fbBuf)
check "Display.IDisplayScanout capability dispatch" (flippedSerial = 75)

// ============================================================================
// 5. Power Split by Authority: Battery + Backlight + PowerPolicy
// ============================================================================
let bat : Battery.Telemetry =
    { Index = 0uy; State = Battery.ChargeState.Discharging; Percent = 84uy
      DesignMWh = 57000; RemainingMWh = 47880; RateMw = 6500; VoltageMv = 11400; AcOnline = false }

roundTrip "Battery.Request" Battery.RequestCodec.encode Battery.RequestCodec.tryDecode (Battery.Request.Query 0uy) |> ignore
roundTrip "Battery.State" Battery.ResponseCodec.encode Battery.ResponseCodec.tryDecode (Battery.Response.State bat) |> ignore
roundTrip "Battery.Changed" Battery.ResponseCodec.encode Battery.ResponseCodec.tryDecode (Battery.Response.Changed bat) |> ignore
checkEnumBounds "Battery.ChargeState" Battery.ResponseCodec.encode Battery.ResponseCodec.tryDecode (Battery.Response.State bat) 1 5

roundTrip "Backlight.Get" Backlight.RequestCodec.encode Backlight.RequestCodec.tryDecode Backlight.Request.Get |> ignore
roundTrip "Backlight.Set" Backlight.RequestCodec.encode Backlight.RequestCodec.tryDecode (Backlight.Request.Set 650us) |> ignore
roundTrip "Backlight.Value" Backlight.ResponseCodec.encode Backlight.ResponseCodec.tryDecode (Backlight.Response.Value (650us, 500us)) |> ignore
roundTrip "Backlight.Ack" Backlight.ResponseCodec.encode Backlight.ResponseCodec.tryDecode (Backlight.Response.Ack Backlight.BacklightError.Ok) |> ignore
checkEnumBounds "Backlight.Error" Backlight.ResponseCodec.encode Backlight.ResponseCodec.tryDecode (Backlight.Response.Ack Backlight.BacklightError.OutOfRange) 0 4

for r in [PowerPolicy.Request.GetProfile; PowerPolicy.Request.SetProfile PowerPolicy.PowerProfile.Performance; PowerPolicy.Request.RequestSleep PowerPolicy.SleepAction.SuspendS3] do
    roundTrip "PowerPolicy.Request" PowerPolicy.RequestCodec.encode PowerPolicy.RequestCodec.tryDecode r |> ignore
for r in [PowerPolicy.Response.Profile PowerPolicy.PowerProfile.Balanced; PowerPolicy.Response.Event (PowerPolicy.PlatformEvent.EcQuery, 0, 0x16); PowerPolicy.Response.Ack PowerPolicy.PolicyError.Ok] do
    roundTrip "PowerPolicy.Response" PowerPolicy.ResponseCodec.encode PowerPolicy.ResponseCodec.tryDecode r |> ignore
checkEnumBounds "PowerPolicy.PowerProfile" PowerPolicy.RequestCodec.encode PowerPolicy.RequestCodec.tryDecode (PowerPolicy.Request.SetProfile PowerPolicy.PowerProfile.PowerSaver) 0 3
checkEnumBounds "PowerPolicy.SleepAction" PowerPolicy.RequestCodec.encode PowerPolicy.RequestCodec.tryDecode (PowerPolicy.Request.RequestSleep PowerPolicy.SleepAction.IdleS0ix) 0 5
checkEnumBounds "PowerPolicy.PlatformEvent" PowerPolicy.ResponseCodec.encode PowerPolicy.ResponseCodec.tryDecode (PowerPolicy.Response.Event (PowerPolicy.PlatformEvent.LidChanged, 0, 1)) 0 5
check "Power split ABI separation" (Battery.RequestCodec.abi <> Backlight.RequestCodec.abi && Backlight.RequestCodec.abi <> PowerPolicy.RequestCodec.abi)

// ============================================================================
// 6. Memory.protocol.fs (Budget Tree Plane + Attenuable Region Plane)
// ============================================================================
let memBuf = Wire.wrapBuffer 44
let regionChan = Wire.wrapChannel<Memory.IMemRegion> 401L 402L
let budgetChan = Wire.wrapChannel<Memory.IMemBudget> 403L 404L
let regInfo : Memory.RegionInfo =
    { Bytes = 65536L; Rights = Memory.AccessRights.ReadWrite; Cache = Memory.CacheAttr.WriteBack; Revocable = true }
let budStats : Memory.BudgetStats =
    { LimitBytes = 67108864L; UsedBytes = 4194304L; ChildBudgets = 2; Pressure = Memory.PressureLevel.Moderate }

for r in [Memory.RegionRequest.Inspect; Memory.RegionRequest.SliceRegion (4096L, 8192L); Memory.RegionRequest.AttenuateRights Memory.AccessRights.ReadOnly; Memory.RegionRequest.DeriveRevocable; Memory.RegionRequest.Revoke] do
    roundTrip "Memory.RegionRequest" Memory.RegionRequestCodec.encode Memory.RegionRequestCodec.tryDecode r |> ignore
for r in [Memory.RegionResponse.Info regInfo; Memory.RegionResponse.Derived (8192L, Memory.AccessRights.ReadOnly, regionChan); Memory.RegionResponse.Buffer (8192L, Memory.AccessRights.ReadOnly, memBuf); Memory.RegionResponse.Ack Memory.MemoryError.Ok] do
    roundTrip "Memory.RegionResponse" Memory.RegionResponseCodec.encode Memory.RegionResponseCodec.tryDecode r |> ignore
for r in [Memory.BudgetRequest.InspectBudget; Memory.BudgetRequest.AllocRegion (16384L, Memory.AccessRights.ReadWrite, Memory.CacheAttr.WriteCombining); Memory.BudgetRequest.ReturnRegion memBuf; Memory.BudgetRequest.AttenuateBudget (16777216L, 4); Memory.BudgetRequest.PressureHint (Memory.PressureLevel.High, 1048576L)] do
    roundTrip "Memory.BudgetRequest" Memory.BudgetRequestCodec.encode Memory.BudgetRequestCodec.tryDecode r |> ignore
for r in [Memory.BudgetResponse.Stats budStats; Memory.BudgetResponse.Allocated (16384L, Memory.AccessRights.ReadWrite, memBuf); Memory.BudgetResponse.AllocatedRegion (16384L, Memory.AccessRights.ReadWrite, regionChan); Memory.BudgetResponse.ChildBudget (16777216L, budgetChan); Memory.BudgetResponse.Ack Memory.MemoryError.Ok] do
    roundTrip "Memory.BudgetResponse" Memory.BudgetResponseCodec.encode Memory.BudgetResponseCodec.tryDecode r |> ignore

checkEnumBounds "Memory.AccessRights" Memory.RegionRequestCodec.encode Memory.RegionRequestCodec.tryDecode (Memory.RegionRequest.AttenuateRights Memory.AccessRights.ReadExec) 0 4
checkEnumBounds "Memory.CacheAttr" Memory.BudgetRequestCodec.encode Memory.BudgetRequestCodec.tryDecode (Memory.BudgetRequest.AllocRegion (4096L, Memory.AccessRights.ReadWrite, Memory.CacheAttr.Uncached)) 3 3
checkEnumBounds "Memory.PressureLevel" Memory.BudgetRequestCodec.encode Memory.BudgetRequestCodec.tryDecode (Memory.BudgetRequest.PressureHint (Memory.PressureLevel.Critical, 4096L)) 0 4
checkAttachmentRequired "Memory.ReturnRegion" Memory.BudgetRequestCodec.abi 3 0 Memory.BudgetRequestCodec.tryDecode 1
checkAttachmentRequired "Memory.ChildBudget" Memory.BudgetResponseCodec.abi 4 2 Memory.BudgetResponseCodec.tryDecode 2
check "Memory plane ABI separation" (Memory.BudgetRequestCodec.abi <> Memory.RegionRequestCodec.abi && Memory.IMemBudgetCodec.abi <> Memory.IMemRegionCodec.abi)

let mutable revoked = false
let mutable hintBytes = 0L
let regProvider = { new Memory.IMemRegion with member _.Revoke () = revoked <- true }
let budProvider = { new Memory.IMemBudget with member _.PressureHint (_, bytes) = hintBytes <- bytes }
let regTx, _ = makeTransport (Memory.IMemRegionCodec.dispatch regProvider)
let budTx, _ = makeTransport (Memory.IMemBudgetCodec.dispatch budProvider)
(Memory.IMemRegionCodec.client regTx).Revoke ()
(Memory.IMemBudgetCodec.client budTx).PressureHint (Memory.PressureLevel.High, 524288L)
check "Memory capability dispatch" (revoked && hintBytes = 524288L)

// ============================================================================
// 7. Bluetooth.protocol.fs (Settings/Prism Control + Per-Device GATT Plane)
// ============================================================================
let btNameBuf = Wire.wrapBuffer 55
let gattBuf = Wire.wrapBuffer 56
let gattChan = Wire.wrapChannel<Bluetooth.IBtGattDevice> 501L 502L
let btPeer : Bluetooth.PeerId =
    { MacLo = 0x12345678u; MacHi = 0x9ABCus; Kind = Bluetooth.AddressKind.Random }
let devSum : Bluetooth.DeviceSummary =
    { Peer = btPeer; Kind = Bluetooth.DeviceKind.Audio; Rssi = -42s; Paired = true; Connected = true; BatteryPercent = 90uy }

for r in [
    Bluetooth.ControlRequest.SetRadioPower Bluetooth.RadioState.On
    Bluetooth.ControlRequest.StartScan
    Bluetooth.ControlRequest.StopScan
    Bluetooth.ControlRequest.ListDevices
    Bluetooth.ControlRequest.RequestPair (btPeer, Bluetooth.PairMethod.NumericComparison)
    Bluetooth.ControlRequest.Connect btPeer
    Bluetooth.ControlRequest.Disconnect btPeer
    Bluetooth.ControlRequest.Forget btPeer
    Bluetooth.ControlRequest.OpenGatt btPeer
] do
    roundTrip "Bluetooth.ControlRequest" Bluetooth.ControlRequestCodec.encode Bluetooth.ControlRequestCodec.tryDecode r |> ignore

for r in [
    Bluetooth.ControlResponse.DeviceFound (devSum, btNameBuf)
    Bluetooth.ControlResponse.DeviceStatus (0, 2, devSum)
    Bluetooth.ControlResponse.GattOpened gattChan
    Bluetooth.ControlResponse.RadioChanged Bluetooth.RadioState.On
    Bluetooth.ControlResponse.ConnectionChanged (btPeer, Bluetooth.ConnectionState.Connected)
    Bluetooth.ControlResponse.Ack Bluetooth.BtError.Ok
] do
    roundTrip "Bluetooth.ControlResponse" Bluetooth.ControlResponseCodec.encode Bluetooth.ControlResponseCodec.tryDecode r |> ignore

for r in [
    Bluetooth.GattRequest.DiscoverServices
    Bluetooth.GattRequest.ReadChar 0x0012us
    Bluetooth.GattRequest.WriteChar (0x0014us, 20, gattBuf)
    Bluetooth.GattRequest.Subscribe (0x0016us, true)
] do
    roundTrip "Bluetooth.GattRequest" Bluetooth.GattRequestCodec.encode Bluetooth.GattRequestCodec.tryDecode r |> ignore

for r in [
    Bluetooth.GattResponse.ServiceFound (0x0010us, 0x001Fus, 0x180Dus)
    Bluetooth.GattResponse.Value (0x0012us, 2, gattBuf)
    Bluetooth.GattResponse.Notification (0x0016us, 4, gattBuf)
    Bluetooth.GattResponse.Ack Bluetooth.BtError.Ok
] do
    roundTrip "Bluetooth.GattResponse" Bluetooth.GattResponseCodec.encode Bluetooth.GattResponseCodec.tryDecode r |> ignore

checkEnumBounds "Bluetooth.RadioState" Bluetooth.ControlRequestCodec.encode Bluetooth.ControlRequestCodec.tryDecode (Bluetooth.ControlRequest.SetRadioPower Bluetooth.RadioState.On) 0 2
checkEnumBounds "Bluetooth.AddressKind" Bluetooth.ControlRequestCodec.encode Bluetooth.ControlRequestCodec.tryDecode (Bluetooth.ControlRequest.RequestPair (btPeer, Bluetooth.PairMethod.Passkey)) 2 2
checkEnumBounds "Bluetooth.PairMethod" Bluetooth.ControlRequestCodec.encode Bluetooth.ControlRequestCodec.tryDecode (Bluetooth.ControlRequest.RequestPair (btPeer, Bluetooth.PairMethod.Passkey)) 3 3
checkEnumBounds "Bluetooth.ConnectionState" Bluetooth.ControlResponseCodec.encode Bluetooth.ControlResponseCodec.tryDecode (Bluetooth.ControlResponse.ConnectionChanged (btPeer, Bluetooth.ConnectionState.Connecting)) 3 4
checkAttachmentRequired "Bluetooth.DeviceFound" Bluetooth.ControlResponseCodec.abi 1 8 Bluetooth.ControlResponseCodec.tryDecode 1
checkAttachmentRequired "Bluetooth.GattOpened" Bluetooth.ControlResponseCodec.abi 3 0 Bluetooth.ControlResponseCodec.tryDecode 2
checkAttachmentRequired "Bluetooth.GattWrite" Bluetooth.GattRequestCodec.abi 3 2 Bluetooth.GattRequestCodec.tryDecode 1
check "Bluetooth plane ABI separation" (Bluetooth.ControlRequestCodec.abi <> Bluetooth.GattRequestCodec.abi)

let mutable gattWrites = 0
let gattProvider =
    { new Bluetooth.IBtGattDevice with
        member _.ReadChar _ = ()
        member _.WriteChar (h, len, buf) = gattWrites <- int h + len + Wire.handle buf
        member _.Subscribe (_, _) = () }
let gattTx, _ = makeTransport (Bluetooth.IBtGattDeviceCodec.dispatch gattProvider)
(Bluetooth.IBtGattDeviceCodec.client gattTx).WriteChar (0x0014us, 20, gattBuf)
check "Bluetooth.IBtGattDevice capability dispatch" (gattWrites = 0x14 + 20 + 56)

// ============================================================================
// 8. Daily-Driver Settings Contracts: InputPrefs, ClockControl, GrantAudit,
//    GenerationControl
// ============================================================================
let prefs : InputPrefs.Settings =
    { Layout = InputPrefs.KeyboardLayout.UsQwerty; RepeatDelayMs = 400us; RepeatRateCps = 30uy
      PointerSpeedPermille = 500us; NaturalScroll = true; TapToClick = true; LeftHanded = false }
for r in [InputPrefs.Request.Get; InputPrefs.Request.SetLayout InputPrefs.KeyboardLayout.Colemak; InputPrefs.Request.SetKeyRepeat (350us, 35uy); InputPrefs.Request.SetPointer (600us, true, true, false)] do
    roundTrip "InputPrefs.Request" InputPrefs.RequestCodec.encode InputPrefs.RequestCodec.tryDecode r |> ignore
for r in [InputPrefs.Response.Current prefs; InputPrefs.Response.Ack InputPrefs.PrefsError.Ok] do
    roundTrip "InputPrefs.Response" InputPrefs.ResponseCodec.encode InputPrefs.ResponseCodec.tryDecode r |> ignore
checkEnumBounds "InputPrefs.KeyboardLayout" InputPrefs.RequestCodec.encode InputPrefs.RequestCodec.tryDecode (InputPrefs.Request.SetLayout InputPrefs.KeyboardLayout.Jp109) 0 7

let tzBuf = Wire.wrapBuffer 60
let clk : ClockControl.ClockState =
    { WallUnixSec = 1798755600L; TzOffsetMin = -480s; NtpEnabled = true; Synced = true }
for r in [ClockControl.Request.Query; ClockControl.Request.SetTimezone (-480s, 19, tzBuf); ClockControl.Request.SetNtp true; ClockControl.Request.SetWallClock 1798755600L] do
    roundTrip "ClockControl.Request" ClockControl.RequestCodec.encode ClockControl.RequestCodec.tryDecode r |> ignore
for r in [ClockControl.Response.State (clk, 19, tzBuf); ClockControl.Response.Ack ClockControl.ClockError.Ok] do
    roundTrip "ClockControl.Response" ClockControl.ResponseCodec.encode ClockControl.ResponseCodec.tryDecode r |> ignore
checkEnumBounds "ClockControl.Error" ClockControl.ResponseCodec.encode ClockControl.ResponseCodec.tryDecode (ClockControl.Response.Ack ClockControl.ClockError.InvalidTime) 0 4
checkAttachmentRequired "ClockControl.SetTimezone" ClockControl.RequestCodec.abi 2 2 ClockControl.RequestCodec.tryDecode 1

let grantBuf = Wire.wrapBuffer 61
let grantEntry : GrantAudit.GrantEntry =
    { GrantId = 9001L; SubjectId = 42; Kind = GrantAudit.CapabilityClass.Camera
      Scope = GrantAudit.GrantScope.Session; Revocable = true; Active = true }
for r in [GrantAudit.Request.ListGrants; GrantAudit.Request.Revoke 9001L] do
    roundTrip "GrantAudit.Request" GrantAudit.RequestCodec.encode GrantAudit.RequestCodec.tryDecode r |> ignore
for r in [GrantAudit.Response.Entry (0, 3, grantEntry, grantBuf); GrantAudit.Response.Revoked 9001L; GrantAudit.Response.Ack GrantAudit.AuditError.Ok] do
    roundTrip "GrantAudit.Response" GrantAudit.ResponseCodec.encode GrantAudit.ResponseCodec.tryDecode r |> ignore
checkEnumBounds "GrantAudit.CapabilityClass" GrantAudit.ResponseCodec.encode GrantAudit.ResponseCodec.tryDecode (GrantAudit.Response.Entry (0, 1, grantEntry, grantBuf)) 5 8
checkEnumBounds "GrantAudit.GrantScope" GrantAudit.ResponseCodec.encode GrantAudit.ResponseCodec.tryDecode (GrantAudit.Response.Entry (0, 1, grantEntry, grantBuf)) 6 3
checkAttachmentRequired "GrantAudit.Entry" GrantAudit.ResponseCodec.abi 1 9 GrantAudit.ResponseCodec.tryDecode 1

let genBuf = Wire.wrapBuffer 62
let genEntry : GenerationControl.GenerationEntry =
    { GenerationId = 14; State = GenerationControl.GenerationState.Active
      BuiltUnixSec = 1798750000L; SizeKiB = 48200; BootCount = 3us }
for r in [
    GenerationControl.Request.ListGenerations
    GenerationControl.Request.CheckUpdate
    GenerationControl.Request.StageUpdate 15
    GenerationControl.Request.ArmTrial 15
    GenerationControl.Request.Confirm
    GenerationControl.Request.Rollback
] do
    roundTrip "GenerationControl.Request" GenerationControl.RequestCodec.encode GenerationControl.RequestCodec.tryDecode r |> ignore
for r in [
    GenerationControl.Response.Entry (0, 2, genEntry, genBuf)
    GenerationControl.Response.UpdateInfo (GenerationControl.UpdateStatus.Downloading, 15, 51200, 420us)
    GenerationControl.Response.Ack GenerationControl.GenError.Ok
] do
    roundTrip "GenerationControl.Response" GenerationControl.ResponseCodec.encode GenerationControl.ResponseCodec.tryDecode r |> ignore
checkEnumBounds "GenerationControl.GenerationState" GenerationControl.ResponseCodec.encode GenerationControl.ResponseCodec.tryDecode (GenerationControl.Response.Entry (0, 1, genEntry, genBuf)) 3 5
checkEnumBounds "GenerationControl.UpdateStatus" GenerationControl.ResponseCodec.encode GenerationControl.ResponseCodec.tryDecode (GenerationControl.Response.UpdateInfo (GenerationControl.UpdateStatus.Staged, 15, 51200, 1000us)) 0 5
checkAttachmentRequired "GenerationControl.Entry" GenerationControl.ResponseCodec.abi 1 8 GenerationControl.ResponseCodec.tryDecode 1

// ============================================================================
// 9. Discovery (DeviceWatch), Clipboard, Theme, Notify, Volume, Vpn, Compartment
// ============================================================================
let metaBuf = Wire.wrapBuffer 70
let devChan = Wire.wrapChannel<unit> 701L 702L
roundTrip "DeviceWatch.Enumerate" DeviceWatch.WatchRequestCodec.encode DeviceWatch.WatchRequestCodec.tryDecode DeviceWatch.WatchRequest.Enumerate |> ignore
for e in [
    DeviceWatch.WatchEvent.Arrived (1001L, DeviceWatch.BusKind.Pci, 0x030000u, 0x8086us, 0x9A49us, 128, metaBuf)
    DeviceWatch.WatchEvent.Removed 1001L
    DeviceWatch.WatchEvent.Enumerated 12
] do
    roundTrip "DeviceWatch.WatchEvent" DeviceWatch.WatchEventCodec.encode DeviceWatch.WatchEventCodec.tryDecode e |> ignore
for r in [DeviceWatch.BindRequest.Bind 1001L; DeviceWatch.BindRequest.Revoke 1001L] do
    roundTrip "DeviceWatch.BindRequest" DeviceWatch.BindRequestCodec.encode DeviceWatch.BindRequestCodec.tryDecode r |> ignore
for r in [DeviceWatch.BindResponse.Bound (1001L, devChan); DeviceWatch.BindResponse.Revoked 1001L; DeviceWatch.BindResponse.Ack DeviceWatch.BindError.Ok] do
    roundTrip "DeviceWatch.BindResponse" DeviceWatch.BindResponseCodec.encode DeviceWatch.BindResponseCodec.tryDecode r |> ignore
checkEnumBounds "DeviceWatch.BusKind" DeviceWatch.WatchEventCodec.encode DeviceWatch.WatchEventCodec.tryDecode (DeviceWatch.WatchEvent.Arrived (1L, DeviceWatch.BusKind.Virtio, 0u, 0us, 0us, 0, metaBuf)) 2 5
checkAttachmentRequired "DeviceWatch.Arrived" DeviceWatch.WatchEventCodec.abi 1 7 DeviceWatch.WatchEventCodec.tryDecode 1
checkAttachmentRequired "DeviceWatch.Bound" DeviceWatch.BindResponseCodec.abi 1 2 DeviceWatch.BindResponseCodec.tryDecode 2
check "DeviceWatch watch vs bind ABI separation" (DeviceWatch.WatchRequestCodec.abi <> DeviceWatch.BindRequestCodec.abi)

let clipBuf = Wire.wrapBuffer 71
let previewBuf = Wire.wrapBuffer 72
let histMeta : Clipboard.HistoryMeta =
    { EntryId = 55L; Mime = Clipboard.MimeKind.TextUtf8; Sensitivity = Clipboard.Sensitivity.Secret
      ByteLen = 32; AgeSec = 5; ExpiresSec = 55; Pinned = false }
for r in [Clipboard.ClientRequest.Offer (Clipboard.MimeKind.TextUtf8, Clipboard.Sensitivity.Secret, 60us, 32, clipBuf); Clipboard.ClientRequest.RequestPaste] do
    roundTrip "Clipboard.ClientRequest" Clipboard.ClientRequestCodec.encode Clipboard.ClientRequestCodec.tryDecode r |> ignore
for r in [Clipboard.ClientResponse.PasteDelivered (Clipboard.MimeKind.ImagePng, 4096, clipBuf); Clipboard.ClientResponse.PasteCancelled; Clipboard.ClientResponse.Ack Clipboard.ClipboardError.Ok] do
    roundTrip "Clipboard.ClientResponse" Clipboard.ClientResponseCodec.encode Clipboard.ClientResponseCodec.tryDecode r |> ignore
for r in [
    Clipboard.ChooserRequest.ListHistory
    Clipboard.ChooserRequest.ApprovePaste (55L, 99L)
    Clipboard.ChooserRequest.CancelPaste 99L
    Clipboard.ChooserRequest.Pin (55L, true)
    Clipboard.ChooserRequest.Delete 55L
    Clipboard.ChooserRequest.ClearAll
] do
    roundTrip "Clipboard.ChooserRequest" Clipboard.ChooserRequestCodec.encode Clipboard.ChooserRequestCodec.tryDecode r |> ignore
for r in [Clipboard.ChooserResponse.HistoryEntry (0, 1, histMeta, previewBuf); Clipboard.ChooserResponse.Ack Clipboard.ClipboardError.Ok] do
    roundTrip "Clipboard.ChooserResponse" Clipboard.ChooserResponseCodec.encode Clipboard.ChooserResponseCodec.tryDecode r |> ignore
checkEnumBounds "Clipboard.MimeKind" Clipboard.ClientRequestCodec.encode Clipboard.ClientRequestCodec.tryDecode (Clipboard.ClientRequest.Offer (Clipboard.MimeKind.UriList, Clipboard.Sensitivity.Normal, 0us, 16, clipBuf)) 0 4
checkEnumBounds "Clipboard.Sensitivity" Clipboard.ClientRequestCodec.encode Clipboard.ClientRequestCodec.tryDecode (Clipboard.ClientRequest.Offer (Clipboard.MimeKind.UriList, Clipboard.Sensitivity.Normal, 0us, 16, clipBuf)) 1 2
checkAttachmentRequired "Clipboard.Offer" Clipboard.ClientRequestCodec.abi 1 4 Clipboard.ClientRequestCodec.tryDecode 1
checkAttachmentRequired "Clipboard.HistoryEntry" Clipboard.ChooserResponseCodec.abi 1 10 Clipboard.ChooserResponseCodec.tryDecode 1
check "Clipboard client vs chooser ABI separation" (Clipboard.ClientRequestCodec.abi <> Clipboard.ChooserRequestCodec.abi)

let themeSpec : Theme.ThemeSpec =
    { Mode = Theme.ThemeMode.Dark; Accent = Theme.AccentColor.Teal
      ScalePermille = 1500us; FontScalePermille = 1000us; ReduceMotion = false }
roundTrip "Theme.ReadRequest" Theme.ReadRequestCodec.encode Theme.ReadRequestCodec.tryDecode Theme.ReadRequest.Get |> ignore
roundTrip "Theme.Current" Theme.ReadResponseCodec.encode Theme.ReadResponseCodec.tryDecode (Theme.ReadResponse.Current themeSpec) |> ignore
roundTrip "Theme.Changed" Theme.ReadResponseCodec.encode Theme.ReadResponseCodec.tryDecode (Theme.ReadResponse.Changed themeSpec) |> ignore
roundTrip "Theme.Set" Theme.ControlRequestCodec.encode Theme.ControlRequestCodec.tryDecode (Theme.ControlRequest.Set themeSpec) |> ignore
roundTrip "Theme.Ack" Theme.ControlResponseCodec.encode Theme.ControlResponseCodec.tryDecode (Theme.ControlResponse.Ack Theme.ThemeError.Ok) |> ignore
checkEnumBounds "Theme.Mode" Theme.ControlRequestCodec.encode Theme.ControlRequestCodec.tryDecode (Theme.ControlRequest.Set themeSpec) 0 3
checkEnumBounds "Theme.Accent" Theme.ControlRequestCodec.encode Theme.ControlRequestCodec.tryDecode (Theme.ControlRequest.Set themeSpec) 1 6
check "Theme read vs control ABI separation" (Theme.ReadRequestCodec.abi <> Theme.ControlRequestCodec.abi)

let notifyBuf = Wire.wrapBuffer 73
for r in [Notify.PostRequest.Post (7, Notify.Urgency.Normal, 10us, 64, notifyBuf); Notify.PostRequest.Withdraw 7] do
    roundTrip "Notify.PostRequest" Notify.PostRequestCodec.encode Notify.PostRequestCodec.tryDecode r |> ignore
for r in [Notify.PostResponse.Posted 501L; Notify.PostResponse.ActionInvoked (501L, 1uy); Notify.PostResponse.Dismissed 501L; Notify.PostResponse.Ack Notify.NotifyError.Ok] do
    roundTrip "Notify.PostResponse" Notify.PostResponseCodec.encode Notify.PostResponseCodec.tryDecode r |> ignore
for r in [Notify.ControlRequest.SetDoNotDisturb true; Notify.ControlRequest.ListActive; Notify.ControlRequest.Dismiss 501L; Notify.ControlRequest.ClearAll] do
    roundTrip "Notify.ControlRequest" Notify.ControlRequestCodec.encode Notify.ControlRequestCodec.tryDecode r |> ignore
for r in [Notify.ControlResponse.Entry (0, 1, 501L, Notify.Urgency.Critical, 64, notifyBuf); Notify.ControlResponse.DndChanged true; Notify.ControlResponse.Ack Notify.NotifyError.Ok] do
    roundTrip "Notify.ControlResponse" Notify.ControlResponseCodec.encode Notify.ControlResponseCodec.tryDecode r |> ignore
checkEnumBounds "Notify.Urgency" Notify.PostRequestCodec.encode Notify.PostRequestCodec.tryDecode (Notify.PostRequest.Post (1, Notify.Urgency.Low, 5us, 16, notifyBuf)) 1 3
checkAttachmentRequired "Notify.Post" Notify.PostRequestCodec.abi 1 4 Notify.PostRequestCodec.tryDecode 1
check "Notify post vs control ABI separation" (Notify.PostRequestCodec.abi <> Notify.ControlRequestCodec.abi)

let volBuf = Wire.wrapBuffer 74
let volInfo : Volume.VolumeInfo =
    { VolumeId = 2; Fs = Volume.FsKind.Jfs; State = Volume.MountState.Mounted
      TotalMiB = 512000; FreeMiB = 340000; Removable = true; Encrypted = true }
for r in [Volume.ControlRequest.ListVolumes; Volume.ControlRequest.QuerySpace 2; Volume.ControlRequest.Mount (2, false); Volume.ControlRequest.Eject 2] do
    roundTrip "Volume.ControlRequest" Volume.ControlRequestCodec.encode Volume.ControlRequestCodec.tryDecode r |> ignore
for r in [Volume.ControlResponse.Entry (0, 1, volInfo, volBuf); Volume.ControlResponse.Space (2, 512000, 340000); Volume.ControlResponse.StateChanged (2, Volume.MountState.Ejecting); Volume.ControlResponse.Ack Volume.VolumeError.Ok] do
    roundTrip "Volume.ControlResponse" Volume.ControlResponseCodec.encode Volume.ControlResponseCodec.tryDecode r |> ignore
checkEnumBounds "Volume.FsKind" Volume.ControlResponseCodec.encode Volume.ControlResponseCodec.tryDecode (Volume.ControlResponse.Entry (0, 1, volInfo, volBuf)) 3 7
checkEnumBounds "Volume.MountState" Volume.ControlResponseCodec.encode Volume.ControlResponseCodec.tryDecode (Volume.ControlResponse.StateChanged (2, Volume.MountState.ReadOnly)) 1 4
checkAttachmentRequired "Volume.Entry" Volume.ControlResponseCodec.abi 1 9 Volume.ControlResponseCodec.tryDecode 1

let vpnBuf = Wire.wrapBuffer 75
let tunStatus : Vpn.TunnelStatus =
    { TunnelId = 1; Kind = Vpn.TunnelKind.WireGuard; State = Vpn.TunnelState.Up
      HandshakeAgeSec = 14; RxBytes = 104857600L; TxBytes = 52428800L }
for r in [Vpn.ControlRequest.ListTunnels; Vpn.ControlRequest.SetEnabled (1, true); Vpn.ControlRequest.AddPeer (1, 128, vpnBuf); Vpn.ControlRequest.RemovePeer (1, 2)] do
    roundTrip "Vpn.ControlRequest" Vpn.ControlRequestCodec.encode Vpn.ControlRequestCodec.tryDecode r |> ignore
for r in [Vpn.ControlResponse.Status (0, 1, tunStatus, vpnBuf); Vpn.ControlResponse.StateChanged (1, Vpn.TunnelState.Handshaking, 0); Vpn.ControlResponse.Ack Vpn.VpnError.Ok] do
    roundTrip "Vpn.ControlResponse" Vpn.ControlResponseCodec.encode Vpn.ControlResponseCodec.tryDecode r |> ignore
checkEnumBounds "Vpn.TunnelKind" Vpn.ControlResponseCodec.encode Vpn.ControlResponseCodec.tryDecode (Vpn.ControlResponse.Status (0, 1, tunStatus, vpnBuf)) 3 3
checkEnumBounds "Vpn.TunnelState" Vpn.ControlResponseCodec.encode Vpn.ControlResponseCodec.tryDecode (Vpn.ControlResponse.StateChanged (1, Vpn.TunnelState.Up, 5)) 1 4
checkAttachmentRequired "Vpn.AddPeer" Vpn.ControlRequestCodec.abi 3 2 Vpn.ControlRequestCodec.tryDecode 1
checkAttachmentRequired "Vpn.Status" Vpn.ControlResponseCodec.abi 1 10 Vpn.ControlResponseCodec.tryDecode 1

let compBuf = Wire.wrapBuffer 76
let compInfo : Compartment.CompartmentInfo =
    { Id = 3; Kind = Compartment.CompartmentKind.LinuxVm; State = Compartment.RunState.Running
      MemLimitMiB = 4096; MemUsedMiB = 1850; CpuShares = 1024us; Vcpus = 4uy }
for r in [
    Compartment.ControlRequest.ListCompartments
    Compartment.ControlRequest.Start 3
    Compartment.ControlRequest.Pause 3
    Compartment.ControlRequest.Resume 3
    Compartment.ControlRequest.Stop 3
    Compartment.ControlRequest.SetBudget (3, 8192, 2048us)
] do
    roundTrip "Compartment.ControlRequest" Compartment.ControlRequestCodec.encode Compartment.ControlRequestCodec.tryDecode r |> ignore
for r in [
    Compartment.ControlResponse.Entry (0, 2, compInfo, compBuf)
    Compartment.ControlResponse.StateChanged (3, Compartment.RunState.Paused)
    Compartment.ControlResponse.Ack Compartment.CompartmentError.Ok
] do
    roundTrip "Compartment.ControlResponse" Compartment.ControlResponseCodec.encode Compartment.ControlResponseCodec.tryDecode r |> ignore
checkEnumBounds "Compartment.Kind" Compartment.ControlResponseCodec.encode Compartment.ControlResponseCodec.tryDecode (Compartment.ControlResponse.Entry (0, 1, compInfo, compBuf)) 3 5
checkEnumBounds "Compartment.RunState" Compartment.ControlResponseCodec.encode Compartment.ControlResponseCodec.tryDecode (Compartment.ControlResponse.StateChanged (3, Compartment.RunState.Starting)) 1 5
checkAttachmentRequired "Compartment.Entry" Compartment.ControlResponseCodec.abi 1 9 Compartment.ControlResponseCodec.tryDecode 1

printfn "ALL generic OS & Settings contracts verified: %d checks PASS (21 new contracts)" checks
