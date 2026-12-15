#!/usr/bin/env bash
# jrun.sh NAME SEED_STEM [ENV=V ...]: accept_os (pinned, b run) on the J overlay EFI.
cd /home/dave/Dev/fsc || exit 2
n=$1 seed=$2; shift 2
efi=$(tools/build/b path efi --files $(cat ${JFILES:-.cache/J-os.files}) 2>/dev/null | tail -n 1)
d=$PWD/fakegpu/runs/J-$n
rm -rf "$d"; mkdir -p "$d"; cp "$efi" "$d/fsc-fakegpu-vfio-BOOTX64.EFI"
env "$@" SKIP_BUILD=1 SEED_STATE=$PWD/fakegpu/harness/reference/seed_$seed.json WORKDIR="$d" \
    B_SO=source timeout 3600 tools/build/b run fakegpu/harness/accept_os.sh > "$d.out" 2>&1
rc=$?
[[ $rc -eq 0 ]] && tools/build/b slim "$d" --pass >/dev/null 2>&1
echo "J-$n rc=$rc $(grep -a '^RESULT' "$d.out")"
