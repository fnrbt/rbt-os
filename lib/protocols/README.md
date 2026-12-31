# RBT-OS Capability Contract Suite (`Rbt.Contracts.fsproj`)

`lib/protocols/Rbt.Contracts.fsproj` defines the shared, hardware-agnostic, moving-GC-safe OS ABI compiled identically into the kernel, separately compiled Ring-0 actors, and stock .NET tooling.

Every `*.protocol.fs` file is compiled by `tools/protocol/ProtocolGen`, which generates typed `Codec` modules with:
- 64-byte fixed-frame encoding (up to 13 scalar/enum words + at most one kernel-attached `SharedBuffer` or `Channel<'T>`),
- SHA-256 structural ABI fingerprinting across all referenced records, fieldless enum DUs, and delegated capability interfaces,
- fail-closed bounds checks on every narrow integer, boolean, and enum DU before materializing attachments or invoking providers.

## Protocol Cohesiveness Drives Pipeline Topology

Contracts are intentionally kept **tiny, cohesive, and single-purpose** so that Ring-0 process boundaries, capability attenuation, and GC lifetimes fall out directly from the protocol shapes:

1. **Split control-plane vs data-plane wherever authority or lifetime diverges**:
   - **`Net`**: `ControlRequest`/`ControlResponse` (MAC/MTU/link policy) and `WifiRequest`/`WifiResponse` (Settings radio power, scan, connect, forget) are strictly separated from `Channel<INetData>` (`DataRequest`/`DataEvent` carrying zero-copy `SharedBuffer` frames). A netstack, VM virtio-net backend, or WireGuard tunnel gets only `INetData` with zero link/MTU/Wi-Fi credential authority.
   - **`Bluetooth`**: `ControlRequest`/`ControlResponse` (Settings/Prism radio power, scan, pairing, connect/disconnect, forget) delegates an attenuated per-device `Channel<IBtGattDevice>` (`GattRequest`/`GattResponse`) to apps needing one BLE peripheral without room-scanning or bond-vault rights. Internal HCI/ACL/ISO/BondVault protocols remain private in `BtWire`.
   - **`Audio`**: `ControlRequest`/`ControlResponse` (device caps, sink routing, volume, jack events) delegates an attenuated `Channel<IAudioStream>` (`StreamRequest`/`StreamEvent` carrying zero-copy PCM `SharedBuffer` periods). An app or VM never receives global mixer or routing authority.
   - **`Display`**: `ControlRequest`/`ControlResponse` (connector enumeration, modeset, hotplug) delegates an attenuated `Channel<IDisplayScanout>` (`ScanoutRequest`/`ScanoutEvent` for `Flip`, cursor, and `VBlank`). A compositor receives only its leased output plane, never global modeset or unrelated displays.
   - **`Memory`**: `IMemBudget` (`BudgetRequest`/`BudgetResponse` for hierarchical quota carving, allocation, return, and `PressureHint` ballooning) is separated from `IMemRegion` (`RegionRequest`/`RegionResponse` for slicing, narrowing rights, revocable sub-delegation, and revocation of an existing region).
   - **`Input`**: `Event` (read-only input stream) is separated from `Control` (LED state and capability query).
   - **`Power`**: `PowerEvent` (read-only battery/thermal/EC/sleep notifications) is separated from `ControlRequest`/`ControlResponse` (backlight and sleep transitions).
2. **Align hot data-planes with tiny Cheney GC heaps**:
   - Bulk payloads (frames, packets, PCM periods, disk blocks, firmware blobs, memory regions) always travel out-of-heap as reference-counted `SharedBuffer` attachments.
   - Hot data-plane processes handle one small work unit at a time with near-zero live heap, making `O(live)` Cheney copying fast with zero manual `free` chains.
3. **Zero vendor-specific wire contracts**:
   - Every hardware family speaks one generic contract so producers and consumers are freely interchangeable (e.g., PS/2, USB HID, touchpad, and ACPI buttons all emit `Input.Event` consumed by one seat; HDA, UAC, virtio-snd, and BT audio all speak `Audio`).

## OS Contract Catalog

| Contract | File | Planes / Types | Purpose |
| --- | --- | --- | --- |
| **Input** | `Input.protocol.fs` | `Event` (data), `Control` (control) | Hardware-agnostic keyboard, pointer, scroll, touch, gesture, button, switch, LEDs |
| **Net** | `Net.protocol.fs` | `INetData` / `DataRequest` / `DataEvent` (data), `ControlRequest` / `ControlResponse` (NIC control), `WifiRequest` / `WifiResponse` (Wi-Fi control) | Zero-copy NIC RX/TX frames, MAC/MTU/link info, Wi-Fi scan/connect/radio |
| **Bluetooth** | `Bluetooth.protocol.fs` | `ControlRequest` / `ControlResponse` (Settings control), `IBtGattDevice` / `GattRequest` / `GattResponse` (per-device GATT) | Radio power, discovery, pairing, lifecycle, attenuated BLE GATT access |
| **Audio** | `Audio.protocol.fs` | `IAudioStream` / `StreamRequest` / `StreamEvent` (data), `ControlRequest` / `ControlResponse` (control) | Zero-copy PCM playback/capture streams, routing, volume, jack events |
| **Display** | `Display.protocol.fs` | `IDisplayScanout` / `ScanoutRequest` / `ScanoutEvent` (data), `ControlRequest` / `ControlResponse` (control) | Scanout page flips, hardware cursor, VBlank, modesetting, hotplug |
| **Power** | `Power.protocol.fs` | `PowerEvent` (events), `ControlRequest` / `ControlResponse` (control) | Battery, thermal zones, backlight, sleep targets, EC/ACPI notifications |
| **Memory** | `Memory.protocol.fs` | `IMemRegion` / `RegionRequest` / `RegionResponse`, `IMemBudget` / `BudgetRequest` / `BudgetResponse` | Hierarchical memory budgets, pressure/ballooning, slice/rights/revocation |
| **Graphics** | `Graphics.protocol.fs` + `EnvWindow.protocol.fs` | `Graphics.Request`, `EnvWindow.Response` | Window and recursive compositor surface presentation & events |
| **Block** | `ScopedBlock.protocol.fs` | `Request`, `Response` | Fixed-capacity, scoped 4 KiB zero-copy block views |
| **Cpu** | `Cpu.protocol.fs` | `Request`, `Response` | Attenuable CPU execution & time-budget carving |
| **Device** | `Device.protocol.fs` | `Message` | Scoped register/scalar window access |
| **Environment** | `Environment.protocol.fs` | `Bootstrap`, `Work` | Process capability wiring (`Channel<unit>`) and work lifecycle |
| **Assets** | `Firmware.protocol.fs` + `PackageRead.protocol.fs` | `Request`, `Response` | Scoped read-only firmware blob and package asset reads |

## Migration from Legacy Bespoke `*Wire.fs` Files

Legacy `lib/protocols/*Wire.fs` files are bit-packed 64-bit scalar micro-protocols for `rtActorCall : int64 -> int64` actor state machines. New OS service boundaries and driver migrations standardize onto the generic contracts above:

| Generic Contract | Replaces Legacy Bespoke Wires |
| --- | --- |
| `Input.protocol.fs` | `ButtonWire.fs`, `Ps2Wire.fs`, `UsbHidWire.fs`, `TouchpadWire.fs` |
| `Net.protocol.fs` | `VnetWire.fs` (and future `rtw88`, `tg3`, `brcmfmac`, `usb-nic`, `wireguard`) |
| `Audio.protocol.fs` | `HdaWire.fs` (and `uac`, `virtio-snd`, BT LE Audio, Mic/1) |
| `Display.protocol.fs` | `IntelDisplayWire.fs`, `AmdDisplayWire.fs`, `VirtioGpuWire.fs` (scanout/modeset) |
| `Power.protocol.fs` | `EcWire.fs` (and ACPI power/thermal/battery/backlight) |
| `ScopedBlock.protocol.fs` | `NvmeWire.fs` (block data/namespace views) |
| `Graphics.protocol.fs` | `FrameWire.fs`, `DrawWire.fs`, `WindowWire.fs`, `DeliveryWire.fs`, `SeatWire.fs` |
