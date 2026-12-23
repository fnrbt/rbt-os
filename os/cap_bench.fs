module CapBench

open UserProcess

[<Literal>]
let private SyscallIters = 1000

[<Literal>]
let private SyscallWarmup = 16

[<Literal>]
let private BlockIters = 1000

[<Literal>]
let private BlockVolBlocks = 128

[<Literal>]
let private BlockPoolTotalBlocks = 256

[<Literal>]
let private PkgIters = 500

[<Literal>]
let private PkgAssetBytes = 1024

[<Literal>]
let private PkgPoolTotalBlocks = 64

[<Literal>]
let private AppCapsIters = 10000

[<Literal>]
let private AppCapsWarmup = 100

let private fail msg =
    putS "[CAP-BENCH] FAIL: "
    putS msg
    nl ()
    false

let private putUsFromNs (ns: int64) =
    let whole = ns / 1000L
    let frac = ns % 1000L
    putdU whole
    putc (int '.')
    if frac < 100L then putc (int '0')
    if frac < 10L then putc (int '0')
    putdU frac

let private shellSort (arr: int64[]) =
    let n = arr.Length
    let mutable gap = n / 2
    while gap > 0 do
        let mutable i = gap
        while i < n do
            let temp = arr.[i]
            let mutable j = i
            while j >= gap && arr.[j - gap] > temp do
                arr.[j] <- arr.[j - gap]
                j <- j - gap
            arr.[j] <- temp
            i <- i + 1
        gap <- gap / 2

let private mibPerSecForBlocks (blocks: int) (totalNs: int64) : int64 =
    let safeNs = if totalNs > 0L then totalNs else 1L
    // blocks * 4096 bytes / 1048576 = blocks / 256 MiB
    (int64 blocks * 1000000000L) / (safeNs * 256L)

let private benchUserProcessSyscall (gate: Ring3Gate) : bool =
    let root = createRootWithGate gate 32 4
    let codeVa = userWindowBase + 0x10000L
    let stackVa = userWindowBase + 0x20000L
    // offset 0..1: syscall (0F 05)
    // offset 2..3: jmp rel8 -4 (EB FC) -> loops back to offset 0
    let code = [| 0x0Fuy; 0x05uy; 0xEBuy; 0xFCuy |]
    let segs = [| { UserVa = codeVa; Pages = 1; Kind = CodeRx; InitialBytes = Some code } |]
    match spawn root segs codeVa stackVa with
    | Error _ ->
        revokeDomain root
        fail "user_process spawn failed"
    | Ok sb ->
        let handler rax _ _ _ _ _ _ = rax + 1L
        let mutable ok = true
        let mutable w = 0
        while ok && w < SyscallWarmup do
            match resumeWithGate gate sb handler with
            | SyscallReturn _ -> ()
            | _ -> ok <- false
            w <- w + 1
        if not ok then
            revokeDomain root
            fail "user_process warmup failed"
        else
            let samples = Array.zeroCreate<int64> SyscallIters
            let mutable i = 0
            while ok && i < SyscallIters do
                let t0 = cycles ()
                let stop = resumeWithGate gate sb handler
                let dt = cycles () - t0
                match stop with
                | SyscallReturn _ ->
                    samples.[i] <- if int64 dt >= 0L then int64 dt else 0L
                | _ ->
                    ok <- false
                i <- i + 1
            revokeDomain root
            if not ok then
                fail "user_process syscall loop faulted"
            else
                shellSort samples
                let medianCyc = samples.[SyscallIters / 2]
                let p90Cyc = samples.[(SyscallIters * 90) / 100]
                let worstCyc = samples.[SyscallIters - 1]
                let medianNs = int64 (cyclesToNs (medianCyc * 1L<tsc>))
                let p90Ns = int64 (cyclesToNs (p90Cyc * 1L<tsc>))
                let worstNs = int64 (cyclesToNs (worstCyc * 1L<tsc>))
                putS "[CAP-BENCH] user_process_syscall iters="; putd SyscallIters
                putS " median_cycles="; putdU medianCyc; putS " median_ns="; putdU medianNs
                putS " p90_cycles="; putdU p90Cyc; putS " p90_ns="; putdU p90Ns
                putS " worst_cycles="; putdU worstCyc; putS " worst_ns="; putdU worstNs
                nl ()
                true

let private benchBlockLease () : bool =
    let backend = BlockLease.createRamBackend BlockPoolTotalBlocks
    match BlockLease.format backend 2 with
    | BlockLease.Err _ -> fail "block_lease format failed"
    | BlockLease.Ok pool ->
        match BlockLease.createVolume pool BlockVolBlocks BlockVolBlocks with
        | BlockLease.Err _ -> fail "block_lease createVolume failed"
        | BlockLease.Ok owner ->
            match BlockLease.delegateSession owner true with
            | BlockLease.Err _ -> fail "block_lease delegateSession failed"
            | BlockLease.Ok sess ->
                let wrBuf = Array.zeroCreate<byte> BlockLease.BlockSize
                let rdBuf = Array.zeroCreate<byte> BlockLease.BlockSize
                let mutable b = 0
                while b < BlockLease.BlockSize do
                    wrBuf.[b] <- byte ((b * 37 + 13) &&& 0xFF)
                    b <- b + 1
                // Warmup block 0
                let mutable ok =
                    match BlockLease.writeBlock sess 0 wrBuf 0 with
                    | BlockLease.Ok () ->
                        match BlockLease.readBlock sess 0 rdBuf 0 with
                        | BlockLease.Ok () -> rdBuf.[0] = wrBuf.[0]
                        | BlockLease.Err _ -> false
                    | BlockLease.Err _ -> false
                if not ok then
                    fail "block_lease warmup failed"
                else
                    let wrStart = cycles ()
                    let mutable i = 0
                    while ok && i < BlockIters do
                        match BlockLease.writeBlock sess (i % BlockVolBlocks) wrBuf 0 with
                        | BlockLease.Ok () -> ()
                        | BlockLease.Err _ -> ok <- false
                        i <- i + 1
                    let wrCycles = cycles () - wrStart
                    let rdStart = cycles ()
                    i <- 0
                    while ok && i < BlockIters do
                        match BlockLease.readBlock sess (i % BlockVolBlocks) rdBuf 0 with
                        | BlockLease.Ok () -> ()
                        | BlockLease.Err _ -> ok <- false
                        i <- i + 1
                    let rdCycles = cycles () - rdStart
                    if not ok || rdBuf.[0] <> wrBuf.[0] then
                        fail "block_lease read/write failed"
                    else
                        let wrNs = int64 (cyclesToNs wrCycles)
                        let rdNs = int64 (cyclesToNs rdCycles)
                        let wrNsPerOp = wrNs / int64 BlockIters
                        let rdNsPerOp = rdNs / int64 BlockIters
                        let wrMib = mibPerSecForBlocks BlockIters wrNs
                        let rdMib = mibPerSecForBlocks BlockIters rdNs
                        putS "[CAP-BENCH] block_lease_write4k iters="; putd BlockIters
                        putS " total_ns="; putdU wrNs
                        putS " ns_per_op="; putdU wrNsPerOp
                        putS " mib_per_s="; putdU wrMib
                        nl ()
                        putS "[CAP-BENCH] block_lease_read4k iters="; putd BlockIters
                        putS " total_ns="; putdU rdNs
                        putS " ns_per_op="; putdU rdNsPerOp
                        putS " mib_per_s="; putdU rdMib
                        nl ()
                        true

let private benchPackages () : bool =
    let backend = BlockLease.createRamBackend PkgPoolTotalBlocks
    match Packages.createStore backend 4 with
    | Packages.Err _ -> fail "packages createStore failed"
    | Packages.Ok store ->
        match Packages.beginStage store "bench-pkg" "1.0.0" Packages.UntrustedArtifact [||] [| "asset.bin" |] with
        | Packages.Err _ -> fail "packages beginStage failed"
        | Packages.Ok st ->
            let asset = Array.zeroCreate<byte> PkgAssetBytes
            let mutable b = 0
            while b < PkgAssetBytes do
                asset.[b] <- byte ((b * 53 + 7) &&& 0xFF)
                b <- b + 1
            match Packages.addAsset st "asset.bin" asset with
            | Packages.Err _ -> fail "packages addAsset failed"
            | Packages.Ok () ->
                match Packages.commitStage st with
                | Packages.Err _ -> fail "packages commitStage failed"
                | Packages.Ok pkgRef ->
                    match Packages.bindProfile store "bench" [| pkgRef |] with
                    | Packages.Err _ -> fail "packages bindProfile failed"
                    | Packages.Ok _ ->
                        match Packages.delegateClosure store "bench" with
                        | Packages.Err _ -> fail "packages delegateClosure failed"
                        | Packages.Ok grant ->
                            let mutable ok = true
                            let mutable checksum = 0
                            // Warmup
                            match Packages.resolve grant "bench-pkg" with
                            | Packages.Err _ -> ok <- false
                            | Packages.Ok view ->
                                match Packages.openAsset view "asset.bin" with
                                | Packages.Err _ -> ok <- false
                                | Packages.Ok data ->
                                    if data.Length <> PkgAssetBytes then ok <- false
                            if not ok then
                                fail "packages warmup failed"
                            else
                                let t0 = cycles ()
                                let mutable i = 0
                                while ok && i < PkgIters do
                                    match Packages.resolve grant "bench-pkg" with
                                    | Packages.Err _ -> ok <- false
                                    | Packages.Ok view ->
                                        match Packages.openAsset view "asset.bin" with
                                        | Packages.Err _ -> ok <- false
                                        | Packages.Ok data ->
                                            if data.Length <> PkgAssetBytes then ok <- false
                                            else checksum <- checksum + int data.[0]
                                    i <- i + 1
                                let dt = cycles () - t0
                                if not ok then
                                    fail "packages resolve+openAsset failed"
                                else
                                    let totalNs = int64 (cyclesToNs dt)
                                    let nsPerOp = totalNs / int64 PkgIters
                                    putS "[CAP-BENCH] packages_resolve_open iters="; putd PkgIters
                                    putS " asset_bytes="; putd PkgAssetBytes
                                    putS " total_ns="; putdU totalNs
                                    putS " ns_per_op="; putdU nsPerOp
                                    putS " us_per_op="; putUsFromNs nsPerOp
                                    putS " check="; putd checksum
                                    nl ()
                                    true

let private benchAppCaps () : bool =
    let port = AppCaps.createPort 16
    let handler _op _gen (payload: byte[]) = AppCaps.Ok payload
    match AppCaps.register port (AppCaps.Custom 1) handler with
    | AppCaps.Err _ -> fail "app_caps register failed"
    | AppCaps.Ok handle ->
        let payload = [| 1uy; 2uy; 3uy; 4uy |]
        let mutable ok = true
        let mutable w = 0
        while ok && w < AppCapsWarmup do
            match AppCaps.invoke port handle 1 payload with
            | AppCaps.Ok _ -> ()
            | AppCaps.Err _ -> ok <- false
            w <- w + 1
        if not ok then
            fail "app_caps warmup failed"
        else
            let t0 = cycles ()
            let mutable i = 0
            while ok && i < AppCapsIters do
                match AppCaps.invoke port handle 1 payload with
                | AppCaps.Ok out ->
                    if out.Length <> payload.Length then ok <- false
                | AppCaps.Err _ -> ok <- false
                i <- i + 1
            let dt = cycles () - t0
            AppCaps.revokeHandle port handle |> ignore
            if not ok then
                fail "app_caps invoke loop failed"
            else
                let totalCyc = int64 dt
                let cycPerOp = totalCyc / int64 AppCapsIters
                let totalNs = int64 (cyclesToNs dt)
                let nsPerOp = totalNs / int64 AppCapsIters
                putS "[CAP-BENCH] app_caps_invoke iters="; putd AppCapsIters
                putS " total_cycles="; putdU totalCyc
                putS " cycles_per_op="; putdU cycPerOp
                putS " total_ns="; putdU totalNs
                putS " ns_per_op="; putdU nsPerOp
                nl ()
                true

let run (gate: Ring3Gate) =
    putS "[CAP-BENCH] START tsc_per_us="; putd tscPerUs; nl ()
    let ok1 = benchUserProcessSyscall gate
    let ok2 = benchBlockLease ()
    let ok3 = benchPackages ()
    let ok4 = benchAppCaps ()
    if ok1 && ok2 && ok3 && ok4 then
        putS "[CAP-BENCH] DONE\n"
    else
        putS "[CAP-BENCH] DONE (WITH FAILURES)\n"
