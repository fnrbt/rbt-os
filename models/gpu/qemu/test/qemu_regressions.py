#!/usr/bin/env python3
"""Guest-visible stock QEMU regressions; no Linux image or fsc devices.

    python3 test/qemu_regressions.py /path/to/qemu-system-x86_64 [-L pc-bios]

Run unchanged against stock and patched builds. Filter with e.g. -k xhci.
"""

import argparse
from contextlib import contextmanager
import os
from pathlib import Path
from select import select
import shutil
import subprocess
import tempfile
import unittest


class QTest:
    def __init__(self, proc):
        self.proc = proc
        self.irqs = set()

    def __call__(self, op, *args):
        cmd = ' '.join([op, *(hex(x) for x in args)])
        self.proc.stdin.write((cmd + '\n').encode())
        while select([self.proc.stdout], [], [], 5)[0]:
            line = self.proc.stdout.readline().decode().split()
            if line and line[0] == 'IRQ':
                if line[1] == 'raise':
                    self.irqs.add(int(line[2]))
                else:
                    self.irqs.discard(int(line[2]))
                continue
            if not line or line[0] != 'OK':
                raise RuntimeError(f'{cmd}: {line or "QEMU exited"}')
            return int(line[1], 0) if len(line) > 1 else None
        raise TimeoutError(cmd)

    def pci(self, devfn, offset, value, size='l'):
        self('outl', 0xcf8, 0x80000000 | devfn << 8 | offset)
        self('out' + size, 0xcfc, value)

    def dwords(self, addr, *values):
        for i, value in enumerate(values):
            self('writel', addr + 4 * i, value)


@contextmanager
def qtest(machine, *devices):
    cmd = [*qemu, '-machine', machine + ',accel=qtest', '-qtest', 'stdio',
           '-qtest-log', '/dev/null', '-rtc', 'base=2026-01-01T00:00:00,clock=vm',
           *devices]
    with subprocess.Popen(cmd, stdin=subprocess.PIPE, stdout=subprocess.PIPE,
                          bufsize=0) as proc:
        try:
            yield QTest(proc)
        finally:
            proc.terminate()
            try:
                proc.wait(timeout=5)
            except subprocess.TimeoutExpired:
                proc.kill()
                raise


class Regressions(unittest.TestCase):
    def test_rr(self):
        with tempfile.TemporaryDirectory() as tmp:
            src = Path(__file__).resolve().with_name('ide_srst.S')
            subprocess.run(['as', '--32', src, '-o', 'ide.o'], cwd=tmp, check=True)
            subprocess.run(['objcopy', '-O', 'binary', '-j', '.text', 'ide.o',
                            'ide.rom'], cwd=tmp, check=True)

            common = [*qemu, '-machine', 'pc,accel=tcg', '-device', 'ide-cd,bus=ide.0',
                      '-bios', tmp + '/ide.rom', '-no-reboot']

            def reset(sleep, mode=None):
                icount = f'shift=1,sleep={sleep}'
                if mode:
                    icount += f',rr={mode},rrfile={tmp}/replay.bin'
                cmd = [*common, '-debugcon', 'stdio', '-icount', icount]
                run = subprocess.run(cmd, stdout=subprocess.PIPE, timeout=5)
                self.assertEqual(run.returncode, 0, icount)
                self.assertEqual(run.stdout, b'R', f'{icount}: B=busy, ?=no ATAPI signature')

            reset('off')
            for sleep in ('on', 'off'):
                reset(sleep, 'record')
                reset(sleep, 'replay')

            if args.helper:
                self.check_oracle(Path(tmp), common)

    def check_oracle(self, tmp, common):
        def record(run, stream, path):
            # Isolate retention: never collect unrelated recordings.
            env = dict(os.environ, FSC_RR_HOME=str(run / 'index'), FSC_RR_DIR=str(run),
                       FSC_RR_MIN_FREE_GB='0', FSC_RR='record')
            cmd = [args.helper, os.path.abspath(shutil.which(common[0])), *common[1:],
                   stream, 'file:' + str(path), '-icount', 'shift=1,sleep=off']
            subprocess.run(cmd, env=env, check=True, capture_output=True, timeout=5)
            rr, = run.glob('rr-*')
            return rr

        def replay(rr, *options):
            return subprocess.run([args.helper, 'replay', rr, *options], timeout=5,
                                  capture_output=True, text=True)

        # An unused serial console alone does not provide evidence.
        silent = tmp / 'silent'
        silent.mkdir()
        empty = replay(record(silent, '-serial', silent / 'serial.log'))
        self.assertEqual(empty.returncode, 1, empty.stderr)
        self.assertIn('no recorded output to compare', empty.stderr)

        log = tmp / 'nested' / 'guest.log'
        log.parent.mkdir()
        log.touch()  # already exists at record time, but isn't an input
        rr = record(tmp, '-debugcon', log)
        self.assertEqual(log.read_bytes(), b'R')
        (tmp / 'ide.rom').write_bytes(b'changed')  # replay needs an immutable copy
        ok = replay(rr)
        self.assertEqual(ok.returncode, 0, ok.stderr)
        self.assertIn('guest.log vs recording: IDENTICAL', ok.stderr)
        log.write_bytes(b'R\xff')
        changed = replay(rr)
        self.assertEqual(changed.returncode, 1, changed.stderr)
        self.assertIn('DIFFERENT at line 1 byte 2', changed.stderr)
        log.unlink()
        missing = replay(rr)
        self.assertEqual(missing.returncode, 1, missing.stderr)
        self.assertIn('MISSING', missing.stderr)
        self.assertEqual(replay(rr, '--no-check').returncode, 0)
        self.assertFalse(log.exists(), 'replay must not overwrite the recording')

    def test_rtc(self):
        # In s2idle the PM block stays in S0. The RTC alarm must latch the
        # fixed event, gate SCI on RTC_EN, and never set the S3 wake bit.
        pm, rtc, wake = 0x600, 1 << 10, 1 << 15
        for machine, devfn, enable, bit in [('pc', 0x0b, 0x80, 1),
                                           ('q35', 0xf8, 0x44, 0x80)]:
            with self.subTest(machine=machine), qtest(machine) as q:
                q('irq_intercept_in ioapic')
                q.pci(devfn, 0x40, pm | 1)
                q.pci(devfn, enable, bit, 'b')
                q('outw', pm, 0xffff)
                q('outw', pm + 2, rtc)
                self.assertEqual(q('inw', pm + 2), rtc)
                self.assertEqual(q('inw', pm) & (rtc | wake), 0)
                self.assertNotIn(9, q.irqs)
                # Don't-care seconds/minutes/hours: one alarm per VM second.
                for reg, val in [(1, 0xc0), (3, 0xc0), (5, 0xc0), (11, 0x22)]:
                    q('outb', 0x70, reg)
                    q('outb', 0x71, val)
                for enabled in (True, False):
                    q('clock_step', 1_000_000_000)
                    q('outb', 0x70, 12)
                    self.assertEqual(q('inb', 0x71) & 0xa0, 0xa0, 'RTC IRQF and AF')
                    status = q('inw', pm)
                    self.assertEqual(status & (rtc | wake), rtc,
                                     f'AF set, PM1_STS={status:#x}, SCI={9 in q.irqs}')
                    self.assertEqual(9 in q.irqs, enabled)
                    q('outw', pm, rtc)  # W1C must deassert SCI
                    self.assertEqual(q('inw', pm) & rtc, 0)
                    self.assertNotIn(9, q.irqs)
                    q('outw', pm + 2, 0)

    def test_xhci(self):
        # Hold virtual time still. The first interrupt IN TD waits for its
        # service interval; Stop Endpoint and re-ring without Set TR Dequeue.
        with qtest('pc', '-device', 'qemu-xhci,id=x,addr=04.0',
                   '-device', 'usb-kbd,bus=x.0') as q:
            base = 0xf0000000
            q.pci(4 << 3, 0x10, base)
            q.pci(4 << 3, 4, 6, 'w')  # memory space and bus mastering
            op = base + (q('readl', base) & 0xff)
            db = base + q('readl', base + 0x14)
            intr = base + q('readl', base + 0x18) + 0x20
            nports = q('readl', base + 4) >> 24
            port, = [i for i in range(nports) if q('readl', op + 0x400 + 16 * i) & 1]
            portsc = op + 0x400 + 16 * port
            q('writel', portsc, 1 << 4)  # reset port
            speed = (q('readl', portsc) >> 10) & 15
            dcbaa, cmd, erst, event = 0x10000, 0x11000, 0x12000, 0x13000
            ictx, octx, ep0, td = 0x14000, 0x15000, 0x16000, 0x17000
            q.dwords(dcbaa + 8, octx, 0)
            q.dwords(erst, event, 0, 32, 0)
            q.dwords(intr + 8, 1)
            q.dwords(intr + 0x18, event, 0)
            q.dwords(intr + 0x10, erst, 0)
            q.dwords(op + 0x30, dcbaa, 0, 1)
            q.dwords(op + 0x18, cmd | 1, 0)
            q('writel', op, 1)  # run

            def completion(kind, ptr, code=1):
                nonlocal event
                control = q('readl', event + 12)
                self.assertEqual((control >> 10 & 63, control & 1,
                                  q('readl', event), q('readl', event + 8) >> 24),
                                 (kind, 1, ptr, code), f'event at {event:#x}')
                event += 16

            def command(kind, param=0, slot=1, epid=0):
                nonlocal cmd
                q.dwords(cmd, param, 0, 0, slot << 24 | epid << 16 | kind << 10 | 1)
                q('writel', db, 0)
                if kind == 15:  # Stop Endpoint: transfer event precedes command
                    completion(32, td, 26)  # CC_STOPPED
                completion(33, cmd)
                cmd += 16

            command(9, slot=0)  # Enable Slot
            q.dwords(ictx, 0, 3)
            q.dwords(ictx + 32, 1 << 27 | speed << 20, (port + 1) << 16)
            q.dwords(ictx + 64, 0, 64 << 16 | 4 << 3 | 6, ep0 | 1)
            command(11, ictx)  # Address Device
            q.dwords(ictx, 0, 9)  # slot and EP1 IN (DCI 3)
            q.dwords(ictx + 32, 3 << 27 | speed << 20)
            q.dwords(ictx + 128, 3 << 16, 8 << 16 | 7 << 3 | 6, td | 1, 0, 8)
            command(12, ictx)  # Configure Endpoint
            # USB SET_CONFIGURATION(1): immediate setup, status IN with IOC.
            q.dwords(ep0, 0x10900, 0, 8, 2 << 10 | 0x41,
                     0, 0, 0, 4 << 10 | 0x10021)
            q('writel', db + 4, 1)
            completion(32, ep0 + 16)
            q.dwords(td, 0x18000, 0, 8, 1 << 10 | 0x21)  # Normal TRB, IOC
            for attempt in range(2):
                q('writel', db + 4, 3)
                command(15, epid=3)
                self.assertEqual(q('readl', octx + 96) & 7, 3, 'EP_STOPPED')
                dequeue = q('readl', octx + 104)
                with self.subTest(stop=attempt + 1):
                    self.assertEqual(dequeue, td | 1, f'dequeue={dequeue:#x}, TD={td:#x}')


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('binary')
    parser.add_argument('-L', dest='firmware')
    parser.add_argument('--helper', help='also exercise fsc-rr checked replay and evidence loss')
    args, rest = parser.parse_known_args()
    qemu = [args.binary, '-no-user-config', '-nodefaults', '-display', 'none']
    if args.firmware:
        qemu += ['-L', args.firmware]
    unittest.main(argv=[__file__, *rest], verbosity=2)
