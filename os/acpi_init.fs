[<AutoOpen>]
module AcpiInit

// Namespace bring-up in ACPICA's order: load DSDT then SSDTs, finish
// package/object init, \_INI, \_SB._INI, _REG for the installed address
// spaces, then the _STA/_INI device walk.

let segINI = nsSegOf "_INI"
let segSTA = nsSegOf "_STA"
let segREG = nsSegOf "_REG"
let segSB = nsSegOf "_SB_"
let segADR = nsSegOf "_ADR"
let segBBN = nsSegOf "_BBN"
let segSEG = nsSegOf "_SEG"
let flagHasIni = 1

let isDevLike (t: int) = t = tyDevice || t = tyProc || t = tyThermal

// evaluate the direct child `seg` of node n (no upward search).
// returns ONone with found=false if absent; aErr set on failure
let mutable childFound = false
let evalChild (n: int) (seg: int) : AObj =
    let c0 = nsChild n seg
    let c = if c0 >= 0 then nsDeAlias c0 else -1
    if c < 0 then
        aErr <- 0
        childFound <- false
        ONone
    else
        let r = evalNode c (Array.create 0 ONone)
        childFound <- true      // set after: the evaluation may nest evalChild
        if aErr <> 0 then ONone else r

// ---- PCI address of a PCI_Config region (OS) ------------------------------
let pciIdOf (regNode: int) : int64 =
    match nsObj.[regNode] with
    | ORegion r ->
        if r.RPci >= 0L then r.RPci
        else
            let saved = aErr
            let mutable dev = nsParent.[regNode]
            let mutable adr = -1L
            let mutable bus = 0L
            let mutable seg = 0L
            let mutable x = dev
            // nearest device with _ADR gives dev/fn; the root bridge above it gives bus/segment
            while x > 0 do
                if nsType.[x] = tyDevice then
                    let a = evalChild x segADR
                    if childFound && aErr = 0 && adr < 0L then
                        (match a with OInt v -> adr <- v | _ -> ())
                    let b = evalChild x segBBN
                    if childFound && aErr = 0 then (match b with OInt v -> bus <- v | _ -> ())
                    let s = evalChild x segSEG
                    if childFound && aErr = 0 then (match s with OInt v -> seg <- v | _ -> ())
                x <- nsParent.[x]
            aErr <- saved
            let a = if adr < 0L then 0L else adr
            let id = (seg <<< 32) ||| ((bus &&& 0xFFL) <<< 16) ||| (((a >>> 16) &&& 0x1FL) <<< 8) ||| (a &&& 7L)
            r.RPci <- id
            id
    | _ -> -1L

// ---- object init (AcpiNsInitializeObjects): deferred package elements --------
let initObjects () =
    let mutable n = nsWalkNext 0 0
    while n >= 0 do
        (match nsObj.[n] with
         | OPkg a -> resolvePkg a
         | _ -> ())
        n <- nsWalkNext 0 n

// ---- _REG ----------------------------------------------------------------------
let runRegFor (regNode: int) (space: int) : bool =
    match nsObj.[regNode] with
    | ORegion r ->
        if r.RRegDone <> 0 then true
        else
            let p = nsParent.[regNode]
            let m0 = nsChild p segREG
            if m0 < 0 then true
            else
                r.RRegDone <- 1
                let m = nsDeAlias m0
                let args = Array.create 2 ONone
                args.[0] <- OInt (int64 space)
                args.[1] <- OInt 1L
                evalNode m args |> ignore
                let ok = aErr = 0
                aErr <- 0
                ok
    | _ -> true
// (ACPICA AcpiEvExecuteOrphanRegMethod only looks at the root's children)
let hasRegionOf (space: int) : bool =
    let mutable n = nsFirst.[0]
    let mutable found = false
    while n >= 0 && not found do
        (match nsObj.[n] with
         | ORegion r -> if r.RSpace = space then found <- true
         | _ -> ())
        n <- nsNext.[n]
    found
// address spaces with an installed handler (bit per space id); the OS clears
// EmbeddedControl until the EC driver is up, then calls runRegs 3 itself
let mutable regMask = 0x30F
let runRegs (space: int) =
    if space <> 0 && space <> 1 && space <> 0x7E && ((regMask >>> space) &&& 1) <> 0 then
        let mutable n = nsWalkNext 0 0
        let mutable go = true
        while n >= 0 && go do
            (match nsObj.[n] with
             | ORegion r -> if nsType.[n] = tyRegion && r.RSpace = space then go <- runRegFor n space
             | _ -> ())
            n <- nsWalkNext 0 n
        if space = 3 || space = 8 then
            let m = nsChild 0 segREG
            if m >= 0 && not (hasRegionOf space) then
                let args = Array.create 2 ONone
                args.[0] <- OInt (int64 space)
                args.[1] <- OInt 1L
                evalNode (nsDeAlias m) args |> ignore
                aErr <- 0

// ---- device walk ---------------------------------------------------------------
let markIni () =
    let mutable n = nsWalkNext 0 0
    while n >= 0 do
        if nsName.[n] = segINI && nsType.[n] <> tyDead then
            let p = nsParent.[n]
            if isDevLike nsType.[p] then
                let mutable x = p
                let mutable go = true
                while go do
                    nsFlags.[x] <- nsFlags.[x] ||| flagHasIni
                    if x = 0 then go <- false else x <- nsParent.[x]
        n <- nsWalkNext 0 n

// _STA: -1 failure, 0xFFFFFFFF absent
let staOf (n: int) : int64 =
    let v = evalChild n segSTA
    if not childFound then 0xFFFFFFFFL
    elif aErr <> 0 then
        aErr <- 0
        -1L
    else
        match v with
        | OInt x -> x
        | _ -> -1L

let initDevices () =
    let mutable n = nsWalkNext 0 0
    while n >= 0 do
        if isDevLike nsType.[n] then
            if (nsFlags.[n] &&& flagHasIni) = 0 then n <- nsWalkSkip 0 n
            else
                let sta = staOf n
                if sta = -1L then n <- nsWalkNext 0 n
                elif (sta &&& 1L) = 0L then
                    if (sta &&& 8L) <> 0L then n <- nsWalkNext 0 n else n <- nsWalkSkip 0 n
                else
                    if not (nsName.[n] = segSB && nsParent.[n] = 0) then
                        evalChild n segINI |> ignore
                        aErr <- 0
                    n <- nsWalkNext 0 n
        else n <- nsWalkNext 0 n

// ---- whole bring-up -----------------------------------------------------------------
let mutable dsdtAddr = 0L
let acpiBringUp () =
    initDispatch ()
    fRegionArgs <- (fun (n: int) -> ())
    fPciId <- pciIdOf
    nsInit ()
    let mutable i = 0
    while i < aTableCount () do
        let t = aTableAddr i
        if tbSeg t = nsSegOf "DSDT" then dsdtAddr <- t
        i <- i + 1
    if dsdtAddr <> 0L then
        rev2 <- tb (dsdtAddr + 8L) >= 2
        loadTableAt dsdtAddr
    i <- 0
    while i < aTableCount () do
        let t = aTableAddr i
        if tbSeg t = nsSegOf "SSDT" then loadTableAt t
        i <- i + 1
    aErr <- 0
    initObjects ()
    markIni ()
    evalChild 0 segINI |> ignore
    aErr <- 0
    let sb = nsChild 0 segSB
    if sb >= 0 then
        evalChild sb segINI |> ignore
        aErr <- 0
    runRegs 0
    runRegs 1
    runRegs 2
    runRegs 3
    runRegs 8
    runRegs 9
    initDevices ()
    aErr <- 0
