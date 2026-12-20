"""Private, sparse SD fixtures and independent command/media checks for test_sdhci.sh."""
import hashlib
import os
import re
import secrets
import struct
import sys
import zlib
from pathlib import Path


SDHC, STALE, EMMC = 8388608, 262144, 16777216
CARDS = (131072, SDHC, STALE)
if os.environ.get('SDHCI_EMMC') == '1':
    CARDS += (EMMC,)


def pattern(blocks):
    return struct.pack('<256I', *(0x53440000 ^ blocks ^ i for i in range(256)))


def permit(key, blocks):
    return (key + struct.pack('>Q', blocks)).ljust(512, b'\0')


def sectors(key, blocks, written=False):
    def data(lba, n):
        return hashlib.shake_256(struct.pack('<QQ', blocks, lba)).digest(n * 512)

    mbr = bytearray(data(0, 1))
    mbr[446:] = bytes(66)
    struct.pack_into('<B3xII', mbr, 450, 0x0c, 2048, 8192)
    mbr[510:] = b'\x55\xaa'
    if blocks == STALE:
        key = key[:23] + bytes([key[23] ^ 1]) + key[24:]
    tail = pattern(blocks) if written else data(blocks - 2, 1) + data(blocks - 1, 1)
    return {0: mbr, 1: permit(key, blocks), 4095: data(4095, 2),
            blocks - 3: data(blocks - 3, 1), blocks - 2: tail}


def crc(blocks, lba, data):
    return f'blocks={blocks} lba={lba} count={len(data) // 512} crc={zlib.crc32(data):08x}\n'


def prepare():
    key = b'RBTSDW01' + secrets.token_bytes(16) + b'END!'
    Path('authorize').write_bytes(key)
    reads, writes = [], []
    for blocks in CARDS:
        image = sectors(key, blocks)
        checks = [crc(blocks, 0, image[0]), crc(blocks, 4095, image[4095]),
                  crc(blocks, blocks - 1, image[blocks - 2][512:])]
        if blocks == EMMC:
            Path('expected.emmc').write_text(''.join(sorted(checks)))
            continue
        reads.extend(checks)
        Path(f'permit-{blocks}').write_bytes(permit(key, blocks))
        if blocks != STALE:
            Path(f'pattern-{blocks}').write_bytes(pattern(blocks))
            writes.append(crc(blocks, blocks - 2, pattern(blocks)))
    Path('expected.ro').write_text(''.join(sorted(reads)))
    Path('expected.rw').write_text(''.join(sorted(reads + writes)))


def fresh():
    key = Path('authorize').read_bytes()
    for index, blocks in enumerate(CARDS):
        with open(f'card{index}.raw', 'xb') as card:
            card.truncate(blocks * 512)
            for lba, data in sectors(key, blocks).items():
                card.seek(lba * 512)
                card.write(data)


def verify(name, policy):
    key = Path('authorize').read_bytes()
    expected_args = []
    for index, blocks in enumerate(CARDS):
        written = policy == 'rw' and blocks not in (STALE, EMMC)
        if written:
            scale = 1 if blocks == SDHC else 512
            expected_args.extend([scale * (blocks - 2), scale * (blocks - 1)])
        image = Path(f'card{index}.raw').rename(f'{name}-card{index}.raw')
        with image.open('rb') as card:
            if os.fstat(card.fileno()).st_size != blocks * 512:
                sys.exit(f'{image}: size changed')
            for lba, data in sectors(key, blocks, written).items():
                card.seek(lba * 512)
                if card.read(len(data)) != data:
                    sys.exit(f'{image}: unexpected data at LBA {lba}')
    # The image checks establish where bytes ended up; constrain *all* writes,
    # even same-data overwrites elsewhere, using independent controller events.
    trace = Path(f'{name}.trace').read_text()
    actual = [int(arg, 16) for arg in re.findall(r'sdhci_send_command CMD24 ARG\[0x([0-9a-fA-F]+)\]', trace)]
    if (sorted(actual) != sorted(expected_args) or 'sdhci_send_command CMD25 ' in trace or
            trace.count('sdcard_write_block') != len(expected_args)):
        sys.exit(f'{name}: unexpected write commands: {actual}, expected {expected_args}')
    if name == 'rbt':
        for write in trace.split('sdhci_send_command CMD24 ')[1:]:
            following = re.search(r'sdhci_send_command CMD(\d+) ARG\[0x([0-9a-fA-F]+)\]', write)
            if not following or following[1] != '13' or int(following[2], 16) == 0:
                sys.exit('missing addressed SEND_STATUS after SD write')


if __name__ == '__main__':
    if sys.argv[1:] == ['prepare']:
        prepare()
    elif sys.argv[1:] == ['fresh']:
        fresh()
    elif len(sys.argv) == 4 and sys.argv[1] == 'verify' and sys.argv[3] in ('ro', 'rw'):
        verify(*sys.argv[2:])
    else:
        sys.exit('use test_sdhci.sh')
