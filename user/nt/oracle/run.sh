#!/bin/sh
# Run unchanged Wine bitmap test functions against the native RTL's pinned ReactOS object.
set -eu
if [ "$#" -ne 1 ]; then echo "usage: $0 ABSOLUTE_OUTPUT_DIR" >&2; exit 2; fi
case "$1" in /*) out=$1;; *) echo 'output directory must be absolute' >&2; exit 2;; esac
here=$(CDPATH= cd -- "$(dirname -- "$0")" && pwd)
mkdir -p "$out"
work=$(mktemp -d "$out/.oracle.XXXXXXXX")
trap 'rm -rf "$work"' EXIT HUP INT TERM
export TMPDIR="$work"
REACTOS_CACHE=${REACTOS_CACHE:-$out/cache}
export REACTOS_CACHE
bash "$here/../reactos-source.sh" modules/rostests/winetests/ntdll/rtlbitmap.c 2c78a27f80ee4e095b0aa10ffd8f89cc5ef35f128e62ce01974a024c9ca96fd7 "$work/rtlbitmap.c"
"$here/../rtl/build.sh" "$work" host
cp "$here/bitmap-harness.c" "$work/oracle.c"
for name in RtlInitializeBitMap RtlSetAllBits RtlClearAllBits RtlSetBits RtlClearBits; do
    awk -v name="test_$name" '
        $0 == "static void " name "(void)" { if (found++) exit 3; active=1 }
        active {
            print
            for (i=1; i<=length($0); i++) {
                c=substr($0,i,1)
                if (c=="{") { depth++; started=1 }
                else if (c=="}") depth--
            }
            if (started && depth==0) { done=1; active=0 }
        }
        END { if (found != 1 || !done) exit 4 }
    ' "$work/rtlbitmap.c" >> "$work/oracle.c"
done
cat >> "$work/oracle.c" <<'EOF'
int main(void)
{
    test_RtlInitializeBitMap();
    test_RtlSetAllBits();
    test_RtlClearAllBits();
    test_RtlSetBits();
    test_RtlClearBits();
    printf("Wine ntdll bitmap: %u assertions, %u failures\n", assertions, failures);
    return failures != 0;
}
EOF
"${CC:-cc}" -std=c11 -O2 -I"$here/../rtl" "$work/oracle.c" "$work/rtl.o" -o "$out/bitmap-oracle"
"$out/bitmap-oracle"
