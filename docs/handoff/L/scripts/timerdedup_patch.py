import sys
p = sys.argv[1]; s = open(p).read()
a = """let timerInsert (deadline: int) (pid: int) =
    if timerCount < timerMaxEntries then
        let idx = timerCount
        ptrWrite64 (timerDeadlinesBase + idx * 8) deadline
        ptrWrite64 (timerPidsBase + idx * 8) pid
        timerCount <- timerCount + 1
        timerSiftUp idx
"""
b = """let timerAppend (deadline: int) (pid: int) =
    if timerCount < timerMaxEntries then
        let idx = timerCount
        ptrWrite64 (timerDeadlinesBase + idx * 8) deadline
        ptrWrite64 (timerPidsBase + idx * 8) pid
        timerCount <- timerCount + 1
        timerSiftUp idx

// heap index of pid's entry, or -1
let rec timerFind (pid: int) (i: int) =
    if i >= timerCount then -1
    elif ptrRead64 (timerPidsBase + i * 8) = pid then i
    else timerFind pid (i + 1)

let timerUpdate (at: int) (deadline: int) =
    let old = ptrRead64 (timerDeadlinesBase + at * 8)
    ptrWrite64 (timerDeadlinesBase + at * 8) deadline
    if deadline < old then timerSiftUp at
    else timerSiftDown at

// One entry per pid: a proc's newer deadline replaces its old one (a timed
// sync woken early by its event left the old entry behind; enough of those
// filled the 64-entry heap and timerInsert dropped new deadlines, so a
// sleeper was never woken and every CPU idled forever: the smp4 soak
// stall). Bounded by maxProcs, so the heap can't overflow.
let timerInsert (deadline: int) (pid: int) =
    let at = timerFind pid 0
    if at >= 0 then timerUpdate at deadline
    else timerAppend deadline pid
"""
assert s.count(a) == 1, p
s = s.replace(a, b)
open(p, 'w').write(s); print("ok", p)
