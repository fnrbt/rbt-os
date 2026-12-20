#!/usr/bin/env python3
"""Run the webnet profile: python3 scripts/web_net_wire.py ESP_DIRECTORY.

Run under a user with private mount/network namespace capability. The DNS
fixture is visible only in that namespace; QEMU forwards the DHCP resolver
there. No external network access or changes to the host's resolver.
"""

import contextlib
import os
from pathlib import Path
import selectors
import socketserver
import struct
import subprocess
import sys
import tempfile
import threading
import time


@contextlib.contextmanager
def serving(server):
    with server:
        thread = threading.Thread(target=server.serve_forever, args=(0.05,), daemon=True)
        thread.start()
        try:
            yield server
        finally:
            server.shutdown()
            thread.join()


def record(owner, kind, data):
    return owner + struct.pack('!HHIH', kind, 1, 60, len(data)) + data


class Resolver(socketserver.BaseRequestHandler):
    def handle(self):
        packet, udp = self.request
        if len(packet) < 17 or packet[4:6] != b'\0\1':
            return
        end = packet.find(b'\0', 12)
        if end < 0 or end + 5 > len(packet):
            return
        question = packet[12:end + 5]
        name = question[:-4].lower()
        flags = 0x8180
        owner = b'\xc0\x0c'
        gateway = bytes((10, 0, 2, 2))
        if name == b'\x04host\x04test\0':
            answers = [record(owner, 1, gateway)]
        elif name == b'\x07browser\x04test\0':
            # Ignore an unrelated A. The relevant A precedes its CNAME,
            # with both target names compressed against the question.
            target = b'\x04host\xc0\x14'
            answers = [record(b'\x05other\xc0\x14', 1, bytes((192, 0, 2, 9))),
                       record(target, 1, gateway), record(owner, 5, target)]
        elif name == b'\x03bad\x04test\0':
            # Invalid compression pointer into this RR itself.
            cyclic = struct.pack('!H', 0xC000 | (12 + len(question)))
            answers = [record(cyclic, 1, gateway)]
        elif name == b'\x0aunanswered\x04test\0':
            return
        else:
            flags = 0x8183
            answers = []
        result = packet[:2] + struct.pack('!5H', flags, 1, len(answers), 0, 0)
        udp.sendto(result + question + b''.join(answers), self.client_address)


def dns_server():
    return serving(socketserver.UDPServer(('127.0.0.2', 53), Resolver))


class Stream(socketserver.BaseRequestHandler):
    def handle(self):
        data = bytearray()
        while len(data) < 98309:
            chunk = self.request.recv(98309 - len(data))
            if not chunk:
                return
            data.extend(chunk)
        self.request.sendall(bytes(x ^ 0x5A for x in data))


def guest(esp):
    command = [os.environ.get('QEMU_BIN', 'qemu-system-x86_64'), '-enable-kvm', '-cpu', 'host',
               '-machine', 'q35', '-m', '512M', '-smp', '1', '-display', 'none', '-vga', 'none',
               '-no-reboot', '-monitor', 'none', '-serial', 'stdio',
               '-drive', f'if=pflash,format=raw,readonly=on,file={os.environ["OVMF_CODE"]}',
               '-drive', f'format=raw,file=fat:rw:{esp}', '-netdev', 'user,id=u,ipv6=off',
               '-device', 'virtio-net-pci,netdev=u,disable-modern=on,disable-legacy=off,romfile=']
    with subprocess.Popen(command, stdout=subprocess.PIPE, bufsize=0) as vm, selectors.DefaultSelector() as poll:
        poll.register(vm.stdout, selectors.EVENT_READ)
        completed = 0
        deadline = time.monotonic() + 30
        try:
            while poll.select(max(0, deadline - time.monotonic())):
                line = vm.stdout.readline()
                if not line:
                    break
                text = line.decode(errors='replace').strip()
                print(text, flush=True)
                if any(bad in text for bad in ('[WEBNET] FAIL', 'KERNEL PANIC', '[BUFCAP] STRICT denied')):
                    raise RuntimeError(text)
                if text == '[WEBNET] streams complete':
                    completed += 1
                if text == '[WEBNET] factory complete':
                    if completed != 2:
                        raise RuntimeError('missing stream verification')
                    return
            raise RuntimeError('guest ended or timed out before webnet completion')
        finally:
            vm.terminate()


def run(esp):
    with dns_server(), serving(socketserver.ThreadingTCPServer(('127.0.0.1', 31966), Stream)):
        guest(esp)


if __name__ == '__main__':
    with tempfile.TemporaryDirectory() as private:
        root = Path(private)
        (root / 'resolv.conf').write_text('nameserver 127.0.0.2\n')
        subprocess.run(['unshare', '-mn', '--', 'sh', '-ec', '''
            ip link set lo up
            mount --bind resolv.conf /etc/resolv.conf
            exec "$1" -I -c 'import runpy, sys; runpy.run_path(sys.argv[1])["run"](sys.argv[2])' "$2" "$3"
        ''', 'webnet', sys.executable, str(Path(__file__).resolve()), str(Path(sys.argv[1]).resolve())],
                       cwd=root, check=True)
