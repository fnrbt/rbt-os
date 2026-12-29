[<AutoOpen>]
module AcpiField

// OperationRegion / Field / BankField / IndexField / BufferField access,
// following ACPICA's exfldio.c datum algorithm (so hardware sees the same
// access widths and the same read-modify-write sequences).

// hooks set by the interpreter (acpi_aml.fs)
let mutable fRegionArgs : int -> unit = fun (n: int) -> ()
let mutable fBankArgs : AField -> unit = fun (f: AField) -> ()
let mutable fPciId : int -> int64 = fun (n: int) -> -1L

let accWidthOf (flags: int) : int =
    let a = flags &&& 0xF
    if a = 2 then 2
    elif a = 3 then 4
    elif a = 4 then 8
    elif a = 0 || a = 1 || a = 5 then 1
    else 0

// field geometry, ACPICA AcpiExPrepCommonFieldObject
let fldAcc (f: AField) = accWidthOf f.FFlags
let fldBase (f: AField) : int64 =
    let a = int64 (fldAcc f)
    let nb = f.FBitOff >>> 3
    nb - (nb % a)
let fldStart (f: AField) : int = int (f.FBitOff - 8L * fldBase f)

let regionSpaceOf (n: int) : int =
    match nsObj.[n] with
    | ORegion r -> r.RSpace
    | _ -> -1
// datum width actually used for I/O: ACPICA widens EmbeddedControl fields
// longer than a byte to the whole field (the datum algorithm then caps at 8)
let fldIoAcc (f: AField) : int =
    if f.FKind = 0 && f.FBitLen > 8L && regionSpaceOf f.FRegion = 3 then
        let w = int ((f.FBitLen + 7L) >>> 3)
        if w > 8 then 8 else w
    else fldAcc f
let isGpioField (fo: AObj) : bool =
    match fo with
    | OField f -> f.FKind = 0 && regionSpaceOf f.FRegion = 8
    | _ -> false

let maskBelow (n: int) : int64 = if n >= 64 then 0L else (-1L) <<< n     // clears bits below n
let maskAbove (n: int) : int64 = if n >= 64 then -1L else (1L <<< n) - 1L // keeps bits below n

// read `bytes` little-endian bytes of buf at off (missing bytes read as 0)
let bufReadLE (b: ABuf) (off: int) (bytes: int) : int64 =
    let mutable v = 0L
    let mutable i = 0
    while i < bytes do
        if off + i < b.BLen then v <- v ||| (int64 (abGet b (off + i)) <<< (8 * i))
        i <- i + 1
    v
let bufWriteLE (b: ABuf) (off: int) (bytes: int) (v: int64) =
    let mutable i = 0
    while i < bytes do
        if off + i < b.BLen then abSet b (off + i) (int ((v >>> (8 * i)) &&& 0xFFL))
        i <- i + 1

let regionOf (n: int) : ARegion option =
    match nsObj.[n] with
    | ORegion r -> Some r
    | _ -> None

// one region access at byte offset `off` within the region
let regionIo (regNode: int) (off: int64) (acc: int) (isWrite: bool) (v: int64) : int64 =
    match nsObj.[regNode] with
    | ORegion r ->
        if r.RArgPc <> 0L then fRegionArgs regNode
        if aErr <> 0 then 0L
        elif r.RLen < off + int64 acc then
            aFail errRegion
            0L
        else
            let pci = if r.RSpace = 2 then fPciId regNode else -1L
            aRegStatus <- 0
            let res =
                if isWrite then
                    aRegWrite r.RSpace (r.RAddr + off) (acc * 8) v pci
                    0L
                else aRegRead r.RSpace (r.RAddr + off) (acc * 8) pci
            if aRegStatus <> 0 then aFail errRegion
            res
    | _ ->
        aFail errType
        0L

// ACPICA AcpiExFieldDatumIo
let rec datumIo (fo: AObj) (off: int64) (isWrite: bool) (v: int64) : int64 =
    match fo with
    | OBufField bf ->
        let b = int (bf.BfBitOff >>> 3)
        if isWrite then
            bufWriteLE bf.BfBuf (b + int off) bf.BfAcc v
            0L
        else bufReadLE bf.BfBuf (b + int off) bf.BfAcc
    | OField f ->
        let acc = fldIoAcc f
        if f.FKind = 0 then regionIo f.FRegion (fldBase f + off) acc isWrite v
        elif f.FKind = 1 then
            if f.FBankPc <> 0L then fBankArgs f
            let bankObj = nsObj.[f.FData]
            if aErr = 0 then insertIntoField bankObj (bufOfInt f.FBankVal 8)
            if aErr <> 0 then 0L
            else regionIo f.FRegion (fldBase f + off) acc isWrite v
        else
            let idxVal = (f.FBitOff >>> 3) - ((f.FBitOff >>> 3) % int64 acc)
            let o2 = off + idxVal
            insertIntoField nsObj.[f.FRegion] (bufOfInt o2 4)
            if aErr <> 0 then 0L
            elif isWrite then
                insertIntoField nsObj.[f.FData] (bufOfInt v 8)
                0L
            else
                let tmp = abNew 8
                extractFromField nsObj.[f.FData] tmp
                bufReadLE tmp 0 8
    | _ ->
        aFail errType
        0L

and bufOfInt (v: int64) (n: int) : ABuf =
    let b = abNew n
    bufWriteLE b 0 n v
    b

and geomOf (fo: AObj) : int64 * int * int64 * int =   // fbase, start bit, bit length, acc bytes
    match fo with
    | OBufField bf -> (bf.BfBitOff >>> 3, int (bf.BfBitOff &&& 7L), bf.BfBitLen, bf.BfAcc)
    | OField f -> (fldBase f, fldStart f, f.FBitLen, fldIoAcc f)
    | _ -> (0L, 0, 0L, 1)

and updRule (fo: AObj) : int =
    match fo with
    | OField f -> (f.FFlags >>> 5) &&& 3
    | _ -> 0

// ACPICA AcpiExWriteWithUpdateRule
and writeUpd (fo: AObj) (mask: int64) (value: int64) (off: int64) (acc: int) =
    let mutable merged = value
    if mask <> -1L then
        let rule = updRule fo
        if rule = 0 then
            let sh = 64 - 8 * acc
            if ((~~~mask) <<< sh) <> 0L then
                let cur = datumIo fo off false 0L
                merged <- merged ||| (cur &&& ~~~mask)
        elif rule = 1 then merged <- merged ||| ~~~mask
        elif rule = 2 then merged <- merged &&& mask
    if aErr = 0 then datumIo fo off true merged |> ignore

// ACPICA AcpiExExtractFromField: fills user buffer `b`
and extractFromField (fo: AObj) (b: ABuf) =
    let (fbase, start, bitLen, acc0) = geomOf fo
    let acc = if acc0 > 8 then 8 else acc0
    let accBits = acc * 8
    let mutable i0 = 0
    while i0 < b.BLen do
        abSet b i0 0
        i0 <- i0 + 1
    if start = 0 && bitLen = int64 accBits then
        let v = datumIo fo 0L false 0L
        bufWriteLE b 0 (if b.BLen < 8 then b.BLen else 8) v
    else
        let datumCount = (bitLen + int64 accBits - 1L) / int64 accBits
        let fieldDatumCount = (bitLen + int64 start + int64 accBits - 1L) / int64 accBits
        let mutable fieldOff = 0L
        let mutable bufOff = 0
        let mutable raw = datumIo fo 0L false 0L
        let mutable merged = shrU raw (int64 start)
        let mutable i = 1L
        let mutable stop = false
        while not stop && aErr = 0 && i < fieldDatumCount do
            fieldOff <- fieldOff + int64 acc
            raw <- datumIo fo fieldOff false 0L
            if accBits - start < 64 then merged <- merged ||| (raw <<< (accBits - start))
            if i = datumCount then stop <- true
            else
                let n = if acc < b.BLen - bufOff then acc else b.BLen - bufOff
                bufWriteLE b bufOff n merged
                bufOff <- bufOff + acc
                merged <- shrU raw (int64 start)
                i <- i + 1L
        let tail = int (bitLen % int64 accBits)
        if tail <> 0 then merged <- merged &&& maskAbove tail
        let n = if acc < b.BLen - bufOff then acc else b.BLen - bufOff
        if n > 0 then bufWriteLE b bufOff n merged

// ACPICA AcpiExInsertIntoField: writes user buffer `b0`
and insertIntoField (fo: AObj) (b0: ABuf) =
    let (fbase, start, bitLen, acc0) = geomOf fo
    let req = int ((bitLen + 7L) >>> 3)
    let b = if b0.BLen < req then abResize b0 req else b0
    let acc = if acc0 > 8 then 8 else acc0
    let accBits = acc * 8
    let widthMask = maskAbove accBits
    let mutable mask = widthMask &&& maskBelow start
    let datumCount = (bitLen + int64 accBits - 1L) / int64 accBits
    let fieldDatumCount = (bitLen + int64 start + int64 accBits - 1L) / int64 accBits
    let mutable bufOff = 0
    let mutable fieldOff = 0L
    // memcpy semantics: bytes beyond the buffer keep raw's previous bytes
    let readRaw (old: int64) (off: int) =
        let n = if acc < b.BLen - off then acc else b.BLen - off
        let mutable r = old
        let mutable k = 0
        while k < n do
            r <- (r &&& ~~~(0xFFL <<< (8 * k))) ||| (int64 (abGet b (off + k)) <<< (8 * k))
            k <- k + 1
        r
    let mutable raw = readRaw 0L 0
    let mutable merged = raw <<< start
    let mutable i = 1L
    let mutable stop = false
    while not stop && aErr = 0 && i < fieldDatumCount do
        merged <- merged &&& mask
        writeUpd fo mask merged fieldOff acc
        fieldOff <- fieldOff + int64 acc
        merged <- (if accBits - start < 64 then shrU raw (int64 (accBits - start)) else 0L)
        mask <- widthMask
        if i = datumCount then stop <- true
        else
            bufOff <- bufOff + acc
            raw <- readRaw raw bufOff
            merged <- merged ||| (raw <<< start)
            i <- i + 1L
    if aErr = 0 then
        let tail = int ((bitLen + int64 start) % int64 accBits)
        if tail <> 0 then mask <- mask &&& maskAbove tail
        merged <- merged &&& mask
        writeUpd fo mask merged fieldOff acc

// GPIO fields: one handler call, address = pin index, width = field length
let gpioIo (fo: AObj) (isWrite: bool) (v: int64) : int64 =
    match fo with
    | OField f ->
        let off = fldBase f
        let r = (match nsObj.[f.FRegion] with ORegion r -> r | _ -> { RSpace = 0; RAddr = 0L; RLen = 0L; RArgPc = 0L; RNode = 0; RRegDone = 0; RPci = -1L })
        if r.RLen < off + int64 (fldAcc f) then
            aFail errRegion
            0L
        else
            aRegStatus <- 0
            let res =
                if isWrite then
                    aRegWrite 8 (int64 f.FPin) (int f.FBitLen) v (-1L)
                    0L
                else aRegRead 8 (int64 f.FPin) (int f.FBitLen) (-1L)
            if aRegStatus <> 0 then aFail errRegion
            res
    | _ -> 0L

// ACPICA AcpiExReadDataFromField
let readFieldOk (fo: AObj) (bitLen: int64) : AObj =
    let isCreate = (match fo with OBufField bf -> bf.BfCreate | _ -> false)
    let blen = int ((bitLen + 7L) >>> 3)
    if isGpioField fo then
        let v = gpioIo fo false 0L
        if blen > intBytes () then OBuf (bufOfInt v blen) else OInt (trunc v)
    elif blen > intBytes () || isCreate then
        let b = abNew blen
        extractFromField fo b
        OBuf b
    else
        let b = abNew (intBytes ())
        extractFromField fo b
        OInt (bufReadLE b 0 8)

let readField (fo: AObj) : AObj =
    let (_, _, bitLen, _) = geomOf fo
    if bitLen < 0L then
        aFail errLimit
        ONone
    else readFieldOk fo bitLen

// ACPICA AcpiExWriteDataToField; source already Integer/Buffer/String
let writeFieldNormal (fo: AObj) (src: AObj) =
    match src with
    | OInt v -> insertIntoField fo (bufOfInt v 8)
    | OBuf b -> insertIntoField fo b
    | OStr b -> insertIntoField fo b
    | _ -> aFail errType
let writeField (fo: AObj) (src: AObj) =
    let (_, _, bitLen, _) = geomOf fo
    if bitLen < 0L then aFail errLimit
    elif isGpioField fo then
        let b = (match src with OInt v -> bufOfInt v 8 | OBuf b -> b | OStr b -> b | _ -> abNew 0)
        gpioIo fo true (bufReadLE b 0 8) |> ignore
    else writeFieldNormal fo src
