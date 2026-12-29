#load "../lib/protocols/IntelDisplayWire.fs"
#load "../drivers/graphics/intel/IntelDisplayActor.fs"

open IntelDisplayWire

let check name ok = if not ok then failwith name
let driver = Actor.create ()
let call s op v =
    let reply = driver (message op s v)
    check "invalid response envelope" (operation reply = op && connector reply = s)
    body reply

let add s n clock flags h v ht vt =
    call s horizontal h |> ignore
    call s vertical v |> ignore
    call s totals (dimensions ht vt) |> ignore
    int (call s addMode (timing clock flags n))

let h1080 = axis 1920 2008 2052
let v1080 = axis 1080 1084 1089
let hd n clock flags = add 7 n clock flags h1080 v1080 2200 1125
let pick s limit lanes kind count mask = call s selectMode (modeRequest limit lanes kind count mask)
let index result = (int result &&& 255) - 1
let config (result: int64) = int (result >>> 8)

check "out-of-order hsync" (add 7 0 148500 4 (axis 1920 1919 2052) v1080 2200 1125 = 0)
check "zero vsync" (add 7 0 148500 4 h1080 (axis 1080 1084 1084) 2200 1125 = 0)
check "sync beyond blanking" (add 7 0 148500 4 h1080 v1080 2200 1088 = 0)
check "1080p30 first" (hd 0 74250 3 = 0x301)
check "1080p60 second" (hd 1 148500 3 = 0x302)
check "unflagged EDID prefers first" (index (pick 7 594000 0 2 2 3) = 0)
check "unstaged descriptor cannot promote" (call 7 addMode (timing 148500 4 2) = 0L)
check "duplicate promotes, keeps original polarities" (hd 2 148500 4 = 0x702)
check "preferred over first" (index (pick 7 594000 0 2 2 3) = 1)
check "DVI clock cap" (index (pick 7 100000 0 3 2 3) = 0)
check "4K timing" (add 7 2 594000 3 (axis 3840 4016 4104) (axis 2160 2168 2178) 4400 2250 = 0x303)
check "unsupported PHY entries excluded" (index (pick 7 594000 0 2 3 5) = 2)
check "explicit bandwidth failure" (pick 7 270000 4 1 3 4 = 0L)
let selected = pick 7 540000 4 1 3 7
check "preferred and link committed together" (index selected = 1 && config selected = link 162000 4)
check "other slot independent" (pick 0 540000 4 1 3 7 = 0L)
check "replug resets stale preference" (hd 0 148500 0 = 1 && pick 7 540000 4 1 3 7 = 0L)
check "unusable preferred timing" (hd 1 594001 4 = 0x402)
check "fallback timing" (hd 2 154000 0 = 3)
check "equal area breaks tie by clock" (index (pick 7 594000 0 2 3 7) = 2)
check "independent instance" (body (Actor.create () (message selectMode 7 (modeRequest 594000 0 2 3 7))) = 0L)

let next op clock maxRate lanes prev width = int (call 0 op (linkRequest clock maxRate lanes (prev / 27000) width))
check "exact 24bpp capacity" (next sst 180000 270000 2 0 0 = link 270000 2)
check "one kHz over capacity" (next sst 180001 270000 2 0 0 = 0)
check "bad lane fallback" (next sst 148500 540000 4 162000 4 = link 270000 2)
check "consume all SST tuples" (next sst 148500 540000 4 540000 4 = 0)
check "eDP table maximum" (next edp 148500 432000 4 0 0 = link 432000 4)
check "fixed-width eDP fallback" (next edpFallback 148500 432000 4 0 0 = link 270000 4)
check "eDP cannot squeeze onto slower link" (next edpFallback 148500 432000 1 0 0 = 0)

let start s rate lanes = int (call s train (training rate lanes 0x14 1 1))
let step s obs = int (call s sample obs)
let lock = observation 0x11 0x11 0 0 0
let good = observation 0x77 0x77 1 0 0
check "invalid lane count" (start 0 540000 3 = 0 && step 0 good = 0)
check "training starts at base levels" (start 0 810000 4 = adjust && start 1 270000 2 = adjust)
let drive = step 0 (observation 0 0 0 0x03 0x80)
check "cross-lane pre-emphasis clamps swing" (actionOf drive = adjust && swingOf drive = 1 && emphasisOf drive = 2)
let tps4 = step 0 lock
let tps3 = step 1 lock
check "HBR3 TPS4" (actionOf tps4 = equalize && patternOf tps4 = 7 && sourceOf tps4 = 5)
check "HBR TPS3" (actionOf tps3 = equalize && patternOf tps3 = 0x23 && sourceOf tps3 = 4)
check "loss of recovery aborts EQ" (step 1 0L = 0 && step 1 good = 0)
check "alignment mandatory" (actionOf (step 0 (observation 0x77 0x77 0 0 0)) = adjust)
check "EQ completes only once" (step 0 good = trained && step 0 good = 0)
check "active lanes only" (call 0 status (observation 0x77 0 1 0 0 ||| (2L <<< 40)) = 3L)
check "all four lanes needed" (call 0 status (observation 0x77 0 1 0 0 ||| (4L <<< 40)) = 0L)
start 0 540000 4 |> ignore
for _ = 1 to 4 do check "unchanged CR setting" (step 0 0L = adjust)
check "fifth identical setting stops" (step 0 0L = 0)
start 0 540000 4 |> ignore
step 0 lock |> ignore
for _ = 1 to 4 do check "EQ retry" (step 0 lock = adjust)
check "fifth EQ failure stops" (step 0 lock = 0)

let pll op refKHz clock = call 0 op (pllRequest refKHz clock)
check "24 MHz HBR2" (pll comboDp 24000 540000 = 0x4801000151L)
check "38.4 MHz half fraction" (pll comboDp 38400 540000 = 0x4800e001a5L)
check "unsupported DP clock" (pll comboDp 24000 243000 = 0L)
check "HDMI clock outside DCO window" (pll comboHdmi 24000 1000 = 0L)
// 5 * 148500 * 12 = 8910000; P=2, Q=3, K=2, integer=371, fraction=8192.
check "1080p60 WRPLL" (pll comboHdmi 24000 148500 = 0xe8400800173L)
printfn "Intel display actor OK"
