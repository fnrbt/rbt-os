#!/usr/bin/env bash
# Run playsound.c under Wine 9.0: against Wine's own winmm.dll, against the winmm.dll of a build.sh
# output, and against the sources of that DLL over a simulated device, where the samples are compared.
#   WINE=/absolute/wine WINESERVER=/absolute/wineserver WINEPREFIX=/absolute/private/directory \
#       bash playsound.sh ABSOLUTE_OUT
#
# WINEPREFIX must exist and be dedicated to tests. If it is empty, Wine initializes it. The caller stops
# the server. RBTC is as in ../build.sh, and CLANG overrides clang.
#
# No sound can reach the host. Only Wine's own winmm.dll gets an audio driver at all, which is ALSA with
# a configuration that knows nothing but a null device.
set -euo pipefail
usage() { echo "playsound.sh: $*" >&2; exit 2; }
failed() { echo "FAIL: $*" >&2; exit 1; }
[[ $# == 1 && $1 == /* ]] || usage 'usage: playsound.sh ABSOLUTE_OUT'
dll=$1/winmm.dll
[[ -f $dll ]] || usage "missing $dll: run build.sh first"
for name in WINE WINESERVER; do
    [[ ${!name:-} == /* && -f ${!name} && -x ${!name} ]] || usage "$name must be the absolute path of an executable"
done
[[ ${WINEPREFIX:-} == /* && -d $WINEPREFIX && -O $WINEPREFIX ]] || usage 'WINEPREFIX must be your own existing absolute directory'
[[ ! $WINEPREFIX -ef ${HOME:-}/.wine && ! $WINEPREFIX -ef ${HOME:-/} ]] || usage 'WINEPREFIX must not be the default prefix'
clang=${CLANG:-clang}
rbtc=${RBTC:-}
if [[ $rbtc == */* && $rbtc != /* ]]; then rbtc=$PWD/$rbtc; fi
here=$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)
wave=$(dirname "$here")
rbtc=${rbtc:-$wave/../../../../rbt-compiler-shared/rbtc/bin/Debug/net10.0/rbtc}
for tool in x86_64-w64-mingw32-gcc x86_64-w64-mingw32-objdump lld-link timeout sha256sum "$clang" "$rbtc"; do
    command -v "$tool" >/dev/null || usage "$tool is missing"
done
sdk=/usr/x86_64-w64-mingw32/include
[[ -f $sdk/mmsystem.h ]] || usage "missing $sdk/mmsystem.h"
[[ -f $wave/playsound.c ]] || usage "missing $wave/playsound.c"

work=$(cd "$(mktemp -d)" && pwd)
trap 'rm -rf "$work"' EXIT
export TMPDIR=$work
mkdir -m 700 "$work"/{home,runtime,run,obj}

# --- the built DLL ------------------------------------------------------------

# Rows are "[   0] NAME", or "[   0] +base[   1]  0000 NAME" since binutils 2.39.
tables=$(LC_ALL=C x86_64-w64-mingw32-objdump -p "$dll")
exports=$(awk '
    /^\[Ordinal\/Name Pointer\] Table/ { names = 1; next }
    !/^[ \t]*\[ *[0-9]+\]/ { names = 0; next }
    names { print $NF }
' <<<"$tables" | LC_ALL=C sort)
declared=$(awk 'NF && $1 !~ /^(LIBRARY|EXPORTS|;.*)$/ { print $1 }' "$wave/winmm.def" | LC_ALL=C sort)
grep -qx PlaySoundW <<<"$exports" || failed "$dll does not export PlaySoundW"
[[ $exports == "$declared" ]] || {
    diff <(echo "$declared") <(echo "$exports") >&2 || :
    failed "the exports of $dll are not those of winmm.def (<: only in winmm.def)"
}
imports=$(awk '/^[ \t]*DLL Name:/ { print tolower($NF) }' <<<"$tables")
[[ $imports == kernel32.dll ]] || failed "unexpected import DLLs of $dll: $imports"
echo 'PASS: exports and imports of the built DLL'

# --- programs -----------------------------------------------------------------

# Not linked with winmm: the program loads the DLL that it is told to.
x86_64-w64-mingw32-gcc -std=gnu17 -O2 -Wall -Wextra -Werror -static-libgcc \
    "$here/playsound.c" -o "$work/run/playsound.exe"
cp "$dll" "$work/run/rbt_winmm.dll"

# The flags of ../build.sh. The two renames are the only difference in the production sources.
compile() {
    local source=$1 object=$2
    shift 2
    "$clang" --target=x86_64-w64-windows-gnu -ffreestanding -fno-stack-protector -O2 -std=c2x -fms-extensions \
        -Wall -Wextra -Werror -Wno-inconsistent-dllimport \
        -DUNICODE -D_UNICODE -D_WIN32_WINNT=0x0601 -DWINVER=0x0601 -isystem "$sdk" "$@" \
        -c "$source" -o "$work/obj/$object.obj"
}
for source in winmm timer playsound; do
    compile "$wave/$source.c" "$source" -DCreateFileW=RbtTestCreateFileW -DDeviceIoControl=RbtTestDeviceIoControl
done
compile "$here/playsound_device.c" device
"$rbtc" --shared --no-heap --target x86_64-windows --emit-obj -o "$work/obj/wave.obj" "$wave/Wave.fs"

# The production imports, and what the device needs.
{
    printf 'LIBRARY kernel32.dll\nEXPORTS\n'
    {
        awk 'NF && $1 !~ /^(LIBRARY|EXPORTS|;.*)$/ { print $1 }' "$wave/kernel32.def"
        printf '%s\n' AcquireSRWLockExclusive CloseHandle CreateFileW CreatePipe GetLastError PeekNamedPipe \
            ReleaseSRWLockExclusive SetLastError lstrcmpW
    } | LC_ALL=C sort -u | sed 's/^/    /'
} > "$work/obj/kernel32.def"
lld-link /lib /machine:x64 /def:"$work/obj/kernel32.def" /out:"$work/obj/kernel32.lib"
# FUNCTIONS in playsound.c, and the device.
{
    printf 'LIBRARY rbt_winmm_sink.dll\nEXPORTS\n'
    printf '    %s\n' PlaySoundW timeGetTime timeKillEvent timeSetEvent waveOutClose waveOutGetNumDevs waveOutOpen \
        waveOutPrepareHeader waveOutUnprepareHeader waveOutWrite RbtPlaySoundDevice
} > "$work/obj/sink.def"
# The entry point is that of ../build.sh: it initializes playsound.c, then timer.c and winmm.c.
# 4217: the SDK declares the renamed functions as imports, but they are linked in.
lld-link /dll /machine:x64 /subsystem:windows /nodefaultlib /dynamicbase /nxcompat /timestamp:0 /ignore:4217 \
    /entry:PlaySoundMain /def:"$work/obj/sink.def" /out:"$work/run/rbt_winmm_sink.dll" /implib:"$work/obj/sink.lib" \
    /map:"$work/obj/sink.map" "$work/obj"/{winmm,timer,playsound,device,wave}.obj "$work/obj/kernel32.lib"
# The image must really start at the PlaySoundMain of playsound.c, or its lock is never initialized.
entry=$(LC_ALL=C x86_64-w64-mingw32-objdump -p "$work/run/rbt_winmm_sink.dll" |
    awk '$1 == "AddressOfEntryPoint" || $1 == "ImageBase" { print $2 }' | LC_ALL=C sort | tr '\n' ' ')
main=$(awk '$2 == "PlaySoundMain" && $NF ~ /playsound\.obj$/ { print $3 }' "$work/obj/sink.map")
[[ $entry =~ ^([0-9a-f]+)\ ([0-9a-f]+)\ $ && $main =~ ^[0-9a-f]+$ ]] ||
    failed "cannot find the sink's entry point (image: '$entry') or PlaySoundMain (map: '$main')"
read -r entryRva imageBase <<<"$entry"
(( 16#$entryRva && 16#$entryRva + 16#$imageBase == 16#$main )) || failed 'the entry point of the sink is not PlaySoundMain'
echo 'PASS: the sink enters at PlaySoundMain'

# --- Wine, away from the host's audio -------------------------------------------

unset DISPLAY WAYLAND_DISPLAY LD_PRELOAD ALSA_CONFIG_DIR ALSA_PLUGIN_DIR ALSA_CONFIG_UCM ALSA_CONFIG_UCM2 \
    PULSE_RUNTIME_PATH PULSE_COOKIE PULSE_CLIENTCONFIG PIPEWIRE_RUNTIME_DIR
# This replaces the system's ALSA configuration. Without definitions of hw and plughw, not even a device
# named in the prefix's registry can be opened.
cat > "$work/asound.conf" <<'EOF'
pcm.default {
    type asym
    playback.pcm { type null }
    hint { show on description "Null playback (isolated)" }
}
EOF
export HOME=$work/home XDG_RUNTIME_DIR=$work/runtime ALSA_CONFIG_PATH=$work/asound.conf
export PULSE_SERVER=unix:$work/no-pulse PIPEWIRE_REMOTE=$work/no-pipewire
export DBUS_SESSION_BUS_ADDRESS=unix:path=$work/no-dbus DBUS_SYSTEM_BUS_ADDRESS=unix:path=$work/no-dbus
export LC_ALL=C.UTF-8 # Wine converts file names to the locale's encoding, and one of them is not ASCII.
export WINEPREFIX WINESERVER WINEARCH=win64 WINEDEBUG=${WINEDEBUG:--all}
# The caller's overrides are not kept: they could enable a driver. Without mscoree and mshtml, a new
# prefix does not offer to install Mono and Gecko. An asterisk extends an override to DLLs loaded by path.
overrides='winmm,*winmm=b;rbt_winmm,*rbt_winmm,rbt_winmm_sink,*rbt_winmm_sink=n'
overrides+=';mscoree,mshtml,winemenubuilder.exe,winepulse.drv,wineoss.drv,winecoreaudio.drv,winemidi.drv='
silent="$overrides;winealsa.drv="

version=$(WINEDLLOVERRIDES=$silent timeout -k 5 30 "$WINE" --version)
[[ $version =~ ^wine-9\.0($|[[:space:]]) ]] || usage "the reference is Wine 9.0, but WINE is $version"
if [[ ! -f $WINEPREFIX/system.reg ]]; then
    WINEDLLOVERRIDES=$silent timeout -k 5 180 "$WINE" wineboot -i </dev/null || failed 'Wine could not initialize WINEPREFIX'
fi

echo "reference: $version"
# The winmm.dll of Ubuntu's Wine 9.0~repack-4build3 for AMD64. Expectations hold for this one only.
reference=d742a5ad9f82b5f5d7397b76744f16f10e76ae9445c6674e732994c476296db4
[[ -f $WINEPREFIX/drive_c/windows/system32/winmm.dll ]] || failed 'WINEPREFIX has no winmm.dll'
actual=$(sha256sum < "$WINEPREFIX/drive_c/windows/system32/winmm.dll")
actual=${actual%% *}
[[ $actual == "$reference" ]] || failed "system32/winmm.dll in WINEPREFIX has SHA-256 $actual, not $reference"
echo "$actual  system32/winmm.dll (pinned)"
sha256sum "$dll"
(cd "$work/run" && sha256sum rbt_winmm.dll rbt_winmm_sink.dll)

# Wine's own DLL goes first: if it fails, the environment or the expectations are wrong, not our DLL.
cd "$work/run"
for mode in builtin native sink; do
    echo "== $mode"
    order=$silent
    [[ $mode != builtin ]] || order=$overrides
    status=0
    WINEDLLOVERRIDES=$order timeout -k 5 240 "$WINE" ./playsound.exe "$mode" </dev/null || status=$?
    [[ $status == 0 ]] || failed "$mode: exit status $status (1: failed check, 124: timeout, others: crash or Wine itself)"
done
echo 'PASS: playsound'
