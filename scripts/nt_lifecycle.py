#!/usr/bin/env python3
"""Observe supervisor kills, real EDIT pixels, peer clipboard and page returns."""
from pathlib import Path
import re
import signal
import sys

sys.path.insert(0, str(Path(__file__).resolve().parent))
from composit_qmp import active
from engine_screen import PASS, SIZES, close_point, run_session
from engine_windows import INK, Windows, same_ink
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
    def origin(self, i):
        return 96, 112

    def launch(self):
        self.chord('meta_l', 'e')
        self.witness(f'menu-{self.generations[1]}', HomePanel.menu)
        start = len(self.log)
        self.type_text('nt desktop')
        self.key('ret')
        self.until('Home launched NT', lambda: b'[HOME] launch NT desktop\n' in self.log[start:], 10)
        self.painted(1)

    def run(self):
        self.until('Home ready', lambda: b'[HOME] ready 1024 768' in self.log, 45)
        self.witness('home', lambda im: im.size == (1024, 768) and HomePanel.panel(im))
        if b'[PAGER] report mode=' in self.log:
            raise RuntimeError('an engine ran before launch')
        self.pointer = (512, 384)
        self.launch()
        self.fill(1, 'home launch')
        self.restart(1)
        self.fill(1, 'home replacement')
        self.close(1)
        done = b'[PAGER] desktop released mode=11\n'
        self.until('first launch released', lambda: done in self.log, 10)
        self.launch()
        self.fill(1, 'fresh launch')
        self.close(1)
        self.until('second launch released', lambda: self.log.count(done) == 2, 10)
        if b'[PAGER] report mode=10' in self.log or len(REAP.findall(self.log)) != 3:
            raise RuntimeError('unexpected peer or retirement')
        print('PASS: delayed Home NT launch, abrupt restart, close and relaunch', flush=True)


if __name__ == '__main__':
    signal.signal(signal.SIGTERM, lambda signo, _: sys.exit(128 + signo))
    run_session({'pair': Lifecycle, 'home': HomeDesktop}[sys.argv.pop(1)])
