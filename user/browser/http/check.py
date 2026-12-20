#!/usr/bin/env python3
"""Exercise the high-address freestanding client over real loopback TCP and TLS."""
import gzip
import os
from pathlib import Path
import random
import select
import socket
import socketserver
import ssl
import struct
import subprocess
import tempfile
import threading
import time
import zlib

HERE = Path(__file__).resolve().parent
NAVIGATE, EMBED, CORS = 1, 2, 3
BAD_URL, DENIED, PROTOCOL, TOO_LARGE, CANCELLED, ENCODING = -1, -2, -5, -6, -7, -9


class TlsProxy(socketserver.ThreadingTCPServer):
    allow_reuse_address = True
    daemon_threads = True

    def __init__(self, cafile):
        self.ctx = ssl.create_default_context(cafile=cafile)
        super().__init__(('127.0.0.1', 0), TlsProxyHandler)
        self.port = self.server_address[1]
        threading.Thread(target=self.serve_forever, args=(0.05,), daemon=True).start()

    def __exit__(self, *exc):
        self.shutdown()
        super().__exit__(*exc)


class TlsProxyHandler(socketserver.BaseRequestHandler):
    def handle(self):
        cli = self.request
        cli.settimeout(5)
        try:
            hdr = cli.recv(3)
            if len(hdr) < 3:
                return
            port, hlen = struct.unpack('>HB', hdr)
            host = b''
            while len(host) < hlen:
                chunk = cli.recv(hlen - len(host))
                if not chunk:
                    return
                host += chunk
            try:
                raw = socket.create_connection(('127.0.0.1', port), timeout=5)
                tls = self.server.ctx.wrap_socket(raw, server_hostname=host.decode('ascii'))
            except Exception:
                cli.sendall(b'\x00')
                return
            cli.sendall(b'\x01')
            tls.setblocking(False)
            cli_closed = False
            with tls:
                while True:
                    rlist = [tls] if cli_closed else [cli, tls]
                    ready, _, _ = select.select(rlist, [], [], 5)
                    if not ready:
                        break
                    if cli in ready:
                        data = cli.recv(4096)
                        if not data:
                            cli_closed = True
                            tls.setblocking(True)
                            tls.settimeout(5)
                            try:
                                tls.unwrap()
                            except Exception:
                                pass
                            break
                        tls.setblocking(True)
                        tls.settimeout(5)
                        tls.sendall(data)
                        tls.setblocking(False)
                    if tls in ready:
                        try:
                            data = tls.recv(4096)
                        except ssl.SSLWantReadError:
                            continue
                        if not data:
                            break
                        cli.sendall(data)
        except Exception as e:
            print('TlsProxyHandler error:', repr(e), flush=True)
        finally:
            cli.close()


def make_certs():
    def openssl(*args):
        subprocess.run(['openssl', *args], check=True, stderr=subprocess.PIPE)

    key = ['-newkey', 'ec', '-pkeyopt', 'ec_paramgen_curve:P-256', '-nodes']
    openssl('req', '-x509', *key, '-keyout', 'root.key', '-out', 'root.pem', '-subj', '/CN=TestCA',
            '-addext', 'basicConstraints=critical,CA:TRUE',
            '-addext', 'keyUsage=critical,keyCertSign',
            '-addext', 'subjectKeyIdentifier=hash', '-days', '2')
    openssl('req', '-new', *key, '-keyout', 'leaf.key', '-out', 'req.pem', '-subj', '/CN=a.test')
    Path('extensions').write_text(
        'subjectAltName=DNS:a.test\nbasicConstraints=critical,CA:FALSE\n'
        'keyUsage=critical,digitalSignature\nextendedKeyUsage=serverAuth\n'
        'authorityKeyIdentifier=keyid\n')
    openssl('x509', '-req', '-in', 'req.pem', '-CA', 'root.pem', '-CAkey', 'root.key',
            '-CAcreateserial', '-extfile', 'extensions', '-days', '2', '-out', 'leaf.pem')


def build(tls_port):
    subprocess.run(['gcc', '-std=gnu11', '-O2', '-ffreestanding', '-fno-stack-protector', '-fno-pie',
                    '-no-pie', '-nostdlib', '-static', '-mcmodel=large', '-Wall', '-Wextra', '-Werror',
                    f'-DTLS_SHIM_PORT={tls_port}',
                    '-Wl,-Ttext-segment=0x8000100000,--build-id=none', HERE / 'http.c', HERE / 'probe.c',
                    '-o', 'probe'], check=True)


class Server(socketserver.TCPServer):
    def __init__(self, secure=False):
        super().__init__(('127.0.0.1', 0), Handler)
        self.replies = []
        self.requests = []
        self.failures = []
        self.context = None
        if secure:
            self.context = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
            self.context.load_cert_chain('leaf.pem', 'leaf.key')
        self.url = ('https' if secure else 'http') + '://a.test:' + str(self.server_address[1])
        threading.Thread(target=self.serve_forever, args=(0.05,), daemon=True).start()

    def __exit__(self, *exc):
        self.shutdown()
        super().__exit__(*exc)
        assert not self.failures, self.failures
        if not exc[0]:
            assert not self.replies, 'expected another HTTP request'

    def reply(self, body=b'', fields='', status=200, framed=True):
        if framed:
            fields += f'Content-Length: {len(body)}\r\n'
        self.replies.append(f'HTTP/1.1 {status} Response\r\n{fields}\r\n'.encode() + body)


class Handler(socketserver.BaseRequestHandler):
    def handle(self):
        conn = self.request
        conn.settimeout(3)
        try:
            if self.server.context:
                conn = self.server.context.wrap_socket(conn, server_side=True, suppress_ragged_eofs=False)
            data = b''
            while not data.endswith(b'\r\n\r\n'):
                chunk = conn.recv(1024)
                assert chunk, 'incomplete request'
                data += chunk
            self.server.requests.append(data.decode('ascii'))
            conn.sendall(self.server.replies.pop(0))
            if self.server.context:
                # The client sends close_notify after consuming Content-Length.
                # Keep the TCP peer alive until the entire alert arrives.
                assert conn.recv(1) == b''
        except Exception as error:
            self.server.failures.append(error)
        finally:
            conn.close()


def check(probe, plain, secure):
    def call(text, origin='', flags=NAVIGATE, *, op=0, limit=524288, error=0, status=200,
             final=None, mime=None, length=None):
        raw = text.encode() if isinstance(text, str) else text
        other = origin.encode()
        probe.stdin.write(struct.pack('<5I', op, flags, limit, len(raw), len(other)) + raw + other)
        probe.stdin.flush()
        fmt = '<iiI4096s128sq'
        packet = probe.stdout.read(struct.calcsize(fmt))
        assert len(packet) == struct.calcsize(fmt), ('probe exited', probe.wait(timeout=3))
        err, code, size, url, kind, n = struct.unpack(fmt, packet)
        body = probe.stdout.read(size)
        assert err == error, (op, raw[:100], err, error)
        if error:
            assert not size
            return
        if op < 3:
            assert code == status, code
        if op == 9:
            return code, body
        if final:
            assert url.split(b'\0', 1)[0].decode() == final, url[:100]
        if mime:
            assert kind.split(b'\0', 1)[0].decode() == mime
        if length is not None:
            assert n == length
        return body

    a, tls = plain.url, secure.url
    b = a.replace('a.test', 'b.test')
    base = 'https://ExAmPle.org:443/a/b/?x#hash'
    for ref, path in [('..', '/a/'), ('%2e%2E/d//e', '/a/d//e'), ('#x', '/a/b/?x#x'),
                      ('?q', '/a/b/?q'), ('/x y', '/x%20y'), ('é', '/a/b/%C3%A9')]:
        call(ref, base, op=3, final='https://example.org' + path)
    call('//Other.org:8443', base, op=3, final='https://other.org:8443/')
    for url in ['file:///tmp/a', 'http://x@y/', 'http://0177.0.0.1/', 'http://host:65536/',
                'http://host\\other/', 'http://host/x\r\nBad: a', 'http://127.1/']:
        call(url, base, op=3, error=BAD_URL)
    print('URL resolution and invalid authorities passed')

    binary = bytes(range(256))*731 + b'\0\xff'
    rng = random.Random(123)
    for data in [b'', binary, b'hello', rng.randbytes(80000), rng.randbytes(1024)*100]:
        for level in [0, 1, 9]:
            encoded = zlib.compress(data, level)
            assert call(encoded, op=6, limit=len(data)) == data
            call(encoded[:-1], op=6, error=ENCODING)
            call(encoded + b'junk', op=6, error=ENCODING)
            if data:
                call(encoded, op=6, limit=len(data)-1, error=TOO_LARGE)
    print('WOFF/zlib fixed, dynamic, stored blocks and size bounds passed')

    plain.reply(fields='Location: ../asset?q=1\r\nSet-Cookie: id=abc; HttpOnly; Path=/\r\n', status=302)
    plain.reply(binary, 'Content-Type: image/png\r\n')
    assert call(a+'/dir/go#p', final=a+'/asset?q=1#p', mime='image/png', length=len(binary)) == binary
    assert plain.requests[-1].startswith('GET /asset?q=1 HTTP/1.1\r\nHost: '+a[7:]+'\r\n')
    assert 'Cookie: id=abc\r\n' in plain.requests[-1]
    assert call(a, op=5) == b''
    call(a, 'id=changed; Path=/', op=4)
    call(a, 'secure=bad; Secure', op=4)
    call(a, 'cross=bad; Domain=b.test', op=4)
    call(a+'/dir/doc', 'p=1', op=4)
    assert call(a+'/dir/sub', op=5) == b'p=1'
    assert call(a+'/directory', op=5) == b''
    call(a+'/dir/doc', 'p=gone; Max-Age=0', op=4)
    assert call(a+'/dir/sub', op=5) == b''
    call(b+'/direct', a, 0, error=DENIED)
    plain.reply(fields='Location: '+b+'/x\r\n', status=307)
    call(a+'/same', a, 0, error=DENIED)
    assert 'Cookie: id=abc\r\n' in plain.requests[-1]
    plain.reply(fields='Location: '+b+'/x\r\n', status=301)
    plain.reply(b'asset', 'Set-Cookie: leaked=1\r\nCache-Control: max-age=60\r\n')
    assert call(a+'/go', a, EMBED) == b'asset'
    assert 'Cookie:' not in plain.requests[-1] and call(b, op=5) == b''
    plain.reply(b'not readable')
    call(b+'/x', a, CORS, error=DENIED)
    plain.reply(b'cors', 'Access-Control-Allow-Origin: '+a+'\r\n')
    assert call(b+'/x', a, CORS) == b'cors'
    assert 'Origin: '+a+'\r\n' in plain.requests[-1]
    plain.reply(b'private', 'Cross-Origin-Resource-Policy: same-origin\r\n')
    call(b+'/private', a, EMBED, error=DENIED)
    secure.reply(b'secure', 'Set-Cookie: __Host-token=x; Secure; Path=/\r\n')
    assert call(tls+'/ok') == b'secure'
    assert call(tls, op=5) == b'__Host-token=x'
    secure.reply(fields='Location: '+a+'/downgrade\r\n', status=308)
    call(tls+'/secure', error=DENIED)
    call(a+'/mixed', tls, EMBED, error=DENIED)
    print('Verified TLS, redirects, cookies, CORS and origin isolation passed')

    call('', op=7)
    plain.reply(b'v1', 'Cache-Control: max-age=600\r\n')
    assert call(a+'/cached#one') == call(a+'/cached#two') == b'v1'
    plain.reply(b'v2', 'Cache-Control: no-cache\r\nETag: "tag"\r\n')
    plain.reply(fields='Cache-Control: max-age=60\r\n', status=304, framed=False)
    assert call(a+'/validate') == call(a+'/validate') == b'v2'
    assert 'If-None-Match: "tag"\r\n' in plain.requests[-1]
    assert call(a+'/validate') == b'v2'
    for value in (b'one', b'two'):
        plain.reply(value, 'Cache-Control: no-store, max-age=60\r\n')
        assert call(a+'/sensitive') == value
    print('Private cache freshness, validators and no-store passed')

    coding = 'Content-Encoding: gzip\r\nContent-Type: video/webm\r\n'
    encoded = gzip.compress(binary[:1000])+gzip.compress(binary[1000:])
    chunks = b''.join(b'%x;ext=1\r\n'%len(p)+p+b'\r\n' for p in (encoded[:3],encoded[3:13],encoded[13:]))
    plain.reply(chunks+b'0\r\nX-Trailer: ok\r\n\r\n', coding+'Transfer-Encoding: chunked\r\n', framed=False)
    assert call(a+'/movie', op=1, length=-1, mime='video/webm') == binary
    plain.reply(zlib.compress(binary), 'Content-Encoding: deflate\r\n')
    assert call(a+'/style.css') == binary
    plain.reply(encoded[:-8]+bytes(8), coding)
    call(a+'/checksum', error=ENCODING)
    plain.reply(encoded, coding)
    call(a+'/limit', limit=100, error=TOO_LARGE)
    plain.reply(binary, 'Content-Type: video/webm\r\n')
    call(a+'/cancel', op=2, error=CANCELLED)
    plain.replies.append(b'HTTP/1.1 103 Early Hints\r\n\r\nHTTP/1.1 404 Not Found\r\n\r\nhello')
    assert call(a+'/missing', status=404) == b'hello'
    for message in [b'Content-Length: 10\r\n\r\nshort', b'Content-Length: 1\r\nContent-Length: 2\r\n\r\nxx',
                    b'Transfer-Encoding: chunked\r\nContent-Length: 0\r\n\r\n',
                    b'Transfer-Encoding: chunked\r\n\r\n2\r\nx\r\n', b'X-Test: x\n\n']:
        plain.replies.append(b'HTTP/1.1 200 OK\r\n'+message)
        call(a+'/malformed', error=PROTOCOL)
    print('Binary streaming, chunking, compression, cancellation and malformed framing passed')

    # Force a suspension inside the inflater's output callback, not only
    # between records. A separate TLS connection must remain usable while
    # the first one's parser, TLS records and gzip history are suspended.
    with Server(True) as second:
        secure.reply(gzip.compress(binary), coding)
        second.reply(gzip.compress(binary[::-1]), coding)
        call(tls+'/progressive', tls, 0, op=8)
        deadline = time.monotonic() + 4
        received = bytearray()
        while True:
            assert time.monotonic() < deadline, 'stalled progressive TLS'
            pending, chunk = call('', flags=0, op=9, limit=7001)
            if not received and chunk:
                assert pending
                assert call(second.url+'/foreground') == binary[::-1]
            received.extend(chunk)
            if not pending:
                break
        assert received == binary
    print('Interleaved TLS, independent deflate history and transfer resumption passed')


if __name__ == '__main__':
    with tempfile.TemporaryDirectory() as tmp:
        os.chdir(tmp)
        make_certs()
        with TlsProxy('root.pem') as proxy:
            build(proxy.port)
            with Server() as plain, Server(True) as secure, subprocess.Popen(
                    ['./probe'], stdin=subprocess.PIPE, stdout=subprocess.PIPE) as probe:
                check(probe, plain, secure)
                probe.stdin.close()
                assert probe.wait(timeout=3) == 0
