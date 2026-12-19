#!/bin/bash
# The canonical OS manifest first declares the attributes used by pinned RBTC.
set -eu -o pipefail
R=$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)
first=$(awk '$1 !~ /^#/ && NF { print $1; exit }' "$R/os/files.txt")
[[ $first = os/rc_attrs.fs ]] || { echo "FAIL: os/rc_attrs.fs is not first in os/files.txt (got $first)"; exit 1; }
for a in PerProcAttribute ImmutableAttribute HeapEntryAttribute NoAllocArgAttribute; do
    grep -q "^type $a() =" "$R/os/rc_attrs.fs" || { echo "FAIL: $a missing"; exit 1; }
done
export B_REMOTE=''
if [[ -z ${B_PIN_DIR:-} ]]; then
    cd "$R"
    exec env B_PINS='efi nonative' "$R/tools/build/b" run bash scripts/test_rc_attrs.sh
fi
[[ ${B_PIN_EFI_COMPILER:-} = rbt && -s ${B_PIN_EFI:-} ]] \
    || { echo "FAIL: require a pinned RBT EFI"; exit 1; }
if ! LC_ALL=C objdump -p "$B_PIN_EFI" | awk '
    /file format pei-x86-64$/ { arch = 1 }
    $1 == "Subsystem" && $2 == "0000000a" { efi = 1 }
    END { exit !(arch && efi) }'; then
    echo "FAIL: not an x86-64 UEFI application: $B_PIN_EFI"
    exit 1
fi
grep -qE '[[:space:]]rt_kernel_start$' "$(dirname "$B_PIN_EFI")/image.map" \
    || { echo "FAIL: EFI link map lacks the native runtime entry point"; exit 1; }
echo "PASS: rc_attrs first; pinned native kernel links ($B_PIN_EFI)"
