module Gpu.IntelTests

// Gen12 (Intel Xe-LP) backend tests:
//  - disassembly of the Mesa-compiled corpus (tests/intel/corpus/gen) is
//    byte-identical to Mesa's gentool output stored next to each kernel;
//  - every corpus kernel runs on the EU model and matches a CPU reference.
//
// The harness below plays the part of the GT model (track G3): it lays out
// buffers, RENDER_SURFACE_STATEs and a binding table in a sparse GPU VA
// space, builds the CURBE the way anv/iris do for Gfx12.0, and walks the
// thread groups.

open System
open System.IO
open System.Collections.Generic
open System.Text.Json
open Gpu.Intel
open Gpu.Intel.Gen12Emu

// --- sparse GPU memory -----------------------------------------------------

type SparseMemory() =
    let pages = Dictionary<uint64, byte[]>()
    member _.Map (va: uint64) (len: int) =
        let first = va >>> 12
        let last = (va + uint64 len - 1UL) >>> 12
        for p in first .. last do
            if not (pages.ContainsKey p) then pages.[p] <- Array.zeroCreate 4096
    member m.Read (va: uint64, buf: byte[], off: int, len: int) : bool =
        let mutable ok = true
        let mutable i = 0
        while ok && i < len do
            let a = va + uint64 i
            match pages.TryGetValue (a >>> 12) with
            | true, pg ->
                let po = int (a &&& 0xFFFUL)
                let n = min (len - i) (4096 - po)
                Array.blit pg po buf (off + i) n
                i <- i + n
            | _ -> ok <- false
        ok
    member m.Write (va: uint64, buf: byte[], off: int, len: int) : bool =
        let mutable ok = true
        let mutable i = 0
        while ok && i < len do
            let a = va + uint64 i
            match pages.TryGetValue (a >>> 12) with
            | true, pg ->
                let po = int (a &&& 0xFFFUL)
                let n = min (len - i) (4096 - po)
                Array.blit buf (off + i) pg po n
                i <- i + n
            | _ -> ok <- false
        ok
    member m.Put (va: uint64) (data: byte[]) =
        m.Map va data.Length
        m.Write(va, data, 0, data.Length) |> ignore
    member m.Get (va: uint64) (len: int) : byte[] =
        let b = Array.zeroCreate len
        if not (m.Read(va, b, 0, len)) then failwith "unmapped read in test"
        b
    interface IEuMemory with
        member m.Read(va, buf, off, len) = m.Read(va, buf, off, len)
        member m.Write(va, buf, off, len) = m.Write(va, buf, off, len)

// --- corpus location -------------------------------------------------------

/// tests/intel/corpus/<sub>: gen = Gfx12.0 (ADL, 8086:4680), gen125 = Gfx12.5
/// (DG2, 8086:56A5); both compiled by Mesa brw from the same *.comp.
let private corpusDirOf (sub: string) : string =
    let rec walk (d: string) =
        if isNull d then failwithf "could not locate tests/intel/corpus/%s" sub
        let c = Path.Combine(d, "tests", "intel", "corpus", sub)
        if Directory.Exists c then c else walk (Path.GetDirectoryName d)
    let env = Environment.GetEnvironmentVariable "GPU_INTEL_CORPUS"
    if not (String.IsNullOrEmpty env) then Path.Combine(Path.GetDirectoryName env, sub)
    else walk AppContext.BaseDirectory

/// Device the corpus kernels are loaded and run for (gfx12 or gfx125).
let mutable private harnessDev = Gen12Types.gfx12

let private corpusDir () : string = corpusDirOf (if harnessDev.Verx10 >= 125 then "gen125" else "gen")

/// Run f with the harness switched to device `dev`.
let onDev (dev: Gen12Types.DevInfo) (f: unit -> 'a) : 'a =
    let old = harnessDev
    harnessDev <- dev
    try f () finally harnessDev <- old

type KernelInfo = {
    Name: string
    Simd: int
    Bin: byte[]
    LocalSize: int[]
    TotalShared: int
    TotalScratch: int
    UserPushBytes: int
    CrossRegs: int
    PerRegs: int
    CrossDwords: int
    SubgroupIdIndex: int
    /// Gfx12.5: COMPUTE_WALKER Emit Local mask and Walk Order (brw_cs_prog_data).
    GenerateLocalId: int
    WalkOrder: int
}

/// Test hook: transforms a corpus kernel's bytes as it is loaded.
let mutable private kernelPatch : byte[] -> byte[] = id

let loadKernel (name: string) (simd: int) : KernelInfo =
    let dir = corpusDir ()
    let p = Path.Combine(dir, name + ".simd" + string simd)
    let js = JsonDocument.Parse(File.ReadAllText(p + ".json")).RootElement
    let gi (n: string) = js.GetProperty(n).GetInt32()
    let giOr (n: string) (d: int) = match js.TryGetProperty n with | true, v -> v.GetInt32() | _ -> d
    let ls = js.GetProperty("local_size")
    {
        Name = name; Simd = simd
        Bin = kernelPatch (File.ReadAllBytes(p + ".bin"))
        LocalSize = [| ls.[0].GetInt32(); ls.[1].GetInt32(); ls.[2].GetInt32() |]
        TotalShared = gi "total_shared"; TotalScratch = gi "total_scratch"
        UserPushBytes = gi "user_push_bytes"
        CrossRegs = gi "cross_thread_regs"; PerRegs = gi "per_thread_regs"
        CrossDwords = gi "cross_thread_dwords"
        SubgroupIdIndex = gi "subgroup_id_index"
        GenerateLocalId = giOr "generate_local_id" 0
        WalkOrder = giOr "walk_order" 0
    }

// --- dispatch harness --------------------------------------------------------

let private instrBase = 0x1000_0000UL
let private kernelOff = 0x1000UL
let private ssBase = 0x2000_0000UL
let private gsBase = 0x3000_0000UL
let private bufBase = 0x4000_0000UL

type Binding =
    | Buffer of va: uint64 * size: int
    | Image2D of va: uint64 * format: int * width: int * height: int * pitch: int * tile: int

type Dispatch(k: KernelInfo) =
    let mem = SparseMemory()
    let mutable nextBuf = bufBase
    let bindings = List<int * Binding>()
    let mutable push : byte[] = [||]
    let mutable strict = true
    member _.Mem = mem
    member _.Alloc (data: byte[]) : uint64 =
        let va = nextBuf
        let len = max 4096 ((data.Length + 4095) &&& ~~~4095)
        mem.Map va len
        mem.Write(va, data, 0, data.Length) |> ignore
        nextBuf <- nextBuf + uint64 len + 0x10000UL   // guard gap: unmapped
        va
    member d.BindBuffer (bti: int) (data: byte[]) : uint64 =
        let va = d.Alloc data
        bindings.Add((bti, Buffer(va, data.Length)))
        va
    member d.BindImage (bti: int) (format: int) (w: int) (h: int) (bpp: int) (tile: int) (texels: byte[]) : uint64 =
        // texels: linear rows of w*bpp bytes; laid out per tiling
        let pitch = if tile = 3 then ((w * bpp + 127) / 128) * 128 else w * bpp
        let rows = if tile = 3 then ((h + 31) / 32) * 32 else h
        let img = Array.zeroCreate (pitch * rows)
        for y in 0 .. h - 1 do
            for xb in 0 .. w * bpp - 1 do
                let off =
                    if tile = 3 then ((y / 32) * (pitch / 128) + xb / 128) * 4096 + ((xb % 128) / 16) * 512 + (y % 32) * 16 + (xb % 16)
                    else y * pitch + xb
                img.[off] <- texels.[y * w * bpp + xb]
        let va = d.Alloc img
        bindings.Add((bti, Image2D(va, format, w, h, pitch, tile)))
        va
    member _.Push with get () = push and set v = push <- v
    /// Strict SWSB hazard checking (on by default: every kernel we run must
    /// be correctly synchronised for real hardware).
    member _.Strict with get () = strict and set v = strict <- v
    member d.ReadImage (va: uint64) (w: int) (h: int) (bpp: int) (tile: int) : byte[] =
        let pitch = if tile = 3 then ((w * bpp + 127) / 128) * 128 else w * bpp
        let rows = if tile = 3 then ((h + 31) / 32) * 32 else h
        let img = mem.Get va (pitch * rows)
        let out = Array.zeroCreate (w * h * bpp)
        for y in 0 .. h - 1 do
            for xb in 0 .. w * bpp - 1 do
                let off =
                    if tile = 3 then ((y / 32) * (pitch / 128) + xb / 128) * 4096 + ((xb % 128) / 16) * 512 + (y % 32) * 16 + (xb % 16)
                    else y * pitch + xb
                out.[y * w * bpp + xb] <- img.[off]
        out

    member d.Run (groups: int * int * int) : Result<int64, string> =
        // kernel upload (+ the instruction-cache invalidate a driver's
        // PIPE_CONTROL would do)
        mem.Put (instrBase + kernelOff) k.Bin
        invalidateICache ()
        // surface states + binding table
        let rss = Array.zeroCreate 64
        let bt = Array.zeroCreate 256
        for (bti, b) in bindings do
            Array.Clear rss
            let put k (v: uint32) = BitConverter.TryWriteBytes(Span<byte>(rss, 4 * k, 4), v) |> ignore
            match b with
            | Buffer (va, size) ->
                let n = uint32 (max 1 size) - 1u
                put 0 ((4u <<< 29) ||| (511u <<< 18))
                put 2 ((n &&& 0x7Fu) ||| (((n >>> 7) &&& 0x3FFFu) <<< 16))
                put 3 (((n >>> 21) &&& 0x7FFu) <<< 21)
                put 8 (uint32 va); put 9 (uint32 (va >>> 32))
            | Image2D (va, fmt, w, h, pitch, tile) ->
                put 0 ((1u <<< 29) ||| (uint32 fmt <<< 18) ||| (uint32 tile <<< 12))
                put 2 (uint32 (w - 1) ||| (uint32 (h - 1) <<< 16))
                put 3 (uint32 (pitch - 1))
                put 8 (uint32 va); put 9 (uint32 (va >>> 32))
            let ssOff = 0x1000 + 64 * bti
            mem.Put (ssBase + uint64 ssOff) (Array.copy rss)
            BitConverter.TryWriteBytes(Span<byte>(bt, 4 * bti, 4), uint32 ssOff) |> ignore
        mem.Put ssBase bt
        let st = EuState()
        st.InstructionBase <- instrBase
        st.KernelStartOffset <- kernelOff
        st.SurfaceStateBase <- ssBase
        st.GeneralStateBase <- gsBase
        st.BindingTablePointer <- 0u
        st.SimdWidth <- k.Simd
        st.StrictSwsb <- strict
        st.Dev <- harnessDev
        let xehp = harnessDev.Verx10 >= 125
        let groupSize = k.LocalSize.[0] * k.LocalSize.[1] * k.LocalSize.[2]
        let nThreads = (groupSize + k.Simd - 1) / k.Simd
        st.NumberOfThreadsInGpgpuThreadGroup <- nThreads
        st.BarrierEnable <- true
        // SLM: hardware allocates power-of-two sizes >= 1KB
        let mutable slm = 0
        if k.TotalShared > 0 then
            slm <- 1024
            while slm < k.TotalShared do slm <- slm * 2
        st.SharedLocalMemorySize <- slm
        st.CrossThreadConstantDataReadLength <- k.CrossRegs
        st.ConstantUrbEntryReadLength <- k.PerRegs
        let mutable scratchSurf = 0u
        if k.TotalScratch > 0 then
            let mutable n = 0
            while (1024 <<< n) < k.TotalScratch do n <- n + 1
            st.PerThreadScratchSpace <- n
            st.ScratchSpaceBasePointer <- 0x10_0000UL
            mem.Map (gsBase + st.ScratchSpaceBasePointer) (nThreads * (1024 <<< n))
            if xehp then
                // Gfx12.5: a SURFTYPE_SCRATCH RAW surface whose pitch is the
                // per-thread size (isl_buffer_fill_state with is_scratch),
                // located by CFE_STATE Scratch Space Buffer
                let per = 1024 <<< n
                let ssOff = 0x8000
                let rs = Array.zeroCreate 64
                let put k (v: uint32) = BitConverter.TryWriteBytes(Span<byte>(rs, 4 * k, 4), v) |> ignore
                let ne = uint32 nThreads - 1u
                put 0 ((6u <<< 29) ||| (511u <<< 18))
                put 2 ((ne &&& 0x7Fu) ||| (((ne >>> 7) &&& 0x3FFFu) <<< 16))
                put 3 ((((ne >>> 21) &&& 0x7FFu) <<< 21) ||| uint32 (per - 1))
                let va = gsBase + st.ScratchSpaceBasePointer
                put 8 (uint32 va); put 9 (uint32 (va >>> 32))
                mem.Put (ssBase + uint64 ssOff) rs
                scratchSurf <- uint32 ssOff >>> 6
        // CURBE: cross-thread push data, then a per-thread block per thread
        let curbe = Array.zeroCreate ((k.CrossRegs + nThreads * k.PerRegs) * 32)
        Array.blit push 0 curbe 0 (min push.Length (k.CrossRegs * 32))
        if k.SubgroupIdIndex >= 0 && k.PerRegs > 0 then
            for t in 0 .. nThreads - 1 do
                let off = k.CrossRegs * 32 + t * k.PerRegs * 32 + 4 * (k.SubgroupIdIndex - k.CrossDwords)
                BitConverter.TryWriteBytes(Span<byte>(curbe, off, 4), uint32 t) |> ignore
        let (gx, gy, gz) = groups
        let mutable total = 0L
        let mutable err = None
        for z in 0 .. gz - 1 do
            for y in 0 .. gy - 1 do
                for x in 0 .. gx - 1 do
                    if err.IsNone then
                        let threads =
                            Array.init nThreads (fun t ->
                                let grf =
                                    if xehp then
                                        let ind = Array.zeroCreate (k.CrossRegs * 32)
                                        Array.blit push 0 ind 0 (min push.Length ind.Length)
                                        let d : Gen12Payload.XeHpDispatch =
                                            { Simd = k.Simd; LocalSize = k.LocalSize; EmitLocal = k.GenerateLocalId
                                              WalkOrder = k.WalkOrder; TileY32bpe = false
                                              InlineData = Array.zeroCreate 32
                                              Indirect = ind; ScratchSpaceBuffer = scratchSurf }
                                        Gen12Payload.computeThreadGrf125 d (uint32 x) (uint32 y) (uint32 z) t
                                    else Gen12Payload.computeThreadGrf st (uint32 x) (uint32 y) (uint32 z) t curbe
                                { Grf = grf; ChannelMask = Gen12Payload.channelMask k.Simd groupSize t })
                        match runThreadGroup (mem :> IEuMemory) st threads 50_000_000L with
                        | Completed n -> total <- total + n
                        | Fault f -> err <- Some (sprintf "fault va=0x%x write=%b size=%d ip=0x%x thread=%d: %s" f.Va f.IsWrite f.Size f.Ip f.Thread f.Message)
                        | Unsupported (ip, m) -> err <- Some (sprintf "unsupported at ip=0x%x (+0x%x): %s" ip (ip - instrBase - kernelOff) m)
                        | StepLimit n -> err <- Some (sprintf "step limit / hang after %d instructions" n)
        match err with
        | Some e -> Error e
        | None -> Ok total

// --- byte helpers ----------------------------------------------------------

let private u32s (a: uint32[]) = let b = Array.zeroCreate (a.Length * 4) in Buffer.BlockCopy(a, 0, b, 0, b.Length); b
let private i32s (a: int[]) = let b = Array.zeroCreate (a.Length * 4) in Buffer.BlockCopy(a, 0, b, 0, b.Length); b
let private f32s (a: float32[]) = let b = Array.zeroCreate (a.Length * 4) in Buffer.BlockCopy(a, 0, b, 0, b.Length); b
let private u64s (a: uint64[]) = let b = Array.zeroCreate (a.Length * 8) in Buffer.BlockCopy(a, 0, b, 0, b.Length); b
let private toU32 (b: byte[]) = Array.init (b.Length / 4) (fun i -> BitConverter.ToUInt32(b, 4 * i))
let private toI32 (b: byte[]) = Array.init (b.Length / 4) (fun i -> BitConverter.ToInt32(b, 4 * i))
let private toF32 (b: byte[]) = Array.init (b.Length / 4) (fun i -> BitConverter.ToSingle(b, 4 * i))
let private toU64 (b: byte[]) = Array.init (b.Length / 8) (fun i -> BitConverter.ToUInt64(b, 8 * i))

let private rng (seed: int) = Random(seed)

let private checkU32 (what: string) (exp: uint32[]) (got: uint32[]) : Result<unit, string> =
    let mutable r = Ok ()
    for i in 0 .. exp.Length - 1 do
        if r = Ok () && exp.[i] <> got.[i] then r <- Error (sprintf "%s[%d]: expected 0x%08x got 0x%08x" what i exp.[i] got.[i])
    r

let private checkF32 (what: string) (tol: float32) (exp: float32[]) (got: float32[]) : Result<unit, string> =
    let mutable r = Ok ()
    for i in 0 .. exp.Length - 1 do
        let e = exp.[i]
        let g = got.[i]
        let ok = (Single.IsNaN e && Single.IsNaN g) || e = g || MathF.Abs(e - g) <= tol * MathF.Max(1.0f, MathF.Abs e)
        if r = Ok () && not ok then r <- Error (sprintf "%s[%d]: expected %g got %g" what i e g)
    r

let private bind (r: Result<'a, string>) (f: 'a -> Result<unit, string>) = match r with Ok v -> f v | Error e -> Error e

// --- per-kernel runs + CPU references ----------------------------------------

let private runVadd (simd: int) () =
    let k = loadKernel "vadd" simd
    let n = 1000
    let r = rng 1
    let a = Array.init 1024 (fun _ -> float32 (r.NextDouble() * 100.0 - 50.0))
    let b = Array.init 1024 (fun _ -> float32 (r.NextDouble() * 100.0 - 50.0))
    let d = Dispatch(k)
    d.BindBuffer 0 (f32s a) |> ignore
    d.BindBuffer 1 (f32s b) |> ignore
    let cva = d.BindBuffer 2 (f32s (Array.create 1024 -1.0f))
    d.Push <- u32s [| uint32 n |]
    bind (d.Run ((n + 63) / 64, 1, 1)) (fun _ ->
        let c = toF32 (d.Mem.Get cva 4096)
        let exp = Array.init 1024 (fun i -> if i < n then a.[i] + b.[i] else -1.0f)
        checkF32 "c" 0.0f exp c)

let private runSaxpyLoop (simd: int) () =
    let k = loadKernel "saxpy_loop" simd
    let n, stride, limit = 500, 64, 5
    let av = 1.5f
    let r = rng 2
    let x = Array.init 512 (fun _ -> float32 (r.Next(-1000, 1000)) / 8.0f)
    let y = Array.init 512 (fun _ -> float32 (r.Next(-1000, 1000)) / 8.0f)
    let d = Dispatch(k)
    d.BindBuffer 0 (f32s x) |> ignore
    let yva = d.BindBuffer 1 (f32s y)
    d.Push <- Array.concat [ f32s [| av |]; u32s [| uint32 n; uint32 stride; uint32 limit |] ]
    bind (d.Run (2, 1, 1)) (fun _ ->
        let got = toF32 (d.Mem.Get yva 2048)
        let exp = Array.copy y
        for gid in 0 .. 63 do
            let mutable i = gid
            let mutable iter = 0
            let mutable fin = false
            while not fin && i < n do
                iter <- iter + 1
                if iter > limit then fin <- true
                elif i &&& 3 = 3 then i <- i + stride
                else
                    exp.[i] <- MathF.FusedMultiplyAdd(av, x.[i], exp.[i])
                    i <- i + stride
        checkF32 "y" 0.0f exp got)

let private runIntops (simd: int) () =
    let k = loadKernel "intops" simd
    let cnt = 64
    let r = rng 3
    let a = Array.init cnt (fun i -> if i < 4 then i else r.Next(0, 2_000_000_000))
    let b = Array.init cnt (fun i -> if i < 4 then uint32 i else uint32 (r.NextInt64(0L, 0x1_0000_0000L)))
    let d = Dispatch(k)
    d.BindBuffer 0 (i32s a) |> ignore
    d.BindBuffer 1 (u32s b) |> ignore
    let ova = d.BindBuffer 2 (Array.zeroCreate (cnt * 4))
    bind (d.Run (cnt / 16, 1, 1)) (fun _ ->
        let got = toU32 (d.Mem.Get ova (cnt * 4))
        let findMSB (v: int) = if v = 0 || v = -1 then -1 else 31 - System.Numerics.BitOperations.LeadingZeroCount(uint32 (if v < 0 then ~~~v else v))
        let findLSB (v: int) = if v = 0 then -1 else System.Numerics.BitOperations.TrailingZeroCount v
        let rev (v: uint32) = let mutable x = v in let mutable o = 0u in (for _ in 0 .. 31 do (o <- (o <<< 1) ||| (x &&& 1u); x <- x >>> 1)); o
        let exp =
            Array.init cnt (fun i ->
                let x = a.[i]
                let y = b.[i]
                let mutable rr = 0
                rr <- rr + x / 7
                rr <- rr + x % 5
                rr <- rr ^^^ (int (y >>> 3) ||| (x <<< 2))
                rr <- rr + (max x -3) + (min (int y) 9) + abs x
                rr <- rr + System.Numerics.BitOperations.PopCount y + findMSB x + findLSB (int y) + int (rev y >>> 28)
                let bfe = ((x >>> 3) <<< 27) >>> 27
                let bfi = (y &&& ~~~(7u <<< 4)) ||| ((5u &&& 7u) <<< 4)
                rr <- rr + bfe + int bfi
                let p = uint64 y * 0x9e3779b9UL
                rr <- rr + int (uint32 (p >>> 32) ^^^ uint32 p)
                rr <- rr + int (y / 13u) + int (y % 11u)
                uint32 rr)
        checkU32 "o" exp got)

let private runFloatmath (simd: int) () =
    let k = loadKernel "floatmath" simd
    let cnt = 64
    let r = rng 4
    let a = Array.init cnt (fun _ -> float32 (r.NextDouble() * 20.0 - 10.0))
    let d = Dispatch(k)
    d.BindBuffer 0 (f32s a) |> ignore
    let ova = d.BindBuffer 1 (Array.zeroCreate (cnt * 16))
    bind (d.Run (cnt / 16, 1, 1)) (fun _ ->
        let got = toF32 (d.Mem.Get ova (cnt * 16))
        let exp =
            Array.init (cnt * 4) (fun j ->
                let x = a.[j / 4]
                match j % 4 with
                | 0 -> MathF.Sqrt(abs x) + 1.0f / MathF.Sqrt(abs x + 1.0f) + MathF.Pow(2.0f, x * 0.1f) + MathF.Log2(abs x + 2.0f)
                | 1 -> MathF.Sin x * MathF.Cos x + MathF.Pow(abs x + 1.0f, 1.5f) + 1.0f / (x + 3.5f)
                | 2 -> (x - MathF.Floor x) + MathF.Floor x + MathF.Ceiling x + MathF.Round(x, MidpointRounding.ToEven) + MathF.Truncate x + float32 (sign x)
                | _ -> Math.Clamp(x, 0.0f, 1.0f) + (x * 0.75f + 2.0f * 0.25f) + (x * x + 1.0f) + float32 (int (x * 3.0f)) + float32 (uint32 (abs x)))
        // the t column has sin*cos (each within 0.0008 absolute on Gen12)
        // and pow = exp2(y*log2(x)): the PRM's math precision, not exact
        let pick c (arr: float32[]) = Array.init cnt (fun i -> arr.[4 * i + c])
        [ 0; 1; 2; 3 ]
        |> List.map (fun c -> checkF32 (sprintf "o.%c" "stuv".[c]) (if c = 1 then 2e-3f else 1e-4f) (pick c exp) (pick c got))
        |> List.tryFind (fun x -> x <> Ok ()) |> Option.defaultValue (Ok ()))

let private runReduce (simd: int) () =
    let k = loadKernel "reduce_slm" simd
    let groups = 4
    let r = rng 5
    let a = Array.init (groups * 64) (fun _ -> uint32 (r.Next()))
    let d = Dispatch(k)
    d.BindBuffer 0 (u32s a) |> ignore
    let ova = d.BindBuffer 1 (Array.zeroCreate (groups * 4))
    bind (d.Run (groups, 1, 1)) (fun _ ->
        let got = toU32 (d.Mem.Get ova (groups * 4))
        let exp = Array.init groups (fun g -> Array.fold (fun s v -> s + v) 0u a.[g * 64 .. g * 64 + 63])
        checkU32 "o" exp got)

let private runAtomics (simd: int) () =
    let k = loadKernel "atomics" simd
    let groups = 3
    let n = groups * 32
    let r = rng 6
    let a = Array.init n (fun _ -> uint32 (r.Next(0, 5000)))
    let d = Dispatch(k)
    d.BindBuffer 0 (u32s a) |> ignore
    let init = [| 0u; 0xFFFFFFFFu; 0u; 0xFFFFFFFFu; 0u; 0u; 0u; 0u; uint32 Int32.MaxValue; uint32 Int32.MinValue; 0u; 0u |]
    let cva = d.BindBuffer 1 (u32s init)
    let ova = d.BindBuffer 2 (Array.zeroCreate ((1024 + 16) * 4))
    bind (d.Run (groups, 1, 1)) (fun _ ->
        let c = toU32 (d.Mem.Get cva 48)
        let o = toU32 (d.Mem.Get ova ((1024 + 16) * 4))
        let exp = Array.copy init
        exp.[0] <- Array.fold (fun s v -> s + v) 0u a
        exp.[1] <- Array.min a
        exp.[2] <- Array.max a
        exp.[3] <- a |> Array.fold (fun s v -> s &&& (v ||| 0xFFFF0000u)) 0xFFFFFFFFu
        exp.[4] <- a |> Array.fold (fun s v -> s ||| (v &&& 0xFFu)) 0u
        exp.[5] <- a |> Array.fold (fun s v -> s ^^^ v) 0u
        exp.[8] <- uint32 (a |> Array.map (fun v -> int v - 100) |> Array.min)
        exp.[9] <- uint32 (a |> Array.map (fun v -> int v - 100) |> Array.max)
        let hist = Array.zeroCreate 16
        for v in a do hist.[int (v &&& 15u)] <- hist.[int (v &&& 15u)] + 1u
        let r1 = checkU32 "cnt" [| for i in 0 .. 5 -> exp.[i] |] c.[0 .. 5]
        let r2 = checkU32 "icnt" exp.[8 .. 9] c.[8 .. 9]
        let r3 = checkU32 "hist" hist o.[1024 .. 1039]
        let r4 = if Array.contains (c.[6] - 1u) a then Ok () else Error (sprintf "compswap result 0x%x not v+1" c.[6])
        let r5 = if Array.contains c.[7] a then Ok () else Error "exchange result not an input"
        [ r1; r2; r3; r4; r5 ] |> List.tryFind (fun x -> x <> Ok ()) |> Option.defaultValue (Ok ()))

let private runBda (simd: int) () =
    let k = loadKernel "bda" simd
    let n = 45
    let r = rng 7
    let src = Array.init 64 (fun _ -> float32 (r.Next(-100, 100)) / 4.0f)
    let d = Dispatch(k)
    let sva = d.Alloc (f32s src)
    let dva = d.Alloc (f32s (Array.create 64 7.0f))
    let cva = d.Alloc (Array.zeroCreate 16)
    d.Push <- Array.concat [ u64s [| sva; dva; cva |]; u32s [| uint32 n |] ]
    bind (d.Run (4, 1, 1)) (fun _ ->
        let got = toF32 (d.Mem.Get dva 256)
        let exp = Array.init 64 (fun i -> if i < n then src.[i] * 2.0f + 1.0f else 7.0f)
        match checkF32 "dst" 0.0f exp got with
        | Error e -> Error e
        | Ok () -> checkU32 "ctr" [| uint32 n |] (toU32 (d.Mem.Get cva 4)))

let private runScratch (simd: int) () =
    let k = loadKernel "scratch" simd
    let cnt = 32
    let r = rng 8
    let a = Array.init 1024 (fun _ -> uint32 (r.Next()))
    let d = Dispatch(k)
    d.BindBuffer 0 (u32s a) |> ignore
    let ova = d.BindBuffer 1 (Array.zeroCreate (cnt * 4))
    bind (d.Run (cnt / 16, 1, 1)) (fun _ ->
        let got = toU32 (d.Mem.Get ova (cnt * 4))
        let exp =
            Array.init cnt (fun i ->
                let arr = Array.init 200 (fun kk -> a.[(i + kk) &&& 1023] * uint32 kk)
                let mutable acc = 0u
                for kk in 0u .. 63u do acc <- acc + arr.[int ((acc + kk * 7u) % 200u)]
                acc)
        checkU32 "o" exp got)

let private runImage (simd: int) () =
    let k = loadKernel "image" simd
    let w, h = 16, 16
    let r = rng 9
    let src = Array.init (w * h) (fun _ -> float32 (r.Next(-100, 100)) / 8.0f)
    let d = Dispatch(k)
    d.BindImage 0 216 w h 4 3 (f32s src) |> ignore            // R32_FLOAT, Y-tiled
    let dva = d.BindImage 1 216 w h 4 0 (Array.zeroCreate (w * h * 4))   // linear
    let cva = d.BindImage 2 215 4 4 4 0 (Array.zeroCreate 64)  // R32_UINT
    bind (d.Run (w / 8, h / 8, 1)) (fun _ ->
        let got = toF32 (d.ReadImage dva w h 4 0)
        let exp = src |> Array.map (fun v -> v * 0.5f + 1.0f)
        match checkF32 "dst" 0.0f exp got with
        | Error e -> Error e
        | Ok () -> checkU32 "cnt" [| uint32 (w * h) |] [| (toU32 (d.ReadImage cva 4 4 4 0)).[0] |])

let private runSubgroup (simd: int) () =
    let k = loadKernel "subgroup" simd
    let groups = 2
    let n = groups * 64
    let r = rng 10
    let a = Array.init n (fun _ -> uint32 (r.Next(0, 1 <<< 20)))
    let d = Dispatch(k)
    d.BindBuffer 0 (u32s a) |> ignore
    let ova = d.BindBuffer 1 (Array.zeroCreate (n * 16))
    bind (d.Run (groups, 1, 1)) (fun _ ->
        let got = toU32 (d.Mem.Get ova (n * 16))
        let exp = Array.zeroCreate (n * 4)
        for i in 0 .. n - 1 do
            let local = i % 64
            let sgBase = i - (local % simd)
            let lane = local % simd
            let sg = [| for j in 0 .. simd - 1 -> a.[sgBase + j] |]
            let s = Array.fold (fun s v -> s + v) 0u sg
            let p = Array.fold (fun s v -> s + v) 0u sg.[0 .. lane - 1]
            let mutable ballot = 0u
            for j in 0 .. simd - 1 do if sg.[j] &&& 1u = 1u then ballot <- ballot ||| (1u <<< j)
            let sh = sg.[(lane + 1) % simd]
            let m = Array.max sg ^^^ sg.[0]
            exp.[4 * i] <- s
            exp.[4 * i + 1] <- p
            exp.[4 * i + 2] <- ballot + uint32 (System.Numerics.BitOperations.PopCount ballot)
            exp.[4 * i + 3] <- sh + m + uint32 (local / simd)
        checkU32 "o" exp got)

let private runHalf (simd: int) () =
    let k = loadKernel "half" simd
    let cnt = 64
    let r = rng 11
    let a = Array.init cnt (fun _ -> Half.op_Explicit (float32 (r.Next(-64, 64)) / 8.0f) : Half)
    let ab = Array.zeroCreate (cnt * 2)
    for i in 0 .. cnt - 1 do BitConverter.TryWriteBytes(Span<byte>(ab, 2 * i, 2), BitConverter.HalfToUInt16Bits a.[i]) |> ignore
    let d = Dispatch(k)
    d.BindBuffer 0 ab |> ignore
    d.BindBuffer 1 (Array.zeroCreate (cnt * 2)) |> ignore
    let ova = d.BindBuffer 2 (Array.zeroCreate (cnt * 2))
    bind (d.Run (cnt / 16, 1, 1)) (fun _ ->
        let gb = d.Mem.Get ova (cnt * 2)
        let got = Array.init cnt (fun i -> float32 (BitConverter.UInt16BitsToHalf(BitConverter.ToUInt16(gb, 2 * i))))
        let exp =
            Array.init cnt (fun i ->
                let x = float32 a.[i]
                x * 1.5f + 0.25f - abs x / (x + 4.0f))
        checkF32 "o" 4e-3f exp got)

let private runInt64 (simd: int) () =
    let k = loadKernel "int64" simd
    let cnt = 64
    let r = rng 12
    let a = Array.init cnt (fun _ -> uint64 (r.NextInt64()) * 3UL + uint64 (r.Next()))
    let d = Dispatch(k)
    d.BindBuffer 0 (u64s a) |> ignore
    let ova = d.BindBuffer 1 (Array.zeroCreate (cnt * 8))
    bind (d.Run (cnt / 16, 1, 1)) (fun _ ->
        let got = toU64 (d.Mem.Get ova (cnt * 8))
        let mutable res = Ok ()
        for i in 0 .. cnt - 1 do
            let x = a.[i]
            let y = x * 0x9E3779B97F4A7C15UL + (x >>> 17) - (x <<< 5)
            let e = y ^^^ (y / 3UL + uint64 i)
            if res = Ok () && got.[i] <> e then res <- Error (sprintf "o[%d]: expected 0x%x got 0x%x" i e got.[i])
        res)

let private runUboSwitch (simd: int) () =
    let k = loadKernel "ubo_switch" simd
    let cnt = 64
    let r = rng 13
    let kv = Array.init 64 (fun _ -> float32 (r.Next(-40, 40)) / 16.0f)
    let runMode (mode: uint32) =
        let ubo = Array.concat [ f32s kv; u32s [| mode; 0u; 0u; 0u |] ]
        let d = Dispatch(k)
        d.BindBuffer 0 ubo |> ignore
        let ova = d.BindBuffer 1 (Array.zeroCreate (cnt * 16))
        bind (d.Run (cnt / 16, 1, 1)) (fun _ ->
            let got = toF32 (d.Mem.Get ova (cnt * 16))
            let exp = Array.zeroCreate (cnt * 4)
            for i in 0 .. cnt - 1 do
                let rv = Array.init 4 (fun c -> kv.[4 * (i &&& 15) + c])
                let o =
                    match mode + uint32 (i &&& 3) with
                    | 0u -> rv |> Array.map (fun v -> v * 2.0f)
                    | 1u -> [| rv.[3]; rv.[2]; rv.[1]; rv.[0] |]
                    | 2u -> if rv.[0] > 0.5f then rv |> Array.map (fun v -> v + 1.0f) else rv |> Array.map (fun v -> v - 1.0f)
                    | _ -> rv |> Array.map (fun v -> if v < 0.0f then v else MathF.Sqrt v)
                Array.blit o 0 exp (4 * i) 4
            // sqrt is within 1 ULP on Gen12 (PRM), everything else exact
            checkF32 ("o(mode " + string mode + ")") 1.2e-7f exp got)
    [ 0u; 1u; 5u ] |> List.map runMode |> List.tryFind (fun x -> x <> Ok ()) |> Option.defaultValue (Ok ())

let private runMatmul (simd: int) () =
    let k = loadKernel "matmul_tile" simd
    let n = 16
    let r = rng 14
    let a = Array.init (n * n) (fun _ -> float32 (r.Next(-8, 8)) / 4.0f)
    let b = Array.init (n * n) (fun _ -> float32 (r.Next(-8, 8)) / 4.0f)
    let d = Dispatch(k)
    d.BindBuffer 0 (f32s a) |> ignore
    d.BindBuffer 1 (f32s b) |> ignore
    let cva = d.BindBuffer 2 (Array.zeroCreate (n * n * 4))
    d.Push <- u32s [| uint32 n |]
    bind (d.Run (n / 8, n / 8, 1)) (fun _ ->
        let got = toF32 (d.Mem.Get cva (n * n * 4))
        let exp = Array.init (n * n) (fun idx ->
            let row = idx / n
            let col = idx % n
            let mutable acc = 0.0f
            for kk in 0 .. n - 1 do acc <- acc + a.[row * n + kk] * b.[kk * n + col]
            acc)
        checkF32 "c" 0.0f exp got)

// --- disassembly corpus ------------------------------------------------------

let private testCorpusDisasmOf (dev: Gen12Types.DevInfo) (dir: string) : Result<unit, string> =
    let bins = Directory.GetFiles(dir, "*.bin") |> Array.sort
    if bins.Length < 40 then Error (sprintf "corpus too small (%d kernels)" bins.Length)
    else
        let mutable res = Ok ()
        for b in bins do
            if res = Ok () then
                let refText =
                    File.ReadAllLines(Path.ChangeExtension(b, ".dis"))
                    |> Array.filter (fun l -> not (l.StartsWith "    ERROR: "))
                    |> fun ls -> String.Join("\n", ls) + "\n"
                let ours = Gen12Print.disassemble dev Gen12Print.PrintFlags.None (File.ReadAllBytes b)
                if ours <> refText then
                    let rl = refText.Split('\n')
                    let ol = ours.Split('\n')
                    let mutable i = 0
                    while i < rl.Length && i < ol.Length && rl.[i] = ol.[i] do i <- i + 1
                    let line (a: string[]) = if i < a.Length then a.[i] else "<eof>"
                    res <- Error (sprintf "%s line %d:\n  mesa: %s\n  ours: %s" (Path.GetFileName b) (i + 1) (line rl) (line ol))
        res

let private testCorpusDisasm () = testCorpusDisasmOf Gen12Types.gfx12 (corpusDir ())
let private testCorpusDisasm125 () = testCorpusDisasmOf Gen12Types.gfx125 (corpusDirOf "gen125")

/// Every corpus instruction re-encodes to its exact (uncompacted) bits.
let private testCorpusReencodeOf (dev: Gen12Types.DevInfo) (dir: string) : Result<unit, string> =
    let mutable res = Ok ()
    let mutable count = 0
    for b in Directory.GetFiles(dir, "*.bin") |> Array.sort do
        let bytes = File.ReadAllBytes b
        let (raws, layouts) = Gen12Decode.uncompactProgram dev bytes 0 bytes.Length true
        for k in 0 .. raws.Length - 1 do
            if res = Ok () then
                let (w0, w1) = raws.[k]
                let errs = List<string>()
                let inst = Gen12Decode.decodeInst dev w0 w1 errs
                let (e0, e1) = Gen12Encode.encodeInst inst
                count <- count + 1
                // NOP carries only the common header; the remaining bits of a
                // (compacted) Mesa NOP are table filler with no meaning.
                let isNop = Gen12Decode.Ops.format inst.Op = Gen12Types.Format.Nop
                let m0 = if isNop then 0x7FFFFFFFFUL else ~~~0UL
                let m1 = if isNop then 0UL else ~~~0UL
                if (e0 &&& m0, e1 &&& m1) <> (w0 &&& m0, w1 &&& m1) then
                    res <- Error (sprintf "%s @0x%x: %s  raw %016x_%016x  enc %016x_%016x (diff %016x_%016x)"
                                    (Path.GetFileName b) layouts.[k].Offset
                                    ((Gen12Print.printInst dev Gen12Print.PrintFlags.None inst).Trim())
                                    w1 w0 e1 e0 (w1 ^^^ e1) (w0 ^^^ e0))
    match res with
    | Ok () when count < 1000 -> Error "too few instructions"
    | r -> r

let private testCorpusReencode () = testCorpusReencodeOf Gen12Types.gfx12 (corpusDir ())
let private testCorpusReencode125 () = testCorpusReencodeOf Gen12Types.gfx125 (corpusDirOf "gen125")

let private tests0 : (string * (int -> unit -> Result<unit, string>)) list =
    [ ("vadd", runVadd); ("saxpy_loop", runSaxpyLoop); ("intops", runIntops)
      ("floatmath", runFloatmath); ("reduce_slm", runReduce); ("atomics", runAtomics)
      ("bda", runBda); ("scratch", runScratch); ("image", runImage)
      ("subgroup", runSubgroup); ("half", runHalf); ("int64", runInt64)
      ("ubo_switch", runUboSwitch); ("matmul_tile", runMatmul) ]

/// `gpu trace-gen12 <kernel> <simd>`: run one corpus kernel test, tracing
/// thread 0 of each group to stderr.
let traceKernel (name: string) (simd: int) : int =
    let mutable n = 0
    let mutable last : Gen12Types.Inst = null
    Gen12Emu.traceHook <- Action<int, uint64, Gen12Types.Inst>(fun t ip inst ->
        last <- inst
        if t = 0 && n < 4000 then
            n <- n + 1
            eprintf "%5x  %s" (ip - instrBase - kernelOff) (Gen12Print.printInst Gen12Types.gfx12 Gen12Print.PrintFlags.None inst))
    Gen12Emu.grfHook <- Action<int, byte[]>(fun t grf ->
        if t = 0 && n < 4000 && not (isNull last) && last.Dst.File = Gen12Types.File.Grf && not last.Dst.Indirect then
            let r = last.Dst.Nr
            let regs = if last.ExecSize * Gen12Types.Ty.sizeBytes last.Dst.Type > 32 then 2 else 1
            for k in 0 .. regs - 1 do
                if r + k < 128 then
                    eprintf "         r%d:" (r + k)
                    for d in 0 .. 7 do eprintf " %08x" (BitConverter.ToUInt32(grf, (r + k) * 32 + 4 * d))
                    eprintfn "")
    let f = tests0 |> List.find (fun (k, _) -> k = name) |> snd
    let r = f simd ()
    Gen12Emu.traceHook <- null
    Gen12Emu.grfHook <- null
    match r with
    | Ok () -> printfn "ok"; 0
    | Error e -> printfn "FAIL: %s" e; 1

/// Remove every SWSB *wait* from a program in place (compacted or not: the
/// SWSB byte is bits 15:8 in both forms), keeping the SBID *sets* of
/// send/math. Real hardware would then read stale registers.
let stripSwsbWaits (bytes: byte[]) : byte[] =
    let b = Array.copy bytes
    for l in Gen12Decode.scanLayout b 0 b.Length do
        let op = Gen12Decode.Ops.hwToOp.[int b.[l.Offset] &&& 0x7F]
        let sw = int b.[l.Offset + 1]
        b.[l.Offset + 1] <-
            if Gen12Decode.isUnordered op && sw &&& 0x80 <> 0 then byte (0x40 ||| (sw &&& 0xF))
            elif Gen12Decode.isUnordered op && sw &&& 0x70 = 0x40 then byte sw
            else 0uy
    b

/// Strip the SWSB wait of the single instruction at byte offset `at`.
let private stripOneWait (at: int) (bytes: byte[]) : byte[] =
    let b = Array.copy bytes
    let op = Gen12Decode.Ops.hwToOp.[int b.[at] &&& 0x7F]
    let sw = int b.[at + 1]
    b.[at + 1] <-
        if Gen12Decode.isUnordered op && sw &&& 0x80 <> 0 then byte (0x40 ||| (sw &&& 0xF))
        elif Gen12Decode.isUnordered op && sw &&& 0x70 = 0x40 then byte sw
        else 0uy
    b

/// For every SWSB wait in every corpus kernel at `simd`, strip just that
/// wait and see whether strict mode reports a hazard. Prints a table; the
/// waits that are not detected are ones the executed inputs make redundant
/// (paths not taken, producers already complete) or that guard state we do
/// not track (flags, accumulator, ARF).
let swsbSweep (simd: int) : int =
    let mutable totalW = 0
    let mutable totalD = 0
    for (name, f) in tests0 do
        let k = loadKernel name simd
        let waits =
            [ for l in Gen12Decode.scanLayout k.Bin 0 k.Bin.Length do
                let op = Gen12Decode.Ops.hwToOp.[int k.Bin.[l.Offset] &&& 0x7F]
                let sw = int k.Bin.[l.Offset + 1]
                let isWait = if Gen12Decode.isUnordered op then sw &&& 0x80 <> 0 || (sw <> 0 && sw &&& 0x70 <> 0x40) else sw <> 0
                if isWait then yield l.Offset ]
        let mutable det = 0
        for at in waits do
            kernelPatch <- stripOneWait at
            match (try f simd () with ex -> Error ex.Message) with
            | Error e when e.Contains "SWSB hazard" -> det <- det + 1
            | _ ->
                if Environment.GetEnvironmentVariable "SWSB_SWEEP_VERBOSE" = "1" then
                    let w0 = BitConverter.ToUInt64(k.Bin, at)
                    let len = if Gen12Decode.isCompact w0 then 8 else 16
                    let one = Array.sub k.Bin at len
                    eprintf "  undetected @0x%x: %s" at (Gen12Print.disassemble Gen12Types.gfx12 Gen12Print.PrintFlags.None one)
            kernelPatch <- id
        totalW <- totalW + waits.Length
        totalD <- totalD + det
        printfn "%-14s simd%-2d waits %4d  detected-when-stripped %4d" name simd waits.Length det
    printfn "total waits %d, detected %d (%.0f%%)" totalW totalD (100.0 * float totalD / float (max 1 totalW))
    0

/// Strict SWSB sensitivity: every corpus kernel with its waits stripped
/// must be reported as a hazard (unstripped, all pass strict mode above).
let private testStrictSwsbCatchesStrippedWaits () : Result<unit, string> =
    let mutable res = Ok ()
    let mutable n = 0
    try
        kernelPatch <- stripSwsbWaits
        for (name, f) in tests0 do
            for simd in [ 8; 16; 32 ] do
                if res = Ok () then
                    n <- n + 1
                    match f simd () with
                    | Error e when e.Contains "SWSB hazard" -> ()
                    | Error e -> res <- Error (sprintf "%s simd%d: expected a SWSB hazard, got: %s" name simd e)
                    | Ok () -> res <- Error (sprintf "%s simd%d: stripped waits not detected" name simd)
    finally
        kernelPatch <- id
    res


/// Re-schedule a corpus kernel with our own SWSB pass: decode every
/// instruction, drop Mesa's sync.nop and every SWSB annotation, renumber the
/// WHILE targets, then Gen12Swsb.scheduleFor + fillJumps + encode
/// (uncompacted). None if the kernel uses something the scheduler does not
/// take (indirect operands, register descriptors, unstructured jumps).
let private reschedule (dev: Gen12Types.DevInfo) (bin: byte[]) : byte[] option =
    let lay = Gen12Decode.scanLayout bin 0 bin.Length
    let decoded =
        [| for l in lay do
            let w0 = BitConverter.ToUInt64(bin, l.Offset)
            let (a, c) =
                if l.Compacted then Gen12Decode.uncompactInst dev w0
                else (w0, BitConverter.ToUInt64(bin, l.Offset + 8))
            let errs = List<string>()
            yield (l.Offset, Gen12Decode.decodeInst dev a c errs) |]
    let isSyncNop (i: Gen12Types.Inst) = i.Op = Gen12Decode.Ops.SYNC && i.SyncFunc = 0
    let kept = decoded |> Array.filter (fun (_, i) -> not (isSyncNop i))
    let index = Dictionary<int, int>()
    kept |> Array.iteri (fun k (off, _) -> index.[off] <- k)
    let ops = Gen12Decode.Ops.table
    let unsupportedOp (i: Gen12Types.Inst) =
        let n = ops.[i.Op].Name
        n = "jmpi" || n = "halt" || n = "goto" || n = "join" || n = "call" || n = "calla" || n = "ret" || n = "brc" || n = "brd"
    if kept |> Array.exists (fun (_, i) -> unsupportedOp i) then None
    else
        let insts =
            kept |> Array.mapi (fun k (off, i) ->
                i.Swsb <- { RegDist = 0; Pipe = 0; Sbid = 0; Mode = 0 }
                let op = i.Op
                if op = Gen12Decode.Ops.WHILE then
                    // the loop may start at a sync.nop we dropped: use the
                    // next kept instruction
                    let target0 = off + int (int32 (uint32 i.Src0.Imm))
                    let target = kept |> Array.map fst |> Array.find (fun o -> o >= target0)
                    i.Src0 <- Gen12Types.Operand(File = Gen12Types.File.Imm, Type = Gen12Types.Ty.D,
                                                 Imm = uint64 (uint32 (16 * (index.[target] - k))))
                elif op = Gen12Decode.Ops.IF || op = Gen12Decode.Ops.ELSE || op = Gen12Decode.Ops.ENDIF
                     || op = Gen12Decode.Ops.BREAK || op = Gen12Decode.Ops.CONT then
                    i.Src0 <- Gen12Types.Operand(File = Gen12Types.File.Bad)
                    if op <> Gen12Decode.Ops.ENDIF then i.Src1 <- Gen12Types.Operand(File = Gen12Types.File.Bad)
                i)
        try
            let s = Gen12Swsb.scheduleFor dev insts
            Gen12Encode.fillJumps s
            Some (Gen12Encode.encodeProgram s)
        with _ -> None

/// Our SWSB scheduler on Mesa's code: every corpus kernel that it accepts,
/// re-annotated by it alone, must pass strict SWSB checking and its CPU
/// reference.
let private testRescheduleCorpus (dev: Gen12Types.DevInfo) () : Result<unit, string> =
    let mutable res = Ok ()
    let mutable ran = 0
    let mutable skipped = []
    onDev dev (fun () ->
        try
            for (name, f) in tests0 do
                for simd in [ 8; 16; 32 ] do
                    if res = Ok () then
                        let k = loadKernel name simd
                        match reschedule dev k.Bin with
                        | None -> skipped <- sprintf "%s/%d" name simd :: skipped
                        | Some b ->
                            let dump = Environment.GetEnvironmentVariable "RESCHED_DUMP"
                            if not (String.IsNullOrEmpty dump) then
                                File.WriteAllBytes(Path.Combine(dump, sprintf "%s.%d.%d.bin" name simd dev.Verx10), b)
                            kernelPatch <- (fun _ -> b)
                            ran <- ran + 1
                            match f simd () with
                            | Ok () -> ()
                            | Error e -> res <- Error (sprintf "%s simd%d rescheduled: %s" name simd e)
                            kernelPatch <- id
        finally kernelPatch <- id)
    eprintfn "    rescheduled %d kernels, skipped %d: %s" ran skipped.Length (String.Join(" ", List.rev skipped))
    if ran < 21 && res = Ok () then Error (sprintf "only %d corpus kernels could be rescheduled" ran) else res

let tests : (string * (unit -> Result<unit, string>)) list =
    [ yield ("gen12_disasm_matches_mesa_corpus", testCorpusDisasm)
      yield ("gen12_encoder_reencodes_mesa_corpus", testCorpusReencode)
      yield ("gen125_disasm_matches_mesa_corpus", testCorpusDisasm125)
      yield ("gen125_encoder_reencodes_mesa_corpus", testCorpusReencode125)
      yield ("gen12_strict_swsb_detects_stripped_waits", testStrictSwsbCatchesStrippedWaits)
      for (name, f) in tests0 do
          for simd in [ 8; 16; 32 ] do
              yield (sprintf "gen12_emu_%s_simd%d" name simd, f simd)
      yield ("gen12_swsb_scheduler_reschedules_mesa_corpus", testRescheduleCorpus Gen12Types.gfx12)
      yield ("gen125_swsb_scheduler_reschedules_mesa_corpus", testRescheduleCorpus Gen12Types.gfx125)
      yield ("gen125_strict_swsb_detects_stripped_waits", fun () -> onDev Gen12Types.gfx125 testStrictSwsbCatchesStrippedWaits)
      for (name, f) in tests0 do
          for simd in [ 8; 16; 32 ] do
              yield (sprintf "gen125_emu_%s_simd%d" name simd, fun () -> onDev Gen12Types.gfx125 (f simd)) ]
