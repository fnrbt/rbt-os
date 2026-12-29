/// Assembles the host's textByte words into one text snapshot, by the rules of Input in
/// lib/graphics/Window.fs: preedit then commit, each strict UTF-8 of at most 1024 bytes.
module TextEntry

[<Literal>]
let private MaxBytes = 1024

/// First and Last delimit the active clause in UTF-8 bytes of Preedit. If equal, they
/// are the caret.
type Snapshot = { Source: int; Preedit: string; First: int; Last: int; Commit: string }

type T =
    private
        { Units: char[] // UTF-16 of the current field: never more units than bytes
          mutable Length: int
          mutable Field: int // -1 before the first byte, 0 preedit, 1 commit
          mutable Bytes: int
          mutable Remaining: int // continuation bytes still missing from Scalar
          mutable Scalar: int
          mutable Minimum: int
          mutable Preedit: string
          mutable PreeditBytes: int }

let create () : T =
    { Units = Array.zeroCreate<char> MaxBytes; Length = 0; Field = -1; Bytes = 0
      Remaining = 0; Scalar = 0; Minimum = 0; Preedit = ""; PreeditBytes = 0 }

/// Drop an unfinished snapshot.
let clear (t: T) =
    t.Length <- 0
    t.Field <- -1
    t.Bytes <- 0
    t.Remaining <- 0
    t.Preedit <- ""
    t.PreeditBytes <- 0

let private contents (t: T) =
    if t.Length = 0 then ""
    else
        let chars = Array.zeroCreate<char> t.Length
        for i = 0 to chars.Length - 1 do chars.[i] <- t.Units.[i]
        System.String(chars)

let private push (t: T) unit' =
    t.Units.[t.Length] <- char unit'
    t.Length <- t.Length + 1

/// False for a malformed stream, which the caller must clear.
let append (t: T) field octet =
    if field > 1 || field < t.Field || (field <> t.Field && t.Remaining <> 0) || octet < 0 || octet > 255 then false
    else
        if field <> t.Field then
            if t.Field = 0 then
                t.Preedit <- contents t
                t.PreeditBytes <- t.Bytes
            t.Length <- 0
            t.Bytes <- 0
            t.Field <- field
        t.Bytes <- t.Bytes + 1
        let mutable ok = t.Bytes <= MaxBytes
        if t.Remaining > 0 then
            ok <- ok && octet >= 128 && octet < 192
            t.Scalar <- (t.Scalar <<< 6) ||| (octet &&& 63)
            t.Remaining <- t.Remaining - 1
        elif octet < 128 then
            t.Scalar <- octet
            t.Minimum <- 0
        elif octet >= 194 && octet <= 244 then
            t.Remaining <- if octet < 224 then 1 elif octet < 240 then 2 else 3
            t.Minimum <- if t.Remaining = 1 then 128 elif t.Remaining = 2 then 2048 else 65536
            t.Scalar <- octet &&& (63 >>> t.Remaining)
        else ok <- false
        if ok && t.Remaining = 0 then
            ok <- t.Scalar >= t.Minimum && WindowWire.validScalar t.Scalar
            if ok then
                if t.Scalar < 0x10000 then push t t.Scalar
                else
                    let offset = t.Scalar - 0x10000
                    push t (0xd800 + (offset >>> 10))
                    push t (0xdc00 + (offset &&& 0x3ff))
        ok

/// Finish with a textDone or textRange word and start over. None if it is malformed.
let complete (t: T) (word: int64) : Snapshot option =
    let source = int word
    let first = int (word >>> 44) &&& 4095
    let last = int (word >>> 32) &&& 4095
    let size = if t.Field = 0 then t.Bytes else t.PreeditBytes
    let result =
        if t.Remaining <> 0 || source < 0 || source > 4 || first > last || last > size then None
        else
            // Zero, zero puts the caret at the end.
            Some { Source = source
                   Preedit = (if t.Field = 0 then contents t else t.Preedit)
                   First = (if last = 0 then size else first)
                   Last = (if last = 0 then size else last)
                   Commit = (if t.Field = 1 then contents t else "") }
    clear t
    result
