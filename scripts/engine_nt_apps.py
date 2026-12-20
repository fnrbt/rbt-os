"""WINAPPS=1: native application controls sampled from the composed scanout."""
import re

from PIL import ImageChops

from engine_windows import INK, overlay, same_ink


def winmine(ui, editor=None):
    ui.launch(0, 'f5', 'winmine')
    x, y = ui.origin(0)
    board = (x + 8, y + 75, x + 152, y + 219)
    cell = (x + 72, y + 139, x + 88, y + 155)
    name = 'winmine' if editor is not None else 'winmine-restarted'

    def ready(image):
        # All 81 covered squares have the same raised bevel, including the
        # corner farthest from the menu. An empty EDIT is also periodic.
        field = image.crop(board)
        if (field.convert('L').getextrema() == (128, 255) and
                ImageChops.offset(field, 16, 0) == field and ImageChops.offset(field, 0, 16) == field):
            return field

    covered = ui.witness(name, ready, 10)

    def play(button):
        ui.click((x + 80, y + 147), button)
        # Move both the host and NT cursors off the puzzle before comparing.
        ui.move((x + 190, y + 150))

    if editor is not None:
        def marked(image, flag):
            colors = {rgb: count for count, rgb in image.crop(cell).getcolors()}
            return colors.get((0, 0, 0), 0) >= 8 and (colors.get((255, 0, 0), 0) >= 8) == flag

        play('right')
        ui.witness('winmine-flag', lambda im: marked(im, True))
        play('right')
        ui.witness('winmine-question', lambda im: marked(im, False))
        play('right')
        ui.witness('winmine-unmarked', lambda im: im.crop(board) == covered)

    play('left')
    # The exposed cell loses its white bevel irrespective of mine placement.
    ui.witness('played' if editor is not None else 'played-restarted',
               lambda im: im.crop(cell).convert('L').getextrema()[1] < 255)
    if editor is None:
        return
    ui.key('f2')
    reset = ui.witness('winmine-new', lambda im: im.crop(board) == covered and im)
    ui.click((x + 23, y + 33))
    ui.witness('options', lambda im: overlay(reset, im, board))
    ui.click((x + 47, y + 198))  # Options > Exit
    ui.editor_ink(0, 'exited', lambda im: same_ink(im, editor))
    print('WinMine: flag, question, unmark, reveal, F2 and menu exit restored the editor', flush=True)


class Calculator:
    # Centers of the standard Calculator's pushbuttons (relative to its frame).
    BUTTONS = {'M+': (28, 227), 'MR': (28, 162), 'C': (218, 94),
               '*': (192, 162), '6': (153, 162), '7': (75, 130), '=': (230, 227)}

    def __init__(self, ui, i):
        self.ui, self.i = ui, i
        self.zero = None

    def press(self, key):
        x, y = self.BUTTONS[key]
        self.ui.click((self.x + x, self.y + y))

    def lcd(self, image):
        return image.crop((self.x + 145, self.y + 46, self.x + 248, self.y + 64))

    def memory(self, image):
        return image.crop((self.x + 17, self.y + 84, self.x + 39, self.y + 104)).convert('L').point(INK)

    def start(self, name):
        self.ui.launch(self.i, 'f6', 'calc')
        x, y = self.ui.origin(self.i)

        def ready(image):
            # USER cascades new top-level windows. Locate the white top row
            # of the recessed LCD, not a presumed launch count or offset.
            region = image.crop((x, y, x + 520, y + 240)).convert('L')
            row = re.search(rb'(?<!\xff)\xff{235}(?!\xff)', region.tobytes())
            if not row:
                return None
            dy, dx = divmod(row.start(), region.width)
            self.x, self.y = x + dx - 13, y + dy - 46
            # One right-aligned digit, decimal point and a blank M indicator.
            lcd = self.lcd(image)
            bounds = lcd.convert('L').point(INK).getbbox()
            if (bounds and bounds[0] >= lcd.width - 12 and bounds[3] - bounds[1] >= 6 and
                    (self.zero is None or lcd == self.zero) and not self.memory(image).getbbox()):
                return lcd

        self.zero = self.ui.witness(name, ready, 10)

    def expect(self, name, value):
        self.ui.witness(name, lambda im: self.lcd(im) == value and self.memory(im) == self.badge)

    def store(self, name, digit):
        self.start(name + '-empty')
        self.ui.key(digit)
        self.saved = self.ui.witness(name + '-digit', lambda im: (lcd := self.lcd(im)) != self.zero and lcd)
        # MR does nothing when empty. Add rather than overwrite so that
        # even a stale value behind a blank M badge changes the next recall.
        self.press('M+')
        self.badge = self.ui.witness(name + '-stored', lambda im:
                                     (m := self.memory(im)).histogram()[255] >= 8 and m)
        self.clear(name + '-hidden')

    def clear(self, name):
        # Clear the display, not memory. The hidden digit must survive F12
        # on the *other* desktop; a frozen or replayed window cannot pass.
        self.press('C')
        self.expect(name, self.zero)

    def recall(self, name):
        self.press('MR')
        self.expect(name, self.saved)

    def multiply(self, name, factor, answer):
        self.press('*')
        self.press(factor)
        self.ui.witness(name + '-operand', lambda im: self.lcd(im) != self.saved)
        self.press('=')
        self.expect(name, answer)
