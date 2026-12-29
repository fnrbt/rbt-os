"""The boot volume's file directory: RBT_BOOT_MEDIA in volume.h.

native.py fills it, pack.py maps it and catalog.py reads it back. This file must
not import pefile, which catalog.py does without.

The directory is a header and one record per file, zero-filled to whole pages.
It always has two pages. The third is mapped only when the records need it, so
a smaller directory is the same as before the third page existed.
"""

import struct

PAGE = 4096
ADDRESS = 0xe02000
PAGES_MIN, PAGES_MAX = 2, 3  # PAGES_MAX is RBT_MEDIA_PAGES in volume.h.
HEADER = struct.Struct('<II')  # File count, zero.
RECORD = struct.Struct('<IIII96s')  # Offset, size, image RVA, zero, UTF-16 name.
NAME_MAX = 96 // 2 - 1  # The name's 48 units include the terminator.


def capacity(pages):
    """Return how many whole records fit in this many pages."""
    return (pages * PAGE - HEADER.size) // RECORD.size


FILE_MAX = capacity(PAGES_MAX)


def page_count(count):
    """Return how many pages the directory of count files has."""
    if not 0 <= count <= FILE_MAX:
        raise ValueError(f'{count} boot volume files exceed the limit of {FILE_MAX}')
    return max(PAGES_MIN, (HEADER.size + count * RECORD.size + PAGE - 1) // PAGE)


def file_count(media):
    """Check an unpadded directory's header and length. Return its file count."""
    if len(media) < HEADER.size:
        raise ValueError(f'boot volume directory of {len(media)} bytes has no header')
    count, reserved = HEADER.unpack_from(media)
    page_count(count)
    if reserved or len(media) != HEADER.size + count * RECORD.size:
        raise ValueError(f'malformed boot volume directory: {len(media)} bytes for {count} files')
    return count


def map_directory(media, pages):
    """Map an unpadded directory read-only. Nothing else may use any of its possible pages."""
    file_count(media)
    for at in range(ADDRESS, ADDRESS + PAGES_MAX * PAGE, PAGE):
        if at in pages:
            raise ValueError(f'boot volume directory overlaps the mapped page at RVA {at:#x}')
    # The length was just checked, so this gives page_count() pages.
    for at in range(0, max(PAGES_MIN * PAGE, len(media)), PAGE):
        pages[ADDRESS + at] = (1, bytes(media[at:at + PAGE]).ljust(PAGE, b'\0'))
