module Actor

open UsbDescWire

// Separately compiled USB descriptor & HID report parser actor (#16).
// Runs in its own tiny 32 KiB semispace with NO kernel prelude, NO DMA/MMIO,
// and NO ambient authority. Untrusted USB configuration and HID report
// descriptors are parsed and strictly bounds-checked here before xhci-hw
// configures any endpoint or usb-enum spawns any class worker.

let private maxBuf = 4096
let private maxFuncs = 16
let private maxEpsPerFunc = 8

let private classifyInterface vid pid cls sub proto =
    if vid = 0x0BDA && (pid = 0x8152 || pid = 0x8153 || pid = 0x8156) then fnNetR8152
    elif cls = 0xE0 && sub = 0x01 && proto = 0x01 then fnBluetoothHci
    elif cls = 0x0E && sub = 0x01 then fnVideoUvc
    elif cls = 0x01 && sub = 0x01 then fnAudioUac
    elif cls = 0x02 && sub = 0x0D then fnNetCdcNcm
    elif cls = 0x08 && sub = 0x06 && proto = 0x50 then fnMassStorage
    elif cls = 0x09 then fnHub
    elif cls = 0x03 && sub = 0x01 && proto = 0x01 then fnHidKeyboard
    elif cls = 0x03 && sub = 0x01 && proto = 0x02 then fnHidMouse
    elif cls = 0x03 then fnHidTablet
    elif cls = 0xFF && sub = 0x5D && proto = 0x01 then fnGamepad
    else fnUnknown

let private epAddrToDci (epByte: int) : int =
    let num = epByte &&& 0x0F
    if num = 0 then 1
    elif (epByte &&& 0x80) <> 0 then num * 2 + 1
    else num * 2

let create () : (int64 -> int64) =
    let buf = Array.zeroCreate<byte> maxBuf
    let funcWords = Array.zeroCreate<int64> maxFuncs
    let epWords = Array.zeroCreate<int64> (maxFuncs * maxEpsPerFunc)
    let mutable expectedLen = 0
    let mutable filled = 0
    let mutable curVid = 0
    let mutable curPid = 0
    let mutable funcCount = 0
    let mutable malformed = false
    let mutable hidLen = 0
    let mutable hidOverflow = false

    let pushBytes (isHid: bool) (word: int64) =
        let count = int ((word >>> 8) &&& 7L)
        if count <= 0 || count > 6 then
            if isHid then hidOverflow <- true else malformed <- true
            statusMalformed
        else
            let mutable i = 0
            while i < count do
                let b = byte ((word >>> (16 + i * 8)) &&& 0xFFL)
                if isHid then
                    if hidLen < maxBuf then
                        buf.[hidLen] <- b
                        hidLen <- hidLen + 1
                    else hidOverflow <- true
                else
                    if filled < maxBuf && filled < expectedLen then
                        buf.[filled] <- b
                        filled <- filled + 1
                    else malformed <- true
                i <- i + 1
            if (isHid && hidOverflow) || (not isHid && malformed) then statusMalformed
            else statusOk

    let parseConfig () =
        funcCount <- 0
        if malformed || filled < 9 || filled <> expectedLen then statusMalformed
        else
            let bLen = int buf.[0]
            let bType = int buf.[1]
            let wTotal = int buf.[2] ||| (int buf.[3] <<< 8)
            let cfgVal = int buf.[5]
            if bLen < 9 || bType <> 2 || wTotal < 9 || wTotal > filled then
                statusMalformed
            else
                let mutable pos = bLen
                let mutable ok = true
                let mutable curFunc = -1
                let mutable totalEps = 0
                let epCounts = Array.zeroCreate<int> maxFuncs
                while ok && pos < wTotal do
                    if pos + 2 > wTotal then
                        ok <- false
                    else
                        let dLen = int buf.[pos]
                        let dType = int buf.[pos + 1]
                        if dLen < 2 || pos + dLen > wTotal then
                            ok <- false
                        else
                            if dType = 4 then
                                if dLen < 9 then
                                    ok <- false
                                else
                                    let ifNum = int buf.[pos + 2]
                                    let alt = int buf.[pos + 3]
                                    let cls = int buf.[pos + 5]
                                    let sub = int buf.[pos + 6]
                                    let proto = int buf.[pos + 7]
                                    let kind = classifyInterface curVid curPid cls sub proto
                                    if alt = 0 && funcCount < maxFuncs then
                                        curFunc <- funcCount
                                        funcWords.[curFunc] <- packFuncWord kind ifNum alt cls sub proto 0
                                        funcCount <- funcCount + 1
                                    else
                                        curFunc <- -1
                            elif dType = 5 && curFunc >= 0 then
                                if dLen < 7 then
                                    ok <- false
                                else
                                    let addr = int buf.[pos + 2]
                                    let attr = int buf.[pos + 3]
                                    let mps = (int buf.[pos + 4] ||| (int buf.[pos + 5] <<< 8)) &&& 0x07FF
                                    let interval = int buf.[pos + 6]
                                    let dci = epAddrToDci addr
                                    let idx = epCounts.[curFunc]
                                    if mps = 0 || dci < 2 || dci > 31 then
                                        ok <- false
                                    elif idx < maxEpsPerFunc then
                                        epWords.[curFunc * maxEpsPerFunc + idx] <- packEpWord addr attr mps interval dci
                                        epCounts.[curFunc] <- idx + 1
                                        totalEps <- totalEps + 1
                            pos <- pos + dLen
                if not ok then
                    funcCount <- 0
                    statusMalformed
                else
                    for f = 0 to funcCount - 1 do
                        let w = funcWords.[f]
                        funcWords.[f] <- (w &&& 0x0000_FFFF_FFFF_FFFFL) ||| ((int64 epCounts.[f]) <<< 48)
                    statusOk
                    ||| ((int64 (cfgVal &&& 0xFF)) <<< 8)
                    ||| ((int64 (funcCount &&& 0xFF)) <<< 16)
                    ||| ((int64 (totalEps &&& 0xFF)) <<< 24)

    let parseHidReport () =
        if hidOverflow || hidLen < 2 then statusMalformed
        else
            let mutable pos = 0
            let mutable ok = true
            let mutable usagePage = 0
            let mutable detected = fnHidTablet
            let mutable hasDigitizer = false
            let mutable hasGamepad = false
            let mutable hasMouse = false
            let mutable hasKeyboard = false
            while ok && pos < hidLen do
                let prefix = int buf.[pos]
                if prefix = 0xFE then
                    // Long item: 3-byte header + dataSize
                    if pos + 3 > hidLen then ok <- false
                    else
                        let sz = int buf.[pos + 1]
                        if pos + 3 + sz > hidLen then ok <- false
                        else pos <- pos + 3 + sz
                else
                    let szCode = prefix &&& 3
                    let dataSize = if szCode = 3 then 4 else szCode
                    if pos + 1 + dataSize > hidLen then ok <- false
                    else
                        let mutable v = 0
                        for i = 0 to dataSize - 1 do
                            v <- v ||| (int buf.[pos + 1 + i] <<< (8 * i))
                        let tagType = prefix &&& 0xFC
                        if tagType = 0x04 then usagePage <- v
                        elif tagType = 0x08 then
                            if usagePage = 0x0D && (v = 0x04 || v = 0x05) then hasDigitizer <- true
                            elif usagePage = 0x01 && (v = 0x04 || v = 0x05) then hasGamepad <- true
                            elif usagePage = 0x01 && v = 0x02 then hasMouse <- true
                            elif usagePage = 0x01 && v = 0x06 then hasKeyboard <- true
                        pos <- pos + 1 + dataSize
            if not ok then statusMalformed
            else
                if hasDigitizer then detected <- fnHidTouch
                elif hasGamepad then detected <- fnGamepad
                elif hasKeyboard then detected <- fnHidKeyboard
                elif hasMouse then detected <- fnHidMouse
                statusOk ||| ((int64 detected) <<< 8)

    fun word ->
        let op = word &&& 0xFFL
        if op = opReset then
            expectedLen <- int ((word >>> 8) &&& 0xFFFFL)
            curVid <- int ((word >>> 24) &&& 0xFFFFL)
            curPid <- int ((word >>> 40) &&& 0xFFFFL)
            filled <- 0
            funcCount <- 0
            malformed <- expectedLen < 9 || expectedLen > maxBuf
            if malformed then statusMalformed else statusOk
        elif op = opPush6 then
            pushBytes false word
        elif op = opFinish then
            parseConfig ()
        elif op = opGetFunc then
            let idx = int ((word >>> 8) &&& 0xFFL)
            if idx >= 0 && idx < funcCount then funcWords.[idx] else 0L
        elif op = opGetEp then
            let fi = int ((word >>> 8) &&& 0xFFL)
            let ei = int ((word >>> 16) &&& 0xFFL)
            if fi >= 0 && fi < funcCount && ei >= 0 && ei < maxEpsPerFunc then
                epWords.[fi * maxEpsPerFunc + ei]
            else 0L
        elif op = opResetHid then
            hidLen <- 0
            hidOverflow <- false
            statusOk
        elif op = opPushHid6 then
            pushBytes true word
        elif op = opFinishHid then
            parseHidReport ()
        else
            statusMalformed
