#!/usr/bin/env bash
# Claimed wave test for fakeusb (track W), run from the repo root.
#  1. model unit tests (descriptors byte-exact vs the references, chapter 9,
#     UVC controls/errors, probe/commit, YUYV bit-exact, MJPEG, mic, IR,
#     privacy, bulk);
#  2. the descriptor-derived format table the Linux verdict compares against;
#  3. if this tree's QEMU has fsc-usb-model (track Q's set): a short Linux
#     oracle run per camera (enum/removable, strict dmesg, formats, captures).
#     Without it the QEMU part is reported and skipped.
set -euo pipefail
ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../../.." && pwd)"
cd "$ROOT"
tools/build/dn build models/usb/Core/Tests/FakeUsb.Core.Tests.fsproj -nodeReuse:false -v q >/dev/null
dotnet models/usb/Core/Tests/bin/Debug/net10.0/FakeUsb.Core.Tests.dll | tail -n 3
python3 -I models/usb/harness/uvc_desc.py | grep -c . >/dev/null
Q="${QEMU_BIN:-$ROOT/models/gpu/qemu/prefix/bin/qemu-system-x86_64}"
if ! "$Q" -device help 2>/dev/null | grep -q '"fsc-usb-model"'; then
    echo "fakeusb: QEMU has no fsc-usb-model yet (pending in track Q's set): Linux oracle skipped"
    exit 0
fi
SO=models/usb/Native/out/libfakeusb_model.so
[[ -r $SO ]] || tools/build/dn publish models/usb/Native/FakeUsb.Native.fsproj -c Release -r linux-x64 -o models/usb/Native/out -nodeReuse:false -v q >/dev/null
rc=0
WORKDIR=models/usb/runs/wave-c270 PROFILE=c270 TESTS="enum formats capture controls" \
    CAPS="YUYV 640 480 30 20,MJPG 1280 720 30 20" models/usb/harness/run_uvc.sh || rc=1
WORKDIR=models/usb/runs/wave-b751 PROFILE=b751 TESTS="enum formats capture controls" \
    CAPS="MJPG 640 480 30 20,@2 GREY 640 360 15 10" models/usb/harness/run_uvc.sh || rc=1
# bulk transport: needs working endpoint wakeups (fsc-usb-model SET_ADDRESS fix)
WORKDIR=models/usb/runs/wave-c270-bulk PROFILE=c270 TRANSPORT=bulk TESTS="enum capture" \
    CAPS="YUYV 320 240 30 10,MJPG 640 480 30 10" models/usb/harness/run_uvc.sh || rc=1
exit $rc
