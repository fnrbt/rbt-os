#!/usr/bin/env python3
"""Linux reference: actual libwayland client, private inherited socket pairs."""
import os
import select
import socket
import struct
import subprocess
import sys

HEADER = struct.Struct('<11I')

def exact(sock, n):
    chunks = []
    while n:
        chunk = sock.recv(n)
        if not chunk:
            raise RuntimeError('transport closed')
        chunks.append(chunk)
        n -= len(chunk)
    return b''.join(chunks)

def record(sock):
    header = HEADER.unpack(exact(sock, HEADER.size))
    if header[-1] > 4 * 1024 * 1024:
        raise RuntimeError('oversized frame')
    return header, exact(sock, header[-1])

def line(pipe):
    if not select.select([pipe], [], [], 5)[0]:
        raise RuntimeError('client timeout')
    s = pipe.readline().decode().strip()
    if not s:
        raise RuntimeError('client exited')
    return s

def main():
    if len(sys.argv) != 3:
        raise SystemExit('usage: oracle.py SERVER CLIENT')
    app, compositor = socket.socketpair()
    forwarder, sink = socket.socketpair()
    sink.settimeout(5)
    server = subprocess.Popen([sys.argv[1], str(compositor.fileno()), str(forwarder.fileno())], pass_fds=(compositor.fileno(), forwarder.fileno()))
    client = subprocess.Popen([sys.argv[2], str(app.fileno())], pass_fds=(app.fileno(),), stdin=subprocess.PIPE, stdout=subprocess.PIPE)
    compositor.close(); forwarder.close(); app.close()
    def step(cmd):
        client.stdin.write((cmd + '\n').encode()); client.stdin.flush()
        return line(client.stdout)
    def event(kind, ident):
        h, pixels = record(sink)
        assert h[:2] == (kind, ident), (h, kind, ident)
        return h, pixels
    try:
        event(1, 1); event(1, 2)
        h, p = event(2, 1); assert h[2:5] == (3, 2, 12) and p == struct.pack('<I', 0xff112233) * 6
        h, p = event(2, 2); assert h[2:5] == (2, 2, 8) and p == struct.pack('<I', 0xff445566) * 4
        assert line(client.stdout) == 'ready'
        client.stdin.write(b'resize\n'); client.stdin.flush()
        h, p = event(2, 1); assert h[2:5] == (4, 3, 16) and p == struct.pack('<I', 0xff778899) * 12
        assert line(client.stdout) == 'ok 0 0 0 0'
        client.stdin.write(b'damage\n'); client.stdin.flush()
        h, p = event(2, 2); assert h[6:10] == (1, 0, 1, 1) and p == struct.pack('<4I', 0xff445566, 0xffabcdef, 0xff445566, 0xff445566)
        assert line(client.stdout) == 'ok 0 0 0 0'
        sink.sendall(struct.pack('<I', 1)); event(4, 1)
        assert step('sync') == 'ok 1 0 0 0'
        sink.sendall(struct.pack('<I', 2)); event(4, 2)
        assert step('sync') == 'ok 1 1 1 0'
        client.stdin.write(b'destroy0\n'); client.stdin.flush(); event(3, 1); assert line(client.stdout) == 'ok 1 1 1 0'
        client.stdin.write(b'damage\n'); client.stdin.flush(); h, p = event(2, 2); assert h[6:10] == (1, 0, 1, 1) and len(p) == 16; assert line(client.stdout) == 'ok 1 1 1 0'
        client.stdin.write(b'destroy1\n'); client.stdin.flush(); event(4, 0); event(3, 2); assert line(client.stdout) == 'ok 1 1 1 0'
        client.stdin.close(); assert client.wait(timeout=5) == 0
        sink.close(); assert server.wait(timeout=5) == 0
        print('PASS: private Wayland surfaces, shm, resize, damage, focus and independent lifetime')
    finally:
        sink.close()
        for proc in (client, server):
            if proc.poll() is None:
                proc.kill()
            proc.wait()

if __name__ == '__main__':
    main()
