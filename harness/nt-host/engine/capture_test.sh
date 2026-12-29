#!/usr/bin/env bash
# Host regression test of split_capture.h and split_fsctl.h. Needs only a C
# compiler: no engine build and no cache.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT
"${CC:-gcc}" -std=gnu11 -O1 -g -Wall -Wextra -Werror -Wno-multichar -fno-strict-aliasing \
    -fsanitize=address,undefined -fno-sanitize-recover=all \
    -o "$work/capture_test" "$here/capture_test.c"
"$work/capture_test"
