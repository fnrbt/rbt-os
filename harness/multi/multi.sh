#!/usr/bin/env bash
# Combined device harness: ONE QEMU boot tests many devices.
#
#   harness/multi/multi.sh [--mode linux|os|both] [--require-all] [--machine q35|pc] DEV[:ARG]...
#   e.g. harness/multi/multi.sh --mode both gpu:gop_1024x768 nvme ahci xhci-kbd nic touchpad
#
# Each DEV is a hook directory (see harness/multi/README.md), looked up as
#   harness/multi/devices/DEV/host.sh   (stock QEMU devices, the GPU)
#   <ROOT>/models/*/multi/DEV/host.sh   (device tracks: models/nic/multi/nic, ...)
#   <ROOT>/*/multi/DEV/host.sh          (top-level tracks)
# The hooks are copied into the run dir first (runs never see a half-edited
# hook).  For every device multi.sh asks its hook for QEMU args (at the
# device's fixed PCI slot), guest kernel modules, initrd files and checks, then:
#   The linux and os phases run in parallel.
#   linux  boots the host's kernel (q35 + OVMF by default) with one initrd
#          holding every device's modules and guest.sh; each guest.sh runs in
#          turn, then dmesg is dumped; every hook's dev_linux_check judges it,
#          plus a "linux-kernel" check (boot finished, no unclaimed
#          WARN/BUG/Oops/panic, no QEMU errors).
#   os     boots the OS (EFI from OS_EFI or the build service's pin,
#          B_PIN_EFI tagged as RBT; neither = "EFI BUILD FAILED") on the same device set; every hook's
#          dev_os_check judges the OS serial log, plus "os-kernel" (no panic).
# Output: RUN/summary.txt (per-device PASS/FAIL/SKIP + overall), RUN/<mode>/:
#   serial.log, qemu-stderr.log, qemu-cmdline.txt, dmesg.txt, <dev>/ (the
#   device's guest.log, check.log and whatever its hook wrote).
# --require-all: require every requested device and kernel to pass in every selected mode.
# Exit: 0 all ran devices PASS (SKIPs allowed by default), 1 any FAIL, 77 nothing ran
# (every device skipped), 2 usage.
#
# Env: WORKDIR (default models/gpu/runs/multi-<ts>-<pid>), MODE, MACHINE,
#   MEMORY (MiB, default 1024), TIMEOUT (Linux, default 300), OS_TIMEOUT
#   (default 90; a backstop: the OS phase stops 2 s (DONE_GRACE) after every
#   device's dev_os_done regex -- defaults to OS_READY_RE (RBT dispatch) --
#   appeared, or at once on STOP_NOW_RE (panic), or POST_READY_MAX (10) s
#   after OS_READY_RE for markers that never come; OS_EARLY_STOP=0 waits it
#   out), ICOUNT (default shift=1,sleep=off; off = none), KVER,
#   QEMU_BIN, OS_EFI, EXTRA_QEMU_ARGS, KERNEL_APPEND, GUEST_TIMEOUT (per
#   guest.sh, default 150), USE_BUILD_SERVICE=0 (do not re-exec under
#   tools/build/b run).  Never uses /tmp.
set -uo pipefail
{
ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
cd "$ROOT"
if [[ -z "${B_PINNED:-}" && "${USE_BUILD_SERVICE:-1}" = "1" ]]; then
    pins="so qemu"
    [[ -n "${OS_EFI:-}" ]] || pins+=" efi"
    B_PINS="${B_PINS:-$pins}" "$ROOT/tools/build/b" run "$ROOT/harness/multi/multi.sh" "$@"
    exit $?
fi

# Guest-side host files (remote runs ship the build host's: tools/build/b
# B_REMOTE): MODROOT = a root with lib/modules/$KVER, lib/firmware and a
# merged modprobe.d; BUSYBOX = the busybox binary for the initrd.
MODP=(modprobe); MODI=(modinfo)
if [[ -n "${MODROOT:-}" ]]; then
    MODP+=(-d "$MODROOT"); [[ -d "$MODROOT/modprobe.d" ]] && MODP+=(-C "$MODROOT/modprobe.d"); MODI+=(-b "$MODROOT")
fi
FWROOT="${MODROOT:-}/lib/firmware"
BUSYBOX="${BUSYBOX:-/usr/bin/busybox}"

# Module files for modprobe name $1, dependencies first.  An "install" rule
# in modprobe.d (e.g. alsa-base.conf for snd and snd-pcm) replaces the insmod
# line in --show-depends: take the module that rule installs.
kmod_files() {
    local kind mp rest
    while read -r kind mp rest; do
        if [[ "$kind" = install ]]; then
            mp=$(sed -n 's/.*--ignore-install \([^ ]*\).*/\1/p' <<<"$rest")
            [[ -n "$mp" ]] && mp=$("${MODI[@]}" -k "$KVER" -n "$mp" 2>/dev/null)
            [[ -r "$mp" ]] && echo "$mp"
        elif [[ "$kind" = insmod ]]; then
            echo "$mp"
        fi
    done < <("${MODP[@]}" --show-depends -S "$KVER" "$1" 2>/dev/null)
}

MODE="${MODE:-linux}"
LIST_KMODS=0
REQUIRE_ALL=0
MACHINE="${MACHINE:-q35}"
DEVS=()
while (( $# )); do
    case "$1" in
        --mode) MODE=$2; shift 2 ;;
        --require-all) REQUIRE_ALL=1; shift ;;
        --machine) MACHINE=$2; shift 2 ;;
        --list-kmods) LIST_KMODS=1; shift ;;   # print the module files for DEV... (modprobe names) and exit
        -h|--help) sed -n '2,32p' "${BASH_SOURCE[0]}"; exit 0 ;;
        -*) echo "multi: unknown option $1" >&2; exit 2 ;;
        *) DEVS+=("$1"); shift ;;
    esac
done
if (( LIST_KMODS )); then
    [[ -n "${KVER:-}" ]] || { KVER=7.0.0-48-generic; [[ -e /boot/vmlinuz-6.17.0-22-generic ]] && KVER=6.17.0-22-generic; }
    for f in "${DEVS[@]}"; do kmod_files "$f"; done
    exit 0
fi
[[ ${#DEVS[@]} -eq 0 && -n "${DEVICES:-}" ]] && read -r -a DEVS <<<"$DEVICES"
# VM slot memory: guest RAM + expected dGPU LMEM touch (256 MiB, or the full
# FGPU_LMEM_GB/lmem= size when LMEM_SWEEP=1)
VM_MEM_EXTRA=0
if [[ " ${DEVS[*]} " == *platform=dg2* || " ${DEVS[*]} " == *" gpu:dg2"* || "${FGPU_PLATFORM:-}" = dg2 ]]; then
    VM_MEM_EXTRA=256
    _lg=${FGPU_LMEM_GB:-${LMEM_GB:-}}; [[ " ${DEVS[*]} " =~ lmem=([0-9]+) ]] && _lg=${BASH_REMATCH[1]}
    [[ "${LMEM_SWEEP:-0}" = 1 && -n "$_lg" ]] && VM_MEM_EXTRA=$(( _lg * 1024 ))
fi
case "$MODE" in linux|os|both) ;; *) echo "multi: --mode linux|os|both" >&2; exit 2 ;; esac
case "$MACHINE" in q35|pc) ;; *) echo "multi: --machine q35|pc" >&2; exit 2 ;; esac
(( ${#DEVS[@]} )) || { echo "usage: $0 [--mode linux|os|both] [--machine q35|pc] DEV[:ARG]..." >&2; exit 2; }

RUNS="${ROOT:?}/models/gpu/runs"
RUN="${WORKDIR:-$RUNS/multi-$(date +%m%d-%H%M%S)-$$}"
mkdir -p -- "$RUN" || exit 2
RUN="$(cd -- "$RUN" && pwd -P)" || exit 2
[[ -n "$RUN" && "$RUN" != / ]] || { echo "multi: unsafe run directory" >&2; exit 2; }
# provenance: exactly which tree this ran on (baseline + applied sets, or tree id + diff)
if [[ -n "${B_PROVENANCE:-}" && -r "$B_PROVENANCE" ]]; then cp "$B_PROVENANCE" "$RUN/provenance.txt"
elif [[ -x "$ROOT/tools/wave/w" ]]; then python3 -I "$ROOT/tools/wave/w" provenance "$ROOT" --out "$RUN/provenance.txt" >/dev/null 2>&1 || true; fi
# Never clean a caller's TMPDIR or a pre-existing directory in a reused run.
scratch=$(mktemp -d -- "$RUN/tmp.XXXXXXXX") || exit 2
readonly scratch
export TMPDIR="$scratch"
unset DISPLAY WAYLAND_DISPLAY
MEMORY_SET="${MEMORY:-}"
MEMORY="${MEMORY:-1024}"
TIMEOUT_SET="${TIMEOUT:-}"
GUEST_TIMEOUT_SET="${GUEST_TIMEOUT:-}"
TIMEOUT="${TIMEOUT:-300}"
OS_TIMEOUT="${OS_TIMEOUT:-90}"
GUEST_TIMEOUT="${GUEST_TIMEOUT:-150}"
source "$ROOT/scripts/timescale.sh"
OS_EARLY_STOP="${OS_EARLY_STOP:-1}"
OS_READY_RE="${OS_READY_RE:-\[RBT\] dispatch}"
STOP_NOW_RE="${STOP_NOW_RE:-KERNEL PANIC|\[PANIC\]|\*\*\* system halted}"
DONE_GRACE="${DONE_GRACE:-2}"
POST_READY_MAX="${POST_READY_MAX:-10}"
ICOUNT="${ICOUNT:-shift=1,sleep=off}"; [[ "$ICOUNT" = off ]] && ICOUNT=
QEMU_BIN="${QEMU_BIN:-$ROOT/models/gpu/qemu/prefix/bin/qemu-system-x86_64}"
if [[ -z "${KVER:-}" ]]; then
    KVER=7.0.0-48-generic
    [[ -e /boot/vmlinuz-6.17.0-22-generic ]] && KVER=6.17.0-22-generic
fi
source "$ROOT/scripts/hostfiles.sh"   # pinned OVMF / firmware / modules (b run)
OVMF_LINUX="$OVMF_FD"
OVMF_OS="$OVMF_CODE"
FWROOT="$FW_DIR"
# RAM below 4G (where stolen memory / DSM goes): pc splits at 3G once RAM >=
# 3.5G, q35 at 2G once RAM >= 2816M.
set_low_ram() {
    LOW_RAM_MB=$MEMORY
    if [[ $MACHINE = q35 ]]; then (( MEMORY >= 2816 )) && LOW_RAM_MB=2048
    else (( MEMORY >= 3584 )) && LOW_RAM_MB=3072; fi
    B_VM_MEM=$MEMORY      # declared to b vm's memory-aware admission
    export ROOT RUN MACHINE MEMORY LOW_RAM_MB KVER QEMU_BIN ICOUNT B_VM_MEM
}
set_low_ram

# ------------------------------------------------------------ hooks
declare -A ARG HOOK SLOT RES NOTE SECS
NAMES=()
find_hook() {
    local d=$1 c found=()
    [[ -r "$ROOT/harness/multi/devices/$d/host.sh" ]] && found+=("$ROOT/harness/multi/devices/$d")
    for c in "$ROOT"/models/*/multi/"$d" "$ROOT"/*/multi/"$d"; do
        [[ -r "$c/host.sh" ]] && found+=("$c")
    done
    (( ${#found[@]} == 1 )) && { echo "${found[0]}"; return 0; }
    (( ${#found[@]} > 1 )) && echo "AMBIGUOUS ${found[*]}"
    return 1
}
for spec in "${DEVS[@]}"; do
    d=${spec%%:*}; a=""; [[ "$spec" = *:* ]] && a=${spec#*:}
    [[ -n "${ARG[$d]+x}" ]] && { echo "multi: device $d given twice" >&2; exit 2; }
    NAMES+=("$d"); ARG[$d]=$a
    if h=$(find_hook "$d"); then
        mkdir -p "$RUN/hooks"; rm -rf "$RUN/hooks/$d"; cp -r "$h" "$RUN/hooks/$d"
        cp "$(dirname "$h")"/_*.sh "$RUN/hooks/" 2>/dev/null   # shared helpers (../_x.sh)
        HOOK[$d]="$RUN/hooks/$d"; echo "$d ${h#$ROOT/}" >>"$RUN/hooks/sources.txt"
    else
        HOOK[$d]=""; RES[$d]=SKIP
        if [[ "$h" = AMBIGUOUS* ]]; then RES[$d]=FAIL; NOTE[$d]="hook ambiguous: ${h#AMBIGUOUS }"
        else NOTE[$d]="no hook (harness/multi/devices/$d, models/*/multi/$d or */multi/$d)"; fi
    fi
done

# hook DEV MODE FN [ARGS]: run FN from DEV's host.sh in a subshell (defaults
# for missing functions are below).
hook() {
    local d=$1 m=$2 fn=$3; shift 3
    (
        set +u
        cd "$ROOT"
        export DEV=$d DEV_ARG="${ARG[$d]}" DEV_HOOK_DIR="${HOOK[$d]}" MODE=$m MULTI_MODE=$MODE
        export DEV_DIR="$RUN/$m/$d" SERIAL_LOG="$RUN/$m/serial.log" QEMU_STDERR="$RUN/$m/qemu-stderr.log"
        export DMESG="$RUN/$m/dmesg.txt" DEV_GUEST_LOG="$RUN/$m/$d/guest.log"
        mkdir -p "$DEV_DIR"
        DEV_SOCK_DIR=$(sock_dir "$DEV_DIR"); export DEV_SOCK_DIR    # hooks' UNIX sockets (108-byte limit)
        DEV_SLOT=""; DEV_KSITE=""
        # shellcheck disable=SC1091
        source "$DEV_HOOK_DIR/host.sh" || exit 3
        export DEV_ADDR="$DEV_SLOT" DEV_PCI="0000:00:$DEV_SLOT"
        case "$fn" in
            slot) echo "$DEV_SLOT"; exit 0 ;;
            ksite) echo "$DEV_KSITE"; exit 0 ;;
        esac
        if declare -F "$fn" >/dev/null; then "$fn" "$@"; exit $?; fi
        case "$fn" in
            dev_check_available|dev_prepare) exit 0 ;;
            dev_os_qemu_args) declare -F dev_qemu_args >/dev/null && { dev_qemu_args "$@"; exit $?; }; exit 0 ;;
            dev_qemu_args|dev_kmods|dev_kmod_args|dev_fw_filter|dev_files|dev_kernel_append|dev_os_done|dev_os_env|dev_memory|dev_guest_timeout) exit 0 ;;
            dev_linux_check|dev_os_check) echo "hook has no $fn"; exit 77 ;;
        esac
        echo "multi: unknown hook function $fn" >&2; exit 3
    )
}

# Guest time: a hook may ask for more (dev_guest_timeout, s: its guest script's
# budget); an explicit GUEST_TIMEOUT= wins.  The whole-VM TIMEOUT then grows to
# fit (boot + guest time + dmesg), unless TIMEOUT= was given.
if [[ -z "$GUEST_TIMEOUT_SET" ]]; then
    for d in "${NAMES[@]}"; do
        [[ -n "${HOOK[$d]}" ]] || continue
        w=$(hook "$d" linux dev_guest_timeout 2>/dev/null)
        [[ "$w" =~ ^[0-9]+$ ]] && (( w > GUEST_TIMEOUT )) && GUEST_TIMEOUT=$w
    done
fi
[[ -z "$TIMEOUT_SET" ]] && (( TIMEOUT < GUEST_TIMEOUT + 150 )) && TIMEOUT=$(( GUEST_TIMEOUT + 150 ))

# Guest RAM: a hook may ask for more (dev_memory, MiB); an explicit MEMORY= wins.
if [[ -z "$MEMORY_SET" ]]; then
    for d in "${NAMES[@]}"; do
        [[ -n "${HOOK[$d]}" ]] || continue
        w=$(hook "$d" linux dev_memory 2>/dev/null)
        [[ "$w" =~ ^[0-9]+$ ]] && (( w > MEMORY )) && MEMORY=$w
    done
    set_low_ram
fi

# Slots: each hook names its fixed PCI slot (DEV_SLOT); two devices may not share one.
declare -A SLOTOWNER
for d in "${NAMES[@]}"; do
    [[ -n "${HOOK[$d]}" ]] || continue
    s=$(hook "$d" linux slot); SLOT[$d]=$s
    if [[ -n "$s" && -n "${SLOTOWNER[$s]:-}" ]]; then
        RES[$d]=FAIL; NOTE[$d]="PCI slot $s already taken by ${SLOTOWNER[$s]}"; HOOK[$d]=""
    elif [[ -n "$s" ]]; then SLOTOWNER[$s]=$d; fi
done

# ------------------------------------------------------------ common QEMU
qemu_base() {  # mode -> QEMU_ARGS
    QEMU_ARGS=("$QEMU_BIN")
    [[ -n "$ICOUNT" ]] && QEMU_ARGS+=(-icount "$ICOUNT")
    if [[ $MACHINE = q35 ]]; then
        QEMU_ARGS+=(-machine q35 -global q35-pcihost.pci-hole64-size=64G)
    fi
    QEMU_ARGS+=(-object "memory-backend-memfd,id=fscmem,size=${MEMORY}M,share=on"
                -machine memory-backend=fscmem -m "$MEMORY" -smp 1
                -vga none -net none -nographic -serial mon:stdio -no-reboot)
}

# ACTIVE[mode] devices: hook present, available, prepared.
setup_devices() {  # mode
    local m=$1 d out rc
    ACTIVE=()
    for d in "${NAMES[@]}"; do
        [[ -n "${HOOK[$d]}" && -z "${RES[$m/$d]:-}" ]] || continue
        mkdir -p "$RUN/$m/$d"
        if ! out=$(hook "$d" "$m" dev_check_available 2>&1); then
            RES[$m/$d]=SKIP; NOTE[$m/$d]="not available: $(echo "$out" | tail -n 1)"; continue
        fi
        hook "$d" "$m" dev_prepare >"$RUN/$m/$d/prepare.log" 2>&1; rc=$?
        if (( rc == 77 )); then RES[$m/$d]=SKIP; NOTE[$m/$d]="prepare: $(tail -n 1 "$RUN/$m/$d/prepare.log")"; continue; fi
        if (( rc != 0 )); then RES[$m/$d]=FAIL; NOTE[$m/$d]="prepare failed: $(tail -n 1 "$RUN/$m/$d/prepare.log")"; continue; fi
        ACTIVE+=("$d")
    done
}

# run_qemu MODE TIMEOUT [REGEX...]: with regexes, QEMU is stopped (SIGTERM,
# so device models still finish and log) once the serial log matches every
# regex, or matches $STOP_NOW_RE; the timeout is only a backstop.
run_qemu() {
    local m=$1 t=$2; shift 2
    local raw="$RUN/$m/serial.raw" t0 tp r all
    printf '%q ' "${QEMU_ARGS[@]}" >"$RUN/$m/qemu-cmdline.txt"; echo >>"$RUN/$m/qemu-cmdline.txt"
    t0=$(date +%s.%N)
    timeout "${t}s" "${QEMU_ARGS[@]}" </dev/null >"$raw" 2>"$RUN/$m/qemu-stderr.log" &
    tp=$!
    QEMU_STOP=""
    local ready_at=""
    if (( $# )); then
        while kill -0 "$tp" 2>/dev/null; do
            if grep -aEq "$STOP_NOW_RE" "$raw" 2>/dev/null; then QEMU_STOP="stop marker"; break; fi
            all=1
            for r in "$@"; do grep -aEq -- "$r" "$raw" 2>/dev/null || { all=0; break; }; done
            (( all )) && { QEMU_STOP="every device done"; break; }
            # After the OS's end-of-init line, wait at most POST_READY_MAX
            # for devices whose marker never comes (e.g. no OS driver yet).
            if [[ -z "$ready_at" ]] && grep -aEq -- "$OS_READY_RE" "$raw" 2>/dev/null; then ready_at=$SECONDS; fi
            if [[ -n "$ready_at" ]] && (( SECONDS - ready_at >= POST_READY_MAX )); then
                QEMU_STOP="${POST_READY_MAX}s after OS ready; waiting on: $(for r in "$@"; do grep -aEq -- "$r" "$raw" || printf '/%s/ ' "$r"; done)"
                break
            fi
            sleep 0.25
        done
        if [[ -n "$QEMU_STOP" ]]; then
            sleep "$DONE_GRACE"
            kill -TERM "$tp" 2>/dev/null
        fi
    fi
    wait "$tp"; QEMU_RC=$?
    printf '%s\n' "$QEMU_RC" >"$RUN/$m/qemu-exit.txt"
    tr -d '\r' <"$raw" >"$RUN/$m/serial.log"; rm -f "$raw"
    QEMU_SECS=$(awk -v a="$t0" -v b="$(date +%s.%N)" 'BEGIN{printf "%.0f", b-a}')
    [[ -n "$QEMU_STOP" ]] && QEMU_SECS+="s, early stop: $QEMU_STOP" || QEMU_SECS+="s"
}

judge() {  # mode fn : per-device checks
    local m=$1 fn=$2 d rc
    for d in "${ACTIVE[@]}"; do
        [[ -z "${RES[$m/$d]:-}" ]] || continue
        hook "$d" "$m" "$fn" >"$RUN/$m/$d/check.log" 2>&1; rc=$?
        case $rc in
            0) RES[$m/$d]=PASS ;;
            77) RES[$m/$d]=SKIP ;;
            *) RES[$m/$d]=FAIL ;;
        esac
        NOTE[$m/$d]=$(grep -v '^\s*$' "$RUN/$m/$d/check.log" | tail -n 1 | cut -c1-120)
    done
}

# ------------------------------------------------------------ linux
run_linux() {
    local m=linux d f l
    mkdir -p "$RUN/$m"
    setup_devices $m
    if (( ${#ACTIVE[@]} == 0 )); then RES[$m/kernel]=SKIP; NOTE[$m/kernel]="no device to test"; return; fi
    qemu_base $m
    local kmods=(evdev) append="" W="$RUN/$m/initrd"
    declare -A margs=()
    declare -A fwre=()   # dev_fw_filter: MODULE -> ERE of the firmware names to ship
    rm -rf "$W"; mkdir -p "$W"/{bin,dev,proc,sys,tmp,mods,multi,lib/firmware}
    cp "$BUSYBOX" "$W/bin/busybox"; ln -s busybox "$W/bin/sh"
    # /bin/monotonic: guest CLOCK_MONOTONIC in s, which (unlike /proc/uptime and
    # date) does not advance across suspend.  Guest time budgets use it: under
    # icount sleep=off an rtcwake S3 cycle jumps boottime by the whole alarm.
    cat >"$W/bin/monotonic" <<'MONO'
#!/bin/sh
if [ -r /proc/timer_list ]; then awk '/^now at/ {printf "%d\n", $3 / 1000000000; exit}' /proc/timer_list; exit 0; fi
u=$(cut -d. -f1 /proc/uptime)
s=$(dmesg | awk '/Timekeeping suspended for/ {s += $(NF-1)} END {printf "%d", s}')
echo $(( u - s ))
MONO
    chmod 755 "$W/bin/monotonic"
    local order=()
    for d in "${ACTIVE[@]}"; do
        mapfile -t l < <(hook "$d" $m dev_qemu_args); QEMU_ARGS+=("${l[@]}")
        mapfile -t l < <(hook "$d" $m dev_kmods); kmods+=("${l[@]}")
        while read -r f l; do [[ -n "$f" ]] && margs[${f//-/_}]=$l; done < <(hook "$d" $m dev_kmod_args)
        while read -r f l; do [[ -n "$f" ]] && fwre[${f//-/_}]=$l; done < <(hook "$d" $m dev_fw_filter)
        append+=" $(hook "$d" $m dev_kernel_append | tr '\n' ' ')"
        while read -r src dst; do
            [[ -n "$src" ]] || continue
            mkdir -p "$W/$(dirname "$dst")"; cp -L "$src" "$W/$dst"
        done < <(hook "$d" $m dev_files)
        if [[ -r "${HOOK[$d]}/guest.sh" ]]; then
            cp "${HOOK[$d]}/guest.sh" "$W/multi/$d.sh"; order+=("$d")
        fi
    done
    # Base tools every guest gets beyond busybox: rtcwake (util-linux; the host
    # busybox has no applet) so suspend tests (IGT *-suspend-*, NIC resume) can
    # suspend via /dev/rtc0.  Libraries a hook already shipped are kept.
    local bt lib
    for bt in /usr/sbin/rtcwake; do
        [[ -x "$bt" && ! -e "$W/bin/$(basename "$bt")" ]] || continue
        cp -L "$bt" "$W/bin/"
        for lib in $(ldd "$bt" 2>/dev/null | grep -o '/[^ ]*'); do
            [[ -e "$W$lib" ]] || { mkdir -p "$W$(dirname "$lib")"; cp -L "$lib" "$W$lib"; chmod u+w "$W$lib"; }
        done
    done
    # Modules: dependency order, each once; firmware the modules name.
    declare -A seen=()
    local ins=() mp base
    for f in "${kmods[@]}"; do
        [[ -n "$f" ]] || continue
        while read -r mp; do
            base=$(basename "$mp"); [[ -n "${seen[$base]:-}" ]] && continue
            seen[$base]=1; cp "$mp" "$W/mods/$base"; ins+=("$base")
            while IFS= read -r fw; do
                [[ -n "$fw" ]] || continue
                l=${base%%.ko*}; l=${fwre[${l//-/_}]:-}
                [[ -z "$l" || "$fw" =~ $l ]] || continue
                mkdir -p "$W/lib/firmware/$(dirname "$fw")"
                if [[ -r "$FWROOT/$fw" ]]; then cp -L "$FWROOT/$fw" "$W/lib/firmware/$fw"
                elif [[ -r "$FWROOT/$fw.zst" ]]; then zstd -dqf -c "$FWROOT/$fw.zst" >"$W/lib/firmware/$fw" 2>/dev/null; fi
            done < <("${MODI[@]}" -F firmware "$mp" 2>/dev/null)
        done < <(kmod_files "$f")
    done
    # The same modules as a kmod tree (/lib/modules/$KVER + depmod indexes and
    # modprobe.d options = the insmod args), like an installed system: tests
    # that unload and reload a driver through libkmod (IGT igt_i915_driver_load,
    # i915_suspend@*-without-i915, module reload tests) find it by name.
    local km="$W/lib/modules/$KVER" mr="${MODROOT:-}/lib/modules/$KVER"
    mkdir -p "$km/kernel/multi" "$W/etc/modprobe.d"
    for f in "${ins[@]}"; do
        ln "$W/mods/$f" "$km/kernel/multi/$f" 2>/dev/null || cp "$W/mods/$f" "$km/kernel/multi/$f"
        l=${f%%.ko*}; l=${l//-/_}
        [[ -n "${margs[$l]:-}" ]] && echo "options $l ${margs[$l]}" >>"$W/etc/modprobe.d/multi.conf"
    done
    for f in modules.builtin modules.builtin.modinfo modules.order; do
        [[ -r "$mr/$f" ]] && cp "$mr/$f" "$km/$f"
    done
    "$(command -v depmod || echo /sbin/depmod)" -b "$W" "$KVER" 2>/dev/null || echo "multi: depmod failed (module reload by name unavailable)" >&2
    {
        echo '#!/bin/sh'
        echo '/bin/busybox --install -s /bin'
        echo 'mount -t proc proc /proc; mount -t sysfs sysfs /sys; mount -t devtmpfs devtmpfs /dev 2>/dev/null'
        echo 'echo "[multi] guest start: $(cat /proc/cmdline)"'
        echo 'for d in /sys/bus/pci/devices/*; do echo "[multi] pci $(basename $d) $(cat $d/vendor):$(cat $d/device) class=$(cat $d/class)"; done'
        for f in "${ins[@]}"; do
            l=${f%%.ko*}; l=${margs[${l//-/_}]:-}
            echo "insmod /mods/$f $l || echo \"[multi] insmod $f failed\""
        done
        echo 'sleep 4'
        for d in "${order[@]}"; do
            local pci="0000:00:${SLOT[$d]}"
            echo "echo '@@multi begin $d'"
            echo "DEV=$d DEV_ARG='${ARG[$d]}' DEV_PCI=$pci timeout $GUEST_TIMEOUT sh /multi/$d.sh check; echo \"@@multi end $d rc=\$?\""
        done
        echo 'echo "[probe] dmesg-begin"; dmesg; echo "[probe] dmesg-end"'
        echo 'echo "[probe] done"'
        echo 'sleep 1; echo b >/proc/sysrq-trigger; sleep 10'
    } >"$W/init"
    chmod +x "$W/init"
    (cd "$W" && find . -print0 | cpio --null -o --format=newc 2>/dev/null | gzip -1 >"$RUN/$m/initrd.cpio.gz")
    local K=${VMLINUZ:-}
    if [[ -z $K && -z ${B_PINNED:-} ]]; then
        K="$RUNS/.kernel/vmlinuz-$KVER"
        [[ -r $K ]] || K="/boot/vmlinuz-$KVER"
    fi
    [[ -r $K && -s $K ]] || { echo "multi: missing Linux kernel for $KVER; run under b run" >&2; exit 1; }
    QEMU_ARGS+=(-bios "$OVMF_LINUX" -kernel "$K" -initrd "$RUN/$m/initrd.cpio.gz"
        -append "console=ttyS0 earlycon=uart,io,0x3f8,115200 loglevel=8 log_buf_len=8M panic=-1 rdinit=/init$append ${KERNEL_APPEND:-}")
    # shellcheck disable=SC2206
    [[ -n "${EXTRA_QEMU_ARGS:-}" ]] && QEMU_ARGS+=($EXTRA_QEMU_ARGS)
    ts_scale TIMEOUT
    echo "multi linux: ${#ACTIVE[@]} device(s) [${ACTIVE[*]}], ${#ins[@]} modules, timeout ${TIMEOUT}s"
    run_qemu $m "$TIMEOUT"
    # per-device guest logs and the dmesg dump
    python3 -I - "$RUN/$m" <<'EOF'
import os, re, sys
d = sys.argv[1]
lines = open(os.path.join(d, "serial.log"), errors="replace").read().splitlines()
cur, out, dm = None, {}, None
for l in lines:
    m = re.match(r"@@multi (begin|end) (\S+)", l)
    if m:
        cur = m.group(2) if m.group(1) == "begin" else None
        if m.group(1) == "end":
            out.setdefault(m.group(2), []).append(l)
        continue
    if l.startswith("[probe] dmesg-begin"): dm = []; continue
    if l.startswith("[probe] dmesg-end"): cur = None; open(os.path.join(d, "dmesg.txt"), "w").write("\n".join(dm or []) + "\n"); dm = None; continue
    if dm is not None: dm.append(l)
    elif cur: out.setdefault(cur, []).append(l)
for k, v in out.items():
    os.makedirs(os.path.join(d, k), exist_ok=True)
    open(os.path.join(d, k, "guest.log"), "w").write("\n".join(v) + "\n")
EOF
    judge $m dev_linux_check
    # linux-kernel: boot finished, no unclaimed splats, no QEMU errors
    local ks=() kn
    for d in "${ACTIVE[@]}"; do kn=$(hook "$d" $m ksite); [[ -n "$kn" ]] && ks+=("$d=$kn"); done
    python3 -I "$ROOT/harness/multi/kcheck.py" linux "$RUN/$m" "${ks[@]}" >"$RUN/$m/kernel-check.log" 2>&1
    case $? in 0) RES[$m/kernel]=PASS ;; *) RES[$m/kernel]=FAIL ;; esac
    NOTE[$m/kernel]="$(tail -n 1 "$RUN/$m/kernel-check.log") (${QEMU_SECS})"
}

# ------------------------------------------------------------ os
run_os() {
    local m=os d l efi="${OS_EFI:-}" origin=OS_EFI envnote=""
    mkdir -p "$RUN/$m"
    # An explicit image wins. Otherwise a missing or wrong pin is a setup
    # failure: building another image here would test the wrong tree.
    if [[ -z "$efi" ]]; then
        if [[ ${B_PIN_EFI_COMPILER:-} != rbt ]]; then
            echo "EFI BUILD FAILED: no OS_EFI and no RBT EFI pin (B_PIN_EFI_COMPILER=${B_PIN_EFI_COMPILER:-unset}); run under tools/build/b run or pass OS_EFI" \
                | tee "$RUN/$m/efi-build.log" >&2
            RES[$m/kernel]=FAIL; NOTE[$m/kernel]="EFI BUILD FAILED (no OS_EFI or RBT EFI pin)"; return
        fi
        efi=${B_PIN_EFI:-}
        origin=B_PIN_EFI
    fi
    if [[ ! -s "$efi" ]]; then
        echo "EFI BUILD FAILED: $origin=${efi:-unset} is missing or empty" | tee "$RUN/$m/efi-build.log" >&2
        RES[$m/kernel]=FAIL; NOTE[$m/kernel]="EFI BUILD FAILED ($origin missing)"; return
    fi
    setup_devices $m
    if (( ${#ACTIVE[@]} == 0 )); then RES[$m/kernel]=SKIP; NOTE[$m/kernel]="no device to test"; return; fi
    # dev_os_env: KEY=VAL lines a device needs for the OS run (a workaround;
    # each use is noted).  Conservative merge: ICOUNT=off wins (otherwise all
    # must agree, else off); OS_TIMEOUT / POST_READY_MAX / DONE_GRACE take the
    # maximum.  Other keys are refused.
    local k v
    for d in "${ACTIVE[@]}"; do
        while IFS='=' read -r k v; do
            [[ -n "$k" ]] || continue
            envnote+="$d:$k=$v "
            case "$k" in
                ICOUNT)
                    if [[ "$v" = off || -z "$v" ]]; then ICOUNT=""
                    elif [[ -n "$ICOUNT" && "$ICOUNT" != "$v" ]]; then ICOUNT=""; envnote+="(icount conflict: off) "
                    fi ;;
                OS_TIMEOUT|POST_READY_MAX|DONE_GRACE)
                    if [[ "$v" =~ ^[0-9]+$ ]]; then (( v > ${!k} )) && printf -v "$k" '%s' "$v"
                    else envnote+="(ignored: not a number) "; fi ;;
                *) envnote+="(refused) " ;;
            esac
        done < <(hook "$d" $m dev_os_env)
    done
    ts_scale OS_TIMEOUT
    if [[ -n "$envnote" ]]; then
        echo "multi os: dev_os_env workaround in use: $envnote-> ICOUNT=${ICOUNT:-off} OS_TIMEOUT=$OS_TIMEOUT POST_READY_MAX=$POST_READY_MAX" \
            | tee "$RUN/$m/os-env.txt"
    fi
    echo "EFI: $efi sha256=$(sha256sum "$efi" | cut -c1-16) built=$(stat -c %Y "$efi")" | tee "$RUN/$m/efi-id.txt"
    echo "$efi" >"$RUN/$m/efi-path.txt"
    qemu_base $m
    # vvfat mirrors host permissions. OVMF updates FAT metadata before
    # booting; never propagate the build cache's read-only mode to this copy.
    install -Dm0644 "$efi" "$RUN/$m/esp/EFI/BOOT/BOOTX64.EFI"
    QEMU_ARGS+=(-drive "if=pflash,format=raw,readonly=on,file=$OVMF_OS")
    if [[ $MACHINE = q35 ]]; then
        # ESP on the last ICH9 AHCI port (port 0 is the ahci device's test disk)
        QEMU_ARGS+=(-drive "if=none,id=esp,format=raw,file=fat:rw:$RUN/$m/esp" -device ide-hd,drive=esp,bus=ide.5)
    else
        QEMU_ARGS+=(-drive "format=raw,file=fat:rw:$RUN/$m/esp")
    fi
    for d in "${ACTIVE[@]}"; do
        mapfile -t l < <(hook "$d" $m dev_os_qemu_args); QEMU_ARGS+=("${l[@]}")
    done
    # shellcheck disable=SC2206
    [[ -n "${EXTRA_QEMU_ARGS:-}" ]] && QEMU_ARGS+=($EXTRA_QEMU_ARGS)
    # Early stop: each device's dev_os_done regex (default: the OS's
    # end-of-init marker, OS_READY_RE) must have appeared; a panic stops now.
    local done_re=()
    for d in "${ACTIVE[@]}"; do
        l=$(hook "$d" $m dev_os_done | head -n 1); done_re+=("${l:-$OS_READY_RE}")
    done
    printf '%s\n' "${done_re[@]}" >"$RUN/$m/done-regexes.txt"
    echo "multi os: ${#ACTIVE[@]} device(s) [${ACTIVE[*]}], timeout ${OS_TIMEOUT}s (early stop)"
    if [[ "$OS_EARLY_STOP" = 1 ]]; then run_qemu $m "$OS_TIMEOUT" "${done_re[@]}"
    else run_qemu $m "$OS_TIMEOUT"; fi
    judge $m dev_os_check
    python3 -I "$ROOT/harness/multi/kcheck.py" os "$RUN/$m" >"$RUN/$m/kernel-check.log" 2>&1
    case $? in 0) RES[$m/kernel]=PASS ;; *) RES[$m/kernel]=FAIL ;; esac
    NOTE[$m/kernel]="$(tail -n 1 "$RUN/$m/kernel-check.log") (${QEMU_SECS})${envnote:+; dev_os_env: $envnote}"
}

# Each phase runs in its own subshell (in parallel) and hands its verdicts
# back through RUN/<mode>/results.tsv.
phase() {  # mode
    local m=$1 k vm_watchdog=1800
    mkdir -p "$RUN/$m"
    # Host-wide VM run slot: wait here (before any timer starts) until one of the
    # shared slots is free; held until this shell exits.  `tools/build/b status --vm`.
    ts_scale vm_watchdog
    "$ROOT/tools/build/b" vm hold --pid "$BASHPID" --mem "$(( ${MEMORY:-1024} + VM_MEM_EXTRA ))" --max "$vm_watchdog" --tag "multi $m $RUN" || exit 1
    if [[ $m = linux ]]; then run_linux; else run_os; fi
    for k in "${!RES[@]}"; do
        [[ $k = "$m/"* ]] && printf '%s\t%s\t%s\n' "$k" "${RES[$k]}" "${NOTE[$k]:-}"
    done >"$RUN/$m/results.tsv.tmp"
    mv "$RUN/$m/results.tsv.tmp" "$RUN/$m/results.tsv"
}
T0=$(date +%s)
PH=()
[[ $MODE = linux || $MODE = both ]] && PH+=(linux)
[[ $MODE = os || $MODE = both ]] && PH+=(os)
for m in "${PH[@]}"; do rm -f "$RUN/$m/results.tsv" "$RUN/$m/results.tsv.tmp"; done
for m in "${PH[@]}"; do phase "$m" >"$RUN/$m.phase.log" 2>&1 & done
wait
for m in "${PH[@]}"; do
    cat "$RUN/$m.phase.log"
    while IFS=$'\t' read -r k r n; do RES[$k]=$r; NOTE[$k]=$n; done <"$RUN/$m/results.tsv" 2>/dev/null
    [[ -n "${RES[$m/kernel]:-}" ]] || { RES[$m/kernel]=FAIL; NOTE[$m/kernel]="phase crashed (see $m.phase.log)"; }
done

# ------------------------------------------------------------ summary
nfail=0; nrun=0
{
    printf '%-6s %-14s %-5s  %s\n' MODE DEVICE RESULT NOTE
    for m in linux os; do
        [[ $MODE = $m || $MODE = both ]] || continue
        for d in kernel "${NAMES[@]}"; do
            r=${RES[$m/$d]:-${RES[$d]:-SKIP}}; n=${NOTE[$m/$d]:-${NOTE[$d]:-}}
            if (( REQUIRE_ALL )) && [[ $r != PASS && $r != FAIL ]]; then
                n="required check did not pass ($r): ${n:-no result}"
                r=FAIL
            fi
            [[ $d = kernel ]] && d=$m-kernel
            [[ $r = FAIL ]] && nfail=$((nfail+1))
            [[ $r = PASS && $d != *-kernel ]] && nrun=$((nrun+1))
            printf '%-6s %-14s %-5s  %s\n' "$m" "${d}${ARG[$d]:+:${ARG[$d]}}" "$r" "$n"
        done
    done
    echo
    if (( nfail )); then echo "MULTI: FAIL ($nfail failed; machine=$MACHINE; $(( $(date +%s) - T0 ))s; $RUN)"
    elif (( nrun == 0 )); then echo "MULTI: SKIP (no device ran; machine=$MACHINE; $RUN)"
    else echo "MULTI: PASS ($nrun device check(s); machine=$MACHINE; $(( $(date +%s) - T0 ))s; $RUN)"; fi
} | tee "$RUN/summary.txt"
rm -rf -- "${scratch:?}"
rc=1
grep -q '^MULTI: PASS' "$RUN/summary.txt" && rc=0
grep -q '^MULTI: SKIP' "$RUN/summary.txt" && rc=77
# verdict for the build service's pruner
{ echo "rc=$rc"; tail -n 1 "$RUN/summary.txt"; } >"$RUN/result.txt"
exit $rc
}
