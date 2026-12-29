#!/usr/bin/env python3
"""Black-box Write test. Only the physical keys and scanout cross QMP."""
from functools import lru_cache
from pathlib import Path
import re
import signal
import socket
import struct
import subprocess
import sys
import time

from PIL import Image

sys.path.insert(0, str(Path(__file__).resolve().parent))
from render_probe_qmp import Qmp, SIZE, SerialProof, check_guest, connect, stop

# Nested compositor at (100,100), Write at (12,28) in that desktop.
X, Y = 112, 128
INK, PAPER, BLUE = (0, 0, 0), (255, 255, 255), (40, 91, 144)
CHROME = (217, 217, 217)
SELECTED_INK, SELECTED = (18, 58, 112), (229, 240, 255)
PAD = 12
LEFT, TOP = PAD + 3, PAD + 3
PITCH = 22
CLIENT = (320, 200)
BADGE = (47, 111, 219)


class Font:
    """Read the staged UI atlas independently of the guest's decoder."""
    def __init__(self, pages):
        self.pages = pages

    @staticmethod
    def coverage(page, offset, count):
        # Records start on a byte boundary. The five common coverage levels
        # have short MSB-first codes; the remaining values are 8-bit literals.
        bits = available = 0

        def take(n):
            nonlocal bits, available, offset
            if available < n:
                if offset >= len(page):
                    raise ValueError('truncated UI glyph coverage')
                bits = (bits << 8) | page[offset]
                available += 8
                offset += 1
            available -= n
            value = bits >> available
            bits &= (1 << available) - 1
            return value

        alpha = bytearray(count)
        for i in range(count):
            if take(1):
                alpha[i] = take(8)
            elif take(1):
                alpha[i] = 63 + 64 * take(2)
        return alpha

    @lru_cache(maxsize=512)
    def glyph(self, char):
        code = ord(char)
        if code >> 6 not in self.pages:
            raise ValueError(f'missing reference page for {char!r}')
        page = self.pages[code >> 6]
        offset, = struct.unpack_from('<H', page, 2 * (code & 63))
        if offset < 128:
            raise ValueError(f'missing reference glyph: {char!r}')
        advance, dx, dy, w, h = struct.unpack_from('<BbbBB', page, offset)
        alpha = self.coverage(page, offset + 5, w * h)
        if not advance or (not char.isspace() and not any(0 < a < 255 for a in alpha)):
            raise ValueError(f'invalid or monochrome reference glyph: {char!r}')
        return advance, dx, dy, w, alpha

    def width(self, text):
        return sum(self.glyph(c)[0] for c in text)

    def paint(self, image, x, y, text, fg):
        # PixelRaster rounds the two premultiplied terms separately. Blend
        # over the actual previous pixel (including neighbouring overhangs).
        pixels = image.load()
        for char in text:
            advance, dx, dy, w, alpha = self.glyph(char)
            for i, a in enumerate(alpha):
                if a:
                    px, py = x + dx + i % w, y + dy + i // w
                    if 0 <= px < image.width and 0 <= py < image.height:
                        pixels[px, py] = tuple((f * a + 127) // 255 + (b * (255 - a) + 127) // 255
                                               for f, b in zip(fg, pixels[px, py]))
            x += advance

    def __call__(self, text, fg=INK, bg=PAPER):
        image = Image.new('RGB', (self.width(text), 18), bg)
        self.paint(image, 0, 0, text, fg)
        return image


def font_reader(path):
    data = memoryview(path.read_bytes())
    count = 0x110000 >> 6
    index_size = (count + 1) * 4
    if len(data) < index_size:
        raise ValueError(f'truncated UI font index in {path}')
    offsets = struct.unpack_from(f'<{count + 1}I', data)
    if offsets[0] != index_size or offsets[-1] != len(data):
        raise ValueError(f'invalid UI font extent in {path}')
    pages = {}
    for index in range(count):
        start, end = offsets[index], offsets[index + 1]
        if start != end:
            if end - start < 128 or end > len(data):
                raise ValueError(f'invalid UI font page {index} in {path}')
            pages[index] = data[start:end]
    if not pages:
        raise ValueError(f'no UI glyph pages in {path}')
    return Font(pages)


def selection(im):
    # A long run of highlight pixels identifies the selected row independently
    # of its width, corner radius, or the compositor clamping the popup.
    rgb = im.tobytes()
    fill = bytes(SELECTED) * 48
    start = rgb.find(fill)
    if start < 0:
        return None
    return start // 3 % im.width, start // (im.width * 3)


def selected_text(im, expected):
    # Locate a scanline with ink, then compare the complete candidate bitmap.
    # Repeated runs of the background alone are not evidence of conversion.
    rgb = im.tobytes()
    for row in range(expected.height):
        line = expected.crop((0, row, expected.width, row + 1)).tobytes()
        if line != bytes(SELECTED) * expected.width:
            offset = rgb.find(line)
            while offset >= 0:
                y, x = divmod(offset // 3, im.width)
                y -= row
                if offset % 3 == 0 and im.crop((x, y, x + expected.width, y + expected.height)) == expected:
                    return x, y
                offset = rgb.find(line, offset + 1)
            break
    return None


def exercise(qmp, vm, proof, work, deadline, glyphs):
    serial = work / 'serial.log'
    shot = work / 'scanout.ppm'

    def witness(name, matches):
        end = min(deadline, time.monotonic() + 6)
        while True:
            check_guest(vm, proof)
            qmp.command('screendump', filename=str(shot), device='render-gpu', head=0, format='ppm')
            with Image.open(shot) as im:
                # Include the desktop beyond the 320x200 client. Only the
                # provider's surface can paint there, not the application.
                if im.size == SIZE and matches(im.crop((X, Y, 516, 388))):
                    im.save(work / f'{name}.png')
                    return
            if time.monotonic() >= end:
                raise RuntimeError(f'{name}: unexpected pixels ({shot})')
            time.sleep(.08)

    def key(*codes):
        check_guest(vm, proof)
        qmp.command('send-key', keys=[{'type': 'qcode', 'data': c} for c in codes],
                    **{'hold-time': 60})
        time.sleep(.12)

    def traced(event, *codes):
        # A stale revoke from an earlier focus change is not evidence here.
        offset = serial.stat().st_size
        key(*codes)
        end = min(deadline, time.monotonic() + 5)
        with serial.open('rb') as log:
            while True:
                check_guest(vm, proof)
                log.seek(offset)
                if f'[IME] {event}'.encode() in log.read():
                    return
                if time.monotonic() >= end:
                    raise RuntimeError(f'missing IME event after {codes}: {event}')
                time.sleep(.05)

    def switch(source):
        # Nested Write has no desktop source badge. Require a new routing
        # event, then verify the actual script produced by that source.
        traced(f'source {source}', 'meta_l', 'spc')

    def type_keys(text):
        for code in text:
            key(code)

    def no_popup(im):
        rgb = im.tobytes()
        return (bytes(SELECTED) * 48 not in rgb and bytes((251, 252, 253)) * 48 not in rgb
                and bytes(BLUE) * 8 not in rgb)

    def sheet(text='', reading='', enabled=True, active=None):
        # Predict the entire editing area, not only dark pixels or the last
        # caret position. The popup may cover the area below the reading.
        x = LEFT + glyphs.width(text)
        y = TOP
        runs = []
        for char in reading:
            step = glyphs.width(char)
            if x + step > CLIENT[0] - LEFT:
                x = LEFT
                y += PITCH
            runs.append((x, y, char, step))
            x += step
        image = Image.new('RGB', CLIENT, CHROME)
        w, h = CLIENT
        # Tk86 text control: focus ring, sunken bevel and white inset.
        if enabled:
            image.paste(INK, (PAD, PAD, w-PAD, h-PAD))
        a = PAD + 1
        image.paste((153,)*3, (a, a, w-a, h-a))
        image.paste((230,)*3, (a+1, a+1, w-a, h-a))
        image.paste(PAPER, (a+1, a+1, w-a-1, h-a-1))
        cx, cy = x, y
        if active:
            first, last = active
            cx, cy = runs[first][:2]
            for left, top, _, step in runs[first:last]:
                image.paste((199, 225, 255), (left, top, left+step, top+PITCH))
        if enabled:
            image.paste(INK, (max(LEFT, cx-1), cy, min(w-LEFT, cx+1), cy+PITCH))
        glyphs.paint(image, LEFT, TOP, text, INK)
        for left, top, char, step in runs:
            glyphs.paint(image, left, top, char, INK)
            image.paste(BLUE, (left, top+PITCH-2, left+step, top+PITCH-1))
        if reading:
            return image.crop((0, 0, image.width, y + PITCH))
        return image

    def shown(im, expected):
        return im.crop((0, 0, *expected.size)) == expected

    def idle(name, text='', enabled=True):
        expected = sheet(text, enabled=enabled)
        witness(name, lambda im: shown(im, expected) and no_popup(im))

    def committed(name, text):
        idle(name, text)
        for _ in text:
            key('backspace')
        idle(name + '-erased')

    def compose(name, reading, expected, prefix='', display=None, active=None, detail=None,
                predictions=(), selected_row=0):
        preedit = sheet(prefix, display or reading, active=active)
        left = LEFT + glyphs.width(prefix)
        y = preedit.height - PITCH
        candidate = glyphs(expected, SELECTED_INK, SELECTED)

        def visible(im):
            if not shown(im, preedit):
                return False
            pos = selected_text(im, candidate)
            if not pos:
                return False
            # Wisp's first entry starts 48px from the left, below a 44px
            # caption and 10px top inset. Measure the panel width from the
            # divider to check the compositor's right-edge clamp as well.
            panel_x, panel_y = pos[0] - 48, pos[1] - 54 - 38 * selected_row
            if not y + PITCH <= panel_y <= y + PITCH + 6:
                return False
            row = im.crop((0, panel_y + 40, im.width, panel_y + 41))
            divider = re.search(b'(?:\xe3\xe7\xed){48,}', row.tobytes())
            if not divider or divider.start() != 3 * (panel_x + 12):
                return False
            width = len(divider[0]) // 3 + 28
            if panel_x != min(left, im.width - width):
                return False
            if detail:
                caption = glyphs(detail, (58, 67, 80), (251, 252, 253))
                x, top = panel_x + 16, panel_y + 11
                if im.crop((x, top, x + caption.width, top + caption.height)) != caption:
                    return False
            for i, item in enumerate(predictions, 1):
                bitmap = glyphs(item, (43, 50, 61), (251, 252, 253))
                x, top = pos[0], pos[1] + 38 * i
                if im.crop((x, top, x + bitmap.width, top + bitmap.height)) != bitmap:
                    return False
            if left > 200:
                return selection(im.crop((CLIENT[0], 0, im.width, im.height))) is not None
            return True

        type_keys(reading)
        witness(name + '-candidates', visible)

    def convert(name, reading, expected, accept='spc'):
        compose(name, reading, expected, display=expected if accept == 'ret' else reading)
        key(accept)
        committed(name, expected)

    while proof.missing():
        check_guest(vm, proof)
        if time.monotonic() >= deadline:
            raise RuntimeError(f'boot: missing {proof.missing()}')
        time.sleep(.1)
    idle('ready')
    switch(1)
    compose('cancel', 'nihao', '你好')
    key('esc')
    idle('cancelled')

    # A second candidate must be reachable without committing or navigating
    # the editor. Then revoke the text target while composition is still live.
    shi = sheet(reading='shi')

    def highlighted(im, row, digit):
        top = TOP + PITCH + 6 + 44 + 38 * row
        pos = selection(im)
        keycap = glyphs(digit, PAPER, BADGE)
        x = LEFT + 28 - keycap.width // 2
        return (shown(im, shi) and pos and pos[1] == top + 2
                and im.crop((x, top + 10, x + keycap.width, top + 28)) == keycap)

    type_keys('shi')
    witness('first', lambda im: highlighted(im, 0, '1'))
    key('down')
    witness('second', lambda im: highlighted(im, 1, '2'))
    for _ in range(7):
        key('down')
    # Four rows fit below the caret. Prove that it is the ninth item,
    # rather than just any highlight visible beyond the bottom of Write.
    witness('scrolled', lambda im: highlighted(im, 3, '9')
            and selection(im.crop((0, CLIENT[1], im.width, im.height))) is not None)
    traced('revoke', 'tab')
    idle('disabled', enabled=False)
    type_keys('nihao')
    key('spc')
    idle('revoked', enabled=False)
    key('tab')
    idle('refocused')
    convert('hans-nihao', 'nihao', '你好')
    convert('hans-zhongguo', 'zhongguo', '中国', '1')
    convert('hans-taiwan', 'taiwan', '台湾')

    compose('before-switch', 'zhongguo', '中国')
    switch(2)
    idle('switch-cancelled')
    convert('hant-nihao', 'nihao', '你好')
    convert('hant-zhongguo', 'zhongguo', '中國')
    convert('hant-taiwan', 'taiwan', '台灣')

    switch(3)
    # Predictions are visible but never silently inserted. Verify the
    # unselected rows, the underlined literal and all three commit paths.
    compose('prediction', 'kyo', 'きょ', display='きょ', predictions=('今日', '京都'))
    key('ret')
    committed('literal', 'きょ')
    type_keys('kyo')
    key('down')
    compose('prediction-choice', '', '今日', display='今日', detail='きょう', selected_row=1)
    key('ret')
    committed('prediction-down', '今日')
    type_keys('kyo')
    key('3')
    committed('prediction-digit', '京都')

    compose('force-kana', 'nihon', '日本', display='日本')
    key('f6')
    kana = sheet(reading='にほん')
    witness('kana-preedit', lambda im: shown(im, kana))
    key('ret')
    committed('kana', 'にほん')
    type_keys('nihon')
    key('esc')
    witness('escape-kana', lambda im: shown(im, kana))
    key('esc')
    idle('escape-cleared')
    convert('nihon', 'nihon', '日本', 'ret')
    convert('kanji', 'kanji', '漢字', 'ret')

    weather = '今日は天気がいいです'
    compose('live', 'kyouhatenkigaiidesu', weather, display=weather)
    key('spc')
    compose('first-clause', '', '今日は', display=weather, active=(0, 3),
            detail='[きょうは] てんきが いいです')
    key('down')
    compose('alternative', '', '経は', display='経は天気がいいです', active=(0, 2),
            detail='[きょうは] てんきが いいです', selected_row=1)
    key('up')
    compose('restored', '', '今日は', display=weather, active=(0, 3),
            detail='[きょうは] てんきが いいです')
    key('shift', 'left')
    compose('shorter', '', '今日', display=weather, active=(0, 2),
            detail='[きょう] は てんきが いいです')
    key('shift', 'right')
    key('right')
    compose('second-clause', '', '天気が', display=weather, active=(3, 6),
            detail='きょうは [てんきが] いいです')
    key('left')
    key('shift', 'ret')
    # One frame must contain a permanent prefix, a still-underlined
    # suffix, its new focused clause, and the re-anchored private panel.
    compose('partial', '', '天気が', prefix='今日は', display='天気がいいです',
            active=(0, 3), detail='[てんきが] いいです')
    key('ret')
    committed('weather', weather)
    convert('study', 'watashihanihongowobenkyoushiteimasu', '私は日本語を勉強しています', 'ret')
    convert('tokyo', 'ashitatoukyouniikimasu', '明日東京に行きます', 'ret')

    switch(4)
    type_keys('ghbdtn')
    committed('russian', 'привет')
    switch(0)
    key('a')
    idle('us', 'a')

    # Push the right edge of the panel past the client. Unfocus the
    # enclosing compositor, then click its Motif title to refocus, leaving
    # Write's caret untouched. The old reading must not survive either step.
    prefix = 'a' + 'x' * ((216 - glyphs.width('a')) // glyphs.width('x'))
    type_keys(prefix[1:])
    idle('long-line', prefix)
    switch(1)
    compose('outside-client', 'nihao', '你好', prefix)
    traced('revoke', 'ctrl', 'alt', 'esc')
    idle('blurred', prefix, enabled=False)

    def move(dx, dy):
        qmp.command('input-send-event', events=[
            {'type': 'rel', 'data': {'axis': axis, 'value': value}}
            for axis, value in zip('xy', (dx, dy)) if value])
        time.sleep(.05)

    for _ in range(11):
        move(-100, -100)
    move(100, 89)
    move(100, 0)
    for down in (True, False):
        qmp.command('input-send-event', events=[
            {'type': 'btn', 'data': {'button': 'left', 'down': down}}])
        time.sleep(.05)
    idle('focus-restored', prefix)
    compose('fresh-session', 'taiwan', '台湾', prefix)
    switch(2)
    idle('outside-switch-cleared', prefix)


def main():
    directory, sockpath, limit, font, *command = sys.argv[1:]
    glyphs = font_reader(Path(font))
    work, sock = Path(directory), Path(sockpath)
    serial = work / 'serial.log'
    serial.touch()
    deadline = time.monotonic() + int(limit)
    with serial.open('rb') as stream, (work / 'qemu.log').open('wb') as log:
        proof = SerialProof(stream, 'software')
        proof.required = (b'[NEST] parent surface configured', b'[WINDOW] software frame presented')
        proof.opposite += (b'[NEST] repeated frame rejection', b'[NEST] parent stopped acknowledging',
                           b'[FOREIGN] fault', b'[IME] FAIL', b'[WINDOW] native window FAIL',
                           b'[WINDOW] native window unavailable FAIL', b'[WINDOW] cannot open window FAIL',
                           b'[WINDOW] closed')
        vm = subprocess.Popen(command, stdin=subprocess.DEVNULL, stdout=log, stderr=log)
        try:
            with socket.socket(socket.AF_UNIX) as channel:
                connect(channel, sock, vm, proof, deadline)
                channel.settimeout(5)
                with channel.makefile('rw', encoding='utf-8') as monitor:
                    qmp = Qmp(monitor)
                    exercise(qmp, vm, proof, work, deadline, glyphs)
                    qmp.command('quit')
                    if vm.wait(timeout=5) != 0:
                        raise RuntimeError(f'QEMU exited with status {vm.returncode}')
                    proof.read()
        finally:
            if vm.poll() is None:
                vm.terminate()
                try:
                    vm.wait(timeout=3)
                except subprocess.TimeoutExpired:
                    vm.kill()
                    vm.wait()
            sock.unlink(missing_ok=True)
    print(f'IME: PASS (nested Write, zh-Hans, zh-Hant, ja, ru, US, cancellation, revoke; {work})')


if __name__ == '__main__':
    signal.signal(signal.SIGTERM, stop)
    try:
        main()
    except (OSError, ValueError, RuntimeError, subprocess.SubprocessError, KeyboardInterrupt) as error:
        print(f'IME: FAIL: {error or "interrupted"}', file=sys.stderr)
        sys.exit(1)
