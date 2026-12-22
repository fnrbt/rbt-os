#!/usr/bin/env python3
"""What `v4l2-ctl --list-formats-ext` must show for a fakeusb profile, derived
from the same descriptor bytes the model serves (Core/Profiles/*.gen.fs,
generated from the reference lsusb dumps).

expected_formats(profile) -> per VS interface (in interface order):
    [(fourcc, [(w, h, [interval_s rounded to 3 places, ...]), ...]), ...]
Run as a script to print them.
"""
import os
import re
import sys

H = os.path.dirname(os.path.abspath(__file__))
GEN = {"c270": "C270.gen.fs", "b751": "ChiconyB751.gen.fs"}
GUIDS = {  # first 4 bytes of the GUID -> V4L2 fourcc (uvcvideo uvc_fmts table)
    b"YUY2": "YUYV", b"NV12": "NV12", b"M420": "M420", b"I420": "YU12",
    b"\x32\x00\x00\x00": "GREY", b"Y800": "GREY", b"Y8  ": "GREY", b"Y16 ": "Y16 ",
}


def config_bytes(profile):
    root = os.path.join(H, "..", "Core", "Profiles", GEN[profile])
    src = open(root).read()
    m = re.search(r"let config : byte\[\] =\s*\[\|(.*?)\|\]", src, re.S)
    return bytes(int(x, 16) for x in re.findall(r"0x([0-9a-fA-F]{2})uy", m.group(1)))


def expected_formats(profile):
    b = config_bytes(profile)
    out = []
    i = 0
    cls = sub = None
    cur = None
    while i + 2 <= len(b):
        ln, ty = b[i], b[i + 1]
        d = b[i:i + ln]
        if ln == 0:
            break
        if ty == 0x04:                      # interface
            cls, sub, alt = d[5], d[6], d[3]
            if cls == 0x0E and sub == 0x02 and alt == 0:
                cur = []
                out.append(cur)
            elif not (cls == 0x0E and sub == 0x02):
                cur = None
        elif ty == 0x24 and cur is not None:
            st = d[2]
            if st == 0x04:                  # FORMAT_UNCOMPRESSED
                cur.append([GUIDS.get(bytes(d[5:9]), "?" + d[5:9].hex()), []])
            elif st == 0x06:                # FORMAT_MJPEG
                cur.append(["MJPG", []])
            elif st == 0x10:                # FORMAT_FRAME_BASED
                cur.append([GUIDS.get(bytes(d[5:9]), "?" + d[5:9].hex()), []])
            elif st in (0x05, 0x07, 0x11) and cur:
                w = d[5] | d[6] << 8
                h = d[7] | d[8] << 8
                n = d[25 if st != 0x11 else 21]
                base = 26 if st != 0x11 else 26
                ivs = []
                if n:
                    for k in range(n):
                        o = base + 4 * k
                        ivs.append(round(int.from_bytes(d[o:o + 4], "little") / 1e7, 3))
                cur[-1][1].append((w, h, ivs))
        i += ln
    # VIDIOC_ENUM_FRAMESIZES as v4l2-ctl shows it: frame descriptors with the
    # same size (the B751 IR function has two 640x360 frames, 15 and 30 fps)
    # appear once, with the intervals of all of them
    res = []
    for vs in out:
        fl = []
        for f, sizes in vs:
            merged = []
            for w, h, iv in sizes:
                m = next((x for x in merged if x[0] == w and x[1] == h), None)
                if m:
                    m[2].extend(i for i in iv if i not in m[2])
                else:
                    merged.append((w, h, list(iv)))
            fl.append((f, merged))
        res.append(fl)
    return res


if __name__ == "__main__":
    for p in sys.argv[1:] or ["c270", "b751"]:
        for k, vs in enumerate(expected_formats(p)):
            print(p, "VS", k)
            for f, sizes in vs:
                print("  ", f, [(w, h, iv) for w, h, iv in sizes])
