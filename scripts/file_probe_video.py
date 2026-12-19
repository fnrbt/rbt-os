"""Run two ordinary PE file clients without opening compositor surfaces."""
from contextlib import ExitStack
import os
from pathlib import Path
import subprocess
import sys
import time

sys.path.insert(0, str(Path(__file__).resolve().parent))
from win_exec_check import Proof, qmp, qmp_session, stop_process


def main():
    work, seconds, _, *command = sys.argv[1:]
    os.chdir(work)
    deadline = time.monotonic() + int(seconds)
    socket = Path('qmp.sock')
    socket.unlink(missing_ok=True)
    with ExitStack() as stack:
        stack.callback(socket.unlink, missing_ok=True)
        out = stack.enter_context(open('qemu.out', 'wb'))
        serial = stack.enter_context(open('serial.log', 'w+b'))
        epoch = time.time_ns() // 1_000_000
        proc = subprocess.Popen([*command, '-fw_cfg', f'name=opt/fsc/win-epoch,string={epoch}'],
                                stdout=out, stderr=subprocess.STDOUT)
        stack.callback(stop_process, proc)
        stream = qmp_session(proc, stack, deadline)
        proof = Proof(proc, stream, serial, deadline)

        def completed():
            for client in (1, 2):
                line = f'[WIN-APP] client={client} '.encode()
                if line + b'failed' in proof.log:
                    raise RuntimeError(f'file client {client} failed')
                if line + b'exited PASS' not in proof.log:
                    return None
            return True

        proof.until('both file clients to exit successfully', completed)
        qmp(stream, 'quit')
        if proc.wait(timeout=5) != 0:
            raise RuntimeError('QEMU shutdown failed')
    print('PASS: two private PE file grants, sparse writes, reopen, EOF, negative seek')


if __name__ == '__main__':
    main()
