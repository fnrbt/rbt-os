// The runtime context has a ProcBlock word at offset 224 (os/rt.fs caches its
// per-proc block pointer there): zero at start, owned by the program, never
// touched by the GC or generated code.
let before = ctxRead64 224
ctxWrite64 224 0x12345678
let mutable keep = []
for i in 0 .. 200000 do
    keep <- [i]                      // allocate through several collections
    if i % 1000 = 0 then keep <- i :: keep
let after = ctxRead64 224
if before <> 0 then failwithf "ctx[224] not zero at start: %d" before
if after <> 0x12345678 then failwithf "ctx[224] clobbered: %d" after
printfn "ctx procblock ok"
