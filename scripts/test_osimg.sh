#!/usr/bin/env bash
# Claimed test (track RB4, rbt switch W4): tools/osimg links RBTAOTM1 modules
# into a UEFI PE32+ BOOTX64.EFI that boots under OVMF (q35, TCG, headless).
#   1. build osimg (through the b build slot), run its in-process selftest
#   2. image "hello": hand-assembled module using every relocation kind
#      (CallRel, LeaRel, Abs64 at an Imm64 site, .data Abs64 table slot, an
#      Align-64 unit). COM1 must show "OSIMG HELLO PASS": rt_kernel_start got
#      a version-3 boot-info page with the memory map, the entry address in
#      RSI, a working function-table slot, and the entry ran.
#   3. image "fib": a module written by rbt's rbtc from F#
#      (tools/osimg/test/fib.fs, fixture fib.rbo.b64) linked with osimg's
#      stand-in runtime (gen-minirt). COM1 must show "rbt: fib 6765" and
#      "OSIMG MINIRT PASS rax=000000000000002a" (<main> returned 42).
# Env: TIMEOUT (60 s per boot), WORKDIR, QEMU_BIN, OVMF_CODE, KEEP=1,
#      OSIMG_KVM=1 (boot with -enable-kvm on a b KVM slot instead of TCG).
set -u
ROOT=${ROOT:-$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)}
source "$ROOT/scripts/hostfiles.sh"   # pinned OVMF under tools/build/b
W=${WORKDIR:-$ROOT/models/gpu/runs/test-osimg-$(date +%m%d-%H%M%S)-$$}
TIMEOUT=${TIMEOUT:-60}
rm -rf "$W"; mkdir -p "$W"
fail() { echo "FAIL: $*"; exit 1; }

# 1. build + selftest
DN="$ROOT/tools/build/dn"; [[ -x $DN ]] || DN=dotnet
# Local build slot only (B_REMOTE_BUILD_AFTER): a pool build copies back only
# into the dirs it shipped, and the candidate tree is read-only.
DLL=$W/art/bin/osimg/release/osimg.dll
B_REMOTE_BUILD_AFTER=999999 "$DN" build "$ROOT/tools/osimg/osimg.fsproj" -c Release --artifacts-path "$W/art" \
    -nodeReuse:false > "$W/build.log" 2>&1 \
    || { grep -E "error" "$W/build.log" | head -20; echo "EFI BUILD FAILED"; fail "osimg build"; }
OSIMG=(dotnet "$DLL")
[[ -f ${OSIMG[1]} ]] || { echo "EFI BUILD FAILED"; fail "osimg.dll missing"; }
"${OSIMG[@]}" selftest > "$W/selftest.log" 2>&1
tail -1 "$W/selftest.log"
grep -q "osimg selftest: PASS" "$W/selftest.log" || { cat "$W/selftest.log"; fail "osimg selftest"; }

# 2-3. images
mkimg() { # name link-args...
    local name=$1; shift
    local efi=$W/$name/esp/EFI/BOOT/BOOTX64.EFI
    mkdir -p "$(dirname "$efi")"
    "${OSIMG[@]}" link -o "$efi" --map "$W/$name/image.map" "$@" > "$W/$name/link.log" 2>&1 \
        || { cat "$W/$name/link.log"; echo "EFI BUILD FAILED"; fail "osimg link ($name)"; }
    [[ -s $efi ]] || { echo "EFI BUILD FAILED"; fail "no EFI ($name)"; }
    echo "EFI: $efi sha256=$(sha256sum "$efi" | cut -c1-16) built=$(stat -c %Y "$efi")"
}
mkdir -p "$W/hello" "$W/fib"
"${OSIMG[@]}" gen-hello "$W/hello/hello.rbo" > /dev/null || fail "gen-hello"
mkimg hello --entry osimg_test.entry "$W/hello/hello.rbo"
base64 -d "$ROOT/tools/osimg/test/fib.rbo.b64" > "$W/fib/fib.rbo" || fail "fixture"
"${OSIMG[@]}" dump "$W/fib/fib.rbo" > "$W/fib/fib.dump" || { cat "$W/fib/fib.dump"; fail "rbtc module unreadable"; }
"${OSIMG[@]}" gen-minirt "$W/fib/minirt.rbo" > /dev/null || fail "gen-minirt"
mkimg fib "$W/fib/minirt.rbo" "$W/fib/fib.rbo"

# 4. boot both
QEMU=${QEMU_BIN:-$ROOT/models/gpu/qemu/prefix/bin/qemu-system-x86_64}
[[ -x $QEMU || ! -x $ROOT/tools/build/b ]] || QEMU=$("$ROOT/tools/build/b" path qemu 2>/dev/null | tail -1)
[[ -x $QEMU ]] || fail "no QEMU ($QEMU)"
[[ -f $OVMF_CODE ]] || fail "no OVMF ($OVMF_CODE)"
if [[ -x $ROOT/tools/build/b ]]; then
    "$ROOT/tools/build/b" vm hold --pid "$BASHPID" --mem 512 --max $((TIMEOUT * 2 + 30)) --tag "test-osimg" \
        ${OSIMG_KVM:+--kvm} || true
fi
ACCEL=(); [[ ${OSIMG_KVM:-} = 1 ]] && ACCEL=(-enable-kvm -cpu host)
boot() { # name pass-regex fail-regex
    local name=$1 pass=$2 bad=$3 log=$W/$1/serial.log v=""
    : > "$log"
    "$QEMU" "${ACCEL[@]}" -machine q35 -m 256 -smp 1 \
        -drive "if=pflash,format=raw,readonly=on,file=$OVMF_CODE" \
        -drive "format=raw,file=fat:rw:$W/$name/esp" \
        -display none -vga none -monitor none -no-reboot -net none \
        -serial "file:$log" 2> "$W/$name/qemu-stderr.log" &
    local qp=$! i
    for ((i = 0; i < TIMEOUT * 2; i++)); do
        if grep -aqE "$pass" "$log"; then v=PASS; break; fi
        if grep -aqE "$bad" "$log"; then sleep 0.5; v=FAIL; break; fi
        kill -0 $qp 2> /dev/null || break
        sleep 0.5
    done
    kill $qp 2> /dev/null; wait $qp 2> /dev/null
    echo "--- $name COM1:"; grep -a "osimg\|OSIMG\|rbt:" "$log" | tr -d '\r'
    [[ $v = PASS ]] || { tail -c 400 "$log" | tr -d '\r'; tail -3 "$W/$name/qemu-stderr.log"; fail "$name: no '$pass' on COM1 (${v:-timeout}; $W)"; }
}
boot hello "OSIMG HELLO PASS" "OSIMG HELLO FAIL"
grep -aq "osimg: entry called" "$W/hello/serial.log" || fail "hello: entry not called"
boot fib "OSIMG MINIRT PASS rax=[0-9a-f]{16}" "OSIMG MINIRT FAIL"
grep -aq "rbt: fib 6765" "$W/fib/serial.log" || fail "fib: no 'rbt: fib 6765'"
grep -aq "OSIMG MINIRT PASS rax=000000000000002a" "$W/fib/serial.log" || fail "fib: <main> did not return 42"
echo "PASS: osimg images boot on OVMF (hand-assembled hello; rbtc F# fib on the stand-in runtime)"
[[ ${KEEP:-0} = 1 ]] || rm -rf "$W"
