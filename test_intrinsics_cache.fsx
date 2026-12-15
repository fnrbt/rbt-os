// Cache-coherency intrinsics: cpuClflush / cpuClflushopt / cpuSfence run fine
// in ring 3, so execute them. cpuWbinvd and the MSR intrinsics are privileged:
// they are only compiled (in a never-called function) so the encodings can be
// checked by disassembling the output.
let buf = Array.zeroCreate<int> 64
let flushAll () =
    let b0 = objAddr buf + 16
    let mutable off = 0
    while off < 512 do
        cpuClflush (b0 + off)
        cpuClflushopt (b0 + off)
        off <- off + 64
    cpuSfence ()
let privileged (x: int) =
    cpuWbinvd ()
    cpuWrmsr 0x277 (cpuRdmsr 0x277 + x)
buf.[3] <- 77
flushAll ()
buf.[5] <- buf.[3] + 1
flushAll ()
if buf.[5] = 78 then printfn "PASS intrinsics_cache"
let keep = if buf.[0] = 12345 then privileged 1 else ()
buf.[5] - 78
