# Extract a file from our JFS (os/jfs.fs) inside a GPT disk image.
# usage: jfs_extract.py IMG PARTNAME FILENAME OUT
# JFS: 512-byte blocks; inode table at sector 1036 (128-byte inodes; type u16
# @0, size u32 @8, direct[12] u32 @32, indirect @80, double indirect @84);
# data block n = sector 2060 + n; dir entries 64 bytes (ino u32, type u16,
# nameLen u16, name @8); root = inode 1.  Metadata is checkpointed on commit.
import sys, struct
img, part, name, out = sys.argv[1], sys.argv[2], sys.argv[3].encode(), sys.argv[4]
f = open(img, 'rb')
def rd(off, n): f.seek(off); return f.read(n)
hdr = rd(512, 92)
assert hdr[:8] == b'EFI PART', 'no GPT'
elba, nent, esz = struct.unpack_from('<QII', hdr, 72)
base = None
for i in range(nent):
    e = rd(elba * 512 + i * esz, esz)
    nm = e[56:128].decode('utf-16-le').rstrip('\x00')
    if nm == part: base = struct.unpack_from('<Q', e, 32)[0] * 512
assert base is not None, f'partition {part} not found'
sec = lambda s: rd(base + s * 512, 512)
assert struct.unpack_from('<I', sec(0), 0)[0] == 0x4A465331, 'no JFS superblock'
def inode(i):
    return sec(1036 + i // 4)[(i % 4) * 128:(i % 4) * 128 + 128]
def blocks(ino):
    d = list(struct.unpack_from('<12I', ino, 32))
    ind, dbl = struct.unpack_from('<II', ino, 80)
    for b in d: yield b
    if ind:
        for b in struct.unpack_from('<128I', sec(2060 + ind)): yield b
    if dbl:
        for l1 in struct.unpack_from('<128I', sec(2060 + dbl)):
            if l1:
                for b in struct.unpack_from('<128I', sec(2060 + l1)): yield b
            else:
                for _ in range(128): yield 0
def read(i):
    ino = inode(i); size = struct.unpack_from('<I', ino, 8)[0]
    data = bytearray()
    for b in blocks(ino):
        if len(data) >= size: break
        data += sec(2060 + b) if b else bytes(512)
    return bytes(data[:size])
# directory: every allocated block (the root's first block is block 0)
ri = inode(1)
rd_ = list(struct.unpack_from('<12I', ri, 32))
root = bytearray(sec(2060 + rd_[0]))
for b in rd_[1:]:
    if b: root += sec(2060 + b)
found = None
for o in range(0, len(root), 64):
    ino, typ, nl = struct.unpack_from('<IHH', root, o)
    if ino and root[o + 8:o + 8 + nl] == name: found = ino
assert found, f'{name!r} not in root'
data = read(found)
open(out, 'wb').write(data)
print(f'extracted {name.decode()} ino={found} {len(data)} bytes')
