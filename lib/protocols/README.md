# RBT-OS Capability Contract Suite (`Rbt.Contracts.fsproj`)

`lib/protocols/Rbt.Contracts.fsproj` defines the shared, hardware-agnostic, moving-GC-safe OS ABI compiled identically into the kernel, separately compiled Ring-0 actors, and stock .NET tooling.

Every `*.protocol.fs` file is compiled by `tools/protocol/ProtocolGen`, which generates typed `Codec` modules with:
- 64-byte fixed-frame encoding (up to 13 scalar/enum words + at most one kernel-attached `SharedBuffer` or `Channel<'T>`),
- SHA-256 structural ABI fingerprinting across all referenced records, fieldless enum DUs, and delegated capability interfaces,
- fail-closed bounds checks on every narrow integer, boolean, and enum DU before materializing attachments or invoking providers.

## Protocol Cohesiveness Drives Pipeline Topology

Contracts are intentionally **tiny, cohesive, and split by authority** so that Ring-0 process boundaries, capability attenuation, and GC lifetimes fall out directly from the protocol shapes:

1. **Split control-plane vs data-plane wherever authority or lifetime diverges**:
   - **Network (`Net`)**: `ControlRequest`/`ControlResponse` (MAC/MTU/link policy + strictly monotonic `Attenuate(NetPolicy)` returning a CIDR/port/proto/DNS/offline-scoped `Channel<INetData>`) and `WifiRequest`/`WifiResponse` (Settings radio power, scan, connect, forget) are strictly separated from `INetData` (`DataRequest`/`DataEvent` carrying zero-copy `SharedBuffer` frames). A VPN (e.g. WireGuard) is simply a normal process consuming an attenuated `Net` cap (UDP to its peer endpoint only) and serving `Net` downstream — giving an automatic zero-leak kill switch and free multi-hop composition without global firewall hacks.
   - **Bluetooth (`Bluetooth`)**: `ControlRequest`/`ControlResponse` (Settings/Prism radio power, discovery, pairing, connect/disconnect, forget) delegates an attenuated per-device `Channel<IBtGattDevice>` (`GattRequest`/`GattResponse`) to apps needing one BLE peripheral without room-scanning or bond-vault rights. Internal HCI/ACL/ISO/BondVault protocols remain private in `BtWire`.
   - **Audio (`AudioStream` + `AudioControl`)**: `AudioStream` (`IAudioStream` / `Request` / `Event` carrying zero-copy PCM `SharedBuffer` rings) is split from `AudioControl` (endpoint discovery, default routing, master volume, per-stream mixer gain). Apps/VMs get only an `AudioStream`; Settings gets only `AudioControl` and never sees raw PCM or microphone audio.
   - **Display (`Display` + `Graphics`)**: `Display.ControlRequest`/`ControlResponse` (connector enumeration, modeset, hotplug) delegates an attenuated `Channel<IDisplayScanout>` (`ScanoutRequest`/`ScanoutEvent` for `Flip`, cursor, and `VBlank`). A compositor receives only its leased output plane, never global modeset or unrelated displays.
   - **Power (`Battery` + `Backlight` + `PowerPolicy`)**: Split into three tiny authority-scoped caps — read-only `Battery` telemetry for status bars, per-panel attenuated `Backlight` brightness (`permille`), and `PowerPolicy` (profile, sleep targets, EC/ACPI platform events).
   - **Memory (`Memory`)**: `IMemBudget` (`BudgetRequest`/`BudgetResponse` for hierarchical quota carving, allocation, return, and `PressureHint` ballooning) is separated from `IMemRegion` (`RegionRequest`/`RegionResponse` for slicing, narrowing rights, revocable sub-delegation, and revocation of an existing region).
   - **Input (`Input` + `InputPrefs`)**: `Input.Event` (hot read-only input stream) is isolated from `Input.Control` (LEDs/caps) and from `InputPrefs` (layout, repeat, pointer speed, natural scroll, tap-to-click) so Settings cannot eavesdrop on keystrokes.
   - **Daily-Driver Settings (`ClockControl`, `GrantAudit`, `GenerationControl`, `Theme`, `Notify`, `Volume`, `Vpn`, `Compartment`, `DeviceWatch`, `Clipboard`)**: Every OS service cleanly splits read/write or client/chooser authority — e.g., `GrantAudit` revokes grants without holding Camera/Mic/Vfs, `Clipboard` separates blind `Client` offer/paste from the trusted Powerbox `Chooser` (which masks `Secret` previews), `DeviceWatch` separates read-only bus/class-attenuable discovery from supervisor-only `Bind`, `Theme` separates `ThemeRead` from `ThemeControl`, `Notify` separates write-only `NotifyPost` from `NotifyControl`, `Volume` ejects cleanly by revoking VfsScopes, `Vpn` is strictly Settings control-plane only (`ListTunnels`/`SetEnabled`/`AddPeer`/`RemovePeer` over composable `Net` caps), and `Compartment` controls VM/app budgets without inspecting private memory.
2. **Align hot data-planes with tiny Cheney GC heaps**:
   - Bulk payloads (frames, packets, PCM rings, disk blocks, firmware blobs, memory regions) always travel out-of-heap as reference-counted `SharedBuffer` attachments.
   - Hot data-plane processes handle one small work unit at a time with near-zero live heap, making `O(live)` Cheney copying fast with zero manual `free` chains.
3. **Zero vendor-specific wire contracts**:
   - Every hardware family speaks one generic contract so producers and consumers are freely interchangeable (e.g., PS/2, USB HID, touchpad, and ACPI buttons all emit `Input.Event` consumed by one seat; HDA, UAC, virtio-snd, and BT audio all speak `AudioStream`/`AudioControl`).

## OS Contract Catalog

| Family | Files | Planes / Authority Scope | Purpose |
| --- | --- | --- | --- |
| **Input** | `Input.protocol.fs`, `InputPrefs.protocol.fs` | `Input.Event` (data), `Input.Control` (LEDs/caps), `InputPrefs` (user prefs) | Hardware-agnostic keyboard, pointer, scroll, touch, gesture, button, switch, prefs |
| **Network** | `Net.protocol.fs` | `INetData` / `Data*` (data), `Control*` (NIC), `Wifi*` (Wi-Fi Settings) | Zero-copy NIC RX/TX frames, MAC/MTU/link policy, Wi-Fi scan/connect/radio |
| **Bluetooth** | `Bluetooth.protocol.fs` | `Control*` (Settings/Prism), `IBtGattDevice` / `Gatt*` (per-device BLE) | Radio power, discovery, pairing, lifecycle, attenuated BLE GATT access |
| **Audio** | `AudioStream.protocol.fs`, `AudioControl.protocol.fs` | `AudioStream` (zero-copy PCM data), `AudioControl` (routing/mixer) | PCM playback/capture streams, endpoint discovery, default sink, volume, jack events |
| **Display** | `Display.protocol.fs` | `IDisplayScanout` / `Scanout*` (data), `Control*` (modeset/hotplug) | Scanout page flips, hardware cursor, VBlank, modesetting, hotplug |
| **Power** | `Battery.protocol.fs`, `Backlight.protocol.fs`, `PowerPolicy.protocol.fs` | Read-only telemetry, per-panel brightness, profile/sleep/EC events | Battery status, panel brightness, power profiles, S0ix/S3/S4/poweroff |
| **Memory** | `Memory.protocol.fs` | `IMemBudget` / `Budget*` (quota tree), `IMemRegion` / `Region*` (region) | Hierarchical memory budgets, pressure/ballooning, slice/rights/revocation |
| **System Settings** | `ClockControl.protocol.fs`, `GrantAudit.protocol.fs`, `GenerationControl.protocol.fs` | Clock/TZ/NTP, Privacy grant revocation, Atomic OS generations | Daily-driver Settings controls without ambient hardware/media authority |
| **Discovery (`udev`)** | `DeviceWatch.protocol.fs` | `Watch*` (read-only bus/class-attenuable), `Bind*` (supervisor ONLY) | Hardware hotplug enumeration and scoped `Device` channel minting/revocation |
| **Desktop UX** | `Clipboard.protocol.fs`, `Theme.protocol.fs`, `Notify.protocol.fs` | `Client`/`Chooser` (secret-masked), `Read`/`Control`, `Post`/`Control` | Capability-gated zero-copy clipboard, appearance prefs, desktop notifications |
| **Storage & Isolation** | `Volume.protocol.fs`, `Vpn.protocol.fs`, `Compartment.protocol.fs` | `VolumeControl`, `VpnControl` (control-only), `CompartmentControl` | Volume mount/eject (revoking VfsScopes), VPN tunnel UI over `Net` caps, VM/app budgets |
| **Graphics** | `Graphics.protocol.fs`, `EnvWindow.protocol.fs` | `Graphics.Request`, `EnvWindow.Response` | Window and recursive compositor surface presentation & events |
| **Block** | `ScopedBlock.protocol.fs` | `Request`, `Response` | Fixed-capacity, scoped 4 KiB zero-copy block views |
| **Cpu** | `Cpu.protocol.fs` | `Request`, `Response` | Attenuable CPU execution & time-budget carving |
| **Device** | `Device.protocol.fs` | `Message` | Scoped register/scalar window access |
| **Environment** | `Environment.protocol.fs` | `Bootstrap`, `Work` | Process capability wiring (`Channel<unit>`) and work lifecycle |
| **Assets** | `Firmware.protocol.fs`, `PackageRead.protocol.fs` | `Request`, `Response` | Scoped read-only firmware blob and package asset reads |

## Migration from Legacy Bespoke `*Wire.fs` Files

Legacy `lib/protocols/*Wire.fs` files are bit-packed 64-bit scalar micro-protocols for `rtActorCall : int64 -> int64` actor state machines. New OS service boundaries and driver migrations standardize onto the generic contracts above:

| Generic Contract | Replaces Legacy Bespoke Wires |
| --- | --- |
| `Input.protocol.fs` | `ButtonWire.fs`, `Ps2Wire.fs`, `UsbHidWire.fs`, `TouchpadWire.fs` |
| `Net.protocol.fs` | `VnetWire.fs` (and `rtw88`, `tg3`, `brcmfmac`, `usb-nic`, `wireguard`) |
| `AudioStream.protocol.fs` + `AudioControl.protocol.fs` | `HdaWire.fs` (and `uac`, `virtio-snd`, BT LE Audio, Mic/1) |
| `Display.protocol.fs` | `IntelDisplayWire.fs`, `AmdDisplayWire.fs`, `VirtioGpuWire.fs` (scanout/modeset) |
| `Battery.protocol.fs` + `Backlight.protocol.fs` + `PowerPolicy.protocol.fs` | `EcWire.fs` (and ACPI power/thermal/battery/backlight) |
| `ScopedBlock.protocol.fs` | `NvmeWire.fs` (block data/namespace views) |
| `Graphics.protocol.fs` | `FrameWire.fs`, `DrawWire.fs`, `WindowWire.fs`, `DeliveryWire.fs`, `SeatWire.fs` |
