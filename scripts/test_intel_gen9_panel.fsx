#load "../os/intel_scanout.fs"
open IntelScanout

let check expected actual =
    if expected <> actual then failwithf "expected %A, got %A" expected actual

for did, pch in [0x1916, 0x9D48; 0x5916, 0xA152; 0x591B, 0xA281] do
    check true (hasGen9Pwm did pch)
for did, pch in [0x5916, 0x9D84; 0x1916, 0xFFFF; 0x3185, 0x9D48; 0x5A85, 0xA152; 0x191F, 0xA152; 0x9A49, 0xA281] do
    check false (hasGen9Pwm did pch)

// Register snapshots from the i915 SPT layout. Unexpected reads and every
// write other than a packed period/duty update fail immediately.
let registers =
    [0x7F008, 0xC0000000; 0x6F400, 0x82005000; 0x64000, 0x80000006
     0xC7200, 0x80000008; 0xC7204, 7; 0xC8250, 0xA0000000; 0xC8254, 0x03E801F4]
let bank = dict registers
let read addr = bank.[addr]
let replace reg value addr = if addr = reg then value else read addr
let forbidden reg value = failwithf "unexpected write %x <- %x" reg value
for pipe, source in [0,0; 0,4; 1,5; 2,6] do
    let route = replace 0x6F400 (0x82000000 ||| (source <<< 12))
    check (Some (struct (1000, 50))) (readGen9Panel pipe route)
    check None (readGen9Panel ((pipe + 1) % 3) route)

let rejected =
    [0x7F008, 0x80000000; 0x6F400, 0x83005000; 0x6F400, 0x80005000
     0x6F400, 0x02005000; 0x64000, 0x80000080; 0x64000, 0
     0xC7200, 0x90000008; 0xC7200, 0x80000009; 0xC7200, 0x08000008
     0xC7204, 3; 0xC7204, 4; 0xC8250, 0; 0xC8254, 0; 0xC8254, 0x03E803E9]
for reg, value in rejected @ (registers |> List.map (fun (r, _) -> r, -1)) do
    let invalid = replace reg value
    check None (readGen9Panel 1 invalid)
    check false (setGen9Panel 1 1000 75 invalid forbidden)
check None (readGen9Panel 1 (replace 0xC8254 0x03E80000))
check false (setGen9Panel 1 999 75 read forbidden)
check false (setGen9Panel 1 1000 101 read forbidden)
check true (setGen9Panel 1 1000 50 read forbidden)
let mutable pwm = 0xC35061A8
let current addr = replace 0xC8254 pwm addr
let write addr value =
    check 0xC8254 addr
    check 0xC3500000 (value &&& 0xFFFF0000)
    pwm <- value
check (Some (struct (50000, 50))) (readGen9Panel 1 current)
for pct in [0; 100; 31] do
    check true (setGen9Panel 1 50000 pct current write)
    check (pct * 500) (pwm &&& 0xFFFF)
// Posting read returns the old value: the caller must not report success.
check false (setGen9Panel 1 50000 60 (replace 0xC8254 pwm) write)
printfn "Gen9 eDP PWM: accepted routes, guarded duty updates and rejection cases passed"
