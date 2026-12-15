#!/usr/bin/env bash
# jcomp.sh NAME [ENV=V ...]: compositor test (overlay script) on the J overlay EFI.
cd /home/dave/Dev/fsc || exit 2
n=$1; shift
efi=$(tools/build/b path efi --files $(cat .cache/J-os.files) 2>&1 | tail -n 1)
echo "efi=$efi"; [[ -s "$efi" ]] || exit 1
d=$PWD/fakegpu/runs/J-$n
rm -rf "$d"; mkdir -p "$d"; cp "$efi" "$d/fsc-fakegpu-vfio-BOOTX64.EFI"
env "$@" B_SO=source SKIP_BUILD=1 WORKDIR="$d" timeout 3600 tools/build/b run bash -c 'ROOT=$PWD bash /home/dave/Dev/fsc/.cache/J-B/scripts/test_compositor.sh' > "$d.out" 2>&1
echo "J-$n rc=$? $(grep -a 'COMPOSITOR:' "$d.out")"
