module FSharpDinahLib2

// Second independently compiled `--dynamic-rbo` F# library.
// Loaded dynamically into the LIVE moving-GC heap AFTER probe1 has executed
// and triggered garbage collections. Exercises relocatable literal patching
// (`":"`) into PermStart + litOff and live DynFuncTable growth.

let tagWrap (_recv: int64) (_env: int64) (prefix: string) (body: string) : string =
    prefix + ":" + body + ":" + prefix

let main () : int64 =
    let mutable keep = 0L
    if keep = 1L then
        keep <- int64 (tagWrap 0L 0L "P" "B").Length
    elif keep = 2L then
        keep <- int64 (tagWrap 0L 0L "Q" "C").Length
    keep
