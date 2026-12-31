#load "../lib/protocols/Wire.fs"
#load "../lib/protocols/PowerPolicy.protocol.fs"
#load "../lib/protocols/EcWire.fs"
#load "../drivers/platform/EcActor.fs"

open EcWire

let check expected actual =
    if actual <> expected then failwithf "expected %A, got %A" expected actual

let ec = Actor.create ()
let other = Actor.create ()
check viaAcpi (ec (route true true true))
check disabled (ec (route false true true))
check viaSci (ec (route false false true))
check disabled (ec (route false false false))
for q in [0; 255] do check -1L (ec (enqueue q))
for q = 1 to capacity do check (snapshot q 1) (ec (enqueue q))
check -1L (ec (enqueue 99))
check -1L (ec (delivered 2))
check -1L (other (delivered 1))
// AML needs reverse EC reads to unblock a backed-up query port.
for addr, bits, result in [255,1,1L; 255,9,-1L; 248,64,8L; 249,64,-1L; 0,65,-1L; 0,0,-1L] do
    check result (ec (region addr bits))
for q = 1 to capacity do
    check (snapshot (capacity-1) (q+1)) (ec (delivered q))
    check (snapshot capacity (q+1)) (ec (enqueue (q+capacity)))
check 0L (ec discard)
check -1L (ec (delivered (capacity+1)))
check (snapshot 1 254) (ec (enqueue 254))
check 0L (ec (delivered 254))
printfn "EC routes, reverse calls, wraparound, isolation and disconnect PASS"
