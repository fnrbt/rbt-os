#!/usr/bin/env bash
# Run the actual guest ELF under Linux, then compare its wire output with
# the managed browser worker and run the native scene/loader checks.
set -euo pipefail
cd "$(dirname "$0")/.."
work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT
export TMPDIR=$work DOTNET_PROCESSOR_COUNT=${DOTNET_PROCESSOR_COUNT:-2}
export BROWSER_IMAGE="$work/guest.pages"
bash user/browser/guest.sh "$BROWSER_IMAGE"
bash scripts/test_browser_scene.sh

# A different document must be compiled, not run while linking. Its state
# depends on actual DOM event cancellation, modifiers, closures and Map.
sed '/<script>/,$d' user/browser/tile.html >"$work/variant.html"
cat >>"$work/variant.html" <<'HTML'
<script>
  const counts = new Map();
  const tile = document.querySelector('#tile');
  document.addEventListener('keydown', e => {
    if (e.shiftKey && e.key === 'K') e.preventDefault();
    if (e.defaultPrevented) {
      let total = counts.get('hits') || 0;
      for (let i = 0; i < 3; i++) total++;
      counts.set('hits', total);
    }
    if (e.key === 'x') tile.classList.remove('right');
    if (e.key === 't') setTimeout(() => tile.classList.add('right'), 25);
  });
  document.addEventListener('keyup', e => {
    if (e.key === 'K' && counts.get('hits') === 6) tile.classList.add('right');
  });
</script>
HTML
bash user/browser/guest.sh "$work/variant.pages" "$work/variant.html"
printf '\x80K\xcb\xcbx' | timeout 5 "$work/variant.pages" >"$work/variant.wire"
printf '\x81x\xcb' | timeout 5 "$work/variant.pages" >"$work/reopen.wire"
timeout 15 dotnet fsi --exec scripts/test_browser_guest.fsx "$work"
compiler=("${RBTC:-$(tools/build/b path rbtc)}")
if [[ ${compiler[0]} == *.dll ]]; then compiler=(dotnet "${compiler[0]}"); fi
"${compiler[@]}" --run --entry main ../rbt-compiler/stdlib/BitConverter.fs \
    user/browser/EngineElf.fs "$work/ImageProbe.fs" 2>&1 | tee "$work/native.log"
grep -qx 'result 42' "$work/native.log"
echo 'PASS: native guest image, sparse load policy, document dispatch, real JS events and private DOMs'
