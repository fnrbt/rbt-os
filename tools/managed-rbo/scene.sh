#!/usr/bin/env bash
# Run the trusted Dinah scene client natively, or package the same executable
# for scripts/os_kvm.sh with OS_KVM_DINAH=OUTDIR. No system libraries in VM.
set -euo pipefail
root=$(cd "$(dirname "$0")/../.." && pwd)
unit=$root/user/dinah/scene.dinah
out=
case $# in
    0) ;;
    1) unit=$(realpath -e "$1") ;;
    2) [[ $1 == --guest ]] || exit 2; out=$(realpath -m "$2") ;;
    *) echo "usage: $0 [CLIENT.dinah | --guest NEWDIR]" >&2; exit 2 ;;
esac
cd "$root"
[[ $(uname -sm) == 'Linux x86_64' ]] || { echo 'Requires Linux x86-64' >&2; exit 1; }
compiler=$(dirname "$(realpath "${RBTC:-$(tools/build/b path rbtc)}")")
dinah=$(realpath -e "${DINAH:-../dinah/dinah}")
work=$(mktemp -d "$root/.cache/scene.XXXXXXXX")
trap 'rm -rf -- "$work"' EXIT
ulimit -c 0
cd tools/managed-rbo
dotnet build ManagedRbo.fsproj --artifacts-path "$work" -o "$work/host" -p:CompilerDir="$compiler" --nologo -v:q
host=$work/host/ManagedRbo.dll
dotnet "$host" emit-scene "$work/scene.rbo"
# Invoke the ordinary native VM generator with our port as platformUnit.
# Package translation uses the unmodified rbt-os high-window target.
cd "$(dirname "$dinah")"
units=()
for name in image layout runtime compiler loader abi semantics gc code diagnostics snapshot \
            locations translate control executable directory time network branches storage data; do
    units+=(--unit "${name}Unit" "native/$name.dinah")
done
"$dinah" run native/main.dinah --text program '' --executable output "$work/vm" \
    --text mode normal --text target native-vm --text grants none --bytes bytes \
    --text sourceLabel '' --unit platformUnit "$root/user/dinah/scene-platform.dinah" \
    --unit assemblerUnit native/x64.dinah --unit signUnit native/darwin/sign.dinah \
    --unit parserUnit compiler/parser.dinah --unit lexerUnit compiler/lexer.dinah \
    --unit lowerUnit compiler/lower.dinah --unit parsingUnit lib/parsing.dinah \
    --source textSource native/text.dinah --source collectionsSource native/collections.dinah "${units[@]}"
cd "$root"
"$dinah" native-unit --target rbt-os "$unit" "$work/counters.dnu"
dotnet "$host" link-scene "$work/vm" "$work/scene.rbo" "$work/dinah.elf"
chmod u+x "$work/dinah.elf"
if [[ -n $out ]]; then
    # ForeignApp.boot expects this provider grant, even though our port never uses it.
    bash user/boxes/build.sh "$work/blend.rbx" ../rbt-renderer/PixelRaster.fs user/boxes/Blend.fs
    mkdir -- "$out"
    mv -- "$work/"{dinah.elf,counters.dnu,blend.rbx} "$out/"
elif [[ $# == 0 ]]; then
    "$dinah" native-unit --target rbt-os user/dinah/scene-live.dinah "$work/live.dnu"
    timeout 10s python3 tools/managed-rbo/clients.py "$work"
else
    "$work/dinah.elf" < "$work/counters.dnu"
fi
