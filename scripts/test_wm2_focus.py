#!/usr/bin/env python3
"""Exercise a running wm2 Desktop Home with PS/2 input, Browser and Dinah REPL.

Start with both windows at their default positions, REPL prompt empty, menu
closed, screen at least 1110x764. Pass the QMP socket and a screenshot directory.
"""
import argparse
from pathlib import Path
import socket
import sys
import time

from PIL import Image

sys.path.insert(0, str(Path(__file__).resolve().parent))
from composit_qmp import Desktop, Qmp


def exercise(ui):
    # RawSurface's 96,96 client offset plus Desktop Home's 240,180 placement.
    # The prompt sits below Browser; the REPL toolbar overlaps its content.
    prompt = (396, 704, 500, 725)
    toolbar = (344, 280, 790, 309)

    def shot(name):
        path = ui.work / (name + '.ppm')
        ui.qmp.command('screendump', filename=str(path), format='ppm')
        with Image.open(path) as frame:
            if frame.width < 1110 or frame.height < 764:
                raise RuntimeError('need a desktop at least 1110x764')
            return frame.crop(prompt), frame.crop(toolbar)

    def expect(name, expected):
        if shot(name) != expected:
            raise RuntimeError(f'{name}: unexpected REPL input or stacking; inspect {ui.work}')

    # Align from either edge even on a 1920-wide desktop.
    for _ in range(9):
        ui.motion(-100, -100)
    ui.click(970, 450)
    empty = shot('empty')
    ui.key('a')
    typed = shot('typed')
    if typed[0] == empty[0]:
        raise RuntimeError('expected a visible a in the Dinah prompt')

    ui.go(240, 330)  # exposed Browser content
    ui.key('backspace')
    expect('browser-hover', typed)
    ui.go(320, 310)  # end on Dinah's vertical title tab, never enter its client
    ui.key('backspace')
    expect('title-hover', empty)

    ui.click(36, 13)  # crossing Browser en route focuses it
    ui.go(970, 450)
    ui.key('a')
    expect('menu-open', empty)
    ui.click(36, 13)
    ui.go(970, 450)
    ui.send({'type': 'btn', 'data': {'button': 'left', 'down': True}})
    try:
        ui.go(240, 330)
        ui.key('a')
        expect('grabbed', typed)
    finally:
        ui.send({'type': 'btn', 'data': {'button': 'left', 'down': False}})
    ui.key('backspace')
    expect('released', typed)
    ui.click(240, 330)
    if shot('browser-raised')[1] == typed[1]:
        raise RuntimeError('click did not raise the hover-focused Browser')
    ui.go(970, 450)
    ui.key('backspace')
    if shot('repl-hover')[0] != empty[0]:
        raise RuntimeError('hover over exposed REPL content did not route the key')
    print('wm2 focus: PASS')


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('socket')
    parser.add_argument('output', type=Path)
    args = parser.parse_args()
    work = args.output.resolve()
    work.mkdir(parents=True, exist_ok=True)
    with socket.socket(socket.AF_UNIX) as channel:
        channel.settimeout(5)
        channel.connect(args.socket)
        with channel.makefile('rw', encoding='utf-8') as monitor:
            exercise(Desktop(Qmp(monitor), None, work, time.monotonic() + 60))
