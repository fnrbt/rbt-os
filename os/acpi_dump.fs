[<AutoOpen>]
module AcpiDump

// Canonical namespace / device dump, byte-identical to the ACPICA oracle's
// '@' lines (trackP/oracle/oracle.c).

let outStrQ (b: ABuf) =
    aOutC 0x22
    let mutable i = 0
    while i < b.BLen do
        let c = abGet b i
        if c >= 0x20 && c < 0x7F && c <> 0x22 && c <> 0x5C then aOutC c
        else
            aOutS "\\x"
            outHex2 c
        i <- i + 1
    aOutC 0x22

let rec outValue (o: AObj) =
    match o with
    | OInt v ->
        aOutS "0x"
        outHex v
    | OStr b -> outStrQ b
    | OBuf b ->
        aOutC 0x7B
        outHex (int64 b.BLen)
        aOutC 0x3A
        let mutable i = 0
        while i < b.BLen do
            if i > 0 then aOutC 0x20
            outHex2 (abGet b i)
            i <- i + 1
        aOutC 0x7D
    | OPkg a ->
        aOutC 0x5B
        let mutable i = 0
        while i < a.Length do
            if i > 0 then aOutS ", "
            outValue a.[i]
            i <- i + 1
        aOutC 0x5D
    | ORefNode n ->
        aOutS "REF("
        outPath n
        aOutC 0x29
    | ONone -> aOutS "NULL"
    | _ ->
        aOutC 0x54
        outDec (int64 (typeOfObj o))

let dumpType (n: int) : int =
    let t = nsType.[n]
    if t = tyScope then 0
    elif t = tyAlias then
        let x = nsDeAlias n
        if x < 0 then 0 else (let tt = nsType.[x] in if tt = tyScope then 0 else tt)
    else t

let dumpNs () =
    let mutable n = nsWalkNext 0 0
    while n >= 0 do
        let t = dumpType n
        aOutS "@NS "
        outPath n
        aOutC 0x20
        outDec (int64 t)
        if t >= 1 && t <= 4 && nsType.[n] <> tyAlias then
            aErr <- 0
            let v = evalNode n (Array.create 0 ONone)
            aOutC 0x20
            if aErr <> 0 then aOutS "ERR" else outValue v
            aErr <- 0
        aOutC 10
        n <- nsWalkNext 0 n

// Render the last evalChild result, including its childFound/aErr status.
let private outKey (key: string) (v: AObj) : AObj =
    aOutC 0x20
    aOutS key
    aOutC 0x3D
    if not childFound then
        aOutC 0x2D
        ONone
    elif aErr <> 0 then
        aOutS "ERR"
        aErr <- 0
        ONone
    else
        outValue v
        v

let evalKey (n: int) (seg: int) (key: string) : AObj =
    outKey key (evalChild n seg)

let outSrc (r: ARes) =
    aOutS " src="
    if r.RHasSrc && r.RSrc.BLen > 0 then outBufBytes r.RSrc else aOutC 0x2D
    aOutS " srcidx="
    outDec (if r.RHasSrc && r.RSrc.BLen > 0 then int64 r.RSrcIdx else 0L)

let outKV (k: string) (v: int64) =
    aOutC 0x20
    aOutS k
    aOutC 0x3D
    outDec v
let outKX (k: string) (v: int64) =
    aOutC 0x20
    aOutS k
    aOutS "=0x"
    outHex v
let outList (l: int64[]) =
    let mutable i = 0
    while i < l.Length do
        if i > 0 then aOutC 0x2C
        outDec l.[i]
        i <- i + 1

let outAddrCommon (v: int64[]) =
    outKV "rtype" v.[0]
    outKV "pc" v.[1]
    outKV "dec" v.[2]
    outKV "minf" v.[3]
    outKV "maxf" v.[4]
    if v.[0] = 0L then
        outKV "wp" v.[5]
        outKV "cache" v.[6]
        outKV "range" v.[7]
        outKV "xl" v.[8]
    elif v.[0] = 1L then
        outKV "range" v.[5]
        outKV "xl" v.[6]
        outKV "xlt" v.[7]
    else outKX "tflags" v.[5]
let outAddrVals (v: int64[]) =
    outKX "gran" v.[9]
    outKX "min" v.[10]
    outKX "max" v.[11]
    outKX "xlo" v.[12]
    outKX "len" v.[13]

let outResSmall (r: ARes) =
    let v = r.RV
    let k = r.RKind
    if k = rkIrq then
        aOutS "IRQ"
        outKV "len" v.[0]
        outKV "trig" v.[1]
        outKV "pol" v.[2]
        outKV "share" v.[3]
        outKV "wake" v.[4]
        aOutS " irqs="
        outList r.RList
    elif k = rkDma then
        aOutS "DMA"
        outKV "type" v.[0]
        outKV "bm" v.[1]
        outKV "xfer" v.[2]
        aOutS " chans="
        outList r.RList
    elif k = rkStartDep then
        aOutS "STARTDEP"
        outKV "len" v.[0]
        outKV "compat" v.[1]
        outKV "perf" v.[2]
    elif k = rkEndDep then aOutS "ENDDEP"
    elif k = rkIo then
        aOutS "IO"
        outKV "dec" v.[0]
        outKX "min" v.[1]
        outKX "max" v.[2]
        outKX "align" v.[3]
        outKX "len" v.[4]
    elif k = rkFixedIo then
        aOutS "FIXIO"
        outKX "addr" v.[0]
        outKX "len" v.[1]
    elif k = rkVendor then
        aOutS "VENDOR"
        outKV "len" v.[0]
    elif k = rkFixDma then
        aOutS "FIXDMA"
        outKV "req" v.[0]
        outKV "chan" v.[1]
        outKV "width" v.[2]
    else aOutS "END"

let outResMem (r: ARes) =
    let v = r.RV
    let k = r.RKind
    if k = rkMem24 || k = rkMem32 then
        aOutS (if k = rkMem24 then "MEM24" else "MEM32")
        outKV "wp" v.[0]
        outKX "min" v.[1]
        outKX "max" v.[2]
        outKX "align" v.[3]
        outKX "len" v.[4]
    elif k = rkFixMem32 then
        aOutS "FIXMEM32"
        outKV "wp" v.[0]
        outKX "addr" v.[1]
        outKX "len" v.[2]
    elif k = rkGenReg then
        aOutS "GENREG"
        outKV "space" v.[0]
        outKV "bw" v.[1]
        outKV "bo" v.[2]
        outKV "as" v.[3]
        outKX "addr" v.[4]
    elif k = rkXAddr64 then
        aOutS "XADDR64"
        outAddrCommon v
        outAddrVals v
        outKX "ts" v.[14]
    else
        aOutS (if k = rkAddr16 then "ADDR16" elif k = rkAddr32 then "ADDR32" else "ADDR64")
        outAddrCommon v
        outAddrVals v
        outSrc r

let outResSerial (r: ARes) =
    let v = r.RV
    aOutS "SERIAL"
    outKV "type" v.[0]
    outKV "rev" v.[1]
    outKV "pc" v.[2]
    outKV "slave" v.[3]
    outKV "share" v.[4]
    outKV "trev" v.[5]
    outKV "vlen" v.[6]
    outSrc r
    if v.[0] = 1L then
        outKV "mode" v.[7]
        outKX "addr" v.[8]
        outKV "speed" v.[9]
    elif v.[0] = 2L then
        outKV "wire" v.[7]
        outKV "dpol" v.[8]
        outKV "bits" v.[9]
        outKV "phase" v.[10]
        outKV "cpol" v.[11]
        outKV "sel" v.[12]
        outKV "speed" v.[13]
    elif v.[0] = 3L then
        outKV "endian" v.[7]
        outKV "bits" v.[8]
        outKV "stop" v.[9]
        outKV "flow" v.[10]
        outKV "parity" v.[11]
        outKX "lines" v.[12]
        outKV "rx" v.[13]
        outKV "tx" v.[14]
        outKV "baud" v.[15]

let outResOther (r: ARes) =
    let v = r.RV
    let k = r.RKind
    if k = rkXIrq then
        aOutS "XIRQ"
        outKV "pc" v.[0]
        outKV "trig" v.[1]
        outKV "pol" v.[2]
        outKV "share" v.[3]
        outKV "wake" v.[4]
        outSrc r
        aOutS " irqs="
        outList r.RList
    elif k = rkGpio then
        aOutS "GPIO"
        outKV "rev" v.[0]
        outKV "ct" v.[1]
        outKV "pc" v.[2]
        outKV "pincfg" v.[3]
        outKV "share" v.[4]
        outKV "wake" v.[5]
        outKV "iores" v.[6]
        outKV "trig" v.[7]
        outKV "pol" v.[8]
        outKV "drive" v.[9]
        outKV "deb" v.[10]
        outSrc r
        outKV "vlen" v.[11]
        aOutS " pins="
        outList r.RList
    elif k = rkSerial then outResSerial r
    else
        aOutS "UNK"
        outKV "type" (int64 k)

let outRes (n: int) (r: ARes) =
    aOutS "@RES "
    outPath n
    aOutC 0x20
    let k = r.RKind
    if k = rkIrq || k = rkDma || k = rkStartDep || k = rkEndDep || k = rkIo || k = rkFixedIo ||
       k = rkVendor || k = rkFixDma || k = rkEnd then outResSmall r
    elif k = rkMem24 || k = rkMem32 || k = rkFixMem32 || k = rkGenReg || k = rkAddr16 ||
         k = rkAddr32 || k = rkAddr64 || k = rkXAddr64 then outResMem r
    else outResOther r
    aOutC 10

let segHID = nsSegOf "_HID"
let segCID = nsSegOf "_CID"
let segUID = nsSegOf "_UID"
let segCRS = nsSegOf "_CRS"
let segPRT = nsSegOf "_PRT"
let private segCST = nsSegOf "_CST"
let private segPCT = nsSegOf "_PCT"
let private segPSS = nsSegOf "_PSS"
let private segPPC = nsSegOf "_PPC"

let outResList (n: int) (b: ABuf) =
    if b.BLen = 0 then
        // ACPICA converts an empty template to one zeroed (IRQ) resource
        aOutS "@RES "
        outPath n
        aOutS " IRQ len=0 trig=0 pol=0 share=0 wake=0 irqs="
        aOutC 10
    else
        match resDecode b with
        | Some rs ->
            let mutable i = 0
            while i < rs.Length do
                outRes n rs.[i]
                i <- i + 1
        | None ->
            aOutS "@RES "
            outPath n
            aOutS " BAD"
let outCrsValue (n: int) (o: AObj) =
    outValue o
    match o with
    | OBuf b ->
        aOutC 10
        outResList n b
    | _ -> ()
let dumpCrsFound (n: int) (o: AObj) (failed: bool) =
    aOutS "@CRS "
    outPath n
    aOutC 0x20
    if failed then aOutS "ERR" else outCrsValue n o
    aOutC 10
let dumpCrs (n: int) =
    let o = evalChild n segCRS
    let failed = aErr <> 0
    aErr <- 0
    if childFound then dumpCrsFound n o failed

let private dumpNamedValue (n: int) (seg: int) (label: string) (key: string) =
    if nsChild n seg >= 0 then
        let v = evalChild n seg
        // Evaluation and long package dumps get separate scheduling slices.
        aYield ()
        aOutS label
        outPath n
        outKey key v |> ignore
        aOutC 10
        aYield ()

let dumpDev (n: int) =
    aOutS "@DEV "
    outPath n
    aOutC 0x20
    outDec (int64 nsType.[n])
    evalKey n segSTA "sta" |> ignore
    evalKey n segHID "hid" |> ignore
    evalKey n segCID "cid" |> ignore
    evalKey n segUID "uid" |> ignore
    evalKey n segADR "adr" |> ignore
    aOutC 10
    dumpCrs n
    dumpNamedValue n segPRT "@PRT " "prt"
    // Both Processor objects and modern processor devices can carry these
    // names. Dump firmware values, not an inferred cpuidle/cpufreq policy.
    if nsType.[n] = tyProc || nsType.[n] = tyDevice then
        dumpNamedValue n segCST "@CST " "v"
        dumpNamedValue n segPCT "@PCT " "v"
        dumpNamedValue n segPSS "@PSS " "v"
        dumpNamedValue n segPPC "@PPC " "v"

let dumpDevs () =
    let mutable n = nsWalkNext 0 0
    while n >= 0 do
        let t = nsType.[n]
        if t = tyDevice || t = tyProc || t = tyThermal || t = tyPower then dumpDev n
        n <- nsWalkNext 0 n

let dumpSx () =
    let mutable i = 0
    while i < 4 do
        let nm = if i = 0 then "_S0_" elif i = 1 then "_S3_" elif i = 2 then "_S4_" else "_S5_"
        if nsChild 0 (nsSegOf nm) >= 0 then
            aOutS "@SX \\"
            aOutS nm
            evalKey 0 (nsSegOf nm) "v" |> ignore
            aOutC 10
        i <- i + 1

let dumpAll () =
    aOutS "@BEGIN\n"
    dumpNs ()
    dumpDevs ()
    dumpSx ()
    aOutS "@END\n"

// debug: "@EV <path> v=<value>" like the oracle's EVAL list
let evalPrint (s: string) =
    aOutS "@EV "
    aOutS s
    let n = resolveStrPath (abOfString s) 0
    aOutS " v="
    if n < 0 then aOutC 0x2D
    else
        aErr <- 0
        let v = evalNode n (Array.create 0 ONone)
        if aErr <> 0 then aOutS "ERR" else outValue v
        aErr <- 0
    aOutC 10
