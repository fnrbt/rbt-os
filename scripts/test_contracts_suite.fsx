// End-to-end verification suite for the generic RBT-OS capability contracts:
//   Input, Net (NIC + Wi-Fi), Audio, Display, Power, Memory, Bluetooth.
// Run after `dotnet build lib/protocols/Rbt.Contracts.fsproj -c Release`:
//   dotnet fsi --exec scripts/test_contracts_suite.fsx

#load "../lib/protocols/Wire.fs"
#load "../lib/protocols/obj/Release/net10.0/Input.protocol.g.fs"
#load "../lib/protocols/obj/Release/net10.0/Net.protocol.g.fs"
#load "../lib/protocols/obj/Release/net10.0/Audio.protocol.g.fs"
#load "../lib/protocols/obj/Release/net10.0/Display.protocol.g.fs"
#load "../lib/protocols/obj/Release/net10.0/Power.protocol.g.fs"
#load "../lib/protocols/obj/Release/net10.0/Memory.protocol.g.fs"
#load "../lib/protocols/obj/Release/net10.0/Bluetooth.protocol.g.fs"
#load "../lib/protocols/ButtonWire.fs"
#load "../lib/protocols/Ps2Wire.fs"
#load "../lib/protocols/UsbHidWire.fs"
#load "../lib/protocols/TouchpadWire.fs"

let mutable checks = 0

let check name cond =
    checks <- checks + 1
    if not cond then failwithf "FAIL [%s]" name

let roundTrip name encode tryDecode value =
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

let checkEnumBounds name encode tryDecode value wordIndex validCount =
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
let inputEvents = [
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
]
for ev in inputEvents do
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
// drivers (PS/2, USB HID, Touchpad, ACPI Buttons) encode onto Input.EventCodec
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
// 2. Net.protocol.fs (Control + Wi-Fi Control + Zero-Copy Data Plane)
// ============================================================================
let netBuf = Wire.wrapBuffer 11
let netDataChan = Wire.wrapChannel<Net.INetData> 101L 102L
let netInfo : Net.DeviceInfo =
    { MacLo = 0x11223344u; MacHi = 0x5566us; Mtu = 1500; SpeedMbps = 10000
      Link = Net.LinkState.Up; Duplex = Net.Duplex.Full }
let bss : Net.BssSummary =
    { BssidLo = 0xAABBCCDDu; BssidHi = 0xEEFFus; Channel = 36us; Rssi = -54s
      Security = Net.WifiSecurity.Wpa3Sae; Connected = true; Saved = true }

for r in [Net.ControlRequest.QueryInfo; Net.ControlRequest.SetLinkState Net.LinkState.Up; Net.ControlRequest.SetMtu 9000; Net.ControlRequest.OpenData] do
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
// 3. Audio.protocol.fs (Control Plane + Zero-Copy PCM Stream Plane)
// ============================================================================
let pcmBuf = Wire.wrapBuffer 22
let audioStreamChan = Wire.wrapChannel<Audio.IAudioStream> 201L 202L
let audioCaps : Audio.Caps =
    { SampleRateHz = 48000; Channels = 2uy; Format = Audio.SampleFormat.S16Le
      PeriodFrames = 1024; MaxPeriods = 8uy; HasPlayback = true; HasCapture = true }
let streamSpec : Audio.StreamFormat =
    { Dir = Audio.StreamDir.Playback; SampleRateHz = 48000; Channels = 2uy
      Format = Audio.SampleFormat.F32Le; PeriodFrames = 512 }

for r in [Audio.ControlRequest.QueryCaps; Audio.ControlRequest.OpenStream streamSpec; Audio.ControlRequest.SetVolume (Audio.StreamDir.Playback, 75uy, false); Audio.ControlRequest.SelectSink Audio.SinkKind.Headphone] do
    roundTrip "Audio.ControlRequest" Audio.ControlRequestCodec.encode Audio.ControlRequestCodec.tryDecode r |> ignore
for r in [Audio.ControlResponse.Capabilities audioCaps; Audio.ControlResponse.StreamOpened (4096, audioStreamChan); Audio.ControlResponse.JackChanged (Audio.SinkKind.Headphone, Audio.JackState.Plugged); Audio.ControlResponse.Ack Audio.AudioError.Ok] do
    roundTrip "Audio.ControlResponse" Audio.ControlResponseCodec.encode Audio.ControlResponseCodec.tryDecode r |> ignore
for r in [Audio.StreamRequest.SubmitPcm (1024, 7, pcmBuf); Audio.StreamRequest.Drain; Audio.StreamRequest.Stop] do
    roundTrip "Audio.StreamRequest" Audio.StreamRequestCodec.encode Audio.StreamRequestCodec.tryDecode r |> ignore
for r in [Audio.StreamEvent.BufferDone (7, 1024, 0); Audio.StreamEvent.Stopped 480000L] do
    roundTrip "Audio.StreamEvent" Audio.StreamEventCodec.encode Audio.StreamEventCodec.tryDecode r |> ignore

checkEnumBounds "Audio.StreamDir" Audio.ControlRequestCodec.encode Audio.ControlRequestCodec.tryDecode (Audio.ControlRequest.SetVolume (Audio.StreamDir.Capture, 50uy, true)) 0 2
checkEnumBounds "Audio.SampleFormat" Audio.ControlRequestCodec.encode Audio.ControlRequestCodec.tryDecode (Audio.ControlRequest.OpenStream streamSpec) 3 4
checkEnumBounds "Audio.SinkKind" Audio.ControlRequestCodec.encode Audio.ControlRequestCodec.tryDecode (Audio.ControlRequest.SelectSink Audio.SinkKind.Bluetooth) 0 5
checkEnumBounds "Audio.JackState" Audio.ControlResponseCodec.encode Audio.ControlResponseCodec.tryDecode (Audio.ControlResponse.JackChanged (Audio.SinkKind.Display, Audio.JackState.Plugged)) 1 2
checkAttachmentRequired "Audio.SubmitPcm" Audio.StreamRequestCodec.abi 1 2 Audio.StreamRequestCodec.tryDecode 1
checkAttachmentRequired "Audio.StreamOpened" Audio.ControlResponseCodec.abi 2 1 Audio.ControlResponseCodec.tryDecode 2
check "Audio plane ABI separation" (Audio.ControlRequestCodec.abi <> Audio.StreamRequestCodec.abi)

let mutable pcmSubmitted = 0
let mutable audioStopped = false
let audioProvider =
    { new Audio.IAudioStream with
        member _.SubmitPcm (frames, seqNo, buf) = pcmSubmitted <- frames + seqNo + Wire.handle buf
        member _.Drain () = ()
        member _.Stop () = audioStopped <- true }
let audioTx, _ = makeTransport (Audio.IAudioStreamCodec.dispatch audioProvider)
let audioClient = Audio.IAudioStreamCodec.client audioTx
audioClient.SubmitPcm (1024, 3, pcmBuf)
audioClient.Stop ()
check "Audio.IAudioStream capability dispatch" (pcmSubmitted = 1049 && audioStopped)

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
// 5. Power.protocol.fs (Control Plane + Read-Only PowerEvent Plane)
// ============================================================================
let bat : Power.BatteryInfo =
    { Index = 0uy; State = Power.BatteryState.Discharging; Percent = 84uy
      DesignMWh = 57000; RemainingMWh = 47880; RateMw = 6500; VoltageMv = 11400 }
let therm : Power.ThermalInfo =
    { Zone = 0uy; TempDeciC = 485; Trip = Power.ThermalTrip.Normal; PassiveDeciC = 850; CriticalDeciC = 1050 }

for r in [Power.ControlRequest.QueryBattery 0uy; Power.ControlRequest.QueryThermal 0uy; Power.ControlRequest.SetBacklight (0uy, 70uy); Power.ControlRequest.SleepState Power.SleepTarget.SuspendS3] do
    roundTrip "Power.ControlRequest" Power.ControlRequestCodec.encode Power.ControlRequestCodec.tryDecode r |> ignore
for r in [Power.ControlResponse.Battery bat; Power.ControlResponse.Thermal therm; Power.ControlResponse.Backlight (0uy, 70uy); Power.ControlResponse.Ack Power.PowerError.Ok] do
    roundTrip "Power.ControlResponse" Power.ControlResponseCodec.encode Power.ControlResponseCodec.tryDecode r |> ignore
for r in [Power.PowerEvent.Notify (Power.PowerEventKind.EcQuery, 0, 0x16); Power.PowerEvent.BatteryChanged bat; Power.PowerEvent.ThermalChanged therm; Power.PowerEvent.SleepTransition (Power.SleepTarget.SuspendS3, true)] do
    roundTrip "Power.PowerEvent" Power.PowerEventCodec.encode Power.PowerEventCodec.tryDecode r |> ignore

checkEnumBounds "Power.SleepTarget" Power.ControlRequestCodec.encode Power.ControlRequestCodec.tryDecode (Power.ControlRequest.SleepState Power.SleepTarget.IdleS0ix) 0 6
checkEnumBounds "Power.BatteryState" Power.ControlResponseCodec.encode Power.ControlResponseCodec.tryDecode (Power.ControlResponse.Battery bat) 1 5
checkEnumBounds "Power.ThermalTrip" Power.ControlResponseCodec.encode Power.ControlResponseCodec.tryDecode (Power.ControlResponse.Thermal therm) 2 4
checkEnumBounds "Power.PowerEventKind" Power.PowerEventCodec.encode Power.PowerEventCodec.tryDecode (Power.PowerEvent.Notify (Power.PowerEventKind.LidClosed, 0, 1)) 0 8
check "Power plane ABI separation" (Power.ControlRequestCodec.abi <> Power.PowerEventCodec.abi)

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
    { Peer = btPeer
      Kind = Bluetooth.DeviceKind.Audio; Rssi = -42s; Paired = true; Connected = true; BatteryPercent = 90uy }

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

printfn "ALL generic OS contracts verified: %d checks PASS (Input, Net+WiFi, Audio, Display, Power, Memory, Bluetooth)" checks
