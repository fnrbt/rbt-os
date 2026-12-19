#!/usr/bin/env bash
# Usage: bash harness/hv/desktop_disk_initrd.sh OUT.cpio.gz
set -euo pipefail
[[ $# == 1 ]] || { echo "usage: $0 OUT.cpio.gz" >&2; exit 2; }
ROOT=$(cd "$(dirname "$0")/../.." && pwd)
source "$ROOT/scripts/hostfiles.sh"
_hf BUSYBOX /usr/bin/busybox
file -Lb "$BUSYBOX" | grep -q 'statically linked' || {
    echo "desktop disk initrd requires static BusyBox: $BUSYBOX" >&2
    exit 1
}

# Emit newc directly to include /dev/console without a privileged mknod.
python3 -I - "$1" "$BUSYBOX" "$ROOT/harness/hv/desktop_disk_init.sh" <<'PY'
import gzip
import stat
import sys
from pathlib import Path

with gzip.GzipFile(sys.argv[1], "wb", mtime=0) as archive:
    ino = 0

    def record(name, mode, data=b"", major=0, minor=0):
        global ino
        ino += 1
        name = name.encode() + b"\0"
        fields = (ino, mode, 0, 0, 2 if stat.S_ISDIR(mode) else 1,
                  0, len(data), 0, 0, major, minor, len(name), 0)
        archive.write(b"070701" + "".join(f"{v:08X}" for v in fields).encode())
        archive.write(name + b"\0" * (-(110 + len(name)) % 4))
        archive.write(data)
        archive.write(b"\0" * (-len(data) % 4))

    for d in ("bin", "dev", "proc", "sys", "newroot"):
        record(d, stat.S_IFDIR | 0o755)
    record("dev/console", stat.S_IFCHR | 0o600, major=5, minor=1)
    record("bin/busybox", stat.S_IFREG | 0o755, Path(sys.argv[2]).read_bytes())
    record("init", stat.S_IFREG | 0o755, Path(sys.argv[3]).read_bytes())
    record("TRAILER!!!", 0)
PY
