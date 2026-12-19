#!/usr/bin/env python3
"""Record the two live RBT Windows apps, with PS/2 and scanout witnesses."""
from contextlib import ExitStack
import os
from pathlib import Path
import shutil
import signal
import subprocess
import sys
from tempfile import TemporaryDirectory
import time

from functools import lru_cache
from PIL import Image, ImageDraw, ImageFont

sys.path.insert(0, str(Path(__file__).resolve().parent))
from win_exec_check import CLOSE_BUTTON, Proof, SCREEN, qmp, qmp_session, stop_process, titlebar_close

CLIENT = (800, 600)
CLOCK_CLIENT = (320, 200)


FRAME = 4
TITLE_HEIGHT = 22
TITLE_COLORS = {(0x33, 0x5e, 0x93), (0x42, 0x49, 0x55)}
COVERED = 9
EXPLODED = 12
SMILE = 4
TILE_SIZE = 16
BOARD_SIDE = 9
GRID = (5, 33)
FACE = (65, 5)
PERIOD_NS = 100_000_000
CLIP_NS = 12_000_000_000
WITNESSES = ('before', 'revealed', 'timer', 'reset', 'clock')
CLOCK_INK = (0xe8, 0xf3, 0xff)
CLOCK_PAPER = (0x13, 0x24, 0x38)


@lru_cache(maxsize=32)
def console_face(width):
    path = Path(os.environ['REACTOS_SRC']) / 'media/fonts/lucon.ttf'
    return ImageFont.truetype(str(path), (width * 5 + 1) // 3, layout_engine=ImageFont.Layout.BASIC)


def paint_text(image, text, origin, cell, ink):
    """Independently render the reference face at the application's cell metrics."""
    x, y = origin
    w, h = cell
    face = console_face(w)
    for char in text:
        coverage = Image.new('L', cell)
        ImageDraw.Draw(coverage).text((0, (3 * h + 3) // 4), char, font=face, anchor='ls', fill=255)
        image.paste(ink, (x, y, x + w, y + h), coverage)
        x += w


def glyph_match(actual, reference):
    # The pinned ReactOS FreeType 2.10 and the independent host rasterizer
    # round edge coverage differently by one level. Compare every channel
    # at its exact coordinate; never tolerate shifts or missing strokes.
    return actual == reference or (len(actual) == len(reference) and
                                    all(abs(a - b) <= 1 for a, b in zip(actual, reference)))


def region(origin, dx, dy, w, h):
    x, y = origin[0] + dx, origin[1] + dy
    return x, y, x + w, y + h


def client_origins(image):
    """Find both native extents from the actual compositor decorations."""
    if image.size != SCREEN or image.mode != 'RGB':
        return []
    scan = image.tobytes()
    close_run = bytes(CLOSE_BUTTON) * 10
    origins = []
    found = scan.find(close_run)
    while found >= 0:
        if found % 3 == 0:
            row, col = divmod(found // 3, SCREEN[0])
            for width, height in (CLIENT, CLOCK_CLIENT):
                x, y = col - (width - 15), row + 16
                if not (FRAME <= x <= SCREEN[0] - width - FRAME and
                        TITLE_HEIGHT <= y <= SCREEN[1] - height - FRAME):
                    continue
                title = image.getpixel((x - FRAME, y - TITLE_HEIGHT))
                title_row = image.crop(region((x, y), -FRAME, -TITLE_HEIGHT, width + 2 * FRAME, 1))
                close = image.crop((col, row, col + 10, row + 10))
                if (title in TITLE_COLORS and title_row.getcolors() == [(title_row.width, title)]
                        and close.getcolors() == [(100, CLOSE_BUTTON)]
                        and image.getpixel((x - FRAME, y + height // 2)) == title
                        and image.getpixel((x + width, y + height // 2)) == title):
                    origins.append((x, y))
                    break
        found = scan.find(close_run, found + 1)
    return origins


def load_sprites(path, width, height, count):
    with Image.open(path) as bmp:
        sheet = bmp.convert('RGB')
    # WinMine's LED bitmap has unused pixels at the right and bottom;
    # BitBlt reads only the source rectangle for each digit.
    if sheet.width < width or sheet.height < height * count:
        raise RuntimeError(f'WinMine sprite rectangles do not fit {path}')
    return [sheet.crop((0, i * height, width, (i + 1) * height)).tobytes()
            for i in range(count)]


class MineSprites:
    def __init__(self, directory):
        self.tiles = {pixels: i for i, pixels in enumerate(
            load_sprites(directory / 'mines.bmp', TILE_SIZE, TILE_SIZE, 16))}
        self.faces = load_sprites(directory / 'faces.bmp', 24, 24, 5)
        self.leds = {pixels: i for i, pixels in enumerate(
            load_sprites(directory / 'leds.bmp', 12, 23, 10))}

    def board_origin(self, image, grant):
        # Search for a row of the upstream smile bitmap, then compare the
        # entire unscaled face, the complete covered board, and the 000 timer.
        smile = self.faces[SMILE]
        stride = 24 * 3
        rows = [smile[i:i + stride] for i in range(0, len(smile), stride)]
        index, anchor = max(enumerate(rows), key=lambda row: len(set(row[1])))
        client = image.crop(region(grant, 0, 0, *CLIENT)).tobytes()
        found = client.find(anchor)
        while found >= 0:
            if found % 3 == 0:
                row, col = divmod(found // 3, CLIENT[0])
                dx, dy = col - FACE[0], row - index - FACE[1]
                if 0 <= dx <= CLIENT[0] - 154 and 0 <= dy <= CLIENT[1] - 182:
                    origin = grant[0] + dx, grant[1] + dy
                    if self.is_reset(image, origin):
                        return origin
            found = client.find(anchor, found + 1)
        return None

    def board(self, image, origin):
        return {tile: self.tiles.get(image.crop(region(
            origin, GRID[0] + tile[0] * TILE_SIZE, GRID[1] + tile[1] * TILE_SIZE,
            TILE_SIZE, TILE_SIZE)).tobytes()) for tile in
            ((x, y) for y in range(BOARD_SIDE) for x in range(BOARD_SIDE))}

    def timer(self, image, origin):
        value = 0
        for digit in range(3):
            pixels = image.crop(region(origin, 5 + digit * 12, 5, 12, 23)).tobytes()
            number = self.leds.get(pixels)
            if number is None:
                return None
            value = value * 10 + number
        return value

    def is_reset(self, image, origin):
        return (image.crop(region(origin, *FACE, 24, 24)).tobytes() == self.faces[SMILE]
                and self.timer(image, origin) == 0
                and all(i == COVERED for i in self.board(image, origin).values()))


def clock_seconds(image, grant):
    """Check for actual CapClock ink in its timestamp and isolate the seconds."""
    text = image.crop(region(grant, 64, 96, 192, 48))
    colors = text.getcolors(2)
    if not colors or {color for _, color in colors} != {CLOCK_INK, CLOCK_PAPER}:
        return None
    seconds = text.crop((144, 0, 192, 48))
    colors = seconds.getcolors(2)
    if colors and {color for _, color in colors} == {CLOCK_INK, CLOCK_PAPER}:
        return seconds.tobytes()
    return None


def movie_crop(grants):
    x = max(0, min(p[0] for p in grants) - FRAME - 24)
    y = max(0, min(p[1] for p in grants) - TITLE_HEIGHT - 20)
    boxes = list(zip(grants, (CLIENT, CLOCK_CLIENT), strict=True))
    right = min(SCREEN[0], max(p[0] + size[0] for p, size in boxes) + FRAME + 24)
    bottom = min(SCREEN[1], max(p[1] + size[1] for p, size in boxes) + FRAME + 20)
    # H.264's widely supported yuv420p requires even dimensions.
    return x & ~1, y & ~1, (right + 1) & ~1, (bottom + 1) & ~1


def prepared_apps(image, sprites):
    grants = client_origins(image)
    if len(grants) != 2:
        return None
    for mine, clock in (grants, grants[::-1]):
        board = sprites.board_origin(image, mine)
        if board is not None and clock_seconds(image, clock) is not None:
            return mine, clock, board
    return None


def next_tile(board, first):
    # If the first click revealed just a numbered tile, avoid guessing in
    # its known mine neighborhood. The next click is not guaranteed safe.
    hidden = [tile for tile, sprite in board.items() if sprite == COVERED]
    if not hidden:
        raise RuntimeError('WinMine has no covered tile left')
    return max(hidden, key=lambda tile: (abs(tile[0] - first[0]) + abs(tile[1] - first[1]), tile))


class Recording(Proof):
    def __init__(self, proc, stream, serial, deadline, frames, sprites):
        super().__init__(proc, stream, serial, deadline)
        self.frames = frames
        self.sprites = sprites
        self.scanout = frames / 'scanout.ppm'
        self.timestamps = []
        self.clock_patterns = set()
        self.timer_values = set()
        self.recording = False

    def shot(self):
        qmp(self.qmp, 'screendump', filename=str(self.scanout))
        observed = time.monotonic_ns()
        with Image.open(self.scanout) as ppm:
            ppm.load()
        return ppm, observed

    def check_deadline(self):
        self.update()
        if time.monotonic() >= self.deadline:
            raise RuntimeError('Windows app capture deadline elapsed')

    def sample(self):
        self.check_deadline()
        target = self.next_capture
        remaining = target - time.monotonic_ns()
        if remaining > 0:
            time.sleep(remaining / 1e9)
        image, now = self.shot()
        self.next_capture = target + max(1, (now - target) // PERIOD_NS + 1) * PERIOD_NS
        if image.size != SCREEN or image.mode != 'RGB':
            raise RuntimeError(f'unexpected scanout: {image.mode} {image.size}')
        frame = len(self.timestamps)
        image.crop(self.crop).save(self.frames / f'{frame:04d}.png')
        self.timestamps.append(now)
        clock = clock_seconds(image, self.clock)
        if clock is not None and clock not in self.clock_patterns:
            self.clock_patterns.add(clock)
            if len(self.clock_patterns) == 3:
                self.witness('clock')
        timer = self.sprites.timer(image, self.board)
        if timer is not None and timer > 0:
            self.timer_values.add(timer)
        return image

    def witness(self, name):
        shutil.copyfile(self.scanout, f'apps-{name}.ppm')

    def pause(self, seconds):
        end = time.monotonic_ns() + int(seconds * 1e9)
        if self.recording:
            while self.next_capture <= end:
                self.sample()
        time.sleep(max(0, end - time.monotonic_ns()) / 1e9)

    def move(self, target):
        # Same initial cursor and paced, bounded PS/2 deltas as the executive
        # smoke check, while continuing to record during each movement.
        while self.pointer != target:
            x, y = self.pointer
            dx = max(-100, min(100, target[0] - x))
            dy = max(-100, min(100, target[1] - y))
            self.send_mouse({'type': 'rel', 'data': {'axis': 'x', 'value': dx}},
                            {'type': 'rel', 'data': {'axis': 'y', 'value': dy}})
            self.pointer = x + dx, y + dy
            self.pause(.06)

    def click(self, where):
        self.move(where)
        self.button(True)
        self.pause(.18)
        self.button(False)
        self.pause(.16)
        self.move(self.park)

    def observe(self, label, test, seconds):
        end = time.monotonic_ns() + int(seconds * 1e9)
        while self.next_capture < end:
            result = test(self.sample())
            if result is not None:
                return result
        raise RuntimeError(f'timed out waiting for {label} on scanout')

    def reset(self):
        self.click((self.board[0] + FACE[0] + 11, self.board[1] + FACE[1] + 11))
        self.observe('face reset, 000 timer and 81 covered tiles',
                     lambda image: True if self.sprites.is_reset(image, self.board) else None, 2)

    def reveal(self, tile):
        x, y = tile
        self.click((self.board[0] + GRID[0] + x * TILE_SIZE + 7,
                    self.board[1] + GRID[1] + y * TILE_SIZE + 7))

        def settled(image):
            board = self.sprites.board(image, self.board)
            if None not in board.values() and board[tile] != COVERED:
                return board
            return None

        return self.observe(f'opened tile {tile}', settled, 2)

    def run(self):
        self.until('native PS/2 mouse', lambda: b'[PS2] mouse ready' in self.log or None)

        def visible_grants():
            grants = client_origins(self.shot()[0])
            return grants if len(grants) == 2 else None

        self.until('two native compositor frames', visible_grants, interval=.2)
        self.move((0, 0))
        mine, self.clock, self.board = self.until(
            'WinMine BMP sprites and CapClock text in two decorated grants',
            lambda: prepared_apps(self.shot()[0], self.sprites), interval=.2)
        self.crop = movie_crop((mine, self.clock))
        self.park = (self.board[0] + 150, self.board[1] + 169)
        self.recording = True
        self.next_capture = time.monotonic_ns()
        self.sample()
        self.witness('before')
        self.pause(.9)

        # First click is safe; an empty tile can uncover several at once.
        # If it only opens one and our next guess hits a mine, visibly retry.
        for first in ((0, 0), (8, 8), (8, 0)):
            self.timer_values.clear()
            board = self.reveal(first)
            if sum(0 <= sprite < COVERED for sprite in board.values()) < 2:
                board = self.reveal(next_tile(board, first))
            if EXPLODED not in board.values():
                break
            self.reset()
        else:
            raise RuntimeError('WinMine mine hits prevented two safe reveals in three rounds')
        revealed = sum(0 <= sprite < COVERED for sprite in board.values())
        if revealed < 2:
            raise RuntimeError(f'only {revealed} safe tiles revealed')
        self.witness('revealed')

        def ticking(image):
            timer = self.sprites.timer(image, self.board)
            if timer is not None and timer >= 2 and len(self.timer_values) >= 2:
                return timer

        self.observe('WinMine LED timer reaching at least 002', ticking, 4)
        self.witness('timer')
        reset_after = self.timestamps[0] + 8_000_000_000
        self.pause(max(.8, (reset_after - time.monotonic_ns()) / 1e9))
        self.reset()
        self.witness('reset')

        while self.timestamps[-1] - self.timestamps[0] < CLIP_NS:
            self.sample()
        elapsed = self.timestamps[-1] - self.timestamps[0]
        spacing = max(b - a for a, b in zip(self.timestamps, self.timestamps[1:]))
        if elapsed > 15_000_000_000 or spacing > 500_000_000:
            raise RuntimeError('scanout sampling did not produce a regular 10–15 second clip')
        if len(self.clock_patterns) < 3:
            raise RuntimeError('CapClock seconds did not show three distinct glyph patterns')
        print(f'Captured {len(self.timestamps)} scanouts in {elapsed / 1e9:.2f}s; '
              f'{revealed} WinMine tiles revealed, timer ticked, board reset; '
              f'{len(self.clock_patterns)} different CapClock seconds', flush=True)
        self.recording = False
        # Request real WM_CLOSE, first for the game, then for the clock.
        # Neither tearing down the VM nor merely hiding a surface proves exit.
        for identity, grant in enumerate((mine, self.clock), 1):
            self.shot()
            self.witness('closing')
            size = CLIENT if identity == 1 else CLOCK_CLIENT
            self.click(titlebar_close('apps-closing', region(grant, 0, 0, *size)))
            marker = f'[WIN-APP] client={identity} exited PASS'.encode()
            self.until(marker.decode(), lambda: marker in self.log or None, 15)
            if identity == 1:
                self.until('live clock after game exit',
                           lambda: clock_seconds(self.shot()[0], self.clock), 5)
        self.until('both windows retired', lambda: not client_origins(self.shot()[0]) or None, 5)
        print('PASS: both application message loops exited cleanly', flush=True)

    def encode(self):
        # Image input timebase and H.264 ticks are 1 ms; GIF ticks are 10 ms.
        # Each input is a single measured screendump, with no interpolated frames.
        with (self.frames / 'frames.ffconcat').open('w', encoding='ascii') as concat:
            concat.write('ffconcat version 1.0\n')
            for i, stamp in enumerate(self.timestamps):
                concat.write(f'file {i:04d}.png\noption framerate 1000\n')
                if i + 1 < len(self.timestamps):
                    duration = self.timestamps[i + 1] - stamp
                    concat.write(f'duration {duration / 1e9:.9f}\n')
        ffmpeg = ['ffmpeg', '-nostdin', '-hide_banner', '-loglevel', 'error',
                  '-f', 'concat', '-safe', '0', '-i', 'frames.ffconcat']
        subprocess.run([*ffmpeg, '-fps_mode', 'passthrough', '-enc_time_base', '1:1000',
                        '-c:v', 'libx264', '-preset', 'fast', '-crf', '15', '-pix_fmt', 'yuv420p',
                        '-movflags', '+faststart', 'apps.mp4'], cwd=self.frames, check=True, timeout=45)
        subprocess.run([*ffmpeg, '-filter_complex',
                        'split[a][b];[b]palettegen=stats_mode=diff[p];[a][p]paletteuse=dither=none',
                        '-fps_mode', 'passthrough', '-loop', '0', 'apps.gif'],
                       cwd=self.frames, check=True, timeout=45)
        with (self.frames / 'apps-frames.tsv').open('w', encoding='ascii') as manifest:
            manifest.write('frame\tmonotonic_ns\n')
            for frame, stamp in enumerate(self.timestamps):
                manifest.write(f'{frame}\t{stamp}\n')
        for name in ('apps.mp4', 'apps.gif', 'apps-frames.tsv'):
            (self.frames / name).replace(name)


def main():
    work, seconds, sprite_dir, *command = sys.argv[1:]
    sprites = MineSprites(Path(sprite_dir))
    os.chdir(work)
    if not shutil.which('ffmpeg'):
        raise RuntimeError('ffmpeg is required')
    for name in ('apps.mp4', 'apps.gif', 'apps-frames.tsv', 'apps-last.ppm',
                 *(f'apps-{s}.ppm' for s in WITNESSES)):
        Path(name).unlink(missing_ok=True)
    deadline = time.monotonic() + int(seconds)
    socket = Path('qmp.sock')
    socket.unlink(missing_ok=True)
    with TemporaryDirectory(prefix='.apps-', dir=work) as frames:
        with ExitStack() as stack:
            stack.callback(socket.unlink, missing_ok=True)
            out = stack.enter_context(open('qemu.out', 'wb'))
            serial = stack.enter_context(open('serial.log', 'w+b'))
            epoch_ms = time.time_ns() // 1_000_000
            proc = subprocess.Popen([*command, '-fw_cfg', f'name=opt/fsc/win-epoch,string={epoch_ms}'],
                                    stdout=out, stderr=subprocess.STDOUT)
            stack.callback(stop_process, proc)
            stream = qmp_session(proc, stack, deadline)
            recording = Recording(proc, stream, serial, deadline, Path(frames), sprites)
            try:
                recording.run()
            except (OSError, RuntimeError):
                if recording.scanout.is_file():
                    recording.witness('last')
                raise
            qmp(stream, 'quit')
            if proc.wait(timeout=5) != 0:
                raise RuntimeError(f'QEMU shutdown failed (rc={proc.returncode})')
        recording.encode()
    print(f'PASS: {work}/apps.mp4 and apps.gif (with original PPM evidence and frame timestamps)')


if __name__ == '__main__':
    signal.signal(signal.SIGTERM, lambda signo, _: sys.exit(128 + signo))
    try:
        main()
    except (OSError, RuntimeError, ValueError, subprocess.SubprocessError) as exc:
        sys.exit(f'Windows apps video: {exc} (see {sys.argv[1]}/serial.log and qemu.out)')
