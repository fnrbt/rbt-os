/// Load the crypto routines into executable memory and call them.
module CryptoTest.Native

open System
open System.Runtime.InteropServices
open Rbt.Crypto.CodeGen

[<DllImport("libc", SetLastError = true)>]
extern nativeint mmap(nativeint addr, unativeint length, int prot, int flags, int fd, nativeint offset)

type D0 = delegate of unit -> int64
type D1 = delegate of int64 -> int64
type D2 = delegate of int64 * int64 -> int64
type D3 = delegate of int64 * int64 * int64 -> int64
type D4 = delegate of int64 * int64 * int64 * int64 -> int64
type D5 = delegate of int64 * int64 * int64 * int64 * int64 -> int64
type D6 = delegate of int64 * int64 * int64 * int64 * int64 * int64 -> int64
type D7 = delegate of int64 * int64 * int64 * int64 * int64 * int64 * int64 -> int64
type D8 = delegate of int64 * int64 * int64 * int64 * int64 * int64 * int64 * int64 -> int64
type D9 = delegate of int64 * int64 * int64 * int64 * int64 * int64 * int64 * int64 * int64 -> int64
type D10 = delegate of int64 * int64 * int64 * int64 * int64 * int64 * int64 * int64 * int64 * int64 -> int64
type D11 = delegate of int64 * int64 * int64 * int64 * int64 * int64 * int64 * int64 * int64 * int64 * int64 -> int64
type D12 = delegate of int64 * int64 * int64 * int64 * int64 * int64 * int64 * int64 * int64 * int64 * int64 * int64 -> int64

let private roots =
    [ for (n, _, _) in Crypto.routines do yield n
      for (n, _) in Crypto.aliases do yield n ]

let code, offsets = Crypto.linkAll roots
let codeSize = code.Length

let baseAddr =
    let p = mmap(0n, unativeint (code.Length + 4096), 7, 0x22, -1, 0n)
    if p = -1n then failwith "mmap failed"
    Marshal.Copy(code, 0, p, code.Length)
    p

let addrOf (name: string) = baseAddr + nativeint offsets.[name]

let private cacheD = Collections.Generic.Dictionary<string, Delegate>()

let private getD<'T when 'T :> Delegate> (name: string) : 'T =
    match cacheD.TryGetValue name with
    | true, d -> d :?> 'T
    | _ ->
        let d = Marshal.GetDelegateForFunctionPointer<'T>(addrOf name)
        cacheD.[name] <- d
        d

/// Call a routine with int64 args (pointers as int64)
let call (name: string) (args: int64 list) : int64 =
    match args with
    | [] -> (getD<D0> name).Invoke()
    | [a] -> (getD<D1> name).Invoke(a)
    | [a; b] -> (getD<D2> name).Invoke(a, b)
    | [a; b; c] -> (getD<D3> name).Invoke(a, b, c)
    | [a; b; c; d] -> (getD<D4> name).Invoke(a, b, c, d)
    | [a; b; c; d; e] -> (getD<D5> name).Invoke(a, b, c, d, e)
    | [a; b; c; d; e; f] -> (getD<D6> name).Invoke(a, b, c, d, e, f)
    | [a; b; c; d; e; f; g] -> (getD<D7> name).Invoke(a, b, c, d, e, f, g)
    | [a; b; c; d; e; f; g; h] -> (getD<D8> name).Invoke(a, b, c, d, e, f, g, h)
    | [a; b; c; d; e; f; g; h; i] -> (getD<D9> name).Invoke(a, b, c, d, e, f, g, h, i)
    | [a; b; c; d; e; f; g; h; i; j] -> (getD<D10> name).Invoke(a, b, c, d, e, f, g, h, i, j)
    | [a; b; c; d; e; f; g; h; i; j; k] -> (getD<D11> name).Invoke(a, b, c, d, e, f, g, h, i, j, k)
    | [a; b; c; d; e; f; g; h; i; j; k; l] -> (getD<D12> name).Invoke(a, b, c, d, e, f, g, h, i, j, k, l)
    | _ -> failwith "too many args"

/// Unmanaged buffer with guard canaries around it, placed at a chosen
/// misalignment. Check() verifies the canaries (detects overruns).
type Buf(len: int, misalign: int) =
    let guard = 64
    let total = len + 2 * guard + 64
    let raw = Marshal.AllocHGlobal(total)
    let start = ((raw + 63n) &&& ~~~63n) + nativeint misalign + nativeint guard
    do
        for i in 0 .. total - 1 do Marshal.WriteByte(raw, i, 0xA5uy)
    member _.Ptr = int64 start
    member _.Len = len
    member _.Write(data: byte[]) = Marshal.Copy(data, 0, start, data.Length)
    member _.WriteAt(off: int, data: byte[]) = Marshal.Copy(data, 0, start + nativeint off, data.Length)
    member _.Read(n: int) = let b : byte[] = Array.zeroCreate n in Marshal.Copy(start, b, 0, n); b
    member _.Read() = let b : byte[] = Array.zeroCreate len in Marshal.Copy(start, b, 0, len); b
    member _.Check() =
        for i in 1 .. guard do
            if Marshal.ReadByte(start - nativeint i) <> 0xA5uy then failwithf "buffer underrun at -%d" i
        for i in 0 .. guard - 1 do
            if Marshal.ReadByte(start + nativeint (len + i)) <> 0xA5uy then failwithf "buffer overrun at +%d" i
    interface IDisposable with
        member _.Dispose() = Marshal.FreeHGlobal raw

let buf (data: byte[]) (misalign: int) =
    let b = new Buf(data.Length, misalign)
    b.Write data
    b
