#!/usr/bin/env bash
# Build the same-pin AMD64 ReactOS BootCD without updating the module cache.
set -euo pipefail
[[ $# == 2 && $1 = /* && $2 = /* ]] || {
    echo 'usage: build.sh ABSOLUTE_MODULE_CACHE ABSOLUTE_PRIVATE_OUTPUT' >&2
    exit 2
}
here=$(cd "$(dirname "$0")" && pwd)
cache=$(realpath -e -- "$1")
work=$(realpath -m -- "$2")
fail() { echo "oracle build: $*" >&2; exit 1; }
case "$work/" in "$cache/"*) fail 'output must be outside the module cache';; esac
case "$cache/" in "$work/"*) fail 'output must not contain the module cache';; esac

pin=57f246028d7c0d0c4d31742f81d1becc991ff727
source_sha=1f6a5cb03752129b7b140555aa83b7cb8dc821f297cec7843b47a3b69873c196
pefile_sha=76f8b485dcd3b1bb8166f1128d395fa3d87af26360c2358fb75b80019b957c6f
src=$cache/src
tools=$cache/tools/usr
[[ -f $src/toolchain-gcc.cmake && -d $src/sdk/include/crt &&
   -x $tools/bin/x86_64-w64-mingw32-gcc && -x $tools/bin/x86_64-w64-mingw32-g++ ]] &&
    cmp -s "$cache/tools/.installed" "$here/../modules/tools.sha256" ||
    fail 'expected a populated ReactOS module cache from user/nt/modules/build.sh'
(cd "$cache"; printf '%s  ros.tar.gz\n%s  pefile.whl\n' "$source_sha" "$pefile_sha" | sha256sum -c --status) ||
    fail 'module cache archive or PE reader does not match the expected SHA-256'

mkdir -p "$work"
cd "$work"
exec 9>.build.lock
flock 9
export TMPDIR=$work
export PATH="$tools/bin:$PATH"
export CPLUS_INCLUDE_PATH="$tools/include/x86_64-linux-gnu:$tools/include"

# GCC uses include_next from its C++ headers. A separate CRT copy permits a
# second lookup after GCC's own headers despite the upstream -I to the CRT.
mkdir -p crt
cp -a "$src/sdk/include/crt/." crt/
cmp -s "$here/imports.cmake" imports.cmake || cp "$here/imports.cmake" imports.cmake

cmake_args=(-G Ninja -S "$src" -B out "-DCMAKE_TOOLCHAIN_FILE=$src/toolchain-gcc.cmake"
    -DARCH=amd64 -DCMAKE_BUILD_TYPE=Debug -DENABLE_CCACHE=OFF
    -DCMAKE_POLICY_VERSION_MINIMUM=3.5 -DDBG=1 -DKDBG=OFF -DSEPARATE_DBG=0
    "-DCMAKE_PROJECT_REACTOS_INCLUDE=$work/imports.cmake")
ninja_args=(-C out -j "${JOBS:-4}")
vista=$work/out/dll/win32/kernel32/kernel32_vista/CMakeFiles/libkernel32_vista.dir/libkernel32_vista.a
printf -v cxx_flags -- '-idirafter %q' "$work/crt"
# Bootstrap the synchronization imports before adding the archive to C++ links.
if [[ ! -f $vista ]]; then
    cmake "${cmake_args[@]}" "-DCMAKE_CXX_FLAGS=$cxx_flags"
    ninja "${ninja_args[@]}" kernel32_vista libkernel32_vista_implib_target
fi
printf -v vista_flag '%q' "-Wl,$vista"
cmake "${cmake_args[@]}" "-DCMAKE_CXX_FLAGS=$cxx_flags $vista_flag"

dlls=(lz32 security shfolder rsabase softpub)
ninja "${ninja_args[@]}" "${dlls[@]}"
PYTHONPATH="$cache/pefile.whl" python3 -s -B - out/dll/win32 "${dlls[@]}" <<'PY'
from pathlib import Path
import sys

import pefile

root = Path(sys.argv[1])
for name in sys.argv[2:]:
    path = root / name / f'{name}.dll'
    with pefile.PE(str(path), fast_load=True) as pe:
        if pe.FILE_HEADER.Machine != pefile.MACHINE_TYPE['IMAGE_FILE_MACHINE_AMD64']:
            sys.exit(f'{path}: not an AMD64 PE image')
        if not pe.FILE_HEADER.Characteristics & pefile.IMAGE_CHARACTERISTICS['IMAGE_FILE_DLL']:
            sys.exit(f'{path}: missing IMAGE_FILE_DLL')
    print(f'{path}: verified AMD64 IMAGE_FILE_DLL')
PY

ninja "${ninja_args[@]}" bootcd
[[ -s out/bootcd.iso ]] || fail 'missing out/bootcd.iso'
cd out
sha256sum bootcd.iso > bootcd.iso.sha256
read -r iso_sha _ < bootcd.iso.sha256
provenance="Local ReactOS $pin AMD64 GNU BootCD (DBG=1, KDBG=OFF, SEPARATE_DBG=0; kernel32_vista synchronization imports, ucrtbase for telnet/shellbtrfs, RC DLL -shared)"
printf '%s\nSource tarball SHA-256: %s\nISO SHA-256: %s\nVerified AMD64 IMAGE_FILE_DLL: %s\n' \
    "$provenance" "$source_sha" "$iso_sha" "${dlls[*]}" > bootcd.provenance.txt
printf 'BootCD: %s\nSHA-256: %s\nRun the oracle with an empty WORKDIR:\n' "$PWD/bootcd.iso" "$iso_sha"
printf 'WORKDIR=%q ROS_ORACLE_ISO=%q ROS_ORACLE_SHA256=%q ROS_ORACLE_ARCH=x64 ROS_ORACLE_PROVENANCE=%q bash %q\n' \
    "$work/boot-check" "$PWD/bootcd.iso" "$iso_sha" "$provenance" "$here/../../../scripts/test_reactos_oracle.sh"
