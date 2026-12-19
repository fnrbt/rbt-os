/// Little-endian byte helpers, BD_ADDR formatting and a deterministic PRNG
/// (the model never uses wall time or system randomness: same inputs, same
/// outputs, so QEMU record/replay and -icount runs are reproducible).
namespace FakeBt

open System

module Le =
    let u16 (b: byte[]) (o: int) = int b.[o] ||| (int b.[o + 1] <<< 8)
    let u24 (b: byte[]) (o: int) = u16 b o ||| (int b.[o + 2] <<< 16)
    let u32 (b: byte[]) (o: int) = uint32 (u16 b o) ||| (uint32 (u16 b (o + 2)) <<< 16)
    let i8 (b: byte[]) (o: int) = int (sbyte b.[o])
    let put16 (b: byte[]) (o: int) (v: int) = b.[o] <- byte v; b.[o + 1] <- byte (v >>> 8)
    let put24 (b: byte[]) (o: int) (v: int) = put16 b o v; b.[o + 2] <- byte (v >>> 16)
    let put32 (b: byte[]) (o: int) (v: uint32) =
        for i in 0 .. 3 do b.[o + i] <- byte (v >>> (8 * i))
    let b16 (v: int) = [| byte v; byte (v >>> 8) |]
    let b24 (v: int) = [| byte v; byte (v >>> 8); byte (v >>> 16) |]
    let b32 (v: uint32) = [| byte v; byte (v >>> 8); byte (v >>> 16); byte (v >>> 24) |]
    let b64 (v: uint64) = Array.init 8 (fun i -> byte (v >>> (8 * i)))
    let sub (b: byte[]) (o: int) (n: int) =
        if o >= b.Length || n <= 0 then [||] else b.[o .. min (b.Length - 1) (o + n - 1)]

module Hex =
    let str (b: byte[]) = Convert.ToHexString(b).ToLowerInvariant()
    let parse (s: string) = Convert.FromHexString(s.Replace(" ", "").Replace(":", ""))

/// BD_ADDR: 6 bytes, little endian on the wire (as in HCI), printed MSB first.
module Addr =
    let str (a: byte[]) = String.Join(":", [| for i in 5 .. -1 .. 0 -> a.[i].ToString("X2") |])
    let parse (s: string) =
        let p = s.Split(':')
        if p.Length <> 6 then failwith ($"bad BD_ADDR '{s}'")
        Array.init 6 (fun i -> Convert.ToByte(p.[5 - i], 16))
    let eq (a: byte[]) (b: byte[]) = a.Length = 6 && b.Length = 6 && Seq.forall2 (=) a b
    let zero = Array.zeroCreate<byte> 6
    let key (a: byte[]) = BitConverter.ToUInt64(Array.append a [| 0uy; 0uy |], 0)

/// xorshift64*: deterministic per-instance randomness (nonces, keys, RSSI jitter).
type Prng(seed: uint64) =
    let mutable s = if seed = 0UL then 0x9E3779B97F4A7C15UL else seed
    member _.Next() =
        s <- s ^^^ (s >>> 12)
        s <- s ^^^ (s <<< 25)
        s <- s ^^^ (s >>> 27)
        s * 0x2545F4914F6CDD1DUL
    member this.Bytes(n: int) =
        let b = Array.zeroCreate<byte> n
        let mutable i = 0
        while i < n do
            let v = this.Next()
            for k in 0 .. 7 do
                if i + k < n then b.[i + k] <- byte (v >>> (8 * k))
            i <- i + 8
        b
    member this.Range(lo: int, hi: int) = lo + int (this.Next() % uint64 (max 1 (hi - lo + 1)))
