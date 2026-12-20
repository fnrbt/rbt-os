#!/usr/bin/env python3
"""Physical acceptance sheet, not a simulator or a claim of hardware support.

Run without arguments to list the tests. On the reference machine, boot Linux
with the lid open, i915 driving the built-in panel and no dock, and run
  python3 scripts/t460_acceptance.py --linux > run.json
Keep the same BIOS settings. Boot the candidate EFI, record its SHA256 and
operator in run.json, and fill each row's observation, verdict (pass/fail)
and evidence (filenames relative to the sheet: capture, log, measurement).
  python3 scripts/t460_acceptance.py --review run.json
Review validates completeness, not authenticity. Keep QEMU and host oracle
results separate. Never perform disk/power-cut tests on the system disk.

Lenovo PSREF: https://psref.lenovo.com/Detail/ThinkPad_T460?M=20FN002JUS
Ports: https://download.lenovo.com/pccbbs/mobiles_pdf/t460_ug_en.pdf
"""
import argparse
import hashlib
import json
from pathlib import Path
import platform
import re
import sys


# Test ID -> setup, action, pass criterion. No presumption about panel vendor,
# physical DDI wiring, or whether a replacement SSD uses SATA or NVMe.
CASES = {
    'boot': 'AC, lid open, no dock. 5 full power-offs and 5 warm reboots; UEFI boots to responsive Home each time. Save boot logs and EFI hash.',
    'gop': 'Internal only. Record pipe, pitch and aperture address; 1920x1080 RGB bars, one-pixel border and moving cursor intact for 10 minutes. No wrap, swapped colors or hangs.',
    'edp': 'Compare Linux EDID, mode, panel power and DPCD link with the handoff. Record eDP PCH brightness log. 100/50/10/50/100% changes in order without flicker or loss of sync.',
    'blank': '20 blank/restore cycles on battery. Panel dark at zero; previous PWM duty and visible image return every time. Capture T9 after gate-off and T8 before gate-on.',
    'pipe-start': 'Lab firmware handoff: GOP memory retained, DBUF/WM and clocks on, trained SST, all transcoders and planes off. Capture before/after registers, cold pipe A latch log and visible native image. A lit GOP handoff is not a pass.',
    'cold-core': 'Lab firmware with display power wells, panel and link off, no lit GOP. Native eDP image after power sequencing and training. Require link and PPS trace; retained-link recovery does not count.',
    'hdmi': 'HDMI monitor at 1080p60 selected in firmware. Compare Linux EDID and mode; verify external HDMI route and visible RGB bars without clipping or audio noise.',
    'mini-dp': 'Native mini-DP to DP sink at 1080p60 (no MST hub). Verify SST route, DPCD lane lock and stable external image for 10 minutes.',
    'hpd': '10 unplug/replug cycles per HDMI and mini-DP. Record HPD and sink detection, no duplicate events after settling. Each reconnect restores image within 5 s; internal panel stays usable. HPD logs alone do not pass.',
    'dual': 'Internal plus external 1080p60, independent changing content for 10 minutes. Disconnect either external cable without losing Home or corrupting panel.',
    'resume': '10 lid-close/suspend/wake cycles each on AC and battery. Verify actual sleep state, image, prior brightness, keyboard and networking after every wake. Repeat with DP attached.',
    'input': 'Built-in keyboard, Fn brightness, TrackPoint, all three buttons, touchpad motion/tap/scroll and palm rejection. Repeat after wake and hotplugging a USB mouse.',
    'ethernet': 'RJ45 DHCP, 100 MiB checksum transfer, 5 cable removals during transfer. Reacquire lease, retry and verify checksum on each reconnect.',
    'wireless': 'Intel 8260: associate to authorized 2.4 and 5 GHz WPA2 networks, DHCP and 100 MiB checksum transfer on each. Verify 5 reconnects after AP and radio toggles.',
    'usb': 'Test all 3 USB ports and a powered hub. Mouse, scratch storage and 720p webcam together; 10 replug cycles without input stalls or stale devices.',
    'storage': 'Identify controller and SSD against Linux. Read existing volume without writes. On scratch media only, write 1 GiB, flush, reboot and verify checksum. SD insert/read/eject 10 times.',
    'audio': 'Play left/right separately, insert/remove headset 5 times, record and replay 30 s of microphone audio. Correct routing, no stuck mute or dropouts.',
    'power': 'Log both batteries and AC transitions against Linux, charge/discharge direction, thermal sensors and fan response during 10 minutes of load. No unexpected shutdown or critical temperature.',
}


def linux_baseline():
    dmi = Path('/sys/class/dmi/id')
    devices = {}
    for dev in sorted(Path('/sys/bus/pci/devices').iterdir()):
        ids = [int((dev / name).read_text(), 16) for name in ('vendor', 'device')]
        devices[dev.name] = '%04x:%04x' % tuple(ids)
    panels = []
    for port in Path('/sys/class/drm').glob('card*-eDP-*'):
        if (port / 'status').read_text().strip() == 'connected':
            panels.append({'connector': port.name, 'edid': (port / 'edid').read_bytes().hex(),
                           'modes': (port / 'modes').read_text().splitlines()})
    return {'product': (dmi / 'product_name').read_text().strip(),
            'bios': (dmi / 'bios_version').read_text().strip(), 'linux': platform.release(),
            'gpu_driver': Path('/sys/bus/pci/devices/0000:00:02.0/driver').resolve(strict=True).name,
            'pci': devices, 'panels': panels}


def validate(baseline):
    pci = baseline['pci']
    if baseline['product'] != '20FN002JUS' or not baseline['bios'] or not baseline['linux']:
        raise ValueError('reference 20FN002JUS, BIOS and Linux versions required')
    if pci.get('0000:00:02.0') != '8086:1916' or baseline['gpu_driver'] != 'i915':
        raise ValueError('expected HD 520 with i915')
    if not re.fullmatch('8086:9d[0-7][0-9a-f]', pci.get('0000:00:1f.0', '')):
        raise ValueError('expected Sunrise Point LP PCH')
    if not {'8086:24f3', '8086:24f4'}.intersection(pci.values()):
        raise ValueError('expected Intel 8260')
    panel, = baseline['panels']
    edid = bytes.fromhex(panel['edid'])
    if (not edid.startswith(bytes.fromhex('00ffffffffffff00')) or len(edid) % 128 or
            len(edid) != (edid[126] + 1) * 128 or
            any(sum(edid[i:i+128]) % 256 for i in range(0, len(edid), 128))):
        raise ValueError('incomplete or invalid panel EDID')
    if '1920x1080' not in panel['modes']:
        raise ValueError('reference FHD panel mode absent')


def review(path):
    sheet = json.loads(path.read_text())
    validate(sheet['baseline'])
    if not sheet['operator'].strip() or not re.fullmatch('[0-9a-f]{64}', sheet['efi_sha256']):
        raise ValueError('operator and candidate EFI SHA256 required')
    complete = True
    for name, criterion in CASES.items():
        row = sheet['tests'][name]
        status = row['verdict']
        if status not in ('pass', 'fail', 'unverified') or row['criterion'] != criterion:
            raise ValueError(f'{name}: invalid verdict or changed criteria')
        evidence = row['evidence']
        if status != 'unverified':
            if not row['observation'].strip() or not isinstance(evidence, list) or not evidence:
                raise ValueError(f'{name}: observation and evidence required')
            for filename in evidence:
                item = path.parent / filename
                if not item.is_file() or not item.stat().st_size:
                    raise ValueError(f'{name}: missing evidence {filename}')
                with item.open('rb') as f:
                    print(name, filename, hashlib.file_digest(f, 'sha256').hexdigest())
        print(f'{name}: operator-reported {status}')
        complete &= status == 'pass'
    return 0 if complete else 1


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    group = parser.add_mutually_exclusive_group()
    group.add_argument('--linux', action='store_true', help='collect reference inventory and create a blank sheet on stdout')
    group.add_argument('--review', type=Path, help='check a completed sheet and hash its evidence')
    args = parser.parse_args()
    if args.review:
        return review(args.review)
    if args.linux:
        baseline = linux_baseline()
        validate(baseline)
        tests = {k: dict(criterion=v, observation='', verdict='unverified', evidence=[]) for k, v in CASES.items()}
        print(json.dumps(dict(baseline=baseline, operator='', efi_sha256='', tests=tests), indent=2))
    else:
        for name, criterion in CASES.items():
            print(f'{name:12} UNVERIFIED  {criterion}')
    return 0


if __name__ == '__main__':
    try:
        sys.exit(main())
    except (OSError, ValueError, KeyError, TypeError) as error:
        sys.exit(f'T460 evidence error: {error}')
