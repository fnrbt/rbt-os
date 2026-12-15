[<AutoOpen>]
module AcpiAml

// AML interpreter core: direct execution over the table bytes (no parse
// tree). Every opcode handler is a small closure in a 256-entry table (plus
// one for 0x5B extended opcodes); handlers start with `pc` just past the
// opcode. Errors set aErr and unwind through the callers' checks.

// ---- interpreter state -------------------------------------------------
let mutable pc = 0L
let mutable curScope = 0
let mutable ctl = 0                 // 0 run, 1 return, 2 break, 3 continue
let mutable retVal = ONone
let mutable curLocals : AObj[] = Array.create 8 ONone
let mutable curArgs : AObj[] = Array.create 7 ONone
let mutable curCreated : int list = []
let mutable inMethod = false
let mutable callDepth = 0
let mutable amlTimerCount = 0L
let mutable loadMode = false
let maxCallDepth = 96
let maxLoop = 0xFFFF

// Notify queue (node, value); drained by the service loop
let notifyCap = 64
let notifyNode : int[] = Array.create 64 0
let notifyVal : int[] = Array.create 64 0
let mutable notifyHead = 0
let mutable notifyTail = 0
let mutable notifyDropped = 0
let queueNotify (n: int) (v: int) =
    if notifyTail - notifyHead >= notifyCap then notifyDropped <- notifyDropped + 1
    else
        notifyNode.[notifyTail % notifyCap] <- n
        notifyVal.[notifyTail % notifyCap] <- v
        notifyTail <- notifyTail + 1

// forward references (set at the end of this file)
let mutable fEval : unit -> AObj = fun () -> ONone
let mutable fExecList : int64 -> unit = fun (e: int64) -> ()
let mutable fInvoke : int -> AObj[] -> AObj = fun (n: int) (a: AObj[]) -> ONone

// ---- package length / names -------------------------------------------
// reads a PkgLength at pc; returns the absolute end address
let pkgEnd () : int64 =
    let start = pc
    let b0 = tb pc
    let n = (b0 >>> 6) &&& 3
    if n = 0 then
        pc <- pc + 1L
        start + int64 (b0 &&& 0x3F)
    else
        let mutable len = int64 (b0 &&& 0xF)
        let mutable i = 1
        while i <= n do
            len <- len ||| (int64 (tb (pc + int64 i)) <<< (4 + 8 * (i - 1)))
            i <- i + 1
        pc <- pc + 1L + int64 n
        start + len

let mutable pnPrefix = 0     // -1 root, k = number of '^'
let mutable pnCount = 0
let mutable pnSeg = 0L
let isLeadChar (c: int) = (c >= 0x41 && c <= 0x5A) || c = 0x5F
let isNameStart (c: int) = isLeadChar c || c = 0x5C || c = 0x5E || c = 0x2E || c = 0x2F

// parse a NameString at address a; returns the address after it
let parseNameAt (a: int64) : int64 =
    let mutable p = a
    pnPrefix <- 0
    if tb p = 0x5C then
        pnPrefix <- -1
        p <- p + 1L
    else
        while tb p = 0x5E do
            pnPrefix <- pnPrefix + 1
            p <- p + 1L
    let c = tb p
    if c = 0x00 then
        pnCount <- 0
        pnSeg <- p
        p + 1L
    elif c = 0x2E then
        pnCount <- 2
        pnSeg <- p + 1L
        p + 9L
    elif c = 0x2F then
        pnCount <- tb (p + 1L)
        pnSeg <- p + 2L
        p + 2L + 4L * int64 pnCount
    else
        pnCount <- 1
        pnSeg <- p
        p + 4L

// resolve the last parsed name; search = apply the single-segment upward search
let resolveParsed (scope: int) (search: bool) : int =
    let mutable s = if pnPrefix < 0 then 0 else scope
    let mutable k = pnPrefix
    while k > 0 && s >= 0 do
        if s = 0 then s <- -1 else s <- nsParent.[s]
        k <- k - 1
    if s < 0 then -1
    elif pnCount = 0 then s
    elif pnCount = 1 && pnPrefix = 0 && search then
        let seg = tbSeg pnSeg
        let mutable r = -1
        let mutable x = s
        while r < 0 && x >= 0 do
            r <- nsChild x seg
            if x = 0 then x <- -1 else x <- nsParent.[x]
        if r >= 0 then nsDeAlias r else -1
    else
        let mutable i = 0
        while s >= 0 && i < pnCount do
            let c = nsChild s (tbSeg (pnSeg + 4L * int64 i))
            s <- (if c >= 0 then nsDeAlias c else -1)
            i <- i + 1
        s

let resolveNameAt (a: int64) (scope: int) : int =
    parseNameAt a |> ignore
    resolveParsed scope true

// parent node for creating the last parsed name (-1 if the path is missing)
let createParent (scope: int) : int =
    let mutable s = if pnPrefix < 0 then 0 else scope
    let mutable k = pnPrefix
    while k > 0 && s >= 0 do
        if s = 0 then s <- -1 else s <- nsParent.[s]
        k <- k - 1
    let mutable i = 0
    while s >= 0 && i < pnCount - 1 do
        let c = nsChild s (tbSeg (pnSeg + 4L * int64 i))
        s <- (if c >= 0 then nsDeAlias c else -1)
        i <- i + 1
    s
let lastSeg () : int = if pnCount = 0 then 0 else tbSeg (pnSeg + 4L * int64 (pnCount - 1))

// ---- string helpers ---------------------------------------------------
let strOf (s: string) = OStr (abOfString s)
// resolve a path held in a String object (DerefOf("\\_SB.X"), LoadTable paths)
let resolveStrPath (b: ABuf) (scope: int) : int =
    let mutable s = scope
    let mutable i = 0
    let mutable ok = true
    if b.BLen > 0 && abGet b 0 = 0x5C then
        s <- 0
        i <- 1
    while i < b.BLen && abGet b i = 0x5E do
        if s = 0 then ok <- false else s <- nsParent.[s]
        i <- i + 1
    let mutable segs = 0
    let mutable first = true
    let mutable single = 0
    while ok && i < b.BLen && abGet b i <> 0 do
        let mutable seg = 0
        let mutable j = 0
        while j < 4 do
            let c = if i < b.BLen && abGet b i <> 0x2E && abGet b i <> 0 then abGet b i else 0x5F
            if i < b.BLen && abGet b i <> 0x2E && abGet b i <> 0 then i <- i + 1
            seg <- seg ||| (c <<< (8 * j))
            j <- j + 1
        if i < b.BLen && abGet b i = 0x2E then i <- i + 1
        segs <- segs + 1
        if segs = 1 then single <- seg
        let c = nsChild s seg
        if c < 0 then
            if segs = 1 && scope = s && (b.BLen = 0 || abGet b 0 <> 0x5C) then
                // single relative segment: upward search
                let mutable x = s
                let mutable r = -1
                while r < 0 && x >= 0 do
                    r <- nsChild x seg
                    if x = 0 then x <- -1 else x <- nsParent.[x]
                if r < 0 then ok <- false else s <- nsDeAlias r
            else ok <- false
        else s <- nsDeAlias c
    if ok then s else -1

// ---- conversions (ACPICA exconvrt.c / utstrtoul64.c) --------------------
let isSpace (c: int) = c = 0x20 || (c >= 0x09 && c <= 0x0D)
let hexVal (c: int) =
    if c >= 0x30 && c <= 0x39 then c - 0x30
    elif c >= 0x41 && c <= 0x46 then c - 0x41 + 10
    elif c >= 0x61 && c <= 0x66 then c - 0x61 + 10
    else -1
let strChar (b: ABuf) (i: int) = if i < b.BLen then abGet b i else 0

// AcpiUtInsertDigit with overflow against the integer width
let insertDigit (acc: int64) (bas: int) (d: int) : int64 * bool =
    let maxv = if rev2 then -1L else 0xFFFFFFFFL
    // acc * base + d must not exceed maxv (unsigned)
    let lim = udiv (maxv - int64 d) (int64 bas)
    if ult lim acc then (acc, false) else (acc * int64 bas + int64 d, true)

let strToInt (b: ABuf) (explicitConv: bool) : int64 =
    let mutable i = 0
    while isSpace (strChar b i) do i <- i + 1
    let mutable bas = if explicitConv then 10 else 16
    if strChar b i = 0x30 && (strChar b (i + 1) = 0x78 || strChar b (i + 1) = 0x58) then
        bas <- 16
        i <- i + 2
    while strChar b i = 0x30 do i <- i + 1
    let mutable acc = 0L
    let mutable go = true
    while go do
        let c = strChar b i
        let d = if bas = 16 then hexVal c else (if c >= 0x30 && c <= 0x39 then c - 0x30 else -1)
        if c = 0 || d < 0 then go <- false
        else
            let (v, ok) = insertDigit acc bas d
            if ok then
                acc <- v
                i <- i + 1
            else go <- false
    acc

let toIntConv (o: AObj) (explicitConv: bool) : int64 =
    match o with
    | OInt v -> v
    | OStr b -> trunc (strToInt b explicitConv)
    | OBuf b ->
        if b.BLen = 0 then
            aFail errLimit
            0L
        else
            let n = if b.BLen < intBytes () then b.BLen else intBytes ()
            trunc (bufReadLE b 0 n)
    | _ ->
        aFail errType
        0L
let toInt (o: AObj) = toIntConv o false

let bufOfIntW (v: int64) : ABuf = bufOfInt v (intBytes ())
let toBuf (o: AObj) : ABuf =
    match o with
    | OBuf b -> b
    | OInt v -> bufOfIntW v
    | OStr s ->
        let r = abNew (s.BLen + 1)
        let mutable i = 0
        while i < s.BLen do
            abSet r i (abGet s i)
            i <- i + 1
        r
    | _ ->
        aFail errType
        abNew 0

// growable byte builder for strings
type ABuild = { mutable SbBuf: ABuf; mutable SbLen: int }
let sbNew () = { SbBuf = abNew 32; SbLen = 0 }
let sbAdd (s: ABuild) (c: int) =
    if s.SbLen >= s.SbBuf.BLen then
        let nb = abResize s.SbBuf (s.SbBuf.BLen * 2 + 8)
        s.SbBuf <- nb
    abSet s.SbBuf s.SbLen c
    s.SbLen <- s.SbLen + 1
let sbDone (s: ABuild) : ABuf = abResize s.SbBuf s.SbLen
let sbHex (s: ABuild) (v: int64) (digits: int) (leading: bool) =
    let mutable started = leading
    let mutable i = digits - 1
    while i >= 0 do
        let d = int ((v >>> (4 * i)) &&& 0xFL)
        if d <> 0 || started || i = 0 then
            started <- true
            sbAdd s (hexDigit d)
        i <- i - 1
let sbDec (s: ABuild) (v: int64) =
    if v = 0L then sbAdd s 0x30
    else
        let digs : int[] = Array.create 24 0
        let mutable n = 0
        let mutable x = v
        while x <> 0L do
            digs.[n] <- int (umod x 10L)
            x <- udiv x 10L
            n <- n + 1
        while n > 0 do
            n <- n - 1
            sbAdd s (0x30 + digs.[n])

// mode 0 implicit hex, 1 explicit hex (ToHexString), 2 explicit decimal
let toStrConv (o: AObj) (mode: int) : ABuf =
    match o with
    | OStr b -> b
    | OInt v ->
        let s = sbNew ()
        if mode = 2 then sbDec s v
        elif mode = 1 then
            sbAdd s 0x30
            sbAdd s 0x78
            sbHex s v (2 * intBytes ()) false
        else sbHex s v (2 * intBytes ()) true
        sbDone s
    | OBuf b ->
        let s = sbNew ()
        let mutable i = 0
        while i < b.BLen do
            if i > 0 then sbAdd s (if mode = 0 then 0x20 else 0x2C)
            if mode = 2 then sbDec s (int64 (abGet b i))
            else
                sbAdd s 0x30
                sbAdd s 0x78
                sbHex s (int64 (abGet b i)) 2 true
            i <- i + 1
        sbDone s
    | _ ->
        aFail errType
        abNew 0

// ---- object copy / type -------------------------------------------------
let rec copyObj (o: AObj) : AObj =
    match o with
    | OStr b -> OStr (abCopy b)
    | OBuf b -> OBuf (abCopy b)
    | OPkg a ->
        let r = Array.create a.Length ONone
        let mutable i = 0
        while i < a.Length do
            r.[i] <- copyObj a.[i]
            i <- i + 1
        OPkg r
    | _ -> o

let typeOfObj (o: AObj) : int =
    match o with
    | ONone -> tyAny
    | OInt _ -> tyInt
    | OStr _ -> tyStr
    | OBuf _ -> tyBuf
    | OPkg _ -> tyPkg
    | OField _ -> tyField
    | OBufField _ -> tyBufField
    | OMethod _ -> tyMethod
    | OMutex _ -> tyMutex
    | OEvent _ -> tyEvent
    | ORegion _ -> tyRegion
    | OPower _ -> tyPower
    | OProc _ -> tyProc
    | ODdb _ -> tyDdb
    | ODebug -> tyDebug
    | _ -> tyAny

// ---- reading named objects / references ---------------------------------
let nodeValue (n: int) : AObj =
    let t = nsType.[n]
    if t = tyInt || t = tyStr || t = tyBuf || t = tyPkg then nsObj.[n]
    elif t = tyField || t = tyBufField then readField nsObj.[n]
    else ORefNode n

// element of an Index reference
let idxValue (c: AObj) (i: int) : AObj =
    match c with
    | OPkg a -> a.[i]
    | OBuf b -> OInt (int64 (abGet b i))
    | OStr b -> OInt (int64 (abGet b i))
    | _ ->
        aFail errType
        ONone

// resolve a package element that is still an unresolved name
let pkgElemResolve (o: AObj) : AObj =
    match o with
    | ONameRef (a, sc) ->
        let n = resolveNameAt a sc
        if n >= 0 then ORefNode n else ONone
    | _ -> o

// DerefOf semantics
let derefObj (o: AObj) : AObj =
    match o with
    | ORefNode n -> nodeValue n
    | ORefIdx (c, i) ->
        let e = idxValue c i
        (match e with
         | ONameRef _ -> (match pkgElemResolve e with ORefNode n -> nodeValue n | x -> x)
         | _ -> e)
    | ORefSlot (s, i, _) -> s.[i]
    | OStr b ->
        let n = resolveStrPath b curScope
        if n < 0 then
            aFail errNotFound
            ONone
        else nodeValue n
    | _ ->
        aFail errType
        ONone

// operand resolution for values that came back as references from Index()
let operand (o: AObj) : AObj =
    match o with
    | ORefIdx (c, i) ->
        (match c with
         | OPkg a ->
            let e = pkgElemResolve a.[i]
            (match e with
             | ONone ->
                aFail errUninit
                ONone
             | ORefNode n -> nodeValue n
             | _ -> e)
         | _ -> idxValue c i)
    | _ -> o

// ---- evaluation helpers -------------------------------------------------
let evalAny () : AObj = operand (fEval ())
let evalInt () : int64 =
    let o = evalAny ()
    if aErr <> 0 then 0L else toInt o
let evalByteConst () =
    let v = tb pc
    pc <- pc + 1L
    v

// ---- stores (ACPICA exstore.c) -------------------------------------------
let rec storeToNode (n: int) (src0: AObj) (implicitConv: bool) (isCopy: bool) =
    let t = nsType.[n]
    let src = operand src0
    if aErr <> 0 then ()
    elif not isCopy && (t = tyPkg && (match src with OPkg _ -> false | _ -> true)) then aFail errType
    elif not isCopy && (t = tyDevice || t = tyEvent || t = tyMutex || t = tyRegion || t = tyPower || t = tyProc || t = tyThermal) then
        aFail errType
    elif t = tyField || t = tyBufField then
        (match src with
         | OInt _ | OBuf _ | OStr _ -> writeField nsObj.[n] src
         | _ -> aFail errType)
    elif (t = tyInt || t = tyStr || t = tyBuf) && implicitConv && not isCopy then
        (match src with
         | OInt _ | OBuf _ | OStr _ ->
            if t = tyInt then nsObj.[n] <- OInt (toInt src)
            elif t = tyStr then nsObj.[n] <- OStr (abCopy (toStrConv src 0))
            else
                let sb = toBuf src
                (match nsObj.[n] with
                 | OBuf tgt ->
                    if aErr = 0 then
                        if tgt.BLen = 0 then
                            nsObj.[n] <- OBuf (abCopy sb)
                        else
                            let mutable i = 0
                            while i < tgt.BLen do
                                abSet tgt i (if i < sb.BLen then abGet sb i else 0)
                                i <- i + 1
                 | _ -> nsObj.[n] <- OBuf (abCopy sb))
         | _ -> aFail errType)
    else
        // direct store: replace the object (and the node's type)
        let c = copyObj src
        nsObj.[n] <- c
        nsType.[n] <- typeOfObj c

let storeIdx (c: AObj) (i: int) (v: AObj) =
    match c with
    | OPkg a -> a.[i] <- copyObj v
    | OBuf b | OStr b ->
        (match operand v with
         | OInt x -> abSet b i (int (x &&& 0xFFL))
         | OBuf s ->
            if s.BLen = 0 then aFail errLimit else abSet b i (abGet s 0)
         | OStr s -> abSet b i (if s.BLen = 0 then 0 else abGet s 0)
         | _ -> aFail errType)
    | _ -> aFail errType
let storeTo (target: AObj) (v: AObj) =
    if aErr <> 0 then ()
    else
        match target with
        | ONone -> ()
        | ODebug -> ()
        | ORefNode n -> storeToNode n v true false
        | ORefSlot (slots, i, kind) ->
            (match slots.[i] with
             | ORefNode n when kind = 1 -> storeToNode n v false false
             | ORefSlot (s2, j, _) when kind = 1 -> s2.[j] <- copyObj v
             | ORefIdx (c, j) when kind = 1 -> storeIdx c j v
             | _ -> slots.[i] <- copyObj v)
        | ORefIdx (c, i) -> storeIdx c i v
        | _ -> aFail errType

// ---- targets / supernames --------------------------------------------------
// parse a SuperName/Target and return it as a reference (ONone = null target)
let parseTargetX (invoke: bool) : AObj =
    let op = tb pc
    if op = 0x00 then
        pc <- pc + 1L
        ONone
    elif op >= 0x60 && op <= 0x67 then
        pc <- pc + 1L
        ORefSlot (curLocals, op - 0x60, 0)
    elif op >= 0x68 && op <= 0x6E then
        pc <- pc + 1L
        ORefSlot (curArgs, op - 0x68, 1)
    elif op = 0x5B && tb (pc + 1L) = 0x31 then
        pc <- pc + 2L
        ODebug
    elif isNameStart op then
        pc <- parseNameAt pc
        let n = resolveParsed curScope true
        if n < 0 then
            aFail errNotFound
            ONone
        elif invoke && nsType.[n] = tyMethod then
            // method invocation returning a reference
            let m = (match nsObj.[n] with OMethod m -> m | _ -> { MStart = 0L; MEnd = 0L; MFlags = 0; MNative = 0 })
            let argc = m.MFlags &&& 7
            let args = Array.create 7 ONone
            let mutable i = 0
            while i < argc && aErr = 0 do
                args.[i] <- fEval ()
                i <- i + 1
            if aErr <> 0 then ONone else fInvoke n args
        else ORefNode n
    elif op = 0x83 then
        // DerefOf as a target: the referenced location
        pc <- pc + 1L
        let r = fEval ()
        (match r with
         | ORefNode _ | ORefIdx _ | ORefSlot _ -> r
         | OStr b ->
            let n = resolveStrPath b curScope
            if n < 0 then
                aFail errNotFound
                ONone
            else ORefNode n
         | _ ->
            aFail errType
            ONone)
    else fEval ()   // RefOf / Index / method calls
let parseTarget () = parseTargetX true

// the current value behind a target reference (Increment/Decrement)
let targetValue (t: AObj) : AObj =
    match t with
    | ORefNode n -> nodeValue n
    | ORefSlot (s, i, k) ->
        (match s.[i] with
         | ORefNode n when k = 1 -> nodeValue n
         | x -> x)
    | ORefIdx (c, i) -> operand t
    | _ -> ONone

// ---- method invocation ---------------------------------------------------
let rec delCreated (l: int list) =
    match l with
    | x :: r ->
        if nsType.[x] <> tyDead then nsRemove x
        delCreated r
    | [] -> ()

let osiSupported (b: ABuf) : bool =
    abEqStr b "Windows 2000" || abEqStr b "Windows 2001" || abEqStr b "Windows 2001 SP1" ||
    abEqStr b "Windows 2001.1" || abEqStr b "Windows 2001 SP2" || abEqStr b "Windows 2001.1 SP1" ||
    abEqStr b "Windows 2006" || abEqStr b "Windows 2006.1" || abEqStr b "Windows 2006 SP1" ||
    abEqStr b "Windows 2006 SP2" || abEqStr b "Windows 2009" || abEqStr b "Windows 2012" ||
    abEqStr b "Windows 2013" || abEqStr b "Windows 2015" || abEqStr b "Windows 2016" ||
    abEqStr b "Windows 2017" || abEqStr b "Windows 2017.2" || abEqStr b "Windows 2018" ||
    abEqStr b "Windows 2018.2" || abEqStr b "Windows 2019" || abEqStr b "Windows 2020" ||
    abEqStr b "Windows 2021" || abEqStr b "Windows 2022" ||
    abEqStr b "Extended Address Space Descriptor"

let nativeCall (id: int) (args: AObj[]) : AObj =
    if id = 1 then
        (match args.[0] with
         | OStr b -> OInt (if osiSupported b then -1L else 0L)
         | _ ->
            aFail errType
            ONone)
    else ONone

let invokeMethod (n: int) (args: AObj[]) : AObj =
    match nsObj.[n] with
    | OMethod m ->
        if m.MNative <> 0 then nativeCall m.MNative args
        elif callDepth >= maxCallDepth then
            aFail errDepth
            ONone
        else
            let sPc = pc
            let sScope = curScope
            let sLocals = curLocals
            let sArgs = curArgs
            let sCreated = curCreated
            let sIn = inMethod
            let sLoad = loadMode
            curLocals <- Array.create 8 ONone
            curArgs <- args
            curCreated <- []
            curScope <- n
            inMethod <- true
            loadMode <- false
            callDepth <- callDepth + 1
            pc <- m.MStart
            ctl <- 0
            retVal <- ONone
            fExecList m.MEnd
            let result = if ctl = 1 then retVal else ONone
            // delete the named objects the method created
            delCreated curCreated
            callDepth <- callDepth - 1
            ctl <- 0
            retVal <- ONone
            pc <- sPc
            curScope <- sScope
            curLocals <- sLocals
            curArgs <- sArgs
            curCreated <- sCreated
            inMethod <- sIn
            loadMode <- sLoad
            result
    | _ ->
        aFail errType
        ONone

// a NameString in TermArg position: method call or named object value
let evalNameTerm () : AObj =
    pc <- parseNameAt pc
    let n = resolveParsed curScope true
    if n < 0 then
        aFail errNotFound
        ONone
    elif nsType.[n] = tyMethod then
        let argc = (match nsObj.[n] with OMethod m -> m.MFlags &&& 7 | _ -> 0)
        let args = Array.create 7 ONone
        let mutable i = 0
        while i < argc && aErr = 0 do
            args.[i] <- operand (fEval ())
            i <- i + 1
        if aErr <> 0 then ONone else invokeMethod n args
    else nodeValue n

// ---- creating named objects ----------------------------------------------
// creates the last parsed name under the right parent; -1 on failure
let createNode (ty: int) (o: AObj) : int =
    let p = createParent curScope
    if p < 0 then
        aFail errNotFound
        -1
    else
        let nm = lastSeg ()
        let ex = nsChild p nm
        if ex >= 0 then
            if loadMode then
                aErrCount <- aErrCount + 1   // duplicate at load: keep the first
                -2
            else
                aFail errExists
                -1
        else
            let n = nsAdd p nm ty o
            if inMethod then curCreated <- n :: curCreated
            n


// ---- term skipper (parse without executing), for load-time error recovery
// argument formats: n NameString, b/w/d/q fixed, s string, p PkgLength
// (skips the rest of the package), t TermArg, S SuperName (no invocation)
let mainSpec : string[] = Array.create 256 "?"
let extSpec : string[] = Array.create 256 "?"
let setSpecs (tab: string[]) (ops: int[]) (spec: string) =
    let mutable i = 0
    while i < ops.Length do
        tab.[ops.[i]] <- spec
        i <- i + 1
let initSpecs () =
    setSpecs mainSpec [| 0x00; 0x01; 0xFF; 0x9F; 0xA3; 0xA5; 0xCC |] ""
    setSpecs mainSpec [| 0x60; 0x61; 0x62; 0x63; 0x64; 0x65; 0x66; 0x67 |] ""
    setSpecs mainSpec [| 0x68; 0x69; 0x6A; 0x6B; 0x6C; 0x6D; 0x6E |] ""
    mainSpec.[0x06] <- "nn"
    mainSpec.[0x08] <- "nt"
    mainSpec.[0x0A] <- "b"
    mainSpec.[0x0B] <- "w"
    mainSpec.[0x0C] <- "d"
    mainSpec.[0x0D] <- "s"
    mainSpec.[0x0E] <- "q"
    setSpecs mainSpec [| 0x10; 0x11; 0x12; 0x13; 0x14; 0xA0; 0xA1; 0xA2 |] "p"
    mainSpec.[0x15] <- "nbb"
    mainSpec.[0x70] <- "tS"
    setSpecs mainSpec [| 0x71; 0x75; 0x76; 0x87; 0x8E |] "S"
    setSpecs mainSpec [| 0x72; 0x73; 0x74; 0x77; 0x79; 0x7A; 0x7B; 0x7C; 0x7D; 0x7E; 0x7F; 0x84; 0x85; 0x88 |] "ttS"
    mainSpec.[0x78] <- "ttSS"
    setSpecs mainSpec [| 0x80; 0x81; 0x82; 0x96; 0x97; 0x98; 0x99 |] "tS"
    mainSpec.[0x83] <- "t"
    mainSpec.[0x86] <- "St"
    mainSpec.[0x89] <- "tbtbtt"
    setSpecs mainSpec [| 0x8A; 0x8B; 0x8C; 0x8D; 0x8F |] "ttn"
    setSpecs mainSpec [| 0x90; 0x91; 0x93; 0x94; 0x95 |] "tt"
    mainSpec.[0x92] <- "t"
    mainSpec.[0x9C] <- "ttS"
    mainSpec.[0x9D] <- "tS"
    mainSpec.[0x9E] <- "tttS"
    mainSpec.[0xA4] <- "t"
    extSpec.[0x01] <- "nb"
    extSpec.[0x02] <- "n"
    extSpec.[0x12] <- "SS"
    extSpec.[0x13] <- "tttn"
    extSpec.[0x1F] <- "tttttt"
    extSpec.[0x20] <- "nS"
    setSpecs extSpec [| 0x21; 0x22 |] "t"
    extSpec.[0x23] <- "Sw"
    setSpecs extSpec [| 0x24; 0x26; 0x27; 0x2A |] "S"
    extSpec.[0x25] <- "St"
    setSpecs extSpec [| 0x28; 0x29 |] "tS"
    setSpecs extSpec [| 0x30; 0x31; 0x33 |] ""
    extSpec.[0x32] <- "bdt"
    extSpec.[0x80] <- "nbtt"
    setSpecs extSpec [| 0x81; 0x82; 0x83; 0x84; 0x85; 0x86; 0x87 |] "p"
    extSpec.[0x88] <- "nttt"

let rec skipTerm (invoke: bool) =
    let op = tb pc
    if isNameStart op then
        pc <- parseNameAt pc
        if invoke then
            let n = resolveParsed curScope true
            if n >= 0 && nsType.[n] = tyMethod then
                let argc = (match nsObj.[n] with OMethod m -> m.MFlags &&& 7 | _ -> 0)
                let mutable i = 0
                while i < argc do
                    skipTerm true
                    i <- i + 1
    else
        let spec =
            if op = 0x5B then
                pc <- pc + 2L
                extSpec.[tb (pc - 1L)]
            else
                pc <- pc + 1L
                mainSpec.[op]
        skipArgs spec 0
and skipArgs (spec: string) (k: int) =
    if k < spec.Length then
        let c = int spec.[k]
        if c = 0x6E then pc <- parseNameAt pc
        elif c = 0x62 then pc <- pc + 1L
        elif c = 0x77 then pc <- pc + 2L
        elif c = 0x64 then pc <- pc + 4L
        elif c = 0x71 then pc <- pc + 8L
        elif c = 0x73 then
            while tb pc <> 0 do pc <- pc + 1L
            pc <- pc + 1L
        elif c = 0x70 then pc <- pkgEnd ()
        elif c = 0x74 then skipTerm true
        elif c = 0x53 then skipTerm false
        if c <> 0x70 then skipArgs spec (k + 1)

// ---- execution blocks ------------------------------------------------------
let mutable blockEnd = 0L
let execList (e: int64) =
    let saved = blockEnd
    blockEnd <- e
    while pc < e && aErr = 0 && ctl = 0 do
        fEval () |> ignore
    blockEnd <- saved

// load-time statement loop: an error inside one top-level definition skips
// the rest of the enclosing block instead of aborting the whole table
let mutable loadErrors = 0
let mutable aDiag = 0
let mutable lastBadOp = 0
let execListLoad (e: int64) =
    let saved = blockEnd
    blockEnd <- e
    while pc < e && ctl = 0 do
        let start = pc
        fEval () |> ignore
        if aErr <> 0 then
            loadErrors <- loadErrors + 1
            if aDiag <> 0 then
                aOutS "~LOADERR pc="
                outHex pc
                aOutS " err="
                outDec (int64 aErr)
                aOutS " op="
                outHex (int64 lastBadOp)
                aOutS " scope="
                outPath curScope
                aOutC 10
            aErr <- 0
            // like ACPICA: skip only the failing term, then carry on
            pc <- start
            skipTerm true
            if pc <= start || pc > e then pc <- e
    blockEnd <- saved
    ctl <- 0
let execBody (e: int64) = if loadMode then execListLoad e else execList e

// ---- data objects ------------------------------------------------------------
let opZero () = OInt 0L
let opOne () = OInt 1L
let opOnes () = OInt (onesV ())
let opByte () =
    let v = tb pc
    pc <- pc + 1L
    OInt (int64 v)
let opWord () =
    let v = tb16 pc
    pc <- pc + 2L
    OInt (int64 v)
let opDWord () =
    let v = tb32 pc
    pc <- pc + 4L
    OInt (trunc v)
let opQWord () =
    let v = tb64 pc
    pc <- pc + 8L
    OInt (trunc v)
let opString () =
    let s = pc
    while tb pc <> 0 do pc <- pc + 1L
    let n = int (pc - s)
    pc <- pc + 1L
    OStr (abFromTable s n)
let opBuffer () =
    let e = pkgEnd ()
    let size = evalInt ()
    if aErr <> 0 then ONone
    else
        let initLen = int (e - pc)
        let n = if int size > initLen then int size else initLen
        let b = abNew n
        let mutable i = 0
        while i < initLen do
            abSet b i (tb (pc + int64 i))
            i <- i + 1
        pc <- e
        OBuf b
// ACPICA AcpiDsResolvePackageElement: named elements become the named
// object's value, or stay references for objects without a value
let resolveElem (o: AObj) : AObj =
    match o with
    | ONameRef (a, sc) ->
        let n = resolveNameAt a sc
        if n < 0 then ONone
        else
            let t = nsType.[n]
            if t = tyDevice || t = tyThermal || t = tyMethod || t = tyMutex || t = tyPower ||
               t = tyProc || t = tyEvent || t = tyRegion || t = tyAny || t = tyScope then ORefNode n
            else
                let v = nodeValue n
                if aErr <> 0 then
                    aErr <- 0
                    ONone
                else v
    | _ -> o
let rec resolvePkg (a: AObj[]) =
    let mutable i = 0
    while i < a.Length do
        (match a.[i] with
         | ONameRef _ -> a.[i] <- resolveElem a.[i]
         | OPkg b -> resolvePkg b
         | _ -> ())
        i <- i + 1
let pkgElements (e: int64) (count: int) : AObj =
    let arr = Array.create count ONone
    let mutable i = 0
    while pc < e && aErr = 0 do
        let c = tb pc
        let v =
            if isNameStart c then
                let a = pc
                pc <- parseNameAt pc
                ONameRef (a, curScope)
            else fEval ()
        if i < count then arr.[i] <- v
        i <- i + 1
    pc <- e
    if not loadMode then resolvePkg arr
    OPkg arr
let opPackage () =
    let e = pkgEnd ()
    let count = tb pc
    pc <- pc + 1L
    pkgElements e count
let opVarPackage () =
    let e = pkgEnd ()
    let count = evalInt ()
    if aErr <> 0 then ONone else pkgElements e (int count)
let opLocal (i: int) () =
    let v = curLocals.[i]
    (match v with
     | ONone -> aFail errUninit
     | _ -> ())
    v
let opArg (i: int) () =
    let v = curArgs.[i]
    (match v with
     | ONone -> aFail errUninit
     | _ -> ())
    v
let opDebug () = ODebug
let opRevision () = OInt 0x20260930L
let opTimer () =
    amlTimerCount <- amlTimerCount + 1L
    OInt amlTimerCount

// ---- namespace modifiers / named objects ------------------------------------
let opName () =
    let a = pc
    pc <- parseNameAt pc
    let v = fEval ()
    if aErr = 0 then
        parseNameAt a |> ignore
        createNode (typeOfObj v) v |> ignore
    ONone
let opAlias () =
    pc <- parseNameAt pc
    let target = resolveParsed curScope true
    pc <- parseNameAt pc
    if target < 0 then aFail errNotFound
    else createNode tyAlias (OAlias target) |> ignore
    ONone
let opExternal () =
    pc <- parseNameAt pc
    pc <- pc + 2L
    ONone
let opScope () =
    let e = pkgEnd ()
    pc <- parseNameAt pc
    let n = resolveParsed curScope true
    if n < 0 then
        aFail errNotFound
        pc <- e
    else
        let s = curScope
        curScope <- n
        execBody e
        curScope <- s
        pc <- e
    ONone
let opMethod () =
    let e = pkgEnd ()
    pc <- parseNameAt pc
    let flags = tb pc
    pc <- pc + 1L
    createNode tyMethod (OMethod { MStart = pc; MEnd = e; MFlags = flags; MNative = 0 }) |> ignore
    pc <- e
    ONone
// Device / ThermalZone / Processor / PowerResource body: enter scope n
let enterBody (n: int) (e: int64) =
    if n >= 0 then
        let s = curScope
        curScope <- n
        execBody e
        curScope <- s
    pc <- e
let existingForBody () : int =
    // a duplicate definition at load time: reuse the existing node's scope
    let p = createParent curScope
    if p < 0 then -1 else nsChild p (lastSeg ())
let opDevice () =
    let e = pkgEnd ()
    pc <- parseNameAt pc
    let n = createNode tyDevice ONone
    enterBody (if n = -2 then existingForBody () else n) e
    ONone
let opThermal () =
    let e = pkgEnd ()
    pc <- parseNameAt pc
    let n = createNode tyThermal ONone
    enterBody (if n = -2 then existingForBody () else n) e
    ONone
let opProcessor () =
    let e = pkgEnd ()
    pc <- parseNameAt pc
    let id = tb pc
    let pblk = tb32 (pc + 1L)
    let plen = tb (pc + 5L)
    pc <- pc + 6L
    let n = createNode tyProc (OProc (id, pblk, plen))
    enterBody (if n = -2 then existingForBody () else n) e
    ONone
let opPowerRes () =
    let e = pkgEnd ()
    pc <- parseNameAt pc
    let lvl = tb pc
    let ord = tb16 (pc + 1L)
    pc <- pc + 3L
    let n = createNode tyPower (OPower (lvl, ord))
    enterBody (if n = -2 then existingForBody () else n) e
    ONone
let opMutex () =
    pc <- parseNameAt pc
    let f = tb pc
    pc <- pc + 1L
    createNode tyMutex (OMutex { MxSync = f &&& 0xF; MxOwner = 0; MxDepth = 0 }) |> ignore
    ONone
let opEvent () =
    pc <- parseNameAt pc
    createNode tyEvent (OEvent (Array.create 1 0)) |> ignore
    ONone
let opOpRegion () =
    let a = pc
    pc <- parseNameAt pc
    let space = tb pc
    pc <- pc + 1L
    let off = evalInt ()
    let len = evalInt ()
    if aErr = 0 then
        parseNameAt a |> ignore
        let r = { RSpace = space; RAddr = off; RLen = len; RArgPc = 0L; RNode = 0; RRegDone = 0; RPci = -1L }
        let n = createNode tyRegion (ORegion r)
        if n >= 0 then r.RNode <- n
    ONone

// DataRegion: a SystemMemory-like region over an ACPI table in memory
let findTable (sig_: ABuf) (oem: ABuf) (oemTab: ABuf) : int64 =
    let mutable found = 0L
    let mutable i = 0
    while i < aTableCount () && found = 0L do
        let t = aTableAddr i
        let mutable ok = true
        let mutable j = 0
        while j < 4 do
            if strChar sig_ j <> tb (t + int64 j) then ok <- false
            j <- j + 1
        j <- 0
        while j < 6 && j < oem.BLen do
            if strChar oem j <> tb (t + 10L + int64 j) then ok <- false
            j <- j + 1
        j <- 0
        while j < 8 && j < oemTab.BLen do
            if strChar oemTab j <> tb (t + 16L + int64 j) then ok <- false
            j <- j + 1
        if ok then found <- t
        i <- i + 1
    found
let opDataRegion () =
    let a = pc
    pc <- parseNameAt pc
    let s1 = toStrConv (evalAny ()) 0
    let s2 = toStrConv (evalAny ()) 0
    let s3 = toStrConv (evalAny ()) 0
    if aErr = 0 then
        let t = findTable s1 s2 s3
        if t = 0L then aFail errNotFound
        else
            parseNameAt a |> ignore
            let r = { RSpace = 0x7E; RAddr = t; RLen = tb32 (t + 4L); RArgPc = 0L; RNode = 0; RRegDone = 0; RPci = -1L }
            createNode tyRegion (ORegion r) |> ignore
    ONone

// ---- fields -------------------------------------------------------------------
let pkgLenValue () : int64 =
    let s = pc
    let e = pkgEnd ()
    e - s
let parseFieldList (e: int64) (kind: int) (regNode: int) (dataNode: int) (bankVal: int64) (flags0: int) =
    let mutable bitPos = 0L
    let mutable flags = flags0
    let mutable attrib = 0
    let mutable accLen = 0
    let mutable connPc = 0L
    let mutable pin = 0
    while pc < e && aErr = 0 do
        let c = tb pc
        if c = 0x00 then
            pc <- pc + 1L
            bitPos <- bitPos + pkgLenValue ()
        elif c = 0x01 then
            flags <- (flags &&& ~~~0xF) ||| (tb (pc + 1L) &&& 0xF)
            attrib <- tb (pc + 2L)
            pc <- pc + 3L
        elif c = 0x03 then
            flags <- (flags &&& ~~~0xF) ||| (tb (pc + 1L) &&& 0xF)
            attrib <- tb (pc + 2L)
            accLen <- tb (pc + 3L)
            pc <- pc + 4L
        elif c = 0x02 then
            pc <- pc + 1L
            connPc <- pc
            pin <- 0
            if tb pc = 0x11 then
                pc <- pc + 1L
                let be = pkgEnd ()
                pc <- be
            else pc <- parseNameAt pc
        else
            let seg = tbSeg pc
            pc <- pc + 4L
            let len = pkgLenValue ()
            let f = { FKind = kind; FRegion = regNode; FData = dataNode; FBankVal = bankVal; FBankPc = 0L
                      FBankScope = curScope; FBitOff = bitPos; FBitLen = len; FFlags = flags
                      FAttrib = attrib; FAccLen = accLen; FConnPc = connPc; FConnScope = curScope
                      FPin = pin }
            pin <- pin + 1
            let ex = nsChild curScope seg
            if ex >= 0 then
                if loadMode then aErrCount <- aErrCount + 1 else aFail errExists
            else
                let n = nsAdd curScope seg tyField (OField f)
                if inMethod then curCreated <- n :: curCreated
            bitPos <- bitPos + len
    pc <- e

let opField () =
    let e = pkgEnd ()
    pc <- parseNameAt pc
    let reg = resolveParsed curScope true
    let flags = tb pc
    pc <- pc + 1L
    if reg < 0 || nsType.[reg] <> tyRegion then
        aFail errNotFound
        pc <- e
    else parseFieldList e 0 reg 0 0L flags
    ONone
let opIndexField () =
    let e = pkgEnd ()
    pc <- parseNameAt pc
    let idx = resolveParsed curScope true
    pc <- parseNameAt pc
    let dat = resolveParsed curScope true
    let flags = tb pc
    pc <- pc + 1L
    if idx < 0 || dat < 0 then
        aFail errNotFound
        pc <- e
    else parseFieldList e 2 idx dat 0L flags
    ONone
let opBankField () =
    let e = pkgEnd ()
    pc <- parseNameAt pc
    let reg = resolveParsed curScope true
    pc <- parseNameAt pc
    let bank = resolveParsed curScope true
    let bv = evalInt ()
    let flags = tb pc
    pc <- pc + 1L
    if reg < 0 || bank < 0 || aErr <> 0 then
        if aErr = 0 then aFail errNotFound
        pc <- e
    else parseFieldList e 1 reg bank bv flags
    ONone

// CreateBit/Byte/Word/DWord/QWordField and CreateField
let createBufField (kind: int) () =
    let src = evalAny ()
    let idx = evalInt ()
    let bits = if kind = 5 then evalInt () else 0L
    if aErr <> 0 then ONone
    else
        let b =
            match src with
            | OBuf b -> b
            | OInt _ | OStr _ -> toBuf src
            | _ ->
                aFail errType
                abNew 0
        pc <- parseNameAt pc
        if aErr <> 0 then ONone
        else
            let (bitOff, bitLen, acc) =
                if kind = 0 then (idx, 1L, 1)
                elif kind = 1 then (idx * 8L, 8L, 1)
                elif kind = 2 then (idx * 8L, 16L, 2)
                elif kind = 3 then (idx * 8L, 32L, 4)
                elif kind = 4 then (idx * 8L, 64L, 8)
                else (idx, bits, 1)
            if kind = 5 && bits = 0L then aFail errBad
            elif bitOff + bitLen > 8L * int64 b.BLen then
                if loadMode then
                    // ACPICA creates the node at load and only fails when the
                    // (deferred) field is evaluated: keep an invalid field
                    aErrCount <- aErrCount + 1
                    let bf = { BfBuf = b; BfBitOff = 0L; BfBitLen = -1L; BfAcc = 1; BfCreate = false }
                    createNode tyBufField (OBufField bf) |> ignore
                else aFail errLimit
            else
                let bf = { BfBuf = b; BfBitOff = bitOff; BfBitLen = bitLen; BfAcc = acc; BfCreate = (kind = 5) }
                createNode tyBufField (OBufField bf) |> ignore
            ONone

// ---- control flow ----------------------------------------------------------------
let opIf () =
    let e = pkgEnd ()
    let p = evalInt ()
    if aErr = 0 then
        if p <> 0L then
            execList e
            if ctl = 0 && aErr = 0 then
                pc <- e
                if pc < blockEnd && tb pc = 0xA1 then
                    pc <- pc + 1L
                    let e2 = pkgEnd ()
                    pc <- e2
        else
            pc <- e
            if pc < blockEnd && tb pc = 0xA1 then
                pc <- pc + 1L
                let e2 = pkgEnd ()
                execList e2
                if ctl = 0 && aErr = 0 then pc <- e2
    ONone
let opElse () =
    // stray Else (its If was skipped by an error path): skip it
    let e = pkgEnd ()
    pc <- e
    ONone
let opWhile () =
    let e = pkgEnd ()
    let predPc = pc
    let mutable go = true
    let mutable iter = 0
    while go do
        pc <- predPc
        let p = evalInt ()
        if aErr <> 0 then go <- false
        elif p = 0L then
            go <- false
            pc <- e
        else
            execList e
            if aErr <> 0 then go <- false
            elif ctl = 2 then
                ctl <- 0
                go <- false
                pc <- e
            elif ctl = 1 then go <- false
            else
                ctl <- 0
                iter <- iter + 1
                if iter > maxLoop then
                    aFail errLoop
                    go <- false
    ONone
let opReturn () =
    let v = fEval ()
    if aErr = 0 then
        retVal <- v
        ctl <- 1
    ONone
let opBreak () =
    ctl <- 2
    ONone
let opContinue () =
    ctl <- 3
    ONone
let opNoop () = ONone

// ---- integer operators ------------------------------------------------------------
let finish (t: AObj) (r: AObj) : AObj =
    storeTo t r
    if aErr <> 0 then ONone else r
let binOp (f: int64 -> int64 -> int64) () =
    let a = evalInt ()
    let b = if aErr = 0 then evalInt () else 0L
    let t = if aErr = 0 then parseTarget () else ONone
    if aErr <> 0 then ONone else finish t (OInt (trunc (f a b)))
let opAdd () = binOp (fun a b -> a + b) ()
let opSub () = binOp (fun a b -> a - b) ()
let opMul () = binOp (fun a b -> a * b) ()
let opAnd () = binOp (fun a b -> a &&& b) ()
let opOr () = binOp (fun a b -> a ||| b) ()
let opXor () = binOp (fun a b -> a ^^^ b) ()
let opNand () = binOp (fun a b -> ~~~(a &&& b)) ()
let opNor () = binOp (fun a b -> ~~~(a ||| b)) ()
let opShl () = binOp (fun a b -> shlU a b) ()
let opShr () = binOp (fun a b -> if ult b 64L then shrU a b else 0L) ()
let opMod () =
    let a = evalInt ()
    let b = if aErr = 0 then evalInt () else 0L
    let t = if aErr = 0 then parseTarget () else ONone
    if aErr <> 0 then ONone
    elif b = 0L then
        aFail errDivZero
        ONone
    else finish t (OInt (trunc (umod a b)))
let opDivide () =
    let a = evalInt ()
    let b = if aErr = 0 then evalInt () else 0L
    let tr = if aErr = 0 then parseTarget () else ONone
    let tq = if aErr = 0 then parseTarget () else ONone
    if aErr <> 0 then ONone
    elif b = 0L then
        aFail errDivZero
        ONone
    else
        let q = udiv a b
        storeTo tr (OInt (trunc (a - q * b)))
        finish tq (OInt (trunc q))
let unOp (f: int64 -> int64) () =
    let a = evalInt ()
    let t = if aErr = 0 then parseTarget () else ONone
    if aErr <> 0 then ONone else finish t (OInt (trunc (f a)))
let findLeft (v: int64) : int64 =
    let mutable r = 0L
    let mutable i = 63
    while r = 0L && i >= 0 do
        if ((v >>> i) &&& 1L) <> 0L then r <- int64 (i + 1)
        i <- i - 1
    r
let findRight (v: int64) : int64 =
    let mutable r = 0L
    let mutable i = 0
    while r = 0L && i < 64 do
        if ((v >>> i) &&& 1L) <> 0L then r <- int64 (i + 1)
        i <- i + 1
    r
let fromBcd (v: int64) : int64 =
    let mutable r = 0L
    let mutable m = 1L
    let mutable x = v
    let mutable i = 0
    while i < 16 do
        r <- r + (x &&& 0xFL) * m
        m <- m * 10L
        x <- shrU x 4L
        i <- i + 1
    r
let toBcd (v: int64) : int64 =
    let mutable r = 0L
    let mutable x = v
    let mutable i = 0
    while i < 16 && x <> 0L do
        r <- r ||| ((umod x 10L) <<< (4 * i))
        x <- udiv x 10L
        i <- i + 1
    r
let opNot () = unOp (fun a -> ~~~a) ()
let opFindLeft () = unOp findLeft ()
let opFindRight () = unOp findRight ()
let opFromBcd () = unOp fromBcd ()
let opToBcd () = unOp toBcd ()
let incDec (d: int64) () =
    let t = parseTarget ()
    if aErr <> 0 then ONone
    else
        let v = toInt (targetValue t)
        if aErr <> 0 then ONone else finish t (OInt (trunc (v + d)))
let opInc () = incDec 1L ()
let opDec () = incDec (-1L) ()

// ---- logical operators -------------------------------------------------------------
let boolObj (b: bool) = OInt (if b then onesV () else 0L)
// returns compare result: -1/0/1 plus equality; kind 0 eq, 1 gt, 2 lt
let bytesCmp (a: ABuf) (b: ABuf) (kind: int) : bool =
    let n = if a.BLen < b.BLen then a.BLen else b.BLen
    let mutable c = 0
    let mutable i = 0
    while c = 0 && i < n do
        c <- abGet a i - abGet b i
        i <- i + 1
    if kind = 0 then c = 0 && a.BLen = b.BLen
    elif kind = 1 then c > 0 || (c = 0 && a.BLen > b.BLen)
    else c < 0 || (c = 0 && a.BLen < b.BLen)
let logicalCmp (a: AObj) (b: AObj) (kind: int) : bool =
    match a with
    | OInt x ->
        let y = toInt b
        if kind = 0 then x = y elif kind = 1 then ult y x else ult x y
    | OStr s -> bytesCmp s (toStrConv b 0) kind
    | OBuf s -> bytesCmp s (toBuf b) kind
    | _ ->
        aFail errType
        false
let cmpOp (kind: int) () =
    let a = evalAny ()
    let b = if aErr = 0 then evalAny () else ONone
    if aErr <> 0 then ONone
    else
        let r = logicalCmp a b kind
        if aErr <> 0 then ONone else boolObj r
let opLEqual () = cmpOp 0 ()
let opLGreater () = cmpOp 1 ()
let opLLess () = cmpOp 2 ()
let opLNot () =
    let a = evalInt ()
    if aErr <> 0 then ONone else boolObj (a = 0L)
let opLAnd () =
    let a = evalInt ()
    let b = if aErr = 0 then evalInt () else 0L
    if aErr <> 0 then ONone else boolObj (a <> 0L && b <> 0L)
let opLOr () =
    let a = evalInt ()
    let b = if aErr = 0 then evalInt () else 0L
    if aErr <> 0 then ONone else boolObj (a <> 0L || b <> 0L)

// ---- buffers / strings ---------------------------------------------------------------
let concatBufs (a: ABuf) (b: ABuf) : ABuf =
    let r = abNew (a.BLen + b.BLen)
    let mutable i = 0
    while i < a.BLen do
        abSet r i (abGet a i)
        i <- i + 1
    let mutable j = 0
    while j < b.BLen do
        abSet r (a.BLen + j) (abGet b j)
        j <- j + 1
    r
let typeNameStr (o: AObj) : ABuf =
    let t = typeOfObj o
    let nm =
        if t = tyPkg then "[Package Object]"
        elif t = tyField then "[Field Object]"
        elif t = tyBufField then "[Buffer Field Object]"
        elif t = tyMethod then "[Control Method Object]"
        elif t = tyMutex then "[Mutex Object]"
        elif t = tyEvent then "[Event Object]"
        elif t = tyRegion then "[Operation Region Object]"
        elif t = tyDebug then "[Debug Object]"
        else "[Reference Object]"
    abOfString nm
let opConcat () =
    let a0 = evalAny ()
    let b0 = if aErr = 0 then evalAny () else ONone
    let t = if aErr = 0 then parseTarget () else ONone
    if aErr <> 0 then ONone
    else
        let a = (match a0 with OInt _ | OStr _ | OBuf _ -> a0 | _ -> OStr (typeNameStr a0))
        let b = (match b0 with OInt _ | OStr _ | OBuf _ -> b0 | _ -> OStr (typeNameStr b0))
        let r =
            match a with
            | OInt x -> OBuf (concatBufs (bufOfIntW x) (bufOfIntW (toInt b)))
            | OBuf x -> OBuf (concatBufs x (toBuf b))
            | OStr x -> OStr (concatBufs x (toStrConv b 0))
            | _ -> ONone
        if aErr <> 0 then ONone else finish t r
// resource template end: offset of the EndTag (0x79), or length if none
let resEndOffset (b: ABuf) : int =
    let mutable i = 0
    let mutable r = -1
    while r < 0 && i < b.BLen do
        let h = abGet b i
        if h = 0x79 then r <- i
        elif (h &&& 0x80) <> 0 then
            let l = abGet b (i + 1) ||| (abGet b (i + 2) <<< 8)
            i <- i + 3 + l
        else i <- i + 1 + (h &&& 7)
    if r < 0 then b.BLen else r
let opConcatRes () =
    let a = evalAny ()
    let b = if aErr = 0 then evalAny () else ONone
    let t = if aErr = 0 then parseTarget () else ONone
    if aErr <> 0 then ONone
    else
        let ba = toBuf a
        let bb = toBuf b
        let la = resEndOffset ba
        let lb = resEndOffset bb
        let r = abNew (la + lb + 2)
        let mutable i = 0
        while i < la do
            abSet r i (abGet ba i)
            i <- i + 1
        i <- 0
        while i < lb do
            abSet r (la + i) (abGet bb i)
            i <- i + 1
        abSet r (la + lb) 0x79
        abSet r (la + lb + 1) 0
        finish t (OBuf r)
let opToBuffer () =
    let a = evalAny ()
    let t = if aErr = 0 then parseTarget () else ONone
    if aErr <> 0 then ONone
    else
        let r = (match a with OBuf _ -> a | _ -> OBuf (toBuf a))
        if aErr <> 0 then ONone else finish t r
let opToDecStr () =
    let a = evalAny ()
    let t = if aErr = 0 then parseTarget () else ONone
    if aErr <> 0 then ONone
    else
        let r = (match a with OStr _ -> a | _ -> OStr (toStrConv a 2))
        if aErr <> 0 then ONone else finish t r
let opToHexStr () =
    let a = evalAny ()
    let t = if aErr = 0 then parseTarget () else ONone
    if aErr <> 0 then ONone
    else
        let r = (match a with OStr _ -> a | _ -> OStr (toStrConv a 1))
        if aErr <> 0 then ONone else finish t r
let opToInteger () =
    let a = evalAny ()
    let t = if aErr = 0 then parseTarget () else ONone
    if aErr <> 0 then ONone
    else
        let r = OInt (toIntConv a true)
        if aErr <> 0 then ONone else finish t r
let opToString () =
    let a = evalAny ()
    let len = if aErr = 0 then evalInt () else 0L
    let t = if aErr = 0 then parseTarget () else ONone
    if aErr <> 0 then ONone
    else
        let b = toBuf a
        let mutable n = 0
        while n < b.BLen && abGet b n <> 0 && (len = onesV () || len < 0L || int64 n < len) do n <- n + 1
        if aErr <> 0 then ONone else finish t (OStr (abResize b n))
let opMid () =
    let a = evalAny ()
    let idx = if aErr = 0 then evalInt () else 0L
    let len = if aErr = 0 then evalInt () else 0L
    let t = if aErr = 0 then parseTarget () else ONone
    if aErr <> 0 then ONone
    else
        let (src, isStr) =
            match a with
            | OStr b -> (b, true)
            | OBuf b -> (b, false)
            | _ -> (toBuf a, false)
        let total = int64 src.BLen
        let start = if ult idx total then idx else total
        let avail = total - start
        let n = if ult len avail then len else avail
        let r = abNew (int n)
        let mutable i = 0
        while i < int n do
            abSet r i (abGet src (int start + i))
            i <- i + 1
        if aErr <> 0 then ONone else finish t (if isStr then OStr r else OBuf r)

// ---- references -------------------------------------------------------------------------
let opStore () =
    let v = fEval ()
    let t = if aErr = 0 then parseTarget () else ONone
    if aErr <> 0 then ONone
    else
        storeTo t v
        v
let opCopyObject () =
    let v = evalAny ()
    let t = if aErr = 0 then parseTarget () else ONone
    if aErr <> 0 then ONone
    else
        (match t with
         | ORefNode n -> storeToNode n v false true
         | ORefSlot (s, i, _) -> s.[i] <- copyObj v
         | _ -> storeTo t v)
        v
let opRefOf () =
    let t = parseTargetX false
    if aErr <> 0 then ONone
    else
        match t with
        | ORefNode _ | ORefSlot _ | ORefIdx _ -> t
        | _ ->
            aFail errType
            ONone
let opCondRefOf () =
    let op = tb pc
    let mutable found = ONone
    if isNameStart op then
        pc <- parseNameAt pc
        let n = resolveParsed curScope true
        if n >= 0 then found <- ORefNode n
    else
        let r = parseTargetX false
        (match r with
         | ORefSlot (s, i, _) -> (match s.[i] with ONone -> () | _ -> found <- r)
         | ORefNode _ | ORefIdx _ -> found <- r
         | _ -> ())
    let t = if aErr = 0 then parseTarget () else ONone
    if aErr <> 0 then ONone
    else
        match found with
        | ONone -> OInt 0L
        | _ ->
            storeTo t found
            OInt (onesV ())
let opDerefOf () =
    let o = fEval ()
    if aErr <> 0 then ONone else derefObj o
let opIndex () =
    let src = fEval ()
    let idx = if aErr = 0 then evalInt () else 0L
    let t = if aErr = 0 then parseTarget () else ONone
    if aErr <> 0 then ONone
    else
        let c = (match src with ORefNode n -> nodeValue n | ORefSlot (s, i, _) -> s.[i] | _ -> src)
        let ok =
            match c with
            | OPkg a -> ult idx (int64 a.Length)
            | OBuf b | OStr b -> ult idx (int64 b.BLen)
            | _ -> false
        if not ok then
            (match c with
             | OPkg _ | OBuf _ | OStr _ -> aFail errLimit
             | _ -> aFail errType)
            ONone
        else finish t (ORefIdx (c, int idx))
// object behind a SuperName for SizeOf / ObjectType (no method invocation)
let superObj (t: AObj) : AObj =
    match t with
    | ORefNode n -> nsObj.[n]
    | ORefSlot (s, i, _) ->
        (match s.[i] with
         | ORefNode n -> nsObj.[n]
         | ORefIdx (c, j) -> idxValue c j
         | x -> x)
    | ORefIdx (c, i) -> idxValue c i
    | _ -> t
let opSizeOf () =
    let t = parseTargetX false
    if aErr <> 0 then ONone
    else
        let o = (match t with ORefNode n -> nodeValue n | _ -> superObj t)
        match o with
        | OStr b -> OInt (int64 b.BLen)
        | OBuf b -> OInt (int64 b.BLen)
        | OPkg a -> OInt (int64 a.Length)
        | _ ->
            aFail errType
            ONone
let opObjectType () =
    let t = parseTargetX false
    if aErr <> 0 then ONone
    else
        match t with
        | ORefNode n ->
            let ty = nsType.[n]
            OInt (int64 (if ty = tyScope then 0 else ty))
        | ORefSlot (s, i, _) ->
            (match s.[i] with
             | ORefNode n -> OInt (int64 nsType.[n])
             | ORefIdx (c, j) -> (match c with OPkg a -> OInt (int64 (typeOfObj a.[j])) | _ -> OInt (int64 tyBufField))
             | x -> OInt (int64 (typeOfObj x)))
        | ORefIdx (c, j) -> (match c with OPkg a -> OInt (int64 (typeOfObj a.[j])) | _ -> OInt (int64 tyBufField))
        | ODebug -> OInt (int64 tyDebug)
        | _ -> OInt (int64 (typeOfObj t))
let matchOne (op: int) (e: AObj) (m: AObj) : bool =
    if op = 0 then true
    else
        let saved = aErr
        let r =
            if op = 1 then logicalCmp e m 0
            elif op = 2 then not (logicalCmp e m 1)
            elif op = 3 then logicalCmp e m 2
            elif op = 4 then not (logicalCmp e m 2)
            else logicalCmp e m 1
        if aErr <> 0 && saved = 0 then
            aErr <- 0
            false
        else r
let opMatch () =
    let p = evalAny ()
    let op1 = evalByteConst ()
    let m1 = if aErr = 0 then evalAny () else ONone
    let op2 = evalByteConst ()
    let m2 = if aErr = 0 then evalAny () else ONone
    let start = if aErr = 0 then evalInt () else 0L
    if aErr <> 0 then ONone
    else
        match p with
        | OPkg a ->
            if not (ult start (int64 a.Length)) then
                aFail errLimit
                ONone
            else
                let mutable r = onesV ()
                let mutable i = int start
                while r = onesV () && i < a.Length do
                    let e = a.[i]
                    (match e with
                     | OInt _ | OStr _ | OBuf _ ->
                        if matchOne op1 e m1 && matchOne op2 e m2 then r <- int64 i
                     | _ -> ())
                    i <- i + 1
                OInt r
        | _ ->
            aFail errType
            ONone

// ---- synchronisation / misc ------------------------------------------------------
let opNotify () =
    let t = parseTargetX false
    let v = if aErr = 0 then evalInt () else 0L
    if aErr = 0 then
        match t with
        | ORefNode n -> queueNotify n (int v)
        | ORefSlot (s, i, _) -> (match s.[i] with ORefNode n -> queueNotify n (int v) | _ -> aFail errType)
        | _ -> aFail errType
    ONone
let mutexOf (t: AObj) : AMutex option =
    let n = (match t with ORefNode n -> n | ORefSlot (s, i, _) -> (match s.[i] with ORefNode n -> n | _ -> -1) | _ -> -1)
    if n < 0 then None
    else match nsObj.[n] with OMutex m -> Some m | _ -> None
let opAcquire () =
    let t = parseTargetX false
    let tmo = tb16 pc
    pc <- pc + 2L
    if aErr <> 0 then ONone
    else
        match mutexOf t with
        | Some m ->
            m.MxDepth <- m.MxDepth + 1
            OInt 0L
        | None ->
            aFail errType
            ONone
let opRelease () =
    let t = parseTargetX false
    if aErr = 0 then
        match mutexOf t with
        | Some m ->
            if m.MxDepth <= 0 then aFail errMutex else m.MxDepth <- m.MxDepth - 1
        | None -> aFail errType
    ONone
let eventOf (t: AObj) : int[] option =
    let n = (match t with ORefNode n -> n | ORefSlot (s, i, _) -> (match s.[i] with ORefNode n -> n | _ -> -1) | _ -> -1)
    if n < 0 then None
    else match nsObj.[n] with OEvent c -> Some c | _ -> None
let opSignal () =
    let t = parseTargetX false
    if aErr = 0 then
        match eventOf t with
        | Some c -> c.[0] <- c.[0] + 1
        | None -> aFail errType
    ONone
let opReset () =
    let t = parseTargetX false
    if aErr = 0 then
        match eventOf t with
        | Some c -> c.[0] <- 0
        | None -> aFail errType
    ONone
let opWait () =
    let t = parseTargetX false
    let tmo = if aErr = 0 then evalInt () else 0L
    if aErr <> 0 then ONone
    else
        match eventOf t with
        | Some c ->
            if c.[0] > 0 then
                c.[0] <- c.[0] - 1
                OInt 0L
            else OInt (onesV ())
        | None ->
            aFail errType
            ONone
let opSleep () =
    let v = evalInt ()
    if aErr = 0 then aSleep v
    ONone
let opStall () =
    let v = evalInt ()
    if aErr = 0 then aStall v
    ONone
let opFatal () =
    pc <- pc + 5L
    let a = evalInt ()
    if aErr = 0 then aFail errFatal
    ONone
let opBreakPoint () = ONone

// ---- table loading ---------------------------------------------------------------
let mutable tablesLoaded = 0
let loadTableAt (t: int64) =
    let len = tb32 (t + 4L)
    let sPc = pc
    let sScope = curScope
    let sLoad = loadMode
    let sIn = inMethod
    pc <- t + 36L
    curScope <- 0
    loadMode <- true
    inMethod <- false
    ctl <- 0
    execListLoad (t + len)
    pc <- sPc
    curScope <- sScope
    loadMode <- sLoad
    inMethod <- sIn
    tablesLoaded <- tablesLoaded + 1
let opLoadTable () =
    let s1 = toStrConv (evalAny ()) 0
    let s2 = if aErr = 0 then toStrConv (evalAny ()) 0 else abNew 0
    let s3 = if aErr = 0 then toStrConv (evalAny ()) 0 else abNew 0
    let rp = if aErr = 0 then evalAny () else ONone
    let pp = if aErr = 0 then evalAny () else ONone
    let pd = if aErr = 0 then evalAny () else ONone
    if aErr <> 0 then ONone
    else
        // tables handed over at boot are all loaded already (as in ACPICA,
        // where LoadTable of an XSDT table fails with AE_ALREADY_EXISTS)
        let t = findTable s1 s2 s3
        if t = 0L then OInt 0L
        else
            aFail errExists
            ONone
let opLoad () =
    let src = parseTargetX false
    let t = if aErr = 0 then parseTarget () else ONone
    if aErr = 0 then aFail errBad   // dynamic Load from a region: phase 2
    ONone
let opUnload () =
    let t = parseTarget ()
    ONone

// ---- dispatch ------------------------------------------------------------------------
let badOp () =
    aFail errBad
    ONone
let mainTab : (unit -> AObj)[] = Array.create 256 badOp
let extTab : (unit -> AObj)[] = Array.create 256 badOp
let evalTermArg () : AObj =
    if aErr <> 0 then ONone
    else
        let op = tb pc
        if aTrace <> 0 then
            aOutS "~T "
            outHex pc
            aOutC 0x20
            outHex (int64 op)
            aOutC 0x20
            outDec (int64 callDepth)
            aOutC 10
        if isNameStart op then evalNameTerm ()
        elif op = 0x5B then
            let op2 = tb (pc + 1L)
            pc <- pc + 2L
            lastBadOp <- 0x5B00 ||| op2
            extTab.[op2] ()
        else
            pc <- pc + 1L
            lastBadOp <- op
            mainTab.[op] ()

let setLocalOp (k: int) = mainTab.[0x60 + k] <- opLocal k
let setArgOp (k: int) = mainTab.[0x68 + k] <- opArg k
let initDispatch () =
    initSpecs ()
    mainTab.[0x00] <- opZero
    mainTab.[0x01] <- opOne
    mainTab.[0xFF] <- opOnes
    mainTab.[0x06] <- opAlias
    mainTab.[0x08] <- opName
    mainTab.[0x0A] <- opByte
    mainTab.[0x0B] <- opWord
    mainTab.[0x0C] <- opDWord
    mainTab.[0x0D] <- opString
    mainTab.[0x0E] <- opQWord
    mainTab.[0x10] <- opScope
    mainTab.[0x11] <- opBuffer
    mainTab.[0x12] <- opPackage
    mainTab.[0x13] <- opVarPackage
    mainTab.[0x14] <- opMethod
    mainTab.[0x15] <- opExternal
    // (fsc: a partial application of a *mutable* loop variable captures the
    // variable, not its value, so install these through a helper parameter)
    let mutable i = 0
    while i < 8 do
        setLocalOp i
        i <- i + 1
    i <- 0
    while i < 7 do
        setArgOp i
        i <- i + 1
    mainTab.[0x70] <- opStore
    mainTab.[0x71] <- opRefOf
    mainTab.[0x72] <- opAdd
    mainTab.[0x73] <- opConcat
    mainTab.[0x74] <- opSub
    mainTab.[0x75] <- opInc
    mainTab.[0x76] <- opDec
    mainTab.[0x77] <- opMul
    mainTab.[0x78] <- opDivide
    mainTab.[0x79] <- opShl
    mainTab.[0x7A] <- opShr
    mainTab.[0x7B] <- opAnd
    mainTab.[0x7C] <- opNand
    mainTab.[0x7D] <- opOr
    mainTab.[0x7E] <- opNor
    mainTab.[0x7F] <- opXor
    mainTab.[0x80] <- opNot
    mainTab.[0x81] <- opFindLeft
    mainTab.[0x82] <- opFindRight
    mainTab.[0x83] <- opDerefOf
    mainTab.[0x84] <- opConcatRes
    mainTab.[0x85] <- opMod
    mainTab.[0x86] <- opNotify
    mainTab.[0x87] <- opSizeOf
    mainTab.[0x88] <- opIndex
    mainTab.[0x89] <- opMatch
    mainTab.[0x8A] <- createBufField 3
    mainTab.[0x8B] <- createBufField 2
    mainTab.[0x8C] <- createBufField 1
    mainTab.[0x8D] <- createBufField 0
    mainTab.[0x8E] <- opObjectType
    mainTab.[0x8F] <- createBufField 4
    mainTab.[0x90] <- opLAnd
    mainTab.[0x91] <- opLOr
    mainTab.[0x92] <- opLNot
    mainTab.[0x93] <- opLEqual
    mainTab.[0x94] <- opLGreater
    mainTab.[0x95] <- opLLess
    mainTab.[0x96] <- opToBuffer
    mainTab.[0x97] <- opToDecStr
    mainTab.[0x98] <- opToHexStr
    mainTab.[0x99] <- opToInteger
    mainTab.[0x9C] <- opToString
    mainTab.[0x9D] <- opCopyObject
    mainTab.[0x9E] <- opMid
    mainTab.[0x9F] <- opContinue
    mainTab.[0xA0] <- opIf
    mainTab.[0xA1] <- opElse
    mainTab.[0xA2] <- opWhile
    mainTab.[0xA3] <- opNoop
    mainTab.[0xA4] <- opReturn
    mainTab.[0xA5] <- opBreak
    mainTab.[0xCC] <- opBreakPoint
    extTab.[0x01] <- opMutex
    extTab.[0x02] <- opEvent
    extTab.[0x12] <- opCondRefOf
    extTab.[0x13] <- createBufField 5
    extTab.[0x1F] <- opLoadTable
    extTab.[0x20] <- opLoad
    extTab.[0x21] <- opStall
    extTab.[0x22] <- opSleep
    extTab.[0x23] <- opAcquire
    extTab.[0x24] <- opSignal
    extTab.[0x25] <- opWait
    extTab.[0x26] <- opReset
    extTab.[0x27] <- opRelease
    extTab.[0x28] <- opFromBcd
    extTab.[0x29] <- opToBcd
    extTab.[0x2A] <- opUnload
    extTab.[0x30] <- opRevision
    extTab.[0x31] <- opDebug
    extTab.[0x32] <- opFatal
    extTab.[0x33] <- opTimer
    extTab.[0x80] <- opOpRegion
    extTab.[0x81] <- opField
    extTab.[0x82] <- opDevice
    extTab.[0x83] <- opProcessor
    extTab.[0x84] <- opPowerRes
    extTab.[0x85] <- opThermal
    extTab.[0x86] <- opIndexField
    extTab.[0x87] <- opBankField
    extTab.[0x88] <- opDataRegion
    fEval <- evalTermArg
    fExecList <- execList
    fInvoke <- invokeMethod

// ---- namespace bootstrap -----------------------------------------------------------
let nsInit () =
    nsCount <- 0
    nsAdd 0 0x5C5C5C5C tyDevice ONone |> ignore     // root
    nsParent.[0] <- 0
    nsAdd 0 (nsSegOf "_GPE") tyScope ONone |> ignore
    nsAdd 0 (nsSegOf "_PR_") tyScope ONone |> ignore
    nsAdd 0 (nsSegOf "_SB_") tyDevice ONone |> ignore
    nsAdd 0 (nsSegOf "_SI_") tyScope ONone |> ignore
    nsAdd 0 (nsSegOf "_TZ_") tyDevice ONone |> ignore
    nsAdd 0 (nsSegOf "_REV") tyInt (OInt 2L) |> ignore
    nsAdd 0 (nsSegOf "_OS_") tyStr (strOf "Microsoft Windows NT") |> ignore
    nsAdd 0 (nsSegOf "_GL_") tyMutex (OMutex { MxSync = 0; MxOwner = 0; MxDepth = 0 }) |> ignore
    nsAdd 0 (nsSegOf "_OSI") tyMethod (OMethod { MStart = 0L; MEnd = 0L; MFlags = 1; MNative = 1 }) |> ignore

// evaluate a method/object by node with arguments (external entry point)
let evalNode (n: int) (args: AObj[]) : AObj =
    aErr <- 0
    ctl <- 0
    if n < 0 then ONone
    elif nsType.[n] = tyMethod then
        let a = Array.create 7 ONone
        let mutable i = 0
        while i < args.Length && i < 7 do
            a.[i] <- args.[i]
            i <- i + 1
        invokeMethod n a
    else nodeValue n

// child by 4-char name, -1 if none
let childNamed (n: int) (s: string) : int =
    let c = nsChild n (nsSegOf s)
    if c >= 0 then nsDeAlias c else -1
