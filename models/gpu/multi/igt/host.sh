# shellcheck shell=bash
# igt: run IGT (igt-gpu-tools) tests in the guest against the emulated Intel GPU.
#   DEV_ARG = LIST[,key=val...]
#     LIST   a list file (path, or name of models/gpu/multi/igt/lists/NAME.txt) or
#            an inline list joined with '+':  kms_addfb_basic@basic+kms_flip@flip-vs-panning
#            Entries: test (all subtests) | test@subtest (IGT globs allowed:
#            kms_addfb_basic@addfb25-*) ; '#' comments in files.
#     keys   platform=adl-s|adl-p sink=dp:1920x1080 port= tcmode= edp= seed=
#            ctl=none|file|qmp (default none: any model .so)  knobs=k=v;k=v  timeout=SECS (per test binary, default 120)
#            verdict=0 (do not let the strict i915 verdict fail the device)
#            sleep=s2idle|deep  system sleep for suspend tests: mem_sleep_default (s2idle =
#            suspend-to-idle / S0ix as on ADL-P laptops, deep = S3).  s2idle also gets
#            -rtc clock=vm so the rtcwake alarm counts guest time (under icount sleep=off
#            a host-clock alarm fires ~20x late in guest time).  Not with deep: in S3 every
#            vCPU is parked, virtual time stops and a clock=vm alarm never fires, so a
#            forced S3 (e.g. i915_suspend@basic-s3-*) never wakes in an s2idle run.
#            mem=MiB guest RAM (default 2048).  List entries may carry a "mem=MiB"
#            tag (e.g. gem_linear_blits sizes its working set from the 4 GiB GTT:
#            "gem_linear_blits@basic mem=6144"); the VM gets the largest of the
#            key and the tags, so keep such tests in their own list (own VM run,
#            lists/gem_bigmem.txt).  An explicit MEMORY= env wins.
#     tags   per list entry, after the name ("test@sub tag tag" in files, "test@sub:tag" inline):
#            mem=MiB (above), allow_hang (the test injects GPU hangs: the verdict's
#            gpu_hang is advisory inside that entry's window, which the guest marks in
#            dmesg as "igt: begin E" / "igt: end E rc=N"; linux_verdict.py --allow-hang FILE).
#   Guest time: the list runs within GUEST_TIMEOUT minus 45 s (kept for the final
#   display probe + dmesg); entries that no longer fit are NOTRUN (a device FAIL:
#   the list was not covered).  The hook asks multi.sh for budget=SECS of guest
#   time (default 480; dev_guest_timeout); an explicit GUEST_TIMEOUT= env wins.
#   e.g. harness/multi/multi.sh --mode linux igt:kms,sink=dp:1920x1080
# IGT comes from $IGT_ROOT (default models/gpu/igt/out; built by models/gpu/igt/build.sh):
# dynamic binaries + every shared library they need, laid out as a root tree.
# Results: linux/igt/results.txt "test@subtest PASS|SKIP|FAIL|CRASH|TIMEOUT|MISSING secs";
# per-binary output in linux/igt/guest.log; dmesg in linux/dmesg.txt.
# Device FAIL: no requested PASS, any FAIL/CRASH/TIMEOUT/MISSING/NOTRUN,
# or (verdict=1) a strict verdict FAIL. SKIPs remain advisory.
# shellcheck disable=SC1091
source "$DEV_HOOK_DIR/../_fgpu.sh"
DEV_KSITE='i915|drm|gpu/drm'
IGT_ROOT="${IGT_ROOT:-$ROOT/models/gpu/igt/out}"

IFS=',' read -r -a _kv <<<"$DEV_ARG"
IGT_LIST=${_kv[0]:-kms}; IGT_TIMEOUT=120; IGT_VERDICT=1; IGT_MEM=2048; IGT_BUDGET=480
for _x in "${_kv[@]:1}"; do
    case $_x in
        platform=*) FGPU_PLATFORM=${_x#*=} ;;
        lmem=*) FGPU_LMEM_GB=${_x#*=} ;;
        rp=1) FGPU_BEHIND_RP=1 ;;
        sink=*) FGPU_SINK=${_x#*=} ;;
        port=*) FGPU_PORT=${_x#*=} ;;
        tcmode=*) FGPU_TC_MODE=${_x#*=} ;;
        knobs=*) FGPU_KNOBS=${_x#*=}; FGPU_KNOBS=${FGPU_KNOBS//;/,} ;;
        edp=*) FGPU_EDP=${_x#*=} ;;
        seed=*) FGPU_SEED=${_x#*=} ;;
        ctl=*) FGPU_CTL=${_x#*=} ;;
        timeout=*) IGT_TIMEOUT=${_x#*=} ;;
        budget=*) IGT_BUDGET=${_x#*=} ;;
        sleep=*) IGT_SLEEP=${_x#*=} ;;
        verdict=*) IGT_VERDICT=${_x#*=} ;;
        mem=*) IGT_MEM=${_x#*=} ;;
    esac
done

igt_list() {
    local f=$IGT_LIST
    [[ -r "$f" ]] || f="$DEV_HOOK_DIR/lists/$IGT_LIST.txt"
    igt_list_tagged | awk '{ print $1 }'
}

# The list with its tags, one entry per line: "test@sub [tag...]".
igt_list_tagged() {
    local f=$IGT_LIST
    [[ -r "$f" ]] || f="$DEV_HOOK_DIR/lists/$IGT_LIST.txt"
    if [[ -r "$f" ]]; then sed 's/#.*//; s/^[[:space:]]*//; s/[[:space:]]*$//; /^$/d' "$f"
    else tr '+' '\n' <<<"$IGT_LIST" | sed 's/:/ /g; /^$/d'; fi
}

# Largest "mem=MiB" tag in the list (file entries "test mem=N", inline "test:mem=N").
igt_list_mem() {
    local f=$IGT_LIST
    [[ -r "$f" ]] || f="$DEV_HOOK_DIR/lists/$IGT_LIST.txt"
    igt_list_tagged | grep -o 'mem=[0-9]*' | cut -d= -f2 | sort -n | tail -1
}

dev_check_available() {
    fgpu_available || return 1
    [[ -d "$IGT_ROOT/usr/libexec/igt-gpu-tools" ]] || { echo "no IGT build at $IGT_ROOT (run models/gpu/igt/build.sh)"; return 1; }
}

dev_prepare() {
    [[ $MODE = linux ]] || { echo "igt: Linux only"; return 77; }
    igt_list >"$DEV_DIR/list.txt"
    [[ -s "$DEV_DIR/list.txt" ]] || { echo "empty IGT list '$IGT_LIST'"; return 1; }
    echo "$IGT_TIMEOUT" >"$DEV_DIR/timeout"
    echo "${GUEST_TIMEOUT:-150}" >"$DEV_DIR/budget"
    igt_list_tagged | awk '/(^| )allow_hang( |$)/ { print $1 }' >"$DEV_DIR/allow_hang.txt"
    gcc -O2 -Wall -static -o "$DEV_DIR/drm_kms_probe" "$ROOT/scripts/drm_kms_probe.c" || return 1
    SERIAL_LOG="${SERIAL_LOG%.log}.raw" fgpu_ctl_watch
}

dev_files() {
    echo "$DEV_DIR/list.txt etc/igt_list"
    echo "$DEV_DIR/timeout etc/igt_timeout"
    echo "$DEV_DIR/budget etc/igt_budget"
    echo "$DEV_DIR/drm_kms_probe bin/drm_kms_probe"
    # the binaries the list names (plus every library and data file)
    local t
    for t in $(cut -d@ -f1 "$DEV_DIR/list.txt" | sort -u); do
        echo "$IGT_ROOT/usr/libexec/igt-gpu-tools/$t usr/libexec/igt-gpu-tools/$t"
    done
    (cd "$IGT_ROOT" && find lib lib64 usr/lib usr/share -type f -o -type l 2>/dev/null) | while read -r f; do
        echo "$IGT_ROOT/$f $f"
    done
    # udevd: igt_watch_uevents listens on the "udev" netlink source, which
    # only udevd feeds (as on any real system).  The host's udevadm + libs.
    local u=$(readlink -f /usr/bin/udevadm 2>/dev/null)
    if [ -x "$u" ]; then
        echo "$u usr/bin/udevadm"
        ldd "$u" 2>/dev/null | awk '$3 ~ /^\// { print $3 } $1 ~ /^\// { print $1 }' | while read -r l; do
            echo "$(readlink -f "$l") ${l#/}"
        done
    fi
}
dev_kmods() { echo i915; echo vgem; }     # vgem: gem_ringfill, prime tests (dma-buf exporter)
dev_guest_timeout() { echo "$IGT_BUDGET"; }
dev_memory() { local t; t=$(igt_list_mem); (( ${t:-0} > IGT_MEM )) && echo "$t" || echo "$IGT_MEM"; }
dev_kmod_args() { echo "i915 enable_guc=0 reset=0 dmc_firmware_path=/dev/null enable_dc=0 disable_power_well=0 enable_fbc=0 enable_psr=0 enable_sagv=0"; }
dev_qemu_args() { fgpu_qemu_args; [[ "${IGT_SLEEP:-}" = s2idle ]] && printf '%s\n' -rtc clock=vm; return 0; }
dev_kernel_append() { [[ -n "${IGT_SLEEP:-}" ]] && echo "mem_sleep_default=$IGT_SLEEP"; return 0; }
# i915 module options.  Default: none -- i915 runs fully at its defaults
# (GuC submission + SLPC, DMC, DC states, PSR, FBC, SAGV, reset policy as on
# real hardware).  I915_ARGS_MODE=legacy restores the old workaround set (the
# dev_kmod_args above, which this later definition replaces); I915_ARGS
# overrides both.
I915_ARGS_DEFAULT=''
I915_ARGS_LEGACY='enable_guc=0 reset=0 dmc_firmware_path=/dev/null enable_dc=0 disable_power_well=0 enable_fbc=0 enable_psr=0 enable_sagv=0'
if [[ -z "${I915_ARGS+x}" ]]; then
    if [[ "${I915_ARGS_MODE:-default}" = legacy ]]; then I915_ARGS="$I915_ARGS_LEGACY"; else I915_ARGS="$I915_ARGS_DEFAULT"; fi
fi
dev_kmod_args() { echo "i915 $I915_ARGS"; }

# Match a result against the requested binary and subtest glob. Dynamic
# results may also satisfy a request for their parent subtest.
igt_result_matches() {
    local entry=$1 name=$2 test=${1%%@*} result_test=${2%%@*}
    [[ $name == "$entry" ]] && return 0 # guest's entry-level result
    [[ $result_test == "$test" ]] || return 1
    [[ $entry != *@* ]] && return 0
    [[ $name == *@* ]] || return 1
    local pattern=${entry#*@} sub=${name#*@}
    [[ $sub == $pattern || ${sub%%@*} == $pattern ]]
}

dev_linux_check() {
    local bad=0 vbad=0
    # allow_hang entries: linux_verdict.py --allow-hang FILE (entries as written).
    FGPU_VERDICT_ARGV=()
    [[ -s "$DEV_DIR/allow_hang.txt" ]] && FGPU_VERDICT_ARGV=(--allow-hang "$DEV_DIR/allow_hang.txt")
    fgpu_verdict >"$DEV_DIR/verdict.txt" 2>&1 || vbad=1
    sed -n 's/^\[igt\] RESULT //p' "$DEV_GUEST_LOG" >"$DEV_DIR/results.txt" 2>/dev/null
    # Each entry must have a matching result, not merely another subtest
    # of the same binary. A dynamic yield also covers its parent.
    local e name status rest found matched_pass=0
    local -a missing=()
    while read -r e; do
        found=0
        while read -r name status rest; do
            if igt_result_matches "$e" "$name"; then
                found=1
                [[ $status == PASS ]] && matched_pass=1
            fi
        done <"$DEV_DIR/results.txt"
        (( found )) || missing+=("$e")
    done <"$DEV_DIR/list.txt"
    for e in "${missing[@]}"; do echo "$e MISSING 0" >>"$DEV_DIR/results.txt"; done
    local p s f
    p=$(grep -c ' PASS ' "$DEV_DIR/results.txt"); s=$(grep -c ' SKIP ' "$DEV_DIR/results.txt")
    f=$(grep -cE ' (FAIL|CRASH|TIMEOUT|MISSING|NOTRUN) ' "$DEV_DIR/results.txt")
    grep -E ' (FAIL|CRASH|TIMEOUT|MISSING|NOTRUN) ' "$DEV_DIR/results.txt" | head -5
    (( f > 0 )) && bad=1
    if (( ! matched_pass )); then
        echo "igt: no requested subtest PASS"
        bad=1
    fi
    if (( vbad )); then
        grep -m1 VERDICT "$DEV_DIR/verdict.txt"
        (( IGT_VERDICT )) && bad=1
    fi
    echo "igt: $p PASS, $s SKIP, $f FAIL; i915 verdict $( (( vbad )) && echo FAIL || echo PASS)$( (( vbad && ! IGT_VERDICT )) && echo ' (ignored)')"
    return $bad
}
