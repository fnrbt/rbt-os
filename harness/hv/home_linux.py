"""Launch twice from Home, exercise Xorg through the delegated display only."""
import os
import re
from secrets import token_hex

from desktop_session import Desktop, INITIAL, main


class Linux(Desktop):
    private = os.environ.get('PRIVATE') == '1'
    exhausted = False

    def update(self):
        begin = self.log.rfind('\n') + 1
        end = super().update()
        error = re.search(r'\[(?:HOME|LINUX|HV-AGENT)\].*(?:FAIL|failed|refused|denied|unavailable)',
                          self.log[begin:])
        if error and not (self.exhausted and error[0] in ('[LINUX] launch denied', '[HOME] unavailable')):
            raise RuntimeError(error[0])
        return end

    def choose(self, name):
        self.move_to(32, 18)
        self.button(True)
        self.button(False)
        return self.command(name)

    def launch(self, instance):
        start = self.choose('linux')
        self.wait(r'^\[HOME\] launch System Linux$', start, 10)
        self.wait(r'^\[HV\] guest start, RAM .* boot 1 free pages=', start, 20)
        self.guest('HV-DESKTOP-READY', start)
        if not self.private:
            self.wait(r'^\[HV\] virtio-net: vmnet registered$', start, 5)
            self.guest(f'HV-DESKTOP-DEVICES vmnet disk={instance}', start, 10)
        self.guest('HV-DESKTOP-LEFT-SHA256 [0-9a-f]{64}', start, 25)
        if self.viewport() != (32, 64, *INITIAL):
            raise RuntimeError(f'wrong delegated geometry: {self.viewport()}')
        # A separate guest X client checks exact host UTF-8 and file bytes,
        # takes CLIPBOARD and changes the exchange file. The next host poll
        # must read the replacement values back from BOTH Blob/1 providers.
        self.wait('HV-AGENT-LINUX guest=0 clipboard and directory PASS', start, 25)
        for name, seed, replacement in (
            ('clipboard', 'host clipboard λ 0\n', 'Linux clipboard π 0\n'),
            ('document', 'host file 0\n', 'Linux file 0\n'),
        ):
            if self.private and name == 'document':
                continue
            at = start
            for action, text in (('to Linux', seed), ('from Linux', replacement), ('verified', replacement)):
                at = self.wait(rf'^\[LINUX\] {name} {action} bytes={len(text.encode())}$', at, 10).end()
        return start

    def resize_and_paint(self):
        token = token_hex(4)
        self.command(f'set {token}')
        previous = INITIAL
        shell = None
        for index, size in enumerate(((640, 480), INITIAL), 1):
            start = self.update()
            self.resize(previous, size)
            self.guest(f'HV-DESKTOP-SIZE {size[0]} {size[1]}', start, 20)
            self.pointer_probe(size)
            start = self.command(f'proof $1 {index}')
            proof = self.guest(rf'HV-DESKTOP-LIVE ([1-9]\d*) {token} {index}', start, 15)
            if shell is not None and shell != proof[1]:
                raise RuntimeError('xterm restarted on resize')
            shell = proof[1]
            self.compare(f'home-{index}', size, self.reference(proof.end()))
            previous = size

    def exercise(self):
        self.wait(r'^\[HOME\] ready 1024 768$')
        for launch in range(2):
            start = self.launch(launch + 1)
            if self.log[:start].count('[HV] VMM proc pid=') != launch:
                raise RuntimeError('VM created outside a Home launch')
            if launch == 0:
                self.resize_and_paint()
            else:
                self.guest('HV-TYPED-OK', self.command('proof'), 10)
            self.click_frame(close=True)
            self.wait(r'\[HV\] guest halted with interrupts off \(power off\)', start, 20)
            self.wait(r'^\[HV\] teardown: free pages before=\d+ after=\d+ .* RETIRED$', start, 10)
            self.wait(r'^\[LINUX\] retired$', start, 10)
        if self.private and ('[LINUX] document' in self.log or '[HV] virtio-net:' in self.log):
            raise RuntimeError('clipboard-only guest gained extra authority')
        if not self.private:
            # A consumed registration must not turn into a silent offline
            # launch or address the previous guest. The launcher stays live.
            self.exhausted = True
            start = self.choose('linux')
            self.wait(r'^\[LINUX\] launch denied$', start, 5)
            self.wait(r'^\[HOME\] unavailable System Linux$', start, 5)
            self.exhausted = False
            self.wait(r'^\[APPS\] ready 2 480 320$', self.choose('editor'), 10)
            if '[HV] VMM proc pid=' in self.log[start:]:
                raise RuntimeError('consumed network registration reused')
            self.click_frame(close=True)
            self.wait(r'^\[APPS\] closed 2$', start, 5)
        policy = 'private file, offline' if self.private else 'document, block storage and network'
        print(f'PASS: two Home launches, X11 clipboard, {policy}, live resize and clean exit')


if __name__ == '__main__':
    main(Linux)
