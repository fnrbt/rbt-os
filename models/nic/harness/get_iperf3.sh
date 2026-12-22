#!/usr/bin/env bash
# Pinned iperf3 for the igc offload checks (guest client + host server).
# Downloads the Ubuntu .debs with `apt-get download`, each into its own fresh
# directory, checks the sha256 pins (per Ubuntu release), extracts them into a private prefix and
# prints that prefix (bin: $P/usr/bin/iperf3, libs: $P/usr/lib/x86_64-linux-gnu).
# The prefix is reused when its stamp matches.  libssl3/libcrypto3/libc come
# from the host (copied into the guest via ldd).
#   get_iperf3.sh [WORK]   (default: <repo>/.cache/models/nic/iperf3)
set -euo pipefail
ROOT=$(cd "$(dirname "${BASH_SOURCE[0]}")/../../.." && pwd)
WORK=${1:-$ROOT/.cache/models/nic/iperf3}
case "$(. /etc/os-release; echo "$VERSION_ID")" in
24.04) PINS=(
    "iperf3=3.16-1build2 33659f1b60346439ae6ce808c567563c4a0be8a63a22e08ee12f0392e669d72f"
    "libiperf0=3.16-1build2 75b5cdbeb48fa7798b1d3e5c80f74b0d4ea42b4c5bfa7c8129f808336bf173f9"
    "libsctp1=1.0.19+dfsg-2build1 744b9178739db560cc7eb8da41ac58798443b4ec9227bc3ccea66d8b527f69b9"
  ) ;;
*) PINS=(
    "iperf3=3.20-2 d250f399e089044b44b6bea8a773c8be04af3bdfbe69d4ca92c46bba0a08e6f8"
    "libiperf0=3.20-2 177daa30cb8b3d70646298c054355914cd9775c0249719d4abdded4f6aae51ae"
    "libsctp1=1.0.21+dfsg-1build2 92924c463cf0e6630b1e9fd3969d45b21558f7ecbf0c9ef12c80523669f8a271"
  ) ;;
esac
P=$WORK/prefix
STAMP=$P/.stamp-$(printf '%s\n' "${PINS[@]}" | sha256sum | cut -c1-16)
if [[ -e $STAMP && -x $P/usr/bin/iperf3 ]]; then echo "$P"; exit 0; fi
rm -rf "$P"; mkdir -p "$P" "$WORK/debs"
for pin in "${PINS[@]}"; do
    spec=${pin% *}; want=${pin#* }; pkg=${spec%%=*}
    d=$WORK/debs/$pkg
    rm -rf "$d"; mkdir -p "$d"
    (cd "$d" && apt-get download -q "$spec" >&2)
    f=$(ls "$d"/*.deb)
    got=$(sha256sum "$f" | cut -d' ' -f1)
    [[ $got == "$want" ]] || { echo "get_iperf3: $pkg sha256 $got, pinned $want" >&2; exit 1; }
    dpkg-deb -x "$f" "$P"
done
touch "$STAMP"
echo "$P"
