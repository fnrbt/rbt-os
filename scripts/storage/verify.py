#!/usr/bin/env python3
"""Host-side storage oracle for FAT32, raw I/O, JFS and firmware service."""
import argparse
import sys, re, struct, zlib, subprocess, os, tempfile
from collections import Counter
from pathlib import Path

parser = argparse.ArgumentParser(description=__doc__)
parser.add_argument('img')
parser.add_argument('serial')
parser.add_argument('efi', nargs='?')
parser.add_argument('--jfs', choices=('mkfs', 'recovery', 'full', 'nearfull', 'interrupted', 'restart'), default='mkfs')
parser.add_argument('--recovery', choices=('nvme', 'ahci'))
args = parser.parse_args()
img, serial, efi = args.img, args.serial, args.efi
log = open(serial, errors='replace').read()
meta = [l.split() for l in open(img + '.meta')]
meta = [(' '.join(m[:-3]), int(m[-3]), int(m[-2]), m[-1]) for m in meta]
parts = img + '.parts'
fails = []
def ok(c, msg):
    print(('PASS ' if c else 'FAIL ') + msg)
    if not c: fails.append(msg)
    return c
def pat(seed, n):
    return bytes(((i * 31 + seed * 17 + (i >> 11)) & 0xFF) for i in range(n))
def lines(pattern):
    return re.findall(pattern + '$', log, flags=re.MULTILINE)

def digest(data):
    return len(data), zlib.crc32(data)

def read_digests(pattern, suffix=''):
    return [(int(size, 16 if size.lower().startswith('0x') else 10), int(crc, 16))
            for size, crc in lines(pattern + number + r' crc=0[xX]([0-9a-fA-F]+)' + suffix)]

def raw_bytes_match(disk, off, size):
    # Determine the logical sector size from the host-created GPT, not UART.
    for bs in (512, 4096):
        disk.seek(bs)
        if disk.read(8) == b'EFI PART':
            break
    else:
        return False
    words = struct.Struct('<' + 'Q' * (bs // 8))
    max_blocks = 131072 // bs
    slice_blocks = size // (4 * bs)
    for worker in range(4):
        first = worker * slice_blocks
        lba = first
        disk.seek(off + first * bs)
        for round_no in range(64):
            count = min((round_no * 7 + worker * 3) % max_blocks + 1,
                        first + slice_blocks - lba)
            data = disk.read(count * bs)
            for block in range(count):
                stamp = ((lba + block) << 20) | ((worker + round_no) << 8)
                if data[block * bs:(block + 1) * bs] != words.pack(
                        *(stamp | (word & 255) for word in range(bs // 8))):
                    return False
            lba += count
        # The workload is bounded to the prefix of each slice; the pristine
        # remainder of the fixture must still be zero.
        remaining = (first + slice_blocks - lba) * bs
        while remaining:
            n = min(remaining, 1 << 20)
            if disk.read(n).count(0) != n:
                return False
            remaining -= n
    return True

# 1. The manager reads each host file once; four workers each read it again.
fat = [x for x in meta if x[0] in ('FSCTEST-FAT', 'WHOLE')]
number = r'(0[xX][0-9a-fA-F]+|[0-9]+)'
seen = re.findall(r'\[(STOR|STRESS)\] host file (\S+)\s+(\S+) size=' + number +
                  r' crc=0[xX]([0-9a-fA-F]+)', log)
if fat:
    expected = ['HOST.TXT', 'HBIG.BIN'] + [f'H{i:02d}.DAT' for i in range(10)]
    wants = {}
    for name in expected:
        with open(os.path.join(parts, name), 'rb') as f:
            d = f.read()
        wants[name] = (len(d), zlib.crc32(d) & 0xffffffff)
    for tag, count in (('STOR', 1), ('STRESS', 4)):
        reports = [(base + '.' + ext, size, crc)
                   for source, base, ext, size, crc in seen if source == tag]
        names = Counter(name for name, _, _ in reports)
        ok(names == Counter({name: count for name in expected}),
           f'{tag} host-file read names/counts: {dict(names)}')
        for name, size, crc in reports:
            if name not in wants: continue
            got = (int(size, 16 if size.lower().startswith('0x') else 10), int(crc, 16))
            ok(got == wants[name], f'{tag} read host file {name}: {got} expected {wants[name]}')
# 2. Other attached disks can also have ESPs, so require a matching read
# rather than assuming the first ESP reported belongs to this image.
has_esp = any(x[0] == 'EFI system' for x in meta)
if has_esp:
    ok(efi is not None, 'EFI artifact supplied for the ESP digest')
    if efi is not None:
        want = digest(Path(efi).read_bytes())
        got = read_digests(r'^\[STOR\] ESP part[0-9]+ BOOTX64\.EFI size=', r'(?: read in [0-9]+ ms)?')
        ok(want in got, f'OS read its boot image from the ESP: {got}, expected {want}')
# 3+4. test FAT: fsck + OS-written files
for name, off, size, _ in fat:
    with tempfile.NamedTemporaryFile(dir=os.path.dirname(img), suffix='.fat') as t:
        with open(img, 'rb') as f:
            f.seek(off); t.write(f.read(size)); t.flush()
        r = subprocess.run(['fsck.fat', '-n', '-V', t.name], capture_output=True, text=True)
        ok(r.returncode == 0, f'fsck.fat -n -V on {name}: rc={r.returncode} ' + ' | '.join(r.stdout.strip().splitlines()[-2:]))
        if r.returncode != 0: print(r.stdout[-3000:])
        env = dict(os.environ, MTOOLS_SKIP_CHECK='1')
        listing = subprocess.run(['mdir', '-b', '-i', t.name, '::'], capture_output=True, text=True, env=env)
        ok(listing.returncode == 0, f'{name}: mdir succeeded (rc={listing.returncode})')
        actual = Counter(p.rsplit('/', 1)[-1] for p in listing.stdout.split()
                         if p.rsplit('/', 1)[-1].upper().startswith('W'))
        expected = {}
        for k in range(4):
            expected[f'W{k}BIG.BIN'] = (100 + k, 1048576 + k * 4099)
            for i in range(24):
                expected[f'W{k}S{i:02d}.DAT'] = (1000 + k * 100 + i, 37 + i * 413 + k * 7)
        ok(actual == Counter(expected.keys()), f'{name}: OS-written names/counts: {dict(actual)}')
        for fn in sorted(actual.keys() & expected.keys()):
            seed, n = expected[fn]
            r = subprocess.run(['mtype', '-i', t.name, '::' + fn], capture_output=True, env=env)
            ok(r.returncode == 0 and r.stdout == pat(seed, n),
               f'{name}/{fn}: byte-exact content ({len(r.stdout)} B, expected {n}, rc={r.returncode})')
# 5. Protected regions and on-disk workload outputs beyond FAT.
raw = [x for x in meta if x[0] == 'FSCTEST-RAW']
jfs = any(x[0] == 'FSCTEST-JFS' for x in meta)
with open(img, 'rb') as f:
    import hashlib
    for name, off, size, h in meta:
        if name.startswith('FSCTEST') or name == 'WHOLE':
            continue
        f.seek(off)
        remaining = size
        sha = hashlib.sha256()
        while remaining:
            data = f.read(min(remaining, 1 << 20))
            if not data:
                break
            remaining -= len(data)
            sha.update(data)
        ok(remaining == 0 and sha.hexdigest()[:16] == h, f'protected region "{name}" unchanged')
    for name, off, size, _ in raw:
        ok(Counter(lines(r'^\[STRESS\] raw worker (.+)')) ==
           Counter(f'{i} ios=128 OK' for i in range(4)), 'four raw workers completed 128 I/Os each')
        ok(raw_bytes_match(f, off, size), f'{name}: byte-exact raw workload')
if jfs:
    verdict = 'FAIL' if args.jfs in ('full', 'nearfull', 'interrupted') else 'OK'
    ok(len(lines(r'^\[JFS\] mount OK')) == 1, 'JFS mounted')
    reports = lines(r'^\[STOR\] VFS/JFS on test partition: ino=[1-9][0-9]* wrote\+read 40000 bytes (\S+)')
    ok(reports == [verdict], f'VFS/JFS workload verdict {verdict}')
    r = subprocess.run([sys.executable, '-I', str(Path(__file__).with_name('jfs_recovery.py')),
                        'verify', img, args.jfs], capture_output=True, text=True)
    ok(r.returncode == 0, 'persisted JFS workload' + (f': {r.stderr.strip()}' if r.returncode else ''))

# VM disks (FSCVM-*) are registered writable for a VMM, but untouched here.
for name, _, _, _ in meta:
    if name.startswith('FSCVM-'):
        ok(len(lines(r'^\[PART\] .* FSCVM .* rw name=' + re.escape(name))) == 1,
           f'VM disk "{name}" registered as FSCVM rw')
        ok(len(lines(r'^\[STOR\] vm-disk ' + re.escape(name) + r' found pi=[0-9]+')) == 1,
           f'partFindName finds "{name}"')

# Only the fixtures with an ESP carry a firmware file. Raw FAT does not.
fw = lines(r'^\[FW\] self-test (.*)')
if has_esp:
    fixture = Path(parts, 'Known-Firmware_Long.Name.bin')
    if ok(fixture.is_file(), 'host firmware fixture present'):
        want = digest(fixture.read_bytes())
        got = read_digests(r'^\[FW\] known file size=')
        ok(got == [want], f'fwsvc served the known firmware file byte-exact ({want})')
    ok(fw == ['PASS known=0 absent=-2 invalid=-22'], 'fwsvc self-test PASS (known / absent / invalid)')
    ok(log.count('[FW] two clients loaded independently; foreign connection and buffer rejected') == 1,
       'firmware client isolation')
elif any(x[0] == 'WHOLE' for x in fat):
    ok(fw == ['SKIP (no firmware/fsc-test on any volume) status=-19'],
       'raw FAT has no firmware fixture')

if args.recovery:
    timeout = (r'\[NVME0\] I/O timeout cid=[0-9]+' if args.recovery == 'nvme'
               else r'\[AHCI0 p0\] command error st=0x[fF]+[eE]')
    reset = (r'\[NVME0\] I/O queues restored after reset' if args.recovery == 'nvme'
             else r'\[AHCI0 p0\] port restored after COMRESET')
    identity = (r'\[NVME0\] revalidated namespaces=[1-9][0-9]*' if args.recovery == 'nvme'
                else r'\[AHCI0 p0\] disk identity revalidated')
    sequence = [r'\[STOR-RECOVERY\] issuing probe write', timeout, identity, reset,
                r'\[STOR-RECOVERY\] probe status=-6', r'\[STRESS\] raw worker .*']
    matches = [list(re.finditer(r'^' + event + '$', log, re.MULTILINE)) for event in sequence]
    ok(all(len(events) == 1 for events in matches[:-1]) and len(matches[-1]) == 4
       and all(a[0].end() < b[0].start() for a, b in zip(matches, matches[1:])),
       f'{args.recovery}: one timed-out write and reset before all raw workers')
    ok(not re.search(r'PANIC:|\[PANIC\]', log), 'no guest kernel panic')

verdicts = lines(r'^\[STOR\] self-test (.*)')
if fat or raw or jfs:
    want = 'FAIL' if args.jfs in ('full', 'nearfull', 'interrupted') else 'PASS'
    ok(verdicts == [want], f'OS self-test verdict {want}')
else:
    ok(not verdicts, 'no OS storage workload on a foreign disk')
ok(len(lines(r'^\[STOR\] DONE')) == 1, 'storage manager completed')
ok(lines(r'^\[STOR\] lost-interrupts=([0-9]+)') == ['0'], 'no lost interrupts (lost=0)')
ok('lost interrupt' not in log, 'no driver lost-interrupt warning')
print('RESULT', 'PASS' if not fails else f'FAIL ({len(fails)})')
sys.exit(1 if fails else 0)
