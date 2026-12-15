// Track K: unsigned literals, ptrRead32 zero-extension and unsigned compares.
let mutable fails = 0
let check (name: string) (ok: bool) =
    if not ok then
        printfn "FAIL %s" name
        fails <- fails + 1

// int32 hex >= 0x80000000 is negative in F#: sign extension is correct
let i32 = 0xFF111111
check "int32 hex is negative" (i32 < 0)
check "int32 hex as int64" (int64 i32 = -15658735L)
// typed unsigned literals are zero-extended
let u32 = 0xFF111111u
check "uint32 literal" (uint64 u32 = 4279308561UL)
check "uint32 literal as int64" (int64 u32 = 4279308561L)
let u64 = 0xFF111111UL
check "uint64 literal" (int64 u64 = 4279308561L)
// uint32 compares across 2^31
let a = 0x7FFFFFFFu
let b = 0x80000000u
check "u32 lt" (a < b)
check "u32 gt" (b > a)
check "u32 le" (a <= b)
check "u32 ge" (b >= a)
check "u32 max" (max a b = b)
// uint64 compares across 2^63
let c = 0x7FFFFFFFFFFFFFFFUL
let d = 0x8000000000000000UL
check "u64 lt" (c < d)
check "u64 gt" (d > c)
check "u64 ge" (d >= c)
check "u64 le" (c <= d)
// ptrRead32 of a high-bit value is zero-extended
let buf = Array.create 4 0L
let p = objAddr buf + 16
ptrWrite32 p 0xFF111111
let r = ptrRead32 p
// (fsc ints are 64-bit: the 32-bit read is zero-extended, so it is positive)
check "ptrRead32 zero-ext" (int64 r = 4279308561L)
check "ptrRead32 positive" (r > 0)
// unsigned narrowing conversions keep the low bits
let m1 = -1
check "uint32 of -1" (uint32 m1 = 0xFFFFFFFFu)
check "uint32 of -1 > 0" (uint32 m1 > 0u)
check "byte of 300" (byte 300 = 44uy)
check "uint16 of -1" (uint16 m1 = 0xFFFFus)
// byte compares
let bh = 0xF0uy
check "byte gt" (bh > 0x7Fuy)
// unsigned shift right is logical
check "u64 shr" ((d >>> 63) = 1UL)
check "u32 shr" ((0x80000000u >>> 31) = 1u)
check "i64 shr is arithmetic" ((-8L >>> 1) = -4L)
printfn "fails %d" fails
fails
