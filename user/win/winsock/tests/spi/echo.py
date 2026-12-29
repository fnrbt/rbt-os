#!/usr/bin/env python3
"""The host peer of tcpguest.exe: echo.py GRANT_FILE [--deadline SECONDS]

Listens on 127.0.0.1:38971 only, which a guest on QEMU's user network reaches as
10.0.2.2:38971. Writes the grant for that endpoint to GRANT_FILE, a new file, and then
prints "ready". Boot the guest after that with
    -fw_cfg name=opt/fsc/engine-tcp,file=GRANT_FILE
Serves one connection: it must carry exactly the bytes of guest.c, which are echoed,
and then end. The listener and GRANT_FILE are gone when this exits.

Exit status: 0 if the guest did all that before the deadline, or 1.
"""

import argparse
from pathlib import Path
import signal
import socket
import sys
import time

PORT = 38971
GRANT = bytes([10, 0, 2, 2]) + PORT.to_bytes(2, 'big')
EXPECTED = bytes((i * 31 + (i >> 8) * 7 + 5) & 0xff for i in range(5000))  # As in guest.c.


class Failure(Exception):
    pass


def serve(listener, until):
    def wait(sock):
        left = until - time.monotonic()
        if left <= 0:
            raise TimeoutError
        sock.settimeout(left)
        return sock

    done = 0
    try:
        peer, _ = wait(listener).accept()
        with peer:
            while data := wait(peer).recv(4096):
                if data != EXPECTED[done:done + len(data)]:
                    raise Failure(f'wrong or extra data in the {len(data)} bytes at offset {done}')
                wait(peer).sendall(data)
                done += len(data)
    except TimeoutError:
        raise Failure(f'deadline passed after {done} of {len(EXPECTED)} bytes') from None
    except OSError as error:
        raise Failure(f'connection failed after {done} of {len(EXPECTED)} bytes: {error}') from None
    if done != len(EXPECTED):
        raise Failure(f'the stream ended after {done} of {len(EXPECTED)} bytes')


def run(grant, seconds, ready, port=PORT):
    """Calls ready with the port once a guest may start. Only the test passes another port."""
    until = time.monotonic() + seconds
    with socket.socket(socket.AF_INET, socket.SOCK_STREAM) as listener:
        listener.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
        listener.bind(('127.0.0.1', port))
        listener.listen(1)
        with open(grant, 'xb') as file:  # Never replace a file.
            try:
                file.write(GRANT)
                file.flush()
                ready(listener.getsockname()[1])
                serve(listener, until)
            finally:
                Path(grant).unlink(missing_ok=True)


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument('grant', metavar='GRANT_FILE')
    parser.add_argument('--deadline', type=float, default=120, metavar='SECONDS', help='1 to 600, by default 120')
    options = parser.parse_args()
    if not 1 <= options.deadline <= 600:
        parser.error('the deadline must be from 1 to 600 seconds')
    signal.signal(signal.SIGTERM, lambda *_: sys.exit(1))  # Unwinds, and so cleans up.
    try:
        run(options.grant, options.deadline, lambda port: print('ready', flush=True))
    except (Failure, OSError) as error:
        sys.exit(f'echo.py: {error}')
    except KeyboardInterrupt:
        sys.exit(1)
    print(f'echo.py: passed, {len(EXPECTED)} bytes')


if __name__ == '__main__':
    main()
