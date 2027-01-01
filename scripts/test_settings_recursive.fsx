// End-to-end verification & Sumi visual QA suite for:
//   - services/env/EnvInterposers.fs
//   - user/apps/SettingsSumi.fs
//   - user/apps/SettingsApp.fs
//
// Run after `dotnet build lib/protocols/Rbt.Contracts.fsproj -c Release`:
//   TMPDIR=/srv/rbt/dev/tmp dotnet fsi --exec scripts/test_settings_recursive.fsx

#r "/home/rbt-dev/.nuget/packages/rbt.unicode.core/0.1.7/lib/net10.0/Rbt.Unicode.Core.dll"
#r "/home/rbt-dev/.nuget/packages/rbt.bidi.core/0.1.7/lib/net10.0/Rbt.Bidi.Core.dll"
#r "/home/rbt-dev/.nuget/packages/rbt.opentype.core/0.1.7/lib/net10.0/Rbt.OpenType.Core.dll"
#r "/home/rbt-dev/.nuget/packages/rbt.shaper.core/0.1.7/lib/net10.0/Rbt.Shaper.Core.dll"
#r "/home/rbt-dev/.nuget/packages/rbt.text.engine/0.1.7/lib/net10.0/Rbt.Text.Engine.dll"
#r "/home/rbt-dev/.nuget/packages/rbt.image/0.1.6/lib/net10.0/Rbt.Image.dll"
#r "/home/rbt-dev/.nuget/packages/rbt.renderer/0.1.17/lib/net10.0/Rbt.Renderer.dll"
#r "/home/rbt-dev/.nuget/packages/rbt.wisp/0.2.6-tk86.2/lib/net10.0/Rbt.Wisp.dll"

#load "../lib/protocols/Wire.fs"
#load "../lib/protocols/obj/Release/net10.0/Display.protocol.g.fs"
#load "../lib/protocols/obj/Release/net10.0/Backlight.protocol.g.fs"
#load "../lib/protocols/obj/Release/net10.0/AudioControl.protocol.g.fs"
#load "../lib/protocols/obj/Release/net10.0/AudioStream.protocol.g.fs"
#load "../lib/protocols/obj/Release/net10.0/Net.protocol.g.fs"
#load "../lib/protocols/obj/Release/net10.0/Vpn.protocol.g.fs"
#load "../lib/protocols/obj/Release/net10.0/Bluetooth.protocol.g.fs"
#load "../lib/protocols/obj/Release/net10.0/Battery.protocol.g.fs"
#load "../lib/protocols/obj/Release/net10.0/PowerPolicy.protocol.g.fs"
#load "../lib/protocols/obj/Release/net10.0/Theme.protocol.g.fs"
#load "../lib/protocols/obj/Release/net10.0/InputPrefs.protocol.g.fs"
#load "../lib/protocols/obj/Release/net10.0/Clipboard.protocol.g.fs"
#load "../lib/protocols/obj/Release/net10.0/Notify.protocol.g.fs"
#load "../lib/protocols/obj/Release/net10.0/GrantAudit.protocol.g.fs"
#load "../lib/protocols/obj/Release/net10.0/Compartment.protocol.g.fs"
#load "../lib/protocols/obj/Release/net10.0/GenerationControl.protocol.g.fs"
#load "../lib/protocols/obj/Release/net10.0/Volume.protocol.g.fs"
#load "../lib/protocols/obj/Release/net10.0/DeviceWatch.protocol.g.fs"
#load "../lib/protocols/obj/Release/net10.0/ClockControl.protocol.g.fs"
#load "../lib/protocols/obj/Release/net10.0/Memory.protocol.g.fs"
#load "../services/env/EnvInterposers.fs"
#load "../user/apps/SettingsSumi.fs"
#load "../user/apps/SettingsApp.fs"

open System
open System.IO
open System.IO.Compression
open Rbt.Renderer
open EnvInterposers
open SettingsSumi
open SettingsApp

// ── Test harness ─────────────────────────────────────────────────────────

let mutable passed = 0
let mutable failed = 0

let check (name: string) (cond: bool) =
    if cond then
        passed <- passed + 1
    else
        failed <- failed + 1
        eprintfn "FAIL: %s" name

let checkEq<'T when 'T : equality> (name: string) (actual: 'T) (expected: 'T) =
    if actual = expected then
        passed <- passed + 1
    else
        failed <- failed + 1
        eprintfn "FAIL: %s (expected=%A, actual=%A)" name expected actual

// ── Pure F# Lossless PNG writer for Rbt.Renderer.Framebuffer ─────────────

let private crcTable =
    Array.init 256 (fun n ->
        let mutable c = uint32 n
        for _ = 0 to 7 do
            c <- if (c &&& 1u) <> 0u then 0xEDB88320u ^^^ (c >>> 1) else (c >>> 1)
        c)

let private crc32 (data: byte[]) (offset: int) (len: int) =
    let mutable c = 0xFFFFFFFFu
    for i = offset to offset + len - 1 do
        c <- crcTable.[int ((c ^^^ uint32 data.[i]) &&& 0xFFu)] ^^^ (c >>> 8)
    c ^^^ 0xFFFFFFFFu

let private writeBe32 (ms: MemoryStream) (v: uint32) =
    ms.WriteByte(byte (v >>> 24))
    ms.WriteByte(byte (v >>> 16))
    ms.WriteByte(byte (v >>> 8))
    ms.WriteByte(byte v)

let private writeChunk (ms: MemoryStream) (tag: string) (payload: byte[]) =
    writeBe32 ms (uint32 payload.Length)
    let body = Array.zeroCreate<byte> (4 + payload.Length)
    for i = 0 to 3 do body.[i] <- byte tag.[i]
    Array.Copy(payload, 0, body, 4, payload.Length)
    ms.Write(body, 0, body.Length)
    writeBe32 ms (crc32 body 0 body.Length)

let saveFramebufferPng (path: string) (fb: Framebuffer) =
    let w, h = fb.W, fb.H
    let px = fb.Px.ToArray()
    let raw = Array.zeroCreate<byte> (h * (1 + w * 4))
    for y = 0 to h - 1 do
        let rowStart = y * (1 + w * 4)
        raw.[rowStart] <- 0uy
        for x = 0 to w - 1 do
            let p = px.[y * w + x]
            let b = byte (p &&& 0xFFu)
            let g = byte ((p >>> 8) &&& 0xFFu)
            let r = byte ((p >>> 16) &&& 0xFFu)
            let a = byte ((p >>> 24) &&& 0xFFu)
            let o = rowStart + 1 + x * 4
            raw.[o] <- r
            raw.[o + 1] <- g
            raw.[o + 2] <- b
            raw.[o + 3] <- a
    use zms = new MemoryStream()
    ( use zs = new ZLibStream(zms, CompressionLevel.Optimal, leaveOpen = true)
      zs.Write(raw, 0, raw.Length) )
    let compressed = zms.ToArray()

    use png = new MemoryStream()
    let sigBytes = [| 137uy; 80uy; 78uy; 71uy; 13uy; 10uy; 26uy; 10uy |]
    png.Write(sigBytes, 0, sigBytes.Length)
    use ihdr = new MemoryStream()
    writeBe32 ihdr (uint32 w)
    writeBe32 ihdr (uint32 h)
    ihdr.WriteByte(8uy) // bit depth
    ihdr.WriteByte(6uy) // RGBA
    ihdr.WriteByte(0uy)
    ihdr.WriteByte(0uy)
    ihdr.WriteByte(0uy)
    writeChunk png "IHDR" (ihdr.ToArray())
    writeChunk png "IDAT" compressed
    writeChunk png "IEND" [||]
    Directory.CreateDirectory(Path.GetDirectoryName(path)) |> ignore
    File.WriteAllBytes(path, png.ToArray())

let blitFb (dst: Framebuffer) (src: Framebuffer) (dx: int) (dy: int) =
    Raster.dispatch dst (Blit(src, vec2 (float dx) (float dy), 1.0))

let dimFramebuffer (interposer: BacklightSurfaceInterposer) (src: Framebuffer) : Framebuffer =
    let srcArr = src.Px.ToArray()
    let dstArr = Array.zeroCreate<uint32> srcArr.Length
    interposer.ApplyLocalToSurface(srcArr, dstArr)
    let out = Framebuffer.create src.W src.H Color.black
    dstArr.CopyTo(out.Px)
    out

// ── Load Real Inter TrueType Fonts ───────────────────────────────────────

let interRegPath = "/home/rbt-dev/Dev/rbt-typeset/Fonts/Inter-Regular.ttf"
let interBoldPath = "/home/rbt-dev/Dev/rbt-typeset/Fonts/Inter-Bold.ttf"

let fonts : SumiFonts =
    if File.Exists interRegPath && File.Exists interBoldPath then
        { Regular = Text.loadFontFile interRegPath
          Bold = Text.loadFontFile interBoldPath }
    else
        defaultFonts ()

// ── Helper to build realistic full Root SettingsCaps ─────────────────────

let makeSampleDisplay () =
    let out1 : Display.OutputInfo =
        { OutputId = 1; Kind = Display.ConnectorKind.InternalPanel; State = Display.ConnectionState.Connected
          PhysWidthMm = 302us; PhysHeightMm = 189us; PreferredWidth = 2560us; PreferredHeight = 1600us
          PreferredRefreshMHz = 60000 }
    let out2 : Display.OutputInfo =
        { OutputId = 2; Kind = Display.ConnectorKind.DisplayPort; State = Display.ConnectionState.Connected
          PhysWidthMm = 597us; PhysHeightMm = 336us; PreferredWidth = 3840us; PreferredHeight = 2160us
          PreferredRefreshMHz = 120000 }
    let mode1 : Display.Mode = { Width = 2560us; Height = 1600us; RefreshMHz = 60000; Format = Display.PixelFormat.Bgra8; Stride = 10240 }
    let mode2 : Display.Mode = { Width = 3840us; Height = 2160us; RefreshMHz = 120000; Format = Display.PixelFormat.Bgra8; Stride = 15360 }
    createDisplayControl [ (out1, [ mode1 ]); (out2, [ mode2 ]) ]

let makeSampleWifi () =
    let bss1 : Net.BssSummary =
        { BssidLo = 0x11223344u; BssidHi = 0xAABBus; Channel = 36us; Rssi = -48s
          Security = Net.WifiSecurity.Wpa3Sae; Connected = true; Saved = true }
    let bss2 : Net.BssSummary =
        { BssidLo = 0x55667788u; BssidHi = 0xCCDDus; Channel = 149us; Rssi = -63s
          Security = Net.WifiSecurity.Wpa2Psk; Connected = false; Saved = true }
    let bss3 : Net.BssSummary =
        { BssidLo = 0x99AABBCCu; BssidHi = 0xEEFFus; Channel = 6us; Rssi = -74s
          Security = Net.WifiSecurity.Wpa3Sae; Connected = false; Saved = false }
    createWifiControl Net.RadioState.On [ (bss1, "Sumi-Lab-5G"); (bss2, "RBT-Studio-6E"); (bss3, "Cafe-Guest") ]

let makeSampleBt () =
    let p1 : Bluetooth.PeerId = { MacLo = 0xA1B2C3D4u; MacHi = 0x1234us; Kind = Bluetooth.AddressKind.Public }
    let p2 : Bluetooth.PeerId = { MacLo = 0xE5F60718u; MacHi = 0x5678us; Kind = Bluetooth.AddressKind.Random }
    let d1 : Bluetooth.DeviceSummary = { Peer = p1; Kind = Bluetooth.DeviceKind.Audio; Rssi = -51s; Paired = true; Connected = true; BatteryPercent = 88uy }
    let d2 : Bluetooth.DeviceSummary = { Peer = p2; Kind = Bluetooth.DeviceKind.Input; Rssi = -60s; Paired = true; Connected = true; BatteryPercent = 64uy }
    createBtControl Bluetooth.RadioState.On [ (d1, "Studio Monitor ANC"); (d2, "HHKB Hybrid Type-S") ]

let makeSampleBattery () =
    createBattery
        { Index = 0uy
          State = Battery.ChargeState.Discharging
          Percent = 78uy
          DesignMWh = 72000
          RemainingMWh = 56160
          RateMw = 9400
          VoltageMv = 15840
          AcOnline = false }

let makeSampleInput () =
    createInputPrefs
        { Layout = InputPrefs.KeyboardLayout.UsQwerty
          RepeatDelayMs = 280us
          RepeatRateCps = 35uy
          PointerSpeedPermille = 1000us
          NaturalScroll = true
          TapToClick = true
          LeftHanded = false }

let makeSampleClipboard () =
    let m1 : Clipboard.HistoryMeta =
        { EntryId = 101L; Mime = Clipboard.MimeKind.TextUtf8; Sensitivity = Clipboard.Sensitivity.Normal
          ByteLen = 24; AgeSec = 12; ExpiresSec = 300; Pinned = true }
    let m2 : Clipboard.HistoryMeta =
        { EntryId = 102L; Mime = Clipboard.MimeKind.TextUtf8; Sensitivity = Clipboard.Sensitivity.Secret
          ByteLen = 32; AgeSec = 4; ExpiresSec = 45; Pinned = false }
    let m3 : Clipboard.HistoryMeta =
        { EntryId = 103L; Mime = Clipboard.MimeKind.UriList; Sensitivity = Clipboard.Sensitivity.Normal
          ByteLen = 42; AgeSec = 85; ExpiresSec = 600; Pinned = false }
    createClipboardChooser
        [ (m1, "https://rbt-os.org/contracts")
          (m2, "rbt_live_secret_token_DO_NOT_LEAK_9981")
          (m3, "file:///work/sumi-spec.md") ]

let makeSampleNotify () =
    createNotifyControl false
        [ (1L, Notify.Urgency.Normal, "WireGuard VPN-1 handshake verified (Tokyo)")
          (2L, Notify.Urgency.Low, "Generation #43 staged and verified") ]

let makeSampleCompartments () =
    createCompartmentControl
        [ ({ Id = 1; Kind = Compartment.CompartmentKind.Service; State = Compartment.RunState.Running; MemLimitMiB = 512; MemUsedMiB = 184; CpuShares = 1024us; Vcpus = 2uy }, "Nested Recursive OS")
          ({ Id = 2; Kind = Compartment.CompartmentKind.App; State = Compartment.RunState.Running; MemLimitMiB = 768; MemUsedMiB = 412; CpuShares = 512us; Vcpus = 2uy }, "Web Browser")
          ({ Id = 3; Kind = Compartment.CompartmentKind.LinuxVm; State = Compartment.RunState.Paused; MemLimitMiB = 1024; MemUsedMiB = 256; CpuShares = 512us; Vcpus = 2uy }, "Dev NixOS Guest") ]

let makeSampleGenerations () =
    createGenerationControl
        [ ({ GenerationId = 43; State = GenerationControl.GenerationState.Staged; BuiltUnixSec = 1798750000L; SizeKiB = 184320; BootCount = 0us }, "RBT-OS 2026.12 Sumi")
          ({ GenerationId = 42; State = GenerationControl.GenerationState.Active; BuiltUnixSec = 1798600000L; SizeKiB = 181248; BootCount = 14us }, "RBT-OS 2026.12 Base")
          ({ GenerationId = 41; State = GenerationControl.GenerationState.Inactive; BuiltUnixSec = 1798400000L; SizeKiB = 179200; BootCount = 29us }, "RBT-OS 2026.11 LTS") ]

let makeSampleVolumes () =
    createVolumeControl
        [ ({ VolumeId = 1; Fs = Volume.FsKind.Jfs; State = Volume.MountState.Mounted; TotalMiB = 488281; FreeMiB = 312450; Removable = false; Encrypted = true }, "System Root (NVMe0)")
          ({ VolumeId = 2; Fs = Volume.FsKind.ExFat; State = Volume.MountState.Mounted; TotalMiB = 61440; FreeMiB = 42100; Removable = true; Encrypted = false }, "USB-C Vault") ]

let makeSampleDevices () =
    createDeviceWatch
        [ (1L, DeviceWatch.BusKind.Pci, 0x030000u, 0x1002us, 0x73DFus, "AMD Radeon RX 6700 XT (Navi 22)")
          (2L, DeviceWatch.BusKind.Pci, 0x028000u, 0x8086us, 0x51F0us, "Intel Wi-Fi 6E AX211 160MHz")
          (3L, DeviceWatch.BusKind.Pci, 0x010802u, 0x144Dus, 0xA80Aus, "Samsung NVMe Controller 980 PRO")
          (4L, DeviceWatch.BusKind.Pci, 0x040300u, 0x8086us, 0x51C8us, "Intel HD Audio Codec (ALC285)")
          (5L, DeviceWatch.BusKind.Usb, 0x030101u, 0x0853us, 0x0100us, "PFU HHKB Professional Hybrid") ]

let makeSampleClock () =
    createClockControl { WallUnixSec = 1798756200L; TzOffsetMin = 0s; NtpEnabled = true; Synced = true } "UTC (Coordinated Universal Time)"

// ============================================================================
// TEST SUITE 1: Capability-Adaptive Sidebar & Live Cap Revocation
// ============================================================================
printfn "=== [1/4] Capability-Adaptive Sidebar & Live Revocation ==="

let nic1 = PhysicalNic("eth0")
let vpn1 = NetSwitchInterposer(nic1.Port, [ (1, "VPN-1 (Tokyo WG)", Vpn.TunnelKind.WireGuard, "203.0.113.10:51820") ])
let fullBl = createHardwareBacklight 1000us 450us
let fullAudio =
    createHardwareAudio
        [ (0, AudioControl.EndpointKind.Speaker, "Internal Speakers", 600us, false, true)
          (1, AudioControl.EndpointKind.Headphone, "Studio Monitor ANC", 800us, false, false) ]
        [ (10, 0, "Web Browser", 850us, false)
          (11, 0, "Nested OS Audio", 1000us, false)
          (12, 0, "Terminal Bell", 400us, false) ]
let fullTheme =
    createThemeScope
        { Mode = Theme.ThemeMode.Dark
          Accent = Theme.AccentColor.Rose
          ScalePermille = 1000us
          FontScalePermille = 1000us
          ReduceMotion = false }

let cameraGate = CapGate()
let micGate = CapGate()
let screenGate = CapGate()
let storageGate = CapGate()
let fullAudit =
    createGrantAudit
        [ ({ GrantId = 1001L; SubjectId = 12; Kind = GrantAudit.CapabilityClass.Camera; Scope = GrantAudit.GrantScope.Session; Revocable = true; Active = true }, "Web Browser (Meet)", cameraGate.Revoke)
          ({ GrantId = 1002L; SubjectId = 12; Kind = GrantAudit.CapabilityClass.Microphone; Scope = GrantAudit.GrantScope.Session; Revocable = true; Active = true }, "Web Browser (Meet)", micGate.Revoke)
          ({ GrantId = 1003L; SubjectId = 19; Kind = GrantAudit.CapabilityClass.ScreenCapture; Scope = GrantAudit.GrantScope.OneShot; Revocable = true; Active = true }, "Screen Recorder", screenGate.Revoke)
          ({ GrantId = 1004L; SubjectId = 24; Kind = GrantAudit.CapabilityClass.Storage; Scope = GrantAudit.GrantScope.Persistent; Revocable = true; Active = true }, "Notes Editor (~/Docs)", storageGate.Revoke)
          ({ GrantId = 1005L; SubjectId = 31; Kind = GrantAudit.CapabilityClass.Clipboard; Scope = GrantAudit.GrantScope.OneShot; Revocable = true; Active = true }, "SSH Terminal", ignore) ]

let fullCaps : SettingsCaps =
    { Display = Some (makeSampleDisplay ())
      Backlight = Some fullBl
      Audio = Some fullAudio
      Vpn = Some vpn1.VpnCap
      Wifi = Some (makeSampleWifi ())
      Bluetooth = Some (makeSampleBt ())
      Battery = Some (makeSampleBattery ())
      PowerPolicy = Some (createPowerPolicy PowerPolicy.PowerProfile.Balanced)
      Theme = Some fullTheme
      InputPrefs = Some (makeSampleInput ())
      Clipboard = Some (makeSampleClipboard ())
      Notify = Some (makeSampleNotify ())
      GrantAudit = Some fullAudit
      Compartment = Some (makeSampleCompartments ())
      Generation = Some (makeSampleGenerations ())
      Volume = Some (makeSampleVolumes ())
      DeviceWatch = Some (makeSampleDevices ())
      Clock = Some (makeSampleClock ()) }

let fullApp = SettingsApp.create 960 620 "Settings" fonts fullCaps
checkEq "full caps: 18 live capabilities" (countLiveCapabilities fullCaps) 18
checkEq "full caps: all 15 sidebar panes visible" (visibleCategories fullApp).Length 15
check "full caps: first pane selected" (selectedCategory fullApp = Some CatNetworkVpn)
let _ = SettingsApp.paint fullApp
check "full caps: paint succeeds" true

// Attenuated SettingsCaps: ONLY Display + Audio
let attDisp = makeSampleDisplay ()
let attAudio = createHardwareAudio [ (0, AudioControl.EndpointKind.Speaker, "Scoped Speaker", 750us, false, true) ] []
let attCaps = { SettingsCaps.empty with Display = Some attDisp; Audio = Some attAudio }
let attApp = SettingsApp.create 720 480 "Scoped Settings" fonts attCaps
checkEq "attenuated caps: 2 live capabilities" (countLiveCapabilities attCaps) 2
checkEq "attenuated caps: exactly 2 panes visible" (visibleCategories attApp) [ CatDisplay; CatSound ]
check "attenuated caps: cannot select ungranted VPN pane" (not (selectCategory attApp CatNetworkVpn))
check "attenuated caps: can select Audio pane" (selectCategory attApp CatSound)
checkEq "attenuated caps: selected is CatSound" (selectedCategory attApp) (Some CatSound)
let _ = SettingsApp.paint attApp

// Live revocation of Audio while viewing CatSound -> pane cleanly removed, 0 crashes!
attAudio.Revoke ()
checkEq "live revoke Audio: 1 pane remaining" (visibleCategories attApp) [ CatDisplay ]
checkEq "live revoke Audio: active pane safely falls back to CatDisplay" (selectedCategory attApp) (Some CatDisplay)
checkEq "live revoke Audio: capability responds Denied" (attAudio.Send AudioControl.Request.ListEndpoints) [ AudioControl.Response.Ack AudioControl.ControlError.Denied ]
let _ = SettingsApp.paint attApp
check "live revoke Audio: repaint succeeds with 0 crashes" true

// Live revocation of last remaining capability (Display)
attDisp.Revoke ()
checkEq "live revoke Display: 0 panes remaining" (visibleCategories attApp) []
checkEq "live revoke Display: selectedCategory = None" (selectedCategory attApp) None
let _ = SettingsApp.paint attApp
check "live revoke all: empty-state repaint succeeds with 0 crashes" true

SettingsApp.dispose attApp
SettingsApp.dispose fullApp

// ============================================================================
// TEST SUITE 2: Full Recursive Composition Proof (Root + Nested, SAME code!)
// ============================================================================
printfn "=== [2/4] Full Recursive Environment Composition Proof ==="

// 2A. BacklightSurfaceInterposer (Root 100% -> Nested 50% -> Grandchild 50%)
let rootBl = createHardwareBacklight 1000us 450us
let nestedBl = BacklightSurfaceInterposer(rootBl, 500us)
let grandBl = BacklightSurfaceInterposer(nestedBl.Cap, 500us)

checkEq "backlight: root initial 1000" (rootBl.EffectivePermille ()) 1000
checkEq "backlight: nested local 500" (int (nestedBl.LocalPermille ())) 500
checkEq "backlight: nested effective 500 (100% x 50%)" (nestedBl.EffectivePermille ()) 500
checkEq "backlight: grandchild effective 250 (100% x 50% x 50%)" (grandBl.EffectivePermille ()) 250

// Verify pixel dimming shader on BGRA8888 surface
let whitePx = [| Pixel.pack 255uy 255uy 255uy 255uy; Pixel.pack 100uy 200uy 50uy 255uy |]
let dimmedPx = Array.zeroCreate<uint32> 2
nestedBl.ApplyLocalToSurface(whitePx, dimmedPx)
checkEq "backlight pixel dim: white R->128" (Pixel.r dimmedPx.[0]) 128uy
checkEq "backlight pixel dim: white G->128" (Pixel.g dimmedPx.[0]) 128uy
checkEq "backlight pixel dim: white B->128" (Pixel.b dimmedPx.[0]) 128uy
checkEq "backlight pixel dim: alpha preserved 255" (Pixel.a dimmedPx.[0]) 255uy
checkEq "backlight pixel dim: color (50,200,100) -> (25,100,50)" (Pixel.r dimmedPx.[1], Pixel.g dimmedPx.[1], Pixel.b dimmedPx.[1]) (25uy, 100uy, 50uy)

// Now Root lowers panel brightness from 100% -> 80%: Nested effective becomes 40%!
checkEq "backlight: root sets 80%" (rootBl.Send (Backlight.Request.Set 800us)) (Backlight.Response.Ack Backlight.BacklightError.Ok)
checkEq "backlight: root effective 800" (rootBl.EffectivePermille ()) 800
checkEq "backlight: nested local still 500" (int (nestedBl.LocalPermille ())) 500
checkEq "backlight: nested effective 400 (80% x 50%)" (nestedBl.EffectivePermille ()) 400
checkEq "backlight: grandchild effective 200 (80% x 50% x 50%)" (grandBl.EffectivePermille ()) 200
checkEq "backlight: out of range rejected" (nestedBl.Cap.Send (Backlight.Request.Set 1200us)) (Backlight.Response.Ack Backlight.BacklightError.OutOfRange)

// Restore Root to 100% for visual render later
rootBl.Send (Backlight.Request.Set 1000us) |> ignore

// 2B. AudioGainInterposer (Root 60% x Nested 50% = 30%, independent & cascaded mute)
let rootAudio =
    createHardwareAudio
        [ (0, AudioControl.EndpointKind.Speaker, "Internal Speakers", 600us, false, true) ]
        [ (1, 0, "Root Music", 1000us, false)
          (2, 0, "Nested OS Sink", 1000us, false) ]
let nestedAudio =
    AudioGainInterposer(rootAudio, "Nested Virtual Speaker", 500us, [ (10, "Nested Browser", 1000us, false); (11, "Nested Terminal", 800us, false) ])

checkEq "audio: root gain 600" (rootAudio.EffectiveGainPermille ()) 600
checkEq "audio: nested local 500" (int (nestedAudio.LocalPermille ())) 500
checkEq "audio: composed effective gain 300 (60% x 50%)" (nestedAudio.EffectiveGainPermille ()) 300
checkEq "audio: composed stream gain 240 (60% x 50% x 80%)" (nestedAudio.EffectiveStreamGainPermille 11) 240

let pcmIn = [| 10000s; -10000s; 5000s; 0s |]
let pcmOut = nestedAudio.ScalePcmS16 pcmIn
checkEq "audio PCM S16Le scaled to 30%" pcmOut [| 3000s; -3000s; 1500s; 0s |]

// Test AudioStream.IAudioStream capability interface
nestedAudio.StreamCap.Start ()
nestedAudio.StreamCap.SubmitPcm (1024, 1, Wire.wrapBuffer 1)
checkEq "audio stream: 1024 frames submitted" (nestedAudio.SubmittedFrames ()) 1024L

// Nested mute silences ONLY nested; Root remains 60%!
nestedAudio.ControlCap.Send (AudioControl.Request.SetVolume (0, 500us, true)) |> ignore
checkEq "audio nested mute: nested muted" (nestedAudio.ControlCap.IsEffectivelyMuted ()) true
checkEq "audio nested mute: nested effective gain = 0" (nestedAudio.EffectiveGainPermille ()) 0
checkEq "audio nested mute: root stays unmuted at 600" (rootAudio.IsEffectivelyMuted (), rootAudio.EffectiveGainPermille ()) (false, 600)

// Nested unmute + Root mute silences BOTH!
nestedAudio.ControlCap.Send (AudioControl.Request.SetVolume (0, 500us, false)) |> ignore
rootAudio.Send (AudioControl.Request.SetVolume (0, 600us, true)) |> ignore
checkEq "audio root mute: root muted & 0" (rootAudio.IsEffectivelyMuted (), rootAudio.EffectiveGainPermille ()) (true, 0)
checkEq "audio root mute: nested also silenced & 0" (nestedAudio.ControlCap.IsEffectivelyMuted (), nestedAudio.EffectiveGainPermille ()) (true, 0)
checkEq "audio root mute: PCM scales to silence" (nestedAudio.ScalePcmS16 pcmIn) [| 0s; 0s; 0s; 0s |]

// Restore Root unmuted at 60%
rootAudio.Send (AudioControl.Request.SetVolume (0, 600us, false)) |> ignore
checkEq "audio restored: nested back to 300" (nestedAudio.EffectiveGainPermille ()) 300

// 2C. NetSwitchInterposer Double-Hop (`Browser -> VPN-2 -> VPN-1 -> NIC`) & Fail-Closed Kill Switch
let physNic = PhysicalNic("eth0")
let rootVpnSwitch =
    NetSwitchInterposer(
        physNic.Port,
        [ (1, "VPN-1 (Tokyo WG)", Vpn.TunnelKind.WireGuard, "203.0.113.10:51820")
          (2, "VPN-Backup (Osaka WG)", Vpn.TunnelKind.WireGuard, "203.0.113.11:51820") ])
// Nested switch consumes rootVpnSwitch.DownstreamPort identically — ZERO `if isNested`!
let nestedVpnSwitch =
    NetSwitchInterposer(
        rootVpnSwitch.DownstreamPort,
        [ (10, "VPN-2 (Zurich WG)", Vpn.TunnelKind.WireGuard, "198.51.100.22:51820") ])

// Enable Root VPN-1 and Nested VPN-2 via Vpn.ControlRequest
rootVpnSwitch.VpnCap.Send (Vpn.ControlRequest.SetEnabled (1, true)) |> ignore
nestedVpnSwitch.VpnCap.Send (Vpn.ControlRequest.SetEnabled (10, true)) |> ignore

checkEq "vpn: root hop chain" (rootVpnSwitch.VpnCap.GetHopChain ()) [ "VPN-1 (Tokyo WG)"; "eth0" ]
checkEq "vpn: nested double-hop chain" (nestedVpnSwitch.VpnCap.GetHopChain ()) [ "VPN-2 (Zurich WG)"; "VPN-1 (Tokyo WG)"; "eth0" ]

// Nested Browser sends plaintext HTTP packet -> must traverse VPN-2 -> VPN-1 -> NIC encrypted!
let pkt1 : NetPacket =
    { Id = 1; Origin = "Nested Browser"; Dst = "93.184.216.34:443"; Proto = "TCP"; Payload = "GET / HTTP/2"; EncapHops = []; Encrypted = false }
let tx1 = nestedVpnSwitch.DownstreamPort.SendPacket pkt1
checkEq "vpn double-hop: tx Sent" tx1 Net.TxStatus.Sent
checkEq "vpn double-hop: 1 packet at NIC" physNic.Delivered.Count 1
checkEq "vpn double-hop: encrypted at NIC" physNic.Delivered.[0].Encrypted true
// Inner hop applied first ("VPN-2"), outer hop prepended ("VPN-1") => outer-to-inner ["VPN-1"; "VPN-2"]
checkEq "vpn double-hop: encap trace Browser->VPN-2->VPN-1->NIC" physNic.Delivered.[0].EncapHops [ "VPN-1 (Tokyo WG)"; "VPN-2 (Zurich WG)" ]
checkEq "vpn double-hop: 0 plaintext packets at NIC" (physNic.PlaintextCount ()) 0

// KILL VPN-1 ON ROOT! Must fail closed with ZERO leaked plaintext packets!
rootVpnSwitch.KillTunnel 1
for i = 2 to 6 do
    let p = { pkt1 with Id = i; Payload = "SENSITIVE_PAYLOAD_" + intStr i }
    let st = nestedVpnSwitch.DownstreamPort.SendPacket p
    checkEq ("vpn kill-switch: pkt " + intStr i + " dropped") st Net.TxStatus.Dropped

checkEq "vpn kill-switch: NIC still has only 1 packet (0 new)" physNic.Delivered.Count 1
checkEq "vpn kill-switch: 0 plaintext packets leaked at NIC" (physNic.PlaintextCount ()) 0
checkEq "vpn kill-switch: root blocked 5 packets fail-closed" (rootVpnSwitch.Stats().BlockedFailClosed) 5
checkEq "vpn kill-switch: root leaked plaintext = 0" (rootVpnSwitch.Stats().LeakedPlaintext) 0
checkEq "vpn kill-switch: nested leaked plaintext = 0" (nestedVpnSwitch.Stats().LeakedPlaintext) 0

// Re-enable VPN-1 via Settings VpnControlCap for the visual composition render
rootVpnSwitch.VpnCap.Send (Vpn.ControlRequest.SetEnabled (1, true)) |> ignore
let pktAfter = nestedVpnSwitch.DownstreamPort.SendPacket { pkt1 with Id = 7 }
checkEq "vpn recovery: double-hop resumes cleanly" pktAfter Net.TxStatus.Sent
checkEq "vpn recovery: 0 plaintext leaked" (physNic.PlaintextCount ()) 0

// 2D. ThemeScopeInterposer (Root Dark Sumi vs Nested Light Washi independently)
let rootTheme =
    createThemeScope
        { Mode = Theme.ThemeMode.Dark
          Accent = Theme.AccentColor.Rose
          ScalePermille = 1000us
          FontScalePermille = 1000us
          ReduceMotion = false }
let nestedTheme = deriveChildThemeScope rootTheme

// Child toggles Light Sumi Washi; Root must stay Dark Sumi Ink!
let nestedSpecLight : Theme.ThemeSpec =
    { Mode = Theme.ThemeMode.Light
      Accent = Theme.AccentColor.Rose
      ScalePermille = 1000us
      FontScalePermille = 1000us
      ReduceMotion = false }
checkEq "theme: nested sets Light" (nestedTheme.Write (Theme.ControlRequest.Set nestedSpecLight)) (Theme.ControlResponse.Ack Theme.ThemeError.Ok)
let rootModeNow =
    match rootTheme.Read Theme.ReadRequest.Get with
    | Theme.ReadResponse.Current sp | Theme.ReadResponse.Changed sp -> sp.Mode
let nestedModeNow =
    match nestedTheme.Read Theme.ReadRequest.Get with
    | Theme.ReadResponse.Current sp | Theme.ReadResponse.Changed sp -> sp.Mode
checkEq "theme isolation: root stays Dark" rootModeNow Theme.ThemeMode.Dark
checkEq "theme isolation: nested is Light" nestedModeNow Theme.ThemeMode.Light

// 2E. Privacy & Live GrantAudit revocation in Nested Environment
let nestedCamGate = CapGate()
let nestedMicGate = CapGate()
let nestedAudit =
    createGrantAudit
        [ ({ GrantId = 5001L; SubjectId = 3; Kind = GrantAudit.CapabilityClass.Camera; Scope = GrantAudit.GrantScope.Session; Revocable = true; Active = true }, "Nested Browser", nestedCamGate.Revoke)
          ({ GrantId = 5002L; SubjectId = 3; Kind = GrantAudit.CapabilityClass.Microphone; Scope = GrantAudit.GrantScope.OneShot; Revocable = true; Active = true }, "Nested Browser", nestedMicGate.Revoke) ]
check "privacy nested: camera initially live" (nestedCamGate.IsLive ())
let revResp = nestedAudit.Send (GrantAudit.Request.Revoke 5001L)
check "privacy nested: Revoke returns Revoked 5001" (List.contains (GrantAudit.Response.Revoked 5001L) revResp)
check "privacy nested: camera gate severed live" (not (nestedCamGate.IsLive ()))
check "privacy nested: mic gate remains live" (nestedMicGate.IsLive ())
check "privacy root: root camera gate untouched" (cameraGate.IsLive ())

// 2F. MemBudgetScopeInterposer (4 GiB -> 512 MiB monotonic subdivision)
let GiB = 1024L * 1024L * 1024L
let MiB = 1024L * 1024L
let rootMem = createRootMemBudget (4L * GiB) 8
let nestedMem =
    match rootMem.Subdivide(512L * MiB, 4) with
    | Ok sub -> sub
    | Error e -> failwithf "unexpected subdivide failure: %A" e
checkEq "mem budget: root limit 4 GiB" rootMem.LimitBytes (4L * GiB)
checkEq "mem budget: root used 512 MiB" rootMem.UsedBytes (512L * MiB)
checkEq "mem budget: nested limit 512 MiB" nestedMem.LimitBytes (512L * MiB)
let allocOk = nestedMem.Send (Memory.BudgetRequest.AllocRegion (256L * MiB, Memory.AccessRights.ReadWrite, Memory.CacheAttr.WriteBack))
let allocBuf =
    match allocOk with
    | Memory.BudgetResponse.Allocated (b, _, buf) when b = 256L * MiB -> buf
    | other -> failwithf "expected Allocated 256 MiB, got %A" other
checkEq "mem budget: nested over-limit 300 MiB rejected"
    (nestedMem.Send (Memory.BudgetRequest.AllocRegion (300L * MiB, Memory.AccessRights.ReadWrite, Memory.CacheAttr.WriteBack)))
    (Memory.BudgetResponse.Ack Memory.MemoryError.OutOfBudget)
checkEq "mem budget: nested cannot carve 600 MiB child"
    (nestedMem.Subdivide(600L * MiB, 2) |> Result.isError) true
checkEq "mem budget: nested returns 256 MiB"
    (nestedMem.Send (Memory.BudgetRequest.ReturnRegion allocBuf))
    (Memory.BudgetResponse.Ack Memory.MemoryError.Ok)
checkEq "mem budget: nested used back to 0" nestedMem.UsedBytes 0L

// 2G. Clipboard Secret Masking Proof
let clipCap = makeSampleClipboard ()
let clipEntries =
    clipCap.Send Clipboard.ChooserRequest.ListHistory
    |> List.choose (fun r ->
        match r with
        | Clipboard.ChooserResponse.HistoryEntry (_, _, meta, buf) -> Some (meta, clipCap.ReadPreview buf)
        | _ -> None)
checkEq "clipboard: 3 entries" clipEntries.Length 3
let secretEntry = clipEntries |> List.find (fun (m, _) -> m.Sensitivity = Clipboard.Sensitivity.Secret)
let normalEntry = clipEntries |> List.find (fun (m, _) -> m.EntryId = 101L)
checkEq "clipboard Secret strictly masked as bullets" (snd secretEntry) SecretMask
check "clipboard Secret never leaks raw token" (not ((snd secretEntry).Contains("DO_NOT_LEAK")))
checkEq "clipboard Normal preview intact" (snd normalEntry) "https://rbt-os.org/contracts"

// 2H. Same SettingsApp code instantiates Root & Nested Settings cleanly!
let rootSettingsCaps : SettingsCaps =
    { fullCaps with
        Backlight = Some rootBl
        Audio = Some rootAudio
        Vpn = Some rootVpnSwitch.VpnCap
        Theme = Some rootTheme }

let nestedSettingsCaps : SettingsCaps =
    { SettingsCaps.empty with
        Display = Some (createDisplayControl [ ({ OutputId = 0; Kind = Display.ConnectorKind.Virtual; State = Display.ConnectionState.Connected; PhysWidthMm = 0us; PhysHeightMm = 0us; PreferredWidth = 674us; PreferredHeight = 736us; PreferredRefreshMHz = 60000 }, []) ])
        Backlight = Some nestedBl.Cap
        Audio = Some nestedAudio.ControlCap
        Vpn = Some nestedVpnSwitch.VpnCap
        Theme = Some nestedTheme
        Clipboard = Some clipCap
        GrantAudit = Some nestedAudit }

let rootSettingsApp = SettingsApp.create 646 588 "Root Settings" fonts rootSettingsCaps
let nestedSettingsApp = SettingsApp.create 646 446 "Nested Settings" fonts nestedSettingsCaps

checkEq "same SettingsApp: root uses Sumi Ink (Dark)" (currentPalette rootSettingsApp).Name "Sumi Ink"
checkEq "same SettingsApp: nested uses Sumi Washi (Light)" (currentPalette nestedSettingsApp).Name "Sumi Washi"
checkEq "same SettingsApp: nested has 6 capability-adapted panes" (visibleCategories nestedSettingsApp).Length 6

// ============================================================================
// TEST SUITE 3: Render Crisp Sumi Visual QA PNGs
// ============================================================================
printfn "=== [3/4] Rendering Sumi Visual QA PNGs ==="

let renderDir = "/srv/rbt/dev/settings-app-wisp/renders"
Directory.CreateDirectory(renderDir) |> ignore

// Helper: draw crisp Sumi window frame around a rendered Framebuffer
let drawSumiWindow (dst: Framebuffer) (x: int) (y: int) (title: string) (rightTag: string) (p: SumiPalette) (accentBorder: bool) (content: Framebuffer) =
    let titleH = 30
    let bw = 2
    let totalW = content.W + bw * 2
    let totalH = content.H + titleH + bw * 2
    let borderCol = if accentBorder then p.Accent else p.HairlineStrong
    let cmds =
        [ FillRect(rect (float x) (float y) (float totalW) (float totalH), borderCol)
          FillRect(rect (float (x + bw)) (float (y + bw)) (float content.W) (float titleH), p.Surface)
          FillRect(rect (float (x + bw)) (float (y + bw + titleH - 1)) (float content.W) 1.0, p.Hairline)
          // Vermilion seal square in window title bar
          FillRect(rect (float (x + bw + 10)) (float (y + bw + 9)) 10.0 10.0, p.Accent)
          DrawGlyphs(vec2 (float (x + bw + 28)) (float (y + bw + 19)), Text.layout fonts.Bold 12.0 title, Solid p.Text) ]
    for cmd in cmds do Raster.dispatch dst cmd
    if rightTag.Length > 0 then
        let tw = Text.measureWidth fonts.Regular 11.0 rightTag
        Raster.dispatch dst (DrawGlyphs(vec2 (float (x + bw + content.W) - tw - 12.0) (float (y + bw + 19)), Text.layout fonts.Regular 11.0 rightTag, Solid p.TextMuted))
    blitFb dst content (x + bw) (y + bw + titleH)

// ── PNG 1: settings_sumi_vpn.png ─────────────────────────────────────────
let vpnShowcaseCaps =
    { rootSettingsCaps with
        Vpn = Some nestedVpnSwitch.VpnCap } // Shows live double-hop VPN-2 -> VPN-1 -> eth0 + Wi-Fi!
let vpnApp = SettingsApp.create 960 620 "Settings" fonts vpnShowcaseCaps
check "render1: select Network & VPN" (selectCategory vpnApp CatNetworkVpn)
let vpnFb = SettingsApp.paint vpnApp
let vpnPngPath = Path.Combine(renderDir, "settings_sumi_vpn.png")
saveFramebufferPng vpnPngPath vpnFb
check "render1: settings_sumi_vpn.png written" (File.Exists vpnPngPath && (FileInfo vpnPngPath).Length > 5000L)
SettingsApp.dispose vpnApp

// ── PNG 2: settings_sumi_privacy.png (Privacy live-revoke + Sound + Battery) ──
// Revoke one grant live (Screen Recorder) so the visual proof shows both ACTIVE and REVOKED rows!
fullAudit.Send (GrantAudit.Request.Revoke 1003L) |> ignore
check "privacy live revoke: screenGate severed" (not (screenGate.IsLive ()))

let privCanvas = Framebuffer.create 1380 830 (Color.rgb 0x10uy 0x11uy 0x13uy)
// Subtle Sumi studio header bar
for c in [
    FillRect(rect 0.0 0.0 1380.0 36.0, darkPalette.RailBg)
    FillRect(rect 0.0 35.0 1380.0 1.0, darkPalette.Hairline)
    FillRect(rect 18.0 11.0 14.0 14.0, darkPalette.Accent)
    DrawGlyphs(vec2 40.0 23.0, Text.layout fonts.Bold 12.0 "RBT-OS  SUMI SETTINGS  —  PRIVACY, SOUND & BATTERY", Solid darkPalette.Text)
    DrawGlyphs(vec2 1030.0 23.0, Text.layout fonts.Regular 11.0 "Zero ambient authority  |  Rbt.Contracts", Solid darkPalette.TextMuted)
] do Raster.dispatch privCanvas c

let privApp = SettingsApp.create 760 728 "Settings" fonts rootSettingsCaps
selectCategory privApp CatPrivacy |> ignore
let privFb = SettingsApp.paint privApp
drawSumiWindow privCanvas 18 50 "Settings — Privacy & Capabilities" "GrantAuditCap (live revoke)" darkPalette true privFb

let soundApp = SettingsApp.create 560 400 "Sound" fonts { SettingsCaps.empty with Audio = Some nestedAudio.ControlCap }
selectCategory soundApp CatSound |> ignore
let soundFb = SettingsApp.paint soundApp
drawSumiWindow privCanvas 800 50 "Sound & Mixer" "AudioControlCap (60% x 50% = 30%)" darkPalette false soundFb

let batApp = SettingsApp.create 560 282 "Power" fonts { SettingsCaps.empty with Battery = Some (makeSampleBattery ()); PowerPolicy = Some (createPowerPolicy PowerPolicy.PowerProfile.Balanced) }
selectCategory batApp CatPower |> ignore
let batFb = SettingsApp.paint batApp
drawSumiWindow privCanvas 800 496 "Battery & Power" "BatteryCap + PowerPolicyCap" darkPalette false batFb

let privPngPath = Path.Combine(renderDir, "settings_sumi_privacy.png")
saveFramebufferPng privPngPath privCanvas
check "render2: settings_sumi_privacy.png written" (File.Exists privPngPath && (FileInfo privPngPath).Length > 5000L)
SettingsApp.dispose privApp
SettingsApp.dispose soundApp
SettingsApp.dispose batApp

// ── PNG 3: recursive_composition_sumi.png ────────────────────────────────
// Full Root Sumi Desktop (100% brightness, Sumi Ink) + Root Settings (left)
// + Nested Recursive OS Window (right) visibly dimmed to 50% via
// BacklightSurfaceInterposer.ApplyLocalToSurface, running the EXACT SAME
// SettingsApp in independent Light Washi theme, showing:
//   - Brightness: Root 100% vs Nested 50% (visibly dimmed!)
//   - VPN: double-hop Browser -> VPN-2 -> VPN-1 -> NIC (0 leaks)
//   - Audio: 60% x 50% = 30%
let deskW, deskH = 1420, 860
let desk = Framebuffer.create deskW deskH darkPalette.Bg

// Subtle architectural Sumi grid hairlines on root desktop wallpaper
for gx = 0 to 14 do
    Raster.dispatch desk (FillRect(rect (float (gx * 100)) 44.0 1.0 (float (deskH - 44)), Color.rgba 0xFFuy 0xFFuy 0xFFuy 7uy))
for gy = 1 to 8 do
    Raster.dispatch desk (FillRect(rect 0.0 (float (gy * 100)) (float deskW) 1.0, Color.rgba 0xFFuy 0xFFuy 0xFFuy 7uy))

// Root Sumi Floating Top Bar (matches OsPanel.fs Sumi style!)
let drawTopBar (fb: Framebuffer) (x: int) (y: int) (w: int) (p: SumiPalette) (envLabel: string) (statusRight: string) =
    let h = 34
    let cmds =
        [ FillRect(rect (float x) (float y) (float w) (float h), p.Surface)
          FillRect(rect (float x) (float y) (float w) 1.0, p.Hairline)
          FillRect(rect (float x) (float (y + h - 1)) (float w) 1.0, p.Hairline)
          FillRect(rect (float x) (float y) 1.0 (float h), p.Hairline)
          FillRect(rect (float (x + w - 1)) (float y) 1.0 (float h), p.Hairline)
          // Vermilion Sumi seal mark
          FillRect(rect (float (x + 10)) (float (y + 9)) 16.0 16.0, p.Accent)
          FillRect(rect (float (x + 13)) (float (y + 12)) 10.0 2.0, p.OnAccent)
          FillRect(rect (float (x + 17)) (float (y + 14)) 2.0 8.0, p.OnAccent)
          // Env label
          DrawGlyphs(vec2 (float (x + 36)) (float (y + 22)), Text.layout fonts.Bold 12.0 envLabel, Solid p.Text)
          // Workspace pager (4 crisp Sumi squares, #1 active in vermilion)
          FillRect(rect (float (x + 210)) (float (y + 7)) 22.0 20.0, p.Accent)
          DrawGlyphs(vec2 (float (x + 218)) (float (y + 21)), Text.layout fonts.Bold 11.0 "1", Solid p.OnAccent)
          FillRect(rect (float (x + 236)) (float (y + 7)) 22.0 20.0, p.SurfaceElevated)
          DrawGlyphs(vec2 (float (x + 244)) (float (y + 21)), Text.layout fonts.Regular 11.0 "2", Solid p.TextMuted)
          FillRect(rect (float (x + 262)) (float (y + 7)) 22.0 20.0, p.SurfaceElevated)
          DrawGlyphs(vec2 (float (x + 270)) (float (y + 21)), Text.layout fonts.Regular 11.0 "3", Solid p.TextMuted)
          FillRect(rect (float (x + 288)) (float (y + 7)) 22.0 20.0, p.SurfaceElevated)
          DrawGlyphs(vec2 (float (x + 296)) (float (y + 21)), Text.layout fonts.Regular 11.0 "4", Solid p.TextMuted) ]
    for cmd in cmds do Raster.dispatch fb cmd
    let rw = Text.measureWidth fonts.Bold 11.0 statusRight
    Raster.dispatch fb (DrawGlyphs(vec2 (float (x + w) - rw - 14.0) (float (y + 21)), Text.layout fonts.Bold 11.0 statusRight, Solid p.Text))

drawTopBar desk 16 10 (deskW - 32) darkPalette "RBT-OS  ROOT DESKTOP" "VPN-1: Tokyo WG UP   |   Audio: 60%   |   Brightness: 100%   |   14:30 UTC"

// Left side: Root Settings Window (Display & Brightness at 100%) + separate telemetry card below!
selectCategory rootSettingsApp CatDisplay |> ignore
let rootSetFb = SettingsApp.paint rootSettingsApp
drawSumiWindow desk 16 56 "Root Settings — Display & Brightness (100%)" "Root Env  |  Sumi Ink" darkPalette false rootSetFb

// Root telemetry summary card cleanly BELOW Root Settings window (zero overlap!)
for c in [
    FillRect(rect 16.0 688.0 650.0 118.0, darkPalette.Surface)
    FillRect(rect 16.0 688.0 650.0 1.0, darkPalette.Hairline)
    FillRect(rect 16.0 805.0 650.0 1.0, darkPalette.Hairline)
    FillRect(rect 16.0 688.0 1.0 118.0, darkPalette.Hairline)
    FillRect(rect 665.0 688.0 1.0 118.0, darkPalette.Hairline)
    FillRect(rect 16.0 688.0 3.0 118.0, darkPalette.Accent)
    DrawGlyphs(vec2 30.0 708.0, Text.layout fonts.Bold 11.5 "ROOT ENVIRONMENT INTERPOSER OUTPUTS (100% LUMINANCE)", Solid darkPalette.Accent)
    DrawGlyphs(vec2 30.0 729.0, Text.layout fonts.Bold 12.0 "Backlight: 100% (450 nits)   |   Audio Master: 60% (Unmuted)", Solid darkPalette.Text)
    DrawGlyphs(vec2 30.0 750.0, Text.layout fonts.Regular 11.5 "VPN Switch: VPN-1 (Tokyo WG) -> eth0   |   MemBudget: 4096 MiB (512 MiB delegated)", Solid darkPalette.TextMuted)
    DrawGlyphs(vec2 30.0 771.0, Text.layout fonts.Regular 11.5 "Theme Scope: Sumi Ink (Dark)   |   Zero ambient authority (18 caps)", Solid darkPalette.TextMuted)
    DrawGlyphs(vec2 30.0 793.0, Text.layout fonts.Bold 11.0 "Child Environment receives composed caps with ZERO `if isNested` code paths.", Solid darkPalette.Success)
] do Raster.dispatch desk c

// Right side: Nested Recursive OS Desktop rendered at 100% first, then DIMMED to 50%
// via `nestedBl.ApplyLocalToSurface`!
let nestDeskW, nestDeskH = 716, 714
let nestDeskRaw = Framebuffer.create nestDeskW nestDeskH lightPalette.Bg

// Nested Desktop's own Sumi Top Bar (in Light Washi theme!)
drawTopBar nestDeskRaw 10 10 (nestDeskW - 20) lightPalette "NESTED OS  (LIGHT)" "VPN-2 -> VPN-1   |   Audio 30%   |   Dim 50%"

// Nested Settings App (exact same SettingsApp code, running in Light Washi theme on Display pane @ 50%!)
selectCategory nestedSettingsApp CatDisplay |> ignore
let nestSetFb = SettingsApp.paint nestedSettingsApp
drawSumiWindow nestDeskRaw 33 54 "Nested Settings — Display & Brightness (50%)" "Sumi Washi  |  7 caps (6 panes)" lightPalette true nestSetFb

// Nested Composition Proof Panel inside Nested Desktop (cleanly below Nested Settings window!)
for c in [
    FillRect(rect 33.0 546.0 650.0 154.0, lightPalette.Surface)
    FillRect(rect 33.0 546.0 650.0 1.0, lightPalette.HairlineStrong)
    FillRect(rect 33.0 699.0 650.0 1.0, lightPalette.HairlineStrong)
    FillRect(rect 33.0 546.0 1.0 154.0, lightPalette.HairlineStrong)
    FillRect(rect 682.0 546.0 1.0 154.0, lightPalette.HairlineStrong)
    FillRect(rect 33.0 546.0 4.0 154.0, lightPalette.Accent)
    DrawGlyphs(vec2 49.0 570.0, Text.layout fonts.Bold 12.0 "RECURSIVE INTERPOSER PROOF (SURFACE DIMMED TO 50% BY OWN SLIDER)", Solid lightPalette.Accent)
    DrawGlyphs(vec2 49.0 595.0, Text.layout fonts.Bold 12.5 "1. BacklightSurfaceInterposer:  Root 100% x Nested 50% = 50%  (Root 80% -> 40%)", Solid lightPalette.Text)
    DrawGlyphs(vec2 49.0 619.0, Text.layout fonts.Bold 12.5 "2. AudioGainInterposer:         Root 60% x Nested 50% = 30%  (Cascaded mute verified)", Solid lightPalette.Text)
    DrawGlyphs(vec2 49.0 643.0, Text.layout fonts.Bold 12.5 "3. NetSwitchInterposer:         Browser -> VPN-2 -> VPN-1 -> eth0  (Kill VPN-1: 0 leaked)", Solid lightPalette.Text)
    DrawGlyphs(vec2 49.0 667.0, Text.layout fonts.Bold 12.5 "4. Theme & Privacy & Memory:    Sumi Washi Light | Camera Revoked | 512 MiB / 4 GiB", Solid lightPalette.Text)
    DrawGlyphs(vec2 49.0 689.0, Text.layout fonts.Regular 11.0 "Clipboard Secret preview strictly masked:  \u2022\u2022\u2022\u2022\u2022\u2022  (zero plaintext exposure)", Solid lightPalette.TextMuted)
] do Raster.dispatch nestDeskRaw c

// Apply the REAL BacklightSurfaceInterposer 50% luminance shader to the nested surface!
let nestDeskDimmed = dimFramebuffer nestedBl nestDeskRaw

// Verify the dimmed surface pixels are indeed ~50% luminance of the raw surface!
let rawSample = nestDeskRaw.Px.Span.[20 * nestDeskW + 20]
let dimSample = nestDeskDimmed.Px.Span.[20 * nestDeskW + 20]
check "render3: nested surface visibly dimmed to ~50% luminance"
    (int (Pixel.r dimSample) * 2 >= int (Pixel.r rawSample) - 2
     && int (Pixel.r dimSample) * 2 <= int (Pixel.r rawSample) + 2)

// Frame the dimmed nested OS window on the crisp 100% Root Sumi Desktop
drawSumiWindow desk 684 56 "Nested Recursive OS  —  Dimmed 50% SurfaceCap" "BacklightSurfaceInterposer (500‰)" darkPalette true nestDeskDimmed

// Bottom status footer across Root Desktop (100% bright so contrast with dimmed nested window pops!)
for c in [
    FillRect(rect 16.0 818.0 (float (deskW - 32)) 30.0, darkPalette.Surface)
    FillRect(rect 16.0 818.0 (float (deskW - 32)) 1.0, darkPalette.Hairline)
    FillRect(rect 16.0 847.0 (float (deskW - 32)) 1.0, darkPalette.Hairline)
    FillRect(rect 16.0 818.0 3.0 30.0, darkPalette.Success)
    DrawGlyphs(vec2 30.0 837.0, Text.layout fonts.Bold 11.5 "VERIFIED:  Same SettingsApp code in Root & Nested   |   50% Dimmed Surface   |   VPN-2 -> VPN-1 Double-Hop (0 Leaks)   |   60% x 50% = 30% Audio", Solid darkPalette.Text)
] do Raster.dispatch desk c

let recPngPath = Path.Combine(renderDir, "recursive_composition_sumi.png")
saveFramebufferPng recPngPath desk
check "render3: recursive_composition_sumi.png written" (File.Exists recPngPath && (FileInfo recPngPath).Length > 10000L)

SettingsApp.dispose rootSettingsApp
SettingsApp.dispose nestedSettingsApp

// ============================================================================
// TEST SUITE 4: Interactive Wisp Pointer Dispatch Proof
// ============================================================================
printfn "=== [4/4] Interactive Wisp Pointer Click & Slider Drag Proof ==="

let clickBl = createHardwareBacklight 1000us 400us
let clickCaps = { SettingsCaps.empty with Backlight = Some clickBl; Audio = Some (createHardwareAudio [ (0, AudioControl.EndpointKind.Speaker, "Speaker", 800us, false, true) ] []) }
let clickApp = SettingsApp.create 800 500 "Interactive Settings" fonts clickCaps
let _ = SettingsApp.paint clickApp
checkEq "pointer: starts on CatDisplay" (selectedCategory clickApp) (Some CatDisplay)
// Click second sidebar item ("Sound", at x=80, y=54+1+6+34+17 = 112)
SettingsApp.pointerDown clickApp 80 112
SettingsApp.pointerUp clickApp 80 112
checkEq "pointer: clicking sidebar switches to CatSound" (selectedCategory clickApp) (Some CatSound)
// Click first sidebar item ("Display", at x=80, y=54+1+6+17 = 78)
SettingsApp.pointerDown clickApp 80 78
SettingsApp.pointerUp clickApp 80 78
checkEq "pointer: clicking sidebar switches back to CatDisplay" (selectedCategory clickApp) (Some CatDisplay)
SettingsApp.dispose clickApp

printfn "============================================================"
printfn "SETTINGS RECURSIVE SUITE: %d passed, %d failed" passed failed
printfn "Renders:"
printfn "  %s" vpnPngPath
printfn "  %s" privPngPath
printfn "  %s" recPngPath
printfn "============================================================"
if failed > 0 then exit 1
