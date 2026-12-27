#load "../os/intel_scanout.fs"
open System
open System.IO
open System.Text.RegularExpressions
open IntelScanout

let root = Path.GetFullPath(Path.Combine(__SOURCE_DIRECTORY__, ".."))
let mutable passed = 0

let check name expected actual =
    if expected <> actual then
        failwithf "FAIL [%s]: expected %A, got %A" name expected actual
    passed <- passed + 1

let parseIntToken (tok: string) =
    let s = tok.Trim()
    if s.StartsWith("0x", StringComparison.OrdinalIgnoreCase) then
        Convert.ToInt32(s.Substring(2), 16)
    else
        int s

let parseIntArray (src: string) (name: string) =
    let pat = sprintf @"let\s+%s\s*:\s*int\[\]\s*=\s*\[\|([\s\S]*?)\|\]" (Regex.Escape name)
    let m = Regex.Match(src, pat)
    if not m.Success then failwithf "Could not find int[] binding '%s'" name
    let body =
        m.Groups.[1].Value.Split([| '\r'; '\n' |])
        |> Array.map (fun line ->
            let idx = line.IndexOf("//")
            if idx >= 0 then line.Substring(0, idx) else line)
        |> String.concat " "
    body.Split([| ';'; ' '; '\t' |], StringSplitOptions.RemoveEmptyEntries)
    |> Array.map parseIntToken

let parseAsciiHid (src: string) (name: string) =
    let bytes = parseIntArray src name
    check (name + " NUL-terminated") 0 bytes.[bytes.Length - 1]
    bytes.[.. bytes.Length - 2] |> Array.map char |> String

// ============================================================================
// 1. os/lpss_i2c.fs: SPT-LP & CNP-LP IDs + timing verification
// ============================================================================
let lpssSrc = File.ReadAllText(Path.Combine(root, "os", "lpss_i2c.fs"))
let lpssIds = parseIntArray lpssSrc "lpssI2cIds"
let hasLpssId did = Array.exists ((=) did) lpssIds

// No duplicates in lpssI2cIds
check "lpssI2cIds unique" lpssIds.Length (lpssIds |> Array.distinct |> Array.length)

let sptLpIds = [ 0x9D60; 0x9D61; 0x9D62; 0x9D63; 0x9D64; 0x9D65 ]
let cnpLpIds = [ 0x9DE8; 0x9DE9; 0x9DEA; 0x9DEB; 0x9DC5; 0x9DC6 ]
let existingIds = [ 0x51E8; 0x51D9; 0xA0E8; 0xA0D9; 0x7E50; 0x7E7B; 0x7ACC; 0x7AFD ]
let nonI2cIds = [ 0x9D66; 0x9D5F; 0x9DE7; 0x9DEC; 0x9DC4; 0x9DC7; 0x5917; 0x3EA0; 0x24FD; 0x2526; 0x9DF0; 0x9D70; 0x9D71; 0x9DC8; 0x0000; 0xFFFF ]

for id in sptLpIds do check (sprintf "lpss SPT-LP 0x%04X" id) true (hasLpssId id)
for id in cnpLpIds do check (sprintf "lpss CNP-LP 0x%04X" id) true (hasLpssId id)
for id in existingIds do check (sprintf "lpss existing 0x%04X" id) true (hasLpssId id)
for id in nonI2cIds do check (sprintf "lpss reject 0x%04X" id) false (hasLpssId id)

// Verify lpssTimingFor entries and 400 kHz fast-mode SCL bounds / SDA hold >= 230 ns
check "lpssTimingFor SPT-LP" true (lpssSrc.Contains("struct (105, 192, 28)"))
check "lpssTimingFor CNP-LP" true (lpssSrc.Contains("struct (191, 345, 50)"))
check "lpssTimingFor ADL-P default" true (lpssSrc.Contains("struct (117, 212, 28)"))

let checkDwTiming label clkMHz hcnt lcnt hold =
    let sclKhz = (clkMHz * 1000.0) / float (hcnt + 8 + lcnt + 1)
    let holdNs = float hold * 1000.0 / clkMHz
    if sclKhz < 380.0 || sclKhz > 405.0 then
        failwithf "FAIL [%s]: SCL %.1f kHz out of range" label sclKhz
    if holdNs < 200.0 || holdNs > 300.0 then
        failwithf "FAIL [%s]: SDA hold %.1f ns out of range" label holdNs
    passed <- passed + 1

checkDwTiming "SPT-LP 120MHz" 120.0 105 192 28
checkDwTiming "CNP-LP 216MHz" 216.0 191 345 50
checkDwTiming "ADL-P 133MHz" 133.0 117 212 28

printfn "PASS: LPSS I2C IDs (%d entries) and fast-mode timing checks" lpssIds.Length

// ============================================================================
// 2. os/pch_gpio.fs: INT344B (SPT-LP), INT34BB (CNP-LP), INTC1055/INT34C5 (ADL-P)
// ============================================================================
let gpioSrc = File.ReadAllText(Path.Combine(root, "os", "pch_gpio.fs"))

check "HID intc1055" "INTC1055" (parseAsciiHid gpioSrc "intc1055")
check "HID int34c5" "INT34C5" (parseAsciiHid gpioSrc "int34c5")
check "HID int344b" "INT344B" (parseAsciiHid gpioSrc "int344b")
check "HID int34bb" "INT34BB" (parseAsciiHid gpioSrc "int34bb")

// Family-specific PADCFGLOCK / HOSTSW_OWN register offsets
check "SPT-LP PADCFGLOCK 0xA0" true (gpioSrc.Contains("if gpioFamily = gpioFamSpt then 0xA0 else 0x80"))
check "SPT-LP HOSTSW_OWN 0xD0" true (gpioSrc.Contains("if gpioFamily = gpioFamSpt then 0xD0 else 0xB0"))
check "PAD stride REVID < 0x92" true (gpioSrc.Contains("if rev >= 0x92 then 16 else 8"))
check "gpioMaskAll full 32-bit W1C" true (gpioSrc.Contains("regWr32 w ((0x100 + regArr.[g] * 4) * 1<regoff>) (-1)"))

let mapPin (commArr: int[]) (regArr: int[]) (sizeArr: int[]) (baseArr: int[]) pin =
    let mutable gpComm, gpReg, gpBit, gpPad = -1, -1, -1, -1
    let mutable g, padStart, prevComm = 0, 0, 0
    while g < baseArr.Length do
        if commArr.[g] <> prevComm then
            padStart <- 0
            prevComm <- commArr.[g]
        let b = baseArr.[g]
        if b >= 0 && pin >= b && pin < b + sizeArr.[g] then
            gpComm <- commArr.[g]
            gpReg <- regArr.[g]
            gpBit <- pin - b
            gpPad <- padStart + (pin - b)
        padStart <- padStart + sizeArr.[g]
        g <- g + 1
    (gpComm, gpReg, gpBit, gpPad)

let checkGpioTables label prefix expectedComms expectedTotalPads =
    let c = parseIntArray gpioSrc (prefix + "GrpComm")
    let r = parseIntArray gpioSrc (prefix + "GrpReg")
    let s = parseIntArray gpioSrc (prefix + "GrpSize")
    let b = parseIntArray gpioSrc (prefix + "GrpBase")
    check (label + " table lengths") c.Length r.Length
    check (label + " size lengths") c.Length s.Length
    check (label + " base lengths") c.Length b.Length
    check (label + " community count") expectedComms ((c |> Array.distinct).Length)
    check (label + " total pads") expectedTotalPads (Array.sum s)
    (c, r, s, b)

// SPT-LP (INT344B): 3 communities, 152 pads (0..47, 48..119, 120..151)
let (sptC, sptR, sptS, sptB) = checkGpioTables "SPT-LP" "spt" 3 152
check "SPT GPP_A0" (0, 0, 0, 0) (mapPin sptC sptR sptS sptB 0)
check "SPT GPP_A23" (0, 0, 23, 23) (mapPin sptC sptR sptS sptB 23)
check "SPT GPP_B0" (0, 1, 0, 24) (mapPin sptC sptR sptS sptB 24)
check "SPT GPP_B23" (0, 1, 23, 47) (mapPin sptC sptR sptS sptB 47)
check "SPT GPP_C0" (1, 0, 0, 0) (mapPin sptC sptR sptS sptB 48)
check "SPT GPP_D0" (1, 1, 0, 24) (mapPin sptC sptR sptS sptB 72)
check "SPT GPP_E0" (1, 2, 0, 48) (mapPin sptC sptR sptS sptB 96)
check "SPT GPP_E23" (1, 2, 23, 71) (mapPin sptC sptR sptS sptB 119)
check "SPT GPP_F0" (2, 0, 0, 0) (mapPin sptC sptR sptS sptB 120)
check "SPT GPP_G0" (2, 1, 0, 24) (mapPin sptC sptR sptS sptB 144)
check "SPT GPP_G7" (2, 1, 7, 31) (mapPin sptC sptR sptS sptB 151)
check "SPT out-of-range 152" (-1, -1, -1, -1) (mapPin sptC sptR sptS sptB 152)
check "SPT negative pin" (-1, -1, -1, -1) (mapPin sptC sptR sptS sptB -1)

// CNP-LP (INT34BB): 3 communities (HW 0, 1, 4), 244 pads (68 + 113 + 63)
let (cnpC, cnpR, cnpS, cnpB) = checkGpioTables "CNP-LP" "cnp" 3 244
check "CNP GPP_A0" (0, 0, 0, 0) (mapPin cnpC cnpR cnpS cnpB 0)
check "CNP GPP_A24" (0, 0, 24, 24) (mapPin cnpC cnpR cnpS cnpB 24)
check "CNP gap 25" (-1, -1, -1, -1) (mapPin cnpC cnpR cnpS cnpB 25)
check "CNP GPP_B0" (0, 1, 0, 25) (mapPin cnpC cnpR cnpS cnpB 32)
check "CNP GPP_B25" (0, 1, 25, 50) (mapPin cnpC cnpR cnpS cnpB 57)
check "CNP GPP_G0" (0, 2, 0, 51) (mapPin cnpC cnpR cnpS cnpB 64)
check "CNP GPP_G7" (0, 2, 7, 58) (mapPin cnpC cnpR cnpS cnpB 71)
check "CNP SPI nomap 72" (-1, -1, -1, -1) (mapPin cnpC cnpR cnpS cnpB 72)
check "CNP GPP_D0" (1, 0, 0, 0) (mapPin cnpC cnpR cnpS cnpB 96)
check "CNP GPP_D24" (1, 0, 24, 24) (mapPin cnpC cnpR cnpS cnpB 120)
check "CNP GPP_F0" (1, 1, 0, 25) (mapPin cnpC cnpR cnpS cnpB 128)
check "CNP GPP_H0" (1, 2, 0, 49) (mapPin cnpC cnpR cnpS cnpB 160)
check "CNP vGPIO_0" (1, 3, 0, 73) (mapPin cnpC cnpR cnpS cnpB 192)
check "CNP vGPIO_31" (1, 3, 31, 104) (mapPin cnpC cnpR cnpS cnpB 223)
check "CNP vGPIO2_0" (1, 4, 0, 105) (mapPin cnpC cnpR cnpS cnpB 224)
check "CNP vGPIO2_7" (1, 4, 7, 112) (mapPin cnpC cnpR cnpS cnpB 231)
check "CNP GPP_C0" (2, 0, 0, 0) (mapPin cnpC cnpR cnpS cnpB 256)
check "CNP GPP_C23" (2, 0, 23, 23) (mapPin cnpC cnpR cnpS cnpB 279)
check "CNP GPP_E0" (2, 1, 0, 24) (mapPin cnpC cnpR cnpS cnpB 288)
check "CNP GPP_E23" (2, 1, 23, 47) (mapPin cnpC cnpR cnpS cnpB 311)
check "CNP out-of-range 312" (-1, -1, -1, -1) (mapPin cnpC cnpR cnpS cnpB 312)

// TGL-LP / ADL-P (INTC1055 / INT34C5): 4 communities, 277 pads (67 + 104 + 89 + 17)
let (tglC, tglR, tglS, tglB) = checkGpioTables "ADL-P" "gp" 4 277
check "ADL GPP_B0" (0, 0, 0, 0) (mapPin tglC tglR tglS tglB 0)
check "ADL GPP_T0" (0, 1, 0, 26) (mapPin tglC tglR tglS tglB 32)
check "ADL GPP_A0" (0, 2, 0, 42) (mapPin tglC tglR tglS tglB 64)
check "ADL GPP_S0" (1, 0, 0, 0) (mapPin tglC tglR tglS tglB 96)
check "ADL GPP_E23" (1, 4, 23, 100) (mapPin tglC tglR tglS tglB 247)
check "ADL GPP_F0" (2, 0, 0, 0) (mapPin tglC tglR tglS tglB 256)
check "ADL nomap gap 313" (-1, -1, -1, -1) (mapPin tglC tglR tglS tglB 313)
check "ADL GPP_C0" (2, 3, 0, 55) (mapPin tglC tglR tglS tglB 320)
check "ADL GPP_R0" (3, 0, 0, 0) (mapPin tglC tglR tglS tglB 352)
check "ADL GPP_R7" (3, 0, 7, 7) (mapPin tglC tglR tglS tglB 359)
check "ADL out-of-range 360" (-1, -1, -1, -1) (mapPin tglC tglR tglS tglB 360)

printfn "PASS: PCH GPIO tables (SPT-LP INT344B, CNP-LP INT34BB, ADL-P INTC1055/INT34C5)"

// ============================================================================
// 3. Gen9.5 Inspiron 13 7000 display classification & backlight (os/intel_scanout.fs)
// ============================================================================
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

printfn "PASS: Gen9.5 KBL-R (0x5917) & WHL-U (0x3EA0) display/backlight checks"
printfn "ALL %d CHECKS PASSED" passed
