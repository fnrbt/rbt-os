import sys
p = sys.argv[1]; s = open(p).read()
a = """        let minC = (20 * tscPerUs * 256) / tscPerLapicX256
        if c <= 0 then 0 elif c < minC then minC else c
    else umTimerQuantum
"""
b = """        let minC = (20 * tscPerUs * 256) / tscPerLapicX256
        if c <= 0 then umDueSkip minC elif c < minC then minC else c
    else umTimerQuantum
"""
assert s.count(a) == 1, p
s = s.replace(a, b)
a2 = "let umQuantumCount () ="
b2 = """// A timer deadline already due: skip ring 3 for a turn so the scheduler
// serves it first, but at most 2 turns in a row. Procs that keep re-arming
// short sleeps (AML Stall loops under an interrupt storm) always have one
// due, and ring 3 would never run again; the 3rd turn runs ring 3 for the
// minimum quantum.
let mutable umDueSkips = 0
let umDueSkip (minC: int) : int =
    if umDueSkips < 2 then
        umDueSkips <- umDueSkips + 1
        0
    else
        umDueSkips <- 0
        minC

let umQuantumCount () ="""
assert s.count(a2) == 1
s = s.replace(a2, b2)
open(p, 'w').write(s); print("ok", p)
