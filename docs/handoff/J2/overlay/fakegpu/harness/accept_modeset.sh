#!/usr/bin/env bash
# Unseeded modeset acceptance (track J2): the OS boots on a cold display
# (no firmware handoff), modesets every connected sink itself, the gfx demo
# runs on the result; then Linux i915 takes over the state the OS left.
#
# Env: WORKDIR, EXTRA_MODEL_ARGS (platform + sinks, e.g. "--platform adl-p
#   --ext-sink hdmi:1920x1080"), STOLEN_MB (default 128), EXPECT_LIT (outputs
#   the OS must light, default 2), EXPECT_RE (extra required OS log lines,
#   '|'-separated EREs), GOLDEN_DIR (pipe goldens <GOLDEN_DIR>/<NAME>_pipe<P>.png;
#   missing = report only), NAME, BLESS=1, SKIP_LINUX=1, CTL_SCRIPT (file of
#   "MARKER_RE<TAB>ctl command" lines: when MARKER_RE shows in the OS log the
#   command is written to the model ctl file; needs a model with --ctl-file).
set -uo pipefail
ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." 2>/dev/null && pwd)"
[[ -x "$ROOT/scripts/run_fake_gpu_vfio_user.sh" ]] || { echo "accept_modeset: cannot find the repo root (set ROOT)" >&2; exit 2; }
export WORKDIR="${WORKDIR:-$ROOT/fakegpu/runs/accept-modeset-$(date +%m%d-%H%M%S)-$$}"
mkdir -p "$WORKDIR"; WORKDIR="$(cd "$WORKDIR" && pwd)"
export BACKEND_MODE="${BACKEND_MODE:-inqemu}"
export STOLEN_MB="${STOLEN_MB:-128}"
export EXTRA_MODEL_ARGS="${EXTRA_MODEL_ARGS:-}"
# A seed carries the sinks it was captured with ("sinks": edid_mode,
# ext_sink, ext_port, tc_mode): the same monitors must be attached, or the
# restored registers describe a mode the model's sinks never offered.
# Flags already in EXTRA_MODEL_ARGS win.
if [[ -n "${SEED_STATE:-}" ]]; then
    EXTRA_MODEL_ARGS="$EXTRA_MODEL_ARGS $(python3 -I -c '
import json, sys
s = json.load(open(sys.argv[1])).get("sinks") or {}
have = sys.argv[2].split()
a = []
for key, flag in (("edid_mode", "--edid-mode"), ("ext_sink", "--ext-sink"), ("ext_port", "--ext-port"), ("tc_mode", "--tc-mode")):
    if s.get(key) and flag not in have: a += [flag, s[key]]
print(" ".join(a))' "$SEED_STATE" "$EXTRA_MODEL_ARGS")"
    export EXTRA_MODEL_ARGS
fi
export TIMEOUT="${TIMEOUT:-60}"
# The modeset runs in the GPU proc after "[fsc] Ready." (set JB): stop on the
# demo scene, not on Ready, or QEMU is stopped mid-modeset; TIMEOUT is the backstop.
export DONE_RE="${DONE_RE-\[GFX\] demo scene presented|KERNEL PANIC|\*\*\* system halted}"
[[ -n "${CTL_SCRIPT:-}" ]] && export DONE_RE="${DONE_RE_CTL:-\[HPD\] script done|KERNEL PANIC|\*\*\* system halted}"
export DUMP_STATE="$WORKDIR/fsc_state.json" DMA_SNAPSHOT_DIR="$WORKDIR/dma"
export TRACE="${TRACE:-0}" HW_LINT=1 FRAME_DUMP_DIR="${FRAME_DUMP_DIR-}"
NAME="${NAME:-$(basename "$WORKDIR")}"
EXPECT_LIT="${EXPECT_LIT:-2}"
rm -rf "$DMA_SNAPSHOT_DIR" "$DUMP_STATE"
QLOG="$WORKDIR/fsc-fakegpu-vfio-qemu.log"; BLOG="$WORKDIR/fsc-fakegpu-vfio-backend.log"
fails=()
ctlpid=""
if [[ -n "${CTL_SCRIPT:-}" ]]; then
    CTL="$WORKDIR/model.ctl"; : >"$CTL"
    export EXTRA_MODEL_ARGS="$EXTRA_MODEL_ARGS --ctl-file $CTL"
    (   # host side of the hotplug test: react to OS log markers
        n=0
        while IFS=$'\t' read -r re cmd; do
            [[ -z "$re" || "$re" = \#* ]] && continue
            n=$((n + 1))
            # No deadline of its own: the OS run (TIMEOUT, after any VM-slot
            # wait) bounds it, and this subshell is killed when the run ends.
            # Never send a step whose marker has not shown.
            until [[ $(grep -acE -- "$re" "$QLOG" 2>/dev/null) -ge 1 ]]; do sleep 0.25; done
            echo "$cmd" >>"$CTL"; echo "ctl step $n: /$re/ -> $cmd" >>"$WORKDIR/ctl-steps.txt"
        done <"$CTL_SCRIPT"
    ) & ctlpid=$!
fi
# OS EFI: the OS list (os/files.txt) with the J2 display driver files after
# os/gpu_intel.fs where the list does not carry them yet; built through b.
if [[ "${SKIP_BUILD:-0}" != "1" ]]; then
    J2_FILES=(os/intel_disp.fs os/intel_dpaux.fs os/intel_tc.fs os/intel_edid.fs
              os/intel_pll.fs os/intel_dp.fs os/intel_modeset.fs os/intel_hpd.fs)
    if [[ -f "$ROOT/os/files.txt" ]]; then
        mapfile -t base < <(sed -e 's/#.*//' "$ROOT/os/files.txt" | tr -s ' \t' '\n\n' | sed '/^$/d')
    elif [[ -f "$ROOT/scripts/os_files.sh" ]]; then
        mapfile -t base < <(bash "$ROOT/scripts/os_files.sh")
    else
        mapfile -t base < <(python3 -I -c '
import re,sys
m=re.search(r"^OS_FILES=\((.*?)^\)", open(sys.argv[1]).read(), re.S|re.M)
print("\n".join(m.group(1).split()) if m else "")' "$ROOT/scripts/run_fake_gpu_vfio_user.sh")
    fi
    if [[ ${#base[@]} -eq 0 || -z "${base[0]}" ]]; then echo "FAIL: no OS source list (os/files.txt)"; echo "RESULT: FAIL (1)"; exit 1; fi
    # Membership via an associative set: `printf | grep -q` under pipefail fails
    # when grep exits early (SIGPIPE), which appended a duplicate J2 file and broke the build.
    declare -A inbase=(); for f in "${base[@]}"; do inbase[$f]=1; done
    list=()
    for f in "${base[@]}"; do
        if [[ "$f" = os/gpu_drv.fs && -f "$ROOT/os/gpu_out.fs" ]]; then
            [[ -n "${inbase[os/gpu_out.fs]:-}" ]] || list+=(os/gpu_out.fs)
        fi
        list+=("$f")
        if [[ "$f" = os/gpu_intel.fs ]]; then
            for j in "${J2_FILES[@]}"; do
                [[ -n "${inbase[$j]:-}" ]] || list+=("$j")
            done
        fi
    done
    efi=$(cd "$ROOT" && "$ROOT/tools/build/b" path efi --files "${list[@]}" 2>"$WORKDIR/efi-build.log" | tail -n 1)
    if [[ ! -s "$efi" ]]; then echo "FAIL: EFI BUILD FAILED (see $WORKDIR/efi-build.log)"; tail -n 20 "$WORKDIR/efi-build.log"; echo "RESULT: FAIL (1)"; exit 1; fi
    cp "$efi" "$WORKDIR/fsc-fakegpu-vfio-BOOTX64.EFI"
    export SKIP_BUILD=1
fi
# The image this run boots (built above, or provided by the caller with
# SKIP_BUILD=1): never fall back to another EFI.
EFI="$WORKDIR/fsc-fakegpu-vfio-BOOTX64.EFI"
if [[ ! -s "$EFI" ]]; then echo "FAIL: EFI BUILD FAILED (no $EFI)"; echo "RESULT: FAIL (1)"; exit 1; fi
echo "EFI: $EFI sha256=$(sha256sum "$EFI" | cut -c1-16) built=$(stat -c %Y "$EFI")"
start=$(date +%s.%N)
bash "$ROOT/scripts/run_fake_gpu_vfio_user.sh" >"$WORKDIR/os-run.out" 2>&1
os_rc=$?
[[ -n "$ctlpid" ]] && kill "$ctlpid" 2>/dev/null
echo "workdir=$WORKDIR model_args='$EXTRA_MODEL_ARGS' os_rc=$os_rc"

# --- 1. OS log ---
if [[ -n "${SEED_STATE:-}" ]]; then   # firmware handoff: adopt, then (optionally) light more
    boot_pats=('\[MODESET\] firmware display: adopting it' '\[MODESET\] handoff done: ')
else
    boot_pats=('\[MODESET\] no firmware display: cold-start modeset' "\[MODESET\] cold start done: $EXPECT_LIT output")
fi
for pat in "${boot_pats[@]}" '\[GPU-INTEL\] takeover OK: ' '\[GFX\] demo scene presented' '\[fsc\] Ready\.'; do
    grep -aq "$pat" "$QLOG" 2>/dev/null || fails+=("os-log: missing /$pat/")
done
IFS='|' read -ra extra <<<"${EXPECT_RE:-}"
for pat in "${extra[@]}"; do
    [[ -z "$pat" ]] || grep -aqE -- "$pat" "$QLOG" 2>/dev/null || fails+=("os-log: missing /$pat/")
done
# A ctl script must run to the end: every step's marker reached, and the final
# DONE_RE_CTL marker (minus its failure alternatives) seen.
if [[ -n "${CTL_SCRIPT:-}" ]]; then
    nsteps=$(grep -vc '^[[:space:]]*\(#\|$\)' "$CTL_SCRIPT")
    nfired=$(grep -c '^ctl step ' "$WORKDIR/ctl-steps.txt" 2>/dev/null)
    [[ "${nfired:-0}" -ge "$nsteps" ]] || fails+=("ctl: ${nfired:-0} of $nsteps step(s) fired")
    if [[ -n "${DONE_RE_CTL:-}" ]]; then
        ok_re=$(printf '%s' "$DONE_RE_CTL" | tr '|' '\n' | grep -v 'FAILED\|KERNEL PANIC\|system halted' | paste -sd'|')
        [[ -z "$ok_re" ]] || grep -aqE -- "$ok_re" "$QLOG" 2>/dev/null || fails+=("ctl: final marker /$ok_re/ not reached")
    fi
fi
for bad in 'FAILED' 'TIMEOUT' 'KERNEL PANIC' 'no usable mode'; do
    grep -a '\[MODESET\]\|\[HPD\]\|\[GPU-INTEL\] flip' "$QLOG" 2>/dev/null | grep -aq "$bad" && fails+=("os-log: '$bad' in modeset/flip lines")
done
grep -a '\[MODESET\]\|\[HPD\]' "$QLOG" 2>/dev/null | head -n 60
nlint=$(grep -ac 'HWLINT' "$BLOG" 2>/dev/null)
grep -a 'HWLINT' "$BLOG" 2>/dev/null | head -n 20
[[ "${nlint:-0}" -eq 0 ]] || fails+=("hw-lint: $nlint HWLINT line(s)")

# --- 2. Scanout of every active pipe vs its golden ---
MASK=$(grep -ao 'kernel log mirrored to the screen console band=[0-9,]*' "$QLOG" | tail -n 1 | sed 's/.*band=//')
nraw=0
for raw in "$DMA_SNAPSHOT_DIR"/scanout_[A-D]1.bin; do
    [[ -s "$raw" ]] || continue
    nraw=$((nraw + 1))
    p=$(basename "$raw" .bin); p=${p#scanout_}; p=${p%1}
    png="$WORKDIR/scanout_pipe$p.png"
    cmp=(python3 -I "$ROOT/fakegpu/harness/scanout_png.py" "$raw" "$png")
    [[ -z "$MASK" ]] || cmp+=(--mask "$MASK")
    g="${GOLDEN_DIR:-$ROOT/fakegpu/harness/reference/j2}/${NAME}_pipe$p.png"
    if [[ "${BLESS:-0}" = "1" ]]; then "${cmp[@]}" && cp "$png" "$g" && echo "blessed $g"
    elif [[ -f "$g" ]]; then "${cmp[@]}" --golden "$g" --diff "${png%.png}_diff.png" || fails+=("scanout pipe $p differs from $g")
    else "${cmp[@]}"; echo "no golden $g (report only)"; fi
done
(( nraw >= EXPECT_LIT )) || fails+=("scanout: $nraw pipe snapshot(s), expected $EXPECT_LIT")

# --- 3. Linux reverse takeover from the OS's state ---
linux=skipped
if [[ "${SKIP_LINUX:-0}" != "1" ]]; then
    if [[ ! -s "$DUMP_STATE" ]]; then fails+=("linux: no dumped state")
    else
        ( unset DUMP_STATE DMA_SNAPSHOT_DIR TRACE TIMEOUT STOLEN_MB DONE_RE
          SEED_STATE="$WORKDIR/fsc_state.json" WORKDIR="$WORKDIR/linux" \
              EXTRA_MODEL_ARGS="${EXTRA_MODEL_ARGS/--ctl-file $WORKDIR\/model.ctl/}" \
              "$ROOT/fakegpu/harness/accept_linux.sh" ) >"$WORKDIR/linux.out" 2>&1
        lrc=$?; linux="rc=$lrc"
        grep -E '^(VERDICT|RESULT)' "$WORKDIR/linux.out" | sed 's/^/  linux: /'
        [[ $lrc -eq 0 ]] || fails+=("linux: accept_linux.sh failed (see linux.out)")
    fi
fi
{ echo "os_rc=$os_rc"; echo "linux=$linux"; echo "hwlint=${nlint:-0}"; for f in "${fails[@]}"; do echo "fail=$f"; done
  if [[ ${#fails[@]} -eq 0 ]]; then echo "rc=0"; else echo "rc=1"; fi; } >"$WORKDIR/result.txt"
for f in "${fails[@]}"; do echo "FAIL: $f"; done
if [[ ${#fails[@]} -eq 0 ]]; then
    [[ "${KEEP_ARTIFACTS:-0}" = "1" ]] || "$ROOT/tools/build/b" slim "$WORKDIR" --pass >/dev/null 2>&1
    echo "RESULT: PASS"; exit 0
fi
echo "RESULT: FAIL (${#fails[@]})"; exit 1
