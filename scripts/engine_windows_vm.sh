#!/bin/bash
# /bin/bash scripts/engine_windows_vm.sh WEIGHT MEMORY TIMEOUT COMMAND [ARGS...]
# Take a KVM VM slot for this process, then become COMMAND under the same PID.
# Run it as an external process: a harness shell may report a synthetic BASHPID.
set -euo pipefail
# Take the PID first: inside $(...) BASHPID is the substitution's.
holder=$BASHPID
die() { echo "engine_windows_vm.sh: $1" >&2; exit "${2:-1}"; }
(($# >= 4)) || die 'usage: engine_windows_vm.sh WEIGHT MEMORY TIMEOUT COMMAND [ARGS...]' 2
weight=$1 memory=$2 timeout=$3
shift 3
root=$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd -P)
# b exits 0 even when it could not get a slot; only the --print line proves admission.
admitted=$("$root/tools/build/b" vm hold --print --pid "$holder" --kvm --weight "$weight" \
    --mem "$memory" --max "$timeout" --tag engine-screen) || die 'b vm hold failed'
[[ $admitted =~ ^export\ B_VM_STARTED=[0-9]+\ B_VM_WAITED=[0-9]+$ ]] ||
    die 'b vm hold did not confirm a VM slot; not starting the driver'
exec "$@"
