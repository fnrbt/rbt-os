#!/usr/bin/env bash
# Guest tools for the UVC oracle, fetched once into a cache (pinned .debs,
# sha256-checked, extracted as data; nothing installed on the host):
#   v4l-utils (v4l2-ctl, v4l2-compliance) + its libv4l libraries,
#   libjpeg-turbo8-dev (headers + static lib for uvccap's MJPEG decoder).
# Then builds the static uvccap.  Prints the cache dir.
#   usage: deps.sh [CACHE]   (default $ROOT/models/usb/runs/.deps)
set -euo pipefail
H="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
ROOT="${ROOT:-$(cd "$H/../../.." && pwd)}"
C="${1:-$ROOT/models/usb/runs/.deps}"
mkdir -p "$C/deb" "$C/x"
DEBS=(
 "v4l-utils=1.32.0-2ubuntu1 a7b608d1b6807c2b74a70bc5de7dce020e4b01963f1293628c50bd73c7dd5593"
 "libv4l-0t64=1.32.0-2ubuntu1 23b41e9e45ca64525f64f23e50d325123382225b68db18dd3a6b74be50a43cd4"
 "libv4lconvert0t64=1.32.0-2ubuntu1 aa9fbbedeb94f9def39a05f9d953d0c9a72b0dc8b59c944b53844ec25f23f2f5"
 "libv4l2rds0t64=1.32.0-2ubuntu1 393f6ce171bb6c3f9af64224fb6d7da15e0fb6a82f91c5e710be2c0c9c375619"
 "libjpeg-turbo8-dev=2.1.5-4ubuntu4 1f75dadc130553848448621d10fcc7cf750e43fece5e6250bef3e34c0cb31653"
)
exec 9>"$C/.lock"; flock 9
for e in "${DEBS[@]}"; do
    pv=${e%% *}; sum=${e##* }; p=${pv%%=*}; v=${pv#*=}
    f="$C/deb/${p}_${v}_amd64.deb"
    if [[ ! -r $f ]] || ! echo "$sum  $f" | sha256sum -c --quiet - 2>/dev/null; then
        (cd "$C/deb" && apt-get download "$pv" >/dev/null 2>&1) || { echo "deps: cannot download $pv" >&2; exit 1; }
        echo "$sum  $f" | sha256sum -c --quiet - || { echo "deps: sha256 mismatch for $f" >&2; rm -f "$f"; exit 1; }
    fi
    [[ -e "$C/x/.$p" ]] || { dpkg-deb -x "$f" "$C/x" && touch "$C/x/.$p"; }
done
if [[ ! -x "$C/uvccap" || "$H/uvccap.c" -nt "$C/uvccap" ]]; then
    gcc -O2 -Wall -Wno-format-truncation -static -I"$C/x/usr/include" -I"$C/x/usr/include/x86_64-linux-gnu" \
        -o "$C/uvccap.new" "$H/uvccap.c" "$C/x/usr/lib/x86_64-linux-gnu/libjpeg.a" -lm
    mv "$C/uvccap.new" "$C/uvccap"
fi
echo "$C"
