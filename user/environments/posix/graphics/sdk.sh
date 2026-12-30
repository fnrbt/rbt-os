#!/usr/bin/env bash
# Builds the unchanged RbtGlAbi.cs into OUT and records the Mesa reference there.
set -euo pipefail

die() { echo "sdk.sh: $*" >&2; exit 1; }

[[ $# -eq 1 && $1 == /* && -d $1 && -O $1 ]] ||
    die "usage: sdk.sh OUT (existing absolute directory you own)"
out=$1
here=$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd -P)
abi=$here/../../../avalonia/Avalonia.RbtOs/RbtGlAbi.cs

host=$(command -v dotnet) || die "dotnet not found"
root=$(dirname -- "$(readlink -f -- "$host")")
version=$(dotnet --version)
csc=$root/sdk/$version/Roslyn/bincore/csc.dll
[[ -f $csc ]] || die "no C# compiler at $csc"

# Newest installed reference pack that is not newer than the SDK's own runtime.
refs=
while IFS= read -r candidate; do
    framework=${candidate##*/net}
    if [[ -f $candidate/System.Runtime.dll ]] && (( ${framework%%.*} <= ${version%%.*} )); then
        refs=$candidate
    fi
done < <(printf '%s\n' "$root"/packs/Microsoft.NETCore.App.Ref/*/ref/net[0-9]* | sort -V)
[[ -n $refs ]] || die "no Microsoft.NETCore.App.Ref pack under $root/packs"

references=()
for assembly in "$refs"/*.dll; do references+=("-r:$assembly"); done
dotnet exec "$csc" -nologo -noconfig -nostdlib -target:library -unsafe \
    "-out:$out/RbtGlAbi.dll" "${references[@]}" "$abi"

# GLVND may prefer another driver, so name Mesa's vendor file; Consumer.fsx checks the result.
vendor=()
if [[ -n ${RBT_MESA_EGL_VENDOR:-} ]]; then
    [[ $RBT_MESA_EGL_VENDOR == /* && -f $RBT_MESA_EGL_VENDOR ]] ||
        die "RBT_MESA_EGL_VENDOR is not an existing absolute file: $RBT_MESA_EGL_VENDOR"
    vendor=("__EGL_VENDOR_LIBRARY_FILENAMES=$RBT_MESA_EGL_VENDOR")
elif [[ -f /usr/share/glvnd/egl_vendor.d/50_mesa.json ]]; then
    vendor=(__EGL_VENDOR_LIBRARY_FILENAMES=/usr/share/glvnd/egl_vendor.d/50_mesa.json)
fi

env -u LD_LIBRARY_PATH -u LD_PRELOAD "${vendor[@]}" EGL_PLATFORM=surfaceless LIBGL_ALWAYS_SOFTWARE=1 \
    dotnet fsi -r:"$out/RbtGlAbi.dll" --exec "$here/Mesa.fsx" "$out"
