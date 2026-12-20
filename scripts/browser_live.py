#!/usr/bin/env python3
"""Drive Home and the guest browser only through QEMU PS/2 and scanout."""
from functools import partial
from io import BytesIO
import math
import os
import re
from pathlib import Path
import signal
import subprocess
import sys
import wave

from PIL import Image, ImageChops, ImageColor, ImageDraw, ImageFilter, ImageFont

sys.path.insert(0, str(Path(__file__).resolve().parent))
from browser_live_site import DARK, FORMATS, MOVIE, SAMPLE, TONES, check_site, ffmpeg, site
from engine_screen import active, close_point, run_session
from engine_windows import Windows
from home_lifetime import HomePanel


# Preferred X from Home's Browser command. The desktop clamps the vertical
# origin to fit both the Wisp toolbar and the document above the bottom edge.
LEFT = 144
PAPER = (21, 58, 82)
GALLERY = (51, 32, 78)
INITIAL = (148, 50, 94)
CHOSEN = (200, 94, 35)
CONFIRMED = (18, 152, 115)
FOOTER = (99, 61, 175)


def heading(image, top):
    # Require actual light glyphs against the dark background, not a solid
    # rectangle. Both titles are set in Noto Sans by the guest.
    ink = image.crop((LEFT + 28, top + 26, LEFT + 300, top + 80)).getchannel('R').point(
        lambda v: 255 if v > 210 else 0)
    box = ink.getbbox()
    return box and box[2] - box[0] >= 70 and box[3] - box[1] >= 8 and 100 < ink.histogram()[255] < 2500


def page_top(image):
    for y in range(120, 300):
        if image.getpixel((LEFT + 8, y)) == PAPER:
            if (image.getpixel((LEFT + 700, y + 400)) == PAPER and heading(image, y)
                    and image.getpixel((LEFT + 240, y + 176)) == INITIAL):
                return y
            break


def patch(image, x, y, color):
    # Tolerate YUV conversion and chroma rounding, but require every channel
    # throughout a patch well inside the encoded colour region.
    ranges = image.crop((x - 6, y - 6, x + 6, y + 6)).getextrema()
    return all(target - 18 <= lo <= hi <= target + 18
               for (lo, hi), target in zip(ranges, ImageColor.getrgb(color)))


def reference_ink(data):
    # Rasterize the exact downloaded face independently. Supersampling avoids
    # comparing the guest's unhinted TrueType outlines to hinted strokes.
    font = ImageFont.truetype(BytesIO(data), 4 * 40)
    left, top, right, bottom = font.getbbox(SAMPLE)
    image = Image.new('L', (right - left, bottom - top))
    ImageDraw.Draw(image).text((-left, -top), SAMPLE, 255, font=font)
    mask = image.resize((round(image.width / 4), round(image.height / 4)), Image.Resampling.LANCZOS)
    mask = mask.point(lambda x: 255 if x >= 128 else 0)
    return mask.crop(mask.getbbox())


def web_font(image, top, reference):
    actual = image.crop((LEFT + 20, top + 245, LEFT + 480, top + 348)).getchannel('R')
    actual = actual.point(lambda x: 255 if x >= 155 else 0)
    bounds = actual.getbbox()
    if not bounds:
        return False
    ink = actual.crop(bounds)
    if abs(ink.width - reference.width) > 5 or abs(ink.height - reference.height) > 3:
        return False
    # Ignore subpixel rounding but count missing and *extra* strokes. A
    # successful font request followed by fallback rendering must fail.
    ink = ink.resize(reference.size, Image.Resampling.NEAREST)
    for a, b in ((reference, ink), (ink, reference)):
        missing = ImageChops.subtract(a, b.filter(ImageFilter.MaxFilter(5)))
        if missing.histogram()[255] > .08 * a.histogram()[255]:
            return False
    return True


def tone(samples, hz):
    # Goertzel power in one exact bin of the 50 ms window. Require audible
    # signal and most of its energy at the expected frequency.
    coeff = 2 * math.cos(2 * math.pi * hz / 48000)
    prev = current = power = 0
    for sample in samples:
        power += sample * sample
        prev, current = current, sample + coeff * current - prev
    energy = 2 * (current * current + prev * prev - coeff * prev * current)
    return power > len(samples) * 100**2 and energy > .65 * power * len(samples)


def check_sound(path):
    with wave.open(path, 'rb') as sound:
        if sound.getparams()[:3] != (2, 2, 48000):
            raise RuntimeError(f'{path}: expected stereo s16 at 48 kHz, got {sound.getparams()}')
        for hz in TONES:
            found = 0
            while found < 4:
                block = sound.readframes(2400)
                if len(block) < 9600:
                    raise RuntimeError(f'{path}: missing sustained {hz} Hz in both channels')
                if block.count(0) == len(block):
                    continue
                samples = memoryview(block).cast('h')
                if tone(samples[::2], hz) and tone(samples[1::2], hz):
                    found += 1
    print(f'{path}: stereo {TONES[0]} Hz followed by {TONES[1]} Hz', flush=True)


class Browser(Windows):
    def __init__(self, *args, origins, media):
        super().__init__(*args)
        self.origins = origins
        self.media = media

    def logged(self, marker, start=0, timeout=40):
        self.until(marker, lambda: self.log.find(marker.encode(), start) >= 0, timeout)

    def address(self, url, reject=False, stall=False):
        print('Navigate:', url, flush=True)
        self.chord('ctrl', 'l')
        self.chord('ctrl', 'a')
        for letter in url:
            if letter == ':':
                self.chord('shift', 'semicolon')
            else:
                self.key({'/': 'slash', '.': 'dot'}.get(letter, letter))
            # i8042 draining does not imply that Wisp has consumed the edit.
            self.pause(.05)
        start = len(self.log)
        self.key('ret')
        if stall:
            server = self.origins[80]
            try:
                self.until('blocked HTTP request', lambda: '/stall' in server.paths, 10)
                self.key('esc')
                self.logged('[WEB] load failed', start, 4)
            finally:
                server.resume.set()
        else:
            self.logged('[WEB] load failed' if reject else '[WEB] page ready', start)

    def wheel(self, direction):
        for _ in range(3):
            self.button(True, 'wheel-' + direction)
            self.button(False, 'wheel-' + direction)
            self.pause(.12)

    def launch(self, title, prefix=''):
        start = len(self.log)
        self.chord('meta_l', 'e')
        self.witness(prefix + 'apps', HomePanel.menu)
        self.type_text(title.lower())
        self.key('ret')
        self.logged('[HOME] launch ' + title, start)
        self.logged('[WEB] chrome ready', start)
        self.witness(prefix + 'chrome', lambda im: any(active(im, (LEFT, y)) for y in range(100, 210)))

    def close_window(self, top):
        start = len(self.log)
        self.click(close_point((LEFT, top - 62)))
        self.logged('[WEB] closed', start, 20)

    def run(self):
        self.logged('[HOME] ready 1024 768')
        self.witness('home', HomePanel.panel)
        # Rebase the relative PS/2 mouse against the clipped top-left corner.
        self.pointer = (1100, 800)
        self.move((0, 0))
        self.launch('Browser')
        self.address('http://host.test/')
        top = self.witness('notebook', page_top, 30)
        if not {'/', '/notes.css', '/notes.js'} <= self.origins[80].paths:
            raise RuntimeError('missing external notebook resources')

        def notes(im, color):
            return (im.getpixel((LEFT + 240, top + 176)) == color and
                    im.getpixel((LEFT + 620, top + 465)) == PAPER and heading(im, top))

        if os.getenv('BROWSER_DISK'):
            start = len(self.log)
            self.chord('ctrl', 's')
            self.logged('[WEB] download saved', start)
            self.close_window(top)
            self.launch('Browser', 'reopened-')
            self.witness('reopened-page', lambda im: notes(im, INITIAL), 20)
        self.click((LEFT + 90, top + 165))
        self.witness('clicked', lambda im: notes(im, CHOSEN), 15)
        self.key('k')
        self.witness('confirmed', lambda im: notes(im, CONFIRMED), 15)
        self.move((LEFT + 590, top + 290))
        self.wheel('down')
        self.witness('scroll-down', lambda im: im.getpixel((LEFT + 620, top + 465)) == FOOTER, 15)
        self.wheel('up')
        self.witness('scroll-up', lambda im: notes(im, CONFIRMED), 15)
        print('HTTP: external CSS, Noto glyphs, JS pointer/key events and wheel scroll', flush=True)

        self.chord('ctrl', 't')
        self.witness('new-tab', lambda im: im.getpixel((LEFT + 620, top + 465)) != PAPER)
        self.address('https://host.test/')
        server = self.origins[443]
        reference = reference_ink(server.files['/print.ttf'][1])

        def gallery(im):
            if not (im.getpixel((LEFT + 620, top + 465)) == GALLERY and heading(im, top)):
                return False
            if self.media:
                for i, color in enumerate(FORMATS.values()):
                    x = LEFT + 64 + i * 176
                    if not (patch(im, x, top + 160, color) and patch(im, x + 64, top + 160, DARK)):
                        return False
            return web_font(im, top, reference)

        self.witness('gallery', gallery, 30)
        expected = {'/', '/print.ttf'}
        if self.media:
            expected.update('/print.' + ext for ext in FORMATS)
        if not expected <= server.paths or 'host.test' not in server.names:
            raise RuntimeError(f'missing HTTPS fetches: {expected - server.paths}, SNI={server.names}')
        print('HTTPS: downloaded TrueType glyphs matched FreeType', flush=True)
        if self.media:
            print('HTTPS: PNG, JPEG, WebP and AVIF decoded to scanout', flush=True)
        if os.environ['BROWSER_MOVIE'] == '1':
            server.resume.clear()
            try:
                self.address('https://host.test/movie')
                if os.environ['BROWSER_AUDIO'] == '1':
                    self.key('p')
                self.witness('movie-0', lambda im: patch(im, LEFT + 112, top + 160, MOVIE[0]), 20)
            finally:
                server.resume.set()
            self.witness('movie-1', lambda im: patch(im, LEFT + 112, top + 160, MOVIE[1]), 20)
            if '/movie.mp4' not in server.paths:
                raise RuntimeError('no movie request')
            print('HTTPS: H.264 playback changed frames', flush=True)
            if os.environ['BROWSER_AUDIO'] == '1':
                self.pause(.75)  # Capture the second pitch before navigating away.

        for port, reason in ((444, 'wrong SAN'), (445, 'unknown issuer')):
            self.address(f'https://host.test:{port}/', reject=True)
            bad = self.origins[port]
            if 'host.test' not in bad.names or bad.paths:
                raise RuntimeError(f'{reason}: expected TLS handshake and no HTTP, got {bad.names} {bad.paths}')
            print('HTTPS: rejected', reason, flush=True)

        self.origins[80].resume.clear()
        self.address('http://host.test/stall', stall=True)
        self.chord('ctrl', 'w')
        self.witness('restored-tab', lambda im: notes(im, CONFIRMED), 20)
        # Launch another process while the first still has a modified DOM.
        # The two windows deliberately occupy the same Home client rectangle.
        self.launch('Private Browser', 'private-')
        self.address('http://host.test/')
        self.witness('private-fresh', lambda im: notes(im, INITIAL), 20)
        self.click((LEFT + 90, top + 165))
        self.witness('private-clicked', lambda im: notes(im, CHOSEN), 15)
        if os.getenv('BROWSER_DISK'):
            start = len(self.log)
            self.chord('ctrl', 's')
            self.logged('[WEB] download unavailable', start)
        self.close_window(top)
        self.witness('retained-window', lambda im: notes(im, CONFIRMED), 20)
        # Recheck JS state in the retained first document, not just old pixels.
        self.key('r')
        self.witness('restored-input', lambda im: notes(im, CHOSEN), 15)
        self.close_window(top)
        self.witness('closed', lambda im: HomePanel.panel(im) and
                     im.getpixel((LEFT + 240, top + 176)) == (15, 15, 17))
        # Include both certificate rejects and the canceled navigation.
        expected = 6 + int(bool(os.getenv('BROWSER_DISK'))) + int(os.environ['BROWSER_MOVIE'] == '1')
        retired = re.findall(rb'\[WEB\] retired document mapped=(\d+) returned=(\d+)', self.log)
        if len(retired) != expected or any(int(freed) < 2 for _, freed in retired):
            raise RuntimeError(f'expected {expected} retired documents, got {retired}')
        print(f'{expected} documents retired, {sum(int(freed) for _, freed in retired)} private pages returned')


if __name__ == '__main__':
    signal.signal(signal.SIGTERM, lambda signo, _: sys.exit(128 + signo))
    fixtures = sys.argv[1:] == ['fixtures']
    try:
        media = fixtures or bool(os.getenv('MEDIA_IMAGE'))
        with site(media) as origins:
            if fixtures:
                check_site(origins)
                reference_ink(origins[443].files['/print.ttf'][1])
                if os.environ['BROWSER_AUDIO'] == '1':
                    ffmpeg('-i', 'movie.mp4', '-vn', 'fixture.wav')
                    check_sound('fixture.wav')
            else:
                run_session(partial(Browser, origins=origins, media=media))
                if os.getenv('BROWSER_DISK'):
                    from storage.root_resource import snapshot
                    with open(os.environ['BROWSER_DISK'], 'rb') as disk:
                        files = snapshot(disk)
                    if files.get('web-download') != origins[80].files['/'][1]:
                        raise RuntimeError('saved response differs from HTTP source')
                    last = b'https://host.test/movie' if os.environ['BROWSER_MOVIE'] == '1' else b'https://host.test/'
                    if files.get('web') != last:
                        raise RuntimeError('failed navigation or private launch changed the profile')
                    print('JFS: downloaded source, URL restore and private instance isolation')
                # QEMU finalizes WAV lengths when its audio backend shuts down.
                if os.environ['BROWSER_AUDIO'] == '1':
                    check_sound('movie.wav')
                print('PASS: live Home browsers, HTTP, verified HTTPS, tab and window retention', Path.cwd())
    except (OSError, RuntimeError, subprocess.SubprocessError, ValueError, wave.Error) as exc:
        sys.exit(f'Browser: {exc} (see {Path.cwd()} for serial.log, qemu.out and scanout)')
