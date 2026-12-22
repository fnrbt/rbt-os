# j2_content_check.py GOLDEN_DIR NAME W H [band x,y,w,h]  (run before blessing a J2 golden)
# Independent check of a candidate golden pair (not "whatever came out"):
#  pipe A = the primary demo scene: pixel-equal to the pre-existing,
#           reviewed s-dp1080_pipeA.png outside the kernel-console band;
#  pipe B = exactly the mode's resolution W x H; its top-left box is the
#           mirror of pipe A (pixel-equal, band included: same frame) and
#           everything outside that box is black.
import sys
from PIL import Image, ImageChops
gd, name, W, H = sys.argv[1], sys.argv[2], int(sys.argv[3]), int(sys.argv[4])
band = tuple(int(v) for v in (sys.argv[5] if len(sys.argv) > 5 else "0,518,1024,250").split(","))
ref = Image.open("/home/dave/Dev/fsc/models/gpu/harness/reference/j2/s-dp1080_pipeA.png").convert("RGB")
a = Image.open(f"{gd}/{name}_pipeA.png").convert("RGB")
b = Image.open(f"{gd}/{name}_pipeB.png").convert("RGB")
fails = []
if a.size != ref.size: fails.append(f"pipe A size {a.size} != {ref.size}")
else:
    m1, m2 = a.copy(), ref.copy()
    x, y, w, h = band
    for im in (m1, m2): im.paste((0, 0, 0), (x, y, x + w, y + h))
    d = ImageChops.difference(m1, m2).getbbox()
    if d: fails.append(f"pipe A differs from reviewed demo scene at {d}")
if b.size != (W, H): fails.append(f"pipe B size {b.size} != {(W, H)}")
else:
    aw, ah = a.size
    bw, bh = min(aw, W), min(ah, H)
    d = ImageChops.difference(a.crop((0, 0, bw, bh)), b.crop((0, 0, bw, bh))).getbbox()
    if d: fails.append(f"pipe B mirror box differs at {d}")
    rest = b.copy(); rest.paste((0, 0, 0), (0, 0, bw, bh))
    if rest.getbbox(): fails.append(f"pipe B not black outside the mirror box: {rest.getbbox()}")
print(("CONTENT OK " if not fails else "CONTENT FAIL ") + name + " " + "; ".join(fails))
sys.exit(1 if fails else 0)
