#!/bin/sh
# mesa (guest): render the scenes with llvmpipe (reference) and with iris on
# the emulated GPU, then compare: "[mesa] RESULT scene PASS|FAIL ...".
mkdir -p /tmp /run /var/tmp; export HOME=/tmp XDG_RUNTIME_DIR=/tmp MESA_SHADER_CACHE_DISABLE=1
TO=$(cat /etc/mesa_timeout 2>/dev/null || echo 300)
SC=$(cat /etc/mesa_scenes 2>/dev/null)
DBG=$(cat /etc/mesa_debug 2>/dev/null)
n=0; while [ ! -e /dev/dri/renderD128 ] && [ $n -lt 30 ]; do sleep 1; n=$((n + 1)); done
ls -l /dev/dri | sed 's/^/[mesa] dri: /'

echo "[mesa] run llvmpipe"
LIBGL_ALWAYS_SOFTWARE=1 GALLIUM_DRIVER=llvmpipe timeout "$TO" /bin/glprobe render /tmp/ref.raw $SC 2>&1 | sed 's/^/[mesa-ref] /'

echo "[mesa] run iris"
echo "@@ctl # mesa iris"
if [ -n "$DBG" ]; then
    INTEL_DEBUG=$DBG timeout "$TO" /bin/glprobe render /tmp/iris.raw $SC >/tmp/iris.out 2>&1; rc=$?
else
    timeout "$TO" /bin/glprobe render /tmp/iris.raw $SC >/tmp/iris.out 2>&1; rc=$?
fi
sed 's/^/[mesa-iris] /' /tmp/iris.out
echo "[mesa] iris rc=$rc"
grep -q 'renderer:.*llvmpipe' /tmp/iris.out && echo "[mesa] RESULT driver FAIL iris run fell back to llvmpipe"
/bin/glprobe cmp /tmp/ref.raw /tmp/iris.raw
[ $rc = 0 ] || echo "[mesa] RESULT iris-run FAIL rc=$rc"
# dumps for the host (base64, framed)
for f in ref iris; do
    if [ -s /tmp/$f.raw ]; then
        echo "[mesa] dump-begin $f"; gzip -c /tmp/$f.raw | base64 | sed 's/^/[mesa-b64] /'; echo "[mesa] dump-end $f"
    fi
done
# Leave the display as the canonical probe does (the strict verdict samples it).
if [ -x /bin/drm_kms_probe ]; then
    /bin/drm_kms_probe /dev/dri/card0 -1 &
    n=0; while [ ! -e /kms_ready ] && [ "$n" -lt 60 ]; do sleep 1; n=$((n + 1)); done
    if [ -e /kms_ready ]; then echo "[probe] kms ready: $(cat /kms_ready) after ${n}s"; else echo "[probe] kms not ready after ${n}s"; fi
fi
