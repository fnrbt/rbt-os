#!/usr/bin/env bash
# Generate .class fixtures, compile host test runner with -Wall -Wextra -Werror, and run all tests.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)

if ! command -v python3 >/dev/null 2>&1 || ! command -v gcc >/dev/null 2>&1; then
    echo "error: python3 and gcc are required" >&2
    exit 1
fi

tmp=$(mktemp -d)
trap 'rm -rf "$tmp"' EXIT

python3 "$here/mk_class.py" "$tmp/fixtures"

gcc -std=c11 -O2 -Wall -Wextra -Werror \
    -I"$here" -I"$tmp/fixtures" \
    "$here/jvm_class.c" \
    "$here/jvm_vm.c" \
    "$here/jvm_host_test.c" \
    -o "$tmp/jvm_host_test"

"$tmp/jvm_host_test"
