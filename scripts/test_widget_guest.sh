#!/usr/bin/env bash
# Boot the caller-driven Dinah client with the normal Wisp QMP input probe.
# WIDGET_UNIT may name a prebuilt directory on a KVM-only host. Its three
# filenames are the same as for WISP_UNIT in test_render_probe.sh.
set -euo pipefail
cd "$(dirname "$0")/.."
work=$(mktemp -d "${WORKDIR:-${TMPDIR:-/tmp}}/widget.XXXXXXXX")
echo "WIDGET: $work"
if [[ -z ${WIDGET_UNIT:-} ]]; then
    WIDGET_UNIT=$work/unit
    mkdir "$WIDGET_UNIT"
    dinah=${DINAH:-../dinah/dinah}
    lib=$(dirname "$(realpath "$dinah")")/lib
    "$dinah" native-vm --target rbt-os "$WIDGET_UNIT/dinah.elf" --load
    # Only the first unit receives load and machine. Toolkit and timer
    # factories get exactly the capabilities the root delegates to them.
    for src in user/dinah/widget-surface "$lib/reactive" "$lib/layout" user/dinah/widget-{timer,frames}; do
        "$dinah" native-unit --target rbt-os "$src.dinah" "$work/${src##*/}.dnu"
        cat "$work/${src##*/}.dnu" >> "$WIDGET_UNIT/counters.dnu"
    done
    bash user/boxes/build.sh "$WIDGET_UNIT/blend.rbx" ../rbt-renderer/PixelRaster.fs user/boxes/Blend.fs
fi
if [[ ${1:-} == --build-only ]]; then exit 0; fi
GL=0 WISP_UNIT="$WIDGET_UNIT" WORKDIR="$work" bash scripts/test_render_probe.sh
python3 - "$work"/wisp.*/ > "$work/rows" <<'PY'
import sys
from pathlib import Path
from PIL import Image

root = Path(sys.argv[1])
for name, level in [("dinah", 0), ("dinah-click", 256), ("dinah-key", 0)]:
    with Image.open(root / f"{name}.png") as frame:
        square = frame.convert("RGB").crop((112, 148, 144, 180))
    for y in range(32):
        print("WIDGET", 2, level, y, *(int.from_bytes(bytes(square.getpixel((x, y))), 'big') for x in range(32)))
PY
# The comparison can also run separately on the build host with the rows file.
if [[ ${1:-} != --capture-only ]]; then
    dotnet fsi --exec scripts/test_widget.fsx "$work/rows" guest
fi
