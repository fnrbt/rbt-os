[<AutoOpen>]
module AcpiObj

// ACPI AML interpreter (track P): objects, byte buffers and the namespace.
//
// Written in the fsc subset so the same source runs in the OS (an acpi
// process with its own GC heap), on the host under fsc's JIT mode and under
// .NET (differential testing against ACPICA). Rules followed throughout:
// int64 for every AML value and address, int only for small counts/indexes,
// no .NET library calls beyond Array.create/zeroCreate/Length, while loops,
// small functions.
//
// Platform hooks (acpi_plat*.fs, defined before this file):
//   aOutS (s: string), aOutC (c: int), tb (addr: int64) : int  (table byte)
//   aRegRead/aRegWrite, aStall, aSleep, aTimer, aTableCount, aTableAddr

// ---- byte buffers: 8 bytes packed per int64 word ------------------------
type ABuf = { mutable BLen: int; mutable BW: int64[] }

let abNew (n: int) : ABuf = { BLen = n; BW = Array.create ((n >>> 3) + 1) 0L }
let abGet (b: ABuf) (i: int) : int =
    int ((b.BW.[i >>> 3] >>> ((i &&& 7) * 8)) &&& 0xFFL)
let abSet (b: ABuf) (i: int) (v: int) =
    let sh = (i &&& 7) * 8
    let w = b.BW.[i >>> 3]
    b.BW.[i >>> 3] <- (w &&& ~~~(0xFFL <<< sh)) ||| ((int64 v &&& 0xFFL) <<< sh)
let abCopy (b: ABuf) : ABuf =
    let r = abNew b.BLen
    let mutable i = 0
    while i < b.BW.Length do
        r.BW.[i] <- b.BW.[i]
        i <- i + 1
    r
// new buffer of n bytes holding the first min(n, src.BLen) bytes of src
let abResize (src: ABuf) (n: int) : ABuf =
    let r = abNew n
    let m = if src.BLen < n then src.BLen else n
    let mutable i = 0
    while i < m do
        abSet r i (abGet src i)
        i <- i + 1
    r
let abOfString (s: string) : ABuf =
    let b = abNew s.Length
    let mutable i = 0
    while i < s.Length do
        abSet b i (int s.[i])
        i <- i + 1
    b
let abEqStr (b: ABuf) (s: string) : bool =
    if b.BLen <> s.Length then false
    else
        let mutable ok = true
        let mutable i = 0
        while ok && i < s.Length do
            if abGet b i <> int s.[i] then ok <- false
            i <- i + 1
        ok
let abFromTable (addr: int64) (n: int) : ABuf =
    let b = abNew n
    let mutable i = 0
    while i < n do
        abSet b i (tb (addr + int64 i))
        i <- i + 1
    b

// ---- objects -------------------------------------------------------------
type AMethod = { MStart: int64; MEnd: int64; MFlags: int; MNative: int }
type ARegion =
    { RSpace: int; mutable RAddr: int64; mutable RLen: int64
      mutable RArgPc: int64      // deferred offset/length TermArgs (0 = evaluated)
      mutable RNode: int; mutable RRegDone: int
      mutable RPci: int64 }      // PCI_Config: seg<<32|bus<<16|dev<<8|fn, -1 = not resolved yet
type AField =
    { FKind: int                // 0 region field, 1 bank field, 2 index field
      FRegion: int              // region node (index field: index register node)
      FData: int                // bank: bank register node; index: data register node
      mutable FBankVal: int64
      mutable FBankPc: int64    // deferred BankValue TermArg (0 = evaluated)
      FBankScope: int
      FBitOff: int64; FBitLen: int64
      FFlags: int               // AccessType | LockRule<<4 | UpdateRule<<5
      FAttrib: int; FAccLen: int
      FConnPc: int64; FConnScope: int
      FPin: int }               // GPIO: field index since the last Connection()
type AMutex = { MxSync: int; mutable MxOwner: int; mutable MxDepth: int }
type ABufField = { BfBuf: ABuf; BfBitOff: int64; BfBitLen: int64; BfAcc: int; BfCreate: bool }

type AObj =
    | ONone
    | OInt of int64
    | OStr of ABuf
    | OBuf of ABuf
    | OPkg of AObj[]
    | ORefNode of int                 // RefOf(name) / resolved name in package
    | ORefIdx of AObj * int           // Index(): container (OBuf/OStr/OPkg), element
    | ORefSlot of AObj[] * int * int  // Local/Arg slot (slots, index, 0 local/1 arg)
    | ONameRef of int64 * int         // unresolved name in package: table addr, scope
    | ODebug
    | OMethod of AMethod
    | ORegion of ARegion
    | OField of AField
    | OBufField of ABufField
    | OMutex of AMutex
    | OEvent of int[]
    | OProc of int * int64 * int
    | OPower of int * int
    | OAlias of int
    | ODdb of int

// ACPI object types (ObjectType opcode values) plus internal ones
let tyAny = 0
let tyInt = 1
let tyStr = 2
let tyBuf = 3
let tyPkg = 4
let tyField = 5
let tyDevice = 6
let tyEvent = 7
let tyMethod = 8
let tyMutex = 9
let tyRegion = 10
let tyPower = 11
let tyProc = 12
let tyThermal = 13
let tyBufField = 14
let tyDdb = 15
let tyDebug = 16
let tyAlias = 21
let tyScope = 27
let tyDead = -1

// ---- error / status ------------------------------------------------------
// aErr <> 0 aborts the current method (all evaluation helpers check it)
let mutable aErr = 0
let errNotFound = 1
let errType = 2
let errLimit = 3
let errExists = 4
let errNoRet = 5
let errLoop = 6
let errBad = 7
let errDepth = 8
let errRegion = 9
let errDivZero = 10
let errUninit = 11
let errMutex = 12
let errFatal = 13
let mutable aErrCount = 0
let mutable aTrace = 0
let aFail (code: int) =
    if aErr = 0 then
        aErr <- code
        aErrCount <- aErrCount + 1

// ---- output helpers ----------------------------------------------------
let hexDigit (d: int) = if d < 10 then 48 + d else 55 + d
let outHex (v: int64) =
    // unsigned hex, no leading zeros
    let mutable started = false
    let mutable sh = 60
    while sh >= 0 do
        let d = int ((v >>> sh) &&& 0xFL)
        if d <> 0 || started || sh = 0 then
            started <- true
            aOutC (hexDigit d)
        sh <- sh - 4
let outHex2 (v: int) =
    aOutC (hexDigit ((v >>> 4) &&& 0xF))
    aOutC (hexDigit (v &&& 0xF))
let outDec (v: int64) =
    // unsigned decimal of non-negative values (counts)
    if v = 0L then aOutC 48
    else
        let digs : int[] = Array.create 24 0
        let mutable n = 0
        let mutable x = v
        while x > 0L do
            digs.[n] <- int (x % 10L)
            x <- x / 10L
            n <- n + 1
        while n > 0 do
            n <- n - 1
            aOutC (48 + digs.[n])
let outBufBytes (b: ABuf) =
    let mutable i = 0
    while i < b.BLen do
        aOutC (abGet b i)
        i <- i + 1

// ---- integer helpers (unsigned semantics on int64) ----------------------
let mutable rev2 = true      // DSDT revision >= 2: 64-bit integers
let signBit = 1L <<< 63
let ult (a: int64) (b: int64) = (a ^^^ signBit) < (b ^^^ signBit)
let shrU (a: int64) (n: int64) =
    if n <= 0L then a
    elif n >= 64L then 0L
    else (a >>> int n) &&& ((1L <<< (64 - int n)) - 1L)
let shlU (a: int64) (n: int64) =
    if n <= 0L then a
    elif n >= 64L then 0L
    else a <<< int n
let udiv (a: int64) (b: int64) : int64 =
    if b < 0L then (if ult a b then 0L else 1L)
    elif a >= 0L then a / b
    else
        let q0 = (shrU a 1L / b) <<< 1
        let r = a - q0 * b
        if ult r b then q0 else q0 + 1L
let umod (a: int64) (b: int64) : int64 = a - (udiv a b) * b
let trunc (v: int64) = if rev2 then v else v &&& 0xFFFFFFFFL
let onesV () = if rev2 then -1L else 0xFFFFFFFFL
let intBytes () = if rev2 then 8 else 4

// ---- table byte helpers --------------------------------------------------
let tb16 (a: int64) = tb a ||| (tb (a + 1L) <<< 8)
let tb32 (a: int64) : int64 = int64 (tb16 a) ||| (int64 (tb16 (a + 2L)) <<< 16)
let tb64 (a: int64) : int64 = tb32 a ||| (tb32 (a + 4L) <<< 32)
let tbSeg (a: int64) : int = tb a ||| (tb (a + 1L) <<< 8) ||| (tb (a + 2L) <<< 16) ||| (tb (a + 3L) <<< 24)

// ---- namespace (arena of parallel arrays, node 0 = root) ----------------
let mutable nsCap = 0
let mutable nsCount = 0
let mutable nsName : int[] = Array.create 1 0
let mutable nsParent : int[] = Array.create 1 0
let mutable nsFirst : int[] = Array.create 1 0
let mutable nsLast : int[] = Array.create 1 0
let mutable nsNext : int[] = Array.create 1 0
let mutable nsType : int[] = Array.create 1 0
let mutable nsFlags : int[] = Array.create 1 0
let mutable nsObj : AObj[] = Array.create 1 ONone

let growInt (a: int[]) (n: int) : int[] =
    let r = Array.create n 0
    let mutable i = 0
    while i < a.Length do
        r.[i] <- a.[i]
        i <- i + 1
    r
let nsGrow () =
    let n = if nsCap = 0 then 1024 else nsCap * 2
    nsName <- growInt nsName n
    nsParent <- growInt nsParent n
    nsFirst <- growInt nsFirst n
    nsLast <- growInt nsLast n
    nsNext <- growInt nsNext n
    nsType <- growInt nsType n
    nsFlags <- growInt nsFlags n
    let o = Array.create n ONone
    let mutable i = 0
    while i < nsObj.Length do
        o.[i] <- nsObj.[i]
        i <- i + 1
    nsObj <- o
    nsCap <- n

let nsSegOf (s: string) : int =
    // "_SB_" -> packed name; pads short names with '_'
    let mutable v = 0
    let mutable i = 3
    while i >= 0 do
        let c = if i < s.Length then int s.[i] else 0x5F
        v <- (v <<< 8) ||| c
        i <- i - 1
    v

// append a child (no duplicate check)
let nsAdd (parent: int) (name: int) (ty: int) (o: AObj) : int =
    if nsCount >= nsCap then nsGrow ()
    let n = nsCount
    nsCount <- nsCount + 1
    nsName.[n] <- name
    nsParent.[n] <- parent
    nsFirst.[n] <- -1
    nsLast.[n] <- -1
    nsNext.[n] <- -1
    nsType.[n] <- ty
    nsFlags.[n] <- 0
    nsObj.[n] <- o
    if n <> 0 then
        if nsLast.[parent] < 0 then nsFirst.[parent] <- n
        else nsNext.[nsLast.[parent]] <- n
        nsLast.[parent] <- n
    n

let nsChild (parent: int) (name: int) : int =
    let mutable c = nsFirst.[parent]
    let mutable found = -1
    while c >= 0 && found < 0 do
        if nsName.[c] = name then found <- c
        c <- nsNext.[c]
    found

// unlink a node (and implicitly its subtree) from its parent
let nsRemove (n: int) =
    let p = nsParent.[n]
    let mutable prev = -1
    let mutable c = nsFirst.[p]
    while c >= 0 && c <> n do
        prev <- c
        c <- nsNext.[c]
    if c = n then
        if prev < 0 then nsFirst.[p] <- nsNext.[n] else nsNext.[prev] <- nsNext.[n]
        if nsLast.[p] = n then nsLast.[p] <- prev
    nsType.[n] <- tyDead
    nsObj.[n] <- ONone

// pre-order successor within the subtree of `top` (-1 at end)
let nsWalkNext (top: int) (n: int) : int =
    if nsFirst.[n] >= 0 then nsFirst.[n]
    else
        let mutable x = n
        let mutable r = -2
        while r = -2 do
            if x = top then r <- -1
            elif nsNext.[x] >= 0 then r <- nsNext.[x]
            else x <- nsParent.[x]
        r
// successor skipping the children of n
let nsWalkSkip (top: int) (n: int) : int =
    let mutable x = n
    let mutable r = -2
    while r = -2 do
        if x = top then r <- -1
        elif nsNext.[x] >= 0 then r <- nsNext.[x]
        else x <- nsParent.[x]
    r

let outSeg (name: int) =
    aOutC (name &&& 0xFF)
    aOutC ((name >>> 8) &&& 0xFF)
    aOutC ((name >>> 16) &&& 0xFF)
    aOutC ((name >>> 24) &&& 0xFF)
let rec outPath (n: int) =
    if n = 0 then aOutC 0x5C
    else
        let p = nsParent.[n]
        outPath p
        if p <> 0 then aOutC 0x2E
        outSeg nsName.[n]

// follow aliases
let nsDeAlias (n: int) : int =
    let mutable x = n
    let mutable k = 0
    while x >= 0 && k < 16 && nsType.[x] = tyAlias do
        x <- (match nsObj.[x] with OAlias t -> t | _ -> -1)
        k <- k + 1
    x
