# fakeusb: emulated USB Video Class cameras

An F# (NativeAOT) model of real UVC webcams. It runs inside QEMU through the
`fsc-usb-model` device (track Q's host core plus `fakegpu/qemu/abi/fsc_usb_model.h`).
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

    WORKDIR=... PROFILE=c270|b751 HC=xhci|ehci TRANSPORT=iso|bulk fakeusb/harness/run_uvc.sh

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

    tools/build/dn build fakeusb/Core/Tests/FakeUsb.Core.Tests.fsproj -nodeReuse:false   # + run: model unit tests
    tools/build/dn publish fakeusb/Native/FakeUsb.Native.fsproj -c Release -r linux-x64 -o fakeusb/Native/out -nodeReuse:false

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
