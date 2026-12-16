#!/usr/bin/env bash
# Process-model benchmark as a regression test (track M).
# Builds the OS with os/mbench.fs (before kernel.fs) and a kernel hook that
# runs it when QEMU passes -fw_cfg opt/fsc/mbench, boots headless q35 -smp 1
# and checks:
#   phase 2   48 concurrent small-heap procs complete all round-trips
#   phase 4   the zero-copy pipeline copies 0 bytes
#   phase 5   churn: every child sees its captured buf; LEAKS=0
#   phase 7   dropped BufRefs never exhaust the buf pool (OK)
#   phase 8   gcBoundary: boundary collections find less live data than
#             mid-request ones and cost less GC time
#   phase 9   cross-proc reference checks report exactly the 2 planted cases
#   phase 10  buf capabilities: a handle that was not given is denied, an
#             explicit give + take works, stale handles stay dead, untaken
#             grants are swept at exit, no leak
#   phase 11  large bufs (8 / 32 / 100 MiB) under one handle: fill, copy
#             across chunk ends, chunk walk, pages back
#   no [BUFCAP] STRICT line (a converted proc broke the capability rules)
#   no PANIC, and "[MB] done" within MBC_TMO seconds of the VM starting.
# Env: MBC_ROOT (repo), MBC_OS (os/ source dir), MBC_DIR (work dir), MBC_TMO
# (1800), FSC, QEMU.
set -uo pipefail
R=${MBC_ROOT:-$(cd "$(dirname "$0")/.." && pwd)}
source "$R/scripts/hostfiles.sh"   # pinned OVMF / host files (b run)
TMO=${MBC_TMO:-1800}
W=${MBC_DIR:-$R/.cache/mbench_check/$$}
rm -rf "$W"; mkdir -p "$W/os" "$W/tmp" "$W/esp/EFI/BOOT"
trap 'rm -rf "$W/os" "$W/tmp" "$W/esp"' EXIT
export TMPDIR=$W/tmp
cp "${MBC_OS:-$R/os}"/*.fs "$W/os/"
cp "${MBC_OS:-$R/os}"/files.txt "$W/os/" 2>/dev/null
python3 -I - "$W/os/kernel.fs" <<'PY'
import sys; p=sys.argv[1]; s=open(p).read()
k='putS " (type help + Enter)\\n"\n'
assert k in s, "anchor (type help + Enter) missing"
s=s.replace(k, k + "mbRunIfAsked ()\n", 1); open(p,'w').write(s)
PY
FSC=${FSC:-$("$R/tools/build/b" path fsc | tail -1)}
if [ -f "$W/os/files.txt" ]; then
    mapfile -t FILES < <(grep -vE '^\s*(#|$)' "$W/os/files.txt")
elif [ -f "$R/scripts/os_files.sh" ]; then
    mapfile -t FILES < <(cd "$R" && bash "$R/scripts/os_files.sh")
elif [ -f "$R/os/files.txt" ]; then
    mapfile -t FILES < <(grep -vE '^\s*(#|$)' "$R/os/files.txt")
else
    mapfile -t FILES < <(sed -n '/^OS_FILES=(/,/^)/p' "$R/scripts/run_fake_gpu_vfio_user.sh" | grep -v '^OS_FILES=(\|^)' | tr ' ' '\n' | grep '\.fs$')
fi
(( ${#FILES[@]} > 0 )) || { echo "MBC FAIL no OS file list"; exit 1; }
ARGS=()
for f in "${FILES[@]}"; do
    [ "$f" = os/kernel.fs ] && ARGS+=("$W/os/mbench.fs")
    case $f in os/*) ARGS+=("$W/$f");; *) ARGS+=("$R/$f");; esac
done
"$R/tools/build/b" slot -- "$FSC" --emit-pe "$W/esp/EFI/BOOT/BOOTX64.EFI" "${ARGS[@]}" > "$W/build.log" 2>&1 \
    || { tail -20 "$W/build.log"; echo "MBC FAIL build"; exit 1; }
Q=${QEMU:-$("$R/tools/build/b" path qemu | tail -1)}
L=$W/serial.log
: > "$L"
rm -f "$W/vm.started"
"$R/tools/build/b" vm --weight 1 --max $((TMO + 120)) -- bash -c 'echo "$B_VM_STARTED" > "$0"; exec "$@"' "$W/vm.started" \
    "$Q" -machine q35 -m 1024 -smp 1 -vga none -net none -display none -serial "file:$L" -no-reboot \
    -drive if=pflash,format=raw,readonly=on,file="$OVMF_CODE" \
    -drive if=none,id=esp,format=raw,file=fat:rw:$W/esp -device ide-hd,drive=esp,bus=ide.5 \
    -fw_cfg name=opt/fsc/mbench,string=1 2>"$W/qemu.stderr" & QP=$!
until [ -s "$W/vm.started" ] || ! kill -0 $QP 2>/dev/null; do sleep 2; done
t0=$SECONDS
until grep -aq '\[MB\] done\|PANIC:' "$L" || ! kill -0 $QP 2>/dev/null || (( SECONDS - t0 > TMO )); do sleep 5; done
sleep 2; kill $QP 2>/dev/null; wait $QP 2>/dev/null
fail() { echo "MBC FAIL $* (log $L)"; exit 1; }
grep -aq 'PANIC:' "$L" && { grep -a -A12 'KERNEL PANIC' "$L" | cut -c1-160; fail "kernel panic"; }
grep -aq '\[MB\] done' "$L" || fail "no [MB] done within ${TMO}s"
mb() { grep -a "$1" "$L" | sed 's/.*\[MB\]/[MB]/' | head -1; }
num() { grep -oE "$1=[0-9]+" <<<"$2" | head -1 | cut -d= -f2; }
p2=$(mb 'phase 2 round-trips=');  [ -n "$p2" ] || fail "phase 2 did not finish"
p4=$(mb 'pipeline zero-copy');    [ "$(num copied-bytes "$p4")" = 0 ] || fail "zero-copy pipeline copied bytes: $p4"
p5=$(mb 'churn procs=')
[ "$(num procs "$p5")" = "$(num captured-buf-ok "$p5")" ] || fail "churn captured bufs: $p5"
grep -q 'LEAKS=0' <<<"$p5" || fail "churn leaks: $p5"
p7=$(mb 'drop allocs=');          grep -q ' OK' <<<"$p7" || fail "finalizer pressure: $p7"
nb=$(mb 'req-noboundary');        bd=$(mb 'req-boundary')
bl=$(num bndlive "$bd"); ol=$(num otherlive "$nb"); gb=$(num gctime "$bd"); gn=$(num gctime "$nb")
[ -n "$bl" ] && [ -n "$ol" ] && (( bl < ol )) || fail "boundary live $bl !< other $ol"
(( gb < gn )) || fail "boundary gctime $gb !< $gn"
p9=$(mb 'xheap reports=');        grep -q ' OK' <<<"$p9" || fail "xheap check: $p9"
p10=$(mb 'cap forged-denied=');   grep -q ' OK' <<<"$p10" || fail "buf capabilities: $p10"
p11=$(mb 'big bufs ');            grep -q 'OK' <<<"$p11" || { grep -a '\[MB\] big ' "$L" | head -4; fail "large bufs: $p11"; }
if grep -aq '\[BUFCAP\] STRICT' "$L"; then grep -a '\[BUFCAP\] STRICT' "$L" | head -5; fail "capability violation in a converted proc"; fi
echo "MBC PASS $p2 | zero-copy copied=0 | churn $(num captured-buf-ok "$p5")/$(num procs "$p5") LEAKS=0 | drop OK | boundary live $bl vs $ol, gctime $gb vs $gn | xheap OK | caps OK | big bufs OK"
