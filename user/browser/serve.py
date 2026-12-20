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
        # OVMF also prints its console on COM2. Accept a greeting only at
        # the start of a line after FIFO reset, not inside an ANSI CSI.
        greetings = {b'?': (), b'\x80': ('left',), b'\x81': ('right',)}
        conn.settimeout(45)
        start = True
        for _ in range(65536):
            ch = conn.recv(1)
            if not ch:
                raise EOFError('disconnected before guest greeting')
            if start and ch in greetings:
                break
            start = ch == b'\n'
        else:
            raise RuntimeError('missing guest greeting')
        conn.settimeout(None)
        subprocess.run([Path(__file__).with_name('frames.sh').resolve(), *greetings[ch]],
                       stdin=conn, stdout=conn, check=True, timeout=90)


if __name__ == '__main__':
    serve(Path(sys.argv[1]))
