#!/usr/bin/env python3
"""Observe supervisor kills, real EDIT pixels, peer clipboard and page returns."""
from pathlib import Path
import os
import re
import signal
import sys

from PIL import Image, ImageChops

sys.path.insert(0, str(Path(__file__).resolve().parent))
from composit_qmp import active
from engine_nt_apps import Calculator
from engine_screen import PASS, SIZES, close_point, run_session
from engine_windows import INK, Windows, blank_ink, same_ink
from home_lifetime import HomePanel


REAP = re.compile(rb'\[PAGER\] reap mode=(\d+) host=(\d+) forced=(\d+) roots=(\d+) '
                  rb'private=(\d+) sections=(\d+) views=(\d+) backing=(\d+) released=(\d+) host-pages=(\d+)\n')
SNAPSHOTS = re.compile(rb'\[PAGER\] snapshots mode=(\d+) pages=(\d+) held=(\d+)\n')


class Lifecycle(Windows):
    linux = False

    def __init__(self, *args):
        super().__init__(*args)
        self.hosts = set()
        self.generations = [0, 0]

    def painted(self, i):
        self.generations[i] += 1
        self.ready(i, self.generations[i])
        # The two initial NT windows overlap. Raise via an exposed title,
        # without placing an insertion point in the new EDIT.
        x, y = self.origin(i)
        self.click((x + (600 if i else 140), y - 11))
        self.witness(f'clean-{i}-{self.generations[i]}', lambda image:
                     active(image, (x, y)) and self.editor_text(image, i).histogram()[255] > 9000 and
                     sum(self.editor_text(image, i).histogram()[:125]) < 40)

    def fill(self, i, text):
        self.focus(i)
        tag = f'{i}-{self.generations[i]}'
        ink = self.write(i, text, 'edit-' + tag).point(INK)
        self.empty_clipboard(i, ink, 'empty-clipboard-' + tag)
        self.clipboard_line(i, ink, 'seed-' + tag, seed=True)
        return ink

    def account(self, i, start, forced):
        self.until('release snapshots', lambda: SNAPSHOTS.search(self.log, start), 15)
        reaped = list(REAP.finditer(self.log, start))
        if len(reaped) != 1:
            raise RuntimeError(f'expected exactly one retirement: {reaped}')
        mode, host, kill, roots, private, sections, views, backing, released, window = map(int, reaped[0].groups())
        if (mode != 10 + i or host <= 0 or host in self.hosts or kill != int(forced) or window < 1
                or roots < 2 or private < 1 or sections < 2 or views < 4 or backing < 2048
                or released != private + backing + roots - 1):
            raise RuntimeError(f'bad engine accounting: {reaped[0].group()}')
        self.hosts.add(host)
        snapshot = SNAPSHOTS.search(self.log, reaped[0].end())
        w, h = SIZES[i]
        pages = (w * h * 4 + 4095) // 4096
        if (not snapshot or int(snapshot[1]) != mode or int(snapshot[2]) not in range(pages, 5 * pages, pages)
                or int(snapshot[3]) != 0):
            raise RuntimeError(f'bad snapshot accounting for {mode}: {snapshot}')
        print(f'NT {mode} host {host}: {"killed" if forced else "closed"}; '
              f'{roots} roots, {released} pages returned, {int(snapshot[2])} snapshot pages dropped', flush=True)

    def restart(self, i):
        self.focus(i)
        start = len(self.log)
        self.key('f11')
        self.account(i, start, True)
        if i == 1:
            self.right = 544
        self.painted(i)

    def close(self, i):
        start = len(self.log)
        self.click(close_point(self.origin(i)))
        self.account(i, start, False)

    def run(self):
        for i in (0, 1):
            self.painted(i)
        self.arrange()
        text = [self.fill(0, 'red planet'), self.fill(1, 'blue river')]
        # Prove a modified chord cannot silently destroy the focused desktop.
        self.chord('shift', 'f11')
        self.clipboard_line(1, text[1], 'modified-f11', seed=False)
        for step, i in enumerate((0, 1, 0)):
            other = 1 - i
            self.restart(i)
            if i == 1:
                self.arrange()
            self.focus(other)
            self.editor_ink(other, f'survivor-{step}', lambda ink: same_ink(ink, text[other]))
            # The survivor must handle new keyboard and clipboard operations,
            # not just leave the old snapshot visible after its peer dies.
            self.clipboard_line(other, text[other], f'paste-{step}', seed=False)
            text[i] = self.fill(i, ('red again', 'blue again', 'third edit')[step])
        clients = set()
        for i in (0, 1):
            start = len(self.log)
            self.close(i)
            clients.add(self.client_release(f'desktop {i}', start)[1])
        if len(clients) != 2:
            raise RuntimeError('expected both distinct GPU clients to disconnect')
        self.until('paired supervisors retired', lambda: PASS in self.log, 15)
        if len(REAP.findall(self.log)) != 5:
            raise RuntimeError('unexpected additional retirement')
        print('PASS: repeated abrupt independent NT restarts with live peer', flush=True)


class HomeDesktop(Lifecycle):
    """Launch packaged applications from Home's menu, each in its own mode 10 engine.

    These engines are rootless: Home frames the program's own window, and there
    is no launcher, editor or F11 restart inside.
    """
    capdlls = False
    LABELS = {'notepad': 'Notepad', 'calc': 'Calculator'}
    PARKED = 960, 720  # Clear of the menu and of both applications.
    PROCESS = re.compile(rb'\[COMP-LOG\] (\d+): Desktop: ([^\n]*) launched pid [1-9]\d*\n')
    VIEWPORT = re.compile(rb'\[GFX\] guest viewport (\d+) (\d+) (\d+) (\d+)\n')
    RELEASED = b'[PAGER] application released mode=10\n'
    # Complete lines only: serial reads may split one anywhere.
    CRASH = re.compile(rb'\[COMP-LOG\] \d+: Desktop(?: client fault: [^\n]*| client [^\n]* ended: fault\b[^\n]*|'
                       rb': [^\n]* launch failed: [^\n]*|: [^\n]* exited status (?!0+\n)[0-9A-Fa-f]+)\n')

    def update(self):
        super().update()
        if bad := self.CRASH.findall(self.log):
            raise RuntimeError(b''.join(bad).decode('ascii', 'replace').strip())

    def origin(self, i):
        return 96, 112

    def query(self, label):
        return label.lower()

    def program(self):
        return self.app

    def launch(self, i, key, app, fresh=False):
        # Calculator calls this too. Home's menu stands in for the hotkey.
        label = ('Fresh ' if fresh else '') + self.LABELS[app]
        self.generations[i] += 1
        self.app, self.started = app, len(self.log)
        self.chord('meta_l', 'e')
        self.witness(f'menu-{self.generations[i]}', HomePanel.menu)
        self.type_text(self.query(label))
        self.key('ret')
        title = f'[HOME] launch {label}\n'.encode()
        self.until(f'Home to launch {label}', lambda: title in self.log[self.started:], 10)
        self.ready(i, self.generations[i])
        self.until(f'{label} process', lambda: self.PROCESS.search(self.log, self.started), 15)
        self.only_process()

    def only_process(self):
        found = self.PROCESS.findall(self.log, self.started)
        if (len(found) != 1 or found[0][0] != b'10' or
                not found[0][1].lower().endswith(f'\\{self.program()}.exe'.encode())):
            raise RuntimeError(f'expected only {self.program()}.exe: {found}')

    def account(self, i, start, forced):
        self.until('application release', lambda: self.RELEASED in self.log[start:], 25)
        reaped = list(REAP.finditer(self.log, start))
        dropped = list(SNAPSHOTS.finditer(self.log, start))
        if (len(reaped) != 1 or len(dropped) != 1 or
                not reaped[0].end() <= dropped[0].start() < self.log.index(self.RELEASED, start)):
            raise RuntimeError(f'expected one retirement, its snapshots, then the release: {reaped} {dropped}')
        mode, host, kill, roots, private, sections, views, backing, released, window = map(int, reaped[0].groups())
        if (mode != 10 or host <= 0 or host in self.hosts or kill != int(forced) or window < 1
                or roots < 2 or private < 1 or sections < 2 or views < 4 or backing < 2048
                or released != private + backing + roots - 1):
            raise RuntimeError(f'bad engine accounting: {reaped[0].group()}')
        self.hosts.add(host)
        window, counts = self.snapshot_pages(i, start)
        mode, count, held = map(int, dropped[0].groups())
        if mode != 10 or count not in counts or held != 0:
            raise RuntimeError(f'bad snapshot accounting for {window}: {dropped[0].group()}')
        print(f'{self.program()}.exe host {host}: closed; {roots} roots, {released} pages returned, '
              f'{count} snapshot pages dropped ({window})', flush=True)

    def snapshot_pages(self, i, end):
        """Describe the window, and list the snapshot page counts it allows."""
        w, h = self.window_size(i, end)
        pages = (w * h * 4 + 4095) // 4096
        # At most four buffers, all of this window's current size.
        return f'a {w}x{h} window', range(pages, 5 * pages, pages)

    def viewports(self, start, end=None):
        end = len(self.log) if end is None else end
        return [tuple(map(int, found)) for found in self.VIEWPORT.findall(self.log, start, end)]

    def window_size(self, i, end):
        # A rootless snapshot has the size of the program's window, not of the
        # NT desktop. Home logs that size whenever it creates or resizes one.
        viewports = self.viewports(self.started, end)
        if not viewports or viewports[-1][:2] != self.origin(i):
            raise RuntimeError(f'{self.app}: no window at {self.origin(i)}: {viewports}')
        return viewports[-1][2:]

    def close(self, i):
        super().close(i)
        self.only_process()
        self.move(self.PARKED)
        self.witness(f'closed-{self.generations[i]}', lambda image:
                     HomePanel.panel(image) and not active(image, self.origin(i)))

    def pad(self, name, accept, seconds=5):
        """Wait for Notepad's first lines, as ink on real white edit paper."""
        def check(image):
            left, top = self.origin(0)
            box = self.edit_paper(image, 1)
            if (box and box[0] >= left and box[1] >= top and box[2] - box[0] >= 400 and
                    active(image, (left, top))):
                ink = self.notepad_ink(image, box)
                if accept(ink):
                    return ink
        return self.witness(f'{name}-{self.generations[0]}', check, seconds)

    def notepad(self, text, fresh=False):
        self.launch(0, None, 'notepad', fresh)
        # Neither a document nor a clipboard may survive from another launch.
        self.pad('notepad-blank', blank_ink, 15)
        self.type_text(text)
        self.pause(.35)
        line = self.pad('notepad-typed', lambda ink: sum(ink.getprojection()[0]) > 30)

        # Calibrate this line one row down. End with the caret after the text
        # each time, where it cannot hide part of a glyph.
        def lowered(ink):
            columns = [sum(im.getprojection()[0]) for im in (ink, line)]
            return (blank_ink(ink.crop((0, 0, ink.width, line.getbbox()[1] + 6))) and
                    abs(columns[0] - columns[1]) <= 2)

        self.chord('ctrl', 'home')
        self.key('ret')
        self.chord('ctrl', 'end')
        self.pause(.35)
        below = self.pad('notepad-lowered', lowered)

        def restore(name):
            self.chord('ctrl', 'home')
            self.key('delete')
            self.chord('ctrl', 'end')
            self.pad(name, lambda ink: same_ink(ink, line))

        restore('notepad-restored')
        # Any pasted text would now precede the line break.
        self.chord('ctrl', 'home')
        self.chord('ctrl', 'v')
        self.key('ret')
        self.chord('ctrl', 'end')
        self.pad('notepad-clipboard-empty', lambda ink: same_ink(ink, below))
        restore('notepad-restored-again')
        # Positive control: the same Ctrl+V pastes once this instance copies.
        # This also leaves a full clipboard for the next launch not to inherit.
        self.chord('ctrl', 'a')
        self.chord('ctrl', 'c')
        self.chord('ctrl', 'end')
        self.key('ret')
        self.chord('ctrl', 'v')
        both = ImageChops.lighter(line, below)
        self.pad('notepad-clipboard-local', lambda ink: same_ink(ink, both))
        self.close(0)

    def calculator(self):
        calc = Calculator(self, 0)
        calc.start('calculator')
        shown = [calc.zero]

        def enter(name, *keys):
            for key in keys:
                self.key(key)
                self.pause(.3)
            shown.append(self.witness(name, lambda image: (lcd := calc.lcd(image)) not in shown and lcd))

        enter('calculator-seven', '7')
        enter('calculator-six', 'asterisk', '6')
        enter('calculator-product', 'ret')
        self.close(0)

    def begin(self):
        self.until('Home ready', lambda: b'[HOME] ready 1024 768' in self.log, 45)
        self.witness('home', lambda im: im.size == (1024, 768) and HomePanel.panel(im))
        if b'[PAGER] report mode=' in self.log or self.PROCESS.search(self.log):
            raise RuntimeError('an engine ran before launch')
        self.pointer = (512, 384)
        self.move(self.PARKED)

    def finish(self, launches):
        if (re.search(rb'\[PAGER\][^\n]* mode=11\b|\[COMP-LOG\] 11:', self.log) or
                len(REAP.findall(self.log)) != launches or self.log.count(self.RELEASED) != launches or
                len(self.PROCESS.findall(self.log)) != launches or len(self.hosts) != launches):
            raise RuntimeError('unexpected peer, process or retirement')

    def run(self):
        self.begin()
        self.notepad('home notepad')
        self.calculator()
        self.notepad('fresh launch', fresh=True)
        self.finish(3)
        print('PASS: Home launched Notepad, Calculator and a fresh Notepad in separate engines', flush=True)


def changed(before, after, box):
    """The bounds of what differs inside box, relative to it."""
    delta = ImageChops.difference(before.crop(box), after.crop(box)).convert('L')
    return delta.point(lambda v: 255 if v > 20 else 0).getbbox()


class HomeProfiles(HomeDesktop):
    """Save and reopen D:\\runner.txt through Notepad's own file dialogs.

    Home places every window. Coordinates come from its viewport records, and
    each record is confirmed in the scanout before it is used.
    """
    NOTE = 'private note'
    EVIDENCE = 'notepad-private.png'
    APPS = b'nt:org.reactos.notepad', b'nt:org.reactos.calc'
    HIVE = re.compile(rb'\[COMP-LOG\] (\d+): RBT hive (loaded|saved) generation=(\d+) identity=(\d+)\n')
    PROFILE = re.compile(rb'\[NT-PROFILE\] ([^\n ]+) ([^\n]+)\n')
    FRESH_ONLY = re.compile(rb'\[HOME\] no durable profile for ([^\n]+); fresh only\n')
    # No step here may raise a message box: not to replace a file, to report a
    # failed save, or to ask about unsaved text. USER logs each one it opens.
    REJECT = re.compile(rb'[^\n]*(?:MessageBox: |File already exists\.|RBT hive (?:restore failed|save failed|rejected)|'
                        rb'RBT documents: mount failed|\[HOME\] (?:unavailable|runner:|cannot install|child limit)|'
                        rb'profile has no durable storage|BlockPool unavailable|BlockPool init failed|'
                        rb'BlockPool ready \(temporary)[^\n]*\n')
    # The classic dialog's viewport size, and its File Name edit there, as captured.
    DIALOG = 419, 316
    FIELD = 13, 50, 146, 68
    durable = None  # What this boot's first private launch does to each volume.
    fresh = False
    main = None

    def update(self):
        super().update()
        if bad := self.REJECT.search(self.log):
            raise RuntimeError(bad.group().decode('ascii', 'replace').strip())
        if self.durable and (bad := self.FRESH_ONLY.search(self.log)):
            raise RuntimeError(bad.group().decode('ascii', 'replace').strip())

    def origin(self, i):
        # Until the main window has settled, follow its latest record. After
        # that, records may also describe dialogs.
        view = self.main or (self.viewports(self.started) or [None])[-1]
        if view is None:
            raise RuntimeError(f'{self.app}: Home has not placed a window')
        return view[:2]

    def window_size(self, i, end):
        if self.main not in self.viewports(self.started, end):
            raise RuntimeError(f'{self.app}: no record of its window {self.main}')
        return self.main[2:]

    def launch(self, i, key, app, fresh=False):
        self.main = None
        super().launch(i, key, app, fresh or self.fresh)
        self.witness(f'window-{self.generations[i]}', lambda image:
                     self.viewports(self.started) and active(image, self.origin(i)), 15)
        self.check_hive(b'loaded')

    def check_hive(self, *steps):
        # A launch commits exactly one generation after the one it loaded.
        wanted = [(b'10', step, str(self.profile + (step == b'saved')).encode(), b'10') for step in steps]

        def committed():
            found = self.HIVE.findall(self.log, self.started)
            if found != wanted[:len(found)]:
                raise RuntimeError(f'{self.app}: expected hive steps {wanted}, found {found}')
            return len(found) == len(wanted)

        self.until(f'{self.app} hive {steps[-1].decode()}', committed, 10)

    def close(self, i):
        self.main = self.main or self.viewports(self.started)[-1]
        super().close(i)
        self.check_hive(b'loaded', b'saved')
        print(f'{self.app}.exe {"fresh" if self.fresh else "private"}: '
              f'loaded generation {self.profile}, saved {self.profile + 1}', flush=True)

    def start_notepad(self, generation, fresh=False):
        self.profile, self.fresh = generation, fresh
        self.launch(0, None, 'notepad')
        # Nothing from another launch may already be in the document.
        self.pad('notepad-blank', blank_ink, 15)

        def framed(image):
            view, paper = self.viewports(self.started)[-1], self.edit_paper(image, 1)
            if (paper and active(image, view[:2]) and view[0] <= paper[0] and view[1] <= paper[1] and
                    paper[2] <= view[0] + view[2] and paper[3] <= view[1] + view[3]):
                return view, paper

        self.main, self.paper = self.witness(f'notepad-framed-{self.generations[0]}', framed)

    def compose(self, text):
        self.type_text(text)
        prior = None

        def steady(ink):
            nonlocal prior
            last, prior = prior, ink
            bounds = ink.getbbox()
            return bounds and bounds[2] - bounds[0] > 4 * len(text) and last and same_ink(ink, last)

        return self.pad('notepad-typed', steady)

    def name_field(self, image, view):
        """The File Name edit of the dialog at view, if the scanout shows it there."""
        # Scale by the width alone: Notepad's hook may add rows at the bottom,
        # which make a dialog taller without moving this field.
        left, top, w, _ = view
        x, y, right, bottom = (round(n * w / self.DIALOG[0]) for n in self.FIELD)
        box = left + x, top + y, left + right, top + bottom
        if box[0] < 8 or box[1] < 0 or box[2] + 8 > image.width or box[3] > image.height:
            raise RuntimeError(f'the file name field {box} of dialog {view} is off screen')
        # White paper, but for a short name that may be selected. The dialog's
        # face on both sides tells it from the document's paper.
        middle = (box[1] + box[3]) // 2
        row = image.crop((box[0] - 8, middle, box[2] + 8, middle + 1)).convert('L')
        paper = image.crop((box[0] + 3, box[1] + 3, box[2] - 3, box[3] - 3)).convert('L')
        if (max(row.getpixel((0, 0)), row.getpixel((row.width - 1, 0))) < 250 and
                paper.histogram()[255] > paper.width * paper.height // 2):
            return box

    def retitled(self, before, image):
        """Whether the main window, active in both images, shows another title."""
        x, y, w, _ = self.main
        # Home centers the text, clear of the frame's buttons.
        return (active(before, (x, y)) and active(image, (x, y)) and
                changed(before, image, (x + 50, y - 17, x + w - 50, y - 4)) is not None)

    def file_dialog(self, name, key, answer='ret'):
        """Ctrl+S or Ctrl+O, then D:\\runner.txt in the dialog's file name field.

        Enter commits that name, which must change Notepad's title; Escape
        cancels the dialog with it still typed.
        """
        name = f'{name}-{self.generations[0]}'
        x, y, right, bottom = self.paper
        start, before = len(self.log), self.capture()
        self.chord('ctrl', key)

        def opened(image):
            # Both templates are 275x134 dialog units. Find the latest window
            # of at least that size, then require it to cover the blank paper
            # below the first line, where neither text nor caret can differ.
            large = [view for view in self.viewports(start) if view[2] >= 400 and view[3] >= 215]
            if not large:
                return None
            left, top, w, h = large[-1]
            blank = max(left, x), max(top, y + 54), min(left + w, right), min(top + h, bottom)
            if blank[2] - blank[0] < 160 or blank[3] - blank[1] < 80:
                raise RuntimeError(f'{name}: dialog {large[-1]} does not overlap the paper {self.paper}')
            delta = changed(before, image, blank)
            if (delta and delta[2] - delta[0] >= .9 * (blank[2] - blank[0]) and
                    delta[3] - delta[1] >= .9 * (blank[3] - blank[1]) and
                    (field := self.name_field(image, large[-1]))):
                return (left, top, min(left + w, image.width), min(top + h, image.height)), blank, field

        dialog, blank, field = self.witness(name + '-dialog', opened, 10)
        # A dialog can open inactive, above all after a cancelled one, and then
        # get no keys. Click its field, as a user would.
        self.click(((field[0] + field[2]) // 2, (field[1] + field[3]) // 2))
        self.move(self.PARKED)
        self.pause(.35)
        unnamed = self.capture()
        self.key('home')
        self.chord('shift', 'end')
        self.key('d')
        self.chord('shift', 'semicolon')
        self.key('backslash')
        self.type_text('runner')
        self.key('dot')
        self.type_text('txt')
        self.pause(.35)
        # Far wider than a caret or a selection change alone.
        self.witness(name + '-named', lambda image: (delta := changed(unnamed, image, dialog)) and
                     delta[2] - delta[0] >= 40)
        self.key(answer)
        self.witness(name + '-dismissed', lambda image: active(image, self.origin(0)) and
                     self.edit_paper(image, 1) == self.paper and not changed(before, image, blank) and
                     (answer != 'ret' or self.retitled(before, image)), 10)
        self.only_process()

    def save(self, ink):
        """Save a new document to a name its volume lacks, cancelling once first."""
        self.file_dialog('notepad-cancel', 's', 'esc')
        self.pad('notepad-cancelled', lambda actual: same_ink(actual, ink))
        # Had cancelling adopted the name, Ctrl+S would now open no dialog. Had
        # it written the file, this save would ask to overwrite: see REJECT.
        self.file_dialog('notepad-save', 's')
        self.pad('notepad-saved', lambda actual: same_ink(actual, ink))

    def reopen(self, ink):
        self.pad('notepad-before-open', blank_ink)
        self.file_dialog('notepad-open', 'o')
        self.chord('ctrl', 'end')  # Keep the caret clear of the glyphs.
        self.pad('notepad-reopened', lambda actual: same_ink(actual, ink))

    def fresh_note(self, text, *others):
        """Save to the shared name in a new volume, then read it back there."""
        self.start_notepad(0, fresh=True)
        ink = self.compose(text)
        if any(same_ink(ink, other) for other in others):
            raise RuntimeError(f'{text!r} is not distinguishable from an earlier note')
        self.save(ink)
        # New discards the text without asking only if the save succeeded.
        saved = self.capture()
        self.chord('ctrl', 'n')
        # Else opening the same name again could show no change of title.
        self.witness(f'notepad-untitled-{self.generations[0]}', lambda image: self.retitled(saved, image))
        self.reopen(ink)
        self.close(0)
        return ink

    def arithmetic(self, generation, fresh=False):
        self.profile, self.fresh = generation, fresh
        self.calculator()

    def evidence(self):
        path = Path(os.environ['NT_PROOF_DIR'])
        if not path.is_absolute() or not path.is_dir():
            raise RuntimeError(f'NT_PROOF_DIR is not an absolute directory: {path}')
        return path / self.EVIDENCE

    def finish(self, launches):
        super().finish(launches)
        # Home logs each volume the first time that a boot opens it. Fresh
        # launches never do, and without a disk there is none to open.
        volumes = [(self.durable, app + b'/default') for app in self.APPS] if self.durable else []
        if (found := self.PROFILE.findall(self.log)) != volumes:
            raise RuntimeError(f'expected durable volumes {volumes}, found {found}')


class HomeSave(HomeProfiles):
    durable = b'provisioned'

    def run(self):
        path = self.evidence()
        self.begin()
        self.start_notepad(0)
        note = self.compose(self.NOTE)
        self.save(note)
        with open(path, 'xb') as file:
            note.save(file, format='PNG')
        self.close(0)
        self.arithmetic(0)
        self.fresh_note('first fresh', note)
        self.start_notepad(1)
        self.reopen(note)
        self.close(0)
        self.finish(4)
        print('PASS: private Notepad reopened its note; a fresh one saved the same name separately', flush=True)


class HomeReopen(HomeProfiles):
    durable = b'reopened'

    def run(self):
        with Image.open(self.evidence()) as image:
            note = image.copy()
        self.begin()
        self.start_notepad(2)
        self.reopen(note)
        self.close(0)
        self.arithmetic(1)
        self.fresh_note('later fresh', note)
        self.finish(3)
        print('PASS: private profiles survived a cold boot; a fresh Notepad inherited nothing', flush=True)


class HomeFresh(HomeProfiles):
    def query(self, label):
        # The private row would precede the fresh one in these results, so
        # launching the fresh one also shows that Home offers no private row.
        return label.lower().removeprefix('fresh ')

    def run(self):
        self.begin()
        if sorted(found := self.FRESH_ONLY.findall(self.log)) != sorted(self.APPS):
            raise RuntimeError(f'expected no durable profiles, found only {found} without one')
        first = self.fresh_note('one fresh')
        self.fresh_note('another fresh', first)
        self.arithmetic(0, fresh=True)
        self.finish(3)
        print('PASS: without a disk Home offered only fresh applications, which kept nothing', flush=True)


class HomeStorage(HomeProfiles):
    """Launch the storage probe, cowproof.exe, which exits by itself.

    It never opens a window, so nothing here waits for one or closes it.
    """
    LABELS = {'storage': 'Storage', 'neighbor': 'Neighbor'}
    TITLE = re.compile(rb'\[HOME\] launch ([^\n]*)\n')
    EXITED = re.compile(rb'\[COMP-LOG\] 10: Desktop: [^\n]*\\cowproof\.exe exited status 0+\n', re.IGNORECASE)
    REVOKED = b'[NT-FILES] revoked\n'
    # Home's own full-screen guest, which it places once before it is ready.
    BASELINE = b'[GFX] guest viewport 0 0 1024 768\n'
    ANY_VIEWPORT = re.compile(rb'\[GFX\] guest viewport[^\n]*\n?')  # Even off-screen or incomplete.
    # Logged before the program can run, unlike 'launched pid', and after the
    # executive's startup self-test, which creates rootless windows of its own.
    ADMITTED = re.compile(rb'\[COMP-LOG\] 10: Desktop: admitted cowproof\.exe root \d+\n', re.IGNORECASE)
    CREATED = re.compile(rb'[^\n]*\[ROOTLESS\] CREATE\b[^\n]*')
    # Whatever prefix the log gives the payload. Complete lines only.
    PASSED = re.compile(rb'\[COWFS\] ([^\n]*) PASS\n')
    FAILED = re.compile(rb'[^\n]*\[COWFS\][^\n]*FAIL[^\n]*\n')

    def update(self):
        super().update()
        if bad := self.FAILED.search(self.log):
            raise RuntimeError(bad.group().decode('ascii', 'replace').strip())

    def program(self):
        return 'cowproof'

    def launch(self, i, key, app, fresh=False):
        # HomeProfiles.launch would wait for a window.
        HomeDesktop.launch(self, i, key, app, fresh)

    def snapshot_pages(self, i, end):
        return 'no window', (0,)

    def probe(self, app, mode, fresh=False):
        self.launch(0, None, app, fresh)
        exited = self.until(f'{mode.decode()} probe exit', lambda: self.EXITED.search(self.log, self.started), 45)
        # The probe prints its verdict before it exits.
        if (passed := self.PASSED.findall(self.log, self.started, exited.start())) != [mode]:
            raise RuntimeError(f'expected one {mode} PASS before the exit, found {passed}')
        # Home revokes the file endpoint before or after the worker's release.
        self.until('file endpoint revocation', lambda: self.REVOKED in self.log[self.started:], 25)
        self.account(0, self.started, False)
        if self.log.index(b'[PAGER] reap ', self.started) < exited.end():
            raise RuntimeError('the engine retired before its program exited')
        self.only_process()
        self.witness(f'closed-{self.generations[0]}', HomePanel.panel)
        self.settled(1, [mode], self.started)

    def settled(self, launches, modes, start=0):
        """Every probe since start passed, exited and lost its endpoint, exactly once."""
        log = self.log[start:]
        passed, exits, revoked = self.PASSED.findall(log), len(self.EXITED.findall(log)), log.count(self.REVOKED)
        if passed != modes or exits != launches or revoked != launches:
            raise RuntimeError(f'expected {launches} probes {modes}: passed {passed}, '
                               f'{exits} exits, {revoked} revocations')
        self.headless(launches, start)

    def headless(self, launches, start):
        """Home placed only itself this boot, and no probe since start made a window."""
        placed = list(self.ANY_VIEWPORT.finditer(self.log))
        if ([view.group() for view in placed] != [self.BASELINE] or
                placed[0].end() > self.log.find(b'[HOME] ready 1024 768')):
            raise RuntimeError(f'expected only the viewport of Home, before it was ready: '
                               f'{[view.group() for view in placed]}')
        admitted = list(self.ADMITTED.finditer(self.log, start))
        if len(admitted) != launches:
            raise RuntimeError(f'expected {launches} admitted probes, found {len(admitted)}')
        for probe in admitted:
            # The release follows the exit, so this also covers a transient window.
            end = self.log.index(self.RELEASED, probe.end())
            if windows := self.CREATED.findall(self.log, probe.end(), end):
                raise RuntimeError(f'a headless probe created a window: {windows}')

    def run(self):
        self.begin()
        for app, mode, fresh in self.PROBES:
            self.probe(app, mode, fresh)
        self.finish(len(self.PROBES))
        self.settled(len(self.PROBES), [mode for _, mode, _ in self.PROBES])
        titles = [(('Fresh ' if fresh else '') + self.LABELS[app]).encode() for app, _, fresh in self.PROBES]
        if (found := self.TITLE.findall(self.log)) != titles:
            raise RuntimeError(f'expected launches {titles}, found {found}')
        print(f'PASS: {self.SUMMARY}', flush=True)


class StorageSeed(HomeStorage):
    durable = b'provisioned'
    APPS = b'nt:org.rbt.storage',
    PROBES = ('storage', b'seed', False),
    SUMMARY = 'the storage probe seeded its new private volume'


class StorageDisposable(HomeStorage):
    # Fresh launches open no volume, and Storage's own must stay closed here.
    durable = b'provisioned'
    APPS = b'nt:org.rbt.neighbor',
    PROBES = (('neighbor', b'disposable', False),
              ('storage', b'disposable', True), ('storage', b'disposable', True))
    SUMMARY = 'a neighbor and two fresh storage probes each started empty'


class StorageVerify(HomeStorage):
    durable = b'reopened'
    APPS = b'nt:org.rbt.storage',
    PROBES = ('storage', b'verify', False),
    SUMMARY = 'the storage probe found its private volume intact after two cold boots'


class ShellActivation(HomeProfiles):
    """Run shelldeny.exe, then shellguest.exe, from the root desktop's Apps menu.

    Both are headless and exit by themselves, with status 0 only if every shell
    request had the right result. Only the second holds a grant, for Notes.

    This desktop is DesktopHome. Its menu (OsPanel.fs) takes no keys, so rows
    are found in the scanout and clicked. It logs '[PANEL] launch' for a click,
    and 'queued launch' only for an activation, such as the guest's own.
    """
    durable = b'provisioned'
    APPS = b'nt:org.rbt.shelldeny', b'nt:org.rbt.shellguest'
    LABELS = {'shelldeny': 'Shell Deny', 'shellguest': 'Shell Guest'}
    READY = (b'[APP-MGR] BlockPool ready (persistent FSCAPP-BLOCKS)\n', b'[DESKTOP-HOME] ready\n',
             b'[APP-MGR] provider ready (AppManager/1)\n', b'[PS2] mouse ready')
    SEED = re.compile(rb'\[PACKAGES\] committed pkg-notes@1\.0\.0 sha256=([0-9a-f]{12}) ')
    BOUND = re.compile(rb'\[HOME\] Notes activation for ([^\n]*)\n')
    CLICKED = re.compile(rb'\[PANEL\] launch ([^\n]*)\n')
    STARTED = re.compile(rb'\[APP-MGR\] launched runner app ([^\n]*)\n')
    QUEUED = re.compile(rb'\[APP-MGR\] queued launch ([^\n]*)\n')
    DYNAMIC = re.compile(rb'\[DESKTOP-HOME\] dynamic launch ([^\n]*)\n')
    NOTES = re.compile(rb'\[PKG-APP\] dynamic \.rbo ready sha256=([0-9a-f]{12}) gen=1 blocks=64\n')
    # Any sign, even incomplete, of an activation, of Notes or of a new window.
    ACTIVITY = re.compile(rb'[^\n]*(?:\[APP-MGR\] queued launch|\[DESKTOP-HOME\] dynamic launch|\[PKG-APP\]|'
                          rb'\[APP-MGR\] opened default profile|\[GFX\] guest viewport)[^\n]*')
    REVOKED = b'[NT-FILES] revoked\n'
    CREATED = re.compile(rb'[^\n]*\[ROOTLESS\] CREATE\b[^\n]*')
    FAILED = re.compile(rb'[^\n]*(?:\[(?:PKG-APP|DESKTOP-HOME)\] FAIL|'
                        rb'\[PACKAGES\] (?:WARN|invalid|persistent store unavail)|'
                        rb'\[APP-MGR\] (?:FAIL|WARN|cannot|queued launch failed|persistent BlockPool unavail)|'
                        rb'\[HOME\] invalid home-notes|'
                        rb'\[NT\] (?:invalid package|missing or invalid|cannot mount|killed))[^\n]*\n')
    # OsPanel.fs in a theme other than Modern.
    BAR, EDGE, PAPER, HOVER = (214, 214, 208), (20, 20, 20), (236, 236, 230), (48, 82, 128)
    MENU_X, MENU_Y, ROW = 6, 28, 26

    def update(self):
        super().update()
        if bad := self.FAILED.search(self.log):
            raise RuntimeError(bad.group().decode('ascii', 'replace').strip())

    def snapshot_pages(self, i, end):
        return 'no window', (0,)

    def panel(self, image):
        """The bar, between the Apps button and the first window's tab."""
        return (image.size == (1024, 768) and image.getpixel((78, 14)) == self.BAR and
                image.getpixel((78, 27)) == self.EDGE)

    def bare(self, image):
        """The bar without a tab, so without any window."""
        return self.panel(image) and image.crop((78, 14, 380, 15)).getcolors() == [(302, self.BAR)]

    def begin(self):
        self.until('root desktop', lambda: all(mark in self.log for mark in self.READY), 60)
        # Without these, a denial or a missing window would prove nothing.
        self.seed = self.until('Notes package', lambda: self.SEED.search(self.log), 10)[1]
        selector = Path(os.environ['NT_PROOF_DIR'], 'home-notes').read_bytes()
        bound = [selector[2:] + b' unit=%d' % int.from_bytes(selector[:2], 'little')]
        self.until('Notes grant', lambda: self.BOUND.search(self.log), 10)
        if (found := self.BOUND.findall(self.log)) != bound:
            raise RuntimeError(f'expected the Notes grant {bound}, found {found}')
        # RunnerMenu.fs lists each package, then its fresh variant, in index order.
        sys.path.append(str(Path(__file__).resolve().parents[1] / 'harness/nt-host/engine'))
        from catalog import decode
        packages = decode(Path(os.environ['NT_CATALOG'], 'index').read_bytes())
        self.titles = [title for _, label, _ in packages for title in (label, 'Fresh ' + label)]
        names = {'nt:' + identifier: label for identifier, label, _ in packages}
        for app, identifier in zip(self.LABELS, self.APPS):
            if names.get(identifier.decode()) != self.LABELS[app]:
                raise RuntimeError(f'the catalog must offer {identifier.decode()} as {self.LABELS[app]}: {names}')
        if b'[PAGER] report mode=' in self.log or self.PROCESS.search(self.log):
            raise RuntimeError('an engine ran before launch')
        # Any position: far enough to saturate both axes at the top left.
        self.pointer = (1100, 1100)
        self.move((0, 0))
        self.move(self.PARKED)
        self.witness('desktop', self.bare, 15)
        self.idle = len(self.log)

    def offered(self, image):
        """The menu row of the first package, once the menu shows them all."""
        x, y = self.MENU_X + 1, self.MENU_Y + 1
        while y < image.height and image.getpixel((x, y)) == self.PAPER:
            y += 1
        if not self.panel(image) or y == image.height or image.getpixel((x, y)) != self.EDGE:
            return None
        rows, rest = divmod(y + 1 - self.MENU_Y - 6, self.ROW)
        if rest or rows < 1:
            return None
        # Only packages have the badge "NT", in the column at the right.
        badges = []
        for row in range(rows):
            top = self.MENU_Y + 3 + row * self.ROW
            badges.append(image.crop((self.MENU_X + 152, top, self.MENU_X + 201, top + self.ROW)).tobytes())
        count = len(self.titles)
        runs = [row for row in range(1, rows - count + 1)
                if len(set(badges[row:row + count])) == 1 and badges[row - 1] != badges[row] and
                (row + count == rows or badges[row + count] != badges[row])]
        return runs[0] if len(runs) == 1 else None

    def launch(self, i, key, app, fresh=False):
        label, identifier = self.LABELS[app], dict(zip(self.LABELS, self.APPS))[app]
        self.generations[i] += 1
        self.app = app
        self.click((40, 14))
        row = self.witness(f'menu-{app}', self.offered, 10) + self.titles.index(label)
        top = self.MENU_Y + 3 + row * self.ROW
        self.move((self.MENU_X + 80, top + self.ROW // 2))
        self.witness(f'menu-{app}-row', lambda image: all(
            image.getpixel((x, top + 2)) == self.HOVER for x in (self.MENU_X + 5, self.MENU_X + 198)))
        self.started = len(self.log)
        self.click(self.pointer)
        for name, marker, wanted in (('menu choice', self.CLICKED, label.encode()),
                                     ('runner', self.STARTED, identifier)):
            self.until(f'{label} {name}', lambda: marker.search(self.log, self.started), 30)
            if (found := marker.findall(self.log, self.started)) != [wanted]:
                raise RuntimeError(f'expected the {name} {wanted}, found {found}')
        self.move(self.PARKED)
        self.ready(i, self.generations[i])
        self.until(f'{label} process', lambda: self.PROCESS.search(self.log, self.started), 15)
        self.only_process()

    def probe(self, app):
        """Run one program to its end. Return where it was admitted and where it exited."""
        self.launch(0, None, app)
        name = re.escape(app.encode())
        admitted = re.compile(rb'\[COMP-LOG\] 10: Desktop: admitted %s\.exe root \d+\n' % name, re.IGNORECASE)
        exited = re.compile(rb'\[COMP-LOG\] 10: Desktop: [^\n]*\\%s\.exe exited status 0+\n' % name, re.IGNORECASE)
        # CRASH rejects any other status.
        self.until(f'{app}.exe exit', lambda: exited.search(self.log, self.started), 45)
        self.until('file endpoint revocation', lambda: self.REVOKED in self.log[self.started:], 25)
        self.account(0, self.started, False)
        self.only_process()
        found = [list(marker.finditer(self.log, self.started)) for marker in (admitted, exited)]
        if [len(marks) for marks in found] != [1, 1] or self.log.count(self.REVOKED, self.started) != 1:
            raise RuntimeError(f'{app}.exe: expected one admission, exit and revocation: {found}')
        start, end = found[0][0].end(), found[1][0].start()
        if not start <= end < self.log.index(b'[PAGER] reap ', self.started):
            raise RuntimeError(f'{app}.exe: admission, exit and retirement are out of order')
        if windows := self.CREATED.findall(self.log, start, self.log.index(self.RELEASED, start)):
            raise RuntimeError(f'{app}.exe is headless but created a window: {windows}')
        return start, end

    def denied(self):
        self.probe('shelldeny')
        self.pause(1)
        if found := self.ACTIVITY.findall(self.log, self.idle):
            raise RuntimeError(f'shelldeny.exe holds no grant, but something opened: {found}')
        self.witness('denied', self.bare)

    def opened(self):
        """Check the one activation. Return the client origin of the Notes window."""
        start, end = self.probe('shellguest')
        self.until('Notes', lambda: self.NOTES.search(self.log, start), 20)
        self.until('Notes window', lambda: self.VIEWPORT.search(self.log, start), 10)
        self.activated()
        if not start <= self.QUEUED.search(self.log).start() < end:
            raise RuntimeError('Notes was not activated while shellguest.exe ran')
        x, y, w, h = self.viewports(self.idle)[0]
        if (w, h) != (540, 380) or x + w > 1024 or y + h > 768:
            raise RuntimeError(f'unexpected Notes window: {(x, y, w, h)}')
        return x, y

    def activated(self):
        found = [marker.findall(self.log) for marker in (self.QUEUED, self.DYNAMIC, self.NOTES)]
        if (found != [[b'pkg-notes'], [b'pkg-notes'], [self.seed]] or
                self.log.count(b'[PKG-APP]') != 1 or len(self.viewports(self.idle)) != 1):
            raise RuntimeError(f'expected exactly one activation, of Notes in one window: '
                               f'{self.ACTIVITY.findall(self.log, self.idle)}')

    def count(self, x, y):
        """Click +1 in Notes (pkg_notes/App.fs) and see its counter change."""
        counter, caption = (x + 30, y + 222, x + 440, y + 265), (x + 30, y + 200, x + 440, y + 220)

        def painted(image):
            if (image.getpixel((x + 270, y + 1)) == (52, 211, 153) and
                    image.getpixel((x + 5, y + 200)) == (15, 23, 42) and not self.bare(image)):
                white = sum(n for n, color in image.crop(counter).getcolors(1 << 16) if color == (244, 247, 255))
                return white > 100 and image

        before = self.witness('notes', painted, 10)
        self.click((x + 120, y + 310))

        def counted(image):
            delta = painted(image) and changed(before, image, counter)
            # Only the number, at the end of its line. A failed save changes the caption.
            return delta and delta[0] > 150 and not changed(before, image, caption)

        self.witness('notes-counted', counted, 10)

    def run(self):
        try:
            self.begin()
            self.denied()
            self.count(*self.opened())
            self.pause(.5)
            self.finish(2)
            self.activated()
            for marker, wanted in ((self.CLICKED, [label.encode() for label in self.LABELS.values()]),
                                   (self.STARTED, list(self.APPS))):
                if (found := marker.findall(self.log)) != wanted:
                    raise RuntimeError(f'expected launches {wanted}, found {found}')
        except Exception:
            self.diagnose()
            raise
        print('PASS: ShellExecuteW opened Notes once from Shell Guest, and nothing from Shell Deny', flush=True)

    def diagnose(self):
        print(f'--- end of {Path.cwd()}/serial.log ---', file=sys.stderr)
        print(b'\n'.join(self.log.splitlines()[-60:]).decode('ascii', 'replace'), file=sys.stderr)
        try:
            self.capture().save('failure.png')
            print(f'screenshot: {Path.cwd()}/failure.png', file=sys.stderr)
        except (OSError, RuntimeError, ValueError) as error:
            print(f'no failure screenshot: {error}', file=sys.stderr)


if __name__ == '__main__':
    signal.signal(signal.SIGTERM, lambda signo, _: sys.exit(128 + signo))
    run_session({'pair': Lifecycle, 'home': HomeDesktop, 'home-save': HomeSave, 'home-reopen': HomeReopen,
                 'home-fresh': HomeFresh, 'storage-seed': StorageSeed, 'storage-disposable': StorageDisposable,
                 'storage-verify': StorageVerify, 'activation': ShellActivation}[sys.argv.pop(1)])
