#!/bin/sh
set -eu
if [ "$#" -ne 1 ]; then echo "usage: $0 ABSOLUTE_OUTPUT_DIR" >&2; exit 2; fi
here=$(CDPATH= cd -- "$(dirname -- "$0")" && pwd)
"$here/build.sh" "$1" host
"${CC:-cc}" -std=c11 -O2 -Wall -Wextra -Werror -I"$here" -isystem "$1/rtl-include" \
    "$here/test.c" "$here/image_test.c" "$1/rtl.o" -o "$1/rtl-test"
"$1/rtl-test"
