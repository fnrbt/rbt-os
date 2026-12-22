# shellcheck shell=bash
# deqp: run dEQP-GLES2 / dEQP-GLES3 (Khronos VK-GL-CTS, the suites Mesa CI runs
# for iris on ADL) with Mesa iris on the emulated Intel GPU.
#   DEV_ARG = LIST[,key=val...]
#     LIST    a list file (path, NAME for models/gpu/multi/deqp/lists/NAME.txt,
#             or a CTS mustpass list DEQP_DIR/mustpass/NAME.txt: gles2-main,
#             gles3-main, the lists Mesa CI's iris-adl job runs)
#             or case globs joined with '+': dEQP-GLES2.functional.color_clear.*
#             Lines: a case name or glob; '#' comments.
#     keys    timeout=SECS (whole guest run, default 1800)  batch=N (cases per
#             deqp process, default 100)  xfail=FILE|NAME (expected failures,
#             default lists/xfail.txt)  verdict=0 (strict i915 verdict advisory)
#             platform=adl-s|adl-p
#             fraction=N[:K]  every Nth case of the list starting at K (default
#             0), like deqp-runner --fraction: a deterministic slice of a full
#             mustpass list
#             qpa=1  save the deqp log with images as linux/deqp/deqp.qpa
#   e.g. harness/multi/multi.sh --mode linux 'deqp:dEQP-GLES2.functional.color_clear.*'
# deqp comes from DEQP_DIR (default .cache/deqp; build-deqp.sh makes it):
#   DEQP_DIR/gles{2,3}/deqp-gles{2,3} + data, DEQP_DIR/dEQP-GLES{2,3}-cases.txt.
# Mesa comes from the host as in the mesa hook.  Each case runs on a 256x256
# pbuffer, rgba8888d24s8ms0, as in Mesa's deqp-iris-adl.toml.
# Results: linux/deqp/results.txt "case STATUS detail".  Device FAIL: any case
# not Pass / NotSupported / QualityWarning / CompatibilityWarning that is not
# in the xfail list, an xfail that passes (stale entry: listed, not fatal),
# cases that never ran, or (verdict=1) a strict i915 verdict FAIL.
# shellcheck disable=SC1091
source "$DEV_HOOK_DIR/../_fgpu.sh"
DEV_KSITE='i915|drm|gpu/drm'
MESA_LIBDIR=${MESA_LIBDIR:-/usr/lib/x86_64-linux-gnu}
DEQP_DIR=${DEQP_DIR:-$ROOT/.cache/deqp}

IFS=',' read -r -a _kv <<<"$DEV_ARG"
DEQP_LIST=${_kv[0]:-}; DEQP_TIMEOUT=1800; DEQP_BATCH=100; DEQP_VERDICT=1; DEQP_XFAIL=xfail; DEQP_FRACTION=1:0; DEQP_QPA=0
for _x in "${_kv[@]:1}"; do
    case $_x in
        platform=*) FGPU_PLATFORM=${_x#*=} ;;
        timeout=*) DEQP_TIMEOUT=${_x#*=} ;;
        batch=*) DEQP_BATCH=${_x#*=} ;;
        verdict=*) DEQP_VERDICT=${_x#*=} ;;
        xfail=*) DEQP_XFAIL=${_x#*=} ;;
        qpa=*) DEQP_QPA=${_x#*=} ;;
        fraction=*) DEQP_FRACTION=${_x#*=}; [[ $DEQP_FRACTION == *:* ]] || DEQP_FRACTION+=":0" ;;
    esac
done
[[ ${MEMORY:-1024} -lt 3072 ]] && export MEMORY=3072
GUEST_TIMEOUT=${GUEST_TIMEOUT:-$((DEQP_TIMEOUT + 240))}; export GUEST_TIMEOUT

deqp_listfile() {   # NAME|path -> path
    if [[ -f "$1" ]]; then echo "$1"
    elif [[ -f "$DEQP_DIR/mustpass/$1.txt" ]]; then echo "$DEQP_DIR/mustpass/$1.txt"
    else echo "$DEV_HOOK_DIR/lists/$1.txt"; fi
}

deqp_libs() {
    local f
    {
        echo "$DEQP_DIR/gles2/deqp-gles2"; echo "$DEQP_DIR/gles3/deqp-gles3"
        for f in libEGL_mesa.so.0 libgbm.so.1 gbm/dri_gbm.so dri/libdril_dri.so libgallium-*.so libGLdispatch.so.0 libEGL.so.1 libGLESv2.so.2; do
            ls "$MESA_LIBDIR"/$f 2>/dev/null
        done
    } | while read -r f; do
        ldd "$f" 2>/dev/null | awk '$2 == "=>" && $3 ~ /^\// { print $3 } $1 ~ /^\/.*ld-linux/ { print $1 }'
        case $f in "$DEQP_DIR"/*) ;; *) echo "$f" ;; esac
    done | sort -u
}

dev_check_available() {
    fgpu_available || return 1
    [[ -x "$DEQP_DIR/gles2/deqp-gles2" && -x "$DEQP_DIR/gles3/deqp-gles3" ]] \
        || { echo "no deqp in $DEQP_DIR (models/gpu/multi/deqp/build-deqp.sh)"; return 1; }
    [[ -r "$MESA_LIBDIR/libEGL_mesa.so.0" ]] || { echo "no host Mesa EGL in $MESA_LIBDIR"; return 1; }
}

dev_prepare() {
    [[ $MODE = linux ]] || { echo "deqp: Linux only"; return 77; }
    local src
    if [[ "$DEQP_LIST" == *'*'* || "$DEQP_LIST" == dEQP-* ]]; then
        tr '+' '\n' <<<"$DEQP_LIST" >"$DEV_DIR/globs"
    else
        src=$(deqp_listfile "$DEQP_LIST"); [[ -r "$src" ]] || { echo "deqp: no list $src"; return 1; }
        sed 's/#.*//; s/[[:space:]]*$//; /^$/d' "$src" >"$DEV_DIR/globs"
    fi
    # expand the globs against deqp's own case lists (TEST: lines)
    python3 - "$DEV_DIR/globs" "$DEQP_FRACTION" "$DEQP_DIR"/dEQP-GLES2-cases.txt "$DEQP_DIR"/dEQP-GLES3-cases.txt >"$DEV_DIR/cases" <<'EOF' || return 1
import sys, fnmatch, re
globs = [g.strip() for g in open(sys.argv[1]) if g.strip()]
frac, start = (int(x) for x in sys.argv[2].split(':'))
cases = []
for f in sys.argv[3:]:
    cases += [l.split(None, 1)[1].strip() for l in open(f) if l.startswith('TEST:')]
known = set(cases)
seen = []; have = set()
for g in globs:
    if not any(ch in g for ch in '*?['):
        if g not in known: print("deqp: no case " + g, file=sys.stderr); sys.exit(1)
        hit = [g]
    else:
        rx = re.compile(fnmatch.translate(g))
        hit = [c for c in cases if rx.match(c)]
        if not hit: print("deqp: no case matches " + g, file=sys.stderr); sys.exit(1)
    for c in hit:
        if c not in have: have.add(c); seen.append(c)
for i, c in enumerate(seen):
    if i % frac == start: print(c)
EOF
    echo "deqp: $(wc -l <"$DEV_DIR/cases") case(s)"
    { echo "$DEQP_TIMEOUT"; echo "$DEQP_BATCH"; echo "$DEQP_QPA"; } >"$DEV_DIR/params"
    dpkg-query -W -f='${Version}\n' libegl-mesa0 2>/dev/null >"$DEV_DIR/mesa_version" || true
    gcc -O2 -Wall -static -o "$DEV_DIR/drm_kms_probe" "$ROOT/scripts/drm_kms_probe.c" || return 1
}

dev_files() {
    echo "$DEV_DIR/cases etc/deqp_cases"
    echo "$DEV_DIR/params etc/deqp_params"
    echo "$DEV_DIR/drm_kms_probe bin/drm_kms_probe"
    local m f
    for m in gles2 gles3; do
        echo "$DEQP_DIR/$m/deqp-$m opt/deqp/$m/deqp-$m"
        (cd "$DEQP_DIR/$m" && find "$m" -type f) | while read -r f; do echo "$DEQP_DIR/$m/$f opt/deqp/$m/$f"; done
    done
    deqp_libs | while read -r f; do echo "$f ${f#/}"; done
    echo "$MESA_LIBDIR/dri/libdril_dri.so ${MESA_LIBDIR#/}/dri/iris_dri.so"
    # deqp dlopen()s the unversioned libEGL.so / libGLESv2.so: guest.sh makes
    # them symlinks (a copy would be a second libEGL instance, see there)
    echo "/usr/share/glvnd/egl_vendor.d/50_mesa.json usr/share/glvnd/egl_vendor.d/50_mesa.json"
    local ld; ld=$(ldd "$MESA_LIBDIR/libEGL.so.1" | awk '$1 ~ /ld-linux/ { print $1 }')
    [[ -n "$ld" ]] && echo "$ld lib64/$(basename "$ld")"
}
dev_kmods() { echo i915; }
dev_kmod_args() { echo "i915 enable_guc=0 reset=0 dmc_firmware_path=/dev/null enable_dc=0 disable_power_well=0 enable_fbc=0 enable_psr=0 enable_sagv=0"; }
dev_qemu_args() { fgpu_qemu_args; }

dev_linux_check() {
    local vbad=0
    fgpu_verdict >"$DEV_DIR/verdict.txt" 2>&1 || vbad=1
    sed -n 's/^\[deqp\] RESULT //p' "$DEV_GUEST_LOG" >"$DEV_DIR/results.txt" 2>/dev/null
    if grep -q '^\[deqp\] dump-begin qpa' "$DEV_GUEST_LOG"; then
        sed -n '/^\[deqp\] dump-begin qpa/,/^\[deqp\] dump-end qpa/s/^\[deqp-b64\] //p' "$DEV_GUEST_LOG" \
            | base64 -d 2>/dev/null | gunzip -c >"$DEV_DIR/deqp.qpa" 2>/dev/null
    fi
    grep -a '^\[deqp\] \(renderer\|batch\|done\)' "$DEV_GUEST_LOG" | tail -3
    local xf; xf=$(deqp_listfile "$DEQP_XFAIL")
    python3 - "$DEV_DIR/cases" "$DEV_DIR/results.txt" "$xf" "$DEV_DIR" <<'EOF'
import sys, fnmatch, re, os, collections
cases = [l.strip() for l in open(sys.argv[1]) if l.strip()]
res = {}
for l in open(sys.argv[2], errors='replace'):
    p = l.rstrip('\n').split(' ', 2)
    if len(p) >= 2: res[p[0]] = (p[1], p[2] if len(p) > 2 else '')
xf = []
if os.path.exists(sys.argv[3]):
    for l in open(sys.argv[3]):
        l = l.split('#', 1)[0].strip()
        if l: xf.append(re.compile(fnmatch.translate(l.split()[0])))
ok = {'Pass', 'NotSupported', 'QualityWarning', 'CompatibilityWarning'}
cnt = collections.Counter(); bad = []; xfailed = []; xpass = []; missing = []
for c in cases:
    if c not in res: missing.append(c); cnt['Missing'] += 1; continue
    st, det = res[c]; cnt[st] += 1
    isx = any(r.match(c) for r in xf)
    if st in ok:
        if isx and st == 'Pass': xpass.append(c)
    elif isx: xfailed.append(c)
    else: bad.append((c, st, det))
with open(os.path.join(sys.argv[4], 'failures.txt'), 'w') as f:
    for c, st, det in bad: f.write(f"{c} {st} {det}\n")
    for c in missing: f.write(f"{c} Missing\n")
if 'driver' in res: bad.insert(0, ('driver', res['driver'][0], res['driver'][1]))
for c, st, det in bad[:10]: print(f"  {st:12} {c} {det[:100]}")
for c in missing[:3]: print(f"  Missing      {c}")
if xpass: print(f"  {len(xpass)} xfail(s) now pass (stale entries), e.g. {xpass[0]}")
print("deqp: " + ", ".join(f"{k} {v}" for k, v in sorted(cnt.items())) + f"; xfail {len(xfailed)}")
sys.exit(1 if bad or missing else 0)
EOF
    local bad=$?
    if (( vbad )); then
        grep -m1 VERDICT "$DEV_DIR/verdict.txt"
        (( DEQP_VERDICT )) && bad=1
    fi
    echo "deqp (mesa $(cat "$DEV_DIR/mesa_version" 2>/dev/null)): $(wc -l <"$DEV_DIR/cases") case(s); i915 verdict $( (( vbad )) && echo FAIL || echo PASS)"
    return $bad
}
