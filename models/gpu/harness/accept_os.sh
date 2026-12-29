#!/usr/bin/env bash
# Visual acceptance test for the OS Intel display driver (track J).
#
# 1. Builds the OS and boots it (OVMF) against the emulated Intel GPU, seeded
#    with a GOP firmware handoff (pipe A 1024x768 running).  The OS takes the
#    display over (drivers/graphics/intel/gpu_intel.fs) and draws the gfx.fs demo scene (text,
#    rectangles, lines, gradients, a scrolled console, 5 animated frames).
# 2. Takes the final scanout from the model's DMA snapshot, writes
#    WORKDIR/scanout.png and compares it pixel-exactly with the golden image.
# 3. Reverse check: boots Linux i915 from the device state the OS left behind
#    (--dump-state) via accept_linux.sh; Linux must fastset with a strict PASS.
#
# Env:
#   WORKDIR       run directory (default models/gpu/runs/accept-os-<time>-<pid>)
#   BACKEND_MODE  inqemu (default) | vfio-user (then BACKEND_CMD = model exe)
#   SEED_STATE    default models/gpu/harness/reference/seed_gop_1024x768.json
#   GOLDEN        primary pipe's golden, default reference/os_demo_<stem>.png,
#                 stem = seed name minus seed_ / .json / _xtiled / _ytiled
#                 (tiled seeds of a mode share its golden: same pixels).
#                 Other active pipes (clones): os_demo_<stem>_pipe<P>.png.
#   BLESS=1       copy this run's scanout.png over GOLDEN (look at it first!)
#   SKIP_BUILD=1  reuse WORKDIR's EFI
#   SKIP_LINUX=1  skip the reverse Linux check
#   TIMEOUT       OS boot time budget in seconds (default 40)
#   ICOUNT, QEMU_RTC  passed through (inqemu default ICOUNT=shift=1,sleep=off;
#                 ICOUNT=off disables)
#   HW_LINT=1     (default) model --hw-lint; any HWLINT line fails the run
#   FRAME_DUMP_DIR  model frame dumps (default WORKDIR/frames; "" = off)
#   EXTRA_MODEL_ARGS  extra model flags; the seed's recorded sink config
#                 (--edid-mode / --ext-sink) is appended automatically
#   STOLEN_MB     default: the seed's stolen.mb (canonical seeds: 128); 0 = off
#   MACHINE       pc (default) | q35: passed to the OS run and the Linux check
# Laptop (platform adl-p) seeds also check the VBT/panel/backlight log lines
# and that each OS brightness step reached the model's backlight PWM.
#   VARIANT       base (default) | stolen (= base when the seed has a stolen
#                 block; else forces STOLEN_MB=64) | xtiled | ytiled (the
#                 seed_*_{x,y}tiled.json of the seed's mode; driver keeps the
#                 tiling).  Stolen checks run whenever STOLEN_MB is set.
#   MASK          X,Y,W,H left out of the golden compare (default: the kernel
#                 log console band gfx.fs mirrors putc into, from the OS's
#                 "[GFX] kernel log mirrored ... band=X,Y,W,H" line; "" = none)
# Exit 0 iff the OS log shows the takeover + scene, the scanout matches the
# golden image, and (unless skipped) Linux strict-passes on the OS's state.
set -uo pipefail
ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../../.." && pwd)"
export WORKDIR="${WORKDIR:-$ROOT/models/gpu/runs/accept-os-$(date +%m%d-%H%M%S)-$$}"
mkdir -p "$WORKDIR"
WORKDIR="$(cd "$WORKDIR" && pwd)"
export BACKEND_MODE="${BACKEND_MODE:-inqemu}"
VARIANT="${VARIANT:-base}"
# Stolen memory: seeds with a "stolen" block {mb, base, base_rule} hold the
# firmware framebuffers there; the model is started with --stolen-mb mb and
# the run script puts the base at the top of low RAM (STOLEN_MB/STOLEN_BASE
# env override; STOLEN_MB=0 = none).
seed_stolen_mb() {
    python3 -I -c 'import json,sys; print((json.load(open(sys.argv[1])).get("stolen") or {}).get("mb") or "")' "$SEED_STATE"
}
REF="$ROOT/models/gpu/harness/reference"
case "$VARIANT" in
    base) ;;
    stolen) export SEED_STATE="${SEED_STATE:-$REF/seed_gop_1024x768.json}"
            export STOLEN_MB="${STOLEN_MB:-$(seed_stolen_mb)}"; export STOLEN_MB="${STOLEN_MB:-64}" ;;
    xtiled) export SEED_STATE="${SEED_STATE:-$REF/seed_gop_1024x768_xtiled.json}" ;;
    ytiled) export SEED_STATE="${SEED_STATE:-$REF/seed_gop_1024x768_ytiled.json}" ;;
    *) echo "unknown VARIANT=$VARIANT" >&2; exit 2 ;;
esac
export SEED_STATE="${SEED_STATE:-$ROOT/models/gpu/harness/reference/seed_gop_1024x768.json}"
if [[ -z "${STOLEN_MB:-}" ]]; then STOLEN_MB=$(seed_stolen_mb); fi
if [[ "${STOLEN_MB:-}" = "0" ]]; then STOLEN_MB=""; fi
export STOLEN_MB
stem=$(basename "$SEED_STATE" .json); stem=${stem#seed_}; stem=${stem%_xtiled}; stem=${stem%_ytiled}
GOLDEN="${GOLDEN:-$ROOT/models/gpu/harness/reference/os_demo_$stem.png}"
MASK="${MASK-auto}"
# Model sink flags the seed was captured with (B's dumps record them under
# "sinks": edid_mode / ext_sink); used for the OS run and the Linux check.
SINK_ARGS=$(python3 -I -c '
import json, sys
s = (json.load(open(sys.argv[1])).get("sinks") or {})
a = []
if s.get("edid_mode"): a += ["--edid-mode", s["edid_mode"]]
if s.get("ext_sink"): a += ["--ext-sink", s["ext_sink"]]
print(" ".join(a))' "$SEED_STATE")
export EXTRA_MODEL_ARGS="${EXTRA_MODEL_ARGS:+$EXTRA_MODEL_ARGS }$SINK_ARGS"
export TIMEOUT="${TIMEOUT:-40}"
# Stop the OS boot once the GPU proc has finished the demo (or the OS
# panicked) instead of waiting out TIMEOUT; DONE_RE="" waits it out. Not
# the boot marker: detect, takeover and the demo run in the GPU proc after it.
# "kernel log mirrored" comes after the frames and the brightness demo.
export DONE_RE="${DONE_RE-\[GFX\] kernel log mirrored|KERNEL PANIC|\*\*\* system halted}"
export DUMP_STATE="$WORKDIR/fsc_state.json"
export DMA_SNAPSHOT_DIR="$WORKDIR/dma"
export TRACE="${TRACE:-0}"
export HW_LINT="${HW_LINT:-1}"
export FRAME_DUMP_DIR="${FRAME_DUMP_DIR-$WORKDIR/frames}"
rm -rf "$DMA_SNAPSHOT_DIR" "$DUMP_STATE" "$WORKDIR/frames"

fails=()
start=$(date +%s.%N)
bash "$ROOT/scripts/run_fake_gpu_vfio_user.sh" >"$WORKDIR/os-run.out" 2>&1
os_rc=$?
os_end=$(date +%s.%N)
QLOG="$WORKDIR/fsc-fakegpu-vfio-qemu.log"
BLOG="$WORKDIR/fsc-fakegpu-vfio-backend.log"
echo "workdir=$WORKDIR variant=$VARIANT backend=$BACKEND_MODE seed=$(basename "$SEED_STATE") model_args='$EXTRA_MODEL_ARGS' os_rc=$os_rc"
if (( os_rc != 0 )); then
    tail -n 30 "$WORKDIR/os-run.out"
    fails+=("OS runner failed (rc=$os_rc; see os-run.out)")
fi

# --- 1. OS log ---
grep -aqE 'KERNEL PANIC|\[PANIC\]|\*\*\* system halted' "$QLOG" && fails+=("os-log: kernel fault")
for pat in '\[GPU-INTEL\] active pipe ' '\[GPU-INTEL\] takeover OK: ' \
           '\[GFX\] demo scene presented' '\[GFX\] frame 5 ' \
           '\[GFX\] kernel log mirrored'; do
    grep -aq "$pat" "$QLOG" 2>/dev/null || fails+=("os-log: missing /$pat/")
done
case "$VARIANT" in
    xtiled) vpats=('plane programmed PLANE_CTL=0x[0-9a-f]* (kept) tiling=1 PLANE_STRIDE=[0-9]*x512B (kept)') ;;
    ytiled) vpats=('plane programmed PLANE_CTL=0x[0-9a-f]* (kept) tiling=4 PLANE_STRIDE=[0-9]*x128B (kept)') ;;
    *) vpats=('firmware image kept: .* OK') ;;
esac
if [[ -n "${STOLEN_MB:-}" ]]; then
    # Stolen: the driver decodes N MiB at the base the model was given, finds
    # it Reserved in the UEFI map, and copies every firmware image from there.
    sbase=$(grep -o 'stolen-base[\\ ]*0x[0-9a-f]*' "$WORKDIR/qemu-cmdline.txt" | head -n 1 | sed 's/.*0x//')
    vpats+=("\[GPU-INTEL\] GGC.* stolen=${STOLEN_MB}MiB"
            "stolen 0x0*${sbase} +${STOLEN_MB}MiB: UEFI memory type 0")
    if ! python3 -I -c '
import re, sys
base, mb, log = int(sys.argv[1], 16), int(sys.argv[2]), open(sys.argv[3], "rb").read().decode("latin-1")
hits = re.findall(r"firmware image kept: \d+ pages .*?-> phys 0x([0-9a-f]+)\.\..* OK", log)
sys.exit(0 if hits and all(base <= int(h, 16) < base + mb * 2**20 for h in hits) else 1)' "${sbase:-0}" "$STOLEN_MB" "$QLOG"; then
        fails+=("os-log (stolen): firmware image not copied from stolen [0x$sbase, +${STOLEN_MB}MiB)")
    fi
fi
# Laptop (ADL-P) seeds: VBT parsed, panel + backlight handled, and every
# brightness step the OS logs ("[GPU-INTEL] brightness N% duty=D/F") reached
# the model's backlight PWM ("i915 backlight ... duty=D/F").
if [[ "$(python3 -I -c 'import json,sys; print(json.load(open(sys.argv[1])).get("platform",""))' "$SEED_STATE" 2>/dev/null)" = adl-p ]]; then
    vpats+=('\[INTEL-VBT\] eDP power sequence: T1+T3=' '\[GPU-INTEL\] backlight controller=[0-9]' '\[GFX\] brightness demo')
    nsteps=0
    while read -r dd; do
        nsteps=$((nsteps + 1))
        grep -aq "i915 backlight controller=[0-9] pwm=on duty=$dd " "$BLOG" 2>/dev/null \
            || fails+=("backlight: OS set duty=$dd but the model's PWM never showed it")
    done < <(grep -ao '\[GPU-INTEL\] brightness [0-9]*% duty=[0-9]*/[0-9]*' "$QLOG" 2>/dev/null | sed 's/.*duty=//')
    (( nsteps >= 2 )) || fails+=("backlight: expected brightness steps, OS logged $nsteps")
fi
for pat in "${vpats[@]}"; do
    grep -aq "$pat" "$QLOG" 2>/dev/null || fails+=("os-log ($VARIANT): missing /$pat/")
done
if grep -aq 'TIMEOUT' <(grep -a '\[GPU-INTEL\] flip' "$QLOG" 2>/dev/null); then
    fails+=("os-log: a flip timed out")
fi
grep -a '\[GPU-INTEL\] \(takeover\|MSI\|flip\|plane\|firmware\|vblank\|cache\|present\)\|\[GFX\]' "$QLOG" 2>/dev/null | head -n 30
grep -a 'scanout finish' "$BLOG" 2>/dev/null | tail -n 1
if [[ "$HW_LINT" = "1" ]]; then
    nlint=$(grep -ac 'HWLINT' "$BLOG" 2>/dev/null)
    grep -a 'HWLINT' "$BLOG" 2>/dev/null | head -n 20
    [[ "${nlint:-0}" -eq 0 ]] || fails+=("hw-lint: $nlint HWLINT line(s) in the model log")
fi
if [[ -n "$FRAME_DUMP_DIR" ]]; then
    echo "frames: $(ls "$FRAME_DUMP_DIR" 2>/dev/null | wc -l) in $FRAME_DUMP_DIR"
fi

# --- 2. Scanout vs golden (every active pipe; the primary has GOLDEN) ---
if [[ "$MASK" = "auto" ]]; then
    MASK=$(grep -ao 'kernel log mirrored to the screen console band=[0-9,]*' "$QLOG" | tail -n 1 | sed 's/.*band=//')
fi
PRIMARY=$(grep -ao '\[GPU-INTEL\] active pipe [A-D]' "$QLOG" | head -n 1 | sed 's/.* //')
PRIMARY=${PRIMARY:-A}
compare_scanout() {  # RAW PNG GOLDEN LABEL
    local cmp=(python3 -I "$ROOT/models/gpu/harness/scanout_png.py" "$1" "$2")
    [[ -z "$MASK" ]] || cmp+=(--mask "$MASK")
    if [[ "${BLESS:-0}" = "1" ]]; then
        "${cmp[@]}" && cp "$2" "$3" && echo "blessed $3"
    elif [[ ! -f "$3" ]]; then
        "${cmp[@]}"
        fails+=("golden: $3 missing (inspect $2, then BLESS=1)")
    else
        "${cmp[@]}" --golden "$3" --diff "${2%.png}_diff.png" || fails+=("scanout $4: differs from golden (see ${2%.png}_diff.png)")
    fi
}
RAW="$DMA_SNAPSHOT_DIR/scanout_${PRIMARY}1.bin"
if [[ ! -s "$RAW" ]]; then
    fails+=("scanout: no $RAW")
else
    compare_scanout "$RAW" "$WORKDIR/scanout.png" "$GOLDEN" "pipe $PRIMARY"
fi
for raw in "$DMA_SNAPSHOT_DIR"/scanout_[A-D]1.bin; do
    [[ -s "$raw" && "$raw" != "$RAW" ]] || continue
    p=$(basename "$raw" .bin); p=${p#scanout_}; p=${p%1}
    compare_scanout "$raw" "$WORKDIR/scanout_pipe$p.png" "${GOLDEN%.png}_pipe$p.png" "pipe $p"
done

# --- 3. Reverse check: Linux takes over the state the OS left ---
linux="skipped"
if [[ "${SKIP_LINUX:-0}" != "1" ]]; then
    if [[ ! -s "$DUMP_STATE" ]]; then
        fails+=("linux: no dumped state $DUMP_STATE")
    else
        (
            unset DUMP_STATE DMA_SNAPSHOT_DIR TRACE TIMEOUT STOLEN_MB
            [[ -z "$FRAME_DUMP_DIR" ]] || export FRAME_DUMP_DIR="$WORKDIR/linux-frames"
            OS_STATE="$WORKDIR/fsc_state.json"
            SEED_STATE="$OS_STATE" WORKDIR="$WORKDIR/linux" \
                "$ROOT/models/gpu/harness/accept_linux.sh"
        ) >"$WORKDIR/linux.out" 2>&1
        lrc=$?
        grep -E '^(VERDICT|RESULT)' "$WORKDIR/linux.out" | sed 's/^/  linux: /'
        linux="rc=$lrc"
        [[ $lrc -eq 0 ]] || fails+=("linux: accept_linux.sh failed on the OS's state (see linux.out)")
    fi
fi
end=$(date +%s.%N)
os_s=$(awk -v a="$start" -v b="$os_end" 'BEGIN{printf "%.1f", b-a}')
all_s=$(awk -v a="$start" -v b="$end" 'BEGIN{printf "%.1f", b-a}')

{
    echo "os_rc=$os_rc"; echo "linux=$linux"; echo "os_seconds=$os_s"; echo "total_seconds=$all_s"
    echo "png=$WORKDIR/scanout.png"; echo "golden=$GOLDEN"
    for f in "${fails[@]}"; do echo "fail=$f"; done
} >"$WORKDIR/result.txt"
for f in "${fails[@]}"; do echo "FAIL: $f"; done
echo "png=$WORKDIR/scanout.png"
if [[ ${#fails[@]} -eq 0 ]]; then
    # Retention (tools/build/README.md): on PASS drop DMA/frame dumps and the
    # ESP/EFI copies (EFI -> store link); KEEP_ARTIFACTS=1 keeps everything.
    [[ -x "$ROOT/tools/build/b" ]] && "$ROOT/tools/build/b" slim "$WORKDIR" --pass >/dev/null 2>&1
    echo "RESULT: PASS (os ${os_s}s, total ${all_s}s)"
    exit 0
fi
echo "RESULT: FAIL (${#fails[@]} problem(s); os ${os_s}s, total ${all_s}s)"
exit 1
