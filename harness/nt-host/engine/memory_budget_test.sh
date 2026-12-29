#!/usr/bin/env bash
# Host regression test of memory_budget.h. Needs only a C compiler: no engine build
# and no cache.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT
"${CC:-gcc}" -std=gnu11 -O1 -g -Wall -Wextra -Werror \
    -fsanitize=address,undefined -fno-sanitize-recover=all \
    -o "$work/memory_budget_test" "$here/memory_budget_test.c"
"$work/memory_budget_test"
