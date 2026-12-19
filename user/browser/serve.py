#!/usr/bin/env python3
"""Serve one browser VM on a private Unix socket attached to guest COM2."""
from pathlib import Path
import socket
import subprocess
import sys


def serve(path):
    with socket.socket(socket.AF_UNIX) as listener:
        listener.bind(str(path))
        try:
            listener.listen(1)
            listener.settimeout(90)
            print(f'Listening on {path}', flush=True)
            conn, _ = listener.accept()
        finally:
            path.unlink()
    with conn:
        # OVMF also prints its console on COM2. Wait for the guest's '?'
        # at the start of a line after it resets the FIFO, not an ANSI CSI.
        conn.settimeout(45)
        start = True
        for _ in range(65536):
            ch = conn.recv(1)
            if not ch:
                raise EOFError('disconnected before guest greeting')
            if start and ch == b'?':
                break
            start = ch == b'\n'
        else:
            raise RuntimeError('missing guest greeting')
        conn.settimeout(None)
        subprocess.run([Path(__file__).with_name('frames.sh').resolve()],
                       stdin=conn, stdout=conn, check=True, timeout=90)


if __name__ == '__main__':
    serve(Path(sys.argv[1]))
