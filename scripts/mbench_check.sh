#!/usr/bin/env bash
# Process-model benchmark as a regression test (track M).
# Builds a native RBT EFI with harness/probes/mbench.fs and a kernel hook that
# runs it with -fw_cfg opt/fsc/mbench-full, boots headless q35 -smp 1
# and checks:
#   phase 2   48 concurrent small-heap procs complete all round-trips
#   phase 4   the zero-copy pipeline copies 0 bytes
#   phase 5   churn: every child sees its captured buf; LEAKS=0
#   phase 7   dropped BufRefs never exhaust the buf pool (OK)
#   phase 8   request-boundary collections find less live data than
#             mid-request ones and cost less GC time
#   phase 9   the compiler rejects both planted cross-heap references;
#             at runtime, legal copied closures stay private across collection
#   phase 10  buf capabilities: a handle that was not given is denied, an
#             explicit give + take works, stale handles stay dead, untaken
#             grants are swept at exit, no leak
#   phase 11  large bufs (8 / 32 / 100 MiB) under one handle: fill, copy
#             across chunk ends, chunk walk, pages back
#   no [BUFCAP] STRICT line (a converted proc broke the capability rules)
#   no PANIC, and "[MB] done" within MBC_TMO seconds of the VM starting.
# Env: MBC_ROOT (repo), MBC_OS (os/ source dir), MBC_DIR (work dir), MBC_TMO
# (1800), QEMU.
set -uo pipefail
R=${MBC_ROOT:-$(cd "$(dirname "$0")/.." && pwd)}
source "$R/scripts/hostfiles.sh"
source "$R/scripts/rbt_stress_efi.sh"
TMO=${MBC_TMO:-1800}
mode=${1:-}
fwcfg=opt/fsc/mbench-full
done_pattern='\[MB\] done'
if [[ $mode == --endpoints ]]; then
    fwcfg=opt/fsc/mbench-endpoints
    done_pattern='\[MB\] endpoints OK'
fi
W=${MBC_DIR:-$R/.cache/mbench_check/$$}
rm -rf "$W"; mkdir -p "$W/tmp" "$W/esp/EFI/BOOT"
trap 'rm -rf "$W/src" "$W/tmp" "$W/esp"' EXIT
export TMPDIR=$W/tmp
B=$R/tools/build/b
OS=${MBC_OS:-$R/os}
rbt_stress_efi "$R" "$W" "$OS" harness/probes/mbench.fs 'bootAPs ()' 'MBench.start ()' > "$W/build.log" 2>&1 \
    || { tail -20 "$W/build.log"; echo "MBC FAIL build"; exit 1; }

# Check both forbidden heap-entry roots with the pinned compiler in strict
# mode. The guest below exercises the corresponding legal private closures.
if [[ $mode != --endpoints ]]; then
    rbtc=${RBTC:-$("$B" path rbtc | tail -n 1)}
    isolation=$W/isolation.log
    if RBTC="$rbtc" bash "$R/harness/rbt/xheap.sh" --strict MB_UNSAFE "$R/scripts/rbt_mbench_isolation.fs" >"$isolation" 2>&1 ||
       [[ $(grep -cE '^  heap-entry root .* reaches mutable module value ' "$isolation") != 2 ]] ||
       ! grep -qE 'reaches mutable module value RbtMbenchIsolation\.mbStore ' "$isolation" ||
       ! grep -qE 'reaches mutable module value RbtMbenchIsolation\.mbCall ' "$isolation"; then
        tail -20 "$isolation"; echo "MBC FAIL cross-heap diagnostics"; exit 1
    fi
fi
Q=${QEMU:-${QEMU_BIN:-$("$B" path qemu | tail -1)}}
L=$W/serial.log
: > "$L"
rm -f "$W/vm.started"
"$B" vm --weight 1 --max $((TMO + 120)) -- bash -c 'echo "$B_VM_STARTED" > "$0"; exec "$@"' "$W/vm.started" \
    "$Q" -machine q35 -m 1024 -smp 1 -vga none -net none -display none -serial "file:$L" -no-reboot \
    -drive if=pflash,format=raw,readonly=on,file="$OVMF_CODE" \
    -drive if=none,id=esp,format=raw,file=fat:rw:$W/esp -device ide-hd,drive=esp,bus=ide.5 \
    -fw_cfg "name=$fwcfg,string=1" 2>"$W/qemu.stderr" & QP=$!
until [ -s "$W/vm.started" ] || ! kill -0 $QP 2>/dev/null; do sleep 2; done
t0=$SECONDS
until grep -aEq "$done_pattern|$stress_panic" "$L" || ! kill -0 $QP 2>/dev/null || (( SECONDS - t0 > TMO )); do sleep 2; done
sleep 2; kill $QP 2>/dev/null; wait $QP 2>/dev/null
fail() { echo "MBC FAIL $* (log $L)"; exit 1; }
grep -aEq "$stress_panic" "$L" && { grep -aE -A12 "$stress_panic" "$L" | cut -c1-160; fail "kernel panic"; }
grep -aq "$done_pattern" "$L" || fail "no completion marker within ${TMO}s"
if [[ $mode == --endpoints ]]; then
    echo 'MBC PASS typed endpoints'
    exit 0
fi
mb() { grep -a "$1" "$L" | sed 's/.*\[MB\]/[MB]/' | head -1 | tr -d '\r'; }
num() { grep -oE "$1=[0-9]+" <<<"$2" | head -1 | cut -d= -f2; }
p2=$(mb 'phase 2 round-trips=');  [ "$(num round-trips "$p2")" = 2304 ] || fail "phase 2 round-trips: $p2"
p4=$(mb 'pipeline zero-copy');    [ "$(num copied-bytes "$p4")" = 0 ] || fail "zero-copy pipeline copied bytes: $p4"
pc=$(mb 'pipeline copying');     [ "$(num copied-bytes "$pc")" = 4194304 ] || fail "copying pipeline reference: $pc"
p5=$(mb 'churn procs=')
[ "$(num captured-buf-ok "$p5")" = 72 ] || fail "churn captured bufs: $p5"
grep -q 'LEAKS=0' <<<"$p5" || fail "churn leaks: $p5"
p7=$(mb 'drop allocs=');          grep -q ' OK' <<<"$p7" || fail "finalizer pressure: $p7"
nb=$(mb 'req-noboundary');        bd=$(mb 'req-boundary')
bl=$(num bndlive "$bd"); ol=$(num otherlive "$nb"); gb=$(num gctime "$bd"); gn=$(num gctime "$nb")
[ -n "$bl" ] && [ -n "$ol" ] && (( bl < ol )) || fail "boundary live $bl !< other $ol"
[ -n "$gb" ] && [ -n "$gn" ] && (( 0 < gb && gb < gn )) || fail "boundary gctime $gb !< $gn"
p9=$(mb 'xheap isolation');       [ "$p9" = '[MB] xheap isolation OK' ] || fail "xheap check: $p9"
p10=$(mb 'cap forged-denied=');   grep -q ' OK' <<<"$p10" || fail "buf capabilities: $p10"
p11=$(mb 'big bufs ');            grep -q 'OK' <<<"$p11" || { grep -a '\[MB\] big ' "$L" | head -4; fail "large bufs: $p11"; }
if grep -aq '\[BUFCAP\] STRICT' "$L"; then grep -a '\[BUFCAP\] STRICT' "$L" | head -5; fail "capability violation in a converted proc"; fi
echo "MBC PASS $p2 | zero-copy copied=0 | churn $(num captured-buf-ok "$p5")/$(num procs "$p5") LEAKS=0 | drop OK | boundary live $bl vs $ol, gctime $gb vs $gn | xheap OK | caps OK | big bufs OK"
