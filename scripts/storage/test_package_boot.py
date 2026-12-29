#!/usr/bin/env python3
"""KVM: pull, persist, roll back and refuse signed package releases across cold boots.

1. On a build host with .NET 10 and OpenSSL, create the fixture (OUTDIR must not exist):
     python3 scripts/storage/test_package_boot.py prepare OUTDIR
   OUTDIR gets packages.raw (blank store), package.pub (raw Ed25519 key), g1/ and g2/.
   The private key only ever exists in a temporary directory that is removed.
2. Ship this checkout's scripts/, the desktop EFI and OUTDIR to VST.
3. There, inside a VM slot (needs KVM and QEMU, not .NET):
     tools/build/b run python3 scripts/storage/test_package_boot.py run BOOTX64.EFI OUTDIR
   Without b, scripts/hostfiles.sh supplies this host's OVMF. QEMU_BIN and WORKDIR
   (parent of the scratch directory) are optional.

Every boot shares one private copy of packages.raw; OUTDIR is never modified. Releases
are served from memory on 127.0.0.1, which QEMU's user network exposes as 10.0.2.2.
"""
from collections import Counter
from contextlib import contextmanager
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path
import os
import re
import shutil
import signal
import subprocess
import sys
import tempfile
import threading
import time

REPO = Path(__file__).resolve().parents[2]
TARGET = 'desktop-dev'
SPKI_PREFIX = bytes.fromhex('302a300506032b6570032100')  # DER header of an Ed25519 public key
MANIFEST = ['/manifest', '/manifest.sig']
DEMO1, DEMO2 = b'A', b'B'
SHARED = bytes((i * 31 + (i >> 8)) & 0xff for i in range(20000))
BOOT_SECONDS = 90
SETTLE_SECONDS = 3
READY = '[APP-MGR] provider ready (AppManager/1)'
# Other processes can write to the serial line first, so neither pattern anchors its start.
EVENT = re.compile(r'\[PKG-RELEASE\] ((?:applied|probe|rejected|rollback)\b[^\n]*)\n')
PANIC = re.compile(r'KERNEL PANIC|\[PANIC\]')


def check(ok, message):  # Unlike assert, survives python -O.
    if not ok:
        raise RuntimeError(message)


# ---- prepare ----------------------------------------------------------------

def prepare(out):
    out = out.resolve()
    out.mkdir(parents=True)  # Raises if it exists: never reuse or overwrite a fixture.

    def run(*args):
        return subprocess.run([str(a) for a in args], cwd=REPO, check=True)

    try:
        with tempfile.TemporaryDirectory() as temporary:
            tmp = Path(temporary)
            private, der = tmp / 'private.pem', tmp / 'public.der'
            run('openssl', 'genpkey', '-algorithm', 'ED25519', '-out', private)
            run('openssl', 'pkey', '-in', private, '-pubout', '-outform', 'DER', '-out', der)
            public = der.read_bytes()
            check(len(public) == 44 and public.startswith(SPKI_PREFIX), 'unexpected Ed25519 public key encoding')
            (out / 'package.pub').write_bytes(public[len(SPKI_PREFIX):])

            run('dotnet', 'fsi', '--define:RBO_HOST', '--define:VFS_SCOPE_HOST', '--define:HOST_TEST',
                'scripts/storage/package_disk.fsx', out / 'packages.raw')
            shared = tmp / 'shared.bin'
            shared.write_bytes(SHARED)
            for generation, content in ((1, DEMO1), (2, DEMO2)):
                # publish names the asset after the file's basename; the guest probe opens demo.bin.
                demo = tmp / f'g{generation}' / 'demo.bin'
                demo.parent.mkdir()
                demo.write_bytes(content)
                run('dotnet', 'run', '--project', 'tools/package-release', '--', 'publish',
                    out / f'g{generation}', private, TARGET, generation,
                    f'demo:{generation}:{demo}', f'shared:1:{shared}')
        load_fixture(out)
    except BaseException:
        shutil.rmtree(out, ignore_errors=True)
        raise
    print(f'Prepared {out}')


# ---- release server ---------------------------------------------------------

def load_release(root):
    """Read exactly the public release files into {URL path: body}."""
    files = {path: (root / path[1:]).read_bytes() for path in MANIFEST}
    check(len(files['/manifest.sig']) == 64, f'{root}: signature is not 64 bytes')
    for item in (root / 'objects').iterdir():
        check(re.fullmatch(r'[0-9a-f]{64}', item.name), f'{root}: unexpected object {item.name}')
        files[f'/objects/{item.name}'] = item.read_bytes()
    return files


def check_blob(blob, name, data):
    """Objects are encoded Packages blobs, not raw files; a sole asset is framed at the end."""
    framed = b''.join(len(part).to_bytes(4, 'little') + part for part in (name, data))
    check(blob.startswith(b'RBTP') and blob.endswith(framed), f'object is not a package blob holding {name.decode()}')


def load_fixture(out):
    """Return g1, g2 and the object paths (demo 1, demo 2, shared)."""
    g1, g2 = load_release(out / 'g1'), load_release(out / 'g2')
    old, new = set(g1) - set(MANIFEST), set(g2) - set(MANIFEST)
    check(len(old) == len(new) == 2 and len(old & new) == 1, 'g1 and g2 must share exactly one of two objects')
    check((out / 'package.pub').stat().st_size == 32, 'package.pub is not a raw 32-byte key')
    check((out / 'packages.raw').stat().st_size > 0, 'packages.raw is empty')
    demo1, demo2, shared = (old - new).pop(), (new - old).pop(), (old & new).pop()
    check_blob(g1[demo1], b'demo.bin', DEMO1)
    check_blob(g2[demo2], b'demo.bin', DEMO2)
    for release in (g1, g2):
        check_blob(release[shared], b'shared.bin', SHARED)
    return g1, g2, demo1, demo2, shared


class Handler(BaseHTTPRequestHandler):
    timeout = 30

    def do_GET(self):
        body = self.server.files.get(self.path)  # Memory only: no path reaches the filesystem.
        if body is None:
            self.send_error(404)
            return
        self.send_response(200)
        self.send_header('Content-Type', 'application/octet-stream')
        self.send_header('Content-Length', str(len(body)))
        self.end_headers()
        self.wfile.write(body)

    def log_request(self, code='-', size='-'):
        # Called for every response, including 404s and unsupported methods.
        self.server.requests.append((self.command, self.path, int(code)))

    def log_message(self, *args):
        pass


class ReleaseServer(ThreadingHTTPServer):
    daemon_threads = True

    def __init__(self, files):
        self.files, self.requests, self.connections = files, [], 0
        super().__init__(('127.0.0.1', 0), Handler)

    def verify_request(self, request, client_address):
        self.connections += 1
        return True


@contextmanager
def serving(files):
    with ReleaseServer(files) as server:
        thread = threading.Thread(target=server.serve_forever, kwargs={'poll_interval': .1})
        thread.start()
        try:
            yield server
        finally:
            server.shutdown()
            thread.join()


# ---- boots ------------------------------------------------------------------

def stop(proc):
    if proc.poll() is None:
        proc.terminate()
        try:
            proc.wait(timeout=5)
        except subprocess.TimeoutExpired:
            proc.kill()
            proc.wait()


def observe(proc, serial, count):
    """Wait for the provider and `count` release events, then a quiet period for extras."""
    deadline = time.monotonic() + BOOT_SECONDS
    settled = None
    while True:
        log = serial.read_bytes().decode('ascii', 'replace').replace('\r', '') if serial.exists() else ''
        if panic := PANIC.search(log):
            raise RuntimeError(panic[0])
        events = [event.rstrip() for event in EVENT.findall(log)]
        now = time.monotonic()
        if settled is None and READY in log and len(events) >= count:
            settled = now + SETTLE_SECONDS
        if settled is not None and now >= settled:
            return events
        check(proc.poll() is None, f'QEMU exited early (rc={proc.returncode})')
        check(settled is not None or now < deadline,
              f'timed out: provider ready={READY in log}, release events={events}')
        time.sleep(.1)


def boot(root, label, expected, files=None, fetched=(), key=True, rollback=False):
    """Cold boot the shared image. `files` is the served release; None means no source and no NIC."""
    print(f'== {label}', flush=True)
    serial = root / 'serial.log'
    serial.unlink(missing_ok=True)
    shutil.copyfile(os.environ['OVMF_VARS'], root / 'vars.fd')
    args = [os.getenv('QEMU_BIN', 'qemu-system-x86_64'), '-machine', 'q35,accel=kvm',
            '-cpu', 'host', '-m', '2048', '-smp', '2', '-display', 'none', '-no-reboot',
            '-drive', 'if=pflash,format=raw,readonly=on,file=' + os.environ['OVMF_CODE'],
            '-drive', 'if=pflash,format=raw,file=vars.fd', '-drive', 'format=raw,file=fat:rw:esp',
            '-drive', 'if=none,id=packages,file=packages.raw,format=raw',
            '-device', 'nvme,drive=packages,serial=PACKAGES',
            '-vga', 'none', '-device', 'virtio-gpu-pci,xres=1024,yres=768',
            '-serial', 'file:serial.log', '-monitor', 'none',
            '-fw_cfg', 'name=opt/rbt-os/desktop-home,string=1',
            '-fw_cfg', 'name=opt/fsc/package-probe,string=1']
    if key:
        args += ['-fw_cfg', 'name=opt/fsc/package-key,file=package.pub']
    if rollback:
        args += ['-fw_cfg', 'name=opt/fsc/package-rollback,string=1']

    def execute():
        proc = subprocess.Popen(args, cwd=root)
        try:
            return observe(proc, serial, len(expected))
        finally:
            stop(proc)

    try:
        if files is None:
            args += ['-nic', 'none']
            events = execute()
        else:
            with serving(files) as server:
                # Network order: IPv4 address, then TCP port.
                (root / 'source.bin').write_bytes(bytes((10, 0, 2, 2)) + server.server_port.to_bytes(2, 'big'))
                args += ['-netdev', 'user,id=net,ipv6=off', '-device', 'virtio-net-pci,netdev=net,romfile=',
                         '-fw_cfg', 'name=opt/fsc/package-source,file=source.bin']
                events = execute()
            # Exact multiset: any order, but no missing, extra or repeated request.
            requests = [('GET', path, 200) for path in fetched]
            check(Counter(server.requests) == Counter(requests),
                  f'requests were {server.requests}, expected in any order {requests}')
            check(fetched or server.connections == 0, f'{server.connections} unexpected connection(s)')
        # `rejected` and `rollback` may carry a detail suffix; the other events are exact.
        check(len(events) == len(expected) and all(
            event == want or want in ('rejected', 'rollback') and re.match(want + r'\b', event)
            for event, want in zip(events, expected)), f'release events were {events}, expected {expected}')
    except Exception as error:
        if serial.exists():
            print(serial.read_bytes()[-3000:].decode('ascii', 'replace'), file=sys.stderr)
        raise RuntimeError(f'{label}: {error}') from error
    for event in events:
        print(f'   {event}', flush=True)


def host_files():
    """Take OVMF from the environment (b run), else from hostfiles.sh, the only place naming it."""
    names = ('OVMF_CODE', 'OVMF_VARS')
    if not all(os.environ.get(name) for name in names):
        script = 'source "$1" && printf "%s\\n" "$OVMF_CODE" "$OVMF_VARS"'
        found = subprocess.run(['bash', '-c', script, 'bash', str(REPO / 'scripts/hostfiles.sh')],
                               check=True, stdout=subprocess.PIPE, text=True).stdout.splitlines()
        os.environ.update(zip(names, found, strict=True))
    for name in names:
        os.environ[name] = str(Path(os.environ[name]).resolve(strict=True))


def run(efi, out):
    g1, g2, demo1, demo2, shared = load_fixture(out)
    host_files()
    signature = g2['/manifest.sig']
    forged = {**g2, '/manifest.sig': bytes([signature[0] ^ 1]) + signature[1:]}
    v1, v2 = 'probe version=1 bytes=1 first=65 high=', 'probe version=2 bytes=1 first=66 high=2'
    applied1 = f'applied generation=1 downloaded=2 reused=0 bytes={len(g1[demo1]) + len(g1[shared])}'
    applied2 = f'applied generation=2 downloaded=1 reused=1 bytes={len(g2[demo2])}'

    with tempfile.TemporaryDirectory(dir=os.environ.get('WORKDIR')) as work:
        root = Path(work).resolve()
        esp = root / 'esp/EFI/BOOT'
        esp.mkdir(parents=True)
        shutil.copyfile(efi, esp / 'BOOTX64.EFI')
        for name in ('packages.raw', 'package.pub'):
            shutil.copyfile(out / name, root / name)

        boot(root, 'unenrolled: source without a key', [], g1, key=False)
        boot(root, 'g1: full pull', [applied1, v1 + '1'], g1, MANIFEST + [demo1, shared])
        boot(root, 'g2: bad signature', ['rejected', v1 + '1'], forged, MANIFEST)
        boot(root, 'g2: delta pull', [applied2, v2], g2, MANIFEST + [demo2])
        boot(root, 'offline: g2 persisted', [v2])
        boot(root, 'offline: local rollback', ['rollback', v1 + '2'], rollback=True)
        boot(root, 'g2: replay after rollback', ['rejected', v1 + '2'], g2, MANIFEST)
        boot(root, 'offline: rollback persisted', [v1 + '2'])
    print('PASS: enrollment, delta pull, signature and replay refusal, persistence and rollback')


def main():
    # Unwind the context managers (QEMU, scratch, private key) when the slot owner stops us.
    signal.signal(signal.SIGTERM, lambda signo, _: sys.exit(128 + signo))
    match sys.argv[1:]:
        case ['prepare', out]:
            prepare(Path(out))
        case ['run', efi, out]:
            run(Path(efi), Path(out))
        case _:
            sys.exit(f'usage: {sys.argv[0]} prepare OUTDIR | run DESKTOP_EFI OUTDIR')


if __name__ == '__main__':
    main()
