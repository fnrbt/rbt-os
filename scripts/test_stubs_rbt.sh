#!/usr/bin/env bash
# Claimed test (track RB3): os/arch/x64/stubs.fs (layer v1 native-entry contract) compiles with the pinned
# rbtc (--kernel --define RBT --define ADDR64) after the layer files it needs, with a probe that
# installs both wake ISRs, the F# ISR template, cpuEnterCode and the raw calls; nothing undefined.
# Check the patch slots of the actual installed templates, including the exception stack switch.
set -u
R=$(cd "$(dirname "$0")/.." && pwd)
if [ -z "${RBTC:-}" ] || [ ! -f "$RBTC" ]; then echo "FAIL: RBTC not set or missing (pinned rbtc required)"; exit 1; fi
case "$RBTC" in *.dll) RUN=(dotnet "$RBTC") ;; *) RUN=("$RBTC") ;; esac
W=$(mktemp -d -p "${TMPDIR:-$R/.cache}" stubsrbt.XXXXXX) || exit 2
trap 'rm -rf "$W"' EXIT
cat > "$W/probe.fs" <<'FS'
module StubsProbe
let main (x: int64) : int64 =
    if x > 1000L then
        stubsInit (kptrOf x) 0x38 (mmioOf 0xFEE000B0L) (kptrOf x) 65536<bytes>
        isrWakeStub 40<vector> (kptrOf x)
        isrWakeMaskStub 41<vector> (kptrOf x) (mmioOf x) 0xD8<regoff> 1
        isrEntryStub 42<vector> (codeOf x)
        excStubInstall 6<vector> (codeOf x)
        excStubInstall 13<vector> (codeOf x)
        stubPatch64 (codeOf x) 8<bytes> 1L
        stubFree (codeOf x)
    let r = if x > 1000L then callCode1 (codeOf x) 3L + callCode2 (codeOf x) 1L 2L + callCode3 (codeOf x) 1L 2L 3L + callCode0 (codeOf x) else 0L
    r + int64 (cpuEnterCode ()) * 0L
FS
O="$R/os"
fail=0
if (cd "$W" && "${RUN[@]}" -o "$W/k.rbo" --kernel --define ADDR64 --define RBT \
      "$O/rbt_prelude.fs" "$O/rc_attrs.fs" "$O/units.fs" "$O/raw.fs" "$O/addr.fs" "$O/time.fs" "$O/hw.fs" \
      "$O/stubs.fs" "$W/probe.fs") > "$W/out.txt" 2>&1 \
   && grep -q '^undefined:' "$W/out.txt" && [ -s "$W/k.rbo" ] \
   && ! awk '/^undefined:/{f=1;next} f&&NF&&!/^\[/' "$W/out.txt" | grep -q .; then
  echo "PASS: rbtc compiles stubs.fs (nothing undefined)"
else
  grep -v jit-codegen "$W/out.txt" | tail -15; echo "FAIL: rbtc stubs.fs"; fail=1
fi
# Template patch slots: the byte before each imm64 slot is a mov-imm64 opcode (B8/B9/BE).
python3 - "$O/stubs.fs" <<'PY' || fail=1
import re,sys
src=open(sys.argv[1]).read()
def tmpl(name):
    m=re.search(r'let (?:private )?'+name+r' : byte\[\] =\s*\[\|(.*?)\|\]',src,re.S)
    body=re.sub(r'//[^\n]*','',m.group(1))
    return [int(t[:-2],0) for t in re.findall(r'0x[0-9A-Fa-f]+uy|\b[0-9]+uy',body)]
checks={'stubWakeTemplate':[3,24,35,48],'stubIsrTemplate':[37,53],'stubEnterTemplate':[5]}
ok=True
for n,offs in checks.items():
    b=tmpl(n)
    for o in offs:
        if b[o-1] not in (0xB8,0xB9,0xBA,0xBE) or b[o-2] not in (0x48,0x49):
            print("FAIL: %s slot +%d is not a mov r64, imm64 (bytes %s)"%(n,o,[hex(x) for x in b[o-2:o]])); ok=False
for prefix in ([], [0x6A, 0]):
    code=prefix+tmpl('stubExcNative')
    for offset,opcode,width in [(25,[0x48,0xB9],8),(58,[0xBF],4),(64,[0x48,0xBC],8),(79,[0x48,0xB8],8)]:
        pos=len(prefix)+offset
        if code[pos-len(opcode):pos+width] != opcode+[0]*width:
            print("FAIL: native exception patch slot +%d"%pos); ok=False
mask=tmpl('stubWakeTemplate')
if mask[16:18]!=[0xC7,0x00]: print("FAIL: stubWakeTemplate +18 is not the mov dword [rax], imm32 value"); ok=False
print("PASS: template patch slots" if ok else "FAIL: template patch slots")
sys.exit(0 if ok else 1)
PY
[ $fail -eq 0 ] && echo "PASS: test_stubs_rbt" || { echo "FAIL: test_stubs_rbt"; exit 1; }
