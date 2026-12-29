"""Real Win32 save/reopen paths on the instance-private D: volume."""
import os
import struct
from pathlib import Path

from PIL import Image, ImageChops

from engine_windows import INK, blank_ink, overlay, same_ink
from engine_nt_disks import capture_documents


NOTES = ('left account', 'right account')
DRAFTS = ('left note', 'right note')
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


def clipboard_text(data):
    # NTCLIPFILEHEADER followed by aligned NTCLIPFORMATHEADERs. Check
    # CF_UNICODETEXT at its declared offset, not arbitrary matching bytes.
    magic, count = struct.unpack_from('<HH', data)
    start = 4 + count * 172
    if magic != 0xc351 or start > len(data):
        raise ValueError('invalid NT clipboard file header')
    for at in range(4, start, 172):
        fmt, size, offset = struct.unpack_from('<III', data, at)
        if fmt == 13:
            if offset < start or offset + size > len(data):
                raise ValueError('invalid clipboard text range')
            return data[offset:offset + size]
    raise ValueError('missing CF_UNICODETEXT')


class Documents:
    def __init__(self, ui):
        self.ui = ui
        self.notes = os.getenv('NT_DOCUMENTS') == '1'
        self.puzzles = os.getenv('NT_PUZZLES') == '1'
        self.registry = os.getenv('NT_REGEDIT') == '1'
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
        if restored and (self.notes or self.puzzles):
            # Require the application data on the D: volume itself. The disk
            # verifier later compares the stopped media with this same copy.
            files = capture_documents(10 + i)
            if self.notes:
                draft = b'\xff\xfe' + ((DRAFTS[i] + '\r\n') * 256 + 'finish').encode('utf-16le')
                if files.get('notes.txt') != NOTES[i].encode() or files.get('draft.txt') != draft:
                    raise RuntimeError(f'desktop {i}: incorrect note length or UTF-16 draft on D:')
                expected = ('left desktop', 'right desktop')[i] + '\0'
                if clipboard_text(files['snapshot.clp']) != expected.encode('utf-16le'):
                    raise RuntimeError(f'desktop {i}: incorrect clipboard text on D:')
            if self.puzzles:
                data = bytes(files['puzzle'])
                if (b"SAVEFILE:41:Simon Tatham's Portable Puzzle Collection" not in data or
                        b'GAME    :7:Fifteen' not in data or b'\nMOVE    :4:M' not in data):
                    raise RuntimeError(f'desktop {i}: saved puzzle or move absent from D:')
        if self.registry:
            self.regedit(i, editor, f'regedit-{action}-{i}', verify)
        if self.puzzles:
            self.fifteen(i, editor, f'fifteen-{action}-{i}', verify)
        if self.notes:
            self.notepad(i, editor, f'notes-{action}-{i}', verify)
            self.draft(i, editor, f'draft-{action}-{i}', verify)
            # D: is durable at once, unlike the registry. The left deletion made
            # before a power cut therefore survives it, so save that file again.
            deleted = action == 'cold' and i == 0
            self.clipboard(i, editor, f'clip-{action}-{i}', verify and not deleted, restored)

    def regedit(self, i, editor, name, verify):
        ui = self.ui
        old, _ = self.open_window(i, name, 'f3', 'regedit')
        if not verify:
            # Navigate the tree rather than racing Alt+D with the initial
            # focus transition. PS/2 drain does not acknowledge USER input.
            x, y = ui.origin(i)
            def selection(label, left, row):
                def selected(image):
                    area = image.crop((x + left, y + row - 5, x + left + 32, y + row + 5))
                    return sum(1 for r, g, b in area.getdata() if b > r + 60 and b > g + 30) > 60
                ui.witness(name + label, selected)
            selection('-root', 44, 78)
            # First and last root hives: HKCR and HKCC.
            ui.key('down' if i == 0 else 'end')
            row = 94 if i == 0 else 158
            selection('-hive', 62, row)
            ui.key('right')
            ui.key('right')
            selection('-selected', 80, row + 16)
        # The committed LastKey in DEFAULT, not a repaint, proves selection.
        self.close_window(i, editor, name, old)

    def open_window(self, i, name, key, app):
        ui = self.ui
        old = ui.edit_paper(ui.capture(), i)
        ui.launch(i, key, app)

        def new_paper(image):
            box = ui.edit_paper(image, i)
            if box and box != old and box[3] - box[1] > 275:
                return box

        return old, ui.witness(name + '-opened', new_paper, 10)

    def close_window(self, i, editor, name, old):
        ui = self.ui
        ui.chord('alt', 'f4')
        ui.witness(name + '-closed', lambda im: ui.edit_paper(im, i) == old and
                   same_ink(ui.editor_text(im, i).point(INK), editor))

    def file_dialog(self, name, box, filename, verify, viewer=False, remove=False):
        ui = self.ui
        x, y, right, bottom = box
        # Keep the EDIT caret, scroll bars and Clipboard Viewer's first
        # text line (repainted on menu activation) outside the comparison.
        area = (x + 10, y + (15 if viewer else 2), right - 4, bottom - 4)
        before = ui.capture().crop(area).convert('L')
        if viewer:
            ui.chord('alt', 'f')
            ui.key('o' if verify else 'a')
        else:
            ui.chord('ctrl', 'o' if verify else 's')

        def dialog(image):
            diff = ImageChops.difference(before, image.crop(area).convert('L'))
            bounds = diff.point(lambda v: 255 if v > 20 else 0).getbbox()
            if bounds and bounds[2] - bounds[0] >= 405 and bounds[3] - bounds[1] >= 230:
                return area[0] + bounds[0], area[1] + bounds[1]

        left, top = ui.witness(name + '-dialog', dialog)
        if verify:
            # The classic directory control is populated by FindFirst/Next.
            # Narrow Notepad's two .txt rows with a user-entered wildcard;
            # open from the list, never by entering the expected file name.
            def row(im, n):
                y = top + 79 + n * 16
                return im.crop((left + 16, y, left + 115, y + 12)).convert('L').point(INK)

            if not viewer:
                ui.witness(name + '-both-files', lambda im: not blank_ink(row(im, 1)))
                ui.type_text(filename[:2])
                ui.chord('shift', '8')
                ui.key('dot')
                ui.type_text('txt')
                ui.key('ret')
                ui.witness(name + '-filtered', lambda im: not blank_ink(row(im, 0)) and blank_ink(row(im, 1)))
            ui.click((left + 54, top + 84))
            ui.move(self.park)
            ui.witness(name + '-selected', lambda im: sum(row(im, 0).getprojection()[0]) > 90)
            if remove:
                self.delete_selection(name, left, top, filename)
                ui.key('esc')
                ui.witness(name + '-cancelled', lambda im: not dialog(im))
                return
        else:
            ui.type_text(filename)
        if not viewer and not verify:
            # Notepad's own hook populates this custom child. Select
            # Unicode, not its default UTF-8, and rely on CDN_FILEOK.
            ui.click((left + 365, top + 250))
            ui.move(self.park)
            menu = (left + 190, top + 264, left + 370, top + 327)
            ui.witness(name + '-encodings', lambda im: sum(im.crop(menu).convert('L').histogram()[:100]) > 1000)
            ui.click((left + 225, top + 282))
            ui.move(self.park)
        start = len(ui.log)
        ui.key('ret')
        if viewer and verify:
            ui.until(name + '-replace-clipboard', lambda: b'Clear contents of the Clipboard?' in ui.log[start:], 5)
            ui.key('y')
        elif not verify:
            # Reusing a disk must ask before overwriting a saved document.
            prompt = b'File already exists.'
            ui.witness(name + '-save', lambda im: prompt in ui.log[start:] or not dialog(im))
            if prompt in ui.log[start:]:
                ui.key('y')
        ui.witness(name + '-accepted', lambda im: not dialog(im))

    def delete_selection(self, name, left, top, filename):
        ui = self.ui
        # Copy the selected name through USER's EDIT clipboard, reject a
        # deletion once, then confirm it. A cancelled delete must still
        # leave a selectable file, not merely a stale name in the edit.
        def edit(im):
            return im.crop((left + 16, top + 51, left + 116, top + 67)).convert('L').point(INK)

        expected = edit(ui.capture())
        ui.chord('ctrl', 'c')
        # USER32 logs before painting the modal window. Wait for the
        # prompt and its dismissal before delivering the next keystroke.
        prompt = f'Permanently delete D:\\\\{filename}.clp?'.encode()
        area = (left, top, left + 650, top + 410)
        for key in ('n', 'y'):
            before = ui.capture()
            start = len(ui.log)
            ui.key('delete')
            ui.witness(name + '-confirm-' + key, lambda im: prompt in ui.log[start:] and overlay(before, im, area))
            ui.key(key)
            if key == 'n':
                ui.witness(name + '-kept', lambda im: not overlay(before, im, area))
                ui.click((left + 54, top + 84))
                ui.move(self.park)
        ui.witness(name + '-removed', lambda im: blank_ink(edit(im)))
        ui.click((left + 46, top + 58))
        ui.move(self.park)
        ui.chord('ctrl', 'v')
        pasted = ui.witness(name + '-filename-pasted', lambda im: same_ink(edit(im), expected) and im)
        start = len(ui.log)
        ui.key('ret')
        ui.witness(name + '-absent', lambda im: b'File does not exist' in ui.log[start:] and overlay(pasted, im, area))
        ui.key('ret')
        ui.witness(name + '-dismissed', lambda im: not overlay(pasted, im, area))

    def draft(self, i, editor, name, verify):
        ui = self.ui
        old, box = self.open_window(i, name, 'f7', 'notepad')
        path = self.path / f'draft-{i}.png'
        x, _, _, bottom = box

        def tail(image):
            return image.crop((x, bottom - 54, x + 150, bottom)).convert('L').point(INK)

        if not verify:
            # Grow the document through actual EDIT and clipboard commands.
            # The final distinct line is beyond the first mapped page.
            ui.type_text(DRAFTS[i])
            ui.key('ret')
            for _ in range(8):
                for key in ('a', 'c', 'end', 'v'):
                    ui.chord('ctrl', key)
            ui.type_text('finish')
            ui.pause(.35)
            last = ui.witness(name + '-end', lambda im: sum(tail(im).getprojection()[0]) > 25 and tail(im))
            last.save(path)
            ui.chord('ctrl', 'home')
            ui.pause(.2)
        self.file_dialog(name, box, 'draft', verify)
        if verify:
            ui.chord('ctrl', 'end')
            with Image.open(path) as expected:
                ui.witness(name + '-end', lambda im: same_ink(tail(im), expected))
        self.close_window(i, editor, name, old)
        print(f'Notepad {i}: ' + ('reopened' if verify else 'saved') + ' 257-line Unicode D:\\draft.txt', flush=True)

    def clipboard(self, i, editor, name, verify, restored):
        ui = self.ui
        path = self.path / f'clipboard-{i}.png'
        if not verify:
            editor.save(path)
            ui.chord('ctrl', 'home')
            ui.chord('shift', 'end')
            ui.chord('ctrl', 'c')
            ui.key('end')
        old, box = self.open_window(i, name, 'f4', 'clipbrd')
        self.file_dialog(name, box, 'snapshot', verify, viewer=True)
        if verify:
            # No typing of the saved string. Paste the viewer's result into
            # the live editor, comparing with the original pre-F12 raster.
            ui.chord('alt', 'tab')
            ui.editor_ink(i, name + '-editor', lambda ink: same_ink(ink, editor))
            ui.edit_blank_line(i, name + '-blank')
            ui.chord('ctrl', 'v')
            with Image.open(path) as expected:
                ui.editor_ink(i, name + '-pasted', lambda ink: same_ink(ink, expected), 1)
            ui.remove_last_line()
            ui.chord('alt', 'tab')
            ui.witness(name + '-viewer', lambda im: ui.edit_paper(im, i) == box)
            if restored and i == 0:
                # Only retire the left copy. Its peer must still reopen and
                # paste its separate file, including after a power cut.
                self.file_dialog(name + '-delete', box, 'snapshot', True, viewer=True, remove=True)
                print('Clipboard Viewer 0: copied filename, cancelled then deleted D:\\snapshot.clp', flush=True)
        start = len(ui.log)
        ui.key('delete')
        ui.until(name + '-confirm', lambda: b'Clear contents of the Clipboard?' in ui.log[start:], 5)
        ui.key('y')
        ui.witness(name + '-cleared', lambda im: blank_ink(ui.notepad_ink(im, box)))
        self.close_window(i, editor, name, old)
        if restored:
            ui.clipboard_line(i, editor, name + '-reseed', seed=True)
        print(f'Clipboard Viewer {i}: ' + ('opened and pasted' if verify else 'saved and cleared') +
              ' D:\\snapshot.clp', flush=True)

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
            if not box or box == old:
                return None
            # The saved Notepad width changes after each native grip
            # resize, so the desktop center can straddle its scrollbar.
            left, top, right, bottom = box
            if bottom - top > 275 and image.crop((left + 150, top + 80, right - 10,
                                                  bottom - 10)).convert('L').getextrema() == (255, 255):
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
        self.close_window(i, editor, name, old)
        print(f'Notepad {i}: ' + ('mapped and reopened' if verify else 'saved and truncated') +
              ' D:\\notes.txt', flush=True)
