#!/usr/bin/env bash
set -euo pipefail
here=$(cd -- "$(dirname -- "$0")" && pwd)
cache=$(realpath -- "$1")
mkdir -p -- "$2"
work=$(realpath -- "$2")
export TMPDIR=$work
ulimit -c 0
if [[ $(uname -s)/$(uname -m) != Linux/x86_64 ]]; then
    printf '%s\n' 'demand experiment requires Linux x86-64' >&2
    exit 1
fi

src=$cache/src/ntoskrnl/mm/ARM3
(cd "$src" && sha256sum --check --quiet - <<'EOF'
977edcf670f4608f93b32d0ce28cbfe9fc31eee139032fd9206cc6bf20da8f13  pagfault.c
2eda2ba1ee2d04d9e414dc27e3ccd3d99c965f780664370667e7b7016779c03e  syspte.c
EOF
)
cat "$src/pagfault.c" "$here/entry.inc" > "$work/pagfault.c"
cp "$src/syspte.c" "$work/syspte.c"
patch --batch --fuzz=0 -s "$work/syspte.c" < "$here/../paging/syspte.patch"
objects=()
for unit in mm/ARM3/pagfault.c mm/ARM3/pfnlist.c mm/ARM3/syspte.c mm/amd64/init.c \
            mm/i386/page.c ke/amd64/spinlock.c ke/amd64/zeropage.S fixture.c; do
    source=()
    case "$unit" in
        mm/ARM3/pagfault.c|mm/ARM3/syspte.c) source=("$work/${unit##*/}") ;;
        fixture.c) source=("$here/fixture.c") ;;
    esac
    bash "$here/../unit.sh" "$cache" "$work" "$here/platform.h" "$unit" "${source[@]}"
    objects+=("$work/$unit.o")
done
ld -r --gc-sections -u demand_init -u demand_fault "${objects[@]}" -o "$work/demand.o"
cc -O2 -Wall -Wextra -Werror -fPIE -pie -Wl,-z,text "$here/linux.c" "$work/demand.o" -o "$work/demand"
timeout 8s "$work/demand"
