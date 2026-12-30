#!/usr/bin/env python3
"""Physical acceptance sheet for an HP Pavilion All-in-One 24-xa0xxx (i7-9700T, touch).

This is not a simulator or a claim of hardware support. The exact SKU and
devices are unknown, so nothing is matched against expected IDs.

The only step to run now is the read-only inventory, as an ordinary user (not
root) in the Pavilion's already running Linux. It prints to stdout:
  python3 scripts/pavilion_acceptance.py --linux
Without arguments, the script lists the test criteria and reads no machine data.
The criteria are for a future lab session that needs its own authorization;
nothing here authorizes booting, writing, imaging or hardware work. The EFI hash,
observations and evidence stay blank and every verdict stays unverified until
then. The inventory never passes a test.

Reading the baseline:
  null            missing, unreadable or malformed: unknown, not absent
  "none"          the parent was readable and has no such driver, group or ancestor
  [] or {}        the listing was readable and had no recognized entries
  "unrecognized"  a value was present but is withheld because it is not allowlisted
  "mixed"         logical CPUs disagree, or only some reported the value
For a driver, null means the binding is unknown, "none" that nothing is bound and
"unrecognized" that a driver is bound but not in DRIVERS. None of these, nor a
listed name, says whether RBT supports the device.

PCI class 01xxxx is storage, 0200xx Ethernet, 0280xx other network (often Wi-Fi),
03xxxx display and 04xxxx audio. USB interface class 0e is video, e0 wireless.
USB keys use port:configuration.interface. The class and alternate setting are
the ones active in Linux. For example, UAS (08:06:62) on alternate 1 does not
tell us whether alternate 0 offers bulk-only storage (08:06:50) for RBT.
Connector type does not identify the built-in panel. Connector modes are advertised
resolutions, not the active Linux mode or the GOP mode. CPU flags, DMAR and IOMMU
groups show what this Linux boot exposed, not how firmware is configured.

direct_multitouch means type-B evidence: a direct, non-pointer input with slots,
positions and tracking IDs. Neither the transport nor hid-multitouch implies it,
and false does not rule out a touchscreen using another protocol.

logical_block_size is in bytes. RBT's AHCI driver accepts only 512-byte logical
sectors. No disk field implies that a disk can be passed through to a VM.

Only cached /proc and /sys metadata is read. Serial numbers, network addresses,
EDID, device names and media are not. Keep future evidence equally private: leave
out or redact people, voices, serial numbers, addresses, network names and
credentials, including in logs and photos.
"""
import argparse
import json
import os
from pathlib import Path
import re
import sys


SCOPE = ('Future lab criteria only, each needing separate authorization. '
         'These are not steps to run now and do not authorize any work.')

# Test ID -> setup, action, pass criterion, all subject to SCOPE. Device identities come from the baseline.
CASES = {
    'boot': 'AC power, no external display. 5 full power-offs and 5 warm reboots through UEFI; responsive Home on the internal panel within 2 minutes each time. Save redacted boot logs and EFI hash.',
    'gop': 'Internal panel on the UEFI framebuffer only. Record the mode, pitch and aperture GOP reports, not a baseline mode; RGB bars, one-pixel border and moving cursor intact for 10 minutes. This does not pass the native display test.',
    'native-display': 'Native GPU driver, not GOP. Log the connector, link training and a native mode set at a resolution the panel advertises; the baseline does not show which mode Linux had active. RGB bars, border and moving cursor intact for 10 minutes. A retained or lit GOP image is not a pass.',
    'brightness': 'Native display active. Record the Linux backlight type and range. 100/50/10/50/100% changes are visible, in order and without flicker; 10 blank/restore cycles return the prior level.',
    'touchscreen': 'Finger directly on the internal panel, no touchpad or mouse. Tap 4 corners and centre: each hits its 1 cm target. Hold and move 2 fingers for 10 s: 2 separate tracked contacts, both released on lift. Repeat after 5 reboots.',
    'storage': 'Discovery only, no media reads, writes, mounts or formatting. Match every storage controller and attached disk to the Linux PCI/USB topology on 5 boots. Reset or timeout errors fail.',
    'ethernet': 'Built-in RJ45 on an authorized network; do not collect addresses. DHCP and 100 MiB in-memory checksum transfer, then 5 cable removals. Link and lease return within 30 s and a repeated transfer matches each time.',
    'wireless': 'Built-in Wi-Fi, Ethernet unplugged. Join only an authorized WPA2 network, on each band the adapter supports; do not collect addresses or network names. DHCP and 100 MiB in-memory checksum transfer on each. 5 reconnects succeed within 60 s.',
    'speakers': 'Built-in speakers, nothing plugged in. Left-only then right-only tone comes from the correct side; 5 minutes of playback at moderate volume without dropouts, on 3 boots.',
    'microphone': 'Consent of everyone nearby, nobody speaking, external inputs unplugged. Capture 30 s of a test tone on the built-in microphone in memory, replay and discard it: correct pitch and speed, no dropouts. Muted capture is silent. Repeat 3 times.',
    'webcam': 'Consent of everyone nearby, nobody in view, any shutter or pop-up open. Point the built-in camera at a test chart and view it live for 5 minutes without recording: correctly oriented and colored. 5 stop/start cycles succeed.',
    'usb': 'Try each external port with a mouse and, where rated, a SuperSpeed device; record port and negotiated speed. 10 replug cycles per port enumerate within 5 s without stale devices or loss of built-in USB devices. For composite HID/storage, compare each configuration, interface and alternate setting; verify independent input and storage discovery without media access. A changed configuration or storage interface must not retain the previous media generation.',
    'acpi': 'Compare table signatures with Linux and log parse errors. One power-button event is delivered once; 5 software power-offs remove power and 5 software reboots return to firmware.',
    'smp': 'Compare the online logical CPU count with Linux. A pinned checksum workload runs on every CPU for 10 minutes with correct results and no stalls, on 3 boots.',
    'vmx-ept': 'Separate from VT-d; no media writes or device passthrough. Record VMX and EPT capability MSRs and the firmware lock state from the candidate. Start and stop a minimal memory-only EPT-backed guest 10 times on every CPU, with the expected exit and an intentional guest EPT violation caught. CPU flags alone are not a pass.',
    'vt-d': 'Separate from VMX/EPT. Passive review only: no active DMA test, passthrough or media writes. Check that the DMAR topology is one os/vtd.fs supports (one segment-0 DRHD, no RMRR), then review reserved regions and the candidate\'s logged translation and isolation state. A normal boot, DMAR or IOMMU groups alone are not a pass.',
}

# Driver names reach the output only from this list. It is not a list of expected or supported hardware.
DRIVERS = frozenset('''
    ahci ata_piix nvme vmd sdhci-pci rtsx_pci rtsx_usb usb-storage uas
    i915 xe nouveau nvidia amdgpu radeon
    e1000e igb igc r8169 alx atlantic tg3 r8152 ax88179_178a cdc_ether cdc_ncm
    iwlwifi ath9k ath10k_pci ath11k_pci brcmfmac mt7921e
    rtw_8723de rtw_8821ce rtw_8822be rtw_8822ce rtw88_8723de rtw88_8821ce rtw88_8822be rtw88_8822ce
    rtl8723de rtl8821ce rtw88_pci rtw89_8852ae
    snd_hda_intel sof-audio-pci-intel-cnl snd-usb-audio snd_hda_codec_generic snd_hda_codec_hdmi
    snd_hda_codec_realtek snd_hda_codec_conexant snd_hda_codec_alc269 snd_hda_codec_intelhdmi
    xhci_hcd xhci-pci ehci-pci hub usbhid uvcvideo btusb usbtouchscreen
    i2c_hid_acpi hid-generic hid-multitouch hid-elan hid-logitech-dj hid-logitech-hidpp hid-sensor-hub wacom
    pcieport intel-lpss i801_smbus mei_me intel_pch_thermal proc_thermal intel-spi vfio-pci
'''.split())
ACPI_TABLES = ('APIC', 'BGRT', 'DMAR', 'DSDT', 'FACP', 'FACS', 'HPET', 'MCFG')
HID_BUSES = {'0003': 'usb', '0005': 'bluetooth', '0018': 'i2c'}

PCI = re.compile(r'[0-9a-f]{4,5}:[0-9a-f]{2}:[0-9a-f]{2}\.[0-7]')
USB_PORT = r'[0-9]{1,3}-[0-9]{1,3}(?:\.[0-9]{1,3}){0,6}'
USB_DEVICE = re.compile(rf'usb[0-9]{{1,3}}|{USB_PORT}')
USB_INTERFACE = re.compile(rf'{USB_PORT}:[0-9]{{1,3}}\.[0-9]{{1,3}}')
HID = re.compile(r'([0-9A-F]{4}):([0-9A-F]{4}):([0-9A-F]{4})\.[0-9A-F]{4,8}')
INPUT = re.compile(r'input[0-9]{1,6}')
CONNECTOR = re.compile(r'card[0-9]{1,3}-(?:eDP|DP|HDMI-A|HDMI-B|DVI-I|DVI-D|DVI-A|VGA|LVDS|DSI|Virtual|Unknown)-[0-9]{1,3}')
BACKLIGHT = re.compile(r'(intel_backlight|acpi_video[0-9]{1,2}|(?:amdgpu_bl|nvidia_|nv_backlight|radeon_bl)[0-9]{0,2})')
CODEC = re.compile(r'hdaudioC[0-9]{1,2}D[0-9]{1,2}|ehdaudio[0-9]{1,2}D[0-9]{1,2}')
DISK = re.compile(r'sd[a-z]{1,2}|nvme[0-9]{1,3}n[0-9]{1,3}|mmcblk[0-9]{1,3}|sr[0-9]{1,2}')
GROUP = re.compile(r'[0-9]{1,5}')

MODEL = re.compile(r'(HP Pavilion All-in-One 24-xa0(?:xxx|[0-9]{3}[a-z]{0,2}))')
SKU = re.compile(r'([0-9][0-9A-Z]{2}[0-9]{2}[A-Z]{2}#[0-9A-Z]{3})')
CPU = re.compile(r'Intel\(R\) Core\(TM\) (i[3579]-[0-9]{4,5}[A-Z]{0,2}) CPU(?: @ [0-9]\.[0-9]{2}GHz)?')
KERNEL = re.compile(r'([0-9]{1,2}\.[0-9]{1,3})(?:[^0-9].*)?')


def natural(name):
    return [int(part) if i % 2 else part for i, part in enumerate(re.split('([0-9]+)', name))]


def recognized(text, pattern):
    """Return the allowlisted part of a free-form value, never the value itself."""
    if text is None:
        return None
    match = pattern.fullmatch(text)
    return match.group(1) if match else 'unrecognized'


class Metadata:
    """Read-only access confined to root/sys and root/proc. Any failure is None, without its message."""
    def __init__(self, root):
        self.root = Path(root).resolve()

    def resolve(self, path):
        try:
            target = (self.root / path).resolve(strict=True)
            return target if target.relative_to(self.root).parts[0] in ('sys', 'proc') else None
        except (OSError, RuntimeError, ValueError, IndexError):  # RuntimeError: symlink loop before 3.13
            return None

    def text(self, path):
        target = self.resolve(path)
        try:
            return target.read_bytes().decode('ascii').strip() if target else None
        except (OSError, UnicodeDecodeError):
            return None

    def entries(self, path):
        target = self.resolve(path)
        try:
            return os.listdir(target) if target else None
        except OSError:
            return None

    def contains(self, path, name):
        names = self.entries(path)
        return None if names is None else name in names

    def table(self, path, pattern, describe):
        names = self.entries(path)
        if names is None:
            return None
        return {name: describe(f'{path}/{name}') for name in sorted(filter(pattern.fullmatch, names), key=natural)}

    def choice(self, path, allowed):
        value = self.text(path)
        return value if value in allowed else None

    def number(self, path):
        value = self.text(path)
        return int(value) if value and re.fullmatch('[0-9]{1,9}', value) else None

    def boolean(self, path):
        return {'0': False, '1': True}.get(self.text(path))

    def hexes(self, path, names, digits):
        """Join hex attributes such as vendor:device in lowercase; None unless all are well formed."""
        pattern = f'(?:0x)?([0-9a-fA-F]{{{digits}}})'
        values = [re.fullmatch(pattern, self.text(f'{path}/{name}') or '') for name in names]
        return ':'.join(value.group(1).lower() for value in values) if all(values) else None

    def linked(self, path, name):
        """Return the name a symlink points to, or 'none' if a readable directory lacks it."""
        present = self.contains(path, name)
        if not present:
            return None if present is None else 'none'
        target = self.resolve(f'{path}/{name}')
        return target.name if target else None

    def driver(self, path):
        name = self.linked(path, 'driver')
        return name if name is None or name == 'none' or name in DRIVERS else 'unrecognized'

    def ancestor(self, path, pattern):
        """Return the nearest sysfs ancestor matching pattern, or 'none'."""
        target = self.resolve(path)
        if target is None:
            return None
        parts = target.relative_to(self.root).parts
        return next((part for part in reversed(parts) if pattern.fullmatch(part)), 'none')

    def origin(self, path):
        return {'pci': self.ancestor(path, PCI), 'usb_interface': self.ancestor(path, USB_INTERFACE)}


def identity(data):
    dmi = 'sys/class/dmi/id'
    vendor = recognized(data.text(f'{dmi}/sys_vendor'), re.compile('(HP)'))
    return {'vendor': vendor, 'product': recognized(data.text(f'{dmi}/product_name'), MODEL),
            'sku': recognized(data.text(f'{dmi}/product_sku'), SKU) if vendor == 'HP' else None,
            'linux': recognized(data.text('proc/sys/kernel/osrelease'), KERNEL)}


def agree(values):
    values = list(values)
    if not values:
        return None
    return values[0] if all(value == values[0] for value in values) else 'mixed'


def cpu_count(text):
    """Count a kernel CPU list such as 0-3,6."""
    cpus = set()
    for part in (text or '').split(','):
        match = re.fullmatch('([0-9]{1,5})(?:-([0-9]{1,5}))?', part)
        if not match:
            return None
        first, last = int(match.group(1)), int(match.group(2) or match.group(1))
        if last < first:
            return None
        cpus.update(range(first, last + 1))
    return len(cpus)


def processor(data):
    cpus = []
    for block in re.split(r'\n\s*\n', data.text('proc/cpuinfo') or ''):
        pairs = (line.partition(':') for line in block.splitlines())
        fields = {key.strip(): value.strip() for key, colon, value in pairs if colon}
        if 'processor' in fields:
            cpus.append(fields)

    def number(cpu, field):
        value = cpu.get(field, '')
        return int(value) if re.fullmatch('[0-9]{1,4}', value) else None

    def flag(cpu, name):
        return name in cpu['flags'].split() if cpu.get('flags') else None

    def ept(cpu):
        # Linux may omit "vmx flags" (old kernel, or VMX unavailable). Then no ept flag means unknown.
        if flag(cpu, 'ept'):
            return True
        return 'ept' in cpu['vmx flags'].split() if cpu.get('vmx flags') else None

    system = 'sys/devices/system/cpu'
    return {'model': agree(recognized(cpu.get('model name'), CPU) for cpu in cpus),
            'family_model_stepping': [agree(number(cpu, field) for cpu in cpus)
                                      for field in ('cpu family', 'model', 'stepping')],
            'online': cpu_count(data.text(f'{system}/online')),
            'present': cpu_count(data.text(f'{system}/present')),
            'hypervisor': agree(flag(cpu, 'hypervisor') for cpu in cpus),
            'vmx': agree(flag(cpu, 'vmx') for cpu in cpus),
            'ept': agree(ept(cpu) for cpu in cpus)}


def firmware(data):
    tables = data.entries('sys/firmware/acpi/tables')
    return {'uefi_boot': data.contains('sys/firmware', 'efi'),
            'uefi_bits': data.number('sys/firmware/efi/fw_platform_size'),
            'acpi_tables': {name: None if tables is None else name in tables for name in ACPI_TABLES}}


def pci_devices(data):
    def group(path):
        name = data.linked(path, 'iommu_group')
        return name if name == 'none' or GROUP.fullmatch(name or '') else None

    return data.table('sys/bus/pci/devices', PCI, lambda path: {
        'id': data.hexes(path, ('vendor', 'device'), 4),
        'subsystem': data.hexes(path, ('subsystem_vendor', 'subsystem_device'), 4),
        'class': data.hexes(path, ('class',), 6), 'revision': data.hexes(path, ('revision',), 2),
        'driver': data.driver(path), 'iommu_group': group(path)})


def usb_devices(data):
    """Return devices keyed by port path, so 1-4.2 is port 2 of the hub at 1-4."""
    directory = 'sys/bus/usb/devices'
    devices = data.table(directory, USB_DEVICE, lambda path: {
        'id': data.hexes(path, ('idVendor', 'idProduct'), 4),
        'class': data.hexes(path, ('bDeviceClass', 'bDeviceSubClass', 'bDeviceProtocol'), 2),
        'mbps': data.choice(f'{path}/speed', ('1.5', '12', '480', '5000', '10000', '20000')),
        'pci': data.ancestor(path, PCI), 'interfaces': {}})

    def interface(path):
        alternate = data.number(f'{path}/bAlternateSetting')
        return {'class': data.hexes(path, ('bInterfaceClass', 'bInterfaceSubClass', 'bInterfaceProtocol'), 2),
                'alternate': alternate if alternate is not None and alternate <= 255 else None,
                'driver': data.driver(path)}

    interfaces = data.table(directory, USB_INTERFACE, interface)
    if devices is None or interfaces is None:
        return None
    for name, row in interfaces.items():
        port = name.split(':')[0]
        if port.endswith('-0'):  # The interface of root hub usb1 is 1-0:1.0.
            port = 'usb' + port[:-2]
        if port in devices:
            devices[port]['interfaces'][name] = row
    return devices


def connectors(data):
    def modes(path):
        text = data.text(f'{path}/modes')
        if text is None:
            return None
        return list(dict.fromkeys(line if re.fullmatch('[0-9]{3,5}x[0-9]{3,5}i?', line) else 'unrecognized'
                                  for line in text.splitlines()))

    return data.table('sys/class/drm', CONNECTOR, lambda path: {
        'status': data.choice(f'{path}/status', ('connected', 'disconnected', 'unknown')),
        'enabled': data.choice(f'{path}/enabled', ('enabled', 'disabled')),
        'modes': modes(path), 'pci': data.ancestor(path, PCI)})


def backlights(data):
    directory = 'sys/class/backlight'
    names = data.entries(directory)
    # brightness is the cached request; actual_brightness would query the hardware.
    return None if names is None else [{
        'name': recognized(name, BACKLIGHT),
        'type': data.choice(f'{directory}/{name}/type', ('raw', 'platform', 'firmware')),
        'brightness': data.number(f'{directory}/{name}/brightness'),
        'max_brightness': data.number(f'{directory}/{name}/max_brightness'),
        'connector': data.ancestor(f'{directory}/{name}', CONNECTOR),
        'pci': data.ancestor(f'{directory}/{name}', PCI)} for name in sorted(names)]


def bitmap(text):
    """Parse an input bitmap: 64-bit words, highest first, as a 64-bit process sees them on x86_64."""
    words = (text or '').split()
    if not words or not all(re.fullmatch('[0-9a-f]{1,16}', word) for word in words):
        return None
    value = 0
    for word in words:
        value = value << 64 | int(word, 16)
    return value


def input_devices(data):
    def describe(path):
        properties = bitmap(data.text(f'{path}/properties'))
        axes = bitmap(data.text(f'{path}/capabilities/abs'))

        def bits(value, *codes):
            return None if value is None else all(value >> code & 1 for code in codes)

        row = {'hid': data.ancestor(path, HID), **data.origin(path),
               'pointer': bits(properties, 0), 'direct': bits(properties, 1),
               'mt_slot': bits(axes, 0x2f), 'mt_position_xy': bits(axes, 0x35, 0x36),
               'mt_tracking_id': bits(axes, 0x39)}
        needed = [row['direct'], None if row['pointer'] is None else not row['pointer'],
                  row['mt_slot'], row['mt_position_xy'], row['mt_tracking_id']]
        row['direct_multitouch'] = False if False in needed else None if None in needed else True
        return row

    return data.table('sys/class/input', INPUT, describe)


def hid_devices(data, inputs):
    def describe(path):
        name = path.rsplit('/', 1)[1]
        bus, vendor, product = HID.fullmatch(name).groups()
        nodes = None
        if inputs is not None:
            nodes = [node for node, row in inputs.items() if row['hid'] == name]
            if not nodes and any(row['hid'] is None for row in inputs.values()):
                nodes = None
        return {'bus': HID_BUSES.get(bus, 'other'), 'id': f'{vendor}:{product}'.lower(),
                'driver': data.driver(path), **data.origin(path), 'inputs': nodes}

    return data.table('sys/bus/hid/devices', HID, describe)


def codecs(data):
    return data.table('sys/bus/hdaudio/devices', CODEC, lambda path: {
        'id': data.hexes(path, ('vendor_id',), '1,8'), 'subsystem': data.hexes(path, ('subsystem_id',), '1,8'),
        'revision': data.hexes(path, ('revision_id',), '1,8'),
        'driver': data.driver(path), 'pci': data.ancestor(path, PCI)})


def disks(data):
    def describe(path):
        name = path.rsplit('/', 1)[1]
        origin = data.origin(path)
        if name.startswith('nvme'):
            transport = 'nvme'
            if origin['pci'] == 'none':  # Multipath namespaces are virtual; their controller is not an ancestor.
                origin['pci'] = None
        elif origin['usb_interface'] is None:
            transport = None
        elif origin['usb_interface'] != 'none':
            transport = 'usb'
        elif name.startswith('mmcblk'):
            transport = 'mmc'
        else:
            port = data.ancestor(path, re.compile('ata[0-9]{1,3}'))
            transport = None if port is None else 'other' if port == 'none' else 'ata'
        return {'transport': transport, **origin, 'removable': data.boolean(f'{path}/removable'),
                'rotational': data.boolean(f'{path}/queue/rotational'),
                'logical_block_size': data.number(f'{path}/queue/logical_block_size')}

    return data.table('sys/block', DISK, describe)


def linux_baseline(root=Path('/')):
    data = Metadata(root)
    inputs = input_devices(data)
    groups = data.entries('sys/kernel/iommu_groups')
    return {'identity': identity(data), 'cpu': processor(data), 'firmware': firmware(data),
            'iommu_groups': None if groups is None else sorted(filter(GROUP.fullmatch, groups), key=int),
            'pci': pci_devices(data), 'usb': usb_devices(data), 'connectors': connectors(data),
            'backlights': backlights(data), 'hid': hid_devices(data, inputs), 'inputs': inputs,
            'hda_codecs': codecs(data), 'disks': disks(data)}


def main(argv=None, root=Path('/')):
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter,
                                     allow_abbrev=False)  # Only the full --linux may read the machine.
    parser.add_argument('--linux', action='store_true',
                        help='read this machine\'s Linux inventory and print it with a blank sheet')
    args = parser.parse_args(argv)
    if args.linux:
        tests = {k: dict(criterion=v, observation='', verdict='unverified', evidence=[]) for k, v in CASES.items()}
        print(json.dumps(dict(baseline=linux_baseline(root), efi_sha256='', tests_scope=SCOPE, tests=tests), indent=2),
              flush=True)
    else:
        print(SCOPE)
        for name, criterion in CASES.items():
            print(f'{name:14} UNVERIFIED  {criterion}')
    return 0


if __name__ == '__main__':
    try:
        sys.exit(main())
    except OSError:
        sys.exit('Pavilion sheet error: could not write output')
