#!/usr/bin/env bash
# Build the side-by-side Common Controls probe:
#   bash harness/nt-host/engine/sxs_probe.sh CACHE OUT
# Leaves OUT/sxsprobe.exe and its package manifest, OUT/sxsprobe.json, and runs
# nothing. The cache is only read. The output does not depend on any path, since
# the media guard pins its bytes. sxs_probe.c lists the exit codes. The assemblies
# it looks for are deployed separately. Needs clang, lld-link and
# x86_64-w64-mingw32-windres on PATH. MINGW_INCLUDE names another MinGW include
# directory.
set -euo pipefail
if [[ $# != 2 ]]; then
    echo 'usage: sxs_probe.sh CACHE OUT' >&2
    exit 2
fi
here=$(cd "$(dirname "$0")" && pwd)
cache=$(realpath "$1")
include=$(realpath "${MINGW_INCLUDE:-/usr/share/mingw-w64/include}")
lib=$cache/tools/usr/x86_64-w64-mingw32/lib
for file in "$include/windows.h" "$lib/libkernel32.a" "$lib/libntdll.a"; do
    if [[ ! -f $file ]]; then
        echo "sxs_probe.sh: missing $file" >&2
        exit 1
    fi
done
mkdir -p "$2"
out=$(realpath "$2")
stage=$(mktemp -d "$out/.sxs_probe-XXXXXXXX")
trap 'rm -rf "$stage"' EXIT

# request ID VERSION: embed a manifest that only depends on Common Controls. None
# has ID 1, which would become the process's default context.
echo 'LANGUAGE 0, 0' > "$stage/sxsprobe.rc"
request() {
    cat > "$stage/$1.manifest" <<EOF
<?xml version="1.0" encoding="UTF-8" standalone="yes"?>
<assembly xmlns="urn:schemas-microsoft-com:asm.v1" manifestVersion="1.0">
  <assemblyIdentity type="win32" name="org.rbt.sxsprobe.request$1" version="1.0.0.0" processorArchitecture="amd64"/>
  <dependency>
    <dependentAssembly>
      <assemblyIdentity type="win32" name="Microsoft.Windows.Common-Controls" version="$2" processorArchitecture="*" publicKeyToken="6595b64144ccf1df" language="*"/>
    </dependentAssembly>
  </dependency>
</assembly>
EOF
    echo "$1 24 \"$1.manifest\"" >> "$stage/sxsprobe.rc" # 24 is RT_MANIFEST.
}
request 31 5.82.0.0
request 32 6.0.0.0
request 33 7.0.0.0
(cd "$stage" && x86_64-w64-mingw32-windres -O res -i sxsprobe.rc -o sxsprobe.res)

clang --target=x86_64-w64-windows-gnu -std=gnu11 -ffreestanding -fno-stack-protector -O2 \
    -Wall -Wextra -Werror -DWIN32_LEAN_AND_MEAN -D_WIN32_WINNT=0x0502 -DWINVER=0x0502 \
    -isystem "$include" -c "$here/sxs_probe.c" -o "$stage/sxsprobe.obj"
# Version 5.2 is ReactOS's own; the linker's default is newer.
lld-link /machine:x64 /subsystem:console,5.2 /nodefaultlib /dynamicbase /fixed:no /nxcompat \
    /timestamp:0 /manifest:no /entry:SxsProbeEntry /out:"$stage/sxsprobe.exe" \
    "$stage/sxsprobe.obj" "$stage/sxsprobe.res" "$lib/libkernel32.a" "$lib/libntdll.a"

# app.py describes the package manifest.
echo '{"id":"org.rbt.sxsprobe","label":"SxS Probe","exe":"sxsprobe.exe","noninteractive":true}' \
    > "$stage/sxsprobe.json"
mv "$stage/sxsprobe.exe" "$stage/sxsprobe.json" "$out/"
