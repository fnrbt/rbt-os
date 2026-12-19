#!/usr/bin/env bash
set -euo pipefail
[[ $# == 2 || $# == 3 ]] || { echo 'usage: build.sh REACTOS_CACHE OUTPUT_DIR [HOSTED_KERNEL_TREE]' >&2; exit 2; }
here=$(cd "$(dirname "$0")" && pwd)
upstream=$(realpath -- "$1")
build=$(realpath -m -- "$2")
[[ $build != "$upstream" && $build != "$upstream/src" && $build != "$upstream/out" ]] || exit 2
mkdir -p "$build"
cd "$build"
export TMPDIR=$PWD

src=$upstream/src
out=$upstream/out
sdk=$src/sdk/include
cross=$upstream/tools/usr/bin/x86_64-w64-mingw32
common=(
    -std=gnu99 -O2 -ffreestanding -fms-extensions -fno-strict-aliasing -fno-common
    -mlong-double-64 -nostdinc -ffunction-sections -fdata-sections -fno-stack-protector
    -Wno-multichar
    -DDBG=0 -D_AMD64_ -D_M_AMD64 -D_M_X64 -D_WIN64 -D__REACTOS__
    -DWINVER=0x502 -D_WIN32_WINNT=0x502 -D_WIN32_WINDOWS=0x502 -D_WIN32_IE=0x603
    -DMINGW_HAS_SECURE_API=1 -D_USE_PSEH3=1 -DUSE_COMPILER_EXCEPTIONS
    -I"$sdk" -I"$sdk/crt" -I"$sdk/ddk" -I"$sdk/ndk" -I"$sdk/psdk"
    -I"$sdk/reactos" -I"$sdk/reactos/libs" -I"$sdk/vcruntime" -I"$sdk/winrt"
    -I"$out/sdk/include" -I"$out/sdk/include/psdk" -I"$out/sdk/include/ddk"
    -I"$out/sdk/include/dxsdk" -I"$out/sdk/include/reactos" -I"$out/sdk/include/reactos/mc"
    -I"$sdk/dxsdk" -I"$sdk/reactos/drivers" -isystem "$src/sdk/lib/pseh/include"
    -fplugin="$out/host-tools/bin/gcc_plugin_seh.so"
)
kernel=(
    -D_NTOSKRNL_ -D_NTSYSTEM_ -DNTDDI_VERSION=0x05020400 -DNTKRNLVISTA
    -I"$src/ntoskrnl/include" -I"$out/ntoskrnl/include" -I"$out/ntoskrnl/include/internal"
    -I"$src/sdk/lib/rtl" -isystem "$src/sdk/lib/drivers/arbiter" -isystem "$src/sdk/lib/cmlib"
    -fno-unwind-tables -fno-asynchronous-unwind-tables
)
if [[ $# == 3 ]]; then
    # The stock hardware entry also loads segment tables and programs the
    # APIC. Import only its original processor-record initializer here.
    sed -n '90,159p' "$src/ntoskrnl/ke/amd64/kiinit.c" > pcr.inc
    echo 'c4f98e27b174dcf5e815f2d48e1679853935f46a712a052c5b3d07b24bc9273d  pcr.inc' | sha256sum -c -
    kernel+=(-DRBT_HOSTED -include "$here/processor.h" -I"$src/ntoskrnl")
    common+=(-DRBT_HOSTED)
    bash "$here/build-hive.sh" "$upstream" "$PWD"
fi
objects=()
for unit in ke/procobj ps/win32 ex/win32k po/events; do
    name=${unit##*/}
    "$cross-gcc" "${common[@]}" "${kernel[@]}" -c "$src/ntoskrnl/$unit.c" -o "$name.full.obj"
    # GCC's upstream PSEH header emits an unsplit assembly helper and its unwind
    # metadata in these generic sections. The registration exports do not use it.
    llvm-objcopy --remove-section=.text --remove-section=.pdata --remove-section=.xdata \
        "$name.full.obj" "$name.obj"
    objects+=("$name.obj")
done
"$cross-ld" --shared --gc-sections --no-undefined --exclude-all-symbols --disable-auto-import \
    --strip-all --no-insert-timestamp --nxcompat --image-base=0x8001300000 --entry=0 \
    --out-implib=registration.lib -o registration.dll "${objects[@]}" "$here/registration.def"

# The upstream AMD64 object has a standalone leaf initializer in INIT. Keep its
# genuine data relocation; the final link must resolve it against registration.dll.
llvm-objcopy --only-section=INIT --strip-unneeded \
    "$out/win32ss/CMakeFiles/win32k.dir/user/ntuser/winsta.c.obj" winsta-init.obj
"$cross-objcopy" --rename-section INIT=.text winsta-init.obj

win32k=(
    -D_WIN32K_ -DD3D_UMD_INTERFACE_VERSION=0x000C -DDXGKDDI_INTERFACE_VERSION=0x1052
    -I"$src/win32ss" -I"$src/win32ss/include" -I"$out/win32ss" -I"$sdk/reactos/subsys"
    -isystem "$src/sdk/lib/3rdparty/freetype/include" -isystem "$src/sdk/lib/drivers/arbiter"
    -isystem "$src/sdk/lib/cmlib" -fno-jump-tables
)
for unit in "$here/probe.c" "$here/lifecycle.c" "$src/win32ss/user/ntuser/"{winsta,desktop}.c; do
    name=${unit##*/}
    "$cross-gcc" "${common[@]}" "${win32k[@]}" -c "$unit" -o "${name%.c}.full.obj"
done
# Copy whole function sections, with their original relocations. Keep the
# upstream desktop initializer (inlined into the parse method at this pin).
llvm-objcopy --only-section='.text$IntWinStaObjectParse' --only-section='.data$InputWindowStation' \
    --only-section=.rdata --strip-unneeded winsta.full.obj winsta.obj
llvm-objcopy --only-section='.text$IntDesktopObjectParse' --only-section='.text$IntDesktopObjectDelete' \
    --only-section=.rdata --only-section='.rdata$WinlogonDesktop.*' \
    --only-section='.rdata$.refptr.InputWindowStation' --only-section='.data$gdw*SectionSize' \
    --strip-unneeded desktop.full.obj desktop.slice.obj
# Only one refptr survives the slice. Its bytes and relocation are still needed,
# but llvm-objcopy strips the COMDAT's section symbol with the unused symbols.
"$cross-objcopy" --set-section-flags '.rdata$.refptr.InputWindowStation=alloc,load,readonly,data,contents' \
    desktop.slice.obj desktop.obj
for name in probe lifecycle; do
    llvm-objcopy --remove-section=.text --remove-section=.pdata --remove-section=.xdata \
        "$name.full.obj" "$name.obj"
done
"$cross-gcc" "${common[@]}" "${kernel[@]}" -c "$src/sdk/lib/rtl/unicode.c" -o unicode.full.obj
llvm-objcopy --only-section='.text$RtlInitUnicodeString' --only-section='.text$RtlEqualUnicodeString' \
    --only-section='.text$RtlCompareUnicodeString' --strip-unneeded unicode.full.obj unicode.obj
cp "$src/media/nls/l_intl.nls" casemap.bin
"$cross-ld" -r -b binary casemap.bin -o casemap.obj
"$cross-objcopy" --rename-section .data=.rdata,alloc,load,readonly,data,contents casemap.obj
lld-link /machine:x64 /subsystem:native /nodefaultlib /opt:ref /fixed /nxcompat \
    /timestamp:0 /base:0x8000000000 /entry:RegistrationProbe /out:registration.exe \
    probe.obj lifecycle.obj winsta.obj desktop.obj winsta-init.obj unicode.obj casemap.obj \
    "$out/sdk/lib/crt/liblibcntpr.a" registration.lib

cp "$upstream/bridge.bin" .
PYTHONPATH="$upstream/pefile.whl" python3 -s -B "$here/driver.py" "$upstream" "${3:-$out}" \
    "$cross-gcc" "${common[@]}" "${win32k[@]}" --kernel "${common[@]}" "${kernel[@]}"
