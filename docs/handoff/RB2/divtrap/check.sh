lineOf() { grep -anE "$1" "$OUT" | head -1 | cut -d: -f1; }
CTL=$(lineOf '^\[DIVTRAP\] control: ctlproc 1000 / 1 = 1000$')
PAN=$(lineOf '^\[PANIC\] ')
UD=$(lineOf '^\[PANIC\] #UD \(vector 6\) err=0x[0-9a-f]{16} rip=0x[0-9a-f]{16} in proc divproc \(pid [0-9]+\)$')
f=0
grep -aq "FAIL" "$OUT" && { echo "FAIL: the claim kernel reported a failure"; f=1; }
[[ -n $CTL ]] && echo "PASS: control proc (z = 1) returned its quotient, no trap" \
    || { echo "FAIL: no control quotient line (ctlproc 1000 / 1 = 1000)"; f=1; }
[[ -n $CTL && -n $PAN && $PAN -lt $CTL ]] && { echo "FAIL: a panic before the control's quotient"; f=1; }
[[ -n $UD ]] && echo "PASS: divproc's x / 0 is rt's panic naming #UD and the proc (uncaught exception -> ud2 -> excStub -> onCpuException)" \
    || { echo "FAIL: no '[PANIC] #UD (vector 6) ... in proc divproc (pid N)' line from rt.fs onCpuException"; f=1; }
[[ -n $PAN && -n $UD && $PAN -ne $UD ]] && { echo "FAIL: another panic came first"; f=1; }
[[ $(grep -ac "^\[PANIC\]" "$OUT") -le 1 ]] || { echo "FAIL: more than one panic line"; f=1; }
if [[ ${RBT_S4:-0} = 1 ]]; then
    echo "FAIL: RBT_S4=1 but the isolated-proc half is not written yet (kill + scheduler continues)"; f=1
else
    echo "SKIP (declared): isolated (ring-3) proc x / 0 -> proc killed, kernel and scheduler go on. Missing under rbt (S4):" \
         "ring-3 entry (usermode.fs port), SYSCALL stub, TSS/IST, and onCpuException's kill-and-reschedule path. RBT_S4=1 turns it on."
fi
[[ $f = 0 ]] || { tail -3 "$W/qemu-stderr.log"; fail "rbt div-trap boot ($W)"; }
