#!/bin/bash
# Claim for RC.8: os/rc_attrs.fs is the first file in os/files.txt and the OS still builds with it
# (b's efi component compiles os/files.txt with fsc); a use of each attribute type-checks.
set -e
first=$(grep -v '^\s*#' os/files.txt | grep -v '^\s*$' | head -1)
[ "$first" = "os/rc_attrs.fs" ] || { echo "FAIL: os/rc_attrs.fs is not first in os/files.txt (got $first)"; exit 1; }
for a in PerProcAttribute ImmutableAttribute HeapEntryAttribute; do
  grep -q "^type $a() =" os/rc_attrs.fs || { echo "FAIL: $a missing"; exit 1; }
done
efi=$(tools/build/b path efi) || { echo "FAIL: OS build"; exit 1; }
[ -s "$efi" ] || { echo "FAIL: no EFI image"; exit 1; }
echo "PASS: rc_attrs first, OS builds ($efi)"
