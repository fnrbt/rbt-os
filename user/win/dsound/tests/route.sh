#!/usr/bin/env bash
# Run one client that negotiates between DirectSound and waveOut, route.c, in four modes. The same
# object file is linked for all of them.
#   native  RBT's objects over a simulated device, where the sound is compared
#   absent  Wine 9.0's own DLLs without an audio driver
#   null    Wine 9.0's own DLLs over a null device, where only the API is observed
#   rbt     the built dsound.dll and winmm.dll under Wine, which has no RbtWave device: both must refuse
#
#   WINE=/absolute/wine WINESERVER=/absolute/wineserver WINEPREFIX=/absolute/private/directory \
#       RBTC=rbtc bash route.sh ABSOLUTE_DSOUND_OUT ABSOLUTE_WINMM_OUT
#
# These are the outputs of ../build.sh and ../../wave/build.sh. WINEPREFIX must exist and be dedicated
# to tests. If it is empty, Wine initializes it. The caller stops the server. RBTC is as in ../build.sh,
# and CLANG and CC override clang and cc. Wine's dsound.dll and winmm.dll must be the pinned builds.
#
# All modes are mandatory, and each must give exactly its own results in the tables of route.c. Wine's
# known differences from RBT are printed as KNOWN lines, and their names must be exactly those listed
# below: one that is new or gone fails, too.
set -euo pipefail
usage() { echo "route.sh: $*" >&2; exit 2; }
failed() { echo "FAIL: $*" >&2; exit 1; }
[[ $# == 2 && $1 == /* && $2 == /* ]] || usage 'usage: route.sh ABSOLUTE_DSOUND_OUT ABSOLUTE_WINMM_OUT'
if [[ $(uname -s) != Linux || $(uname -m) != x86_64 ]]; then
    echo 'warning: route test NOT RUN: it needs native x86-64 Linux' >&2
    exit 77
fi
built=$1
production=("$1/dsound.dll" "$2/winmm.dll")
for file in "$built"/obj/dsound-{abi,fs}.obj "${production[@]}"; do
    [[ -f $file ]] || usage "missing $file: run its build.sh first"
done
for name in WINE WINESERVER; do
    [[ ${!name:-} == /* && -f ${!name} && -x ${!name} ]] || usage "$name must be the absolute path of an executable"
done
[[ ${WINEPREFIX:-} == /* && -d $WINEPREFIX && -O $WINEPREFIX ]] || usage 'WINEPREFIX must be your own existing absolute directory'
[[ ! $WINEPREFIX -ef ${HOME:-}/.wine && ! $WINEPREFIX -ef ${HOME:-/} ]] || usage 'WINEPREFIX must not be the default prefix'
clang=${CLANG:-clang}
cc=${CC:-cc}
rbtc=${RBTC:-}
if [[ $rbtc == */* && $rbtc != /* ]]; then rbtc=$PWD/$rbtc; fi
here=$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)
wave=$here/../../wave
rbtc=${rbtc:-$here/../../../../../rbt-compiler-shared/rbtc/bin/Debug/net10.0/rbtc}
for tool in x86_64-w64-mingw32-objdump lld-link timeout cmp sha256sum python3 sed "$clang" "$cc" "$rbtc"; do
    command -v "$tool" >/dev/null || usage "$tool is missing"
done
sdk=/usr/x86_64-w64-mingw32/include
[[ -f $sdk/dsound.h ]] || usage "missing $sdk/dsound.h"

work=$(cd "$(mktemp -d)" && pwd)
trap 'rm -rf "$work"' EXIT
export TMPDIR=$work
mkdir -m 700 "$work"/{home,runtime,run,rbt,obj}
ulimit -c 0

# --- programs -----------------------------------------------------------------

# compile SOURCE OBJECT [OPTION...], with the flags of check.sh
compile() {
    "$clang" --target=x86_64-w64-windows-gnu -ffreestanding -fno-stack-protector -O2 -fms-extensions -fwrapv -std=c2x \
        -Wall -Wextra -Werror -Wno-inconsistent-dllimport -D_WIN32_WINNT=0x0601 -DWINVER=0x0601 \
        -isystem "$sdk" -c "$1" -o "$work/obj/$2.obj" "${@:3}"
}
for source in route route-native route-pe bridge; do compile "$here/$source.c" "$source"; done
for source in winmm wavein mci; do
    compile "$wave/$source.c" "$source" -DUNICODE -D_UNICODE -DDllMain=WaveDllMain
done
"$rbtc" --shared --no-heap --target x86_64-windows --emit-obj -o "$work/obj/wave.obj" "$wave/Wave.fs"

# As in check.sh. 4217: the SDK declares imports that are linked in here.
lld-link /machine:x64 /subsystem:windows /nodefaultlib /fixed /nxcompat /timestamp:0 /ignore:4217 /opt:noref \
    /entry:TestMain /base:0x8000000000 /out:"$work/obj/native.exe" \
    "$work/obj"/{route,route-native,bridge}.obj "$built"/obj/dsound-{abi,fs}.obj "$work/obj"/{winmm,wavein,mci,wave}.obj
python3 -s -B "$here/../../dinput8/tests/flatten.py" "$work/obj/native.exe" "$work/run/native.image"
"$cc" -std=gnu2x -O1 -g -fshort-wchar -pthread -Wall -Wextra -Werror -I"$wave/tests/host" \
    "$here/runner.c" "$wave/tests/host/kernel32.c" -o "$work/run/runner"

# library DLL FUNCTION...: anything not listed here fails to link.
library() {
    { printf 'LIBRARY %s.dll\nEXPORTS\n' "$1"; printf '    %s\n' "${@:2}"; } > "$work/obj/$1.def"
    lld-link /lib /machine:x64 /def:"$work/obj/$1.def" /out:"$work/obj/$1.lib"
}
library dsound DirectSoundCreate8
library winmm waveOutClose waveOutGetDevCapsA waveOutGetNumDevs waveOutGetPosition waveOutOpen \
    waveOutPrepareHeader waveOutReset waveOutUnprepareHeader waveOutWrite
library kernel32 CreateFileW ExitProcess GetCommandLineW GetLastError GetModuleFileNameW GetModuleHandleW GetProcAddress \
    GetStdHandle GetSystemDirectoryW GetTickCount LoadLibraryW Sleep WriteFile lstrcmpiW
lld-link /machine:x64 /subsystem:console /nodefaultlib /dynamicbase /nxcompat /timestamp:0 /entry:RouteMain \
    /out:"$work/run/route.exe" "$work/obj"/{route,route-pe}.obj "$work/obj"/{dsound,winmm,kernel32}.lib
imports=$(LC_ALL=C x86_64-w64-mingw32-objdump -p "$work/run/route.exe" |
    awk '/^[ \t]*DLL Name:/ { print tolower($NF) }' | LC_ALL=C sort | tr '\n' ' ')
[[ $imports == 'dsound.dll kernel32.dll winmm.dll ' ]] || failed "unexpected import DLLs of route.exe: $imports"

# --- native -------------------------------------------------------------------

# All modes are always tried, so that one run shows all there is to see.
failures=()
echo '== native'
sha256sum "$built"/obj/dsound-{abi,fs}.obj
status=0
timeout -s KILL 120 "$work/run/runner" "$work/run/native.image" route.c </dev/null || status=$?
[[ $status == 0 ]] ||
    failures+=("native: exit status $status (1: failed check, 134: invalid KERNEL32 or device call, 137: timeout, 139: fault)")

# --- Wine, away from the host's audio -------------------------------------------

# As in ../../wave/tests/playsound.sh, which explains it.
unset DISPLAY WAYLAND_DISPLAY LD_PRELOAD ALSA_CONFIG_DIR ALSA_PLUGIN_DIR ALSA_CONFIG_UCM ALSA_CONFIG_UCM2 \
    PULSE_RUNTIME_PATH PULSE_COOKIE PULSE_CLIENTCONFIG PIPEWIRE_RUNTIME_DIR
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
export LC_ALL=C.UTF-8 WINEPREFIX WINESERVER WINEARCH=win64 WINEDEBUG=${WINEDEBUG:--all}
disabled='mscoree,mshtml,winemenubuilder.exe,winepulse.drv,wineoss.drv,winecoreaudio.drv,winemidi.drv='
overrides="dsound,*dsound,winmm,*winmm=b;$disabled"
silent="$overrides;winealsa.drv="
native="dsound,*dsound,winmm,*winmm=n;$disabled;winealsa.drv="

version=$(WINEDLLOVERRIDES=$silent timeout -k 5 30 "$WINE" --version)
[[ $version =~ ^wine-9\.0($|[[:space:]]) ]] || usage "the reference is Wine 9.0, but WINE is $version"
if [[ ! -f $WINEPREFIX/system.reg ]]; then
    WINEDLLOVERRIDES=$silent timeout -k 5 180 "$WINE" wineboot -i </dev/null || failed 'Wine could not initialize WINEPREFIX'
fi
echo "== $version"
system=$WINEPREFIX/drive_c/windows/system32
# pin DLL SHA256
pin() {
    local actual
    [[ -f $system/$1 ]] || failed "WINEPREFIX has no $1"
    actual=$(sha256sum < "$system/$1")
    actual=${actual%% *}
    [[ $actual == "$2" ]] || failed "system32/$1 in WINEPREFIX has SHA-256 $actual, not $2"
    echo "$actual  system32/$1 (pinned)"
}
# Of Ubuntu's Wine 9.0~repack-4build3 for AMD64; winmm.dll as in playsound.sh
pin winmm.dll d742a5ad9f82b5f5d7397b76744f16f10e76ae9445c6674e732994c476296db4
pin dsound.dll 973dfcbdaf43698353daa4d2779c62ce15a2d2f240f3dda0bb826bde9a106265

# wine_route MODE OVERRIDES KNOWN...: runs ./route.exe. KNOWN are the names of all differences that it
# must print, sorted.
wine_route() {
    local mode=$1 order=$2 status=0 known
    echo "== Wine, $mode"
    WINEDLLOVERRIDES=$order timeout -k 5 240 "$WINE" ./route.exe "$mode" </dev/null > "$work/$mode.log" || status=$?
    cat "$work/$mode.log"
    if [[ $status != 0 ]]; then
        failures+=("Wine, $mode: exit status $status (1: failed check, 3: no stdout, 124: timeout, others: crash or Wine itself)")
        return
    fi
    known=$(sed -n 's/^KNOWN \([^:]*\):.*/\1/p' "$work/$mode.log" | LC_ALL=C sort -u | tr '\n' ' ')
    known=${known% }
    [[ $known == "${*:3}" ]] || failures+=("Wine, $mode: known differences are '$known', not '${*:3}'")
}
cd "$work/run"
wine_route absent "$silent" wave-no-driver
wine_route null "$overrides" early-wave-open position-type sound-24-bit

# The same program beside unmodified copies of the built DLLs. It checks that these are what it runs on.
cd "$work/rbt"
for file in "$work/run/route.exe" "${production[@]}"; do
    cp "$file" .
    cmp "$file" "${file##*/}" || failed "the copy of $file differs"
    sha256sum "$file" "$PWD/${file##*/}"
done
wine_route rbt "$native"

if (( ${#failures[@]} )); then
    printf 'FAIL: %s\n' "${failures[@]}" >&2
    exit 1
fi
echo 'PASS: route (what Wine played was not captured)'
