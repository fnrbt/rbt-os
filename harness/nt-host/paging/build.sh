#!/usr/bin/env bash
set -euo pipefail
here=$(cd -- "$(dirname -- "$0")" && pwd)
cache=$(realpath -- "$1")
mkdir -p -- "$2"
work=$(realpath -- "$2")
export TMPDIR=$work
ulimit -c 0
src=$cache/src/ntoskrnl/mm/ARM3
(cd "$src" && sha256sum --check --quiet - <<'EOF'
93e0ba3bef06fb15dc24b032e976a402108a2e0f2617f3871ee51279d9517b19  hypermap.c
6e88abafccb92fa01f0965740bc4bfef389b41d0b2c89e46e54e1c7b64407fc9  miarm.h
cc97d8dbf715ca23d68daf012cbc648d08e7978999763ed357fe707d06e0ae33  sysldr.c
EOF
)
# Redirect precisely the two live clears which bypass the inline PTE helpers.
cp "$src/hypermap.c" "$work/hypermap.c"
patch --batch --fuzz=0 -s "$work/hypermap.c" < "$here/hypermap.patch"
objects=()
for unit in mm/ARM3/hypermap.c mm/ARM3/sysldr.c mm/amd64/init.c mm/i386/page.c ke/amd64/spinlock.c arm.c; do
    source=()
    case "$unit" in
        mm/ARM3/hypermap.c) source=("$work/hypermap.c") ;;
        arm.c) source=("$here/arm.c") ;;
    esac
    bash "$here/../unit.sh" "$cache" "$work" "$here/platform.h" "$unit" "${source[@]}"
    objects+=("$work/$unit.o")
done
if [[ $3 == rbt ]]; then
    bash "$here/../unit.sh" "$cache" "$work" "$here/platform.h" guest.c "$here/guest.c"
    ld -r --gc-sections -u run "${objects[@]}" "$work/guest.c.o" -o "$work/paging.o"
elif [[ $3 == linux ]]; then
    ld -r --gc-sections -u arm_run "${objects[@]}" -o "$work/paging.o"
else
    exit 2
fi
