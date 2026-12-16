// A string's text as UTF-8 bytes, for code that copies or compares it: the one place that knows
// the string layout (fsc: UTF-8 after a 16-byte header, byte length at header >>> 16; rbt: UTF-16
// objects, read through the rbt-only builtins of rbt_prelude.fs). Never `objAddr s + 16`.
#if RBT
/// The length of s in UTF-8 bytes.
let strByteLen (s: string) : int = int (strUtf8Length s)
/// Byte i of s's text, for ASCII text (names, command words, panic messages): a non-ASCII UTF-16 unit
/// reads as '?', and an i past the end as 0. For anything else, use strCopyBytes.
let strByteAt (s: string) (i: int) : int =
    if i >= s.Length then 0
    else
        let c = int s.[i]
        if c < 128 then c else 63
/// Copies at most n bytes of s's UTF-8 text (whole code points) to dst; returns the bytes written.
let strCopyBytes (s: string) (dst: KPtr) (n: int) : int = int (strUtf8Encode s (int64 dst) (int64 n))
#else
let strByteLen (s: string) : int = int ((kRd64 (kptrOfObj s) 0 >>> 16) &&& 0xFFFFL)
let strByteAt (s: string) (i: int) : int = kRd8 (kptrOfObj s) (16 + i)
let strCopyBytes (s: string) (dst: KPtr) (n: int) : int =
    let k = kptrOfObj s
    let len = strByteLen s
    let m = if n < len then n else len
    let mutable i = 0
    while i < m do
        kWr8 dst i (kRd8 k (16 + i))
        i <- i + 1
    m
#endif
