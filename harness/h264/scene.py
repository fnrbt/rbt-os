# Golden reference for the capture stub's scripted scene (services/graphics/cap_stub.fs,
# capSceneRender) and the CPU colour conversion (lib/media/h264enc.fs, bgraToNv12):
# same integer arithmetic, so the NV12 frames here are exactly what the OS
# fed the encoder.
def bg(x, y, w, h):
    return (255 << 24) | ((30 + (x * 60) // w) << 16) | ((40 + (y * 80) // h) << 8) | 120
def win(x, y):
    if y < 10: return 0xFF3050C0
    if (x // 4 + y // 6) % 5 == 0: return 0xFF202020
    return 0xFFF0F0F0
def text(x, sy):
    return 0xFF000000 if (x * 7 + sy * 13 + (x // 6) * (sy // 9) * 3) % 11 < 3 else 0xFFFFFFFF
def render(w, h, f):
    px = [[bg(x, y, w, h) for x in range(w)] for y in range(h)]
    ww, wh = w // 2, h // 2
    wx, wy = (10 + f * 3) % w, (20 + f) % h
    for y in range(wh):
        yy = wy + y
        if yy < h:
            row = px[yy]
            for x in range(ww):
                xx = wx + x
                if xx < w: row[xx] = win(x, y)
    tx, ty = w - w // 3, h - h // 3
    for y in range(h // 4):
        row = px[ty + y]
        for x in range(w // 4):
            row[tx + x] = text(x, y + f * 2)
    return px
def asr(v, s): return v >> s   # python >> on negatives is arithmetic, as in fsc
def nv12(px, w, h):
    Y = bytearray(w * h); UV = bytearray(w * h // 2)
    for y in range(0, h, 2):
        for x in range(0, w, 2):
            rs = gs = bs = 0
            for dy in (0, 1):
                for dx in (0, 1):
                    p = px[y + dy][x + dx]
                    b, g, r = p & 255, (p >> 8) & 255, (p >> 16) & 255
                    Y[(y + dy) * w + x + dx] = asr(47 * r + 157 * g + 16 * b + 128, 8) + 16
                    rs += r; gs += g; bs += b
            r, g, b = (rs + 2) >> 2, (gs + 2) >> 2, (bs + 2) >> 2
            UV[(y // 2) * w + x] = asr(-26 * r - 87 * g + 112 * b + 128, 8) + 128
            UV[(y // 2) * w + x + 1] = asr(112 * r - 102 * g - 10 * b + 128, 8) + 128
    return bytes(Y + UV)
