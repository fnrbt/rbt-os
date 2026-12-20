#!/usr/bin/env python3
"""Drive a running 1024x768 Home desktop; the caller owns QEMU and shutdown.

python3 -I scripts/composit_qmp.py QMP_SOCKET SERIAL_LOG OUTPUT [--wayland REFERENCE]
REFERENCE is the directory produced by rbt-composit/tests/desktop_reference.py.
The native editor and Lights occupy the roles of the Red and Green clients.
"""
import argparse
import json
from pathlib import Path
import socket
import sys
import time

from PIL import Image

sys.path.insert(0, str(Path(__file__).resolve().parent))
from render_probe_qmp import Qmp, SerialProof, SIZE, lights


# Home's installation supplies client origins, not outer decoration positions.
EDITOR = (32, 96)
LIGHTS = (48, 112)
MOVED = (496, 400)
ACTIVE = (85, 136, 204)  # Motif title, clear of buttons and text
CARET = (122, 172, 250)


def active(image, origin):
    x, y = origin
    return image.getpixel((x + 35, y - 11)) == ACTIVE


def board(image, origin, on=False):
    x, y = origin
    return lights(image, on, x + 145, y + 160)


class Desktop:
    def __init__(self, qmp, proof, work, deadline):
        self.qmp = qmp
        self.proof = proof
        self.work = work
        self.deadline = deadline
        self.frames = []
        self.actions = []
        # Saturate both PS/2 axes before the first absolute placement.
        for _ in range(11):
            self.motion(-100, -100)
        self.x = self.y = 0

    def send(self, *events):
        self.qmp.command('input-send-event', events=events)
        time.sleep(.05)

    def motion(self, dx, dy):
        self.send(*({'type': 'rel', 'data': {'axis': axis, 'value': delta}}
                    for axis, delta in zip('xy', (dx, dy)) if delta))

    def go(self, x, y):
        while (self.x, self.y) != (x, y):
            dx, dy = (min(100, max(-100, d)) for d in (x - self.x, y - self.y))
            self.motion(dx, dy)
            self.x += dx
            self.y += dy

    def click(self, x, y, delta=None):
        self.actions.append(['click', x, y] if delta is None else ['drag', x, y, *delta])
        self.go(x, y)
        self.send({'type': 'btn', 'data': {'button': 'left', 'down': True}})
        if delta is not None:
            self.go(x + delta[0], y + delta[1])
        self.send({'type': 'btn', 'data': {'button': 'left', 'down': False}})

    def key(self, *keys):
        self.actions.append(['key', *keys])
        self.qmp.command('send-key', keys=[{'type': 'qcode', 'data': k} for k in keys], **{'hold-time': 60})
        time.sleep(.12)

    def frame(self, name, check, *markers, focus=None):
        shot = self.work / 'last.ppm'
        end = min(self.deadline, time.monotonic() + 12)
        while True:
            self.proof.read()
            missing = [marker for marker in markers if marker not in self.proof.seen]
            self.qmp.command('screendump', filename=str(shot), format='ppm')
            with Image.open(shot) as image:
                if not missing and image.size == SIZE and check(image):
                    image.save(self.work / (name + '.png'))
                    self.frames.append(dict(frame=name, actions=self.actions, focus=focus))
                    self.actions = []
                    print(f'COMPOSIT: {name}', flush=True)
                    return image
            if time.monotonic() >= end:
                raise RuntimeError(f'{name}: missing {missing}, scanout {image.size}, inspect {shot}')
            time.sleep(.08)


def exercise(ui):
    frame, key = ui.frame, ui.key
    ui.proof.required += (b'[HOME] launch F# editor', b'[APPS] ready 2 480 320', b'[APPS] closed 2',
                          b'[HOME] launch Wasm Lights', b'[APPS] ready 3 480 320', b'[APPS] closed 3')
    desktop = frame('desktop', lambda im: im.getpixel((240, 10)) == (192, 192, 192)
                    and im.getpixel((240, 34)) == (38, 75, 135)
                    and im.getpixel((240, 35)) == (104, 160, 230))
    # These patches are far from both the peer window's shadow and the pointer.
    editor_box = (50, 115, 220, 210)
    lights_box = (560, 490, 840, 660)
    behind_editor, behind_lights = desktop.crop(editor_box), desktop.crop(lights_box)
    ui.click(32, 18)
    frame('launcher', lambda im: im.getpixel((240, 52)) == (255, 255, 255)
          and im.getpixel((240, 84)) == (192, 192, 192))
    for k in ('f', 'ret'):
        key(k)
    editor = frame('red', lambda im: active(im, EDITOR) and im.getpixel((80, 128)) == CARET,
                   b'[HOME] launch F# editor', b'[APPS] ready 2 480 320', focus='F# editor')
    # Compare glyphs beyond either caret, not just the cursor itself.
    suffix = (90, 128, 136, 144)
    before = editor.crop(suffix)
    key('meta_l', 'e')
    key('w')
    key('ret')
    frame('overlap', lambda im: active(im, LIGHTS) and board(im, LIGHTS) and im.crop(suffix) != before,
          b'[HOME] launch Wasm Lights', b'[APPS] ready 3 480 320', focus='Wasm Lights')
    # The first title is exposed above Lights. Raising via the title leaves
    # the editor insertion point where it was before losing focus.
    ui.click(156, 84)
    frame('raised', lambda im: active(im, EDITOR) and im.crop(suffix) == before and not board(im, LIGHTS),
          focus='F# editor')
    key('a')
    edited = frame('repaint', lambda im: active(im, EDITOR) and im.getpixel((88, 128)) == CARET
                   and im.crop(suffix) != before, focus='F# editor')
    inserted = edited.crop(suffix)
    key('alt', 'tab')
    frame('cycled', lambda im: active(im, LIGHTS) and board(im, LIGHTS), focus='Wasm Lights')
    ui.click(160, 101, (MOVED[0] - LIGHTS[0], MOVED[1] - LIGHTS[1]))
    frame('dragged', lambda im: active(im, MOVED) and board(im, MOVED) and im.crop(suffix) == inserted
          and not board(im, LIGHTS), focus='Wasm Lights')
    key('meta_l', 'shift', '2')
    frame('second', lambda im: active(im, MOVED) and board(im, MOVED) and im.crop(editor_box) == behind_editor,
          focus='Wasm Lights')
    key('meta_l', '1')
    frame('first', lambda im: active(im, EDITOR) and im.crop(suffix) == inserted
          and im.crop(lights_box) == behind_lights, focus='F# editor')
    key('meta_l', 'q')
    frame('closed', lambda im: im.crop(editor_box) == behind_editor and im.crop(lights_box) == behind_lights,
          b'[APPS] closed 2')
    key('meta_l', '2')
    frame('returned', lambda im: active(im, MOVED) and board(im, MOVED) and im.crop(editor_box) == behind_editor,
          focus='Wasm Lights')
    # The surviving client still has to receive keyboard input after the
    # workspace round trip and peer exit, not merely leave a cached image.
    key('spc')
    frame('played', lambda im: active(im, MOVED) and board(im, MOVED, True), focus='Wasm Lights')
    ui.click(MOVED[0] + 9, MOVED[1] - 11)
    frame('empty', lambda im: im.crop(editor_box) == behind_editor and im.crop(lights_box) == behind_lights,
          b'[APPS] closed 3')
    (ui.work / 'trace.json').write_text(json.dumps(ui.frames, indent=2) + '\n')


def compare(ui, wayland):
    # The two hosts supply different clients and catalogs. Compare desktop
    # transitions and shared chrome, never their client buffers or clocks.
    trace = json.loads((wayland / 'trace.json').read_text())
    frames = [f for f in ui.frames if f['frame'] != 'played']
    if [f['frame'] + '.ppm' for f in frames] != [step['frame'] for step in trace]:
        raise RuntimeError('Wayland and Home frame sequences differ')
    clients = {None: None, 'Red': 'F# editor', 'Green': 'Wasm Lights'}
    for native, step in zip(frames, trace):
        name, focus = native['frame'], step['focus']
        if native['focus'] != clients[focus]:
            raise RuntimeError(f'{name}: focus differs from Wayland')
        with Image.open(wayland / step['frame']) as linux, Image.open(ui.work / (name + '.png')) as home:
            regions = [((6, 34, 240, 36), (6, 34, 240, 36))]  # full panel bevel
            if name == 'launcher':
                regions.append(((180, 46, 240, 56), (180, 46, 240, 56)))
            if focus:
                x, y = step['positions'][focus]
                cx, cy = EDITOR if focus == 'Red' else (LIGHTS if name in ('overlap', 'cycled') else MOVED)
                # Same close button, bevel and active title fill, excluding
                # variable text. Motif client offset from the frame is 5,23.
                regions.append(((x + 5, y + 3, x + 53, y + 22), (cx, cy - 20, cx + 48, cy - 1)))
            for a, b in regions:
                if linux.crop(a) != home.crop(b):
                    raise RuntimeError(f'{name}: Wayland {a} differs from Home {b}')
    print('COMPOSIT: Wayland and Home transitions and Motif chrome match')


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('socket', type=Path)
    parser.add_argument('serial', type=Path)
    parser.add_argument('output', type=Path)
    parser.add_argument('--timeout', type=float, default=90)
    parser.add_argument('--wayland', type=Path)
    args = parser.parse_args()
    work = args.output.resolve()
    work.mkdir(parents=True, exist_ok=True)
    deadline = time.monotonic() + args.timeout
    while not args.serial.exists():
        if time.monotonic() >= deadline:
            raise RuntimeError(f'missing {args.serial}')
        time.sleep(.1)
    with args.serial.open('rb') as stream, socket.socket(socket.AF_UNIX) as channel:
        proof = SerialProof(stream, 'home')
        while proof.missing():
            if time.monotonic() >= deadline:
                raise RuntimeError(f'missing {proof.missing()}')
            proof.read()
            if proof.missing():
                time.sleep(.1)
        channel.settimeout(5)
        channel.connect(str(args.socket))
        with channel.makefile('rw', encoding='utf-8') as monitor:
            ui = Desktop(Qmp(monitor), proof, work, deadline)
            exercise(ui)
    if args.wayland:
        compare(ui, args.wayland)
    print(f'COMPOSIT: PASS ({work})')


if __name__ == '__main__':
    main()
