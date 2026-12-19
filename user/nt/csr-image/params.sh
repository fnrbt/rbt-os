#!/usr/bin/env bash
# Link params.obj into the existing native producer alongside its ntdll.lib
# (from this cache's out/dll/ntdll/libntdll_implib.def). Call the producer or
# its cycle check only after LdrInitializeThunk has initialized NTDLL and the
# producer's PEB and heap. This does not build or run any ReactOS target.
set -euo pipefail
[[ $# == 2 && $1 = /* && $2 = /* ]] || {
    echo 'usage: params.sh ABSOLUTE_PINNED_REACTOS_CACHE ABSOLUTE_OUTPUT_DIRECTORY' >&2
    exit 2
}
here=$(cd "$(dirname "$0")" && pwd)
sdk=$1/src/sdk/include
generated=$1/out/sdk/include
tools=$1/tools/usr/bin
mkdir -p "$2"
export TMPDIR=$2
export PATH="$tools:$PATH"
PYTHONPATH="$here/../modules:$1/pefile.whl" python3 -s -B - "$here/compose.py" "$1" > "$2/command.h" <<'PY'
import json, runpy, sys
from pathlib import Path
command = runpy.run_path(sys.argv[1])['stock_command_line'](Path(sys.argv[2]))
print('#define CSR_COMMAND L' + json.dumps(command.replace('%SystemRoot%', r'C:\ReactOS')))
PY

"$tools/x86_64-w64-mingw32-gcc" -std=gnu99 -O2 -ffreestanding -fno-stack-protector \
    -fms-extensions -mlong-double-64 -nostdinc -Wall -Wextra \
    -D__REACTOS__ -D_AMD64_ -D_M_AMD64 -D_M_X64 -D_WIN32_WINNT=0x502 -DWINVER=0x502 \
    -DMINGW_HAS_SECURE_API=1 -D_CRT_SUPPRESS_RESTRICT \
    -isystem "$sdk" -isystem "$sdk/crt" -isystem "$sdk/ddk" -isystem "$sdk/ndk" \
    -isystem "$sdk/psdk" -isystem "$sdk/reactos" -isystem "$sdk/vcruntime" \
    -isystem "$generated" -isystem "$generated/psdk" -isystem "$generated/ddk" \
    -isystem "$1/src/sdk/lib/pseh/include" -isystem "$generated/reactos" -isystem "$generated/reactos/mc" \
    -I "$2" -c "$here/params.c" -o "$2/params.obj"
