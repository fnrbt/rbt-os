# shellcheck shell=bash
# media (track G7): H.264 hardware encode on the emulated Intel GPU's video
# engine (VCS: MFX + VDEnc), judged by Linux's real userspace stack: Intel's
# iHD VAAPI driver + ffmpeg h264_vaapi in the guest, then on the host a
# conforming software decode (ffmpeg's native h264 decoder with -xerror
# -err_detect explode), PSNR against the identical lavfi source, and the
# SPS/PPS/slice headers compared with what the case asked iHD for
# (check.py).  Plus the strict i915 verdict (dmesg clean, HWLINT 0).
#   DEV_ARG = CASES[,key=val...]
#     CASES  '+'-joined case names (see media_case below), or "all", or "probe"
#            (vaprobe only: the H264 VAEntrypointEncSliceLP profiles must be listed).
#     keys   platform=adl-s|adl-p (default adl-s)  guc=N (i915 enable_guc; default: i915's own)
#            size=WxH (default 320x240)
# Media userspace comes from $MEDIA_ROOT (default models/gpu/media/out; built by
# models/gpu/media/build.sh from pinned debs + a pinned ffmpeg tarball).
# When FAKEGPU_MEDIA_TRACE names a fresh file, also require a modelled VDEnc
# walker and a completed last slice for every requested frame.
# shellcheck disable=SC1091
source "$DEV_HOOK_DIR/../_fgpu.sh"
DEV_KSITE='i915|drm|gpu/drm'
MEDIA_ROOT="${MEDIA_ROOT:-$ROOT/models/gpu/media/out}"

IFS=',' read -r -a _kv <<<"$DEV_ARG"
MEDIA_CASES=${_kv[0]:-probe}; MEDIA_GUC=""; MEDIA_SIZE=320x240
for _x in "${_kv[@]:1}"; do
    case $_x in
        platform=*) FGPU_PLATFORM=${_x#*=} ;;
        guc=*) MEDIA_GUC=${_x#*=} ;;
        size=*) MEDIA_SIZE=${_x#*=} ;;
    esac
done

# NAME -> ffmpeg input+encoder args (the output file is appended by guest.sh).
media_case() {
    local src="-f lavfi -i testsrc2=size=$MEDIA_SIZE:rate=30 -vf format=nv12,hwupload"
    local enc="-c:v h264_vaapi -low_power 1 -bf 0"
    case $1 in
        cqp-i26)       echo "$src -frames:v 3 $enc -rc_mode CQP -qp 26 -g 1" ;;
        cqp-ip26)      echo "$src -frames:v 10 $enc -rc_mode CQP -qp 26 -g 30" ;;
        cqp-ip18)      echo "$src -frames:v 6 $enc -rc_mode CQP -qp 18 -g 30" ;;
        cqp-ip40)      echo "$src -frames:v 6 $enc -rc_mode CQP -qp 40 -g 30" ;;
        cqp-cavlc)     echo "$src -frames:v 6 $enc -rc_mode CQP -qp 28 -g 30 -coder cavlc" ;;
        cqp-cbp)       echo "$src -frames:v 6 $enc -rc_mode CQP -qp 28 -g 30 -profile:v constrained_baseline" ;;
        cqp-high)      echo "$src -frames:v 6 $enc -rc_mode CQP -qp 28 -g 30 -profile:v high" ;;
        cqp-gop4)      echo "$src -frames:v 9 $enc -rc_mode CQP -qp 30 -g 4" ;;
        cbr)           echo "$src -frames:v 30 $enc -rc_mode CBR -b:v 400k -maxrate 400k -g 30" ;;
        vbr)           echo "$src -frames:v 30 $enc -rc_mode VBR -b:v 400k -maxrate 800k -g 30" ;;
        *) return 1 ;;
    esac
}
MEDIA_ALL="cqp-i26+cqp-ip26+cqp-ip18+cqp-ip40+cqp-cavlc+cqp-cbp+cqp-high+cqp-gop4"
MEDIA_RC="cbr+vbr"

dev_check_available() {
    fgpu_available || return 1
    [[ -x "$MEDIA_ROOT/usr/bin/ffmpeg" && -r "$MEDIA_ROOT/lib/x86_64-linux-gnu/dri/iHD_drv_video.so" ]] \
        || { echo "no media userspace at $MEDIA_ROOT (run models/gpu/media/build.sh WORK $MEDIA_ROOT)"; return 1; }
}

dev_prepare() {
    [[ $MODE = linux ]] || { echo "media: Linux only"; return 77; }
    if [[ -n ${FAKEGPU_MEDIA_TRACE:-} && -e $FAKEGPU_MEDIA_TRACE ]]; then
        echo "media: trace file must not exist before the run: $FAKEGPU_MEDIA_TRACE"
        return 1
    fi
    local c list=$MEDIA_CASES
    [[ $list = all ]] && list=$MEDIA_ALL
    [[ $list = rc ]] && list=$MEDIA_RC
    : >"$DEV_DIR/cases"
    for c in ${list//+/ }; do
        [[ $c = probe ]] && continue
        local a; a=$(media_case "$c") || { echo "unknown media case '$c'"; return 1; }
        echo "$c $a" >>"$DEV_DIR/cases"
    done
    gcc -O2 -Wall -static -o "$DEV_DIR/drm_kms_probe" "$ROOT/scripts/drm_kms_probe.c" || return 1
}

dev_files() {
    echo "$DEV_DIR/cases etc/media_cases"
    echo "$DEV_DIR/drm_kms_probe bin/drm_kms_probe"
    (cd "$MEDIA_ROOT" && find lib lib64 usr -type f) | while read -r f; do echo "$MEDIA_ROOT/$f $f"; done
    # MEDIA_STRACE=1 (debug only): the host's strace + its libraries, run on vaprobe
    if [[ "${MEDIA_STRACE:-0}" = 1 ]]; then
        local st; st=$(command -v strace) && {
            echo "$st bin/strace"
            ldd "$st" | awk '/=> \//{print $3}' | while read -r l; do
                [[ -e "$MEDIA_ROOT/lib/x86_64-linux-gnu/$(basename "$l")" ]] || echo "$l lib/x86_64-linux-gnu/$(basename "$l")"
            done
            echo "$DEV_DIR/cases etc/media_strace"
        }
    fi
}
dev_kmods() { echo i915; }
dev_kmod_args() { echo "i915 ${MEDIA_GUC:+enable_guc=$MEDIA_GUC}"; }
dev_memory() { echo 2048; }
dev_guest_timeout() { echo 900; }
# The Ubuntu 26.04 userspace (libigdgmm, iHD) uses SSE4.1+ (pinsrq); QEMU's
# default TCG CPU (qemu64) lacks it.  An ADL host CPU has it, so give the guest
# a modern CPU model.
dev_qemu_args() { fgpu_qemu_args; echo -cpu; echo max; }

dev_linux_check() {
    local bad=0
    fgpu_verdict >"$DEV_DIR/verdict.txt" 2>&1 || { bad=1; grep -m3 -i 'verdict\|fail' "$DEV_DIR/verdict.txt"; }
    python3 -I "$DEV_HOOK_DIR/check.py" --guest-log "$DEV_GUEST_LOG" --cases "$DEV_DIR/cases" \
        --media-root "$MEDIA_ROOT" --out "$DEV_DIR" --want-probe || bad=1
    if [[ -n ${FAKEGPU_MEDIA_TRACE:-} && -s "$DEV_DIR/cases" ]]; then
        local want walkers completed
        want=$(awk '{for (i=1; i<NF; i++) if ($i == "-frames:v") n += $(i+1)} END {print n+0}' "$DEV_DIR/cases")
        walkers=$(grep -cE '^vcs[0-9]+ bb .* VDENC_WALKER_STATE ' "$FAKEGPU_MEDIA_TRACE" 2>/dev/null || true)
        completed=$(grep -cE '^media: slice .* last=True$' "$FAKEGPU_MEDIA_TRACE" 2>/dev/null || true)
        walkers=${walkers:-0}
        completed=${completed:-0}
        if (( want == 0 || walkers < want || completed < want )); then
            echo "media: FAIL VDEnc provenance: frames=$want walkers=$walkers completed=$completed"
            bad=1
        else
            echo "media: VDEnc provenance: frames=$want walkers=$walkers completed=$completed"
        fi
    fi
    echo "media: $(tail -n1 "$DEV_DIR/media_summary.txt" 2>/dev/null); i915 verdict $(grep -q 'VERDICT: PASS' "$DEV_DIR/verdict.txt" && echo PASS || echo FAIL)"
    return $bad
}
