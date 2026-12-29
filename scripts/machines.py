#!/usr/bin/env python3
"""Operate the Machines window and its Apps-menu pins on the real root desktop.

machines.py seed|reopen|verify|absent|linux|vm DIR SECONDS QEMU ARGS...

scripts/test_machines.sh boots once for each phase. Every input is a PS/2 key or
mouse event, and every step waits for a new scanout, a serial record, or both.
Evidence that a later cold boot needs is kept in NT_PROOF_DIR.
"""
import json
from pathlib import Path
import os
import re
import signal
import sys

from PIL import Image

sys.path.insert(0, str(Path(__file__).resolve().parent))
from composit_qmp import active
from engine_screen import close_point, run_session
from nt_lifecycle import HomeDesktop, HomeProfiles, Lifecycle, ShellActivation, changed


NAME = 'cedar'
BRANCH_NAME = 'maple'
APP = 'org.reactos.notepad', 'Notepad'  # Package 0, so the first application of an NT machine.
PIN = f'{APP[1]} - {NAME} (NT)'  # MachineServer.fs: pinLabel, for a machine without a mark.

# DesktopHome.fs: panelProfiles.
MENU_PROFILES = 12
MENU_MACHINES = 6  # Zero-based row.
WINDOW = 940, 620
FIRST_TAB = 120, 14

# MachinesView.fs: keyDown. MachinesModel.fs: arrange, addSources, addApp, addDraft.
# 'a+b' is a chord. Each key must repaint the window before the next one is sent.
NEW_PRIVATE = 'n', 'shift+tab', 'shift+tab'  # NT is the last source, and its actions end private, disposable.
SELECT_NAMED = 'home', 'down', 'down', 'down'  # After System Linux, System NT and dev-work.
FIRST_APP_OPEN = '4', 'tab'
FIRST_APP_PIN = '4', 'tab', 'tab'
STOP = '1', 'tab'
RESET = '3', 'tab', 'ret'  # Reset, Delete. The confirmation starts on Cancel.
DELETE = '3', 'tab', 'tab', 'ret'
CONFIRM = 'tab',
# MachinesNt.fs: vmActions. An idle machine has a sixth tab, Snapshots. Without a snapshot it
# offers Snapshot, Branch. With one: Snapshot, Rollback, Branch, Branch snapshot, Delete snapshot.
# Only the first Snapshot destroys nothing, and so needs neither a form nor a confirmation.
FIRST_SNAPSHOT = '6', 'tab'
ROLLBACK = '6', 'tab', 'tab', 'ret'
BRANCH_SNAPSHOT = '6', 'tab', 'tab', 'tab', 'tab'
SELECT_BRANCH = 'down',  # From NAME: machines are listed in the order of their creation.
REFRESH = 'f5'
SELECT_LAST = 'end',  # Disposable machines come last, and those of Virtual machines after those of Linux.
# MachinesView.fs: layout. The list of machines and their states, in a window of this size.
LIST = 8, 44, 290, 580
# hv_boot.fs: hvConsoleBoot. The guest's default display, which gives its console window this size.
CONSOLE = 800, 600
# MachinesWidgets.fs.
FACE, PAPER, SELECTION = (0xd9, 0xd9, 0xd9), (0xff, 0xff, 0xff), (0x4a, 0x69, 0x84)

REPLY = re.compile(rb'\[machines\] (snapshot|accepted|rejected)\n')
PINS = re.compile(rb'\[PINS\] ([^\n]+)\n')
# DesktopHome.fs: delegateMachines, then the number of providers.
GRANT = re.compile(rb'\[MACHINES\] (delegated [^\n]+|providers ready count=\d+)\n')
MACHINE = re.compile(rb'\[MACHINES-NT\] ([^\n]+)\n')
# MachinesNt.fs: branchOff. The root that was copied, then the new machine's ID.
BRANCHED = re.compile(rb'\[MACHINES-NT\] branched (\S+) to (m\d+)\n')
# The volumes of a profile outside the branch store. No machine made now may have any.
VOLUME = re.compile(rb'\[NT-(?:PROFILE|FILES)\] (?:provisioned|reopened) ([^\n]+)\n')
# NtBranches.fs: openStoreAt, once the store is open. MachinesNt.fs: acquire, for each lease of a root.
STORE = re.compile(rb'\[NT-BRANCH\] store ([^\n]+)\n')
ROOT = re.compile(rb'\[NT-BRANCH\] acquired ([^\n ]+) root=([^\n ]+)\n')
TROUBLE = re.compile(rb'[^\n]*(?:\[machines\] rejected|\[MACHINES\] (?:cannot|no durable|no memory|invalid|window lane)|'
                     rb'\[MACHINES-NT\] (?:ignored|not fully|branch store unavailable)|\[NT\] cannot lease|\[PINS\] (?:could not|saved pins are|removed \(unavailable)|'
                     rb'\[WINDOW\][^\n]*FAIL)[^\n]*\n')
# Nothing but Machines and its own Notepad may start, and Notepad gets no grant.
STRAY = re.compile(rb'[^\n]*(?:\[APP-MGR\] (?:launched|queued launch|waking|waiting for lazy|opened default profile)|'
                   rb'\[DESKTOP-HOME\] (?:dynamic launch|auto-open|attached)|\[(?:PKG-APP|WAYLAND-WIN)\]|'
                   rb'\[HOME\] Notes activation|\[PANEL\] (?:screen recording|launch (?!Machines\n)))[^\n]*\n')
# hv_manager.fs and hv_vmm.fs. A guest's serial lines follow '[G<number>] '.
WORKER = re.compile(rb'\[HV\] VMM proc pid=[1-9]\d* (?:AMD SVM|Intel VMX) vcpus=[1-9]\d*\n')
CHUNKS = re.compile(rb'\[HV\] teardown: high chunks before=(\d+) after=(\d+)\n')
RETIRED = re.compile(rb'\[HV\] teardown: free pages before=\d+ after=\d+ [^\n]* RETIRED\n')
LOST = re.compile(rb'[^\n]*(?:\[HV\] teardown: [^\n]* LEAK|\[HV\] (?:Linux (?:slot quarantined|storage unavailable|'
                  rb'bridge creation failed)|VM create failed|vCPU procs failed|guest (?:reboot|compositor connection failed))|'
                  rb'\[VM\] (?:retirement not confirmed|console launch denied|invalid)|'
                  rb'\[G\d+\] [^\n]*(?:MACHINES-LINUX-FAILED|Kernel panic))[^\n]*\n')
STEADY = 3  # Identical consecutive scanouts.


def same(first, second):
    return first.size == second.size and changed(first, second, (0, 0, *first.size)) is None


class Machines(ShellActivation):
    durable = None
    stored = True  # This boot has a catalog and a disk.
    GRANTS = b'Linux', b'NT'  # The providers this boot delegates, in order.

    def __init__(self, *args):
        super().__init__(*args)
        self.opens = self.consoles = 0
        self.steps = []
        self.window = self.opener = None

    def update(self):
        super().update()
        for pattern in (TROUBLE, STRAY):
            if bad := pattern.search(self.log):
                raise RuntimeError(bad.group().decode('ascii', 'replace').strip())

    # Evidence shared between boots.

    def proof(self, name):
        return self.evidence().with_name(name)

    def keep(self, name, image):
        with open(self.proof(name), 'xb') as file:
            image.save(file, format='PNG')

    def recall(self, name):
        with Image.open(self.proof(name)) as image:
            return image.copy()

    # The root desktop and its Apps menu.

    def begin(self):
        self.until('root desktop', lambda: all(mark in self.log for mark in self.READY), 60)
        # DesktopHome logs these before its '[APP-MGR] provider ready', which READY includes.
        wanted = [b'delegated ' + label for label in self.GRANTS] + [b'providers ready count=%d' % len(self.GRANTS)]
        if (found := GRANT.findall(self.log)) != wanted:
            raise RuntimeError(f'expected machine providers {wanted}, found {found}')
        self.titles = []
        if self.stored:
            sys.path.append(str(Path(__file__).resolve().parents[1] / 'harness/nt-host/engine'))
            from catalog import decode
            packages = decode(Path(os.environ['NT_CATALOG'], 'index').read_bytes())
            if packages[0][:2] != APP:
                raise RuntimeError(f'package 0 must be {APP}, not {packages[0][:2]}')
            self.titles = [title for _, label, _ in packages for title in (label, 'Fresh ' + label)]
        # Far enough to saturate both axes at the top left.
        self.pointer = (1100, 1100)
        self.move((0, 0))
        self.move(self.PARKED)
        self.witness('desktop', self.bare, 15)
        if b'[PAGER] report mode=' in self.log or self.PROCESS.search(self.log) or self.CLICKED.search(self.log):
            raise RuntimeError('something was launched during boot')
        self.idle = len(self.log)

    def menu(self, image):
        """The open Apps menu, once it lists the whole catalog."""
        x, y = self.MENU_X + 1, self.MENU_Y + 1
        while y < image.height and image.getpixel((x, y)) == self.PAPER:
            y += 1
        if not self.panel(image) or y == image.height or image.getpixel((x, y)) != self.EDGE:
            return None
        count, rest = divmod(y + 1 - self.MENU_Y - 6, self.ROW)
        if rest or count < MENU_PROFILES + len(self.titles) or self.titles and self.offered(image) is None:
            return None
        return image.crop((self.MENU_X, self.MENU_Y, self.MENU_X + 204, y + 1))

    def rows(self, menu):
        return [menu.crop((0, top, menu.width, top + self.ROW)).tobytes()
                for top in range(3, menu.height - 3, self.ROW)]

    def original(self, menu):
        return self.rows(menu) == self.rows(self.baseline)

    def pinned(self, menu):
        """[row] of the one entry added to the original menu. Its title is not used."""
        before, now = self.rows(self.baseline), self.rows(menu)
        if len(now) > len(before) + 1:
            raise RuntimeError(f'{len(now) - len(before)} rows were added to the Apps menu, not one')
        added = [row for row in range(len(now)) if now[:row] + now[row + 1:] == before]
        return added if len(added) == 1 else None

    def open_menu(self, name, accept):
        self.click((40, 14))
        self.move(self.PARKED)  # No row is hovered, and no cursor covers one.
        return self.witness(name, lambda image: (menu := self.menu(image)) and accept(menu), 10)

    def close_menu(self, name):
        self.click((40, 14))
        self.move(self.PARKED)
        self.witness(name, self.bare)

    def choose(self, name, row):
        top = self.MENU_Y + 3 + row * self.ROW
        self.move((self.MENU_X + 80, top + self.ROW // 2))
        self.witness(name, lambda image: all(
            image.getpixel((x, top + 2)) == self.HOVER for x in (self.MENU_X + 5, self.MENU_X + 198)))
        self.click(self.pointer)

    # The Machines window.

    def client(self, image):
        x, y, w, h = self.window
        return image.crop((x, y, x + w, y + h))

    def rest(self):
        """Park the pointer by way of the status bar, so that no control stays hovered."""
        x, y, w, h = self.window
        self.move((x + w - 40, y + h - 12))
        self.move(self.PARKED)

    def settled(self, name, before=None, accept=None, seconds=10):
        """The client pixels, once steady, focused and visibly different from before."""
        last, count = None, 0

        def check(image):
            nonlocal last, count
            if not active(image, self.window[:2]):
                return None
            shot = self.client(image)
            count = count + 1 if last and last.tobytes() == shot.tobytes() else 1
            last = shot
            if count < STEADY or accept and not accept(shot):
                return None
            # Wider than a caret.
            if before and not ((delta := changed(before, shot, (0, 0, *shot.size))) and delta[2] - delta[0] >= 8):
                return None
            return shot

        return self.witness(name, check, seconds)

    def press(self, name, *keys):
        """Send keys that only navigate. Each one must repaint, and none may reach the server."""
        start, shot = len(self.log), self.client(self.capture())
        for number, key in enumerate(keys):
            modifier, _, last = key.rpartition('+')
            if modifier:
                self.chord(modifier, last)
            else:
                self.key(last)
            shot = self.settled(f'{name}-{number}', shot)
        if found := REPLY.findall(self.log, start):
            raise RuntimeError(f'{name}: {keys} only navigate, but the server answered {found}')
        return shot

    def replies(self, name, start, *wanted, seconds=20):
        self.until(f'{name} replies', lambda: len(REPLY.findall(self.log, start)) >= len(wanted), seconds)
        if (found := REPLY.findall(self.log, start)) != list(wanted):
            raise RuntimeError(f'{name}: expected replies {wanted}, found {found}')

    def command(self, name, covered=False, seconds=20):
        """Activate the focused control: one accepted request, then the new catalog."""
        start, before = len(self.log), self.client(self.capture())
        self.key('ret')
        self.replies(name, start, b'accepted', b'snapshot', seconds=seconds)
        if not covered:
            self.settled(name, before)
        return start

    def refresh(self, name):
        start = len(self.log)
        self.key(REFRESH)
        self.replies(name, start, b'snapshot')
        return self.settled(name)

    def at_rest(self, name, picture):
        """Refresh until the window looks exactly like picture, itself taken after a refresh."""
        self.until(f'{name} to match its earlier picture', lambda: same(picture, self.refresh(name)), 20)

    def rested(self, name):
        """The window after a refresh, once another refresh leaves it the same."""
        last = self.refresh(name)

        def again():
            nonlocal last
            prior, last = last, self.refresh(name)
            return same(prior, last) and last

        return self.until(f'{name} to rest', again, 20)

    def loaded(self, shot):
        """Panes, text and a selected machine. The last appears only with a catalog."""
        colors = {color: count for count, color in shot.getcolors(1 << 20)}
        return (colors.get(FACE, 0) + colors.get(PAPER, 0) > shot.width * shot.height // 2 and
                colors.get(SELECTION, 0) > 2000 and sum(shot.convert('L').histogram()[:64]) > 500)

    def open_machines(self, name, accept):
        """Open the window from a menu that accept approves. Return its first steady picture."""
        self.open_menu(name + '-menu', accept)
        start = len(self.log)
        self.choose(name + '-row', MENU_MACHINES)
        self.opens += 1
        self.until('[PANEL] launch Machines', lambda: self.CLICKED.search(self.log, start), 10)
        self.until('Machines frame', lambda: b'[MACHINES] software frame presented\n' in self.log[start:], 20)
        self.replies(name, start, b'snapshot')
        views = self.viewports(start)
        if len(views) != 1 or views[0][2:] != WINDOW:
            raise RuntimeError(f'expected one {WINDOW} Machines window, found {views}')
        self.window = views[0]
        self.rest()
        return self.settled(name, accept=self.loaded)

    def close_machines(self, name):
        start = len(self.log)
        self.click(close_point(self.window[:2]))
        self.move(self.PARKED)
        self.until('Machines to close', lambda: b'[WINDOW] closed\n' in self.log[start:], 10)
        self.witness(name, self.bare)

    def pins(self, *steps):
        """Await these further [PINS] records, with no others before, between or among them."""
        self.steps += steps

        def logged():
            found = [line.decode('ascii', 'replace') for line in PINS.findall(self.log)]
            wanted = [step if step == 'saved' else f'{step} {PIN}' for step in self.steps]
            if found != wanted[:len(found)]:
                raise RuntimeError(f'expected pin records {wanted}, found {found}')
            return len(found) == len(wanted)

        self.until(f'pin records {steps}', logged, 15)

    # Notepad, through HomeProfiles' own methods.

    def snapshot_pages(self, i, end):
        return HomeDesktop.snapshot_pages(self, i, end)

    def launch(self, i, key, app, fresh=False):
        """self.opener starts it: the pin, or Machines. This desktop has no launcher keys."""
        self.generations[i] += 1
        self.app, self.main, self.started = app, None, len(self.log)
        self.opener()
        self.move(self.PARKED)
        self.ready(i, self.generations[i])
        self.until('Notepad process', lambda: self.PROCESS.search(self.log, self.started), 15)
        self.only_process()
        self.witness(f'window-{self.generations[i]}', lambda image:
                     self.viewports(self.started) and active(image, self.origin(i)), 15)
        self.check_hive(b'loaded')

    def open_pin(self):
        [row] = self.open_menu(f'pin-menu-{self.generations[0]}', self.pinned)
        self.choose(f'pin-row-{self.generations[0]}', row)
        self.pins('launched')

    def close(self, i):
        Lifecycle.close(self, i)
        self.only_process()
        self.move(self.PARKED)
        self.witness(f'closed-{self.generations[i]}', self.bare)
        self.check_hive(b'loaded', b'saved')

    def volume(self):
        """The one profile that leased roots in this boot, its machine's opaque ID, and its latest root."""
        self.storage()
        found = ROOT.findall(self.log)
        profiles = {profile for profile, _ in found}
        if (len(profiles) != 1 or
                not (match := re.fullmatch(rb'nt:%s/(m\d+)' % re.escape(APP[0].encode()), found[0][0]))):
            raise RuntimeError(f'expected roots of one app in one private machine, found {found}')
        # A disposable copy would be '-t<number>'.
        if bad := [root for _, root in found if not re.fullmatch(rb'%s-[1-9]\d*' % match[1], root)]:
            raise RuntimeError(f"{bad} are not the own roots of {match[1]}")
        return found[-1][0].decode('ascii'), match[1].decode('ascii'), found[-1][1].decode('ascii')

    def storage(self):
        """The branch store was opened once, as this boot should, and no profile has volumes of its own."""
        wanted = [self.durable] if self.stored else []
        if (found := STORE.findall(self.log)) != wanted:
            raise RuntimeError(f'expected branch store records {wanted}, found {found}')
        if found := VOLUME.findall(self.log) + self.PROFILE.findall(self.log):
            raise RuntimeError(f'volumes outside the branch store were used: {found}')

    def finish(self, launches, *events):
        """Exactly these launches, machine events and pin records happened in this boot."""
        self.pause(.5)
        HomeDesktop.finish(self, launches)
        self.pins()
        if (found := self.CLICKED.findall(self.log)) != [b'Machines'] * self.opens:
            raise RuntimeError(f'expected {self.opens} launches of Machines, found {found}')
        if (found := MACHINE.findall(self.log)) != [event.encode() for event in events]:
            raise RuntimeError(f'expected machine events {events}, found {found}')
        self.storage()
        if len(found := ROOT.findall(self.log)) != launches:
            raise RuntimeError(f'expected one root for each of {launches} launches, found {found}')
        if launches:
            self.volume()
        elif len(self.viewports(self.idle)) != self.opens + self.consoles:
            raise RuntimeError(f'expected {self.opens} Machines and {self.consoles} console windows: '
                               f'{self.viewports(self.idle)}')

    def run(self):
        try:
            self.begin()
            self.story()
        except Exception:
            self.diagnose()
            raise
        print(f'PASS: {self.SUMMARY}', flush=True)


class Seed(Machines):
    durable = b'provisioned'
    SUMMARY = f'{NAME} was created, pinned and opened from the Apps menu, and its note was saved'

    def story(self):
        self.pins()
        self.baseline = self.open_menu('menu-original', lambda menu: menu)
        self.keep('menu.png', self.baseline)
        self.close_menu('menu-closed')

        listed = self.open_machines('machines', self.original)
        self.at_rest('machines-refreshed', listed)
        self.keep('machines.png', listed)
        self.press('new', *NEW_PRIVATE)
        form = self.press('form', 'ret')
        self.type_text(NAME)
        self.settled('named', form)
        self.command('created')
        stopped = self.refresh('created-refreshed')
        if same(stopped, listed):
            raise RuntimeError(f'{NAME} is not shown after its creation')
        self.keep('machine.png', stopped)
        self.press('pin', *FIRST_APP_PIN)
        self.command('pin-added')
        self.pins('saved', 'added')
        self.close_machines('machines-closed')

        self.opener = self.open_pin
        self.start_notepad(0)
        profile, machine, root = self.volume()
        note = self.compose(self.NOTE)
        self.save(note)
        self.keep(self.EVIDENCE, note)
        self.close(0)

        # A Stop waits for Reopen, so that it cannot affect what the cold boot has to prove.
        self.finish(1, f'opened {machine}')
        with open(self.proof('machines.json'), 'x', encoding='ascii') as file:
            json.dump({'profile': profile, 'machine': machine, 'root': root}, file)


class Reopen(Machines):
    durable = b'reopened'
    SUMMARY = (f'the pin of {NAME} reopened its note after a cold boot; Stop, unpin, Snapshot, Branch snapshot, '
               'Rollback, Reset and Delete then worked')

    def story(self):
        known = json.loads(self.proof('machines.json').read_text(encoding='ascii'))
        self.baseline = self.recall('menu.png')
        listed, stopped = self.recall('machines.png'), self.recall('machine.png')
        self.pins('restored')

        self.opener = self.open_pin
        self.start_notepad(1)  # Saved when Seed closed its only Notepad.
        original = known['profile'], known['machine'], known['root']
        if (found := self.volume()) != original:
            raise RuntimeError(f'the pin opened {found}, not {known}')
        note = self.recall(self.EVIDENCE)
        self.reopen(note)
        self.close(0)

        if same(listed, self.open_machines('machines', self.pinned)):
            raise RuntimeError(f'{NAME} is not listed after a cold boot')
        self.press('select', *SELECT_NAMED)
        self.at_rest('selected', stopped)
        self.press('start', *FIRST_APP_OPEN)
        self.opener = lambda: self.command('started', covered=True)
        self.start_notepad(2)
        if (found := self.volume()) != original:
            raise RuntimeError(f'Machines opened {found}, not {known}')
        self.stop(stopped)
        generation = 2 + any(step == b'saved' for _, step, _, _ in self.HIVE.findall(self.log, self.started))
        self.press('unpin', *FIRST_APP_PIN)
        self.command('pin-removed')
        self.pins('saved', 'removed')
        branch = self.snapshots(known, stopped, note, generation)
        self.close_machines('machines-closed')

        # Reset keeps the machine, but its new generation revokes the pin.
        self.open_machines('unpinned', self.original)
        self.press('unpinned-select', *SELECT_NAMED)
        self.press('repin', *FIRST_APP_PIN)
        self.command('pin-added')
        self.pins('saved', 'added')
        self.press('reset', *RESET)
        self.press('reset-confirm', *CONFIRM)
        self.command('reset-done')
        self.pins('removed')
        self.press('reset-overview', '1')
        self.at_rest('reset-stopped', stopped)
        self.close_machines('reset-closed')

        self.open_machines('revoked', self.original)
        self.press('revoked-select', *SELECT_NAMED)
        self.press('delete', *DELETE)
        self.press('delete-confirm', *CONFIRM)
        self.command('deleted')
        self.close_machines('deleted-closed')

        self.open_machines('emptied', self.original)
        self.at_rest('emptied-refreshed', listed)
        self.close_machines('emptied-closed')
        machine = known['machine']
        self.finish(3, *(f'{event} {machine}' for event in ('opened', 'opened', 'stopped', 'snapshot of')), *branch,
                    *(f'{event} {machine}' for event in ('rolled back', 'opened', 'stopped', 'reset', 'deleted')))

    def snapshots(self, known, stopped, note, generation):
        """Snapshot the stopped machine, copy that to a machine of its own, delete the copy and roll back.

        Return the machine events of the copy."""
        self.press('snapshot', *FIRST_SNAPSHOT)
        self.command('snapshot-saved')
        self.press('snapshot-overview', '1')
        kept = self.rested('snapshot-kept')  # The Overview now mentions the snapshot.
        if same(kept, stopped):
            raise RuntimeError(f'the snapshot of {NAME} is not shown')

        self.press('branch', *BRANCH_SNAPSHOT)
        form = self.press('branch-form', 'ret')
        self.type_text(BRANCH_NAME)
        self.settled('branch-named', form)
        start = self.command('branched')
        records = BRANCHED.findall(self.log, start)
        if len(records) != 1:
            raise RuntimeError(f'expected one new branch, found {records}')
        source, branch = (value.decode('ascii') for value in records[0])
        machine, root = known['machine'], known['root']
        if not re.fullmatch(rf'{machine}-[1-9]\d*', source) or source == root or branch == machine:
            raise RuntimeError(f'{branch} was copied from {source}, not from a snapshot of {root}')
        self.press('branch-overview', '1')
        if same(kept.crop(LIST), self.rested('branch-listed').crop(LIST)):
            raise RuntimeError(f'{BRANCH_NAME} is not listed')

        self.press('branch-select', *SELECT_BRANCH)
        self.press('branch-delete', *DELETE)
        self.press('branch-delete-confirm', *CONFIRM)
        self.command('branch-deleted')
        self.press('branch-gone', *SELECT_NAMED)
        self.press('branch-gone-overview', '1')
        self.at_rest('branch-gone-listed', kept)

        self.press('rollback', *ROLLBACK)
        self.press('rollback-confirm', *CONFIRM)
        self.command('rolled-back')
        self.press('rollback-overview', '1')
        self.at_rest('rollback-stopped', kept)  # The snapshot stays.

        # The machine has a new root now, with what the snapshot holds.
        self.press('rolled-back-start', *FIRST_APP_OPEN)
        self.opener = lambda: self.command('rolled-back-started', covered=True)
        self.start_notepad(generation)
        profile, owner, current = self.volume()
        if (profile, owner) != (known['profile'], machine) or current in (root, source):
            raise RuntimeError(f'after the rollback {owner} opened {current}; it had {root} and its snapshot is {source}')
        self.reopen(note)
        self.stop(kept)
        return f'branched {source} to {branch}', f'deleted {branch}'

    def stop(self, stopped):
        """Stop the running machine in Machines, which is behind its Notepad."""
        self.click(FIRST_TAB)
        self.rest()
        self.settled('raised')
        self.press('stop', *STOP)
        start = self.command('stopping')
        self.account(0, start, True)
        self.only_process()
        # If the worker outlives the reply, only a later refresh sees and logs the stop.
        self.at_rest('stopped', stopped)
        # A stop need not save the hive.
        self.check_hive(*(step for _, step, _, _ in self.HIVE.findall(self.log, self.started)))


class Verify(Machines):
    durable = b'reopened'
    SUMMARY = f'after another cold boot {NAME} and its pin are still gone'

    def story(self):
        self.baseline = self.recall('menu.png')
        self.pins()
        self.open_machines('machines', self.original)
        self.at_rest('machines-refreshed', self.recall('machines.png'))
        self.close_machines('machines-closed')
        self.finish(0)


class Absent(Machines):
    """Without a disk the temporary pool is expected, and only here."""
    stored = False
    GRANTS = b'Linux',
    REJECT = re.compile(HomeProfiles.REJECT.pattern.replace(rb'|BlockPool ready \(temporary', b''))
    READY = b'[APP-MGR] BlockPool ready (temporary RAM)\n', *ShellActivation.READY[1:]
    SUMMARY = 'without a catalog or a disk Machines opened, took input and closed, and granted nothing'

    def story(self):
        self.pins()
        self.baseline = self.open_menu('menu-original', lambda menu: menu)
        self.close_menu('menu-closed')
        listed = self.open_machines('machines', self.original)
        self.at_rest('machines-refreshed', listed)
        self.press('applications', '4')
        self.close_machines('machines-closed')
        self.open_menu('menu-after', self.original)
        self.close_menu('menu-after-closed')
        self.finish(0)


class Guest(Absent):
    """Start and stop the last machine: a disposable one, with a real nested guest."""

    def update(self):
        super().update()
        if bad := LOST.search(self.log):
            raise RuntimeError(bad.group().decode('ascii', 'replace').strip())

    def record(self, label, pattern, start, seconds=20):
        return self.until(label, lambda: re.compile(pattern).search(self.log, start), seconds)

    def story(self):
        self.pins()
        self.open_machines('machines', lambda menu: True)
        self.press('select', *SELECT_LAST)
        stopped = self.refresh('before').crop(LIST)
        self.start()
        # A refresh asks the hypervisor, so a changed list means that the worker is live.
        self.until('the list to show a running machine',
                   lambda: not same(stopped, self.refresh('running').crop(LIST)), 20)
        start = self.stop()
        self.until('the list to show a stopped machine',
                   lambda: same(stopped, self.refresh('after').crop(LIST)), 20)
        self.retired(start)
        self.close_machines('machines-closed')  # Requires a bare desktop, so no console is left either.
        self.finish(0)

    def first_action(self, name):
        """Focus the Overview's first action: Start, or Stop."""
        self.key('1')  # Repaints nothing if the Overview is already shown.
        self.press(name, 'tab')

    def stop(self):
        self.first_action('stop')
        self.press('confirm', 'ret', *CONFIRM)  # From Cancel to Confirm.
        return self.command('stopped', seconds=60)

    def retired(self, start):
        """The boot's only worker retired after start and returned its guest memory."""
        found = [len(pattern.findall(self.log)) for pattern in (WORKER, CHUNKS, RETIRED)]
        chunks = CHUNKS.search(self.log, start)
        if found != [1, 1, 1] or not chunks or not RETIRED.search(self.log, start):
            raise RuntimeError(f'expected one worker, retired by Stop; found {found} worker, chunk and page records')
        if chunks[1] != chunks[2]:
            raise RuntimeError(f'guest memory was not returned: {chunks.group()}')


class Linux(Guest):
    SUMMARY = 'Machines started a disposable Linux session, and its Stop retired the VM'

    def begin(self):
        super().begin()
        self.record('Linux launch service', rb'\[HV\] Linux launch service ready\n', 0)

    def start(self):
        self.press('session', *FIRST_APP_OPEN)
        start = self.command('started', seconds=60)
        self.record('Linux worker', WORKER, start)
        self.record('SCRATCH bridge', rb'\[HV\] wayland bridge published \(port 5000\) SCRATCH\n', start)
        ready = self.record('Linux session', rb'\[G\d+\] MACHINES-LINUX-READY kind=ephemeral '
                            rb'kernel=\S+ uptime=\d+\.\d+ \d+\.\d+\n', start, 60)
        print(ready.group().decode('ascii').strip(), flush=True)


class Console(Guest):
    GRANTS = b'Linux', b'Virtual machines'
    SUMMARY = 'Machines started a VM, its console took PS/2 keys, and Stop retired it'
    ANSWER = re.compile(rb'\[G\d+\] consoleok\n')

    def console(self, image):
        """The console's pixels, while it has the focus."""
        x, y, w, h = self.screen
        return active(image, (x, y)) and image.crop((x, y, x + w, y + h))

    def start(self):
        self.first_action('start')
        start = self.command('started', covered=True, seconds=60)
        for label, pattern in (('VM', rb'\[VM\] started\n'), ('VM worker', WORKER),
                               ('VM devices', rb'\[HV\] virtio-gpu \+ keyboard \+ tablet\n')):
            self.record(label, pattern, start)
        for label, pattern in (('guest framebuffer', rb'\[G\d+\] [^\n]*framebuffer: virtio_gpudrmfb[^\n]*\n'),
                               ('guest shell', rb'\[G\d+\] [^\n]*MACHINES-CONSOLE-READY[^\n]*\n')):
            print(self.record(label, pattern, start, 60).group().decode('ascii').strip(), flush=True)
        views = self.until('console window', lambda: self.viewports(start), 20)
        if len(views) != 1 or views[0][2:] != CONSOLE:
            raise RuntimeError(f'expected one {CONSOLE} console window, found {views}')
        self.screen, self.consoles = views[0], 1
        self.type_command()
        # Back to Machines by its tab in the panel. The rear window has the first one.
        self.click(FIRST_TAB)
        self.rest()
        self.settled('raised')

    def type_command(self):
        """Run a command in the guest's shell. Its output goes to the serial port, its echo only to the console."""
        def lit(image):
            shot = self.console(image)
            return shot and shot.convert('L').getextrema()[1] > 96 and shot

        # The cursor blinks, so the console is never steady.
        before = self.witness('console-before', lit, 20)
        self.type_text('echo consoleok ')
        self.chord('shift', 'dot')
        self.key('slash')
        self.type_text('dev')
        self.key('slash')
        self.type_text('tty')
        self.chord('shift', 's')
        self.key('0')

        def echoed(image):
            shot = self.console(image)
            delta = shot and changed(before, shot, (0, 0, *shot.size))
            return delta and delta[2] - delta[0] >= 150  # 26 characters, far wider than the cursor.

        self.witness('console-typed', echoed, 10)
        self.update()
        if self.ANSWER.search(self.log):
            raise RuntimeError('the guest answered before Enter')
        start = len(self.log)
        self.key('ret')
        self.record('guest answer', self.ANSWER, start)
        self.witness('console-answered', self.console)

    def retired(self, start):
        super().retired(start)
        stopped = self.record('VM stop', rb'\[VM\] stopped\n', start)
        if stopped.start() < RETIRED.search(self.log, start).end():
            raise RuntimeError('the VM was reported stopped before its worker retired')


if __name__ == '__main__':
    signal.signal(signal.SIGTERM, lambda signo, _: sys.exit(128 + signo))
    phases = {'seed': Seed, 'reopen': Reopen, 'verify': Verify, 'absent': Absent, 'linux': Linux, 'vm': Console}
    if len(sys.argv) < 5 or sys.argv[1] not in phases:
        sys.exit(__doc__)
    run_session(phases[sys.argv.pop(1)])
