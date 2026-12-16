#!/bin/bash
# tools/rbtcov/mkov.sh FSC OUT_TREE [OVERLAY_DIR...]
# Compose a tree to measure before sets land: FSC's os/, fakegpu/regs and fakenic/regs, then each
# overlay dir (laid out like the repo, e.g. a wave overlay) copied over it in order. If the result
# has os/addr.fs or os/addr_k.fs but files.txt does not list them, they are added (addr.fs first,
# addr_k.fs after proc.fs). Then: runall.sh RBT OUT_TREE OUTROOT --prelude OUT_TREE/os/rbt_prelude.fs --define ADDR64
FSC=$(cd "$1" && pwd); T=$2; shift 2
rm -rf "$T"; mkdir -p "$T/os" "$T/fakegpu/regs" "$T/fakenic/regs" "$T/compiler"
cp "$FSC"/os/*.fs "$FSC/os/files.txt" "$T/os/"
cp "$FSC/fakegpu/regs/intel_regs.fs" "$T/fakegpu/regs/"; cp "$FSC/fakenic/regs/igc_regs.fs" "$T/fakenic/regs/"
cp "$FSC/compiler/Main.fs" "$T/compiler/" 2>/dev/null || cp "$FSC/Main.fs" "$T/compiler/"
for ov in "$@"; do
  (cd "$ov" && find os fakegpu/regs fakenic/regs -name '*.fs' -o -name files.txt 2>/dev/null) | while read -r f; do
    mkdir -p "$T/$(dirname "$f")"; cp "$ov/$f" "$T/$f"; done
  echo "overlay: $ov"
done
L=$T/os/files.txt
[ -f "$T/os/addr.fs" ] && ! grep -qx 'os/addr.fs' "$L" && sed -i '0,/^os\/base.fs$/s//os\/addr.fs\nos\/base.fs/' "$L"
[ -f "$T/os/addr_k.fs" ] && ! grep -qx 'os/addr_k.fs' "$L" && sed -i 's/^os\/proc.fs$/os\/proc.fs\nos\/addr_k.fs/' "$L"
echo "tree: $T"
