# shellcheck shell=bash
# mesa: render GLES 3.0 scenes with Mesa iris on the emulated Intel GPU and
# compare them with llvmpipe (same Mesa build, same binary) in the guest.
#   DEV_ARG = [SCENES][,key=val...]
#     SCENES  scene names joined with '+' (default: all; see glprobe list)
#     keys    platform=adl-s|adl-p|kbl  timeout=SECS (per render, default 300)
#             verdict=0 (do not let the strict i915 verdict fail the device)
#             debug=INTEL_DEBUG flags for the iris run (e.g. fs,vs: shader dumps); join several with +
#   e.g. harness/multi/multi.sh --mode linux mesa:triangle+depth
# Mesa comes from the host (its EGL/glvnd/gallium/dri/gbm libraries and their
# dependencies, copied into the initrd: ~200 MB, so MEMORY >= 3072 is set by
# default here).  glprobe.c is built with the host gcc against the host EGL.
# Results: linux/mesa/results.txt "scene PASS|FAIL detail"; the iris and
# llvmpipe dumps as linux/mesa/{iris,ref}.png contact sheets when python3 can
# write them.  Device FAIL: any scene FAIL/MISSING, an iris run that did not
# finish, or (verdict=1) a strict verdict FAIL.
# shellcheck disable=SC1091
source "$DEV_HOOK_DIR/../_fgpu.sh"
DEV_KSITE='i915|drm|gpu/drm'
MESA_LIBDIR=${MESA_LIBDIR:-/usr/lib/x86_64-linux-gnu}

IFS=',' read -r -a _kv <<<"$DEV_ARG"
MESA_SCENES=${_kv[0]:-}; MESA_TIMEOUT=300; MESA_VERDICT=1; MESA_DEBUG=
for _x in "${_kv[@]:1}"; do
    case $_x in
        platform=*) FGPU_PLATFORM=${_x#*=} ;;
        timeout=*) MESA_TIMEOUT=${_x#*=} ;;
        verdict=*) MESA_VERDICT=${_x#*=} ;;
        debug=*) MESA_DEBUG=${_x#*=}; MESA_DEBUG=${MESA_DEBUG//+/,} ;;
    esac
done
dev_memory() { echo 3072; }

mesa_libs() {
    # the Mesa pieces dlopen()ed at run time, then the ldd closure of everything
    local f
    {
        echo "$DEV_DIR/glprobe"
        for f in libEGL_mesa.so.0 libgbm.so.1 gbm/dri_gbm.so dri/libdril_dri.so libgallium-*.so libGLdispatch.so.0 libEGL.so.1; do
            ls "$MESA_LIBDIR"/$f 2>/dev/null
        done
    } | while read -r f; do
        echo "$f"
        ldd "$f" 2>/dev/null | awk '$2 == "=>" && $3 ~ /^\// { print $3 } $1 ~ /^\/.*ld-linux/ { print $1 }'
    done | sort -u
}

dev_check_available() {
    fgpu_available || return 1
    [[ -r "$MESA_LIBDIR/libEGL_mesa.so.0" ]] || { echo "no host Mesa EGL in $MESA_LIBDIR"; return 1; }
    ls "$MESA_LIBDIR"/libgallium-*.so >/dev/null 2>&1 || { echo "no host libgallium"; return 1; }
    [[ -r /usr/include/EGL/egl.h ]] || { echo "no EGL headers (libegl-dev)"; return 1; }
}

dev_prepare() {
    [[ $MODE = linux ]] || { echo "mesa: Linux only"; return 77; }
    gcc -O2 -Wall -o "$DEV_DIR/glprobe" "$DEV_HOOK_DIR/glprobe.c" -lEGL -lm || return 1
    "$DEV_DIR/glprobe" list >"$DEV_DIR/scenes" || return 1
    if [[ -n "$MESA_SCENES" ]]; then
        local scene
        local -a requested
        IFS=+ read -r -a requested <<<"$MESA_SCENES"
        for scene in "${requested[@]}"; do
            grep -Fxq -- "$scene" "$DEV_DIR/scenes" || { echo "unknown scene: $scene"; return 1; }
        done
        printf '%s\n' "${requested[@]}" | sort -u >"$DEV_DIR/scenes"
    fi
    echo "$MESA_TIMEOUT" >"$DEV_DIR/timeout"
    echo "$MESA_DEBUG" >"$DEV_DIR/debug"
    dpkg-query -W -f='${Version}\n' libegl-mesa0 2>/dev/null >"$DEV_DIR/mesa_version" || true
    gcc -O2 -Wall -static -o "$DEV_DIR/drm_kms_probe" "$ROOT/scripts/drm_kms_probe.c" || return 1
}

dev_files() {
    echo "$DEV_DIR/scenes etc/mesa_scenes"
    echo "$DEV_DIR/timeout etc/mesa_timeout"
    echo "$DEV_DIR/debug etc/mesa_debug"
    echo "$DEV_DIR/drm_kms_probe bin/drm_kms_probe"
    local f
    mesa_libs | while read -r f; do
        case $f in
            "$DEV_DIR/glprobe") echo "$f bin/glprobe" ;;
            *) echo "$f ${f#/}" ;;
        esac
    done
    # the DRI drivers the loader asks for by name (one megadriver)
    echo "$MESA_LIBDIR/dri/libdril_dri.so ${MESA_LIBDIR#/}/dri/iris_dri.so"
    echo "$MESA_LIBDIR/dri/libdril_dri.so ${MESA_LIBDIR#/}/dri/swrast_dri.so"
    echo "/usr/share/glvnd/egl_vendor.d/50_mesa.json usr/share/glvnd/egl_vendor.d/50_mesa.json"
    # ld.so: the copied libraries resolve from the default paths; lib64 for the interpreter
    local ld; ld=$(ldd "$MESA_LIBDIR/libEGL.so.1" | awk '$1 ~ /ld-linux/ { print $1 }')
    [[ -n "$ld" ]] && echo "$ld lib64/$(basename "$ld")"
}
dev_kmods() { echo i915; }
dev_kmod_args() { echo "i915 enable_guc=0 reset=0 dmc_firmware_path=/dev/null enable_dc=0 disable_power_well=0 enable_fbc=0 enable_psr=0 enable_sagv=0"; }
dev_qemu_args() { fgpu_qemu_args; }

dev_linux_check() {
    local bad=0 vbad=0
    fgpu_verdict >"$DEV_DIR/verdict.txt" 2>&1 || vbad=1
    sed -n 's/^\[mesa\] RESULT //p' "$DEV_GUEST_LOG" >"$DEV_DIR/results.txt" 2>/dev/null
    grep -a '^\[mesa\] \(renderer\|run\|mesa-version\)' "$DEV_GUEST_LOG" | head -5
    local d
    for d in ref iris; do
        sed -n "/^\[mesa\] dump-begin $d/,/^\[mesa\] dump-end $d/s/^\[mesa-b64\] //p" "$DEV_GUEST_LOG" \
            | base64 -d 2>/dev/null | gunzip -c >"$DEV_DIR/$d.raw" 2>/dev/null || bad=1
        [[ -s "$DEV_DIR/$d.raw" ]] && python3 "$DEV_HOOK_DIR/raw2png.py" "$DEV_DIR/$d.raw" "$DEV_DIR/$d.png" >/dev/null 2>&1
    done
    local p f
    p=$(grep -c ' PASS' "$DEV_DIR/results.txt"); f=$(grep -cv ' PASS' "$DEV_DIR/results.txt")
    grep -v ' PASS' "$DEV_DIR/results.txt" | head -8
    if ! diff -u <(sort "$DEV_DIR/scenes") <(awk '{print $1}' "$DEV_DIR/results.txt" | sort); then
        echo "mesa: incomplete or unexpected scene results"; bad=1
    fi
    grep -qxF '[mesa] iris rc=0' "$DEV_GUEST_LOG" || bad=1
    grep -qxF '[probe] kms ready: flip=delivered' "$DEV_GUEST_LOG" || bad=1
    (( f > 0 )) && bad=1
    if (( vbad )); then
        grep -m1 VERDICT "$DEV_DIR/verdict.txt"
        (( MESA_VERDICT )) && bad=1
    fi
    echo "mesa ($(cat "$DEV_DIR/mesa_version" 2>/dev/null)): $p PASS, $f FAIL; i915 verdict $( (( vbad )) && echo FAIL || echo PASS)"
    return $bad
}
