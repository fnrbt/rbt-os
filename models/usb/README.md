# fakeusb: emulated USB devices, and an xHCI host controller

Two shared libraries come out of this directory:

- `libfakeusb_model.so` (`Native/`): one USB **device** behind QEMU's own host
  controllers (`fsc-usb-model`). Most of this file is about those devices.
- `libfakexhci.so` (`Xhci/Native/`): our own xHCI **host controller**
  (`fsc-pci-model`) with the same device models on its root ports. See
  [xHCI host controller](#xhci-host-controller-xhci).

An F# (NativeAOT) model of real UVC webcams. It runs inside QEMU through the
`fsc-usb-model` device (track Q's host core plus `models/gpu/qemu/abi/fsc_usb_model.h`).
Linux's own drivers judge it: uvcvideo, v4l2-compliance, snd-usb-audio and
usbcore/ACPI.

## Profiles (what was modelled)

| profile | device | role | reference |
|---|---|---|---|
| `c270` | Logitech Webcam C270, 046d:0825, UVC 1.00, USB 2.0 HS | external, hot-pluggable | `refs/c270_lsusb.txt` (verbatim `lsusb -v`), `refs/c270_ctrls.txt` (v4l2-ctl control ranges) |
| `b751` | Chicony 04f2:b751 "Integrated Camera" of the ThinkPad X1 Carbon Gen 10 (ADL), UVC 1.50 RGB + UVC 1.50 IR (Windows Hello) + DFU | built-in, internal port | `refs/laptop_ir_lsusb.txt` (linux-hardware.org probe a3dd4fadf3) |

`refs/SOURCES.txt` lists where each dump came from.

`harness/lsusb2desc.py` rebuilds the descriptors byte for byte from the dumps
into `Core/Profiles/*.gen.fs`. It adds the VC interrupt CS_ENDPOINT
descriptors that lsusb does not print; the rebuilt wTotalLength matches the
reference exactly. Everything else (formats, frames, intervals, units, alt
settings, iso packet ladders) is parsed from those bytes at start-up. The
hw-probe dump anonymises GUIDs. The well-known ones are put back (YUY2, MSXU
1.5, KSMEDIA L8_IR, Realtek XU, MS OS 2.0); two vendor XU GUIDs stay hashed.

What the model implements:

- **Chapter 9**: device, config, string, qualifier, other-speed and BOS
  descriptors; address, configuration, interface/alt, status and features;
  remote wakeup.
- **UVC class requests**:
  - PROBE/COMMIT with GET_CUR/MIN/MAX/DEF/RES/INFO/LEN. Lengths are 26/34/48
    by bcdUVC, with interval negotiation and dwMaxPayloadTransferSize sizing.
  - Camera terminal and processing unit controls with real ranges (C270 from
    the v4l2-ctl dumps), plus the request error code control.
  - Extension units with plausible lengths.
  - Status-interrupt packets for control changes and the B751 privacy
    shutter.
- **Streaming**:
  - Iso (per-alt wMaxPacketSize×mult) or bulk (`--transport bulk`).
  - 12-byte payload headers with FID/EOF/PTS/SCR from one 48 MHz device
    clock (SOF counter included).
  - Frames paced on virtual time; frames are dropped and counted when the
    host does not keep up.
- **Frame content**:
  - YUYV, MJPEG (baseline 4:2:2, Annex K tables, DHT omitted unless
    `--jpeg-dht`, as on real webcams) and GREY (IR).
  - Test pattern (`Core/Pattern.fs`): the frame counter is drawn in pixels
    at the top and bottom (16 cells, bit plus complement). Below that come a
    luma ramp, colour bars and a moving square.
- **C270 microphone (UAC1)**: mute/volume feature unit and sample-rate
  endpoint control. snd-usb-audio applies its real C270 quirk.
- **Ctl commands** (`qom-set /machine/peripheral/<id> ctl "..."`):
  - `unplug` / `plug`;
  - `shutter close|open` (B751: privacy control + interrupt, dark frames);
  - `button press|release`;
  - `wakeup`, `status`.

## Linux oracle

    WORKDIR=... PROFILE=c270|b751 HC=xhci|ehci TRANSPORT=iso|bulk models/usb/harness/run_uvc.sh

This boots the host kernel on q35 with a busybox initrd that holds uvcvideo
(+ snd-usb-audio), v4l2-ctl, v4l2-compliance (pinned v4l-utils .debs,
`harness/deps.sh`) and `uvccap`. `uvccap` is a static capture-and-verify
tool: it decodes MJPEG with libjpeg, checks raw formats bit-exact, then
checks the counters, drops, duplicates, tears, timestamps and PSNR.
`harness/uvc_verdict.py` judges the run:

| check | what it covers |
|---|---|
| enum | speed; `removable` and `connect_type` from the SSDT |
| dmesg-strict | no errors in dmesg |
| bind | uvcvideo bound |
| formats | `--list-formats-ext` matches the descriptors (`uvc_desc.py`) |
| compliance | `v4l2-compliance -s`, 0 failed |
| capture | all `uvccap` runs pass |
| controls | round-trips; B751 privacy shutter |
| unplug | unplug during streaming, then re-enumeration |
| suspend | runtime autosuspend/resume |
| audio | snd-usb-audio bound (C270) |
| model | the model's own lint |

`gen_ssdt_usb.py` writes _UPC/_PLD for the root-hub ports:
- internal port: not user visible, so Linux reports `fixed` / `hardwired`;
- external port: visible, so `removable` / `hotplug`.

qemu-xhci numbers its USB3 ports first, so `_ADR` = port + 4.

Combined VM: `harness/multi/multi.sh ... webcam`.
- Both cameras sit on their own qemu-xhci at 00:0d.0 (00:14.0 belongs to
  xhci-kbd).
- B751 is on internal port 8; C270 is on external port 2.

Accepted Linux-side failure: on the B751, `v4l2-compliance` fails
QUERY_EXT_CTRL with "expected N private controls, got 0". uvcvideo puts the
UVC 1.5 Region-of-Interest controls in the driver-private user range without
using the control framework, so every real camera with ROI fails the same way.
The verdict accepts the failure only when it is the sole one, and cites the
source lines.

QEMU fixes found by this oracle (they are in track Q's QEMU set):
- **hcd-xhci, Stop Endpoint.** A fetched but unfinished TD was skipped on
  restart (xHCI 4.6.9). Linux then logged "Event dma ... not part of TD" at
  every iso stream stop.
- **fsc-usb-model, SET_ADDRESS.** xHCI's Address Device calls
  handle_control directly, without filling setup_buf, so `dev->addr` stayed
  0 and every `usb_wakeup` was dropped. That broke bulk and interrupt
  endpoints.

## Build

    tools/build/dn build models/usb/Core/Tests/FakeUsb.Core.Tests.fsproj -nodeReuse:false   # + run: model unit tests
    tools/build/dn publish models/usb/Native/FakeUsb.Native.fsproj -c Release -r linux-x64 -o models/usb/Native/out -nodeReuse:false

## Gaps

- The MS OS 2.0 descriptor vendor request stalls.
- MSXU metadata is off: the max is 0, as when the Windows driver isn't
  loaded.
- DFU DETACH is a no-op.
- Image controls do not change the pixels.
- High speed only: there are no full-speed descriptors for UHCI/OHCI.
- The B751 control ranges are typical Realtek values; no public v4l2-ctl
  dump exists.
- The C270 VS header says bNumFormats=3 for 2 formats. This is a quirk of the
  reference and is kept.

## UAC2 dock audio (`--profile dock-audio`, track A)

The audio function of the Lenovo ThinkPad USB-C Dock Gen2 (17ef:30d1,
"ThinkPad USB-C Dock Gen2 USB Audio"): a full-speed USB Audio Class 2.0
device with one combo headset jack. It is the second, dissimilar audio
device next to the PCH HD Audio codecs. `Core/Uac2.fs` is its own model
(`Uac2Model`, behind the `IUsbModel` interface that `Native/Host.fs` drives;
cameras are adapted to the same interface). The descriptors are byte-exact
from `refs/thinkpad_dock_gen2_audio_lsusb.txt` (`Profiles/DockAudio.gen.fs`;
`lsusb2desc.py` learned the UAC2 field widths, and its output for the
camera dumps is unchanged).

- **Topology**: clock 40 -> IT 36 (USB streaming, 2 ch) -> FU 37 -> OT 38
  (Headset); clock 39 -> IT 33 (Microphone) -> FU 34 -> OT 35 (USB
  streaming). AS 1 = capture (16-bit mono, EP 0x81, 96 B/ms); AS 2 =
  playback (16-bit or 24-bit stereo, EP 0x01, 384 or 576 B/ms), both iso
  adaptive. AC interrupt EP 0x82; HID interface 3 (EP 0x84, 35 B).
- **Requests**: clock frequency CUR/RANGE (r/w) and validity; feature unit
  mute (master) and per-channel volume CUR/RANGE; terminal connector CUR
  (bNrChannels 0 when the jack is empty). Unsupported selectors STALL.
  There are no requests on AS interfaces or endpoints: their bmControls are 0.
- **Jack**: ctl `jack headset|headphone|none`, or `--jack` at power-on. Each
  terminal whose connector changed posts one UAC2 interrupt data message
  (CUR, CONNECTOR << 8, terminal << 8 | 0). Linux re-reads it into its
  `... Jack` controls.
- **Playback** is checked frame by frame against the pcmpat pattern, either
  16-bit, or 24-bit with the sample in the top bytes. The model logs one
  `uac2: playback ... pattern ok K bad B tail T lead-zero Z packets P
  irregular I measured-rate R` line per stream; an irregular packet holds
  more than rate/1000 frames +-1. **Capture** is paced on the device clock
  and carries the pattern's L channel while a mic is plugged and unmuted,
  silence otherwise.
- **HID**: ctl `button vol-up|vol-down|mute|play` sends report 1 (press,
  release).
- **[DERIVED]** (no dump shows these): the clock RANGEs, the volume RANGEs,
  the HID report descriptor and the serial string.
  - Clock RANGEs: playback 44.1/48/96 kHz and capture 44.1/48 kHz, the
    standard rates that the packet sizes carry at 1 ms (96 frames/ms out,
    48 frames/ms in).
  - Volume RANGEs: playback -64..0 dB in 0.5 dB steps; mic -12..+30 dB in
    0.75 dB steps.
  - HID report descriptor: 56 bytes = wDescriptorLength. It holds consumer
    keys plus a 34-byte vendor report; 1 + 34 = the 35-byte EP 0x84 packet.
- **Gaps**:
  - The dock's hub and its other functions are not modelled: the audio
    device sits directly on an xHCI port.
  - Gain is not applied to the synthetic mic signal (only mute is).
  - No vendor HID protocol.

Linux verdict: multi hook `headset` (`multi/headset`, own xHCI at 00:0d.0,
not together with `webcam`), judged by `harness/uac2_verdict.py`. It checks:

- enumeration at full speed;
- the snd-usb-audio card;
- a clean usb/snd dmesg;
- aplay 48 kHz/16-bit, 96 kHz/24-bit and 44.1 kHz/16-bit, frame-exact at the
  device;
- arecord 48 and 44.1 kHz, frame-exact in the guest (`harness/uac2pat.c`);
- the jack walk headset -> headphone -> none -> headset through the ALSA jack
  controls, relayed over QMP (`harness/uac2_qmp.py`);
- no HWLINT.

## xHCI host controller (`Xhci/`)

An xHCI 1.1 controller (1b36:000d, class 0c0330, 16 KiB BAR0) written against
the specification and judged by the unmodified Linux `xhci_hcd`. QEMU only
supplies the PCI function (`fsc-pci-model`); none of its USB code runs.

    -device fsc-pci-model,model=libfakexhci.so,args=--dev 1:msc --dev 5:msc --dev 6:dock-audio

`Core/XhciOptions.fs` lists the flags. Devices: `msc` (`Core/MassStorage.fs`, a
bulk-only-transport RAM disk, high speed or SuperSpeed), `dock-audio`, `c270`,
`b751`. Ports 1-4 are USB 3 and 5-12 USB 2 by default. `ctl` commands: `status`
and `dev PORT <device command>` (`dev 5 unplug`, `dev 6 button mute`, ...).

What is modelled:

- **Registers**: capability, operational, runtime and doorbell registers;
  legacy-support handoff; USB 3 and USB 2 protocol capabilities; scratchpads;
  32- and 64-byte contexts; save/restore state.
- **Interrupters** (8): multi-segment event rings, Event Ring Full, IMOD, EHB,
  BEI; MSI-X, MSI or INTx.
- **Commands**: enable/disable slot, address device, configure endpoint,
  evaluate context, reset/stop endpoint, set TR dequeue, reset device, no-op.
- **Transfers**: control, bulk, interrupt (one per interval) and isochronous
  (one TD per ESIT; SIA and Frame ID; missed service, underrun, overrun);
  chained TDs, link TRBs, immediate data, Event Data, short packets, halts.
- **Ports**: power, reset, warm reset, suspend/resume, remote wakeup, hot plug.

Rules a driver breaks are logged as `HWLINT xhci:` and fail the run.

Tests:

    tools/build/dn build models/usb/Xhci/Tests/FakeXhci.Tests.fsproj -nodeReuse:false   # + run
    tools/build/dn publish models/usb/Xhci/Native/FakeXhci.Native.fsproj -c Release -r linux-x64 -o models/usb/Xhci/Native/out -nodeReuse:false
    python3 models/usb/Xhci/Tests/native_abi.py      # the .so through its C ABI, no QEMU
    models/usb/run_oracle.sh                         # Linux; vst only, see its header

Gaps: no hubs (route strings), streams, LPM, MFINDEX wrap events, virtualization,
port bandwidth command, PME or debug capability. Bulk TDs complete inside the
doorbell write, so there is no bandwidth model. A command takes 50 us and is
executed at the end of that time, so Command Abort stops the ring before the
queued command rather than in the middle of it.

Known limitation: under KVM on a loaded host the oracle can fail its dmesg check
with "Transfer event for disabled endpoint" and completion code 14 (Ring
Underrun) when an audio stream stops. Linux looks at the endpoint context when it
handles an event, not when the event was sent. In traced runs (`--trace`) the
model raised the interrupt within 25 us of the underrun, Linux started the
Configure Endpoint that drops the endpoint 64-1143 us later, and only handled the
event after that command was done. Nothing else is affected, the check stays
strict, and the default TCG + icount runs do not depend on host load.

Linux behaviour the oracle allows for: snd-usb-audio 7.0 can end a drained
stream without submitting its last URB (`prepare_playback_urb` reports the final
period, which stops the stream, before `snd_complete_urb` gets to submit). With
57600 frames written, usbmon shows 57360 submitted: 5 packets fewer. So the
guest plays silence after the test pattern, and the verdict requires the whole
pattern at the device and exactly the bytes usbmon saw Linux submit.
