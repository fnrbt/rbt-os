#!/bin/sh
# mesa (guest): render the scenes with llvmpipe (reference) and with iris on
# the emulated GPU, then compare: "[mesa] RESULT scene PASS|FAIL ...".
mkdir -p /tmp /run /var/tmp; export HOME=/tmp XDG_RUNTIME_DIR=/tmp MESA_SHADER_CACHE_DISABLE=1
TO=$(cat /etc/mesa_timeout 2>/dev/null || echo 300)
SC=$(cat /etc/mesa_scenes 2>/dev/null)
DBG=$(cat /etc/mesa_debug 2>/dev/null)
[ -e /dev/dri/renderD128 ] || { echo "[mesa] RESULT driver FAIL no render node"; exit 1; }
ls -l /dev/dri | sed 's/^/[mesa] dri: /'

echo "[mesa] run llvmpipe"
LIBGL_ALWAYS_SOFTWARE=1 GALLIUM_DRIVER=llvmpipe timeout "$TO" /bin/glprobe render /tmp/ref.raw $SC >/tmp/ref.out 2>&1
rc=$?
sed 's/^/[mesa-ref] /' /tmp/ref.out
if [ "$rc" != 0 ] || ! grep -q 'renderer:.*llvmpipe' /tmp/ref.out; then
    echo "[mesa] RESULT reference FAIL rc=$rc"
    exit 1
fi

echo "[mesa] run iris"
echo "@@ctl # mesa iris"
if [ -n "$DBG" ]; then
    INTEL_DEBUG=$DBG timeout "$TO" /bin/glprobe render /tmp/iris.raw $SC >/tmp/iris.out 2>&1; rc=$?
else
    timeout "$TO" /bin/glprobe render /tmp/iris.raw $SC >/tmp/iris.out 2>&1; rc=$?
fi
sed 's/^/[mesa-iris] /' /tmp/iris.out
echo "[mesa] iris rc=$rc"
grep -q 'renderer:.*Intel' /tmp/iris.out || echo "[mesa] RESULT driver FAIL expected Intel renderer"
/bin/glprobe cmp /tmp/ref.raw /tmp/iris.raw || echo "[mesa] RESULT comparison FAIL"
[ $rc = 0 ] || echo "[mesa] RESULT iris-run FAIL rc=$rc"
# dumps for the host (base64, framed)
for f in ref iris; do
    if [ -s /tmp/$f.raw ]; then
        echo "[mesa] dump-begin $f"; gzip -c /tmp/$f.raw | base64 | sed 's/^/[mesa-b64] /'; echo "[mesa] dump-end $f"
    fi
done
# Leave the display as the canonical probe does (the strict verdict samples it).
if [ -x /bin/drm_kms_probe ]; then
    mkfifo /kms_ready || exit 1
    case ",$DEV_ARG," in
        *,platform=kbl,*) set -- --sync ;;
        *) set -- ;;
    esac
    /bin/drm_kms_probe /dev/dri/card0 -1 "$@" &
    ready=$(timeout 60 cat /kms_ready)
    echo "[probe] kms ready: $ready"
    [ "$ready" = flip=delivered ] || echo "[mesa] RESULT flip FAIL"
fi
