#!/usr/bin/env python3
"""Exercise the freestanding archive and real TLS over Linux loopback TCP."""
import os
from pathlib import Path
import socket
import ssl
import subprocess
import tempfile

HERE = Path(__file__).resolve().parent
HOST = 'www.example.test'
REQUEST = b'GET / HTTP/1.1\r\nHost: www.example.test\r\nConnection: close\r\n\r\n'
RESPONSE = b'HTTP/1.1 200 OK\r\nConnection: close\r\n\r\n' + bytes(range(256)) * 80


def issue(name, parent=None, *, ca=False, dns=HOST, expired=False):
    # Keep a matching subject CN even for the wrong SAN case.
    subject = name if ca else HOST
    extensions = ('basicConstraints=critical,CA:TRUE\nkeyUsage=critical,keyCertSign' if ca else
                  f'basicConstraints=critical,CA:FALSE\nextendedKeyUsage=serverAuth\nsubjectAltName=DNS:{dns}')
    Path('extensions').write_text(extensions + '\n')
    subprocess.run(['openssl', 'req', '-new', '-newkey', 'ec', '-pkeyopt', 'ec_paramgen_curve:P-256',
                    '-nodes', '-keyout', name + '.key', '-out', 'req.pem', '-subj', '/CN=' + subject],
                   check=True, stderr=subprocess.PIPE)
    issuer = (['-CA', parent + '.pem', '-CAkey', parent + '.key', '-CAcreateserial'] if parent else
              ['-signkey', name + '.key'])
    validity = (['-not_before', '200101000000Z', '-not_after', '200102000000Z'] if expired else
                ['-days', '2'])
    subprocess.run(['openssl', 'x509', '-req', '-in', 'req.pem', '-extfile', 'extensions',
                    *validity, '-out', name + '.pem', *issuer], check=True)


def check(leaf, expected, *, intermediate=True, truncate=False):
    cert = Path(leaf + '.pem').read_bytes()
    if intermediate:
        cert += Path('intermediate.pem').read_bytes()
    Path('chain.pem').write_bytes(cert)
    context = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
    context.load_cert_chain('chain.pem', leaf + '.key')
    sni = []
    context.sni_callback = lambda sock, name, ctx: sni.append(name)
    with socket.socket() as listener:
        listener.bind(('127.0.0.1', 0))
        listener.listen()
        with socket.create_connection(listener.getsockname()) as client:
            server, _ = listener.accept()
            server.settimeout(5)
            with tempfile.TemporaryFile() as body, subprocess.Popen(['./probe'], stdin=client, stdout=body) as child:
                client.close()
                with server:
                    try:
                        with context.wrap_socket(server, server_side=True) as conn:
                            request = b''
                            while len(request) < len(REQUEST):
                                chunk = conn.recv(1024)
                                assert chunk, 'missing request'
                                request += chunk
                            assert request == REQUEST, request
                            conn.sendall(RESPONSE)
                            if not truncate:
                                conn.unwrap().close()  # authenticated EOF
                    except (ssl.SSLEOFError, ConnectionResetError, BrokenPipeError):
                        if not expected or truncate:
                            raise
                child.wait(timeout=5)
                body.seek(0)
                output = body.read()
    assert sni == [HOST], sni
    assert child.returncode == expected, (leaf, expected, child.returncode)
    assert output == (RESPONSE if not expected or truncate else b''), (leaf, len(output))
    print(f'{leaf}: intermediate={intermediate} truncate={truncate} status={expected}')


with tempfile.TemporaryDirectory() as tmp:
    os.chdir(tmp)
    issue('root', ca=True)
    issue('intermediate', 'root', ca=True)
    issue('valid', 'intermediate')
    issue('wrong-name', 'intermediate', dns='other.example.test')
    issue('expired', 'intermediate', expired=True)
    issue('other-root', ca=True)
    issue('untrusted', 'other-root')
    subprocess.run([HERE / 'build.sh', 'tls.a', 'root.pem'], check=True)
    subprocess.run(['gcc', '-std=gnu11', '-O2', '-ffreestanding', '-fno-stack-protector', '-fno-pie',
                    '-no-pie', '-nostdlib', '-static', '-mcmodel=large', '-Wall', '-Wextra', '-Werror',
                    '-Wl,-Ttext-segment=0x8000100000,--build-id=none', HERE / 'probe.c', 'tls.a',
                    '-o', 'probe'], check=True)
    check('valid', 0)
    check('valid', 91, truncate=True)
    # BearSSL X.509 errors: bad server name, expired, and not trusted.
    check('wrong-name', 56)
    check('expired', 54)
    check('untrusted', 62, intermediate=False)
    check('valid', 62, intermediate=False)
