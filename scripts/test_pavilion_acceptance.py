"""Run with python3 scripts/test_pavilion_acceptance.py. Uses temporary sysfs/procfs trees, never the live ones."""
from contextlib import contextmanager, redirect_stderr, redirect_stdout
import io
import json
import os
from pathlib import Path
import sys
import tempfile
import unittest
from unittest import mock

sys.path.insert(0, str(Path(__file__).resolve().parent))
import pavilion_acceptance as pa  # noqa: E402

# All device IDs here are synthetic, not a record of the real machine.
BUS = 'sys/devices/pci0000:00'
GPU, XHCI, I2C, AHCI, HDA = (f'{BUS}/0000:00:{slot}' for slot in ('02.0', '14.0', '15.0', '17.0', '1f.3'))
NVME = f'{BUS}/0000:00:1d.0/0000:01:00.0'
NIC = f'{BUS}/0000:00:1c.0/0000:02:00.0'
PANEL = f'{GPU}/drm/card0/card0-DP-1'
TOUCH_USB = f'{XHCI}/usb1/1-4'
TOUCH_HID = f'{TOUCH_USB}/1-4:1.0/0003:1234:ABCD.0001'
PAD_HID = f'{I2C}/i2c_designware.0/i2c-0/i2c-CANARY:00/0018:4321:DCBA.0002'
MT_AXES = '260800000000003'  # X, Y, MT_SLOT, MT_POSITION_X/Y, MT_TRACKING_ID
SECRETS = ('CANARY', '02:00:5e:10:20:30', '192.0.2.77', '00ffffffffffff00', '6f1c2b0e-1111-2222-3333-444455556666')

REAL_READ, REAL_LIST = Path.read_bytes, os.listdir


def cpuinfo(count=8, flags='fpu vmx sse2 ept vpid', vmx_flags='vnmi ept vpid',
            model='Intel(R) Core(TM) i7-9700T CPU @ 2.00GHz'):
    lines = ['vendor_id\t: GenuineIntel', 'cpu family\t: 6', 'model\t\t: 158', f'model name\t: {model}',
             'stepping\t: 13']
    if flags is not None:
        lines.append(f'flags\t\t: {flags}')
    if vmx_flags is not None:
        lines.append(f'vmx flags\t: {vmx_flags}')
    return ''.join('\n'.join([f'processor\t: {cpu}', *lines]) + '\n\n' for cpu in range(count))


class Fixture(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name).resolve()
        self.seen = []

    def put(self, path, **attributes):
        """Write attributes in a directory. A double underscore separates subdirectories."""
        directory = self.root / path
        directory.mkdir(parents=True, exist_ok=True)
        for name, value in attributes.items():
            target = directory / name.replace('__', '/')
            target.parent.mkdir(parents=True, exist_ok=True)
            target.write_text(f'{value}\n')
        return path

    def link(self, path, target):
        """Link relatively, as sysfs does."""
        path, target = self.root / path, self.root / target
        path.parent.mkdir(parents=True, exist_ok=True)
        target.mkdir(parents=True, exist_ok=True)
        path.symlink_to(os.path.relpath(target, path.parent))

    def device(self, path, bus, driver=None, **attributes):
        self.put(path, **attributes)
        self.link(f'sys/bus/{bus}/devices/{Path(path).name}', path)
        if driver:
            self.link(f'{path}/driver', f'sys/bus/{bus}/drivers/{driver}')

    def pci(self, path, device, code, driver=None, group=None):
        self.device(path, 'pci', driver, vendor='0x8086', device=device, subsystem_vendor='0x103c',
                    subsystem_device='0x0001', revision='0x02', **{'class': code})
        if group is not None:
            self.link(f'{path}/iommu_group', f'sys/kernel/iommu_groups/{group}')

    def usb(self, path, product):
        self.device(path, 'usb', 'usb', idVendor='1234', idProduct=product, bDeviceClass='00',
                    bDeviceSubClass='00', bDeviceProtocol='00', speed='480', serial='CANARY-serial',
                    product='CANARY product', manufacturer='CANARY maker')

    def interface(self, path, code, driver, alternate=0):
        self.device(path, 'usb', driver, bInterfaceClass=code[:2], bInterfaceSubClass=code[2:4],
                    bInterfaceProtocol=code[4:], bAlternateSetting=f'{alternate:2d}', interface='CANARY interface')

    def input(self, parent, number, properties, axes):
        path = self.put(f'{parent}/input/input{number}', properties=properties, capabilities__abs=axes,
                        name='CANARY input', uniq='CANARY-uniq', phys='CANARY-phys')
        self.link(f'sys/class/input/input{number}', path)

    def disk(self, path, rotational=0, removable=0, block_size=512):
        self.put(path, removable=removable, queue__rotational=rotational, queue__logical_block_size=block_size,
                 wwid='CANARY-wwid')
        self.link(f'sys/block/{Path(path).name}', path)

    def machine(self):
        self.put('sys/devices/virtual/dmi/id', sys_vendor='HP', product_name='HP Pavilion All-in-One 24-xa0xxx',
                 product_sku='1AB23CD#ABA', product_serial='CANARY-dmi', product_uuid=SECRETS[4],
                 board_serial='CANARY-board')
        self.link('sys/class/dmi/id', 'sys/devices/virtual/dmi/id')
        self.put('proc/sys/kernel', osrelease='6.8.0-CANARY-generic', hostname='CANARY-host')
        self.put('proc', cpuinfo=cpuinfo(), version='Linux CANARY')
        self.put('sys/devices/system/cpu', online='0-7', present='0-7')
        self.put('sys/firmware/efi', fw_platform_size='64')
        self.put('sys/firmware/acpi/tables', APIC='CANARY', DMAR='CANARY', DSDT='CANARY', FACP='CANARY',
                 CANARY='CANARY')

        self.pci(GPU, '0x1111', '0x030000', 'i915', 0)
        self.pci(XHCI, '0x1112', '0x0c0330', 'xhci_hcd', 1)
        self.pci(I2C, '0x1113', '0x0c8000', 'intel-lpss', 2)
        self.pci(AHCI, '0x1114', '0x010601', 'ahci', 3)
        self.pci(HDA, '0x1115', '0x040300', 'snd_hda_intel', 10)
        self.pci(str(Path(NVME).parent), '0x1116', '0x060400', 'pcieport', 4)
        self.pci(NVME, '0x1117', '0x010802', 'nvme', 5)
        self.pci(str(Path(NIC).parent), '0x1118', '0x060400', 'pcieport', 6)
        self.pci(NIC, '0x1119', '0x020000')
        self.put(f'{NIC}/net/CANARY0', address=SECRETS[1], ifalias=SECRETS[2])
        self.link('sys/class/net/CANARY0', f'{NIC}/net/CANARY0')

        self.put(PANEL, status='connected', enabled='enabled', modes='1920x1080\n1920x1080\n1280x720',
                 edid=SECRETS[3])
        self.link('sys/class/drm/card0-DP-1', PANEL)
        hdmi = self.put(f'{GPU}/drm/card0/card0-HDMI-A-1', status='disconnected', enabled='disabled', modes='')
        self.link('sys/class/drm/card0-HDMI-A-1', hdmi)
        self.link('sys/class/drm/card0', f'{GPU}/drm/card0')
        backlight = self.put(f'{PANEL}/intel_backlight', type='raw', brightness=300, max_brightness=600)
        self.link('sys/class/backlight/intel_backlight', backlight)

        self.usb(f'{XHCI}/usb1', '0001')
        self.interface(f'{XHCI}/usb1/1-0:1.0', '090000', 'hub')
        self.usb(TOUCH_USB, 'abcd')
        self.interface(f'{TOUCH_USB}/1-4:1.0', '030000', 'usbhid')
        self.usb(f'{XHCI}/usb1/1-5', '0005')
        self.interface(f'{XHCI}/usb1/1-5/1-5:1.0', '0e0100', 'uvcvideo')
        self.interface(f'{XHCI}/usb1/1-5/1-5:1.1', '0e0200', 'uvcvideo')
        self.usb(f'{XHCI}/usb1/1-6', '0006')
        self.interface(f'{XHCI}/usb1/1-6/1-6:1.0', '080650', 'usb-storage')

        # Both use hid-multitouch; only the first is a touchscreen.
        for path in (TOUCH_HID, PAD_HID):
            self.device(path, 'hid', 'hid-multitouch', uevent='HID_NAME=CANARY\nHID_UNIQ=CANARY',
                        report_descriptor='CANARY')
        self.input(TOUCH_HID, 10, '2', MT_AXES)
        self.input(TOUCH_HID, 2, '0', '0')
        self.input(PAD_HID, 11, '5', MT_AXES)
        self.input('sys/devices/platform/i8042/serio0', 3, '0', '0')

        self.device(f'{HDA}/hdaudioC0D0', 'hdaudio', 'snd_hda_codec_realtek', vendor_id='0x10ec1234',
                    subsystem_id='0x103c0001', revision_id='0x100002', chip_name='CANARY chip')
        self.disk(f'{AHCI}/ata1/host0/target0:0:0/0:0:0:0/block/sda', rotational=1)
        self.disk(f'{XHCI}/usb1/1-6/1-6:1.0/host3/target3:0:0/3:0:0:0/block/sdb', removable=1)
        self.disk(f'{NVME}/nvme/nvme0/nvme0n1', block_size=4096)
        self.disk('sys/devices/virtual/block/loop0')

    @contextmanager
    def captured(self, deny=()):
        """Capture output and record reads. Any read outside the fixture fails the test."""
        deny = {(self.root / path).resolve() for path in deny}

        def guarded(real):
            def call(path):
                path = Path(path)
                self.seen.append(path.relative_to(self.root).as_posix())
                if path in deny:
                    raise PermissionError(13, 'CANARY denied', str(path))
                return real(path)
            return call

        out, err = io.StringIO(), io.StringIO()
        with mock.patch.object(Path, 'read_bytes', guarded(REAL_READ)), \
                mock.patch.object(pa.os, 'listdir', guarded(REAL_LIST)), \
                redirect_stdout(out), redirect_stderr(err):
            yield out, err

    def run_cli(self, *argv, deny=()):
        """Run main() in process and check that it succeeds without leaking a secret."""
        with self.captured(deny) as (out, err):
            self.assertEqual(pa.main(list(argv), root=self.root), 0)
        self.assertEqual(err.getvalue(), '')
        for secret in (*SECRETS, str(self.root)):
            self.assertNotIn(secret, out.getvalue())
        return out.getvalue()

    def baseline(self, deny=()):
        return json.loads(self.run_cli('--linux', deny=deny))['baseline']


class CommandTest(Fixture):
    def test_no_arguments_lists_cases_without_capture(self):
        self.machine()
        scope, *lines = self.run_cli().splitlines()
        self.assertEqual(self.seen, [])
        self.assertEqual(scope, pa.SCOPE)
        self.assertEqual([line.split()[:2] for line in lines], [[name, 'UNVERIFIED'] for name in pa.CASES])

    def test_shortened_option_is_rejected_without_capture(self):
        self.machine()
        for option in ('--l', '--linu'):
            with self.subTest(option):
                with self.captured() as (out, _), self.assertRaises(SystemExit) as caught:
                    pa.main([option], root=self.root)
                self.assertEqual((caught.exception.code, out.getvalue(), self.seen), (2, '', []))

    def test_complete_evidence_is_not_acceptance(self):
        self.machine()
        sheet = json.loads(self.run_cli('--linux'))
        self.assertEqual(set(sheet), {'baseline', 'efi_sha256', 'tests_scope', 'tests'})
        self.assertEqual((sheet['efi_sha256'], sheet['tests_scope']), ('', pa.SCOPE))
        self.assertEqual(sheet['tests'], {name: {
            'criterion': text, 'observation': '', 'verdict': 'unverified', 'evidence': []}
            for name, text in pa.CASES.items()})

    def test_order_does_not_depend_on_listing_order(self):
        self.machine()
        first = self.run_cli('--linux')
        real = REAL_LIST
        with mock.patch(f'{__name__}.REAL_LIST', lambda path: sorted(real(path))):
            ascending = self.run_cli('--linux')
        with mock.patch(f'{__name__}.REAL_LIST', lambda path: sorted(real(path), reverse=True)):
            descending = self.run_cli('--linux')
        self.assertEqual(first, ascending)
        self.assertEqual(first, descending)
        self.assertEqual(list(json.loads(first)['baseline']['inputs']), ['input2', 'input3', 'input10', 'input11'])

    def test_sensitive_files_are_not_opened(self):
        self.machine()
        self.run_cli('--linux')
        self.assertTrue(self.seen)
        names = {Path(path).name for path in self.seen}
        self.assertTrue(names.isdisjoint({
            'product_serial', 'product_uuid', 'board_serial', 'hostname', 'version', 'address', 'ifalias', 'edid',
            'uevent', 'report_descriptor', 'serial', 'product', 'manufacturer', 'interface', 'name', 'uniq', 'phys',
            'wwid', 'chip_name', 'net', *pa.ACPI_TABLES}))


class InventoryTest(Fixture):
    def setUp(self):
        super().setUp()
        self.machine()

    def test_platform(self):
        data = self.baseline()
        self.assertEqual(data['identity'], {'vendor': 'HP', 'product': 'HP Pavilion All-in-One 24-xa0xxx',
                                            'sku': '1AB23CD#ABA', 'linux': '6.8'})
        self.assertEqual(data['cpu'], {'model': 'i7-9700T', 'family_model_stepping': [6, 158, 13], 'online': 8,
                                       'present': 8, 'hypervisor': False, 'vmx': True, 'ept': True})
        self.assertEqual((data['firmware']['uefi_boot'], data['firmware']['uefi_bits']), (True, 64))
        tables = data['firmware']['acpi_tables']
        self.assertEqual([name for name, present in tables.items() if present], ['APIC', 'DMAR', 'DSDT', 'FACP'])
        self.assertIs(tables['HPET'], False)
        self.assertEqual(data['iommu_groups'], ['0', '1', '2', '3', '4', '5', '6', '10'])

    def test_pci(self):
        pci = self.baseline()['pci']
        self.assertEqual(len(pci), 9)
        self.assertEqual(pci['0000:00:02.0'], {'id': '8086:1111', 'subsystem': '103c:0001', 'class': '030000',
                                               'revision': '02', 'driver': 'i915', 'iommu_group': '0'})
        self.assertEqual((pci['0000:02:00.0']['driver'], pci['0000:02:00.0']['iommu_group']), ('none', 'none'))

    def test_usb(self):
        usb = self.baseline()['usb']
        self.assertEqual(list(usb), ['1-4', '1-5', '1-6', 'usb1'])
        self.assertEqual(usb['1-5'], {
            'id': '1234:0005', 'class': '00:00:00', 'mbps': '480', 'pci': '0000:00:14.0',
            'interfaces': {'1-5:1.0': {'class': '0e:01:00', 'alternate': 0, 'driver': 'uvcvideo'},
                           '1-5:1.1': {'class': '0e:02:00', 'alternate': 0, 'driver': 'uvcvideo'}}})
        self.assertEqual(usb['usb1']['interfaces'], {
            '1-0:1.0': {'class': '09:00:00', 'alternate': 0, 'driver': 'hub'}})

    def test_composite_touch_and_storage_keep_their_active_settings(self):
        # Linux may select UAS on the storage interface while touch stays on alternate zero.
        storage = f'{TOUCH_USB}/1-4:1.2'
        self.interface(storage, '080662', 'uas', alternate=1)
        self.disk(f'{storage}/host4/target4:0:0/4:0:0:0/block/sdc')
        data = self.baseline()
        interfaces = data['usb']['1-4']['interfaces']
        touch = data['inputs']['input10']
        self.assertTrue(touch['direct_multitouch'])
        self.assertEqual(interfaces[touch['usb_interface']],
                         {'class': '03:00:00', 'alternate': 0, 'driver': 'usbhid'})
        self.assertEqual(interfaces[data['disks']['sdc']['usb_interface']],
                         {'class': '08:06:62', 'alternate': 1, 'driver': 'uas'})

    def test_display(self):
        data = self.baseline()
        self.assertEqual(data['connectors'], {
            'card0-DP-1': {'status': 'connected', 'enabled': 'enabled', 'modes': ['1920x1080', '1280x720'],
                           'pci': '0000:00:02.0'},
            'card0-HDMI-A-1': {'status': 'disconnected', 'enabled': 'disabled', 'modes': [],
                               'pci': '0000:00:02.0'}})
        self.assertEqual(data['backlights'], [{
            'name': 'intel_backlight', 'type': 'raw', 'brightness': 300, 'max_brightness': 600,
            'connector': 'card0-DP-1', 'pci': '0000:00:02.0'}])

    def test_direct_usb_and_indirect_i2c_multitouch(self):
        data = self.baseline()
        self.assertEqual(data['hid'], {
            '0003:1234:ABCD.0001': {'bus': 'usb', 'id': '1234:abcd', 'driver': 'hid-multitouch',
                                    'pci': '0000:00:14.0', 'usb_interface': '1-4:1.0',
                                    'inputs': ['input2', 'input10']},
            '0018:4321:DCBA.0002': {'bus': 'i2c', 'id': '4321:dcba', 'driver': 'hid-multitouch',
                                    'pci': '0000:00:15.0', 'usb_interface': 'none', 'inputs': ['input11']}})
        self.assertEqual(data['inputs']['input10'], {
            'hid': '0003:1234:ABCD.0001', 'pci': '0000:00:14.0', 'usb_interface': '1-4:1.0', 'pointer': False,
            'direct': True, 'mt_slot': True, 'mt_position_xy': True, 'mt_tracking_id': True,
            'direct_multitouch': True})
        pad = data['inputs']['input11']
        self.assertEqual((pad['pointer'], pad['direct'], pad['mt_slot'], pad['direct_multitouch']),
                         (True, False, True, False))
        self.assertEqual((data['inputs']['input3']['hid'], data['inputs']['input3']['pci']), ('none', 'none'))

    def test_direct_i2c_multitouch_and_usb_pointer(self):
        self.put(f'{PAD_HID}/input/input11', properties='2')
        self.put(f'{TOUCH_HID}/input/input10', properties='1')
        data = self.baseline()
        for hid, node, bus, direct in (('0018:4321:DCBA.0002', 'input11', 'i2c', True),
                                       ('0003:1234:ABCD.0001', 'input10', 'usb', False)):
            with self.subTest(bus):
                row = data['inputs'][node]
                self.assertEqual((data['hid'][hid]['bus'], row['hid']), (bus, hid))
                self.assertEqual((row['pointer'], row['direct'], row['direct_multitouch']),
                                 (not direct, direct, direct))

    def test_direct_multitouch_requires_slots_and_tracking_ids(self):
        for axes in ('260000000000003', '060800000000003'):  # Without MT_SLOT, then without MT_TRACKING_ID.
            with self.subTest(axes):
                self.put(f'{TOUCH_HID}/input/input10', capabilities__abs=axes)
                row = self.baseline()['inputs']['input10']
                self.assertEqual((row['direct'], row['mt_position_xy'], row['direct_multitouch']),
                                 (True, True, False))

    def test_hex_ids_are_lowercased(self):
        self.put(GPU, vendor='0x8aBc', device='0xDeF0', revision='0xAb', **{'class': '0x03Cd00'})
        self.put(TOUCH_USB, idVendor='AbCd', idProduct='00eF')
        self.put(f'{HDA}/hdaudioC0D0', vendor_id='0x10EC12aB')
        data = self.baseline()
        gpu = data['pci']['0000:00:02.0']
        self.assertEqual((gpu['id'], gpu['class'], gpu['revision']), ('8abc:def0', '03cd00', 'ab'))
        self.assertEqual(data['usb']['1-4']['id'], 'abcd:00ef')
        self.assertEqual(data['hda_codecs']['hdaudioC0D0']['id'], '10ec12ab')

    def test_common_driver_names(self):
        for bus, name in (('pci', 'rtl8821ce'), ('pci', 'rtl8723de'), ('pci', 'rtw88_pci'), ('pci', 'rtw89_8852ae'),
                          ('pci', 'mt7921e'), ('pci', 'xhci-pci'), ('i2c', 'i2c_hid_acpi')):
            with self.subTest(name):
                path = f'sys/devices/{name}'
                self.device(path, bus, name)
                self.assertEqual(pa.Metadata(self.root).driver(path), name)

    def test_audio_and_disks(self):
        data = self.baseline()
        self.assertEqual(data['hda_codecs'], {'hdaudioC0D0': {
            'id': '10ec1234', 'subsystem': '103c0001', 'revision': '100002', 'driver': 'snd_hda_codec_realtek',
            'pci': '0000:00:1f.3'}})
        self.assertEqual(data['disks'], {
            'nvme0n1': {'transport': 'nvme', 'pci': '0000:01:00.0', 'usb_interface': 'none',
                        'removable': False, 'rotational': False, 'logical_block_size': 4096},
            'sda': {'transport': 'ata', 'pci': '0000:00:17.0', 'usb_interface': 'none',
                    'removable': False, 'rotational': True, 'logical_block_size': 512},
            'sdb': {'transport': 'usb', 'pci': '0000:00:14.0', 'usb_interface': '1-6:1.0',
                    'removable': True, 'rotational': False, 'logical_block_size': 512}})

    def test_multipath_nvme_controller_is_unknown(self):
        self.disk('sys/devices/virtual/nvme-subsystem/nvme-subsys1/nvme1n1')
        row = self.baseline()['disks']['nvme1n1']
        self.assertEqual((row['transport'], row['pci']), ('nvme', None))


class UnknownTest(Fixture):
    COLLECTIONS = ('iommu_groups', 'pci', 'usb', 'connectors', 'backlights', 'hid', 'inputs', 'hda_codecs', 'disks')

    def test_absent_tree_is_unknown(self):
        data = self.baseline()
        self.assertEqual({name: data[name] for name in self.COLLECTIONS}, dict.fromkeys(self.COLLECTIONS))
        self.assertEqual(set(data['identity'].values()), {None})
        self.assertEqual(data['cpu'], {'model': None, 'family_model_stepping': [None] * 3, 'online': None,
                                       'present': None, 'hypervisor': None, 'vmx': None, 'ept': None})
        self.assertEqual(data['firmware'], {'uefi_boot': None, 'uefi_bits': None,
                                            'acpi_tables': dict.fromkeys(pa.ACPI_TABLES)})

    def test_empty_tree_is_negative(self):
        for path in ('sys/kernel/iommu_groups', 'sys/bus/pci/devices', 'sys/bus/usb/devices', 'sys/class/drm',
                     'sys/class/backlight', 'sys/bus/hid/devices', 'sys/class/input', 'sys/bus/hdaudio/devices',
                     'sys/block', 'sys/firmware/acpi/tables'):
            self.put(path)
        data = self.baseline()
        for name in self.COLLECTIONS:
            with self.subTest(name):
                self.assertIsNotNone(data[name])
                self.assertEqual(len(data[name]), 0)
        self.assertIs(data['firmware']['uefi_boot'], False)
        self.assertEqual(set(data['firmware']['acpi_tables'].values()), {False})

    def test_denied_directories(self):
        self.machine()
        data = self.baseline(deny=('sys/bus/usb/devices', 'sys/class/input', 'sys/firmware/acpi/tables', GPU))
        self.assertIsNone(data['usb'])
        self.assertIsNone(data['inputs'])
        self.assertEqual({row['inputs'] for row in data['hid'].values()}, {None})
        self.assertEqual(set(data['firmware']['acpi_tables'].values()), {None})
        gpu = data['pci']['0000:00:02.0']
        self.assertEqual((gpu['id'], gpu['driver'], gpu['iommu_group']), ('8086:1111', None, None))
        self.assertEqual(data['pci']['0000:00:14.0']['driver'], 'xhci_hcd')

    def test_denied_files_keep_partial_results(self):
        self.machine()
        data = self.baseline(deny=(
            f'{GPU}/vendor', f'{PANEL}/modes', f'{TOUCH_HID}/input/input10/properties', 'proc/cpuinfo',
            'sys/devices/virtual/dmi/id/product_sku', f'{TOUCH_USB}/1-4:1.0/bAlternateSetting'))
        self.assertEqual(data['usb']['1-4']['interfaces']['1-4:1.0'],
                         {'class': '03:00:00', 'alternate': None, 'driver': 'usbhid'})
        self.assertEqual((data['pci']['0000:00:02.0']['id'], data['pci']['0000:00:02.0']['class']), (None, '030000'))
        panel = data['connectors']['card0-DP-1']
        self.assertEqual((panel['status'], panel['modes']), ('connected', None))
        touch = data['inputs']['input10']
        self.assertEqual((touch['direct'], touch['mt_slot'], touch['direct_multitouch']), (None, True, None))
        self.assertEqual((data['cpu']['vmx'], data['cpu']['online']), (None, 8))
        self.assertEqual((data['identity']['vendor'], data['identity']['sku']), ('HP', None))

    def test_unknown_logical_block_size(self):
        self.machine()
        self.put(f'{NVME}/nvme/nvme0/nvme0n1', queue__logical_block_size='CANARY')
        (self.root / 'sys/block/sdb/queue/logical_block_size').unlink()
        disks = self.baseline(deny=('sys/block/sda/queue/logical_block_size',))['disks']
        self.assertEqual({name: row['logical_block_size'] for name, row in disks.items()},
                         dict.fromkeys(('nvme0n1', 'sda', 'sdb')))
        self.assertEqual((disks['sda']['transport'], disks['sda']['rotational']), ('ata', True))

    def test_disk_vanishing_before_ata_lookup_has_unknown_transport(self):
        self.machine()
        real = pa.Metadata.ancestor

        def ancestor(data, path, pattern):
            if pattern.fullmatch('ata1'):
                (self.root / 'sys/block/sda').unlink()
            return real(data, path, pattern)

        with mock.patch.object(pa.Metadata, 'ancestor', ancestor):
            row = self.baseline()['disks']['sda']
        self.assertEqual((row['pci'], row['transport'], row['logical_block_size']), ('0000:00:17.0', None, None))

    def test_unresolved_input_leaves_hid_correlation_unknown(self):
        self.device(TOUCH_HID, 'hid')
        dangling = self.root / 'sys/class/input/input9'
        dangling.parent.mkdir(parents=True)
        dangling.symlink_to('../../devices/gone/input9')
        data = self.baseline()
        self.assertIsNone(data['inputs']['input9']['hid'])
        self.assertIsNone(data['hid']['0003:1234:ABCD.0001']['inputs'])

    def test_links_out_of_the_tree_are_not_followed(self):
        outside = self.root / 'outside'
        outside.mkdir()
        (outside / 'status').write_text('connected\n')
        drm = self.root / 'sys/class/drm'
        drm.mkdir(parents=True)
        (drm / 'card0-DP-1').symlink_to(outside)
        (drm / 'card0-DP-2').symlink_to('card0-DP-2')
        unknown = {'status': None, 'enabled': None, 'modes': None, 'pci': None}
        self.assertEqual(self.baseline()['connectors'], {'card0-DP-1': unknown, 'card0-DP-2': unknown})

    def test_malformed_and_free_form_values(self):
        self.machine()
        self.put('sys/devices/virtual/dmi/id', product_name='HP Pavilion All-in-One 24-xa0xxx CANARY',
                 product_sku='CANARY#ABA')
        self.put('proc', cpuinfo=cpuinfo(model='Intel(R) CANARY'))
        self.put('proc/sys/kernel', osrelease='CANARY')
        self.put('sys/devices/system/cpu', online='7-0', present='0-CANARY')
        self.put('sys/firmware/efi', fw_platform_size='CANARY')
        self.put(GPU, vendor='0xCANARY', revision='')
        self.put(TOUCH_USB, idVendor='CANARY', speed='CANARY')
        self.put(f'{TOUCH_USB}/1-4:1.0', bAlternateSetting=256)
        self.put(PANEL, status='CANARY', modes='CANARY\n1920x1080\nCANARY2')
        self.put(f'{TOUCH_HID}/input/input10', properties='CANARY', capabilities__abs='')
        (self.root / HDA / 'hdaudioC0D0/vendor_id').write_bytes(b'\xff\xfe')
        self.pci(f'{BUS}/0000:00:1f.6', '0x1120', '0x020000', 'CANARY-driver')
        self.put('sys/class/backlight/CANARY', type='CANARY', brightness='-1')
        for path in ('sys/bus/usb/devices/CANARY', 'sys/class/input/CANARY', 'sys/block/CANARY',
                     'sys/class/drm/card0-CANARY-1', 'sys/kernel/iommu_groups/CANARY'):
            self.put(path)

        data = self.baseline()
        self.assertEqual(data['identity'], {'vendor': 'HP', 'product': 'unrecognized', 'sku': 'unrecognized',
                                            'linux': 'unrecognized'})
        self.assertEqual((data['cpu']['model'], data['cpu']['online'], data['cpu']['present']),
                         ('unrecognized', None, None))
        self.assertIsNone(data['firmware']['uefi_bits'])
        gpu = data['pci']['0000:00:02.0']
        self.assertEqual((gpu['id'], gpu['revision'], gpu['driver']), (None, None, 'i915'))
        self.assertEqual(data['pci']['0000:00:1f.6']['driver'], 'unrecognized')
        self.assertEqual((data['usb']['1-4']['id'], data['usb']['1-4']['mbps']), (None, None))
        self.assertIsNone(data['usb']['1-4']['interfaces']['1-4:1.0']['alternate'])
        panel = data['connectors']['card0-DP-1']
        self.assertEqual((panel['status'], panel['modes']), (None, ['unrecognized', '1920x1080']))
        self.assertIsNone(data['inputs']['input10']['direct_multitouch'])
        self.assertIsNone(data['hda_codecs']['hdaudioC0D0']['id'])
        self.assertEqual(data['backlights'][0], {'name': 'unrecognized', 'type': None, 'brightness': None,
                                                 'max_brightness': None, 'connector': 'none', 'pci': 'none'})

    def test_sku_requires_hp(self):
        self.put('sys/class/dmi/id', sys_vendor='CANARY', product_sku='1AB23CD#ABA')
        identity = self.baseline()['identity']
        self.assertEqual((identity['vendor'], identity['sku']), ('unrecognized', None))

    def test_partial_virtualization_flags(self):
        both = cpuinfo(1)
        for text, vmx, ept in (
                (cpuinfo(flags='fpu vmx', vmx_flags='vnmi ept'), True, True),
                (cpuinfo(flags='fpu vmx ept', vmx_flags=None), True, True),
                (cpuinfo(flags='fpu vmx', vmx_flags='vnmi ept_ad'), True, False),
                (cpuinfo(flags='fpu vmx', vmx_flags=None), True, None),
                (cpuinfo(flags='fpu', vmx_flags=None), False, None),
                (cpuinfo(flags=None, vmx_flags=None), None, None),
                (both + cpuinfo(1, flags='fpu', vmx_flags=None), 'mixed', 'mixed')):
            with self.subTest(vmx=vmx, ept=ept):
                self.put('proc', cpuinfo=text)
                cpu = self.baseline()['cpu']
                self.assertEqual((cpu['vmx'], cpu['ept']), (vmx, ept))


class ParserTest(unittest.TestCase):
    def test_cpu_list(self):
        for text, count in (('0', 1), ('0-7', 8), ('0-3,6', 5), ('0-3,2-4', 5), ('', None), (None, None),
                            ('0,', None), ('3-1', None), ('0 1', None)):
            with self.subTest(text):
                self.assertEqual(pa.cpu_count(text), count)

    def test_bitmap_words(self):
        for text, value in (('0', 0), ('3', 3), ('1 0', 1 << 64), ('2 1', (2 << 64) + 1), ('', None), (None, None),
                            ('1' * 17, None), ('1 x', None)):
            with self.subTest(text):
                self.assertEqual(pa.bitmap(text), value)


if __name__ == '__main__':
    unittest.main()
