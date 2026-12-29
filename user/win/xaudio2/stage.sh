#!/usr/bin/env bash
# Opt-in staging of the trusted XAudio2 2.7 guest pair: xaudio2_7.dll and its winmm.dll.
#
# Recipe: stage into a directory of its own, then set RBT_NT_XAUDIO2_7=1 only for a
# dedicated process that is given this trusted pair. Do not list either DLL in the
# generic RBT_NT_DLLS. registry.c provides the COM registration, which is volatile;
# never self-register guest DLLs (no regsvr32 or DllRegisterServer).
set -euo pipefail
[[ $# == 1 && $1 == /* ]] || { echo 'usage: stage.sh ABSOLUTE_OUT' >&2; exit 2; }
out=$1
# A trailing slash would hide a symlink from -L.
while [[ $out == */ && $out != / ]]; do out=${out%/}; done
# The builds run from the caller's directory so that a relative RBTC still resolves.
here=$(CDPATH='' cd -- "$(dirname -- "$0")" && pwd)
dlls=(xaudio2_7.dll winmm.dll)

fail() { echo "stage.sh: $*" >&2; exit 1; }
# Guest names ignore case, so any spelling of either name collides, whatever its file type.
refuse_existing() {
    local found
    [[ ! -L $out ]] || fail "output directory is a symlink: $out"
    found=$(find "$out" -mindepth 1 -maxdepth 1 \( -iname xaudio2_7.dll -o -iname winmm.dll \) -print -quit)
    [[ -z $found ]] || fail "destination already exists: $found"
}

[[ ! -L $out ]] || fail "output directory is a symlink: $out"
mkdir -p "$out"
refuse_existing

work=$(mktemp -d "$out/.xaudio2-stage.XXXXXXXX")
staged=
cleanup() {
    local dll
    # Withdraw a partial pair, but only files that are still the ones linked below.
    if [[ -z $staged ]]; then
        for dll in "${dlls[@]}"; do
            if [[ ! -L $out/$dll && $out/$dll -ef $work/pair/$dll ]]; then rm -f "$out/$dll"; fi
        done
    fi
    rm -rf "$work"
}
trap cleanup EXIT

bash "$here/build.sh" "$work/xaudio2"
bash "$here/../wave/build.sh" "$work/wave"
mkdir "$work/pair"
mv "$work/xaudio2/xaudio2_7.dll" "$work/wave/winmm.dll" "$work/pair/"
for dll in "${dlls[@]}"; do
    [[ -f $work/pair/$dll && ! -L $work/pair/$dll && -s $work/pair/$dll ]] || fail "build did not produce $dll"
done

refuse_existing
# A hard link never replaces an existing name, even one created since the check.
for dll in "${dlls[@]}"; do ln -T "$work/pair/$dll" "$out/$dll"; done
staged=1
