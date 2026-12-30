"""Inspect Linux x86_64 ELF images mapped in this process.

Names are str or Path, absolute or relative to the cwd; symlinks are resolved.
"""
import os, struct

PAGE = os.sysconf("SC_PAGE_SIZE")

def path(name):
    return os.path.realpath(name)

def down(n):
    return n & -PAGE

def maps():  # (start, end, file offset, path or "")
    with open("/proc/self/maps") as f:
        rows = [line.rstrip("\n").split(None, 5) for line in f]
    return [(*(int(x, 16) for x in r[0].split("-")), int(r[2], 16), r[5] if len(r) > 5 else "")
            for r in rows]

def segments(name):  # PT_LOAD: (flags, offset, vaddr, filesz, memsz)
    with open(name, "rb") as f:  # headers only: images can be huge
        elf = f.read(64)
        phoff, (size, count) = struct.unpack_from("<Q", elf, 32)[0], struct.unpack_from("<HH", elf, 54)
        f.seek(phoff)
        table = f.read(size * count)
    ph = [struct.unpack_from("<IIQQQQQQ", table, i * size) for i in range(count)]
    return tuple((p[1], p[2], p[3], p[5], p[6]) for p in ph if p[0] == 1)

def base(name):  # load bias, requiring exactly one mapped image
    # Tiny files may map several PT_LOADs from file page 0, so count against the ELF.
    segs, real = segments(name), path(name)
    starts = [lo for lo, _, off, p in maps() if p == real and off == 0]
    want = sum(1 for s in segs if s[3] and down(s[1]) == 0)
    assert len(starts) == want > 0, f"{name}: {len(starts)} offset-0 mappings, want {want}"
    return min(starts) - down(segs[0][2])

def zero_fill(name):
    """Return (address, size) of the loaded image's whole anonymous zero-fill pages.

    Uses the writable PT_LOAD with the largest zero-fill; size is 0 if it has no
    whole page. This is a conservative proxy for a BSS heap, not its exact bounds:
    partial pages at either end are excluded, and other BSS objects may be included.
    """
    bias = base(name)
    _, _, va, filesz, memsz = max((s for s in segments(name) if s[0] & 2),
                                  key=lambda s: s[4] - s[3], default=(0,) * 5)
    lo, hi = down(bias + va + filesz + PAGE - 1), down(bias + va + memsz)
    return lo, max(0, hi - lo)
