#!/usr/bin/env bash
# Private build cache, including the cross compiler. Never install host packages.
set -euo pipefail
[[ $# == 1 && $1 = /* ]] || { echo 'usage: build.sh ABSOLUTE_CACHE' >&2; exit 2; }
here=$(cd "$(dirname "$0")" && pwd)
mkdir -p "$1"
cd "$1"
exec 9>.build.lock
flock 9
export TMPDIR=$PWD
fetch() {
    local path=$1 hash=$2 url=$3
    if [[ ! -f $path ]]; then
        curl -fsSL "$url" -o "$path.part"
        echo "$hash  $path.part" | sha256sum -c --status
        mv "$path.part" "$path"
    else
        echo "$hash  $path" | sha256sum -c --status
    fi
}
pin=57f246028d7c0d0c4d31742f81d1becc991ff727
fetch ros.tar.gz 1f6a5cb03752129b7b140555aa83b7cb8dc821f297cec7843b47a3b69873c196 "https://codeload.github.com/reactos/reactos/tar.gz/$pin"
fetch pefile.whl 76f8b485dcd3b1bb8166f1128d395fa3d87af26360c2358fb75b80019b957c6f https://files.pythonhosted.org/packages/54/16/12b82f791c7f50ddec566873d5bdd245baa1491bac11d15ffb98aecc8f8b/pefile-2024.8.26-py3-none-any.whl
if [[ ! -d src ]]; then
    tar xzf ros.tar.gz
    mv "reactos-$pin" src
fi
if ! cmp -s tools/.installed "$here/tools.sha256"; then
    mkdir -p tools
    while read -r hash path; do
        deb="tools/${path##*/}"
        fetch "$deb" "$hash" "https://archive.ubuntu.com/ubuntu/$path"
        dpkg-deb -x "$deb" tools
    done < "$here/tools.sha256"
    for cc in gcc g++; do
        # Avoid adding winpthreads to Windows processes.
        ln -sf "x86_64-w64-mingw32-$cc-win32" "tools/usr/bin/x86_64-w64-mingw32-$cc"
    done
    cp "$here/tools.sha256" tools/.installed
fi
export PATH="$PWD/tools/usr/bin:$PATH"
export CPLUS_INCLUDE_PATH="$PWD/tools/usr/include/x86_64-linux-gnu:$PWD/tools/usr/include"
# GCC's C++ headers use include_next; ReactOS also passes this CRT as -I.
# A separate copy keeps that next lookup after GCC's own headers.
mkdir -p desktop-crt
cp -a src/sdk/include/crt/. desktop-crt/
cmake_args=(-G Ninja -S src -B out -DCMAKE_TOOLCHAIN_FILE=toolchain-gcc.cmake -DARCH=amd64 -DENABLE_CCACHE=OFF -DCMAKE_POLICY_VERSION_MINIMUM=3.5 -DDBG=0 -DKDBG=OFF -DSEPARATE_DBG=0)
vista="$PWD/out/dll/win32/kernel32/kernel32_vista/CMakeFiles/libkernel32_vista.dir/libkernel32_vista.a"
if [[ ! -f $vista ]]; then
    cmake "${cmake_args[@]}" "-DCMAKE_CXX_FLAGS=-idirafter $PWD/desktop-crt"
    ninja -C out -j4 kernel32_vista libkernel32_vista_implib_target
fi
cmake "${cmake_args[@]}" "-DCMAKE_CXX_FLAGS=-idirafter $PWD/desktop-crt -Wl,$vista"
export PYTHONPATH="$PWD/pefile.whl"
PYTHONPATH="$here:$PYTHONPATH" python3 -s -B -c \
    'from desktop import ARTIFACTS; print("\n".join(ARTIFACTS))' > desktop-artifacts.txt
mapfile -t artifacts < desktop-artifacts.txt
ninja -C out -j"${JOBS:-4}" "${artifacts[@]}" \
    media/nls/c_1252.nls media/nls/c_437.nls media/nls/c_20127.nls
python3 -s -B "$here/desktop.py" out "$PWD"
clang -target x86_64-linux-gnu -c "$here/entry.S" -o bridge.o
llvm-objcopy -O binary -j .text bridge.o bridge.bin
bash "$here/../registration/build.sh" "$PWD" "$PWD/registration"
REACTOS_SOURCE_TREE="$PWD/src" bash "$here/../csr/build.sh" "$PWD/csr"
bash "$here/../csr-image/params.sh" "$PWD" "$PWD/csr"
llvm-dlltool -m i386:x86-64 -D ntdll.dll -d out/dll/ntdll/libntdll_implib.def -l ntdll.lib
for name in probe start compat; do
    clang -target x86_64-pc-windows-msvc -ffreestanding -fno-stack-protector -O2 -Wall -Werror -c "$here/$name.c" -o "$name.obj"
done
clang -target x86_64-pc-windows-msvc -DREPORT -c "$here/entry.S" -o sample.obj
lld-link /machine:x64 /subsystem:native /nodefaultlib /fixed /nxcompat /timestamp:0 /base:0x8000000000 /entry:Start /heap:131072,49152 /out:probe.exe start.obj probe.obj compat.obj sample.obj csr/client.obj csr/syscall.obj csr/params.obj ntdll.lib
python3 -s -B "$here/closure_test.py" out "$PWD" desktop-artifacts.txt
python3 -s -B "$here/compose.py"
