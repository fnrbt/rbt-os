#load "../os/rbo.fs"

open System
open System.IO
open System.Runtime.InteropServices

module Native =
    [<DllImport("libc", SetLastError = true)>]
    extern nativeint mmap(nativeint addr, unativeint length, int prot, int flags, int fd, int64 offset)

    [<DllImport("libc", SetLastError = true)>]
    extern int mprotect(nativeint addr, unativeint length, int prot)

    [<DllImport("libc", SetLastError = true)>]
    extern int munmap(nativeint addr, unativeint length)

    let PROT_READ = 1
    let PROT_WRITE = 2
    let PROT_EXEC = 4
    let MAP_PRIVATE = 0x02
    let MAP_ANONYMOUS = 0x20

[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type Fn1 = delegate of float -> float

[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type Fn2 = delegate of float * float -> float

let rboPath =
    if fsi.CommandLineArgs.Length > 1 then fsi.CommandLineArgs.[1]
    else Path.Combine(__SOURCE_DIRECTORY__, "..", ".cache", "Rbt.Stdlib.rbo")

let bytes = File.ReadAllBytes rboPath
printfn "Loaded %s: %d bytes" rboPath bytes.Length

// Verify raw object has both managed symbols and NoAllocSysV symbols.
let parsed =
    match Rbo.parse bytes true (4 * 1024 * 1024) with
    | Some m -> m
    | None -> failwith "Rbo.parse failed on Rbt.Stdlib.rbo"

let mutable totalSyms = 0
let mutable sysVSyms = 0
let mutable managedSyms = 0
for p in parsed.Symbols do
    if p <> 0 then
        totalSyms <- totalSyms + 1
        if Rbo.isNoAllocSysV parsed p then sysVSyms <- sysVSyms + 1
        else managedSyms <- managedSyms + 1
printfn "Symbols: total=%d noAllocSysV=%d managed/internal=%d" totalSyms sysVSyms managedSyms
if sysVSyms <> 27 then failwithf "Expected 27 NoAllocSysV exports, got %d" sysVSyms
if managedSyms = 0 then failwith "Expected managed symbols in shared Rbt.Stdlib.rbo"

// Reserve a contiguous anonymous mapping at an OS-chosen address, then link directly at that VA.
let dummy =
    match Rbo.linkForeign bytes 0x10000000L with
    | Some img -> img
    | None -> failwith "Rbo.linkForeign failed on Rbt.Stdlib.rbo"

let mapLen = dummy.TextBytes.Length + dummy.RodataBytes.Length
let addr = Native.mmap(nativeint 0, unativeint mapLen, Native.PROT_READ ||| Native.PROT_WRITE, Native.MAP_PRIVATE ||| Native.MAP_ANONYMOUS, -1, 0L)
if addr = nativeint -1 then failwith "mmap failed"

try
    let linked =
        match Rbo.linkForeign bytes (int64 addr) with
        | Some img -> img
        | None -> failwithf "Rbo.linkForeign failed at VA 0x%X" (int64 addr)

    let expMap = linked.Exports |> Map.ofArray
    // Verify managed symbols are strictly absent from foreign exports.
    if expMap.ContainsKey "<main>" then failwith "managed <main> leaked into linkForeign exports!"
    if expMap.ContainsKey "__rbt_heap_literals" then failwith "__rbt_heap_literals leaked into linkForeign exports!"
    if expMap.ContainsKey "__rbt_functable" then failwith "__rbt_functable leaked into linkForeign exports!"

    Marshal.Copy(linked.TextBytes, 0, addr, linked.TextBytes.Length)
    if linked.RodataBytes.Length > 0 then
        Marshal.Copy(linked.RodataBytes, 0, addr + nativeint linked.TextBytes.Length, linked.RodataBytes.Length)
    if Native.mprotect(addr, unativeint linked.TextBytes.Length, Native.PROT_READ ||| Native.PROT_EXEC) <> 0 then
        failwith "mprotect RX failed"
    if linked.RodataBytes.Length > 0 &&
       Native.mprotect(addr + nativeint linked.TextBytes.Length, unativeint linked.RodataBytes.Length, Native.PROT_READ) <> 0 then
        failwith "mprotect RO failed"

    let fn1 name =
        let va = expMap.[name]
        Marshal.GetDelegateForFunctionPointer<Fn1>(nativeint va)
    let fn2 name =
        let va = expMap.[name]
        Marshal.GetDelegateForFunctionPointer<Fn2>(nativeint va)

    let mutable passed = 0
    let mutable failed = 0
    let checkNear label expected actual tol =
        if Double.IsNaN expected && Double.IsNaN actual then passed <- passed + 1
        elif Double.IsInfinity expected && Double.IsInfinity actual && (expected > 0.0) = (actual > 0.0) then passed <- passed + 1
        elif abs (expected - actual) <= tol * max 1.0 (max (abs expected) (abs actual)) then passed <- passed + 1
        else
            failed <- failed + 1
            eprintfn "FAIL: %s: expected=%.17g actual=%.17g" label expected actual

    // Call all 27 NoAllocSysV functions through real x86-64 System V AMD64 FP ABI!
    checkNear "sin(pi/6)" 0.5 ((fn1 "sin").Invoke(Math.PI / 6.0)) 1e-12
    checkNear "sin(1e20)" (Math.Sin 1e20) ((fn1 "sin").Invoke(1e20)) 1e-12
    checkNear "cos(0)" 1.0 ((fn1 "cos").Invoke(0.0)) 1e-12
    checkNear "cos(1.0)" (Math.Cos 1.0) ((fn1 "cos").Invoke(1.0)) 1e-12
    checkNear "tan(0.5)" (Math.Tan 0.5) ((fn1 "tan").Invoke(0.5)) 1e-12
    checkNear "asin(0.5)" (Math.Asin 0.5) ((fn1 "asin").Invoke(0.5)) 1e-12
    checkNear "acos(0.5)" (Math.Acos 0.5) ((fn1 "acos").Invoke(0.5)) 1e-12
    checkNear "atan(1.0)" (Math.Atan 1.0) ((fn1 "atan").Invoke(1.0)) 1e-12
    checkNear "atan2(3,4)" (Math.Atan2(3.0, 4.0)) ((fn2 "atan2").Invoke(3.0, 4.0)) 1e-12
    checkNear "exp(1.5)" (Math.Exp 1.5) ((fn1 "exp").Invoke(1.5)) 1e-12
    checkNear "expm1(1e-6)" 1.0000005000001665e-6 ((fn1 "expm1").Invoke(1e-6)) 1e-12
    checkNear "log(e)" 1.0 ((fn1 "log").Invoke(Math.E)) 1e-12
    checkNear "log1p(1e-6)" 9.9999950000033314e-7 ((fn1 "log1p").Invoke(1e-6)) 1e-12
    checkNear "log2(1024)" 10.0 ((fn1 "log2").Invoke(1024.0)) 1e-12
    checkNear "log10(1000)" 3.0 ((fn1 "log10").Invoke(1000.0)) 1e-12
    checkNear "pow(2,10)" 1024.0 ((fn2 "pow").Invoke(2.0, 10.0)) 1e-12
    checkNear "pow(-5,2)" 25.0 ((fn2 "pow").Invoke(-5.0, 2.0)) 1e-12
    checkNear "pow(-2,3)" -8.0 ((fn2 "pow").Invoke(-2.0, 3.0)) 1e-12
    checkNear "pow(-2,-2)" 0.25 ((fn2 "pow").Invoke(-2.0, -2.0)) 1e-12
    checkNear "pow(-2,0.5)" Double.NaN ((fn2 "pow").Invoke(-2.0, 0.5)) 0.0
    checkNear "pow(1,Inf) ECMA" Double.NaN ((fn2 "pow").Invoke(1.0, Double.PositiveInfinity)) 0.0
    checkNear "sinh(1.0)" (Math.Sinh 1.0) ((fn1 "sinh").Invoke(1.0)) 1e-12
    checkNear "cosh(1.0)" (Math.Cosh 1.0) ((fn1 "cosh").Invoke(1.0)) 1e-12
    checkNear "tanh(1.0)" (Math.Tanh 1.0) ((fn1 "tanh").Invoke(1.0)) 1e-12
    checkNear "asinh(2.0)" (Math.Asinh 2.0) ((fn1 "asinh").Invoke(2.0)) 1e-12
    checkNear "acosh(2.0)" (Math.Acosh 2.0) ((fn1 "acosh").Invoke(2.0)) 1e-12
    checkNear "atanh(0.5)" (Math.Atanh 0.5) ((fn1 "atanh").Invoke(0.5)) 1e-12
    checkNear "hypot(3,4)" 5.0 ((fn2 "hypot").Invoke(3.0, 4.0)) 1e-12
    checkNear "hypot(1e200,1e200)" (Math.Sqrt 2.0 * 1e200) ((fn2 "hypot").Invoke(1e200, 1e200)) 1e-12
    checkNear "cbrt(-27)" -3.0 ((fn1 "cbrt").Invoke(-27.0)) 1e-12
    checkNear "sqrt(9)" 3.0 ((fn1 "sqrt").Invoke(9.0)) 0.0
    checkNear "floor(-2.3)" -3.0 ((fn1 "floor").Invoke(-2.3)) 0.0
    checkNear "ceil(2.1)" 3.0 ((fn1 "ceil").Invoke(2.1)) 0.0
    checkNear "round(2.6)" 3.0 ((fn1 "round").Invoke(2.6)) 0.0
    checkNear "fmod(5.5,2)" 1.5 ((fn2 "fmod").Invoke(5.5, 2.0)) 1e-12
    checkNear "fmod(1e300,3)" (1e300 % 3.0) ((fn2 "fmod").Invoke(1e300, 3.0)) 1e-12

    printfn "test_stdlib_rbo_native: passed=%d failed=%d (text=%d rodata=%d)" passed failed linked.TextBytes.Length linked.RodataBytes.Length
    if failed > 0 then exit 1
finally
    Native.munmap(addr, unativeint mapLen) |> ignore
