// dotnet fsi scripts/test_composit_lease.fsx
#load "../lib/protocols/composit_wire.fs"
#load "../lib/protocols/LeaseWire.fs"
#load "../user/compositor/SurfaceLease.fs"

open LeaseWire

let check name expected actual =
    if expected <> actual then failwithf "%s: expected %A, got %A" name expected actual

let slots = SurfaceLease.create CompositWire.capacity
let call = SurfaceLease.dispatch slots
check "unallocated zero" -1L (call Token 0 1)
for sid = 0 to 7 do
    check "first free" (int64 sid) (call Allocate 0 0)
    check "first token" (int64 sid) (call Token sid 0)
check "full" -1L (call Allocate 0 0)
check "negative handle" -1L (call Token -1 1)
check "future generation" -1L (call Token 11 1)
check "invalid slot" -1L (call Token 8 0)
check "invalid drop" -1L (call Release -1 0)
check "drop" 1L (call Release 3 0)
check "double drop" -1L (call Release 3 0)
check "unmapped slot" -1L (call Token 3 0)
check "unmapped handle" -1L (call Token 3 1)
check "slot reused" 3L (call Allocate 0 0)
check "old handle" -1L (call Token 3 1)
check "new handle" 11L (call Token 3 0)
check "new resolution" 3L (call Token 11 1)
check "unaffected neighbor" 4L (call Token 4 1)

// Seed the penultimate released generation to exercise the actual wrap boundary.
let last = SurfaceLease.create 8
last.[7] <- -0x0fffffff
let edge = SurfaceLease.dispatch last
for sid = 0 to 7 do check "independent slots" (int64 sid) (edge Allocate 0 0)
check "last representable handle" 0x7fffffffL (edge Token 7 0)
check "last resolution" 7L (edge Token 0x7fffffff 1)
check "retire" 1L (edge Release 7 0)
check "retired handle" -1L (edge Token 0x7fffffff 1)
check "no wrap" -1L (edge Allocate 0 0)
check "other display still live" 7L (call Token 7 1)
