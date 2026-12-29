#!/bin/bash
# os-kvm: boot our OS under real KVM (-enable-kvm -cpu host, q35) and check
# that it reaches the console and the ring-3 heartbeat without a panic.  TCG
# never shows some faults (e.g. the ring-3 iretq #GP under -cpu host), so
# this runs on a KVM host: locally when /dev/kvm is usable, else on the remote
# VM pool (tools/build/b B_REMOTE=mdai; inputs shipped, serial log returned).
# Ring-3 heartbeat (L): "Hello from C in ring 3!" plus either the preempt
# proof "isolated proc preempted n=3" (yield/preempt demo) or a run of five
# "." ticks (the sleeping ring-3 proc, SYSCALL 0x61).
# Env: SMP (1), TIMEOUT (120 s), WORKDIR, MEMORY (2048), OS_KVM_READY,
#      OS_KVM_HELLO, OS_KVM_ALIVE (ERE), OS_EFI (explicit image), B_REMOTE (mdai),
#      OS_KVM_WHERE: auto (local /dev/kvm if usable, else remote) | local | remote.
# Exit: 0 PASS, 1 FAIL, 77 SKIP (no KVM anywhere).
set -u
ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
SMP="${SMP:-1}"; TIMEOUT="${TIMEOUT:-120}"; MEMORY="${MEMORY:-2048}"
WORKDIR="${WORKDIR:-$ROOT/models/gpu/runs/os-kvm-smp$SMP-$(date +%m%d-%H%M%S)-$$}"
READY="${OS_KVM_READY:-[RBT] Ready.}"
HELLO="${OS_KVM_HELLO:-Hello from C in ring 3!}"
ALIVE="${OS_KVM_ALIVE:-isolated proc preempted n=3|\.\.\.\.\.}"
BAD='KERNEL PANIC|\[PANIC\]|\*\*\* system halted|#(GP|PF|UD|DF|TS|NP|SS|MC)[^+]*vector=|\[HV\] stop:'

# A dispatched KVM run must reach the pool, not retry itself if b falls back
# locally. In particular, a local fallback cannot count as a remote pass.
if [[ -n "${OS_KVM_REMOTE_DISPATCH:-}" && -z "${B_REMOTE_RUN:-}" ]]; then
    echo "os-kvm: SKIP (remote pool unavailable)"
    exit 77
fi

# /dev/kvm through the kvm group: shells from before `usermod -aG kvm` lack the
# gid (and the seat ACL comes and goes), so re-exec under `sg kvm` when needed
if [[ ! -w /dev/kvm && -z "${OS_KVM_SG:-}" ]] && getent group kvm | grep -qw "$(id -un)" && command -v sg >/dev/null; then
    export OS_KVM_SG=1
    exec sg kvm -c "$(printf '%q ' bash "${BASH_SOURCE[0]}" "$@")"
fi
WHERE="${OS_KVM_WHERE:-auto}"
[[ -n "${B_REMOTE_RUN:-}" ]] && WHERE=local          # already on the remote host
[[ $WHERE = auto ]] && { if [[ -w /dev/kvm ]]; then WHERE=local; else WHERE=remote; fi; }
if [[ $WHERE = remote ]]; then
    [[ -x "$ROOT/tools/build/b" ]] || { echo "os-kvm: SKIP (no /dev/kvm, no build service)"; exit 77; }
    pool=${B_REMOTE-mdai}
    case "${pool//[[:space:]]/}" in
        ''|0|local|no|off) echo "os-kvm: SKIP (remote pool disabled)"; exit 77 ;;
    esac
    pins=qemu
    image=${OS_EFI:-}
    ship=${B_REMOTE_SHIP:-}
    if [[ -n "$image" ]]; then
        [[ -s "$image" ]] || { echo "os-kvm: FAIL: missing OS EFI ($image)" >&2; exit 1; }
        image=$(realpath -e -- "$image") || exit 1
        # b splits B_REMOTE_SHIP on whitespace.
        [[ "$image" != *[[:space:]]* ]] || {
            echo "os-kvm: FAIL: cannot ship OS_EFI with whitespace in its path ($image)" >&2
            exit 1
        }
        ship+="${ship:+ }$image"
    else
        pins+=" efi"
    fi
    mkdir -p "$WORKDIR"
    OS_KVM_REMOTE_DISPATCH=1 OS_EFI="$image" B_REMOTE_SHIP="$ship" \
        B_REMOTE="$pool" B_PINS="$pins" B_REMOTE_MEM=$(( MEMORY + 512 )) WORKDIR="$WORKDIR" \
        "$ROOT/tools/build/b" run "$ROOT/scripts/os_kvm.sh" "$@"
    rc=$?
    (( rc == 97 )) && { echo "os-kvm: SKIP (remote pool unavailable)"; exit 77; }
    exit $rc
fi
[[ -w /dev/kvm ]] || { echo "os-kvm: SKIP (no usable /dev/kvm on $(hostname))"; exit 77; }
EFI="${OS_EFI:-}"
if [[ -z "$EFI" ]]; then
    [[ ${B_PIN_EFI_COMPILER:-} = rbt ]] || {
        echo "os-kvm: FAIL: pass OS_EFI or run with a pinned RBT EFI" >&2
        exit 1
    }
    EFI=${B_PIN_EFI:-}
fi
[[ -s "$EFI" ]] || { echo "os-kvm: FAIL: missing OS EFI (${EFI:-unset})" >&2; exit 1; }
# a local VM slot + one of the few KVM slots (nested KVM on devt); no-op remotely (B_VM_HELD)
if [[ -x "$ROOT/tools/build/b" ]]; then
    "$ROOT/tools/build/b" vm hold --pid "$BASHPID" --kvm --mem "$MEMORY" --max "$TIMEOUT" --tag "os-kvm smp=$SMP" || true
fi

QEMU="${QEMU_BIN:-$ROOT/models/gpu/qemu/prefix/bin/qemu-system-x86_64}"
source "$ROOT/scripts/hostfiles.sh"   # pinned OVMF / firmware / modules (b run)
OVMF="$OVMF_CODE"
mkdir -p "$WORKDIR/esp/EFI/BOOT"; install -m 0644 "$EFI" "$WORKDIR/esp/EFI/BOOT/BOOTX64.EFI"
LOG="$WORKDIR/serial.log"; : >"$LOG"
echo "os-kvm: host $(hostname) smp=$SMP mem=$MEMORY timeout=${TIMEOUT}s qemu=$("$QEMU" --version | head -1)"
extra=(-fw_cfg name=opt/fsc/boot-tests,string=1)
if [[ ${OS_KVM_USER_DIVIDE:-0} = 1 ]]; then extra+=(-fw_cfg name=opt/fsc/user-divide,string=1); fi
if [[ ${OS_KVM_COMPONENTS:-0} = 1 ]]; then extra+=(-fw_cfg name=opt/fsc/components,string=1); fi
if [[ ${OS_KVM_USER_PROCESS:-0} = 1 ]]; then extra+=(-fw_cfg name=opt/fsc/user-process-probe,string=1); fi
if [[ -n ${OS_KVM_DINAH:-} ]]; then
    extra+=(-fw_cfg name=opt/fsc/dinah,file="$OS_KVM_DINAH/dinah.elf"
            -fw_cfg name=opt/fsc/dinah-unit,file="$OS_KVM_DINAH/counters.dnu"
            -fw_cfg name=opt/fsc/caps-box,file="$OS_KVM_DINAH/blend.rbx")
elif [[ -n ${OS_KVM_CAPS:-} ]]; then
    extra+=(-fw_cfg name=opt/fsc/caps-box,file="$OS_KVM_CAPS/blend.rbx")
fi
if [[ -n ${OS_KVM_CAPS:-} ]]; then
    extra+=(-fw_cfg name=opt/fsc/caps,file="$OS_KVM_CAPS/client.elf")
fi
if [[ ${OS_KVM_APP_PROBE:-0} = 1 ]]; then extra+=(-fw_cfg name=opt/fsc/app-probe,string=1); fi
if [[ -n ${OS_KVM_BOX:-} ]]; then extra+=(-fw_cfg "name=opt/fsc/box,file=$OS_KVM_BOX"); fi
if [[ -n ${OS_KVM_BOX_WASM:-} ]]; then extra+=(-fw_cfg "name=opt/fsc/box-wasm,file=$OS_KVM_BOX_WASM"); fi
if [[ -n ${OS_KVM_PAGER:-} ]]; then extra+=(-fw_cfg "name=opt/fsc/pager,file=$OS_KVM_PAGER"); fi
if [[ ${OS_KVM_LOCAL_PAGER:-0} = 1 ]]; then extra+=(-fw_cfg "name=opt/fsc/local-pager,string=1"); fi
if [[ ${OS_KVM_PAGER_PAIR:-0} = 1 ]]; then extra+=(-fw_cfg "name=opt/fsc/pager-pair,string=1"); fi
if [[ ${OS_KVM_ENGINE:-0} = 1 ]]; then extra+=(-fw_cfg "name=opt/fsc/engine,string=1"); fi
if [[ ${OS_KVM_NT:-0} = 1 ]]; then extra+=(-fw_cfg name=opt/fsc/nt-probe,string=1); fi
if [[ -n ${OS_KVM_NT_PAGES:-} ]]; then extra+=(-fw_cfg "name=opt/fsc/nt-pages,file=$OS_KVM_NT_PAGES"); fi
if [[ -n ${OS_KVM_MEDIA:-} ]]; then
    extra+=(-fw_cfg name=opt/fsc/media-probe,string=1
            -fw_cfg "name=opt/fsc/media-image,file=$OS_KVM_MEDIA/decoder.elf"
            -fw_cfg "name=opt/fsc/media-fault,file=$OS_KVM_MEDIA/fault.elf"
            -fw_cfg "name=opt/fsc/media-img,file=$OS_KVM_MEDIA/red.avif"
            -fw_cfg "name=opt/fsc/media-av,file=$OS_KVM_MEDIA/movie.mp4")
fi
"$QEMU" -enable-kvm -cpu host -machine q35 -m "$MEMORY" -smp "$SMP" "${extra[@]}" \
    -drive "if=pflash,format=raw,readonly=on,file=$OVMF" \
    -drive "format=raw,file=fat:rw:$WORKDIR/esp" \
    -display none -vga none -monitor none -no-reboot -net none \
    -serial "file:$LOG" 2>"$WORKDIR/qemu-stderr.log" &
QP=$!
t0=$(date +%s); verdict=""
while :; do
    if grep -aqE "$BAD" "$LOG"; then verdict=FAIL; why="fault: $(grep -aE -m1 "$BAD" "$LOG" | cut -c1-160)"; break; fi
    if grep -aqF "$READY" "$LOG" && grep -aqF "$HELLO" "$LOG" && grep -aqE "$ALIVE" "$LOG"; then
        verdict=PASS; why="console + ring-3 heartbeat"; break; fi
    if ! kill -0 "$QP" 2>/dev/null; then verdict=FAIL; why="QEMU exited ($(tail -c 300 "$WORKDIR/qemu-stderr.log" | tr '\n' ' '))"; break; fi
    if (( $(date +%s) - t0 >= TIMEOUT )); then
        verdict=FAIL; why="timeout ${TIMEOUT}s: ready=$(grep -acF "$READY" "$LOG") hello=$(grep -acF "$HELLO" "$LOG") alive=$(grep -acE "$ALIVE" "$LOG")"; break
    fi
    sleep 1
done
sleep 2; grep -aqE "$BAD" "$LOG" && [[ $verdict = PASS ]] && { verdict=FAIL; why="fault after ready: $(grep -aE -m1 "$BAD" "$LOG" | cut -c1-160)"; }
kill "$QP" 2>/dev/null; sleep 1; kill -9 "$QP" 2>/dev/null; wait "$QP" 2>/dev/null
rm -rf "$WORKDIR/esp"
echo "os-kvm: $verdict ($why; $(( $(date +%s) - t0 ))s; $LOG)"
[[ $verdict = PASS ]]
