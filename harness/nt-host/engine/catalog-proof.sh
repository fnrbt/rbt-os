#!/usr/bin/env bash
# catalog-proof.sh CACHE OUT [--split-trace]
# Package the stock Notepad and Calculator as two independent Home applications,
# then build OUT as a catalog for NT_CATALOG=OUT scripts/test_nt_lifecycle.sh home.
# CACHE is the ReactOS module cache. Its engine (CACHE/engine-amd64, or
# RBT_ENGINE_CACHE) must already hold an ordinary "build.sh CACHE WORK --desktop".
# --split-trace compiles in the split engine's launch trace, for diagnosis only.
set -euo pipefail
if [[ $# -lt 2 || $# -gt 3 || $1 == -* || $2 == -* || ( $# == 3 && $3 != --split-trace ) ]]; then
    echo 'usage: catalog-proof.sh CACHE OUT [--split-trace]' >&2
    exit 2
fi
options=("${@:3}")
here=$(cd "$(dirname "$0")" && pwd)
cache=$(realpath -e -- "$1")
out=$(realpath -m -- "$2")
# catalog.py runs build.sh from another directory, so pass on an absolute path.
RBT_ENGINE_CACHE=$(realpath -m -- "${RBT_ENGINE_CACHE:-$cache/engine-amd64}")
export RBT_ENGINE_CACHE PATH="$cache/tools/usr/bin:$PATH"
apps=$RBT_ENGINE_CACHE/out/base/applications
for exe in notepad/notepad.exe calc/calc.exe; do
    if [[ ! -s $apps/$exe ]]; then
        echo "catalog-proof.sh: missing $apps/$exe; first run build.sh CACHE WORK --desktop" >&2
        exit 1
    fi
done

manifests=()
# package NAME LABEL DIALOGS. app.py describes the manifest.
package() {
    local name=$1 label=$2 dialogs=$3 dir=$out/apps/$1
    mkdir -p "$dir"
    llvm-objcopy --strip-debug "$apps/$name/$name.exe" "$dir/$name.exe"
    printf '{"id": "org.reactos.%s", "label": "%s", "exe": "%s.exe", "dialogs": "%s"}\n' \
        "$name" "$label" "$name" "$dialogs" > "$dir/package.json"
    manifests+=("$dir/package.json")
}
# Explorer's COM classes are not available to Notepad's stock Open and Save.
package notepad Notepad private
package calc Calculator explorer
python3 -B "$here/catalog.py" build "${options[@]}" "$cache" "$out" "${manifests[@]}"
