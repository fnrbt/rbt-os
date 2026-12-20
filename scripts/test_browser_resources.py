#!/usr/bin/env python3
"""Exercise live guest resource queries using the generated --live build directory."""
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path
from struct import pack
import subprocess
import sys
import tempfile
import threading
import zlib


class Page(BaseHTTPRequestHandler):
    def do_GET(self):
        self.server.requests.append((self.path, self.headers.get('Cookie')))
        if self.path == '/movie':
            self.send_response(200)
            self.send_header('Transfer-Encoding', 'chunked')
            self.end_headers()
            assert self.server.start.wait(4)
            # The first grant must be possible even below one loan page.
            self.wfile.write(b'13\r\n' + bytes(range(19)) + b'\r\n')
            assert self.server.finish.wait(4)
            tail = bytes(range(19, 256)) + bytes(range(256))*512 + bytes(range(5))
            self.wfile.write(b'%x\r\n' % len(tail) + tail + b'\r\n0\r\n\r\n')
            return
        if self.path == '/stall':
            self.connection.settimeout(3)
            assert self.connection.recv(1) == b''
            self.server.closed.release()
            return
        if self.path == '/start':
            self.server.start.set()
        if self.path == '/finish':
            self.server.finish.set()
        status, body, mime = {
            '/first': (302, b'', 'text/plain'),
            '/styles/a.css': (200, b'a{}', 'text/css'),
            '/other.css': (200, b'b{}', 'text/css'),
            '/app.js': (200, '/*é*/'.encode(), 'text/javascript'),
            '/start': (200, b'ok', 'text/css'),
            '/finish': (200, b'done', 'text/css'),
        }.get(self.path, (404, b'not found', 'text/plain'))
        self.send_response(status)
        self.send_header('Content-Length', str(len(body)))
        self.send_header('Content-Type', mime)
        if self.path == '/first':
            self.send_header('Location', '/styles/a.css')
            self.send_header('Set-Cookie', 'private=only; HttpOnly; Path=/')
        if self.path == '/app.js':
            self.send_header('Set-Cookie', 'loaded=yes; Path=/')
        self.end_headers()
        self.wfile.write(body)


def woff():
    # Compressed head and literal maxp exercise both table paths and padding.
    head = pack('>4I', 0x10000, 0, 0, 0x5f0f3cf5).ljust(54, b'\0')
    data = zlib.compress(head)
    padded = data.ljust((len(data) + 3) & ~3, b'\0')
    second = 84 + len(padded)
    return (pack('>4sIIHHI', b'wOFF', 0x10000, second + 8, 2, 0, 108).ljust(44, b'\0')
            + pack('>4s4I', b'head', 84, len(data), len(head), 0x5f103cf5)
            + pack('>4s4I', b'maxp', second, 6, 6, 0x7b5000)
            + padded + pack('>IHH', 0x5000, 123, 0))


def main(build):
    here = Path(__file__).resolve().parent
    with tempfile.TemporaryDirectory() as temp:
        binary = Path(temp) / 'resources'
        font = Path(temp) / 'tables.woff'
        font.write_bytes(woff())
        subprocess.run(['gcc', '-std=gnu11', '-O2', '-DRBT_LIVE', '-I', build, '-no-pie',
                        '-ffunction-sections', '-fdata-sections', '-Wl,--gc-sections',
                        '-Wall', '-Wextra', '-Werror', here / 'test_browser_resources.c',
                        here.parent / 'user/browser/http/http.c', build / 'tls.a',
                        '-o', binary], check=True)
        with ThreadingHTTPServer(('127.0.0.1', 0), Page) as server:
            server.requests = []
            server.start = threading.Event()
            server.finish = threading.Event()
            server.closed = threading.Semaphore(0)
            thread = threading.Thread(target=server.serve_forever, args=(0.05,))
            thread.start()
            try:
                subprocess.run([binary, f'http://127.0.0.1:{server.server_port}/index', font],
                               check=True, timeout=7)
                assert server.closed.acquire(timeout=1) and server.closed.acquire(timeout=1)
            finally:
                server.shutdown()
                thread.join()
            assert server.requests[:5] == [('/first', 'visible=one')] + [
                (path, 'visible=one; private=only')
                for path in ('/styles/a.css', '/missing', '/other.css', '/app.js')
            ], server.requests
            assert sorted(path for path, _ in server.requests[5:]) == [
                '/finish', '/movie', '/stall', '/stall', '/start'
            ]
    print('PASS: live VM resources, redirects, cookies, WOFF, progressive loading and cancellation')


if __name__ == '__main__':
    main(Path(sys.argv[1]))
