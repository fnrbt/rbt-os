#!/usr/bin/env bash
# stage.sh REACTOS_CACHE RBTTCP_DLL ABSOLUTE_OUT: build the probes, copy the stock wsock32.dll and
# the given rbttcp.dll beside them, and check every binding. Nothing is booted.
#
# Opt-in: no build calls this. wsock32.dll must already be in the desktop split's client tree,
# which harness/nt-host/engine/build.sh builds. This only reads that tree and never runs ninja.
set -euo pipefail
[[ $# == 3 && $3 == /* ]] || { echo 'usage: stage.sh REACTOS_CACHE RBTTCP_DLL ABSOLUTE_OUT' >&2; exit 2; }
here=$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)
cache=$(realpath "$1")
provider=$(realpath "$2")
out=$3
stock=${RBT_ENGINE_CACHE:-$cache/engine-amd64}/client-amd64/dll/win32/wsock32/wsock32.dll
[[ -f $stock ]] || { echo "stage.sh: $stock is missing; build the desktop split first" >&2; exit 1; }
[[ ${provider##*/} == rbttcp.dll ]] || { echo "stage.sh: not an rbttcp.dll: $provider" >&2; exit 1; }

bash "$here/guest.sh" "$out"
cp "$stock" "$out/wsock32.dll"
[[ $out/rbttcp.dll -ef $provider ]] || cp "$provider" "$out/rbttcp.dll"
python3 -B "$here/validate.py" "$cache" "$out"
(cd "$out" && sha256sum wsockguest.exe wsockdeny.exe wsock32.dll rbttcp.dll)
cat <<EOF
Boot with RBT_NT_SPLIT=1 and --desktop, and
    RBT_NT_APP=$out/wsockguest.exe  (or wsockdeny.exe, without a grant)
    RBT_NT_DLLS=$out/wsock32.dll:$out/rbttcp.dll
EOF
