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

// ACPI thermal zones. Keep only scalars across evaluations: a _TMP read
// can call the EC and suspend the interpreter. Coalesce AML notifications
// until the GPE/_Qxx handler has returned and released its resources.
type ThermalZone =
    { Node: int
      Trips: int64[]
      mutable Offset: int64
      mutable Temperature: int64
      mutable Crossed: int
      mutable PollMs: int64
      mutable DueMs: int64
      mutable Check: bool
      mutable Refresh: bool }

let thermalZone node =
    { Node = node; Trips = Array.create 13 -1L; Offset = 2732L; Temperature = -1L
      Crossed = 0; PollMs = 0L; DueMs = 0L; Check = true; Refresh = true }

let thermalNotify (z: ThermalZone) event =
    if event = 0x80 then z.Check <- true
    elif event = 0x81 || event = 0x82 then z.Refresh <- true

let private thermalValue n seg =
    let obj = evalChild n seg
    aErr <- 0
    match obj with
    | OInt t -> t
    | _ -> -1L

// Linux drivers/acpi/{thermal,thermal_lib}.c: reject bogus thresholds,
// and use _CRT's half-degree rounding to distinguish 273.1 from 273.2 K.
let private thermalRefresh (z: ThermalZone) =
    let poll = thermalValue z.Node (nsSegOf "_TZP")
    z.PollMs <- if poll > 0L && poll < 0xFFFFFFFFL then poll * 100L else 0L
    for i = 0 to 12 do
        let seg =
            if i = 0 then nsSegOf "_CRT"
            elif i = 1 then nsSegOf "_HOT"
            elif i = 2 then nsSegOf "_PSV"
            else nsSegOf "_AC0" + ((i - 3) <<< 24)
        let t = thermalValue z.Node seg
        z.Trips.[i] <- if t > 2732L && t <= 4480L then t else -1L
    z.Offset <- if z.Trips.[0] % 5L = 1L then 2731L else 2732L

let thermalDue (z: ThermalZone) (nowMs: int64) =
    z.Check || z.Refresh || (z.PollMs > 0L && nowMs >= z.DueMs)

// True only for an observable change, including loss/recovery of the
// temperature reading. A failed poll must not falsely clear a hot trip.
let thermalSample (z: ThermalZone) (nowMs: int64) =
    if not (thermalDue z nowMs) then false
    else
        if z.Refresh then thermalRefresh z
        let value = thermalValue z.Node (nsSegOf "_TMP")
        let t = if value >= 2180L && value <= 4480L then value else -1L
        let changed = z.Refresh || t <> z.Temperature
        if t >= 0L then
            z.Crossed <- 0
            for i = 0 to 12 do
                let threshold = z.Trips.[i]
                if threshold >= 0L && t >= threshold then z.Crossed <- z.Crossed ||| (1 <<< i)
        z.Temperature <- t
        z.DueMs <- nowMs + z.PollMs
        z.Refresh <- false
        z.Check <- false
        changed
