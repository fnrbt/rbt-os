#!/usr/bin/env python3
"""Read text back from a screenshot of the OS console (track J).

The OS draws text with the 8x16 font in lib/graphics/font.fs (fontGlyphs, MSB = left
pixel).  Each 8x16 cell of the given grid is matched against every glyph:
a pixel is "on" when it differs from the background colour.  Unknown cells
print as '?', blank cells as ' '.

usage: screen_text.py IMAGE X0 Y0 COLS ROWS [BG_RGB_HEX] [FONT_FS]
prints ROWS lines (trailing blanks stripped).
"""
import re
import sys
from pathlib import Path

from PIL import Image


def load_font(path):
    text = Path(path).read_text()
    body = text[text.index("fontGlyphs"):]
    body = re.sub(r"//[^\n]*", "", body)          # drop the per-glyph comments
    vals = [int(v, 16) for v in re.findall(r"0x[0-9A-Fa-f]+", body)]
    glyphs = {}
    for ch in range(128):
        rows = tuple(vals[ch * 16:(ch + 1) * 16])
        if len(rows) == 16 and rows not in glyphs:
            glyphs[rows] = ch
    return glyphs


def main():
    if len(sys.argv) < 6:
        sys.exit(__doc__)
    img = Image.open(sys.argv[1]).convert("RGB")
    x0, y0, cols, rows = (int(v) for v in sys.argv[2:6])
    bg = int(sys.argv[6], 16) if len(sys.argv) > 6 else 0
    font = sys.argv[7] if len(sys.argv) > 7 else str(Path(__file__).resolve().parent.parent / "lib/graphics/font.fs")
    glyphs = load_font(font)
    bg_rgb = ((bg >> 16) & 255, (bg >> 8) & 255, bg & 255)
    px = img.load()
    w, h = img.size
    for r in range(rows):
        line = []
        for c in range(cols):
            x, y = x0 + c * 8, y0 + r * 16
            if x + 8 > w or y + 16 > h:
                break
            bits = []
            for yy in range(16):
                b = 0
                for xx in range(8):
                    if px[x + xx, y + yy] != bg_rgb:
                        b |= 0x80 >> xx
                bits.append(b)
            ch = glyphs.get(tuple(bits))
            line.append(" " if ch is not None and ch <= 32 else (chr(ch) if ch is not None else "?"))
        print("".join(line).rstrip())


if __name__ == "__main__":
    main()
