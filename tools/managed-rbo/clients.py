"""Drive independent native Dinah clients on one file-backed executable."""
from contextlib import contextmanager
from pathlib import Path
import signal
import subprocess
import sys


@contextmanager
def client(image):
    # Keep the package stream open between units. All drawing calls are
    # synchronous inside this process; the parent sees only the test results.
    with subprocess.Popen([image], stdin=subprocess.PIPE, stdout=subprocess.PIPE) as proc:
        try:
            yield proc
        finally:
            if proc.poll() is None:
                proc.kill()


def submit(proc, unit):
    proc.stdin.write(unit)
    proc.stdin.flush()
    result = proc.stdout.readline()
    if result.startswith(b'[SCENE]'):
        print(result.decode().rstrip())
        result = proc.stdout.readline()
    return int(result)


def exercise(folder):
    image = folder / 'dinah.elf'
    scene = (folder / 'counters.dnu').read_bytes()
    live = (folder / 'live.dnu').read_bytes()
    with client(image) as survivor:
        empty = submit(survivor, live)
        with client(image) as victim:
            if submit(victim, scene) != 0 or submit(survivor, scene) != 0:
                raise RuntimeError('scene exercise failed')
            retained = submit(survivor, live)
            if retained <= empty or submit(victim, live) != retained:
                raise RuntimeError('unexpected retained drawing footprint')
            victim.kill()
            if victim.wait() != -signal.SIGKILL:
                raise RuntimeError('client did not die under load')
        with client(image) as restarted:
            if submit(restarted, live) != empty or submit(survivor, live) != retained:
                raise RuntimeError('restart inherited or damaged another heap')
    print(f'PASS client death: live bytes fresh={empty} survivor={retained} restart={empty}')


if __name__ == '__main__':
    exercise(Path(sys.argv[1]))
