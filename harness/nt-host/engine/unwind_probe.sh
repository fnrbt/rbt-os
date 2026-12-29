#!/usr/bin/env bash
# Build the cross-image unwind test: unwind_probe.sh [--host-rtl] CACHE OUT
# Leaves OUT/unwind_probe.exe and OUT/unwind_probe.dll, and runs neither. The
# cache is only read. Both files must be in one directory to run; success is exit
# code 0 and one "RBT-UNWIND: PASS" line. unwind_probe.c lists the failure codes.
# MINGW_INCLUDE names another MinGW include directory if the cache has no headers.
#
# --host-rtl builds a MIXED diagnostic for a host such as Wine, never evidence
# about native NT. It links unmodified objects from the pinned ReactOS build in
# CACHE: the context capture, lookup and walk functions in the DLL, and
# __C_specific_handler in both images. The EXE still imports RtlUnwindEx and
# RaiseException from the host, so exception dispatch is the host's and nothing
# is claimed about native dispatch. Wine 9's own __C_specific_handler passes a
# zero return value to RtlUnwindEx, so the standard build genuinely fails there
# with code 121; this mode replaces that handler and does not excuse the failure.
# It prints a MIXED HOST line first and "RBT-UNWIND: MIXED HOST PASS" on success.
# The file names are the same in both modes, so give each its own OUT.
set -euo pipefail
host_rtl=
if [[ ${1-} == --host-rtl ]]; then
    host_rtl=1
    shift
fi
if [[ $# != 2 ]]; then
    echo 'usage: unwind_probe.sh [--host-rtl] CACHE OUT' >&2
    exit 2
fi
here=$(cd "$(dirname "$0")" && pwd)
cache=$(realpath "$1")
include=${MINGW_INCLUDE:-$cache/engine-amd64/mingw-common/usr/share/mingw-w64/include}
lib=$cache/tools/usr/x86_64-w64-mingw32/lib

# KERNEL32 comes first, unlike in runtime.sh: the Rtl functions must be imported
# through its forwarders, as ordinary programs do. NTDLL supplies the rest.
imports=("$lib/libkernel32.a" "$lib/libntdll.a")
dll_inputs=("${imports[@]}")
exe_inputs=("${imports[@]}")
defines=()
dll_defines=(-DUNWIND_PROBE_DLL)
link_options=()
if [[ $host_rtl ]]; then
    build=$cache/engine-amd64/client-amd64
    crt=$build/sdk/lib/crt
    rtl=$build/sdk/lib/rtl/CMakeFiles/rtl.dir
    handler=$crt/CMakeFiles/libcntpr.dir/except/amd64/ehandler.c.obj
    # The order matters: the objects must define the Rtl functions before the
    # import libraries can.
    dll_inputs=(
        "$rtl/image.c.obj"
        "$rtl/path.c.obj"
        "$build/sdk/lib/apisets/libapisets.a"
        "$rtl/amd64/unwind.c.obj"
        "$rtl/amd64/except_asm.S.obj"
        "$rtl/amd64/unwind-asm.s.obj"
        "$handler"
        "$build/dll/ntdll/CMakeFiles/rtl_um.dir/rtl/libsupp.c.obj"
        "${imports[@]}"
        "$build/sdk/lib/rtl/librtl.a"
        "$crt/liblibcntpr.a"
    )
    exe_inputs=("$handler" "${imports[@]}")
    defines=(-DUNWIND_PROBE_HOST_RTL)
    dll_defines+=(-D_NTSYSTEM_) # declares the Rtl functions without dllimport
    link_options=(/opt:ref)
fi
for file in "$include/windows.h" "${dll_inputs[@]}" "${exe_inputs[@]}"; do
    if [[ ! -f $file ]]; then
        echo "unwind_probe.sh: missing $file" >&2
        exit 1
    fi
done
mkdir -p "$2"
out=$(realpath "$2")
stage=$(mktemp -d "$out/.unwind_probe-XXXXXXXX")
trap 'rm -rf "$stage"' EXIT

# The driver may not use -fseh-exceptions for C; that is not an error.
cc=(clang --target=x86_64-w64-windows-gnu -std=gnu11 -fms-extensions -fseh-exceptions
    -ffreestanding -fno-stack-protector -fasynchronous-unwind-tables -O1
    -Wall -Wextra -Werror -Wno-unused-command-line-argument
    -DWIN32_LEAN_AND_MEAN -D_WIN32_WINNT=0x0502 -DWINVER=0x0502 -isystem "$include"
    "${defines[@]}")
"${cc[@]}" "${dll_defines[@]}" -c "$here/unwind_probe.c" -o "$stage/dll.obj"
"${cc[@]}" -c "$here/unwind_probe.c" -o "$stage/exe.obj"

link=(lld-link /machine:x64 /subsystem:console /nodefaultlib /dynamicbase /fixed:no /nxcompat
      /timestamp:0 /manifest:no "${link_options[@]}")
"${link[@]}" /dll /entry:ProbeDllEntry /out:"$stage/unwind_probe.dll" /implib:"$stage/probe.lib" \
    "$stage/dll.obj" "${dll_inputs[@]}"
"${link[@]}" /entry:ProbeExeEntry /out:"$stage/unwind_probe.exe" \
    "$stage/exe.obj" "$stage/probe.lib" "${exe_inputs[@]}"
mv "$stage/unwind_probe.dll" "$stage/unwind_probe.exe" "$out/"
