#!/usr/bin/env bash
# Regression gate for the RBT compiler, OS and emulated Intel GPU.
#
#   models/gpu/harness/check_all.sh [quick|full]
#
# quick (~5 min):
#   rbtc-build     resolve the compiler built from the pinned RBT sources
#   rbt-tests      run the compiler regressions with that compiler
#   core-tests     models/gpu/Core/Tests (dotnet run -c Release)
#   regs-check     models/gpu/regs/RegsCheck
#   native-host    models/gpu/Native/test/host_test.c against the published .so
#   linux          Linux i915 strict verdict, in-QEMU, unseeded
#   os-gop         accept_os.sh on seed_gop_1024x768 (OS takeover + golden +
#                  Linux reverse check)
#   os-virtio-desktop  the stock-QEMU desktop milestone: scripts/test_os_desktop.sh
#                  with DEVICES="virtio bochs" (stock QEMU + OVMF, headless, no fake
#                  GPU): typed command reaches the console, screen equals the goldens
#                  models/gpu/harness/reference/os_desktop_{virtio,bochs}.png
# full: quick plus, for every models/gpu/harness/reference/seed_*.json,
#   os-<seed>      accept_os.sh SEED_STATE=<seed> (sink flags from the seed)
#   linux-<seed>   Linux strict verdict seeded with <seed>
#                  (platform adl-p seeds also run BACKLIGHT_TEST=1: the
#                  /sys/class/backlight writes must reach the model PWM duty)
#   multi-quick    harness/multi combined boot (q35; Linux + OS) of every
#                  device: gpu nvme ahci xhci-kbd nic touchpad (quick tier)
#   multi-desktop  full tier: paired laptop profile with audio, EC and three NICs
#   os-kvm-smp1/smp4  full tier: OS boot under real KVM (-cpu host;
#                  local nested KVM; the mdai pool item retired 12-16): console + ring-3 heartbeat
#   igt-kms-adls/adlp, gem, igt-gem-bat, gpupm, igt-pm-adlp/adls, igt-rps-adls, igt-freq-adlp   full tier: GPU-area regression
#                  boots (Linux; IGT kms lists on ADL-S/ADL-P, G3 GEM, G2 PM)
#   multi-*        full tier: pc variant, dual-pipe / 4K GPU sets, storage,
#                  nic and touchpad alone. Every requested device must pass.
#   fch-core-tests full tier: models/fch/Core/Tests (AMD FCH GPIO/I2C model unit
#                  tests; build output under the check dir, not the tree)
#   linux-q35, linux-q35-<seed>  the same on MACHINE=q35 + OVMF (BARs above
#                  4G) for gop_1024x768, edp1920x1080_dp2560x1440, edp_3840x2160
#   os-q35-<seed>  accept_os.sh MACHINE=q35 on those three seeds (golden +
#                  the Linux reverse check, also on q35)
#   (All canonical seeds are stolen-backed: the harness applies their
#   "stolen" block, i.e. --stolen-mb at the top of low RAM.)
#
# Env:
#   JOBS=N         max concurrent items (default 3; nproc/2 in wave gates)
#   RETRY=0        do not rerun a failed item (default: rerun once; a pass on
#                  the rerun is reported as "PASS (retry)" -- flaky)
#   ONLY=regex     run only items whose name matches
#   USE_BUILD_SERVICE=0  do not re-execute under `b run`; resolve RBT artifacts
#                       from the build store as needed
# Logs: models/gpu/runs/check-<timestamp>/ (summary.txt, <item>.log, item WORKDIRs).
# Exit 0 iff every item passes or is skipped.
# The published model .so and QEMU prefix are tested as they are: rebuild
# them first (models/gpu/Native: dotnet publish -c Release -r linux-x64;
# models/gpu/qemu/build.sh) if your change touches them.  Never uses /tmp.
#
# Build service (tools/build/README.md): by default this script re-executes
# itself as `tools/build/b run models/gpu/harness/check_all.sh ...`, which pins
# the RBT compiler and linker, the OS EFI, the Core tests, RegsCheck, and
# snapshots of the published model .so and QEMU prefix, and then runs
# snapshot copies of the harness scripts. Edits or rebuilds during the
# check cannot affect it; pins are recorded in <check dir>/pins.txt.
set -uo pipefail
# The whole body is one { } block, so bash parses all of it before running:
# editing this file while a check is in progress cannot break that check.
{
TIER="${1:-quick}"
case "$TIER" in quick|full) ;; *) echo "usage: $0 [quick|full]" >&2; exit 2 ;; esac
ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../../.." && pwd)"
cd "$ROOT"
B="$ROOT/tools/build/b"
if [[ -z "${B_PINNED:-}" && "${USE_BUILD_SERVICE:-1}" = "1" ]]; then
    B_ROOT="${B_ROOT:-$ROOT}" "$B" run "$ROOT/models/gpu/harness/check_all.sh" "$@"
    rc=$?
    if (( rc == 97 )); then
        echo "check_all: build service setup failed; not running without pins" >&2
    fi
    exit "$rc"
fi
TS="$(date +%m%d-%H%M%S)"
C="$(cd "$ROOT/models/gpu/runs" && pwd -P)/check-$TS"   # physical path (pinned runs use a shadow root)
# Two checks starting in the same second must not share a directory.
mkdir "$C" 2>/dev/null || { C="$C-$$"; mkdir -p "$C"; }
if [[ -n "${B_PROVENANCE:-}" && -r "$B_PROVENANCE" ]]; then cp "$B_PROVENANCE" "$C/provenance.txt"
elif [[ -x "$ROOT/tools/wave/w" ]]; then python3 -I "$ROOT/tools/wave/w" provenance "$ROOT" --out "$C/provenance.txt" >/dev/null 2>&1 || true; fi
export TMPDIR="$C/tmp"; mkdir -p "$TMPDIR"
unset DISPLAY WAYLAND_DISPLAY
ulimit -c 0   # no core dumps in the repo from crashing tests
# Default 3 concurrent items (VM fair share per track); wave gates (B_VM_PRIO=1) use nproc/2.
JOBS="${JOBS:-$( [[ "${B_VM_PRIO:-0}" != 0 ]] && echo $(( $(nproc) / 2 )) || echo 3 )}"; (( JOBS < 1 )) && JOBS=1
RETRY="${RETRY:-1}"
ONLY="${ONLY:-.}"
REF="$ROOT/models/gpu/harness/reference"
H="$ROOT/models/gpu/harness"
MODEL_SO="$ROOT/models/gpu/Native/bin/Release/net10.0/linux-x64/publish/libfakegpu_model.so"
QEMU_BIN="$ROOT/models/gpu/qemu/prefix/bin/qemu-system-x86_64"

{
    echo "tier=$TIER jobs=$JOBS retry=$RETRY"
    echo "git_head=$(git rev-parse --short HEAD 2>/dev/null)"
    [[ -n "${B_PIN_DIR:-}" ]] && echo "pinned=$B_PIN_DIR/pins.txt (copied to pins.txt)"
    for f in "$MODEL_SO" "$QEMU_BIN"; do
        [[ -e "$f" ]] && echo "artifact $(date -r "$f" '+%F %T') $(sha256sum "$f" | cut -c1-12) ${f#$ROOT/}" \
                      || echo "artifact MISSING ${f#$ROOT/}"
    done
} >"$C/env.txt"
cat "$C/env.txt"
[[ -n "${B_PIN_DIR:-}" && -r "$B_PIN_DIR/pins.txt" ]] && cp "$B_PIN_DIR/pins.txt" "$C/pins.txt"

# ---------------------------------------------------------------- items
# Each item is a function; it runs with cwd=$ROOT, its log is $C/<name>.log
# and its scratch dir is $C/<name>/ (passed as $1).  Return 0 = PASS.

rbtc_path() {
    local rbtc=${B_PIN_RBTC:-}
    if [[ -z "${B_PINNED:-}$rbtc" ]]; then
        rbtc=$("$B" path rbtc) || return
    fi
    [[ -x "$rbtc" ]] || { echo "no executable rbtc at ${rbtc:-B_PIN_RBTC unset}" >&2; return 1; }
    printf '%s\n' "$rbtc"
}

item_rbtc_build() { rbtc_path; }

item_rbt_tests() {
    local d=$1 rbtc
    rbtc=$(rbtc_path) || return
    mkdir -p "$d/tmp" || return
    RBTC="$rbtc" TMPDIR="$d/tmp" bash harness/rbt/regress.sh
}

item_core_tests() {
    local d=$1; mkdir -p "$d"
    if [[ -r "${B_PIN_CORETESTS:-}" ]]; then
        echo "build service: $B_PIN_CORETESTS"
        dotnet "$B_PIN_CORETESTS" 2>&1 | tail -n 40
    else
        dotnet run -c Release --project models/gpu/Core/Tests/FakeGpu.Core.Tests.fsproj 2>&1 | tail -n 40
    fi
    local rc=${PIPESTATUS[0]}
    return $rc
}

item_fch_core_tests() {
    local d=$1; mkdir -p "$d"
    if ! tools/build/dn build models/fch/Core/Tests/FakeFch.Core.Tests.fsproj -c Release \
            --artifacts-path "$d/art" -nodeReuse:false -v q >"$d/build.log" 2>&1; then
        grep -E "error" "$d/build.log" | head -n 20; echo "fakefch Core tests do not build"; return 1
    fi
    local dll; dll=$(find "$d/art" -name FakeFch.Core.Tests.dll -path "*bin*" | head -n 1)
    dotnet "$dll" 2>&1 | tail -n 40
    local rc=${PIPESTATUS[0]}
    rm -rf "$d/art"
    return $rc
}

item_regs_check() {
    local d=$1; mkdir -p "$d"
    if [[ -r "${B_PIN_REGSCHECK:-}" ]]; then
        echo "build service: $B_PIN_REGSCHECK"
        dotnet "$B_PIN_REGSCHECK" 2>&1 | tail -n 40
    else
        dotnet run -c Release --project models/gpu/regs/RegsCheck/RegsCheck.fsproj 2>&1 | tail -n 40
    fi
    return "${PIPESTATUS[0]}"
}

item_host_paths() {  # guest-side host files only via scripts/hostfiles.sh (b's pinned snapshot)
    bash "$ROOT/scripts/lint_hostpaths.sh" "$ROOT"
}
item_native_host() {
    local d=$1; mkdir -p "$d/out"
    [[ -r "$MODEL_SO" ]] || { echo "no model .so: $MODEL_SO"; return 1; }
    cc -O2 -Wall -o "$d/host_test" models/gpu/Native/test/host_test.c -ldl || return 1
    "$d/host_test" "$MODEL_SO" "$d/out" 2>&1 | tail -n 40
    return "${PIPESTATUS[0]}"
}

sink_args() {  # seed.json -> the model sink flags it was captured with
    python3 -I -c '
import json, sys
s = (json.load(open(sys.argv[1])).get("sinks") or {})
a = []
if s.get("edid_mode"): a += ["--edid-mode", s["edid_mode"]]
if s.get("ext_sink"): a += ["--ext-sink", s["ext_sink"]]
print(" ".join(a))' "$1"
}

seed_platform() { python3 -I -c 'import json,sys; print(json.load(open(sys.argv[1])).get("platform", "adl-s"))' "$1" 2>/dev/null; }

# BACKLIGHT_TEST check: every "[backlight] set P% -> brightness=B actual=A"
# from the guest must read back B = A = max*P/100, and the model must have
# logged a PWM duty of P% (+-1%) with the PWM on.
backlight_check() {  # $1 run dir
    python3 -I - "$1" <<'PY'
import glob, re, sys
d = sys.argv[1]
def text(pats):
    out = ""
    for pat in pats:
        for f in glob.glob(d + "/" + pat):
            out += open(f, errors="replace").read()
    return out
guest = text(["qemu.log", "serial*.log", "console*.log"])
model = text(["backend.log", "qemu.log"])
m = re.search(r"\[backlight\] (\S+) type=(\S+) max=(\d+)", guest)
if not m:
    print("backlight: FAIL no /sys/class/backlight device in the guest"); sys.exit(1)
dev, typ, mx = m.group(1), m.group(2), int(m.group(3))
duties = [100.0 * int(a) / int(b) for a, b in re.findall(r"i915 backlight controller=\d+ pwm=on(?: active-low)? duty=(\d+)/(\d+)", model) if int(b)]
sets = re.findall(r"\[backlight\] set (\d+)% -> brightness=(\d+) actual=(\d+)", guest)
bad = []
if len(sets) != 3: bad.append("%d brightness writes logged (want 3)" % len(sets))
for p, b, a in sets:
    want = mx * int(p) // 100
    if int(b) != want or int(a) != want: bad.append("set %s%%: brightness=%s actual=%s want %d" % (p, b, a, want))
    if not any(abs(x - int(p)) <= 1.0 for x in duties): bad.append("set %s%%: model never logged pwm=on duty %s%%" % (p, p))
print("backlight: %s %s type=%s max=%d model duties=%s" % ("FAIL" if bad else "PASS", dev, typ, mx, " ".join("%.1f%%" % x for x in duties)))
for b in bad: print("backlight:   " + b)
sys.exit(1 if bad else 0)
PY
}

item_linux() {  # $1 dir, $2 optional seed, $3 machine (pc|q35)
    local d=$1 seed=${2:-} bl=""
    export MACHINE=${3:-pc}
    rm -rf "$d"
    # Laptop (ADL-P) seeds also exercise /sys/class/backlight.
    [[ -n "$seed" && "$(seed_platform "$seed")" = adl-p ]] && bl=1
    if [[ -n "$seed" ]]; then
        BACKLIGHT_TEST=$bl BACKEND_MODE=inqemu SEED_STATE="$seed" EXTRA_MODEL_ARGS="$(sink_args "$seed")" \
            WORKDIR="$d" "$H/accept_linux.sh"
    else
        BACKEND_MODE=inqemu WORKDIR="$d" "$H/accept_linux.sh"
    fi
    local rc=$? blnote=""
    if [[ -n "$bl" ]]; then
        backlight_check "$d" | tee "$d.backlight" || rc=1
        blnote="; $(head -n 1 "$d.backlight" | cut -d' ' -f1-3)"
    fi
    grep -h '^VERDICT' "$d/verdict.txt" 2>/dev/null | head -n 1 | sed "s/^/NOTE=/; s/\$/$blnote/" >"$d.note"
    return $rc
}

# Manual runs resolve one shared EFI from the store, even if ONLY selects
# just a combined boot. A pinned run must use its native EFI pin.
gate_efi() {
    local efi=${B_PIN_EFI:-}
    if [[ -n "${B_PINNED:-}$efi${B_PIN_EFI_COMPILER:-}" ]]; then
        if [[ "${B_PIN_EFI_COMPILER:-}" != rbt || ! -s "$efi" ]]; then
            echo "check_all: missing native EFI pin (B_PIN_EFI=${efi:-unset}, B_PIN_EFI_COMPILER=${B_PIN_EFI_COMPILER:-unset})" >&2
            return 1
        fi
        printf '%s\n' "$efi"
    else
        shared_efi
    fi
}

shared_efi() (
    flock 9 || return
    local efi
    if [[ -s "$C/os-efi.path" ]]; then
        IFS= read -r efi <"$C/os-efi.path" || return
        if [[ -s "$efi" ]]; then printf '%s\n' "$efi"; return; fi
    fi
    efi=$("$B" path efi --files-from "$ROOT/os/files.txt") || return
    [[ -s "$efi" ]] || { echo "check_all: missing EFI at $efi" >&2; return 1; }
    printf '%s\n' "$efi" | tee "$C/os-efi.path"
) 9>"$C/os-efi.lock"

item_os() {  # $1 dir, $2 seed (or ""), $3 variant
    local d=$1 seed=${2:-} variant=${3:-base} efi
    rm -rf "$d"; mkdir -p "$d"
    efi=$(gate_efi) || return
    local env=(VARIANT="$variant" WORKDIR="$d" B_PIN_EFI="$efi" B_PIN_EFI_COMPILER=rbt SKIP_BUILD=0)
    [[ -n "$seed" ]] && env+=(SEED_STATE="$seed")
    env "${env[@]}" "$H/accept_os.sh"
}

# ---------------------------------------------------------------- runner
declare -A START END RC TRIES
ORDER=()
run_item() {  # name, function, args...  (runs in background, honours JOBS)
    local name=$1; shift
    [[ "$name" =~ $ONLY ]] || return 0
    ORDER+=("$name")
    while (( $(jobs -rp | wc -l) >= JOBS )); do sleep 0.5; done
    (
        local t0 t1 rc tries=1
        t0=$(date +%s.%N)
        "$@" "$C/$name" >"$C/$name.log" 2>&1; rc=$?
        if (( rc != 0 && rc != 77 )) && [[ "$RETRY" = "1" ]]; then
            mv "$C/$name.log" "$C/$name.try1.log"
            [[ -d "$C/$name" ]] && mv "$C/$name" "$C/$name.try1"
            tries=2
            "$@" "$C/$name" >"$C/$name.log" 2>&1; rc=$?
        fi
        t1=$(date +%s.%N)
        echo "$rc $tries $(awk -v a="$t0" -v b="$t1" 'BEGIN{printf "%.0f", b-a}')" >"$C/$name.status"
        # Retention: a passing item drops regenerable bulk (dumps, ESP/EFI
        # copies, initrds, disk images); KEEP_ARTIFACTS=1 keeps everything.
        if (( rc == 0 )) && [[ -x "$ROOT/tools/build/b" ]]; then
            "$ROOT/tools/build/b" slim "$C/$name" --pass >/dev/null 2>&1
        fi
    ) &
}
wait_all() { wait; }

# Wrappers so run_item can pass the item dir as the last-but-one arg.
w_linux() { local seed=$1 d=$2; item_linux "$d" "$seed" pc; }
w_linux_q35() { local seed=$1 d=$2; item_linux "$d" "$seed" q35; }
w_os() { local seed=$1 variant=$2 d=$3; item_os "$d" "$seed" "$variant"; }
w_os_q35() { local seed=$1 d=$2; MACHINE=q35 item_os "$d" "$seed" base; }
# Combined boots (harness/multi): one QEMU, many devices, Linux and OS.
# A missing requested device fails the paired verdict.
w_multi() {  # machine "devices" dir
    local machine=$1 devs=$2 d=$3 rc
    rm -rf "$d"
    local efi="${OS_EFI:-}"
    [[ -n "$efi" ]] || efi=$(gate_efi) || return
    # shellcheck disable=SC2086
    OS_EFI="$efi" USE_BUILD_SERVICE=0 WORKDIR="$d" "$ROOT/harness/multi/multi.sh" --mode both --require-all --machine "$machine" $devs
    rc=$?
    { printf 'NOTE='; awk '$1 ~ /^(linux|os)$/ && $3 ~ /^(PASS|FAIL)$/ {printf "%s/%s=%s ", $1, $2, $3}' "$d/summary.txt" 2>/dev/null
      echo; } >"$d.note"
    return $rc
}
# GPU-area regression items (full tier): Linux-only multi boots, one device
# each; a missing hook dir (e.g. a track's device not landed yet) = SKIP.
w_multi_linux() {  # machine "devices" dir
    local machine=$1 devs=$2 d=$3 rc h
    rm -rf "$d"
    for h in $devs; do h=${h%%:*}; [[ -d "$ROOT/harness/multi/devices/$h" || -d "$ROOT/models/gpu/multi/$h" ]] \
        || { mkdir -p "$d"; echo "no multi hook for $h" >"$d.note"; return 77; }; done
    # shellcheck disable=SC2086
    WORKDIR="$d" "$ROOT/harness/multi/multi.sh" --mode linux --machine "$machine" $devs
    rc=$?
    { printf 'NOTE='; awk '$1 == "linux" && $3 ~ /^(PASS|FAIL)$/ {printf "%s=%s ", $2, $3}' "$d/summary.txt" 2>/dev/null
      echo; } >"$d.note"
    return $rc
}
# Our OS under real KVM (-cpu host): faults TCG never shows.  Local nested KVM
# (devt) and the remote pool (mdai, bare-metal KVM).  rc 77 = SKIP (no KVM).
w_os_kvm() {  # smp where(local|remote) dir
    local smp=$1 where=$2 d=$3
    rm -rf "$d"; mkdir -p "$d"
    local efi="${OS_EFI:-}"
    [[ -n "$efi" ]] || efi=$(gate_efi) || return
    OS_EFI="$efi" SMP=$smp OS_KVM_WHERE=$where WORKDIR="$d" bash "$ROOT/scripts/os_kvm.sh"
}
# The OS as a desktop on stock QEMU devices (virtio-gpu; bochs-display = the
# GOP fallback): the user's stock-QEMU desktop milestone.  Uses the pinned EFI
# when b pinned one (same os/files.txt).
w_os_desktop() {  # dir
    local d=$1
    rm -rf "$d"; mkdir -p "$d"
    DEVICES="virtio bochs" WORKDIR="$d" EFI="${B_PIN_EFI:-}" bash "$ROOT/scripts/test_os_desktop.sh"
}
# long IGT lists (G3's gem BAT: ~240 s of tests + boot) get a longer budget
w_multi_linux_long() { TIMEOUT=900 GUEST_TIMEOUT=800 w_multi_linux "$@"; }
MULTI_ALL="gpu nvme ahci xhci-kbd nic touchpad"

T0=$(date +%s)
# Base checks. The regressions resolve rbtc independently so ONLY can
# select either compiler item.
run_item rbtc-build  item_rbtc_build
run_item core-tests  item_core_tests
run_item regs-check  item_regs_check
run_item native-host item_native_host
run_item host-paths  item_host_paths
run_item linux       w_linux ""
run_item rbt-tests   item_rbt_tests
run_item os-gop      w_os "$REF/seed_gop_1024x768.json" base
run_item multi-quick w_multi q35 "$MULTI_ALL"
run_item os-virtio-desktop w_os_desktop
if [[ "$TIER" = "full" ]]; then
    wait_all   # finish the base checks before starting the full matrix
    for s in "$REF"/seed_*.json; do
        n=$(basename "$s" .json); n=${n#seed_}
        [[ "$n" = gop_1024x768 ]] || run_item "os-$n" w_os "$s" base
        run_item "linux-$n" w_linux "$s"
    done
    # q35 + OVMF: 64-bit BARs above 4G, like a real platform.  Unseeded plus
    # single-pipe, dual-pipe and 4K seeds.
    run_item linux-q35 w_linux_q35 ""
    for n in gop_1024x768 edp1920x1080_dp2560x1440 edp_3840x2160; do
        run_item "linux-q35-$n" w_linux_q35 "$REF/seed_$n.json"
        run_item "os-q35-$n" w_os_q35 "$REF/seed_$n.json"
    done
    # Paired boots require every device on both guest kernels.
    # Read the ACPI baseline before EC battery injection. Exercise the lid
    # and backlight before the GPU probe takes DRM master until shutdown.
    run_item multi-desktop  w_multi q35 "acpi ec gpu:laptop_edp_1920x1080 audio:analog=alc256 nvme ahci xhci-kbd nic nic2 vnet touchpad:apic"
    run_item multi-pc       w_multi pc  "$MULTI_ALL"
    run_item multi-dual     w_multi q35 "gpu:edp1920x1080_dp2560x1440 nic touchpad"
    run_item multi-4k       w_multi q35 "gpu:edp_3840x2160 nvme ahci"
    run_item multi-storage  w_multi q35 "nvme ahci xhci-kbd"
    run_item multi-nic      w_multi q35 "nic"
    run_item multi-touchpad w_multi q35 "touchpad"
    run_item fch-core-tests item_fch_core_tests
    # GPU areas: KMS (ADL-S, ADL-P), GEM (G3's gemtest + IGT gem BAT list), PM (G2)
    run_item igt-kms-adls   w_multi_linux q35 "igt:kms"
    run_item igt-kms-adlp   w_multi_linux q35 "igt:kms,platform=adl-p"
    run_item gem            w_multi_linux q35 "gem"
    run_item igt-gem-bat    w_multi_linux_long q35 "igt:$ROOT/models/gpu/multi/gem/igt_gem_bat.txt"
    run_item gpupm          w_multi_linux q35 "gpupm"
    run_item igt-pm-adlp    w_multi_linux q35 "igt:pm_s2idle_adlp,platform=adl-p,seed=laptop_edp_1920x1080,sleep=s2idle,timeout=240"
    run_item igt-pm-adls    w_multi_linux q35 "igt:pm_s3_adls,sleep=deep,timeout=240"
    run_item igt-rps-adls   w_multi_linux q35 "igt:pm_rps_adls,timeout=240"
    run_item igt-freq-adlp  w_multi_linux q35 "igt:pm_freq_adlp,platform=adl-p,seed=laptop_edp_1920x1080,timeout=240"
    # OS under real KVM (L owns the ring-3 #GP under -cpu host: registered known failure)
    run_item os-kvm-smp1      w_os_kvm 1 local
    run_item os-kvm-smp4      w_os_kvm 4 local
fi
wait_all
# Buf capabilities (track M) over every OS boot of this run: FAIL on a
# [BUFCAP] STRICT line (a converted subsystem used/passed a buf it was not
# given); the note counts the remaining implicit transfers (audit mode).
item_bufcap_audit() { local d=$1; mkdir -p "$d"; bash "$ROOT/scripts/bufcap_audit.sh" "$C" "$d.note"; }
run_item bufcap-audit item_bufcap_audit
wait_all
T1=$(date +%s)

# ---------------------------------------------------------------- summary
note_for() {
    local n=$1
    if [[ -f "$C/$n/note" ]]; then sed 's/^NOTE=//' "$C/$n/note"; return; fi
    if [[ -f "$C/$n.note" && -s "$C/$n.note" ]]; then sed 's/^NOTE=//' "$C/$n.note"; return; fi
    grep -aE '^RESULT:|passed, [0-9]+ failed|^FAIL:' "$C/$n.log" 2>/dev/null | tail -n 2 | tr '\n' ' ' | cut -c1-110
}
nfail=0
{
    printf '%-34s %-13s %6s  %s\n' ITEM RESULT SECONDS NOTE
    if (( ${#ORDER[@]} == 0 )); then
        echo "FAIL: ONLY=$ONLY matched no $TIER checks"
        nfail=1
    fi
    for n in "${ORDER[@]}"; do
        if [[ -f "$C/$n.status" ]]; then read -r rc tries secs <"$C/$n.status"; else rc=99 tries=1 secs=0; fi
        if (( rc == 0 )); then res=PASS; (( tries > 1 )) && res="PASS (retry)"
        elif (( rc == 77 )); then
            res=SKIP
            if [[ "$ONLY" != . ]]; then nfail=$((nfail+1)); fi
        else res=FAIL; nfail=$((nfail+1)); fi
        printf '%-34s %-13s %6s  %s\n' "$n" "$res" "$secs" "$(note_for "$n")"
    done
    echo
    echo "tier=$TIER items=${#ORDER[@]} failed=$nfail wall=$((T1-T0))s logs=$C"
    if (( nfail == 0 )); then echo "CHECK: PASS"; else echo "CHECK: FAIL"; fi
} | tee "$C/summary.txt"
rm -rf "$C/tmp"
# (nfail was counted inside the piped block, i.e. a subshell)
grep -q '^CHECK: PASS$' "$C/summary.txt"
exit $?
}
