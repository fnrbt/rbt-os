#load "../drivers/graphics/intel/intel_scanout.fs"
open IntelScanout

// Gen9.5 Inspiron 13 7000 display classification & backlight
// (drivers/graphics/intel/intel_scanout.fs).
// The touchpad path of these machines (LPSS I2C IDs and timing, PCH GPIO) is
// tested by behaviour, against the device model: the models/hid/multi/touchpad
// hook and models/hid/run_oracle.sh with HID_FAMILY=spt (7370/7373) or cnp
// (7380/7386).

let mutable passed = 0

let check name expected actual =
    if expected <> actual then
        failwithf "FAIL [%s]: expected %A, got %A" name expected actual
    passed <- passed + 1

// 7370 / 7373: Kaby Lake-R UHD 620 (0x5917) + Sunrise Point-LP PCH (e.g. 0x9D4E)
check "KBL-R 0x5917 gen" 9 (generation 0x5917)
check "KBL-R 0x5917 buf_trans" true (sklIsKblBufTrans 0x5917)
check "KBL-R 0x5917 sku" 0 (sklSkuOf 0x5917) // fallback H/S per Linux pciids.h
check "SPT-LP 0x9D4E not CNP" false (pchIsCnp 0x9D4E)
check "KBL-R+SPT pchPwm" 2 (pchPwm 0x5917 0x9D4E)
check "KBL-R+SPT blcLayout" blcLayoutSptPch (backlightLayoutOf 0x5917 9 false)
check "KBL-R+SPT blcCount" 1 (backlightControllerCount 0x5917 9 false)
check "KBL-R+SPT rawclk fixed 24M" true (rawclkIs24FromStrap 9 false false 0)
check "KBL-R+SPT rawclk reg" 24 (rawclkFreqValPch 9 false false true)
check "KBL-R+SPT rawclk Hz" 24000000 (rawclkHzPch 9 false false true)
check "SPT GMBUS DPB/C/D" (5, 4, 6) (sklGmbusPin false 1, sklGmbusPin false 2, sklGmbusPin false 3)

// 7380 / 7386: Whiskey Lake-U UHD 620 (0x3EA0) + Cannon Point-LP PCH (e.g. 0x9D84)
check "WHL-U 0x3EA0 gen" 9 (generation 0x3EA0)
check "WHL-U 0x3EA0 buf_trans" true (sklIsKblBufTrans 0x3EA0)
check "WHL-U 0x3EA0 sku" 1 (sklSkuOf 0x3EA0) // U / ULT
check "CNP-LP 0x9D84 is CNP" true (pchIsCnp 0x9D84)
check "WHL-U+CNP pchPwm (BXT layout)" 0 (pchPwm 0x3EA0 0x9D84)
check "WHL-U+CNP blcLayout" blcLayoutBxt (backlightLayoutOf 0x3EA0 9 true)
check "WHL-U+CNP blcCount" 1 (backlightControllerCount 0x3EA0 9 true)
check "WHL-U+CNP rawclk strap=0" false (rawclkIs24FromStrap 9 true false 0)
check "WHL-U+CNP rawclk strap=1" true (rawclkIs24FromStrap 9 true false (1 <<< 8))
check "WHL-U+CNP rawclk 19.2M" ((19 <<< 16) ||| (4 <<< 26)) (rawclkFreqValPch 9 true false false)
check "WHL-U+CNP rawclk 24M" (24 <<< 16) (rawclkFreqValPch 9 true false true)
check "WHL-U+CNP rawclk Hz 19.2M" 19200000 (rawclkHzPch 9 true false false)
check "CNP GMBUS DPB/C/D" (1, 2, 4) (sklGmbusPin true 1, sklGmbusPin true 2, sklGmbusPin true 3)

// Negative guard: unknown PCH / non-Gen9 GPU
check "non-Gen9 0x46A6 gen" 12 (generation 0x46A6)
check "non-CNP 0xFFFF" false (pchIsCnp 0xFFFF)

printfn "PASS: Gen9.5 KBL-R (0x5917) & WHL-U (0x3EA0) display/backlight checks (%d)" passed
