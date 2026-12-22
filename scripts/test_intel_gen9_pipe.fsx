#load "../os/intel_scanout.fs"
#load "IntelPipeChecks.fs"
open IntelScanout
open IntelPipeChecks

let check expected actual =
    if actual <> expected then failwithf "expected %A, got %A" expected actual
check 42 (main ())
for lanes, first, second in [1,7,0; 2,0x77,0; 4,0x77,0x77] do
    check true (dpAligned lanes first second 1)
    check false (dpAligned lanes first second 0)
    for lane in 0..lanes-1 do
        for bit in 0..2 do
            let lost = (first ||| (second <<< 8)) ^^^ (1 <<< (4*lane+bit))
            check false (dpAligned lanes (lost &&& 255) (lost >>> 8) 1)
for port in 1..3 do
    for mode in 0..3 do
        let regs = Map [0x71008, 0xC0000000; 0x61400, 0x80000000 ||| (port <<< 28) ||| (mode <<< 24) ||| 6
                        0x46144, (port + 1) <<< 29; 0x64000 + port * 256, 0x80000006
                        0x64040 + port * 256, if mode = 2 then 0x80000300 else 0]
        let route (bank:Map<int,int>) = externalRoute 1 (fun r -> bank.[r])
        check (if mode = 3 then None else Some (struct (port, mode))) (route regs)
        for addr in regs.Keys do check None (route (regs.Add(addr, -1)))
        check None (route (regs.Add(0x46144, port <<< 29)))
check -1 (externalHpd (fun _ -> -1))

// Per-port HPD debouncing & duplicate suppression (DDI B/C/D).
let mutable hpdStable = 1
let mutable hpdPending = 1
let stepHpd sample =
    let struct (ns, np, ch) = debounceHpd hpdStable hpdPending sample
    hpdStable <- ns
    hpdPending <- np
    ch
// Single-tick glitch on B is suppressed; steady-state duplicates emit 0.
check 0 (stepHpd 0)
check 1 hpdStable
check 0 (stepHpd 1)
check 1 hpdStable
check 0 (stepHpd 1)
// Out-of-range / MMIO error sample preserves stable state and requires 2 matching ticks.
check 0 (stepHpd -1)
check 1 hpdStable
check 0 (stepHpd 8)
check 1 hpdStable
check 0 (stepHpd 0)
check 1 hpdStable
check 1 (stepHpd 0)
check 0 hpdStable
check 0 (stepHpd 0)
// Bouncing unconnected port (C = bit 1) must NOT starve a real transition on B (bit 0).
hpdStable <- 1; hpdPending <- 1
check 0 (stepHpd 2) // B=0, C=1
check 1 (stepHpd 0) // B=0 (confirmed!), C=0 (still bouncing)
check 0 hpdStable
check 0 (stepHpd 3) // B=1, C=1
check 1 (stepHpd 1) // B=1 (confirmed!), C=0
check 1 hpdStable
// 10 unplug/replug cycles on B (bit 0) and D (bit 2) with zero duplicates after settling.
hpdStable <- 0; hpdPending <- 0
for bit in [0; 2] do
    let mask = 1 <<< bit
    for _ in 1..10 do
        check 0 (stepHpd mask)
        check mask (stepHpd mask)
        check 0 (stepHpd mask)
        check 0 (stepHpd 0)
        check mask (stepHpd 0)
        check 0 (stepHpd 0)
// Dual-pipe check: eDP on pipe A (0x7F008) must not prevent reading external HDMI/DP on pipe B.
let dualRegs =
    Map [0x7F008, 0xC0000000; 0x6F400, 0x82000002
         0x71008, 0xC0000000; 0x61400, 0x90000006
         0x46144, 0x40000000; 0x64100, 0x80000000; 0x64140, 0]
check (Some (struct (1, 0))) (externalRoute 1 (fun r -> dualRegs.[r]))

// EDID 1.4 color depth, PIPE_MISC / MSA_MISC 6 bpc vs 8 bpc, and dpMnBpc math.
check 6 (edidBpc 4 0x90) // EDID 1.4 digital, 6 bpc
check 8 (edidBpc 4 0xA0) // EDID 1.4 digital, 8 bpc
check 8 (edidBpc 4 0xB0) // EDID 1.4 digital, 10 bpc clamped to 8
check 8 (edidBpc 4 0x80) // EDID 1.4 digital, undefined -> 8
check 8 (edidBpc 4 0xF0) // EDID 1.4 digital, reserved -> 8
check 8 (edidBpc 3 0x80) // EDID 1.3 digital -> 8
check 0 (edidBpc 4 0x10) // analog -> 0
check 0x50 (sklPipeMisc 6 true)
check 0x40 (sklPipeMisc 6 false)
check 0x00 (sklPipeMisc 8 false)
check -1 (sklPipeMisc 10 false)
check 0x01 (sklMsaMisc 6)
check 0x21 (sklMsaMisc 8)
check -1 (sklMsaMisc 12)
let struct (dm8, dn8, lm8, ln8) = dpMn24 148500 270000 2
let struct (dm6, dn6, lm6, ln6) = dpMnBpc 148500 270000 2 6
check dn8 dn6
check lm8 lm6
check ln8 ln6
check (int (148500L * 18L * 0x800000L / (270000L * 2L * 8L))) (dm6 &&& 0xFFFFFF)
if abs (((dm8 &&& 0xFFFFFF) * 3 / 4) - (dm6 &&& 0xFFFFFF)) > 1 then failwith "dm6/dm8 ratio mismatch"

// SKL DPLL0..3 register layout, WRPLL round-trip (even + odd dividers), and bounds.
check true (checkSklDpll ())
for clk in [25175; 74250; 138500; 148500; 241500; 297000; 594000] do
    let struct (ok, c1, c2) = sklCalcWrpll clk
    check true ok
    let got = sklWrpllGetFreq c1 c2
    if abs (got - clk) > 2 then failwithf "WRPLL round-trip %d Hz -> %d Hz" clk got
check (struct (false, 0, 0)) (sklCalcWrpll 10000)
check (struct (false, 0, 0)) (sklCalcWrpll 600000)

// SKL 892-block DDB partitioning & WM encoding.
check true (checkSklDdbWm ())
printfn "PASS: 92 Gen9 idle-pipe start/fault cases, 6/8 bpc+dither, SKL DPLL/WRPLL, 892-block DDB/WM, routes, MST rejection, lane faults, dual-pipe route and HPD debounce"

if fsi.CommandLineArgs.Length > 1 then
    let mutable mn = 0
    let mutable timings = 0
    for line in System.IO.File.ReadLines(fsi.CommandLineArgs.[1]) do
        let parts = line.Split(' ')
        let value i = int parts.[i]
        match parts.[0] with
        | "mn" ->
            let read = function 0x6C05C | 0x6C060 -> 1 | 0x6C058 -> value 1 | r -> failwithf "read %x" r
            check (value 2) (sklDpClock 0 read)
            check (struct (value 5 ||| (63 <<< 25), value 6, value 7, value 8)) (dpMn24 (value 3) (value 2) (value 4))
            mn <- mn + 1
        | "timing" ->
            let bank = Array.zeroCreate<int> (0xC8000 / 4)
            check true (checkPipe bank (value 1) 0)
            check 9 parts.Length
            for pair in parts.[2..] do
                let r = pair.Split(':') |> Array.map (fun v -> System.Convert.ToInt32(v, 16))
                check r.[1] bank.[r.[0] / 4]
            timings <- timings + 1
        | other -> failwithf "unexpected trace %s" other
    if mn = 0 then failwith "missing i915 M/N traces"
    check 4 timings
    printfn "PASS: %d Linux i915 DPLL/MN vectors and %d transcoder timing traces" mn timings
