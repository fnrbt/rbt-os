"""Invoked by RBT_WORKER_TEST=1 bash user/development/build.sh OUTDIR."""
import os
from pathlib import Path
import struct
import shutil
import subprocess
import sys
from tempfile import TemporaryDirectory

package, runtimeconfig = map(Path, sys.argv[1:])


def request(command, source):
    with TemporaryDirectory() as directory:
        root = Path(directory)
        (root / 'build.req').write_bytes(bytes([command]) + source.encode('ascii'))
        result = subprocess.run([shutil.which('dotnet'), 'exec', '--runtimeconfig', runtimeconfig,
                                 package / 'app.dll', root], cwd=root, timeout=15,
                                env={**os.environ, 'PATH': '', 'DOTNET_SYSTEM_GLOBALIZATION_INVARIANT': '1'})
        data = (root / 'build.res').read_bytes()
        magic, status, n, size = struct.unpack_from('<4sIII', data)
        assert magic == b'RBC1' and result.returncode == status and len(data) == 16 + n + size
        return status, data[16:16 + n].decode('ascii'), data[16 + n:]


source = 'module Main\nlet main () = 6 * 7\n'
status, log, artifact = request(0, source)
assert status == 0 and artifact.startswith(b'RBTAOTM1'), log
status, log, artifact = request(1, source)
assert status == 0 and 'result 42' in log and not artifact, log
status, log, artifact = request(0, 'module Main\nlet main () = undefinedName\n')
assert status == 1 and 'Main.fs(2,' in log and 'FS0039' in log and not artifact, log
status, log, artifact = request(2, source)
assert status == 1 and 'Expected build' in log and not artifact, log
print('rbtc: object, native result, FCS diagnostics and invalid request passed')
