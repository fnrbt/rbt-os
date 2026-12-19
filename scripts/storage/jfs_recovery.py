#!/usr/bin/env python3
"""Seed and independently inspect JFS recovery/exhaustion disk fixtures."""
import struct
import sys

SECTOR = 512
JFS_MAGIC = 0x4A465331
LOG_MAGIC = 0x4A4C4F47
DESC_MAGIC = 0x4A444553
COMMIT_MAGIC = 0x4A434D54
XATTR_MAGIC = 0x58415452
JOURNAL_SECTORS = 1024
DATA_START = 2060
XATTR_BLOCK = 1
XATTR_KEY = b'user.recovery'
BEFORE_CHECKPOINT = b'old home value'
AFTER_CHECKPOINT = b'committed at ring end'
STALE_JOURNAL_VALUE = b'from a previous ring traversal'


def words(*values):
    return struct.pack('<' + 'I' * len(values), *values)


def u32(data, offset=0):
    return struct.unpack_from('<I', data, offset)[0]


def xor_words(*blocks):
    result = 0
    for block in blocks:
        for (word,) in struct.iter_unpack('<I', block):
            result ^= word
    return result


def partition_bounds(image):
    with open(image + '.parts/layout', encoding='utf-8') as f:
        for line in f:
            if line.startswith('FSCTEST-JFS='):
                offset, size = line.split('=', 1)[1].split(':')
                return int(offset), int(size)
    raise ValueError('FSCTEST-JFS partition missing')


def run(action, image, scenario):
    base, size = partition_bounds(image)
    with open(image, 'r+b' if action == 'seed' else 'rb') as disk:
        def read_sector(sector):
            disk.seek(base + sector * SECTOR)
            result = disk.read(SECTOR)
            if len(result) != SECTOR:
                raise ValueError('short sector read')
            return result

        def write_sector(sector, data):
            assert len(data) == SECTOR
            disk.seek(base + sector * SECTOR)
            disk.write(data)

        if action == 'seed':
            sb = bytearray(SECTOR)
            full = scenario == 'full'
            root_blocks = 2 if scenario == 'recovery' else 1  # directory and optional xattr
            # Only the exhaustion fixture needs the legacy geometry that
            # overstates bitmap coverage.
            data_sectors = 63476 if full else 36864
            fields = [JFS_MAGIC, 1, DATA_START + data_sectors, 1026, 1027, 9, 1036, 1024,
                      DATA_START, data_sectors, 2, JOURNAL_SECTORS, 4096, 4094,
                      0 if full else data_sectors - root_blocks, 1, 512, 3, 0]
            sb[:len(fields) * 4] = words(*fields)
            write_sector(0, sb)
            write_sector(1026, bytes([3]) + bytes(SECTOR - 1))
            for i in range(9):
                if full:
                    bitmap = b'\xff' * SECTOR
                else:
                    bitmap = bytes([(1 << root_blocks) - 1 if i == 0 else 0]).ljust(SECTOR, b'\0')
                write_sector(1027 + i, bitmap)
            inode = bytearray(SECTOR)
            struct.pack_into('<HHIII', inode, 128, 2, 0, 1, 0, 1)
            if scenario == 'recovery':
                struct.pack_into('<I', inode, 128 + 88, XATTR_BLOCK)
            write_sector(1036, inode)
            root = bytearray(SECTOR)
            struct.pack_into('<IHH', root, 0, 1, 2, 1)
            root[8] = ord('.')
            struct.pack_into('<IHH', root, 64, 1, 2, 2)
            root[72:74] = b'..'
            write_sector(DATA_START, root)
            if scenario == 'recovery':
                # An xattr overwrite crashed after journal publication but before
                # checkpointing its home sector. The record ends at the ring boundary.
                target = DATA_START + XATTR_BLOCK
                tail = JOURNAL_SECTORS - 3

                def xattr_sector(value):
                    header = struct.pack('<IIBB', XATTR_MAGIC, 1, len(XATTR_KEY), len(value))
                    return (header + XATTR_KEY + value).ljust(SECTOR, b'\0')

                def write_transaction(pos, seq, value):
                    desc = words(DESC_MAGIC, seq, 1, target).ljust(SECTOR, b'\0')
                    data = xattr_sector(value)
                    commit = words(COMMIT_MAGIC, seq, xor_words(desc, data)).ljust(SECTOR, b'\0')
                    for i, block in enumerate((desc, data, commit)):
                        write_sector(2 + pos + i, block)

                write_sector(target, xattr_sector(BEFORE_CHECKPOINT))
                write_transaction(tail, 350, AFTER_CHECKPOINT)
                # A valid older record remains at head after wrap. Replaying
                # past the published range would overwrite the recovered value.
                write_transaction(0, 20, STALE_JOURNAL_VALUE)
                write_sector(1, words(LOG_MAGIC, 0, tail, 350, 1).ljust(SECTOR, b'\0'))
            else:
                log = bytearray(SECTOR)
                struct.pack_into('<IIIII', log, 0, LOG_MAGIC, 0, 0, 0, 0)
                write_sector(1, log)
        elif action == 'verify':
            sb = read_sector(0)
            expected_mounts = 1 if scenario == 'mkfs' else 4
            if u32(sb) != JFS_MAGIC or u32(sb, 68) != expected_mounts:
                raise ValueError('filesystem was reformatted or not mounted')
            log = read_sector(1)
            if (u32(log) != LOG_MAGIC or u32(log, 4) >= JOURNAL_SECTORS
                    or u32(log, 4) != u32(log, 8) or u32(log, 16) != 0):
                raise ValueError('journal was not left clean')
            if scenario == 'mkfs' and (u32(sb, 8), u32(sb, 36), u32(sb, 56)) != (38924, 36864, 36863):
                raise ValueError('mkfs geometry exceeds bitmap or partition')

            # Find the file through the root directory, not a presumed inode.
            root = read_sector(DATA_START)
            entries = []
            for off in range(0, SECTOR, 64):
                found, typ, length = struct.unpack_from('<IHH', root, off)
                if typ == 1 and length == 8 and root[off + 8:off + 16] == b'nvme.dat':
                    entries.append(found)
            if len(entries) != 1 or not 2 <= entries[0] < 4096:
                raise ValueError('VFS workload did not create nvme.dat')
            ino = entries[0]
            imap = read_sector(1026)
            if not imap[ino // 8] & (1 << (ino % 8)):
                raise ValueError('nvme.dat inode is not allocated')
            off = ino % 4 * 128
            inode = read_sector(1036 + ino // 4)[off:off + 128]
            if struct.unpack_from('<H', inode)[0] != 1 or u32(inode, 4) != 1:
                raise ValueError('invalid nvme.dat inode')
            bitmap = b''.join(read_sector(1027 + i) for i in range(9))
            if scenario == 'full':
                if bitmap != b'\xff' * len(bitmap):
                    raise ValueError('full bitmap changed')
                if any(inode[8:16]) or any(inode[32:88]):
                    raise ValueError('exhausted allocation changed the file size or block pointers')
                # The root block contains the empty file's directory entry. No
                # other block, including those beyond the bitmap, may be written.
                disk.seek(base + (DATA_START + 1) * SECTOR)
                remaining = size - (DATA_START + 1) * SECTOR
                while remaining:
                    n = min(remaining, 1 << 20)
                    if disk.read(n).count(0) != n:
                        raise ValueError('exhausted allocation wrote into the data area')
                    remaining -= n
            else:
                length = 40000
                blocks = (length + SECTOR - 1) // SECTOR
                if (u32(inode, 8), u32(inode, 12)) != (length, blocks):
                    raise ValueError('nvme.dat has the wrong persisted length')
                used = {0}

                def allocated_block(block):
                    if (block in used or block >= len(bitmap) * 8
                            or not bitmap[block // 8] & (1 << (block % 8))):
                        raise ValueError(f'invalid, unallocated, or multiply referenced JFS block {block}')
                    used.add(block)
                    return read_sector(DATA_START + block)

                if scenario == 'recovery':
                    # Follow the root inode's xattr pointer to the home block.
                    # The expected value is independent of the on-disk journal.
                    xattr = allocated_block(u32(read_sector(1036), 128 + 88))
                    magic, count, key_len, value_len = struct.unpack_from('<IIBB', xattr)
                    key_end = 10 + key_len
                    if (magic != XATTR_MAGIC or count != 1 or xattr[10:key_end] != XATTR_KEY
                            or xattr[key_end:key_end + value_len] != AFTER_CHECKPOINT):
                        raise ValueError('root xattr did not retain the published journal value')

                indirect = allocated_block(u32(inode, 80))
                for block in range(blocks):
                    ref = u32(inode, 32 + block * 4) if block < 12 else u32(indirect, (block - 12) * 4)
                    lo = block * SECTOR
                    want = bytes((i * 31 + 7 * 17 + (i >> 11)) & 255
                                 for i in range(lo, min(lo + SECTOR, length)))
                    if allocated_block(ref)[:len(want)] != want:
                        raise ValueError(f'nvme.dat content mismatch at byte {lo}')
        else:
            raise ValueError('unknown action')


if __name__ == '__main__':
    if len(sys.argv) != 4 or sys.argv[1] not in ('seed', 'verify') or sys.argv[3] not in ('recovery', 'full', 'mkfs'):
        raise SystemExit('usage: jfs_recovery.py seed|verify IMAGE recovery|full|mkfs')
    try:
        run(*sys.argv[1:])
    except ValueError as exc:
        raise SystemExit(str(exc)) from exc
