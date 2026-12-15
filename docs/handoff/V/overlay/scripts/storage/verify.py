#!/usr/bin/env python3
"""verify.py IMG SERIAL [EFI]  -- host-side oracle for a track V storage run.
Checks: host-file CRCs the OS printed, ESP boot image CRC, fsck.fat -n on the
test FAT32, every OS-written file (W*.BIN/W*.DAT) byte-exact vs the pattern,
protected (non-test) regions unchanged, and the OS self-test verdict."""
import sys, re, zlib, subprocess, os, tempfile
img, serial = sys.argv[1], sys.argv[2]
efi = sys.argv[3] if len(sys.argv) > 3 else None
log = open(serial, errors='replace').read()
meta = [l.split() for l in open(img + '.meta')]
meta = [(' '.join(m[:-3]), int(m[-3]), int(m[-2]), m[-1]) for m in meta]
parts = img + '.parts'
fails = []
def ok(c, msg):
    print(('PASS ' if c else 'FAIL ') + msg)
    if not c: fails.append(msg)
def pat(seed, n):
    return bytes(((i * 31 + seed * 17 + (i >> 11)) & 0xFF) for i in range(n))
# 1. host files read by the OS
seen = re.findall(r'host file (\S+)\s+(\S+) size=(\d+) crc=0x([0-9a-f]+)', log)
names = {}
for base, ext, size, crc in seen:
    names[(base + '.' + ext) if ext else base] = (int(size), crc)
for f in sorted(os.listdir(parts)):
    if not re.match(r'H.*\.(TXT|BIN|DAT)$', f): continue
    d = open(os.path.join(parts, f), 'rb').read()
    want = '%08x' % (zlib.crc32(d) & 0xffffffff)
    got = names.get(f)
    if got is not None or seen:
        ok(got == (len(d), want), f'OS read host file {f} ({len(d)} B crc {want}) -> {got}')
# 2. ESP boot image
m = re.search(r'BOOTX64.EFI size=(\d+) crc=0x([0-9a-f]+)', log)
if efi and m:
    d = open(efi, 'rb').read()
    ok((int(m.group(1)), m.group(2)) == (len(d), '%08x' % (zlib.crc32(d) & 0xffffffff)),
       f'OS read its boot image from the ESP: size {m.group(1)} crc {m.group(2)}')
# 3+4. test FAT: fsck + OS-written files
fat = [x for x in meta if x[0] in ('FSCTEST-FAT', 'WHOLE')]
written = 0
for name, off, size, _ in fat:
    with tempfile.NamedTemporaryFile(dir=os.path.dirname(img), suffix='.fat') as t:
        with open(img, 'rb') as f:
            f.seek(off); t.write(f.read(size)); t.flush()
        r = subprocess.run(['fsck.fat', '-n', '-V', t.name], capture_output=True, text=True)
        ok(r.returncode == 0, f'fsck.fat -n -V on {name}: rc={r.returncode} ' + ' | '.join(r.stdout.strip().splitlines()[-2:]))
        if r.returncode != 0: print(r.stdout[-3000:])
        env = dict(os.environ, MTOOLS_SKIP_CHECK='1')
        ls = subprocess.run(['mdir', '-b', '-i', t.name, '::'], capture_output=True, text=True, env=env).stdout.split()
        for p in ls:
            fn = p.split('/')[-1]
            mm = re.match(r'W(\d)BIG\.BIN$', fn) or re.match(r'W(\d)S(\d\d)\.DAT$', fn)
            if not mm: continue
            k = int(mm.group(1))
            if fn.endswith('BIN'): seed, n = 100 + k, 1048576 + k * 4099
            else:
                i = int(mm.group(2)); seed, n = 1000 + k * 100 + i, 37 + i * 413 + k * 7
            d = subprocess.run(['mtype', '-i', t.name, '::' + fn], capture_output=True, env=env).stdout
            if d != pat(seed, n): ok(False, f'{fn}: content mismatch ({len(d)} B, want {n})')
            written += 1
        r2 = re.search(r'fat worker', log)
        exp = 4 * 25 if r2 else 0
        ok(written == exp, f'{name}: {written} OS-written files byte-exact via mtools (expected {exp})')
# 5. protected regions
with open(img, 'rb') as f:
    import hashlib
    for name, off, size, h in meta:
        if name.startswith('FSCTEST') or name == 'WHOLE': continue
        f.seek(off); d = f.read(size)
        ok(hashlib.sha256(d).hexdigest()[:16] == h, f'protected region "{name}" unchanged')
# 5b. VM disks (FSCVM-*): registered writable for a VMM; the protected-region
# check above proves the storage manager itself never wrote to them
for name, off, size, h in meta:
    if name.startswith('FSCVM-'):
        ok(re.search(r'\[PART\] .* FSCVM .* rw name=' + re.escape(name), log) is not None,
           f'VM disk "{name}" registered as FSCVM rw')
        if '[STOR] vm-disk' in log:
            ok(f'[STOR] vm-disk {name} found' in log, f'partFindName finds "{name}"')
# 5c. firmware service (fwsvc): known file byte-exact (size + CRC32), absent
# and invalid names refused
fwk = os.path.join(parts, 'Known-Firmware_Long.Name.bin')
if os.path.exists(fwk) and '[FW] self-test' in log:
    d = open(fwk, 'rb').read()
    want = f'[FW] known file size={len(d)} crc=0x{zlib.crc32(d) & 0xffffffff:08x}'
    ok(want.lower() in log.lower(), f'fwsvc served the known firmware file byte-exact ({want})')
    ok('[FW] self-test PASS' in log, 'fwsvc self-test PASS (known / absent / invalid)')
# 6. OS verdict
if '[STOR] self-test' in log:
    ok('[STOR] self-test PASS' in log, 'OS self-test verdict PASS')
import re as _re
_m = _re.search(r'\[STOR\] lost-interrupts=(\d+)', log)
if _m:
    # edge-triggered MSI/MSI-X: a completion found only by the driver's
    # watchdog means an interrupt was lost, even though the I/O recovered
    ok(int(_m.group(1)) == 0, f'no lost interrupts (lost={_m.group(1)})')
ok('lost interrupt' not in log, 'no driver lost-interrupt warning')
print('RESULT', 'PASS' if not fails else f'FAIL ({len(fails)})')
sys.exit(1 if fails else 0)
