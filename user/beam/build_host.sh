#!/usr/bin/env bash
# Build and run the host test suite for the rbt-os capability-scoped BEAM VM.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)

for tool in python3 gcc; do
    if ! command -v "$tool" >/dev/null 2>&1; then
        echo "error: $tool is required" >&2
        exit 1
    fi
done

tmp=$(mktemp -d)
trap 'rm -rf "$tmp"' EXIT

python3 "$here/mk_beam.py" --out-dir "$tmp/fixtures"

gcc -std=c11 -O2 -Wall -Wextra -Werror -pedantic \
    -o "$tmp/beam_host_test" \
    "$here/beam_iff.c" \
    "$here/beam_vm.c" \
    "$here/beam_host_test.c"

"$tmp/beam_host_test" "$tmp/fixtures"
