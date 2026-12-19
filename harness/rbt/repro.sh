#!/usr/bin/env bash
# Usage: tools/build/b run bash harness/rbt/repro.sh [--files-from MANIFEST]
# Compare complete EFI images made by independent rbtc/osimg processes, not
# cache hits: same cwd/TMPDIR twice, then a different cwd/TMPDIR and output path.
set -euo pipefail
D=$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)
R=$(cd "$D/../.." && pwd)
if [[ $# == 0 ]]; then
    set -- --files-from "$R/os/files.txt"
elif [[ $# != 2 || $1 != --files-from ]]; then
    echo 'Usage: repro.sh [--files-from MANIFEST]' >&2
    exit 2
fi
mkdir -p "$R/.cache"
W=$(mktemp -d -p "$R/.cache" rbt-repro.XXXXXX)
trap 'rm -rf "$W"' EXIT
A="$W/a"
B="$W/b/deeper/longer_directory_name"
build() {
    if ! "$R/tools/build/b" slot --tag rbt-repro -- bash "$D/image_build.sh" "$@" > "$W/build.log" 2>&1; then
        printf 'FAIL: image build in %s\n' "$1" >&2
        tail -40 "$W/build.log" >&2
        exit 1
    fi
}
same() {
    if ! cmp -s "$2" "$3"; then
        printf 'FAIL: %s differs (SHA-256):\n' "$1" >&2
        sha256sum "$2" "$3" >&2
        exit 1
    fi
    printf 'PASS: %s identical (%s bytes)\n' "$1" "$(stat -c %s "$2")"
}
build "$A" "$@"
mv "$A/image.efi" "$W/first.efi"
build "$A" "$@"
same 'OS image (same cwd/TMPDIR)' "$W/first.efi" "$A/image.efi"
build "$B" "$@"
same 'OS image (different cwd/TMPDIR)' "$A/image.efi" "$B/image.efi"
build "$A" --standalone "$D/repro_standalone.fs"
build "$B" --standalone "$D/repro_standalone.fs"
same 'standalone image (different cwd/TMPDIR)' "$A/image.efi" "$B/image.efi"
