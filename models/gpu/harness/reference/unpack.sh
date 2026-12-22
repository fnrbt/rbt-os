#!/bin/bash
# Decompress the committed reference captures (*.zst) next to themselves if the
# uncompressed file is missing or older.  The uncompressed files are gitignored.
set -euo pipefail
cd "$(dirname "${BASH_SOURCE[0]}")"
for z in linux_i915.jsonl.zst dma/*.bin.zst; do
    [[ -e $z ]] || continue
    f=${z%.zst}
    if [[ ! -e $f || $z -nt $f ]]; then
        zstd -d -q -f "$z" -o "$f"
        echo "unpacked $f"
    fi
done
