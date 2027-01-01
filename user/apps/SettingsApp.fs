module SettingsApp

// Non-Special Sumi-Themed F# + Wisp Settings App.
//
// Strictly obeys os/ARCHITECTURE.md:
//   - ZERO ambient authority, ZERO mutable globals, ZERO `if isNested` checks.
//   - Receives ONLY optional control-plane capabilities (`SettingsCaps`) speaking
//     `Rbt.Contracts`.
//   - Capability-Adaptive Sidebar: renders ONLY categories whose backing
//     capabilities are `Some` and live; automatically removes categories on
//     live revocation with zero crashes.
//   - Exact same code runs in Root Environment and Nested Recursive Environments!

open Rbt.Renderer
open Wisp.Reactive
open Wisp.Layout
open EnvInterposers
open SettingsSumi

// ── Categories ───────────────────────────────────────────────────────────

type Category =
    | CatNetworkVpn
    | CatBluetooth
    | CatDisplay
    | CatSound
    | CatPower
    | CatAppearance
    | CatInput
    | CatClipboard
    | CatNotifications
    | CatPrivacy
    | CatCompartments
    | CatStorage
    | CatHardware
    | CatUpdates
    | CatClock

let private allCategories : Category list =
    [ CatNetworkVpn
      CatBluetooth
      CatDisplay
      CatSound
      CatPower
      CatAppearance
      CatInput
      CatClipboard
      CatNotifications
      CatPrivacy
      CatCompartments
      CatStorage
      CatHardware
      CatUpdates
      CatClock ]

let categoryLabel (cat: Category) : string =
    match cat with
    | CatNetworkVpn -> "Network & VPN"
    | CatBluetooth -> "Bluetooth"
    | CatDisplay -> "Display"
    | CatSound -> "Sound"
    | CatPower -> "Battery & Power"
    | CatAppearance -> "Appearance"
    | CatInput -> "Input"
    | CatClipboard -> "Clipboard"
    | CatNotifications -> "Notifications"
    | CatPrivacy -> "Privacy"
    | CatCompartments -> "Compartments"
    | CatStorage -> "Storage"
    | CatHardware -> "Hardware"
    | CatUpdates -> "System Updates"
    | CatClock -> "Date & Time"

let categoryTitle (cat: Category) : string =
    match cat with
    | CatNetworkVpn -> "Network & VPN Interposer"
    | CatBluetooth -> "Bluetooth"
    | CatDisplay -> "Display & Brightness"
    | CatSound -> "Sound & Mixer"
    | CatPower -> "Battery & Power"
    | CatAppearance -> "Appearance"
    | CatInput -> "Keyboard & Pointer"
    | CatClipboard -> "Clipboard History"
    | CatNotifications -> "Notifications"
    | CatPrivacy -> "Privacy & Capabilities"
    | CatCompartments -> "Compartments"
    | CatStorage -> "Storage Volumes"
    | CatHardware -> "Hardware Inspector"
    | CatUpdates -> "System Updates"
    | CatClock -> "Date & Time"

let categorySubtitle (cat: Category) : string =
    match cat with
    | CatNetworkVpn -> "Composable NetCap interposers, WireGuard tunnels, and zero-leak fail-closed routing."
    | CatBluetooth -> "Scoped radio control and per-device BLE GATT lifecycle."
    | CatDisplay -> "Per-panel Backlight capability and hardware-agnostic scanout modes."
    | CatSound -> "Master output routing, gain composition, and per-application stream mixer."
    | CatPower -> "Read-only battery telemetry and isolated platform power profiles."
    | CatAppearance -> "Environment-scoped Sumi palette, display scaling, and motion preferences."
    | CatInput -> "Keyboard layout, repeat timing, and pointer preferences (zero keystroke access)."
    | CatClipboard -> "Capability-gated paste history. Secret entries are strictly masked."
    | CatNotifications -> "Do-Not-Disturb policy and active desktop alerts."
    | CatPrivacy -> "Inspect and revoke delegated grants live without holding those rights."
    | CatCompartments -> "Isolated application, service, and VM lifecycles and memory budgets."
    | CatStorage -> "Scoped filesystem volumes, free space, and safe capability-revoking eject."
    | CatHardware -> "Read-only DeviceWatch bus inventory (zero MMIO, DMA, or IRQ authority)."
    | CatUpdates -> "Atomic A/B system generations, trial boot arming, and instant rollback."
    | CatClock -> "Wall clock, IANA timezone, and network time synchronization."

let private categoryIcon (cat: Category) : IconKind =
    match cat with
    | CatNetworkVpn -> IconVpn
    | CatBluetooth -> IconBluetooth
    | CatDisplay -> IconDisplay
    | CatSound -> IconSound
    | CatPower -> IconPower
    | CatAppearance -> IconAppearance
    | CatInput -> IconInput
    | CatClipboard -> IconClipboard
    | CatNotifications -> IconNotify
    | CatPrivacy -> IconPrivacy
    | CatCompartments -> IconCompartments
    | CatStorage -> IconStorage
    | CatHardware -> IconHardware
    | CatUpdates -> IconUpdates
    | CatClock -> IconClock

let private isLiveOpt (getLive: 'T -> bool) (cap: 'T option) : bool =
    match cap with
    | Some c -> getLive c
    | None -> false

let private liveDisplay (c: SettingsCaps) = isLiveOpt (fun (x: DisplayControlCap) -> x.IsLive()) c.Display
let private liveBacklight (c: SettingsCaps) = isLiveOpt (fun (x: BacklightCap) -> x.IsLive()) c.Backlight
let private liveAudio (c: SettingsCaps) = isLiveOpt (fun (x: AudioControlCap) -> x.IsLive()) c.Audio
let private liveVpn (c: SettingsCaps) = isLiveOpt (fun (x: VpnControlCap) -> x.IsLive()) c.Vpn
let private liveWifi (c: SettingsCaps) = isLiveOpt (fun (x: WifiControlCap) -> x.IsLive()) c.Wifi
let private liveBt (c: SettingsCaps) = isLiveOpt (fun (x: BtControlCap) -> x.IsLive()) c.Bluetooth
let private liveBattery (c: SettingsCaps) = isLiveOpt (fun (x: BatteryCap) -> x.IsLive()) c.Battery
let private livePower (c: SettingsCaps) = isLiveOpt (fun (x: PowerPolicyCap) -> x.IsLive()) c.PowerPolicy
let private liveTheme (c: SettingsCaps) = isLiveOpt (fun (x: ThemeControlCap) -> x.IsLive()) c.Theme
let private liveInput (c: SettingsCaps) = isLiveOpt (fun (x: InputPrefsCap) -> x.IsLive()) c.InputPrefs
let private liveClipboard (c: SettingsCaps) = isLiveOpt (fun (x: ClipboardChooserCap) -> x.IsLive()) c.Clipboard
let private liveNotify (c: SettingsCaps) = isLiveOpt (fun (x: NotifyControlCap) -> x.IsLive()) c.Notify
let private liveGrantAudit (c: SettingsCaps) = isLiveOpt (fun (x: GrantAuditCap) -> x.IsLive()) c.GrantAudit
let private liveCompartment (c: SettingsCaps) = isLiveOpt (fun (x: CompartmentControlCap) -> x.IsLive()) c.Compartment
let private liveGeneration (c: SettingsCaps) = isLiveOpt (fun (x: GenerationControlCap) -> x.IsLive()) c.Generation
let private liveVolume (c: SettingsCaps) = isLiveOpt (fun (x: VolumeControlCap) -> x.IsLive()) c.Volume
let private liveDeviceWatch (c: SettingsCaps) = isLiveOpt (fun (x: DeviceWatchCap) -> x.IsLive()) c.DeviceWatch
let private liveClock (c: SettingsCaps) = isLiveOpt (fun (x: ClockControlCap) -> x.IsLive()) c.Clock

let categoryAvailable (caps: SettingsCaps) (cat: Category) : bool =
    match cat with
    | CatNetworkVpn -> liveVpn caps || liveWifi caps
    | CatBluetooth -> liveBt caps
    | CatDisplay -> liveDisplay caps || liveBacklight caps
    | CatSound -> liveAudio caps
    | CatPower -> liveBattery caps || livePower caps
    | CatAppearance -> liveTheme caps
    | CatInput -> liveInput caps
    | CatClipboard -> liveClipboard caps
    | CatNotifications -> liveNotify caps
    | CatPrivacy -> liveGrantAudit caps
    | CatCompartments -> liveCompartment caps
    | CatStorage -> liveVolume caps
    | CatHardware -> liveDeviceWatch caps
    | CatUpdates -> liveGeneration caps
    | CatClock -> liveClock caps

let computeVisibleCategories (caps: SettingsCaps) : Category list =
    allCategories |> List.filter (categoryAvailable caps)

let countLiveCapabilities (caps: SettingsCaps) : int =
    let b v = if v then 1 else 0
    b (liveDisplay caps) + b (liveBacklight caps) + b (liveAudio caps)
    + b (liveVpn caps) + b (liveWifi caps) + b (liveBt caps)
    + b (liveBattery caps) + b (livePower caps) + b (liveTheme caps)
    + b (liveInput caps) + b (liveClipboard caps) + b (liveNotify caps)
    + b (liveGrantAudit caps) + b (liveCompartment caps) + b (liveGeneration caps)
    + b (liveVolume caps) + b (liveDeviceWatch caps) + b (liveClock caps)

// ── Label helpers for Rbt.Contracts DUs ──────────────────────────────────

let private connectorName (k: Display.ConnectorKind) =
    match k with
    | Display.ConnectorKind.InternalPanel -> "Internal Panel"
    | Display.ConnectorKind.DisplayPort -> "DisplayPort"
    | Display.ConnectorKind.Hdmi -> "HDMI"
    | Display.ConnectorKind.Virtual -> "Virtual Surface"

let private audioKindName (k: AudioControl.EndpointKind) =
    match k with
    | AudioControl.EndpointKind.Speaker -> "Speaker"
    | AudioControl.EndpointKind.Headphone -> "Headphones"
    | AudioControl.EndpointKind.Display -> "Display Audio"
    | AudioControl.EndpointKind.LineOut -> "Line Out"
    | AudioControl.EndpointKind.BluetoothOut -> "Bluetooth"
    | AudioControl.EndpointKind.InternalMic -> "Internal Mic"
    | AudioControl.EndpointKind.JackMic -> "Jack Mic"
    | AudioControl.EndpointKind.LineIn -> "Line In"
    | AudioControl.EndpointKind.BluetoothMic -> "BT Mic"

let private capClassName (k: GrantAudit.CapabilityClass) =
    match k with
    | GrantAudit.CapabilityClass.Camera -> "CAMERA"
    | GrantAudit.CapabilityClass.Microphone -> "MICROPHONE"
    | GrantAudit.CapabilityClass.ScreenCapture -> "SCREEN CAPTURE"
    | GrantAudit.CapabilityClass.Storage -> "STORAGE"
    | GrantAudit.CapabilityClass.Network -> "NETWORK"
    | GrantAudit.CapabilityClass.Bluetooth -> "BLUETOOTH"
    | GrantAudit.CapabilityClass.UsbDevice -> "USB DEVICE"
    | GrantAudit.CapabilityClass.Clipboard -> "CLIPBOARD"

let private grantScopeName (s: GrantAudit.GrantScope) =
    match s with
    | GrantAudit.GrantScope.OneShot -> "One-shot"
    | GrantAudit.GrantScope.Session -> "Session"
    | GrantAudit.GrantScope.Persistent -> "Persistent"

let private chargeStateName (s: Battery.ChargeState) =
    match s with
    | Battery.ChargeState.Charging -> "CHARGING"
    | Battery.ChargeState.Discharging -> "ON BATTERY"
    | Battery.ChargeState.Full -> "FULL"
    | Battery.ChargeState.NotPresent -> "NO BATTERY"
    | Battery.ChargeState.Unknown -> "UNKNOWN"

let private wifiSecName (s: Net.WifiSecurity) =
    match s with
    | Net.WifiSecurity.Open -> "Open"
    | Net.WifiSecurity.Wpa2Psk -> "WPA2"
    | Net.WifiSecurity.Wpa3Sae -> "WPA3"
    | Net.WifiSecurity.Enterprise -> "802.1X"

let private layoutName (l: InputPrefs.KeyboardLayout) =
    match l with
    | InputPrefs.KeyboardLayout.UsQwerty -> "US QWERTY"
    | InputPrefs.KeyboardLayout.UkQwerty -> "UK QWERTY"
    | InputPrefs.KeyboardLayout.DeQwertz -> "DE QWERTZ"
    | InputPrefs.KeyboardLayout.FrAzerty -> "FR AZERTY"
    | InputPrefs.KeyboardLayout.Jp109 -> "JP 109"
    | InputPrefs.KeyboardLayout.Colemak -> "Colemak"
    | InputPrefs.KeyboardLayout.Dvorak -> "Dvorak"

let private mimeName (m: Clipboard.MimeKind) =
    match m with
    | Clipboard.MimeKind.TextUtf8 -> "TEXT"
    | Clipboard.MimeKind.ImagePng -> "PNG"
    | Clipboard.MimeKind.UriList -> "URI"
    | Clipboard.MimeKind.Binary -> "BIN"

let private busName (b: DeviceWatch.BusKind) =
    match b with
    | DeviceWatch.BusKind.Pci -> "PCI"
    | DeviceWatch.BusKind.Usb -> "USB"
    | DeviceWatch.BusKind.Acpi -> "ACPI"
    | DeviceWatch.BusKind.Virtio -> "VIRTIO"
    | DeviceWatch.BusKind.Bluetooth -> "BT"

let private fsName (f: Volume.FsKind) =
    match f with
    | Volume.FsKind.Jfs -> "JFS"
    | Volume.FsKind.Fat32 -> "FAT32"
    | Volume.FsKind.ExFat -> "exFAT"
    | Volume.FsKind.Iso9660 -> "ISO9660"
    | Volume.FsKind.VirtioFs -> "virtio-fs"
    | Volume.FsKind.Ntfs -> "NTFS"
    | Volume.FsKind.Unknown -> "Unknown"

let private compKindName (k: Compartment.CompartmentKind) =
    match k with
    | Compartment.CompartmentKind.App -> "APP"
    | Compartment.CompartmentKind.Service -> "SERVICE"
    | Compartment.CompartmentKind.LinuxVm -> "LINUX VM"
    | Compartment.CompartmentKind.WindowsVm -> "WINDOWS VM"
    | Compartment.CompartmentKind.AndroidVm -> "ANDROID VM"

let private genStateName (s: GenerationControl.GenerationState) =
    match s with
    | GenerationControl.GenerationState.Active -> "ACTIVE"
    | GenerationControl.GenerationState.Staged -> "STAGED"
    | GenerationControl.GenerationState.TrialPending -> "TRIAL"
    | GenerationControl.GenerationState.RolledBack -> "ROLLED BACK"
    | GenerationControl.GenerationState.Inactive -> "INACTIVE"

let private joinHops (hops: string list) : string =
    match hops with
    | [] -> "No Route"
    | head :: tail ->
        let mutable s = head
        for h in tail do s <- s + "  ->  " + h
        s

// ── Reactive Session & Instance ──────────────────────────────────────────

type private Session =
    { Width: int
      Height: int
      Title: string
      Fonts: SumiFonts
      Caps: SettingsCaps
      Selected: Signal<Category option>
      Revision: Signal<int>
      Palette: RefSignal<SumiPalette>
      ScrollY: Signal<float>
      mutable Dirty: bool }

type Instance =
    private
        { Session: Session
          Root: Element
          Dispose: unit -> unit
          mutable Captured: Element option
          mutable OriginX: float
          mutable OriginY: float
          mutable Frame: Framebuffer option }

let private initialPalette (caps: SettingsCaps) : SumiPalette =
    match caps.Theme with
    | Some t when t.IsLive() ->
        match t.Read Theme.ReadRequest.Get with
        | Theme.ReadResponse.Current spec
        | Theme.ReadResponse.Changed spec -> paletteForMode spec.Mode
    | _ -> darkPalette

let private bump (s: Session) =
    let visible = computeVisibleCategories s.Caps
    let cur = s.Selected.Peek()
    let nextSel =
        match cur with
        | Some c when List.contains c visible -> Some c
        | _ ->
            match visible with
            | first :: _ -> Some first
            | [] -> None
    s.Selected.Value <- nextSel
    s.Revision.Value <- s.Revision.Peek() + 1
    s.Dirty <- true

// ── Pane Builders (each reads/writes live Rbt.Contracts caps) ────────────

let private buildNetworkVpnPane (s: Session) (p: SumiPalette) (contentW: float) : Element =
    let fonts = s.Fonts
    let cards = ResizeArray<Element>()

    match s.Caps.Vpn with
    | Some vpn when vpn.IsLive() ->
        let responses = vpn.Send Vpn.ControlRequest.ListTunnels
        let tunnels =
            responses
            |> List.choose (fun r ->
                match r with
                | Vpn.ControlResponse.Status (_, _, info, buf) -> Some (info, vpn.ReadLabel buf)
                | _ -> None)
        let mode = vpn.GetRouteMode ()
        let hops = vpn.GetHopChain ()
        let stats = vpn.Stats ()
        let anyFailed =
            tunnels |> List.exists (fun (t, _) -> t.State = Vpn.TunnelState.Failed)
        let firstWgId, firstWgLabel =
            match tunnels with
            | (t, lbl) :: _ -> t.TunnelId, lbl
            | [] -> 1, "WireGuard"

        let modeBtn label active onClick =
            sumiButton fonts p (if active then BtnPrimary else BtnSecondary) label 84.0 28.0 (fun () ->
                onClick ()
                bump s)

        let isDirect = match mode with NetRouteMode.Direct -> true | _ -> false
        let isWg = match mode with NetRouteMode.WireGuard _ -> true | _ -> false
        let isProxy = match mode with NetRouteMode.Proxy _ -> true | _ -> false
        let isOffline = match mode with NetRouteMode.Offline -> true | _ -> false

        let hopTone =
            if anyFailed || isOffline then ToneDanger
            elif hops.Length >= 3 then ToneAccent
            elif isWg then ToneGood
            else ToneMuted
        let hopBadgeText =
            if anyFailed then "FAIL-CLOSED"
            elif isOffline then "OFFLINE"
            elif hops.Length >= 3 then "DOUBLE-HOP"
            elif isWg then "TUNNEL UP"
            else "DIRECT"

        // Card 1: Interposer Mode & Live Hop Chain
        let routingCard =
            sumiCard p 16.0 14.0
                (columnA MStart CStretch 10.0
                    [ rowA MSpaceBetween CCenter 8.0
                        [ sumiText fonts 13.0 true p.Text "Network Interposer Routing"
                          sumiBadge fonts p hopTone hopBadgeText ]
                      rowA MStart CCenter 6.0
                        [ modeBtn "Direct" isDirect (fun () -> vpn.SetRouteMode NetRouteMode.Direct |> ignore)
                          modeBtn "WireGuard" isWg (fun () -> vpn.SetRouteMode (NetRouteMode.WireGuard (firstWgId, firstWgLabel, "wg0")) |> ignore)
                          modeBtn "Proxy" isProxy (fun () -> vpn.SetRouteMode (NetRouteMode.Proxy ("SOCKS5 Proxy", "127.0.0.1:1080")) |> ignore)
                          modeBtn "Offline" isOffline (fun () -> vpn.SetRouteMode NetRouteMode.Offline |> ignore) ]
                      hrule 1.0 p.Hairline
                      columnA MStart CStretch 4.0
                        [ sumiText fonts 10.5 true p.TextMuted "ACTIVE DATA-PLANE HOP CHAIN"
                          sumiText fonts 12.5 true (if anyFailed then p.Danger else p.Text) ("App  ->  " + joinHops hops) ]
                      rowA MSpaceBetween CCenter 8.0
                        [ sumiText fonts 11.5 false p.TextMuted
                            ("Forwarded: " + intStr stats.Forwarded
                             + "   |   Fail-closed drops: " + intStr stats.BlockedFailClosed
                             + "   |   Plaintext leaks: " + intStr stats.LeakedPlaintext)
                          sumiBadge fonts p (if stats.LeakedPlaintext = 0 then ToneGood else ToneDanger)
                            (if stats.LeakedPlaintext = 0 then "0 LEAKS" else "LEAK") ] ])
        cards.Add routingCard

        // Card 2: WireGuard Tunnels
        let tunnelRows =
            [ for (t, lbl) in tunnels do
                let tone, stLabel =
                    match t.State with
                    | Vpn.TunnelState.Up -> ToneGood, "UP"
                    | Vpn.TunnelState.Handshaking -> ToneWarn, "HANDSHAKE"
                    | Vpn.TunnelState.Failed -> ToneDanger, "FAILED"
                    | Vpn.TunnelState.Down -> ToneMuted, "DOWN"
                let sub =
                    "WireGuard .rbo  |  Handshake: " + intStr t.HandshakeAgeSec + "s ago"
                    + "  |  TX " + bytesStr t.TxBytes + "  /  RX " + bytesStr t.RxBytes
                let isUp = t.State = Vpn.TunnelState.Up
                yield
                    rowA MSpaceBetween CCenter 10.0
                        [ expanded 1
                            (columnA MStart CStretch 3.0
                                [ rowA MStart CCenter 8.0
                                    [ sumiText fonts 13.0 true p.Text lbl
                                      sumiBadge fonts p tone stLabel ]
                                  sumiText fonts 11.0 false p.TextMuted sub ])
                          rowA MStart CCenter 8.0
                            [ sumiToggle p (fun () -> isUp) (fun () ->
                                vpn.Send (Vpn.ControlRequest.SetEnabled (t.TunnelId, not isUp)) |> ignore
                                bump s)
                              sumiButton fonts p BtnDanger "Kill" 54.0 24.0 (fun () ->
                                vpn.KillTunnel t.TunnelId
                                bump s) ] ] ]

        let tunnelCard =
            sumiCard p 16.0 14.0
                (columnA MStart CStretch 10.0
                    (sumiText fonts 13.0 true p.Text "VPN Tunnels (NetCap -> NetCap)"
                     :: hrule 1.0 p.Hairline
                     :: (if tunnelRows.IsEmpty then [ sumiText fonts 12.0 false p.TextMuted "No tunnels configured." ] else tunnelRows)))
        cards.Add tunnelCard
    | _ -> ()

    match s.Caps.Wifi with
    | Some wifi when wifi.IsLive() ->
        let responses = wifi.Send Net.WifiRequest.Scan
        let mutable radioOff = false
        let bssList = ResizeArray<Net.BssSummary * string>()
        for r in responses do
            match r with
            | Net.WifiResponse.RadioChanged Net.RadioState.Off -> radioOff <- true
            | Net.WifiResponse.ScanResult (_, _, bss, buf) -> bssList.Add (bss, wifi.ReadLabel buf)
            | _ -> ()
        let wifiRows =
            [ for (bss, ssid) in bssList do
                let rssiStr = intStr (int bss.Rssi) + " dBm  |  Ch " + intStr (int bss.Channel) + "  |  " + wifiSecName bss.Security
                yield
                    rowA MSpaceBetween CCenter 8.0
                        [ expanded 1
                            (columnA MStart CStretch 2.0
                                [ sumiText fonts 12.5 true p.Text ssid
                                  sumiText fonts 11.0 false p.TextMuted rssiStr ])
                          sumiBadge fonts p (if bss.Connected then ToneGood else ToneMuted)
                            (if bss.Connected then "CONNECTED" elif bss.Saved then "SAVED" else "OPEN") ] ]
        let wifiCard =
            sumiCard p 16.0 14.0
                (columnA MStart CStretch 10.0
                    ([ rowA MSpaceBetween CCenter 8.0
                        [ sumiText fonts 13.0 true p.Text "Wi-Fi Radio"
                          sumiToggle p (fun () -> not radioOff) (fun () ->
                            let next = if radioOff then Net.RadioState.On else Net.RadioState.Off
                            wifi.Send (Net.WifiRequest.SetRadioPower next) |> ignore
                            bump s) ]
                       hrule 1.0 p.Hairline ]
                     @ (if radioOff then [ sumiText fonts 12.0 false p.TextMuted "Wi-Fi radio is powered off." ]
                        else wifiRows)))
        cards.Add wifiCard
    | _ -> ()

    let _ = contentW
    columnA MStart CStretch 12.0 (List.ofSeq cards)

let private buildDisplayPane (s: Session) (p: SumiPalette) (contentW: float) : Element =
    let fonts = s.Fonts
    let cards = ResizeArray<Element>()
    let sliderW = max 160.0 (contentW - 140.0)

    match s.Caps.Backlight with
    | Some bl when bl.IsLive() ->
        let localPermille, maxNits =
            match bl.Send Backlight.Request.Get with
            | Backlight.Response.Value (perm, nits) -> int perm, int nits
            | _ -> 1000, 400
        let effPermille = bl.EffectivePermille ()
        let effNote =
            if effPermille <> localPermille then
                "Local: " + pctStr localPermille + "  |  Composed effective: " + pctStr effPermille + "  (surface interposer)"
            else
                "Surface / Panel output: " + pctStr effPermille + "  |  Peak " + intStr maxNits + " nits"
        let blCard =
            sumiCard p 16.0 14.0
                (columnA MStart CStretch 10.0
                    [ rowA MSpaceBetween CCenter 8.0
                        [ sumiText fonts 13.0 true p.Text "Brightness"
                          sumiBadge fonts p ToneAccent (pctStr localPermille) ]
                      rowA MStart CCenter 12.0
                        [ sumiSlider p sliderW (fun () -> localPermille) (fun next ->
                            let clamped = if next < 0 then 0 elif next > 1000 then 1000 else next
                            bl.Send (Backlight.Request.Set (uint16 clamped)) |> ignore
                            bump s)
                          sumiText fonts 12.0 true p.Text (pctStr localPermille) ]
                      sumiText fonts 11.5 false p.TextMuted effNote ])
        cards.Add blCard
    | _ -> ()

    match s.Caps.Display with
    | Some disp when disp.IsLive() ->
        let outputs =
            disp.Send Display.ControlRequest.QueryOutputs
            |> List.choose (fun r ->
                match r with
                | Display.ControlResponse.Output (_, _, info) -> Some info
                | _ -> None)
        let rows =
            [ for o in outputs do
                let hz = o.PreferredRefreshMHz / 1000
                let resStr =
                    intStr (int o.PreferredWidth) + " x " + intStr (int o.PreferredHeight)
                    + " @ " + intStr hz + " Hz"
                let physStr =
                    if o.PhysWidthMm > 0us then intStr (int o.PhysWidthMm) + " x " + intStr (int o.PhysHeightMm) + " mm"
                    else "Virtual scanout surface"
                yield
                    rowA MSpaceBetween CCenter 8.0
                        [ expanded 1
                            (columnA MStart CStretch 2.0
                                [ sumiText fonts 12.5 true p.Text (connectorName o.Kind + "  (#" + intStr o.OutputId + ")")
                                  sumiText fonts 11.0 false p.TextMuted (resStr + "  |  " + physStr) ])
                          sumiBadge fonts p
                            (if o.State = Display.ConnectionState.Connected then ToneGood else ToneMuted)
                            (if o.State = Display.ConnectionState.Connected then "CONNECTED" else "OFFLINE") ] ]
        let dispCard =
            sumiCard p 16.0 14.0
                (columnA MStart CStretch 10.0
                    (sumiText fonts 13.0 true p.Text "Connected Displays"
                     :: hrule 1.0 p.Hairline
                     :: rows))
        cards.Add dispCard
    | _ -> ()

    columnA MStart CStretch 12.0 (List.ofSeq cards)

let private buildSoundPane (s: Session) (p: SumiPalette) (contentW: float) : Element =
    let fonts = s.Fonts
    let sliderW = max 110.0 (contentW - 180.0)
    match s.Caps.Audio with
    | Some audio when audio.IsLive() ->
        let endpoints =
            audio.Send AudioControl.Request.ListEndpoints
            |> List.choose (fun r ->
                match r with
                | AudioControl.Response.Endpoint (_, _, info, buf) -> Some (info, audio.ReadLabel buf)
                | _ -> None)
        let streams =
            audio.Send AudioControl.Request.ListStreams
            |> List.choose (fun r ->
                match r with
                | AudioControl.Response.Stream (_, _, info, buf) -> Some (info, audio.ReadLabel buf)
                | _ -> None)
        let effGain = audio.EffectiveGainPermille ()
        let effMuted = audio.IsEffectivelyMuted ()
        let defEp =
            match endpoints |> List.tryFind (fun (e, _) -> e.IsDefault) with
            | Some pair -> Some pair
            | None ->
                match endpoints with
                | first :: _ -> Some first
                | [] -> None

        let masterCard =
            match defEp with
            | Some (ep, lbl) ->
                let localVol = int ep.VolumePermille
                let muted = ep.Muted
                let statusBadge =
                    if effMuted then sumiBadge fonts p ToneDanger "MUTED"
                    elif effGain <> localVol then sumiBadge fonts p ToneAccent ("EFF " + pctStr effGain)
                    else sumiBadge fonts p ToneGood (pctStr localVol)
                sumiCard p 16.0 14.0
                    (columnA MStart CStretch 10.0
                        [ rowA MSpaceBetween CCenter 8.0
                            [ expanded 1
                                (columnA MStart CStretch 2.0
                                    [ sumiText fonts 13.0 true p.Text "Master Output"
                                      sumiText fonts 11.0 false p.TextMuted (lbl + "  (" + audioKindName ep.Kind + ")") ])
                              statusBadge ]
                          rowA MSpaceBetween CCenter 8.0
                            [ sumiSlider p sliderW (fun () -> localVol) (fun next ->
                                let clamped = if next < 0 then 0 elif next > 1000 then 1000 else next
                                audio.Send (AudioControl.Request.SetVolume (ep.Id, uint16 clamped, muted)) |> ignore
                                bump s)
                              rowA MStart CCenter 6.0
                                [ sumiText fonts 12.0 true p.Text (pctStr localVol)
                                  sumiButton fonts p (if muted then BtnDanger else BtnSecondary)
                                    (if muted then "Unmute" else "Mute") 58.0 24.0 (fun () ->
                                        audio.Send (AudioControl.Request.SetVolume (ep.Id, ep.VolumePermille, not muted)) |> ignore
                                        bump s) ] ]
                          sumiText fonts 11.5 false p.TextMuted
                            ("Local: " + pctStr localVol
                             + "  |  Effective: " + pctStr effGain
                             + (if effMuted && not muted then " (muted upstream)" else "")) ])
            | None ->
                sumiCard p 16.0 14.0 (sumiText fonts 12.0 false p.TextMuted "No audio output endpoints available.")

        let streamRows =
            [ for (st, lbl) in streams do
                let g = int st.GainPermille
                yield
                    columnA MStart CStretch 6.0
                        [ rowA MSpaceBetween CCenter 8.0
                            [ expanded 1 (sumiText fonts 12.5 true p.Text lbl)
                              rowA MStart CCenter 8.0
                                [ sumiText fonts 11.5 false p.TextMuted (if st.Muted then "Muted" else pctStr g)
                                  sumiToggle p (fun () -> not st.Muted) (fun () ->
                                    audio.Send (AudioControl.Request.SetStreamGain (st.StreamId, st.GainPermille, not st.Muted)) |> ignore
                                    bump s) ] ]
                          sumiSlider p (max 140.0 (contentW - 44.0)) (fun () -> g) (fun next ->
                            let clamped = if next < 0 then 0 elif next > 1000 then 1000 else next
                            audio.Send (AudioControl.Request.SetStreamGain (st.StreamId, uint16 clamped, st.Muted)) |> ignore
                            bump s) ] ]

        let mixerCard =
            sumiCard p 16.0 14.0
                (columnA MStart CStretch 10.0
                    (sumiText fonts 13.0 true p.Text "Application Stream Mixer"
                     :: hrule 1.0 p.Hairline
                     :: (if streamRows.IsEmpty then [ sumiText fonts 12.0 false p.TextMuted "No active audio streams." ] else streamRows)))

        columnA MStart CStretch 12.0 [ masterCard; mixerCard ]
    | _ -> empty

let private buildPrivacyPane (s: Session) (p: SumiPalette) (_contentW: float) : Element =
    let fonts = s.Fonts
    match s.Caps.GrantAudit with
    | Some audit when audit.IsLive() ->
        let entries =
            audit.Send GrantAudit.Request.ListGrants
            |> List.choose (fun r ->
                match r with
                | GrantAudit.Response.Entry (_, _, g, buf) -> Some (g, audit.ReadLabel buf)
                | _ -> None)
        let activeCount = entries |> List.filter (fun (g, _) -> g.Active) |> List.length

        let rows =
            [ for (g, lbl) in entries do
                let badge =
                    if g.Active then sumiBadge fonts p ToneGood "ACTIVE"
                    else sumiBadge fonts p ToneMuted "REVOKED"
                let action =
                    if g.Active && g.Revocable then
                        sumiButton fonts p BtnDanger "Revoke" 72.0 24.0 (fun () ->
                            audit.Send (GrantAudit.Request.Revoke g.GrantId) |> ignore
                            bump s)
                    elif not g.Active then
                        sumiBadge fonts p ToneMuted "SEVERED"
                    else
                        sumiBadge fonts p ToneMuted "PINNED"
                yield
                    columnA MStart CStretch 8.0
                        [ rowA MSpaceBetween CCenter 10.0
                            [ expanded 1
                                (columnA MStart CStretch 3.0
                                    [ rowA MStart CCenter 8.0
                                        [ sumiText fonts 12.5 true (if g.Active then p.Text else p.TextMuted) lbl
                                          sumiBadge fonts p (if g.Active then ToneAccent else ToneMuted) (capClassName g.Kind) ]
                                      sumiText fonts 11.0 false p.TextMuted
                                        ("Grant #" + int64Str g.GrantId + "  |  Scope: " + grantScopeName g.Scope
                                         + "  |  Subject #" + intStr g.SubjectId) ])
                              rowA MStart CCenter 8.0 [ badge; action ] ]
                          hrule 1.0 p.Hairline ] ]

        sumiCard p 16.0 14.0
            (columnA MStart CStretch 10.0
                ([ rowA MSpaceBetween CCenter 8.0
                    [ sumiText fonts 13.0 true p.Text "Delegated Capability Grants"
                      sumiBadge fonts p ToneAccent (intStr activeCount + " ACTIVE") ]
                   sumiText fonts 11.5 false p.TextMuted
                     "Settings holds only GrantAudit authority — never Camera, Mic, or Storage handles."
                   hrule 1.0 p.Hairline ]
                 @ rows))
    | _ -> empty

let private buildPowerPane (s: Session) (p: SumiPalette) (contentW: float) : Element =
    let fonts = s.Fonts
    let cards = ResizeArray<Element>()

    match s.Caps.Battery with
    | Some bat when bat.IsLive() ->
        match bat.Send (Battery.Request.Query 0uy) with
        | Battery.Response.State tel
        | Battery.Response.Changed tel ->
            let pct = int tel.Percent
            let barCol =
                if pct <= 15 then p.Danger
                elif tel.State = Battery.ChargeState.Charging then p.Success
                else p.Accent
            let remWh10 = tel.RemainingMWh / 100
            let desWh10 = tel.DesignMWh / 100
            let rateW10 = (if tel.RateMw < 0 then -tel.RateMw else tel.RateMw) / 100
            let statsStr =
                intStr (remWh10 / 10) + "." + intStr (remWh10 % 10) + " / "
                + intStr (desWh10 / 10) + "." + intStr (desWh10 % 10) + " Wh   |   "
                + intStr (rateW10 / 10) + "." + intStr (rateW10 % 10) + " W   |   "
                + intStr tel.VoltageMv + " mV"
            cards.Add
                (sumiCard p 16.0 14.0
                    (columnA MStart CStretch 10.0
                        [ rowA MSpaceBetween CCenter 8.0
                            [ sumiText fonts 13.0 true p.Text ("Battery  —  " + intStr pct + "%")
                              sumiBadge fonts p (if tel.AcOnline then ToneGood else ToneAccent) (chargeStateName tel.State) ]
                          sumiProgressBar p (max 160.0 (contentW - 40.0)) 10.0 (float pct / 100.0) barCol
                          sumiText fonts 11.5 false p.TextMuted statsStr ]))
    | _ -> ()

    match s.Caps.PowerPolicy with
    | Some pp when pp.IsLive() ->
        let cur =
            match pp.Send PowerPolicy.Request.GetProfile with
            | PowerPolicy.Response.Profile prof -> prof
            | _ -> PowerPolicy.PowerProfile.Balanced
        let profBtn label target =
            sumiButton fonts p (if cur = target then BtnPrimary else BtnSecondary) label 104.0 28.0 (fun () ->
                pp.Send (PowerPolicy.Request.SetProfile target) |> ignore
                bump s)
        cards.Add
            (sumiCard p 16.0 14.0
                (columnA MStart CStretch 10.0
                    [ sumiText fonts 13.0 true p.Text "Power Profile"
                      rowA MStart CCenter 8.0
                        [ profBtn "Power Saver" PowerPolicy.PowerProfile.PowerSaver
                          profBtn "Balanced" PowerPolicy.PowerProfile.Balanced
                          profBtn "Performance" PowerPolicy.PowerProfile.Performance ] ]))
    | _ -> ()

    columnA MStart CStretch 12.0 (List.ofSeq cards)

let private buildAppearancePane (s: Session) (p: SumiPalette) (_contentW: float) : Element =
    let fonts = s.Fonts
    match s.Caps.Theme with
    | Some th when th.IsLive() ->
        let spec =
            match th.Read Theme.ReadRequest.Get with
            | Theme.ReadResponse.Current sp
            | Theme.ReadResponse.Changed sp -> sp
        let modeBtn label target =
            sumiButton fonts p (if spec.Mode = target then BtnPrimary else BtnSecondary) label 108.0 28.0 (fun () ->
                let next = { spec with Mode = target }
                th.Write (Theme.ControlRequest.Set next) |> ignore
                s.Palette.Value <- paletteForMode target
                bump s)
        let scaleBtn label perm =
            sumiButton fonts p (if spec.ScalePermille = perm then BtnPrimary else BtnSecondary) label 74.0 26.0 (fun () ->
                th.Write (Theme.ControlRequest.Set { spec with ScalePermille = perm }) |> ignore
                bump s)
        sumiCard p 16.0 14.0
            (columnA MStart CStretch 12.0
                [ rowA MSpaceBetween CCenter 8.0
                    [ sumiText fonts 13.0 true p.Text "Sumi Theme Mode"
                      sumiBadge fonts p ToneAccent p.Name ]
                  rowA MStart CCenter 8.0
                    [ modeBtn "Sumi Ink (Dark)" Theme.ThemeMode.Dark
                      modeBtn "Sumi Washi (Light)" Theme.ThemeMode.Light
                      modeBtn "High Contrast" Theme.ThemeMode.HighContrast ]
                  hrule 1.0 p.Hairline
                  rowA MSpaceBetween CCenter 8.0
                    [ sumiText fonts 12.5 false p.Text "Display Scale"
                      rowA MStart CCenter 6.0
                        [ scaleBtn "100%" 1000us
                          scaleBtn "125%" 1250us
                          scaleBtn "150%" 1500us ] ]
                  rowA MSpaceBetween CCenter 8.0
                    [ sumiText fonts 12.5 false p.Text "Reduce Motion"
                      sumiToggle p (fun () -> spec.ReduceMotion) (fun () ->
                        th.Write (Theme.ControlRequest.Set { spec with ReduceMotion = not spec.ReduceMotion }) |> ignore
                        bump s) ] ])
    | _ -> empty

let private buildClipboardPane (s: Session) (p: SumiPalette) (_contentW: float) : Element =
    let fonts = s.Fonts
    match s.Caps.Clipboard with
    | Some clip when clip.IsLive() ->
        let items =
            clip.Send Clipboard.ChooserRequest.ListHistory
            |> List.choose (fun r ->
                match r with
                | Clipboard.ChooserResponse.HistoryEntry (_, _, meta, buf) ->
                    // Defense-in-depth: strictly mask Secret entries in UI as well as provider.
                    let preview =
                        match meta.Sensitivity with
                        | Clipboard.Sensitivity.Secret -> SecretMask
                        | Clipboard.Sensitivity.Normal -> clip.ReadPreview buf
                    Some (meta, preview)
                | _ -> None)
        let rows =
            [ for (meta, preview) in items do
                let isSecret = meta.Sensitivity = Clipboard.Sensitivity.Secret
                yield
                    columnA MStart CStretch 6.0
                        [ rowA MSpaceBetween CCenter 8.0
                            [ expanded 1
                                (columnA MStart CStretch 3.0
                                    [ rowA MStart CCenter 8.0
                                        [ sumiText fonts 12.5 true p.Text preview
                                          sumiBadge fonts p (if isSecret then ToneDanger else ToneMuted)
                                            (if isSecret then "SECRET MASKED" else mimeName meta.Mime) ]
                                      sumiText fonts 11.0 false p.TextMuted
                                        (intStr meta.ByteLen + " B  |  " + intStr meta.AgeSec + "s ago  |  TTL " + intStr meta.ExpiresSec + "s") ])
                              sumiButton fonts p BtnDanger "Delete" 64.0 24.0 (fun () ->
                                clip.Send (Clipboard.ChooserRequest.Delete meta.EntryId) |> ignore
                                bump s) ]
                          hrule 1.0 p.Hairline ] ]
        sumiCard p 16.0 14.0
            (columnA MStart CStretch 10.0
                ([ rowA MSpaceBetween CCenter 8.0
                    [ sumiText fonts 13.0 true p.Text "Clipboard Entries"
                      sumiButton fonts p BtnSecondary "Clear All" 80.0 24.0 (fun () ->
                        clip.Send Clipboard.ChooserRequest.ClearAll |> ignore
                        bump s) ]
                   hrule 1.0 p.Hairline ]
                 @ (if rows.IsEmpty then [ sumiText fonts 12.0 false p.TextMuted "Clipboard history is empty." ] else rows)))
    | _ -> empty

let private buildBluetoothPane (s: Session) (p: SumiPalette) (_contentW: float) : Element =
    let fonts = s.Fonts
    match s.Caps.Bluetooth with
    | Some bt when bt.IsLive() ->
        let responses = bt.Send Bluetooth.ControlRequest.ListDevices
        let mutable radioOff = false
        let devs = ResizeArray<Bluetooth.DeviceSummary * string>()
        for r in responses do
            match r with
            | Bluetooth.ControlResponse.RadioChanged Bluetooth.RadioState.Off -> radioOff <- true
            | Bluetooth.ControlResponse.DeviceFound (d, buf) -> devs.Add (d, bt.ReadLabel buf)
            | _ -> ()
        let rows =
            [ for (d, name) in devs do
                let bat = if d.BatteryPercent > 0uy then "  |  Battery " + intStr (int d.BatteryPercent) + "%" else ""
                yield
                    rowA MSpaceBetween CCenter 8.0
                        [ expanded 1
                            (columnA MStart CStretch 2.0
                                [ sumiText fonts 12.5 true p.Text name
                                  sumiText fonts 11.0 false p.TextMuted ("RSSI " + intStr (int d.Rssi) + " dBm" + bat) ])
                          sumiButton fonts p (if d.Connected then BtnSecondary else BtnPrimary)
                            (if d.Connected then "Disconnect" else "Connect") 86.0 24.0 (fun () ->
                                let req = if d.Connected then Bluetooth.ControlRequest.Disconnect d.Peer else Bluetooth.ControlRequest.Connect d.Peer
                                bt.Send req |> ignore
                                bump s) ] ]
        sumiCard p 16.0 14.0
            (columnA MStart CStretch 10.0
                ([ rowA MSpaceBetween CCenter 8.0
                    [ sumiText fonts 13.0 true p.Text "Bluetooth Radio"
                      sumiToggle p (fun () -> not radioOff) (fun () ->
                        bt.Send (Bluetooth.ControlRequest.SetRadioPower (if radioOff then Bluetooth.RadioState.On else Bluetooth.RadioState.Off)) |> ignore
                        bump s) ]
                   hrule 1.0 p.Hairline ]
                 @ (if radioOff then [ sumiText fonts 12.0 false p.TextMuted "Bluetooth radio is off." ] else rows)))
    | _ -> empty

let private buildInputPane (s: Session) (p: SumiPalette) (contentW: float) : Element =
    let fonts = s.Fonts
    match s.Caps.InputPrefs with
    | Some inp when inp.IsLive() ->
        match inp.Send InputPrefs.Request.Get with
        | InputPrefs.Response.Current st ->
            let layoutBtn l =
                sumiButton fonts p (if st.Layout = l then BtnPrimary else BtnSecondary) (layoutName l) 86.0 26.0 (fun () ->
                    inp.Send (InputPrefs.Request.SetLayout l) |> ignore
                    bump s)
            sumiCard p 16.0 14.0
                (columnA MStart CStretch 12.0
                    [ sumiText fonts 13.0 true p.Text "Keyboard Layout"
                      rowA MStart CCenter 6.0
                        [ layoutBtn InputPrefs.KeyboardLayout.UsQwerty
                          layoutBtn InputPrefs.KeyboardLayout.Colemak
                          layoutBtn InputPrefs.KeyboardLayout.Dvorak
                          layoutBtn InputPrefs.KeyboardLayout.Jp109 ]
                      hrule 1.0 p.Hairline
                      rowA MSpaceBetween CCenter 8.0
                        [ sumiText fonts 12.5 false p.Text "Pointer Speed"
                          sumiSlider p (max 140.0 (contentW - 220.0)) (fun () -> int st.PointerSpeedPermille / 2) (fun v ->
                            inp.Send (InputPrefs.Request.SetPointer (uint16 (v * 2), st.NaturalScroll, st.TapToClick, st.LeftHanded)) |> ignore
                            bump s) ]
                      rowA MSpaceBetween CCenter 8.0
                        [ sumiText fonts 12.5 false p.Text "Natural Scroll"
                          sumiToggle p (fun () -> st.NaturalScroll) (fun () ->
                            inp.Send (InputPrefs.Request.SetPointer (st.PointerSpeedPermille, not st.NaturalScroll, st.TapToClick, st.LeftHanded)) |> ignore
                            bump s) ]
                      rowA MSpaceBetween CCenter 8.0
                        [ sumiText fonts 12.5 false p.Text "Tap to Click"
                          sumiToggle p (fun () -> st.TapToClick) (fun () ->
                            inp.Send (InputPrefs.Request.SetPointer (st.PointerSpeedPermille, st.NaturalScroll, not st.TapToClick, st.LeftHanded)) |> ignore
                            bump s) ] ])
        | _ -> empty
    | _ -> empty

let private buildNotifyPane (s: Session) (p: SumiPalette) (_contentW: float) : Element =
    let fonts = s.Fonts
    match s.Caps.Notify with
    | Some nc when nc.IsLive() ->
        let responses = nc.Send Notify.ControlRequest.ListActive
        let mutable dnd = false
        let alerts = ResizeArray<int64 * Notify.Urgency * string>()
        for r in responses do
            match r with
            | Notify.ControlResponse.DndChanged v -> dnd <- v
            | Notify.ControlResponse.Entry (_, _, nid, urg, _, buf) -> alerts.Add (nid, urg, nc.ReadBody buf)
            | _ -> ()
        let rows =
            [ for (nid, urg, body) in alerts do
                let tone =
                    match urg with
                    | Notify.Urgency.Critical -> ToneDanger
                    | Notify.Urgency.Normal -> ToneAccent
                    | Notify.Urgency.Low -> ToneMuted
                yield
                    rowA MSpaceBetween CCenter 8.0
                        [ expanded 1 (sumiText fonts 12.0 false p.Text body)
                          rowA MStart CCenter 6.0
                            [ sumiBadge fonts p tone (match urg with Notify.Urgency.Critical -> "CRIT" | Notify.Urgency.Normal -> "INFO" | Notify.Urgency.Low -> "LOW")
                              sumiButton fonts p BtnSecondary "Dismiss" 68.0 24.0 (fun () ->
                                nc.Send (Notify.ControlRequest.Dismiss nid) |> ignore
                                bump s) ] ] ]
        sumiCard p 16.0 14.0
            (columnA MStart CStretch 10.0
                ([ rowA MSpaceBetween CCenter 8.0
                    [ sumiText fonts 13.0 true p.Text "Do Not Disturb"
                      sumiToggle p (fun () -> dnd) (fun () ->
                        nc.Send (Notify.ControlRequest.SetDoNotDisturb (not dnd)) |> ignore
                        bump s) ]
                   hrule 1.0 p.Hairline ]
                 @ (if rows.IsEmpty then [ sumiText fonts 12.0 false p.TextMuted "No active notifications." ] else rows)))
    | _ -> empty

let private buildCompartmentsPane (s: Session) (p: SumiPalette) (contentW: float) : Element =
    let fonts = s.Fonts
    match s.Caps.Compartment with
    | Some cc when cc.IsLive() ->
        let items =
            cc.Send Compartment.ControlRequest.ListCompartments
            |> List.choose (fun r ->
                match r with
                | Compartment.ControlResponse.Entry (_, _, info, buf) -> Some (info, cc.ReadLabel buf)
                | _ -> None)
        let rows =
            [ for (info, lbl) in items do
                let ratio = if info.MemLimitMiB > 0 then float info.MemUsedMiB / float info.MemLimitMiB else 0.0
                let running = info.State = Compartment.RunState.Running
                yield
                    columnA MStart CStretch 6.0
                        [ rowA MSpaceBetween CCenter 8.0
                            [ rowA MStart CCenter 8.0
                                [ sumiText fonts 12.5 true p.Text lbl
                                  sumiBadge fonts p ToneMuted (compKindName info.Kind) ]
                              rowA MStart CCenter 6.0
                                [ sumiBadge fonts p (if running then ToneGood else ToneWarn)
                                    (if running then "RUNNING" else "PAUSED")
                                  sumiButton fonts p BtnSecondary (if running then "Pause" else "Resume") 68.0 24.0 (fun () ->
                                    cc.Send (if running then Compartment.ControlRequest.Pause info.Id else Compartment.ControlRequest.Resume info.Id) |> ignore
                                    bump s) ] ]
                          sumiProgressBar p (max 160.0 (contentW - 40.0)) 6.0 ratio p.Accent
                          sumiText fonts 11.0 false p.TextMuted
                            ("Memory: " + intStr info.MemUsedMiB + " / " + intStr info.MemLimitMiB + " MiB   |   "
                             + intStr (int info.Vcpus) + " vCPU   |   " + intStr (int info.CpuShares) + " shares")
                          hrule 1.0 p.Hairline ] ]
        sumiCard p 16.0 14.0 (columnA MStart CStretch 10.0 rows)
    | _ -> empty

let private buildStoragePane (s: Session) (p: SumiPalette) (contentW: float) : Element =
    let fonts = s.Fonts
    match s.Caps.Volume with
    | Some vol when vol.IsLive() ->
        let items =
            vol.Send Volume.ControlRequest.ListVolumes
            |> List.choose (fun r ->
                match r with
                | Volume.ControlResponse.Entry (_, _, info, buf) -> Some (info, vol.ReadLabel buf)
                | _ -> None)
        let rows =
            [ for (v, lbl) in items do
                let used = max 0 (v.TotalMiB - v.FreeMiB)
                let ratio = if v.TotalMiB > 0 then float used / float v.TotalMiB else 0.0
                yield
                    columnA MStart CStretch 6.0
                        [ rowA MSpaceBetween CCenter 8.0
                            [ rowA MStart CCenter 8.0
                                [ sumiText fonts 12.5 true p.Text lbl
                                  sumiBadge fonts p ToneMuted (fsName v.Fs)
                                  (if v.Encrypted then sumiBadge fonts p ToneGood "ENCRYPTED" else empty) ]
                              (if v.Removable && v.State = Volume.MountState.Mounted then
                                  sumiButton fonts p BtnDanger "Eject" 60.0 24.0 (fun () ->
                                      vol.Send (Volume.ControlRequest.Eject v.VolumeId) |> ignore
                                      bump s)
                               else
                                  sumiBadge fonts p ToneMuted (if v.State = Volume.MountState.Mounted then "MOUNTED" else "DETACHED")) ]
                          sumiProgressBar p (max 160.0 (contentW - 40.0)) 6.0 ratio p.Accent
                          sumiText fonts 11.0 false p.TextMuted
                            (intStr used + " / " + intStr v.TotalMiB + " MiB used  (" + intStr v.FreeMiB + " MiB free)")
                          hrule 1.0 p.Hairline ] ]
        sumiCard p 16.0 14.0 (columnA MStart CStretch 10.0 rows)
    | _ -> empty

let private buildHardwarePane (s: Session) (p: SumiPalette) (_contentW: float) : Element =
    let fonts = s.Fonts
    match s.Caps.DeviceWatch with
    | Some dw when dw.IsLive() ->
        let devs =
            dw.Send DeviceWatch.WatchRequest.Enumerate
            |> List.choose (fun e ->
                match e with
                | DeviceWatch.WatchEvent.Arrived (id, bus, _, vid, pid, _, buf) ->
                    Some (id, bus, vid, pid, dw.ReadMeta buf)
                | _ -> None)
        let rows =
            [ for (_id, bus, vid, pid, meta) in devs do
                yield
                    rowA MSpaceBetween CCenter 8.0
                        [ rowA MStart CCenter 8.0
                            [ sumiBadge fonts p ToneMuted (busName bus)
                              sumiText fonts 12.0 true p.Text meta ]
                          sumiText fonts 11.0 false p.TextMuted (hex16 vid + ":" + hex16 pid) ] ]
        sumiCard p 16.0 14.0
            (columnA MStart CStretch 8.0
                (rowA MSpaceBetween CCenter 8.0
                    [ sumiText fonts 13.0 true p.Text "Discovered Devices (Read-Only)"
                      sumiBadge fonts p ToneGood (intStr devs.Length + " DEVICES") ]
                 :: hrule 1.0 p.Hairline
                 :: rows))
    | _ -> empty

let private buildUpdatesPane (s: Session) (p: SumiPalette) (_contentW: float) : Element =
    let fonts = s.Fonts
    match s.Caps.Generation with
    | Some gc when gc.IsLive() ->
        let gens =
            gc.Send GenerationControl.Request.ListGenerations
            |> List.choose (fun r ->
                match r with
                | GenerationControl.Response.Entry (_, _, info, buf) -> Some (info, gc.ReadLabel buf)
                | _ -> None)
        let rows =
            [ for (g, lbl) in gens do
                let tone =
                    match g.State with
                    | GenerationControl.GenerationState.Active -> ToneGood
                    | GenerationControl.GenerationState.Staged -> ToneAccent
                    | GenerationControl.GenerationState.TrialPending -> ToneWarn
                    | _ -> ToneMuted
                yield
                    rowA MSpaceBetween CCenter 8.0
                        [ columnA MStart CStretch 2.0
                            [ sumiText fonts 12.5 true p.Text ("Gen #" + intStr g.GenerationId + "  —  " + lbl)
                              sumiText fonts 11.0 false p.TextMuted (intStr (g.SizeKiB / 1024) + " MiB  |  Boots: " + intStr (int g.BootCount)) ]
                          sumiBadge fonts p tone (genStateName g.State) ] ]
        sumiCard p 16.0 14.0
            (columnA MStart CStretch 10.0
                ([ rowA MSpaceBetween CCenter 8.0
                    [ sumiText fonts 13.0 true p.Text "A/B OS Generations"
                      rowA MStart CCenter 6.0
                        [ sumiButton fonts p BtnPrimary "Stage Update" 98.0 26.0 (fun () ->
                            gc.Send (GenerationControl.Request.StageUpdate 43) |> ignore
                            bump s)
                          sumiButton fonts p BtnSecondary "Rollback" 78.0 26.0 (fun () ->
                            gc.Send GenerationControl.Request.Rollback |> ignore
                            bump s) ] ]
                   hrule 1.0 p.Hairline ]
                 @ rows))
    | _ -> empty

let private buildClockPane (s: Session) (p: SumiPalette) (_contentW: float) : Element =
    let fonts = s.Fonts
    match s.Caps.Clock with
    | Some clk when clk.IsLive() ->
        match clk.Send ClockControl.Request.Query with
        | ClockControl.Response.State (st, _, buf) ->
            let tz = clk.ReadTzName buf
            let secDay = int ((st.WallUnixSec + int64 st.TzOffsetMin * 60L) % 86400L)
            let normSec = if secDay < 0 then secDay + 86400 else secDay
            let hh = normSec / 3600
            let mm = (normSec % 3600) / 60
            sumiCard p 16.0 14.0
                (columnA MStart CStretch 10.0
                    [ rowA MSpaceBetween CCenter 8.0
                        [ sumiText fonts 20.0 true p.Text (pad2 hh + ":" + pad2 mm)
                          sumiBadge fonts p (if st.Synced then ToneGood else ToneWarn) (if st.Synced then "NTP SYNCED" else "UNSYNCED") ]
                      sumiText fonts 12.0 false p.TextMuted ("Timezone: " + tz)
                      hrule 1.0 p.Hairline
                      rowA MSpaceBetween CCenter 8.0
                        [ sumiText fonts 12.5 false p.Text "Automatic Network Time (NTP)"
                          sumiToggle p (fun () -> st.NtpEnabled) (fun () ->
                            clk.Send (ClockControl.Request.SetNtp (not st.NtpEnabled)) |> ignore
                            bump s) ] ])
        | _ -> empty
    | _ -> empty

let private buildDetailContent (s: Session) (p: SumiPalette) (cat: Category) (contentW: float) : Element =
    let body =
        match cat with
        | CatNetworkVpn -> buildNetworkVpnPane s p contentW
        | CatBluetooth -> buildBluetoothPane s p contentW
        | CatDisplay -> buildDisplayPane s p contentW
        | CatSound -> buildSoundPane s p contentW
        | CatPower -> buildPowerPane s p contentW
        | CatAppearance -> buildAppearancePane s p contentW
        | CatInput -> buildInputPane s p contentW
        | CatClipboard -> buildClipboardPane s p contentW
        | CatNotifications -> buildNotifyPane s p contentW
        | CatPrivacy -> buildPrivacyPane s p contentW
        | CatCompartments -> buildCompartmentsPane s p contentW
        | CatStorage -> buildStoragePane s p contentW
        | CatHardware -> buildHardwarePane s p contentW
        | CatUpdates -> buildUpdatesPane s p contentW
        | CatClock -> buildClockPane s p contentW

    padXY 22.0 18.0
        (columnA MStart CStretch 12.0
            [ columnA MStart CStretch 4.0
                [ sumiText s.Fonts 18.0 true p.Text (categoryTitle cat)
                  sumiText s.Fonts 11.5 false p.TextMuted (categorySubtitle cat) ]
              hrule 1.0 p.Hairline
              body ])

// ── Top-Level Two-Pane Sumi Layout ───────────────────────────────────────

let private buildRoot (s: Session) : Element =
    let railW = if s.Width >= 720 then 204.0 elif s.Width >= 560 then 164.0 else 134.0
    let detailW = max 240.0 (float s.Width - railW - 1.0)

    dyn (fun () -> s.Revision.Value, s.Selected.Value, (s.Palette.Value).Name) (fun () ->
        let p = s.Palette.Peek()
        let visible = computeVisibleCategories s.Caps
        let selected = s.Selected.Peek()
        let capCount = countLiveCapabilities s.Caps

        let railHeader =
            sizedBox railW 54.0
                (padXY 14.0 10.0
                    (rowA MStart CCenter 10.0
                        [ sumiSealMark p
                          expanded 1
                            (columnA MStart CStretch 2.0
                                [ sumiText s.Fonts 13.5 true p.Text s.Title
                                  sumiText s.Fonts 10.0 false p.TextMuted
                                    (intStr capCount + (if capCount = 1 then " capability" else " capabilities")) ]) ]))

        let railItems =
            [ for cat in visible do
                let isSel = (selected = Some cat)
                yield sumiSidebarItem s.Fonts p railW (categoryIcon cat) (categoryLabel cat) isSel (fun () ->
                    s.ScrollY.Value <- 0.0
                    s.Selected.Value <- Some cat
                    s.Dirty <- true) ]

        let rail =
            widthBox railW
                (filledBox p.RailBg
                    (columnA MStart CStretch 0.0
                        [ railHeader
                          hrule 1.0 p.Hairline
                          sizedBox railW 6.0 empty
                          expanded 1 (columnA MStart CStretch 1.0 railItems) ]))

        let detail =
            match selected with
            | Some cat when List.contains cat visible ->
                scrollView s.ScrollY (buildDetailContent s p cat (detailW - 44.0))
            | _ ->
                center
                    (sumiCard p 20.0 16.0
                        (columnA MStart CCenter 6.0
                            [ sumiText s.Fonts 14.0 true p.Text "No Capabilities Granted"
                              sumiText s.Fonts 11.5 false p.TextMuted
                                "This Settings instance holds no active control-plane capabilities." ]))

        filledBox p.Bg
            (rowA MStart CStretch 0.0
                [ rail
                  vrule 1.0 p.Hairline
                  expanded 1 (filledBox p.Bg detail) ]))

// ── Public Lifecycle & Interaction API ───────────────────────────────────

let private wireRevocationListeners (s: Session) =
    let onRev () = bump s
    let hook opt f = match opt with Some c -> f c onRev | None -> ()
    hook s.Caps.Display (fun (c: DisplayControlCap) fn -> c.OnRevoke fn)
    hook s.Caps.Backlight (fun (c: BacklightCap) fn -> c.OnRevoke fn)
    hook s.Caps.Audio (fun (c: AudioControlCap) fn -> c.OnRevoke fn)
    hook s.Caps.Vpn (fun (c: VpnControlCap) fn -> c.OnRevoke fn)
    hook s.Caps.Wifi (fun (c: WifiControlCap) fn -> c.OnRevoke fn)
    hook s.Caps.Bluetooth (fun (c: BtControlCap) fn -> c.OnRevoke fn)
    hook s.Caps.Battery (fun (c: BatteryCap) fn -> c.OnRevoke fn)
    hook s.Caps.PowerPolicy (fun (c: PowerPolicyCap) fn -> c.OnRevoke fn)
    hook s.Caps.Theme (fun (c: ThemeControlCap) fn -> c.OnRevoke fn)
    hook s.Caps.InputPrefs (fun (c: InputPrefsCap) fn -> c.OnRevoke fn)
    hook s.Caps.Clipboard (fun (c: ClipboardChooserCap) fn -> c.OnRevoke fn)
    hook s.Caps.Notify (fun (c: NotifyControlCap) fn -> c.OnRevoke fn)
    hook s.Caps.GrantAudit (fun (c: GrantAuditCap) fn -> c.OnRevoke fn)
    hook s.Caps.Compartment (fun (c: CompartmentControlCap) fn -> c.OnRevoke fn)
    hook s.Caps.Generation (fun (c: GenerationControlCap) fn -> c.OnRevoke fn)
    hook s.Caps.Volume (fun (c: VolumeControlCap) fn -> c.OnRevoke fn)
    hook s.Caps.DeviceWatch (fun (c: DeviceWatchCap) fn -> c.OnRevoke fn)
    hook s.Caps.Clock (fun (c: ClockControlCap) fn -> c.OnRevoke fn)
    match s.Caps.Theme with
    | Some t ->
        t.OnChange (fun spec ->
            s.Palette.Value <- paletteForMode spec.Mode
            s.Dirty <- true)
    | None -> ()

let create (width: int) (height: int) (title: string) (fonts: SumiFonts) (caps: SettingsCaps) : Instance =
    let visible = computeVisibleCategories caps
    let initialSel = match visible with first :: _ -> Some first | [] -> None
    let session =
        { Width = width
          Height = height
          Title = title
          Fonts = fonts
          Caps = caps
          Selected = signal initialSel
          Revision = signal 0
          Palette = refSignal (initialPalette caps)
          ScrollY = signal 0.0
          Dirty = true }
    wireRevocationListeners session
    createRoot (fun dispose ->
        let root = buildRoot session
        root.OnInvalidate <- Some (fun () -> session.Dirty <- true)
        { Session = session
          Root = root
          Dispose = dispose
          Captured = None
          OriginX = 0.0
          OriginY = 0.0
          Frame = None })

let visibleCategories (inst: Instance) : Category list =
    computeVisibleCategories inst.Session.Caps

let selectedCategory (inst: Instance) : Category option =
    inst.Session.Selected.Peek()

let currentPalette (inst: Instance) : SumiPalette =
    inst.Session.Palette.Peek()

let selectCategory (inst: Instance) (cat: Category) : bool =
    let vis = visibleCategories inst
    if List.contains cat vis then
        inst.Session.ScrollY.Value <- 0.0
        inst.Session.Selected.Value <- Some cat
        inst.Session.Dirty <- true
        true
    else false

let refresh (inst: Instance) : unit =
    bump inst.Session

let private ensureLayout (inst: Instance) =
    inst.Root.Layout(BoxConstraints.tightWH (float inst.Session.Width) (float inst.Session.Height))
    flushLayout ()

let paint (inst: Instance) : Framebuffer =
    let s = inst.Session
    let frame =
        match inst.Frame with
        | Some f when f.W = s.Width && f.H = s.Height -> f
        | _ ->
            let f = Framebuffer.create s.Width s.Height (s.Palette.Peek().Bg)
            inst.Frame <- Some f
            f
    if s.Dirty then
        ensureLayout inst
        Raster.dispatch frame (Clear (s.Palette.Peek().Bg))
        for cmd in inst.Root.Paint(0.0, 0.0) do
            Raster.dispatch frame cmd
        s.Dirty <- false
    frame

let pointerDown (inst: Instance) (x: int) (y: int) : unit =
    ensureLayout inst
    match hitTest inst.Root (float x) (float y) with
    | Some (e, lx, ly) ->
        inst.Captured <- Some e
        inst.OriginX <- float x - lx
        inst.OriginY <- float y - ly
        match e.OnPointer with
        | Some fn -> fn Down lx ly
        | None -> ()
        inst.Session.Dirty <- true
    | None -> ()

let pointerMove (inst: Instance) (x: int) (y: int) : unit =
    match inst.Captured with
    | Some e ->
        match e.OnPointer with
        | Some fn -> fn Move (float x - inst.OriginX) (float y - inst.OriginY)
        | None -> ()
        inst.Session.Dirty <- true
    | None -> ()

let pointerUp (inst: Instance) (x: int) (y: int) : unit =
    match inst.Captured with
    | Some e ->
        inst.Captured <- None
        match e.OnPointer with
        | Some fn -> fn Up (float x - inst.OriginX) (float y - inst.OriginY)
        | None -> ()
        inst.Session.Dirty <- true
    | None -> ()

let scroll (inst: Instance) (x: int) (y: int) (dy: float) : unit =
    ensureLayout inst
    match scrollHitTest inst.Root (float x) (float y) with
    | Some e ->
        match e.OnScroll with
        | Some fn -> fn dy
        | None -> ()
        inst.Session.Dirty <- true
    | None -> ()

let dispose (inst: Instance) : unit =
    inst.Root.OnInvalidate <- None
    inst.Dispose ()
