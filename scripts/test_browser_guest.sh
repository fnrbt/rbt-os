#!/usr/bin/env bash
# Offline JS compilation -> guest VM under .NET and freestanding rbtc.
set -euo pipefail
cd "$(dirname "$0")/.."
mkdir -p .cache
work=$(mktemp -d "$PWD/.cache/browser-guest.XXXXXXXX")
trap 'rm -rf "$work"' EXIT
export TMPDIR=$work
app=$(realpath "${BROWSER_BIN:-../browser/app/bin/Debug/net10.0}")
compiler=("${RBTC:-$(tools/build/b path rbtc)}")
if [[ ${compiler[0]} == *.dll ]]; then compiler=(dotnet "${compiler[0]}"); fi

dotnet build user/browser/GuestPack.fsproj -p:BrowserBin="$app" --artifacts-path "$work/out" --nologo -v:q
pack=(dotnet "$work/out/bin/GuestPack/debug/GuestPack.dll" "$app/js-runtime-blv4.fsharp+javascript.snap")
"${pack[@]}" user/browser/tile.html "$work/tile.rbj"
sed '/<script>/,$d' user/browser/tile.html >"$work/variant.html"
cat >>"$work/variant.html" <<'HTML'
<script>
  let hits = 0;
  const goal = 2 * 3;
  document.addEventListener('keydown', e => {
    if (e.shiftKey && e.key === 'K') e.preventDefault();
    if (e.defaultPrevented) hits = hits + 3;
    if (e.key === 'x') document.getElementById('tile').classList.remove('right');
  });
  document.addEventListener('keyup', key => {
    if (key.key === 'K' && hits === goal) document.getElementById('tile').classList.add('right');
  });
</script>
HTML
"${pack[@]}" "$work/variant.html" "$work/variant.rbj"
dotnet fsi --exec scripts/test_browser_guest.fsx "$work"
"${compiler[@]}" --run --entry main ../rbt-compiler/stdlib/BitConverter.fs \
    ../rbt-composit/src/ScenePolicy.fs ../rbt-renderer/{PixelRaster,RectScene}.fs \
    user/browser/{BrowserPaint,GuestJs,SceneChecks,GuestChecks}.fs "$work/Probe.fs" 2>&1 | tee "$work/native.log"
grep -qx 'result 42' "$work/native.log"
echo 'PASS: freestanding guest JS execution, event imports, pixels, damage and private DOMs'
