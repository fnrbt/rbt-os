#!/usr/bin/env bash
# Offline: .NET 10, FontTools 4.59.1, and Google Fonts
# ofl/notosans{jp,sc}/NotoSans{JP,SC}[wght].ttf (v2.004), named as below.
set -euo pipefail
cjk=$(realpath "${1:-$HOME/.local/share/fonts/noto-cjk}")
cd "$(dirname "$0")"
latin=../../../rbt-renderer/NotoSans-Regular.ttf # v2.015
sha256sum --check <<EOF
478c558ea716033cd60c03438f628dfa75694dcf6b5f6d505a2f05fd2b4f3823  $latin
c2f3b4d463500a2ddcd3849cded1fceeb9fd6d1c32e6cbecd568453ba50fc68f  $cjk/NotoSansJP.ttf
a3041811a78c361b1de50f953c805e0244951c21c5bd412f7232ef0d899af0da  $cjk/NotoSansSC.ttf
EOF
work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT
# Both variable fonts default to Thin. Freeze Regular before OpenType parsing;
# no bitmap resizing, hinting or rasterization happens in FontTools.
for face in JP SC; do
    fonttools varLib.instancer --quiet --no-recalc-timestamp "$cjk/NotoSans$face.ttf" wght=400 -o "$work/$face.ttf"
done
dotnet run --project UiFont.fsproj -p:NuGetAudit=false -- "$latin" "$work/JP.ttf" "$work/SC.ttf"
