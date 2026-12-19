#!/usr/bin/env bash
set -euo pipefail
here=$(cd -- "$(dirname -- "$0")" && pwd)
cache=$(realpath -- "$1")
mkdir -p -- "$2"
work=$(realpath -- "$2")
export TMPDIR=$work
ulimit -c 0
src=$cache/src/ntoskrnl
(cd "$src" && sha256sum --check --quiet - <<'EOF'
f51195d731a135ab1632d9958ae8ac15b00732f6de9af88094afa55672659819  mm/amd64/procsup.c
2eda2ba1ee2d04d9e414dc27e3ccd3d99c965f780664370667e7b7016779c03e  mm/ARM3/syspte.c
96b0d4e40d5addab5884e59c65a17002d123461691443d84a38c3aba8ac383cb  mm/ARM3/pfnlist.c
93e0ba3bef06fb15dc24b032e976a402108a2e0f2617f3871ee51279d9517b19  mm/ARM3/hypermap.c
EOF
)
# procsup.c and the PFN allocator are unmodified. Only release paths which
# directly clear a live host alias need a source redirect.
for unit in syspte hypermap; do
    cp "$src/mm/ARM3/$unit.c" "$work/$unit.c"
    patch --batch --fuzz=0 -s "$work/$unit.c" < "$here/../paging/$unit.patch"
done
objects=()
for unit in mm/amd64/procsup.c mm/ARM3/syspte.c mm/ARM3/pfnlist.c mm/ARM3/hypermap.c mm/amd64/init.c mm/i386/page.c ke/amd64/spinlock.c io/iomgr/util.c roots.c; do
    source=()
    case "$unit" in
        mm/ARM3/syspte.c|mm/ARM3/hypermap.c) source=("$work/${unit##*/}") ;;
        roots.c) source=("$here/roots.c") ;;
    esac
    bash "$here/../unit.sh" "$cache" "$work" "$here/platform.h" "$unit" "${source[@]}"
    objects+=("$work/$unit.o")
done
ld -r --gc-sections -u roots_run -u roots_seed_parent "${objects[@]}" -o "$work/roots-linked.o"
cc -O2 -Wall -Wextra -Werror -fPIE -pie -Wl,-z,text "$here/linux.c" "$work/roots-linked.o" -o "$work/roots"
timeout 8s "$work/roots"
