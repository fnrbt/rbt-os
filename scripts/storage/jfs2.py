"""JFS2 disk encoder and offline consistency checker. All addresses are sectors."""
from dataclasses import dataclass
import struct
import zlib

SECTOR = 512
JFS_MAGIC, LOG_MAGIC, DESC_MAGIC = 0x4A465332, 0x4A4C4732, 0x4A445332
INODE, INDEX, ATTR = 0x494E4F32, 0x49445832, 0x58415432
MAP_BITS = 496 * 8

# The one directory a provisioned root may hold, and the root-level tokens beside
# it. The limits bound the Documents grant: like VfsScope, the entry count leaves
# out Documents itself, while the depth is a whole path and so includes it.
DOCUMENTS, TREE_MARKER, POWERBOX, GRANTS = b'Documents', b'powerbox-tree', b'powerbox', b'grants'
GRANTED, REVOKED = b'\1\1', b'\1\0'
DOCUMENT_BYTES, DOCUMENT_ENTRIES, DOCUMENT_DEPTH = 16 << 20, 1024, 32


def require(ok, message):
    if not ok:
        raise ValueError(message)


def u32(data, offset=0):
    return struct.unpack_from('<I', data, offset)[0]


def u64(data, offset=0):
    return struct.unpack_from('<Q', data, offset)[0]


def seal(sector, data):
    raw = bytearray(data)
    require(len(raw) == SECTOR, 'short metadata sector')
    struct.pack_into('<Q', raw, 496, sector)
    struct.pack_into('<I', raw, 508, zlib.crc32(raw[:508]))
    return raw


def checked(sector, raw):
    require(len(raw) == SECTOR and u64(raw, 496) == sector and u32(raw, 508) == zlib.crc32(raw[:508]),
            f'metadata checksum or identity mismatch at sector {sector}')
    return raw


def record(fmt, *values):
    return bytearray(struct.pack('<' + fmt, *values).ljust(SECTOR, b'\0'))


@dataclass(frozen=True)
class Geometry:
    total: int

    @property
    def maps(self):
        return self.total // MAP_BITS + 1

    @property
    def capacity(self):
        return max(96, self.total // 24 + self.maps)

    @property
    def map_start(self):
        return 2 + self.capacity * 2

    @property
    def pool(self):
        return self.map_start + self.maps

    def physical(self, obj):
        require(1 <= obj <= self.total - self.pool, f'invalid object {obj}')
        return self.pool + obj - 1

    def superblock(self, mounts=0):
        return seal(0, record('II5Q', JFS_MAGIC, 2, self.total, self.capacity, self.map_start, self.pool, mounts))


def log_header(seq, count):
    return seal(1, record('I4xQQ', LOG_MAGIC, seq, count))


def descriptor(i, seq, target, raw):
    return seal(2 + 2 * i, record('I4xQQQI', DESC_MAGIC, seq, i, target, zlib.crc32(raw)))


def valid_name(name):
    return 1 <= len(name) <= 255 and b'/' not in name and b'\0' not in name and name not in (b'.', b'..')


def valid_scope_name(name):
    """A JFS name that is also one VfsScope.validatePath component."""
    return valid_name(name) and all(32 <= c < 127 and c != 0x5C for c in name)


def pack_index(page):
    raw = record('II', INDEX, u32(page, 4))
    runs = 0
    i = 0
    while i < 32:
        obj = u64(page, 16 + i * 12)
        if not obj:
            i += 1
            continue
        start = i
        while i < 32 and u64(page, 16 + i * 12) == obj + i - start:
            struct.pack_into('<I', raw, 352 + i * 4, u32(page, 24 + i * 12))
            i += 1
        struct.pack_into('<BBQ', raw, 16 + runs * 10, start, i - start, obj)
        runs += 1
    struct.pack_into('<I', raw, 8, runs)
    return raw


class Builder:
    """Build a seed in memory so validation precedes exclusive image creation.

    Entries go in the root unless given a parent, a node returned by mkdir. The
    caller must not add one name twice to the same directory."""
    def __init__(self, geometry):
        self.geo = geometry
        self.objects = []
        self.metadata = set()
        self.root = self.inode(2)

    def new(self, data, metadata=True):
        require(len(self.objects) < self.geo.total - self.geo.pool, 'seed files exceed partition capacity')
        self.objects.append(data)
        if metadata:
            self.metadata.add(len(self.objects))
        return len(self.objects)

    def inode(self, kind, parent=1):
        p = record('IIQQQ', INODE, kind, len(self.objects) + 1, 0, parent)
        self.new(p)
        return p

    def insert(self, node, key, obj, crc=0):
        depth = u32(node, 40)
        needed = max(1, (key.bit_length() + 4) // 5)
        while depth < needed:
            depth = depth + 1 if depth else needed
            root = self.new(record('II8xQ', INDEX, depth, u64(node, 32)))
            struct.pack_into('<QI', node, 32, root, depth)
        page = self.objects[u64(node, 32) - 1]
        while depth:
            depth -= 1
            pos = 16 + ((key >> (depth * 5)) & 31) * 12
            child = u64(page, pos)
            if not depth:
                struct.pack_into('<QI', page, pos, obj, crc)
                return child
            if not child:
                child = self.new(record('II', INDEX, depth))
                struct.pack_into('<Q', page, pos, child)
            page = self.objects[child - 1]

    def link(self, name, kind, parent):
        require(valid_name(name), 'invalid JFS name')
        parent = self.root if parent is None else parent
        node = self.inode(kind, u64(parent, 8))
        obj = u64(node, 8)
        first = u64(parent, 72)
        if first:
            struct.pack_into('<Q', self.objects[first - 1], 56, obj)
        struct.pack_into('<Q', parent, 72, obj)
        struct.pack_into('<Q', parent, 16, u64(parent, 16) + 1)
        previous = self.insert(parent, zlib.crc32(name) & 0xfffff, obj)
        struct.pack_into('<IQQQ', node, 44, len(name), first, 0, previous)
        node[96:96 + len(name)] = name
        return node

    def mkdir(self, name, parent=None):
        return self.link(name, 2, parent)

    def add(self, name, data, parent=None):
        node = self.link(name, 1, parent)
        struct.pack_into('<Q', node, 16, len(data))
        for i in range(0, len(data), SECTOR):
            raw = data[i:i + SECTOR].ljust(SECTOR, b'\0')
            self.insert(node, i // SECTOR, self.new(raw, False), zlib.crc32(raw))
        return node

    def write(self, disk, base, mounts=0, free=None):
        def put(lba, raw):
            disk.seek(base + SECTOR * lba)
            disk.write(raw)
        allocated = len(self.objects) if free is None else self.geo.total - self.geo.pool - free
        require(allocated >= len(self.objects), 'fixture exceeds partition')
        put(1, log_header(0, 0))
        for i in range(self.geo.maps):
            bits = min(MAP_BITS, max(0, allocated - i * MAP_BITS))
            bitmap = ((1 << bits) - 1).to_bytes(SECTOR, 'little')
            sector = self.geo.map_start + i
            put(sector, seal(sector, bitmap))
        for obj, data in enumerate(self.objects, 1):
            sector = self.geo.physical(obj)
            if obj in self.metadata and u32(data) == INDEX:
                data = pack_index(data)
            put(sector, seal(sector, data) if obj in self.metadata else data)
        put(0, self.geo.superblock(mounts))


class Volume:
    def __init__(self, disk, base, overlay=None):
        self.disk, self.base, self.overlay = disk, base, overlay or {}
        sb = checked(0, self.read(0))
        self.geo = Geometry(u64(sb, 8))
        self.mounts = u64(sb, 40)
        require(sb == self.geo.superblock(self.mounts) and self.geo.total > self.geo.pool, 'invalid JFS2 geometry')
        self.seq, self.count = struct.unpack_from('<QQ', checked(1, self.read(1)), 8)
        require(self.count <= self.geo.capacity and self.read(1) == log_header(self.seq, self.count), 'bad redo header')

    def read(self, lba):
        if lba in self.overlay:
            return self.overlay[lba]
        self.disk.seek(self.base + SECTOR * lba)
        data = self.disk.read(SECTOR)
        require(len(data) == SECTOR, f'short read at sector {lba}')
        return data

    def redo(self, unpublished=False):
        # Also inspect a durable but unpublished redo prefix in crash tests.
        changes = {}
        for i in range(self.geo.capacity if unpublished else self.count):
            pos = 2 + i * 2
            desc = self.read(pos)
            if unpublished and (u32(desc) != DESC_MAGIC or u64(desc, 8) != self.seq):
                break
            raw = self.read(pos + 1)
            target = u64(desc, 24)
            require(self.geo.map_start <= target < self.geo.total and target not in changes and
                    desc == descriptor(i, self.seq, target, raw), f'invalid redo pair {i}')
            changes[target] = raw
        return changes

    def meta(self, obj):
        sector = self.geo.physical(obj)
        return checked(sector, self.read(sector))

    def bitmap(self, i):
        lba = self.geo.map_start + i
        return checked(lba, self.read(lba))[:496]

    def index(self, obj, depth):
        if not obj:
            return
        require(1 <= depth <= 11, 'invalid tree depth')
        page = self.meta(obj)
        require((u32(page), u32(page, 4)) == (INDEX, depth), 'invalid index')
        runs = u32(page, 8)
        require(runs <= 32, 'invalid extent count')
        end = 0
        for i in range(runs):
            start, length, child = struct.unpack_from('<BBQ', page, 16 + i * 10)
            require(start >= end and length and start + length <= 32, 'invalid extent')
            end = start + length
            for j in range(start, end):
                yield j, child + j - start, u32(page, 352 + j * 4)

    def leaves(self, node, claim):
        def walk(obj, depth, prefix):
            if obj:
                claim(obj)
            for i, child, crc in self.index(obj, depth):
                key = prefix * 32 + i
                if depth == 1:
                    yield key, child, crc
                else:
                    yield from walk(child, depth - 1, key)
        yield from walk(u64(node, 32), u32(node, 40), 0)

    def contents(self, node, claim):
        size = u64(node, 16)
        for key, child, crc in self.leaves(node, claim):
            claim(child)
            data = self.read(self.geo.physical(child))
            require(zlib.crc32(data) == crc and key * SECTOR < size, f'bad file data at {child}')
            n = min(SECTOR, size - key * SECTOR)
            require(not any(data[n:]), f'nonzero EOF padding at {child}')
            yield key * SECTOR, data[:n]

    def directory(self, obj, claim):
        root = self.meta(obj)
        require((u32(root), u32(root, 4), u64(root, 8)) == (INODE, 2, obj), 'invalid directory')
        entries = {}
        for key, child, _ in self.leaves(root, claim):
            while child:
                claim(child)
                p = self.meta(child)
                name = p[96:96 + u32(p, 44)]
                require((u32(p), u64(p, 8), u64(p, 24)) == (INODE, child, obj) and valid_name(name)
                        and name not in entries and zlib.crc32(name) & 0xfffff == key, f'bad entry {name!r}')
                entries[name] = p
                child = u64(p, 64)
        prev, current = 0, u64(root, 72)
        for _ in range(len(entries)):
            p = self.meta(current)
            require(u64(p, 56) == prev and entries.get(p[96:96 + u32(p, 44)]) == p, 'broken sibling link')
            prev, current = current, u64(p, 48)
        require(current == 0 and len(entries) == u64(root, 16), 'wrong directory length')
        return entries

    def snapshot(self, reserved=0, powerbox_documents=False):
        """Check the whole volume and return its files by name.

        Any directory is an error, unless powerbox_documents is set. The volume
        must then hold a provisioned Documents tree within its limits: the
        immutable tree marker enabled, and the grants and powerbox records each
        exactly granted or revoked. Revocation does not affect integrity, and a
        successful check conveys no authority. Nested files are named by
        slash-joined paths; each directory is listed as 'path/' with value None."""
        owners = set()
        def claim(obj):
            self.geo.physical(obj)
            require(obj not in owners, f'aliased object {obj}')
            owners.add(obj)
        def attrs(node):
            obj = u64(node, 80)
            if obj:
                claim(obj)
                require(u32(self.meta(obj)) == ATTR, 'invalid attribute sector')
        claim(1)
        attrs(self.meta(1))
        files = {}
        entries = size = 0
        def walk(directory, path):
            nonlocal entries, size
            for name, node in self.directory(directory, claim).items():
                attrs(node)
                full = path + (name,)
                if path:
                    entries += 1
                    require(valid_scope_name(name) and len(full) <= DOCUMENT_DEPTH and entries <= DOCUMENT_ENTRIES,
                            f'document name, depth or entry limit: {name!r}')
                if powerbox_documents and u32(node, 4) == 2 and (path or name == DOCUMENTS):
                    files[b'/'.join(full).decode() + '/'] = None
                    walk(u64(node, 8), full)
                    continue
                require(u32(node, 4) == 1 and u64(node, 16) <= self.geo.total * SECTOR, 'not a flat seed file')
                if path:
                    size += u64(node, 16)
                    require(size <= DOCUMENT_BYTES, 'documents exceed the byte limit')
                data = bytearray(u64(node, 16))
                for offset, part in self.contents(node, claim):
                    data[offset:offset + len(part)] = part
                files[b'/'.join(full).decode()] = bytes(data)
        walk(1, ())
        if powerbox_documents:
            require(DOCUMENTS.decode() + '/' in files and
                    files.get(TREE_MARKER.decode()) == GRANTED and
                    all(files.get(name.decode()) in (GRANTED, REVOKED) for name in (GRANTS, POWERBOX)),
                    'not a provisioned Documents tree')
        maps = bytearray(self.geo.maps * 496)
        for obj in owners:
            maps[(obj - 1) // 8] |= 1 << ((obj - 1) % 8)
        for obj in range(2, reserved + 1):
            require(obj not in owners, 'write to reserved object')
            maps[(obj - 1) // 8] |= 1 << ((obj - 1) % 8)
        require(maps == b''.join(self.bitmap(i) for i in range(self.geo.maps)), 'orphan or free object')
        return files
