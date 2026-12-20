"""Real Win32 save/reopen paths on the instance-private D: volume."""
import os
from pathlib import Path

from PIL import Image

from engine_windows import INK, blank_ink, overlay, same_ink
from engine_nt_disks import SECTOR, active_hives, checkpoints


NOTES = ('left account', 'right account')
TILE = 48
EDGE = bytes((168, 165, 158)) * (4 * TILE + 4)


def board(image, origin):
    # USER cascades CW_USEDEFAULT. Locate the 196px recessed edge and
    # require one empty cell plus 15 distinct GDI-rendered numerals.
    x, y = origin
    region = image.crop((x, y, x + 540, y + 380))
    start = region.tobytes().find(EDGE)
    if start < 0:
        return None
    dy, dx = divmod(start // 3, region.width)
    x, y = x + dx + 2, y + dy + 2
    cells = image.crop((x, y, x + 4 * TILE, y + 4 * TILE)).convert('L').point(INK)
    glyphs = []
    for n in range(16):
        left, top = (n % 4) * TILE, (n // 4) * TILE
        ink = cells.crop((left, top, left + TILE, top + TILE))
        glyphs.append(ink.tobytes() if ink.getbbox() else None)
    if None in glyphs and len(set(glyphs)) == 16:
        return x, y, glyphs


class Documents:
    def __init__(self, ui):
        self.ui = ui
        self.notes = os.getenv('NT_DOCUMENTS') == '1'
        self.puzzles = os.getenv('NT_PUZZLES') == '1'
        self.path = Path('interrupt' if ui.recovering else '.')

    def exercise(self, i, editor, restored):
        ui = self.ui
        action = 'restart' if restored else 'cold' if ui.recovering else 'save'
        verify = action != 'save'
        ui.focus(i)
        ui.key('end')
        ui.editor_ink(i, f'files-{action}-before-{i}', lambda ink: same_ink(ink, editor))
        # Keep both cursors clear of the paper and all puzzle cells.
        x, y = ui.origin(i)
        self.park = (x + (765 if i else 880), y + 380)
        ui.move(self.park)
        if restored:
            # The disk verifier also checks each entire manifest, CRC and
            # write sequence. Require the application data in DEFAULT itself.
            raw = active_hives()[i]
            banks = checkpoints(raw, 0, 10 + i)
            region = banks[max(banks)].images[2]
            data = raw[region.start * SECTOR:region.stop * SECTOR]
            if self.notes and NOTES[i].encode() not in data:
                raise RuntimeError(f'desktop {i}: note absent from committed DEFAULT')
            if self.puzzles and (b"SAVEFILE:41:Simon Tatham's Portable Puzzle Collection" not in data or
                                 b'GAME    :7:Fifteen' not in data or b'\nMOVE    :4:M' not in data):
                raise RuntimeError(f'desktop {i}: saved puzzle or move absent from committed DEFAULT')
        if self.puzzles:
            self.fifteen(i, editor, f'fifteen-{action}-{i}', verify)
        if self.notes:
            self.notepad(i, editor, f'notes-{action}-{i}', verify)

    def fifteen(self, i, editor, name, verify):
        ui = self.ui
        origin = ui.origin(i)
        ui.launch(i, 'f8', 'fifteen')
        x, y, cells = ui.witness(name + '-opened', lambda im: board(im, origin), 10)
        box = (x, y, x + 4 * TILE, y + 4 * TILE)
        saved = self.path / f'fifteen-{i}.png'
        original = self.path / f'fifteen-original-{i}.png'

        def matches(image, wanted):
            return image.crop(box).convert('L').point(INK) == wanted

        if not verify:
            # Swap the gap with a horizontal neighbor by mouse. Wait for
            # the complete slide, not merely its first frame or status bar.
            gap = cells.index(None)
            target = gap ^ 1
            base = ui.capture().crop(box).convert('L').point(INK)
            base.save(original)
            cells[gap], cells[target] = cells[target], cells[gap]
            ui.click((x + (target % 4) * TILE + TILE // 2, y + (target // 4) * TILE + TILE // 2))
            ui.move(self.park)
            moved = ui.witness(name + '-moved', lambda im: board(im, origin) == (x, y, cells) and im)
            expected = moved.crop(box).convert('L').point(INK)
            expected.save(saved)
        else:
            with Image.open(saved) as image:
                expected = image.copy()
            with Image.open(original) as image:
                base = image.copy()

        before = ui.capture()
        ui.click((x - 7, y - 34))  # Game
        ui.move(self.park)
        ui.witness(name + '-menu', lambda im: overlay(before, im, box))
        ui.key('l' if verify else 's')
        # The common dialog spans well beyond both the menu and the puzzle.
        side = (x + 230, y, x + 420, y + 204)
        ui.witness(name + '-dialog', lambda im: overlay(before, im, side))
        ui.type_text('puzzle')
        start = len(ui.log)
        ui.key('ret')
        if not verify:
            # Reused media prompts before the existing file is replaced.
            ui.witness(name + '-save', lambda im: b'Are you sure you want to overwrite' in ui.log[start:] or
                       (not overlay(before, im, side) and matches(im, expected)))
            if b'Are you sure you want to overwrite' in ui.log[start:]:
                ui.key('y')
        ui.witness(name + '-accepted', lambda im: matches(im, expected) and not overlay(before, im, side))
        if verify:
            # No move was made in this process. Undo is possible only if
            # the game deserialised the saved history as well as the board.
            ui.key('u')
            ui.witness(name + '-undo', lambda im: matches(im, base))
        ui.chord('alt', 'f4')
        ui.witness(name + '-closed', lambda im: not board(im, origin) and
                   same_ink(ui.editor_text(im, i).point(INK), editor))
        print(f'Fifteen {i}: ' + ('loaded D:\\puzzle and undid the saved move' if verify else
                                  'moved a tile and saved D:\\puzzle'), flush=True)

    def notepad(self, i, editor, name, verify):
        ui = self.ui
        before = ui.capture()
        old = ui.edit_paper(before, i)
        start = len(ui.log)
        ui.launch(i, 'f9', 'notepad')
        x, y = ui.origin(i)
        cx, cy = x + (400 if i else 512), y + (300 if i else 384)
        center = (cx - 105, cy - 55, cx + 105, cy + 55)

        def paper(image):
            box = ui.edit_paper(image, i)
            if box and box != old and image.crop(center).convert('L').getextrema() == (255, 255):
                return box

        def create(image):
            return b'Do you want to create a new file?' in ui.log[start:] and overlay(before, image, center)

        result = ui.witness(name + '-opened', lambda im: create(im) or paper(im), 10)
        if result is True:
            if verify:
                raise RuntimeError(f'desktop {i}: Notepad could not reopen D:\\notes.txt')
            ui.key('y')
        box = ui.witness(name + '-paper', paper)
        path = self.path / f'notes-{i}.png'

        def read(image):
            return ui.notepad_ink(image, box)

        if verify:
            with Image.open(path) as expected:
                ui.witness(name + '-restored', lambda im: same_ink(read(im), expected))
        else:
            # Save a longer document first. The shorter second save must
            # truncate it, even though Notepad uses OPEN_ALWAYS both times.
            ui.chord('ctrl', 'a')
            ui.type_text(NOTES[i] + ' obsolete')
            ui.pause(.3)
            ui.witness(name + '-long', lambda im: sum(read(im).getprojection()[0]) > 50)
            ui.chord('ctrl', 's')
            ui.chord('ctrl', 'a')
            ui.key('delete')
            ui.witness(name + '-erased', lambda im: blank_ink(read(im)))
            ui.type_text(NOTES[i])
            ui.pause(.3)
            text = ui.witness(name + '-short', lambda im: sum(read(im).getprojection()[0]) > 25 and read(im))
            text.save(path)
            ui.chord('ctrl', 's')
        ui.chord('alt', 'f4')
        ui.witness(name + '-closed', lambda im: ui.edit_paper(im, i) == old and
                   same_ink(ui.editor_text(im, i).point(INK), editor))
        print(f'Notepad {i}: ' + ('mapped and reopened' if verify else 'saved and truncated') +
              ' D:\\notes.txt', flush=True)
