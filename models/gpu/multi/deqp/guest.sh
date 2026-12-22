#!/bin/sh
# deqp (guest): run the case list with Mesa iris, in batches of N cases per
# deqp process.  A case that kills deqp is reported as Crash and the batch
# resumes after it.  Output: "[deqp] RESULT case Status detail".
mkdir -p /tmp /run /var/tmp; export HOME=/tmp XDG_RUNTIME_DIR=/tmp MESA_SHADER_CACHE_DISABLE=1
export EGL_PLATFORM=surfaceless
# deqp dlopen()s "libEGL.so" for the display but calls eglChooseConfig through
# the libEGL.so.1 it links: the alias must be the same file (a symlink), or ld.so
# loads two libEGL instances and the second one does not know the display.
for l in /usr/lib/x86_64-linux-gnu/libEGL.so.1 /usr/lib/x86_64-linux-gnu/libGLESv2.so.2; do
    [ -e "$l" ] && ln -sf "$(basename "$l")" "${l%.*}"
done
TO=$(sed -n 1p /etc/deqp_params 2>/dev/null); TO=${TO:-1800}
BATCH=$(sed -n 2p /etc/deqp_params 2>/dev/null); BATCH=${BATCH:-100}
QPA=$(sed -n 3p /etc/deqp_params 2>/dev/null)
CASE_TO=300
start=$(cut -d. -f1 /proc/uptime)
left() { echo $(( TO - ($(cut -d. -f1 /proc/uptime) - start) )); }
n=0; while [ ! -e /dev/dri/renderD128 ] && [ $n -lt 30 ]; do sleep 1; n=$((n + 1)); done
ARGS="--deqp-surface-width=256 --deqp-surface-height=256 --deqp-surface-type=pbuffer --deqp-gl-config-name=rgba8888d24s8ms0 --deqp-visibility=hidden --deqp-log-images=disable --deqp-log-shader-sources=disable --deqp-log-filename=/tmp/deqp.qpa"
# qpa=1: keep the full deqp logs, images included, for the host (small lists only)
[ "$QPA" = 1 ] && ARGS=$(echo "$ARGS" | sed 's/--deqp-log-images=disable/--deqp-log-images=enable/')
: >/tmp/all.qpa

# per module: the cases of that module, in list order
grep '^dEQP-GLES2\.' /etc/deqp_cases >/tmp/todo.gles2
grep '^dEQP-GLES3\.' /etc/deqp_cases >/tmp/todo.gles3
echo "@@ctl # deqp start"
# the driver deqp gets (an llvmpipe fallback would make every result meaningless)
( cd /opt/deqp/gles2 && EGL_LOG_LEVEL=debug timeout 120 ./deqp-gles2 $ARGS --deqp-case=dEQP-GLES2.info.renderer ) >/tmp/probe.out 2>&1
r=$(sed -n 's/.*<Text>\(.*\)<\/Text>.*/\1/p' /tmp/deqp.qpa | head -1)
echo "[deqp] renderer $r"
case "$r" in *Intel*) ;; *) grep -v "^ *$" /tmp/probe.out | head -60 | sed 's/^/[deqp-probe] /' ;; esac
case $r in *Intel*) ;; *) echo "[deqp] RESULT driver Crash renderer is not iris: $r" ;; esac
for m in gles2 gles3; do
    [ -s /tmp/todo.$m ] || continue
    cp /tmp/todo.$m /tmp/rest
    while [ -s /tmp/rest ]; do
        l=$(left)
        if [ "$l" -lt 20 ]; then
            sed 's/$/ NotRun guest time budget/; s/^/[deqp] RESULT /' /tmp/rest; break
        fi
        head -n "$BATCH" /tmp/rest >/tmp/batch
        echo "[deqp] batch $m $(wc -l </tmp/batch) case(s) from $(head -1 /tmp/batch), ${l}s left"
        to=$(( $(wc -l </tmp/batch) * CASE_TO )); [ "$to" -gt "$l" ] && to=$l
        ( cd /opt/deqp/$m && timeout "$to" ./deqp-$m $ARGS --deqp-caselist-file=/tmp/batch ) >/tmp/out 2>&1; rc=$?
        # "Test case 'X'.." then "  Status (detail)"
        awk -v rc="$rc" '
            /^Test case \x27/ { if (cur != "") pend = 1; cur = $0; sub(/^Test case \x27/, "", cur); sub(/\x27\.\.$/, "", cur); next }
            cur != "" && /^  [A-Za-z]+ \(/ {
                st = $1; det = $0; sub(/^  [A-Za-z]+ \(/, "", det); sub(/\)$/, "", det)
                print "[deqp] RESULT " cur " " st " " det; done[cur] = 1; cur = ""; next }
            /^Renderer|GL_RENDERER/ { print "[deqp] renderer " $0 }
            END { if (cur != "") print "[deqp] RESULT " cur " " (rc == 124 ? "Timeout" : "Crash") " rc=" rc }
        ' /tmp/out >/tmp/res
        cat /tmp/res
        [ "$QPA" = 1 ] && cat /tmp/deqp.qpa >>/tmp/all.qpa 2>/dev/null
        grep -q '^FATAL\|^ERROR' /tmp/out && grep -m3 '^FATAL\|^ERROR' /tmp/out | sed 's/^/[deqp] log: /'
        # drop the cases with a result (and a crashed one) from the rest
        sed -n 's/^\[deqp\] RESULT \([^ ]*\) .*/\1/p' /tmp/res >/tmp/doneids
        if [ ! -s /tmp/doneids ]; then
            # deqp died before the first case: report the batch and move on
            sed "s/\$/ Crash deqp did not start rc=$rc/; s/^/[deqp] RESULT /" /tmp/batch
            cat /tmp/batch >/tmp/doneids
            tail -5 /tmp/out | sed 's/^/[deqp] log: /'
        fi
        grep -vxF -f /tmp/doneids /tmp/rest >/tmp/rest2; mv /tmp/rest2 /tmp/rest
    done
done
echo "[deqp] done"
if [ "$QPA" = 1 ]; then
    echo "[deqp] dump-begin qpa"; gzip -c /tmp/all.qpa | base64 | sed 's/^/[deqp-b64] /'; echo "[deqp] dump-end qpa"
fi
if [ -x /bin/drm_kms_probe ]; then
    /bin/drm_kms_probe /dev/dri/card0 -1 &
    n=0; while [ ! -e /kms_ready ] && [ "$n" -lt 60 ]; do sleep 1; n=$((n + 1)); done
    if [ -e /kms_ready ]; then echo "[probe] kms ready: $(cat /kms_ready) after ${n}s"; else echo "[probe] kms not ready after ${n}s"; fi
fi
