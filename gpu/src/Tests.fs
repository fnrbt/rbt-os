module Gpu.Tests

// Lightweight in-process test runner. Each test returns Result<unit, string>.

open System
open System.IO
open Gpu

type Test = { Name: string; Run: unit -> Result<unit, string> }

// --- helpers ----------------------------------------------------------------

/// Read a binary file as a little-endian uint32 stream.
let private readU32s (path: string) : uint32 [] =
    let bs = File.ReadAllBytes(path)
    if bs.Length % 4 <> 0 then
        failwithf "%s: length %d is not a multiple of 4" path bs.Length
    let out = Array.zeroCreate (bs.Length / 4)
    for i in 0 .. out.Length - 1 do
        out.[i] <- BitConverter.ToUInt32(bs, i * 4)
    out

/// Test-data directory: ../tests relative to the binary's expected layout,
/// resolved up from AppContext.BaseDirectory.
let private testsDir () : string =
    let rec walk (d: string) : string =
        if d = null then failwith "could not locate tests/ directory"
        let candidate = Path.Combine(d, "tests")
        if Directory.Exists(candidate) && File.Exists(Path.Combine(candidate, "vadd_gfx803.bin"))
        then candidate
        else walk (Path.GetDirectoryName(d))
    walk (AppContext.BaseDirectory)

// --- tests ------------------------------------------------------------------

let private testIrBuilderIds () : Result<unit, string> =
    let b = Ir.Builder()
    let a = b.Fresh()
    let c = b.Fresh()
    if c = a + 1 then Ok () else Error (sprintf "expected %d, got %d" (a+1) c)

let private testGcn3DecodeVaddBytes () : Result<unit, string> =
    let path = Path.Combine(testsDir (), "vadd_gfx803.bin")
    let words = readU32s path
    try
        let prog = AmdGcn3.decode words
        if prog.Instrs.Length <> 19 then
            Error (sprintf "expected 19 instructions, got %d" prog.Instrs.Length)
        else Ok ()
    with ex -> Error ex.Message

let private testGcn3DisasmMatchesLlvm () : Result<unit, string> =
    let path = Path.Combine(testsDir (), "vadd_gfx803.bin")
    let words = readU32s path
    let prog  = AmdGcn3.decode words
    // Spot-check key instructions instead of full text diff: LLVM's exact
    // formatting (column padding, inline comments) is fiddly and we don't
    // want to be coupled to it. We do check mnemonic + canonical operand
    // forms.
    let expected = [
        "s_load_dwordx4 s[0:3], s[8:9], 0x0"
        "s_load_dwordx2 s[4:5], s[8:9], 0x10"
        "v_lshlrev_b32_e32 v4, 2, v0"
        "s_waitcnt lgkmcnt(0)"
        "v_mov_b32_e32 v1, s1"
        "v_add_u32_e32 v0, vcc, s0, v4"
        "v_addc_u32_e32 v1, vcc, 0, v1, vcc"
        "v_mov_b32_e32 v3, s3"
        "v_add_u32_e32 v2, vcc, s2, v4"
        "v_addc_u32_e32 v3, vcc, 0, v3, vcc"
        "flat_load_dword v5, v[0:1]"
        "flat_load_dword v2, v[2:3]"
        "v_mov_b32_e32 v1, s5"
        "v_add_u32_e32 v0, vcc, s4, v4"
        "v_addc_u32_e32 v1, vcc, 0, v1, vcc"
        "s_waitcnt vmcnt(0)"
        "v_add_u32_e32 v2, vcc, v5, v2"
        "flat_store_dword v[0:1], v2"
        "s_endpgm"
    ]
    let got = prog.Instrs |> Array.map AmdGcn3.printInstr |> Array.toList
    let mismatches =
        List.zip expected got
        |> List.mapi (fun i (e, g) -> i, e, g)
        |> List.filter (fun (_, e, g) -> e <> g)
    match mismatches with
    | [] -> Ok ()
    | (i, e, g) :: _ ->
        Error (sprintf "instr %d:\n  expected: %s\n  got:      %s" i e g)

/// Execute the canonical vadd kernel under the GCN3 emulator and check that
/// `c[i] = a[i] + b[i]` for one wavefront.
let private testGcn3EmulateVadd () : Result<unit, string> =
    let path = Path.Combine(testsDir (), "vadd_gfx803.bin")
    let words = readU32s path
    let prog  = AmdGcn3.decode words

    // Flat memory layout:
    //   0x0000_1000  array a:  64 int32  (a[i] = i)
    //   0x0000_2000  array b:  64 int32  (b[i] = 2*i + 7)
    //   0x0000_3000  array c:  64 int32  (zero-init)
    //   0x0000_4000  kernarg:  a_ptr (8B), b_ptr (8B), c_ptr (8B)
    let nLanes = 64
    let aAddr  = 0x1000uL
    let bAddr  = 0x2000uL
    let cAddr  = 0x3000uL
    let kAddr  = 0x4000uL

    let mem = { AmdEmu.Bytes = Array.zeroCreate 0x10000; AmdEmu.Base = 0uL }
    let put32 (addr: uint64) (v: uint32) =
        let off = int addr
        let bs  = BitConverter.GetBytes(v)
        Buffer.BlockCopy(bs, 0, mem.Bytes, off, 4)
    let put64 (addr: uint64) (v: uint64) =
        let off = int addr
        let bs  = BitConverter.GetBytes(v)
        Buffer.BlockCopy(bs, 0, mem.Bytes, off, 8)

    let a = Array.init nLanes (fun i -> uint32 i)
    let b = Array.init nLanes (fun i -> uint32 (2 * i + 7))
    for i in 0 .. nLanes - 1 do
        put32 (aAddr + uint64 (i * 4)) a.[i]
        put32 (bAddr + uint64 (i * 4)) b.[i]
    put64 (kAddr +  0uL) aAddr
    put64 (kAddr +  8uL) bAddr
    put64 (kAddr + 16uL) cAddr

    let w = AmdEmu.initWave ()
    // amdhsa entry contract: s[8:9] = kernarg ptr. The kernel descriptor
    // says private_segment_buffer (s[0:3]), dispatch_ptr (s[4:5]), queue_ptr
    // (s[6:7]) come before it. We leave those zero — the kernel never reads
    // them.
    w.Sgpr.[8] <- uint32 (kAddr &&& 0xFFFFFFFFuL)
    w.Sgpr.[9] <- uint32 (kAddr >>> 32)
    // v0 = workitem_id.x  (the per-lane thread id)
    for lane in 0 .. nLanes - 1 do
        w.Vgpr.[lane, 0] <- uint32 lane

    match AmdEmu.run w mem prog 1000 with
    | Error e -> Error (sprintf "run failed: %s" e)
    | Ok _ ->
        // Read back c and validate.
        let read32 addr =
            let off = int addr
            BitConverter.ToUInt32(mem.Bytes, off)
        let mismatches =
            [ for i in 0 .. nLanes - 1 ->
                let got = read32 (cAddr + uint64 (i * 4))
                let expected = a.[i] + b.[i]
                i, expected, got ]
            |> List.filter (fun (_, e, g) -> e <> g)
        match mismatches with
        | [] -> Ok ()
        | (i, e, g) :: _ ->
            Error (sprintf "lane %d: expected c=%u, got c=%u" i e g)

/// Execute the canonical saxpy kernel under the GCN3 emulator and check
/// that `y[i] <- a*x[i] + y[i]` for one wavefront. Exercises VOP3
/// `v_mul_lo_u32` and SMEM `s_load_dword` (singular) that vadd doesn't.
let private testGcn3EmulateSaxpy () : Result<unit, string> =
    let path = Path.Combine(testsDir (), "saxpy_gfx803.bin")
    let words = readU32s path
    let prog  = AmdGcn3.decode words

    let nLanes  = 64
    let xAddr   = 0x1000uL
    let yAddr   = 0x2000uL
    let kAddr   = 0x4000uL
    let scalarA = 7u

    let mem = { AmdEmu.Bytes = Array.zeroCreate 0x10000; AmdEmu.Base = 0uL }
    let put32 (addr: uint64) (v: uint32) =
        let bs = BitConverter.GetBytes(v)
        Buffer.BlockCopy(bs, 0, mem.Bytes, int addr, 4)
    let put64 (addr: uint64) (v: uint64) =
        let bs = BitConverter.GetBytes(v)
        Buffer.BlockCopy(bs, 0, mem.Bytes, int addr, 8)

    let xs = Array.init nLanes (fun i -> uint32 (i + 1))
    let ys = Array.init nLanes (fun i -> uint32 (10 + 2 * i))
    let expected = Array.init nLanes (fun i -> scalarA * xs.[i] + ys.[i])
    for i in 0 .. nLanes - 1 do
        put32 (xAddr + uint64 (i * 4)) xs.[i]
        put32 (yAddr + uint64 (i * 4)) ys.[i]
    // Kernarg layout for this kernel: i32 a (4B), padding to 8B, then
    // two ptr addrspace(1) (8B each). LLVM's amdhsa lays it out as
    //   +0x0  i32 a
    //   +0x8  ptr x
    //   +0x10 ptr y
    put32 (kAddr +  0uL) scalarA
    put64 (kAddr +  8uL) xAddr
    put64 (kAddr + 16uL) yAddr

    let w = AmdEmu.initWave ()
    w.Sgpr.[8] <- uint32 (kAddr &&& 0xFFFFFFFFuL)
    w.Sgpr.[9] <- uint32 (kAddr >>> 32)
    for lane in 0 .. nLanes - 1 do
        w.Vgpr.[lane, 0] <- uint32 lane

    match AmdEmu.run w mem prog 1000 with
    | Error e -> Error (sprintf "run failed: %s" e)
    | Ok _ ->
        let read32 addr =
            BitConverter.ToUInt32(mem.Bytes, int addr)
        let mismatches =
            [ for i in 0 .. nLanes - 1 ->
                let got = read32 (yAddr + uint64 (i * 4))
                i, expected.[i], got ]
            |> List.filter (fun (_, e, g) -> e <> g)
        match mismatches with
        | [] -> Ok ()
        | (i, e, g) :: _ ->
            Error (sprintf "lane %d: expected y=%u, got y=%u" i e g)

/// Decode → encode round-trip must be bit-identical for both fixtures.
/// This is the strongest possible encoder check: LLVM's bytes are ground
/// truth and our encoder has to reproduce them exactly.
let private testGcn3EncoderRoundTripBytes (binName: string) () : Result<unit, string> =
    let path = Path.Combine(testsDir (), binName)
    let words = readU32s path
    let prog  = AmdGcn3.decode words
    let reEncoded = AmdGcn3.encode prog.Instrs
    if reEncoded.Length <> words.Length then
        Error (sprintf "length mismatch: original=%d re-encoded=%d" words.Length reEncoded.Length)
    else
        let mismatches =
            [ for i in 0 .. words.Length - 1 ->
                i, words.[i], reEncoded.[i] ]
            |> List.filter (fun (_, a, b) -> a <> b)
        match mismatches with
        | [] -> Ok ()
        | (i, a, b) :: _ ->
            Error (sprintf "word %d (offset 0x%x): expected 0x%08x got 0x%08x" i (i*4) a b)

/// Codegen the vadd kernel from a high-level spec and check that the bytes
/// it produces are byte-identical to LLVM's `vadd_gfx803.bin`. This is
/// where the "we are a compiler" claim starts paying off.
let private testGcn3CodegenVaddBytesMatchLlvm () : Result<unit, string> =
    let emitted = AmdBackend.emitBytes { AmdBackend.PointwiseKernel.Op = AmdBackend.PointwiseOp.Add }
    let expected = readU32s (Path.Combine(testsDir (), "vadd_gfx803.bin"))
    if emitted.Length <> expected.Length then
        Error (sprintf "length mismatch: emitted=%d expected=%d" emitted.Length expected.Length)
    else
        let firstBad =
            [ for i in 0 .. emitted.Length - 1 -> i, expected.[i], emitted.[i] ]
            |> List.tryFind (fun (_, a, b) -> a <> b)
        match firstBad with
        | None -> Ok ()
        | Some (i, a, b) ->
            Error (sprintf "word %d (offset 0x%x): expected 0x%08x got 0x%08x" i (i*4) a b)

/// Codegen the kernel, run it through our emulator, check correctness.
/// Different oracle than the LLVM byte-match: even if we produced bytes that
/// happen not to match LLVM (e.g. different reg alloc), the kernel must
/// still compute the right thing.
let private testGcn3CodegenVaddExecutes () : Result<unit, string> =
    let emitted = AmdBackend.emitBytes { AmdBackend.PointwiseKernel.Op = AmdBackend.PointwiseOp.Add }
    let prog = AmdGcn3.decode emitted
    let nLanes = 64
    let aAddr, bAddr, cAddr, kAddr = 0x1000uL, 0x2000uL, 0x3000uL, 0x4000uL
    let mem = { AmdEmu.Bytes = Array.zeroCreate 0x10000; AmdEmu.Base = 0uL }
    let put32 (addr: uint64) (v: uint32) =
        let bs = BitConverter.GetBytes(v)
        Buffer.BlockCopy(bs, 0, mem.Bytes, int addr, 4)
    let put64 (addr: uint64) (v: uint64) =
        let bs = BitConverter.GetBytes(v)
        Buffer.BlockCopy(bs, 0, mem.Bytes, int addr, 8)
    let a = Array.init nLanes (fun i -> uint32 (i * 3 + 1))
    let b = Array.init nLanes (fun i -> uint32 (i * 5 + 11))
    for i in 0 .. nLanes - 1 do
        put32 (aAddr + uint64 (i * 4)) a.[i]
        put32 (bAddr + uint64 (i * 4)) b.[i]
    put64 (kAddr +  0uL) aAddr
    put64 (kAddr +  8uL) bAddr
    put64 (kAddr + 16uL) cAddr
    let w = AmdEmu.initWave ()
    w.Sgpr.[8] <- uint32 (kAddr &&& 0xFFFFFFFFuL)
    w.Sgpr.[9] <- uint32 (kAddr >>> 32)
    for lane in 0 .. nLanes - 1 do
        w.Vgpr.[lane, 0] <- uint32 lane
    match AmdEmu.run w mem prog 1000 with
    | Error e -> Error (sprintf "run failed: %s" e)
    | Ok _ ->
        let mismatches =
            [ for i in 0 .. nLanes - 1 ->
                let got = BitConverter.ToUInt32(mem.Bytes, int (cAddr + uint64 (i * 4)))
                i, a.[i] + b.[i], got ]
            |> List.filter (fun (_, e, g) -> e <> g)
        match mismatches with
        | [] -> Ok ()
        | (i, e, g) :: _ -> Error (sprintf "lane %d: expected %u got %u" i e g)

/// Same shape, but with PointwiseOp.MulLo — this also exercises the VOP3
/// encoder path (not just VOP2).
let private testGcn3CodegenMulExecutes () : Result<unit, string> =
    let emitted = AmdBackend.emitBytes { AmdBackend.PointwiseKernel.Op = AmdBackend.PointwiseOp.MulLo }
    let prog = AmdGcn3.decode emitted
    let nLanes = 64
    let aAddr, bAddr, cAddr, kAddr = 0x1000uL, 0x2000uL, 0x3000uL, 0x4000uL
    let mem = { AmdEmu.Bytes = Array.zeroCreate 0x10000; AmdEmu.Base = 0uL }
    let put32 (addr: uint64) (v: uint32) =
        let bs = BitConverter.GetBytes(v)
        Buffer.BlockCopy(bs, 0, mem.Bytes, int addr, 4)
    let put64 (addr: uint64) (v: uint64) =
        let bs = BitConverter.GetBytes(v)
        Buffer.BlockCopy(bs, 0, mem.Bytes, int addr, 8)
    let a = Array.init nLanes (fun i -> uint32 (i + 1))
    let b = Array.init nLanes (fun i -> uint32 (i + 2))
    for i in 0 .. nLanes - 1 do
        put32 (aAddr + uint64 (i * 4)) a.[i]
        put32 (bAddr + uint64 (i * 4)) b.[i]
    put64 (kAddr +  0uL) aAddr
    put64 (kAddr +  8uL) bAddr
    put64 (kAddr + 16uL) cAddr
    let w = AmdEmu.initWave ()
    w.Sgpr.[8] <- uint32 (kAddr &&& 0xFFFFFFFFuL)
    w.Sgpr.[9] <- uint32 (kAddr >>> 32)
    for lane in 0 .. nLanes - 1 do
        w.Vgpr.[lane, 0] <- uint32 lane
    match AmdEmu.run w mem prog 1000 with
    | Error e -> Error (sprintf "run failed: %s" e)
    | Ok _ ->
        let mismatches =
            [ for i in 0 .. nLanes - 1 ->
                let got = BitConverter.ToUInt32(mem.Bytes, int (cAddr + uint64 (i * 4)))
                i, a.[i] * b.[i], got ]
            |> List.filter (fun (_, e, g) -> e <> g)
        match mismatches with
        | [] -> Ok ()
        | (i, e, g) :: _ -> Error (sprintf "lane %d: expected %u got %u" i e g)

// --- IR-driven tests --------------------------------------------------------

/// IR vadd kernel: build it, validate it, run it through the interpreter,
/// check element-wise sum.
let private testIrVaddInterpreted () : Result<unit, string> =
    let k = IrKernels.pointwiseBinaryI32 Ir.BinOp.Add 64
    match Ir.Validate.kernel k with
    | Error e -> Error (sprintf "ir invalid: %s" e)
    | Ok () ->
        let n = 64
        let bufs = System.Collections.Generic.Dictionary<int, byte []>()
        let mk i (fill: int -> int32) =
            let buf : byte [] = Array.zeroCreate (n * 4)
            for j in 0 .. n - 1 do
                let bs = BitConverter.GetBytes(fill j)
                Buffer.BlockCopy(bs, 0, buf, j * 4, 4)
            bufs.[i] <- buf
        mk 0 (fun j -> int32 (j * 2 + 1))
        mk 1 (fun j -> int32 (j * 3 + 4))
        mk 2 (fun _ -> 0)
        Ir.Interp.runCompute k bufs |> ignore
        let mismatches =
            [ for j in 0 .. n - 1 ->
                let got = BitConverter.ToInt32(bufs.[2], j * 4)
                let exp = (int32 (j * 2 + 1)) + (int32 (j * 3 + 4))
                j, exp, got ]
            |> List.filter (fun (_, e, g) -> e <> g)
        match mismatches with
        | [] -> Ok ()
        | (j, e, g) :: _ -> Error (sprintf "lane %d: expected %d got %d" j e g)

/// IR vadd kernel lowered to GCN3 bytes, must be byte-identical to LLVM's.
let private testIrVaddLowersToLlvmBytes () : Result<unit, string> =
    let k = IrKernels.pointwiseBinaryI32 Ir.BinOp.Add 64
    match AmdBackend.lowerKernelBytes k with
    | Error e -> Error (sprintf "lowering: %s" e)
    | Ok bytes ->
        let expected = readU32s (Path.Combine(testsDir (), "vadd_gfx803.bin"))
        if bytes.Length <> expected.Length then
            Error (sprintf "length mismatch %d vs %d" bytes.Length expected.Length)
        else
            let firstBad =
                [ for i in 0 .. bytes.Length - 1 -> i, expected.[i], bytes.[i] ]
                |> List.tryFind (fun (_, a, b) -> a <> b)
            match firstBad with
            | None -> Ok ()
            | Some (i, a, b) ->
                Error (sprintf "word %d: expected 0x%08x got 0x%08x" i a b)

/// IR mul kernel lowered, executed on GCN3 emulator, output checked.
let private testIrMulLoweredExecutes () : Result<unit, string> =
    let k = IrKernels.pointwiseBinaryI32 Ir.BinOp.Mul 64
    match AmdBackend.lowerKernelBytes k with
    | Error e -> Error (sprintf "lowering: %s" e)
    | Ok bytes ->
        let prog = AmdGcn3.decode bytes
        let nLanes = 64
        let aAddr, bAddr, cAddr, kAddr = 0x1000uL, 0x2000uL, 0x3000uL, 0x4000uL
        let mem = { AmdEmu.Bytes = Array.zeroCreate 0x10000; AmdEmu.Base = 0uL }
        let put32 (addr: uint64) (v: uint32) =
            let bs = BitConverter.GetBytes(v)
            Buffer.BlockCopy(bs, 0, mem.Bytes, int addr, 4)
        let put64 (addr: uint64) (v: uint64) =
            let bs = BitConverter.GetBytes(v)
            Buffer.BlockCopy(bs, 0, mem.Bytes, int addr, 8)
        let a = Array.init nLanes (fun i -> uint32 (i + 2))
        let b = Array.init nLanes (fun i -> uint32 (i + 3))
        for i in 0 .. nLanes - 1 do
            put32 (aAddr + uint64 (i * 4)) a.[i]
            put32 (bAddr + uint64 (i * 4)) b.[i]
        put64 (kAddr +  0uL) aAddr
        put64 (kAddr +  8uL) bAddr
        put64 (kAddr + 16uL) cAddr
        let w = AmdEmu.initWave ()
        w.Sgpr.[8] <- uint32 (kAddr &&& 0xFFFFFFFFuL)
        w.Sgpr.[9] <- uint32 (kAddr >>> 32)
        for lane in 0 .. nLanes - 1 do
            w.Vgpr.[lane, 0] <- uint32 lane
        match AmdEmu.run w mem prog 1000 with
        | Error e -> Error (sprintf "run failed: %s" e)
        | Ok _ ->
            let mismatches =
                [ for i in 0 .. nLanes - 1 ->
                    let got = BitConverter.ToUInt32(mem.Bytes, int (cAddr + uint64 (i * 4)))
                    i, a.[i] * b.[i], got ]
                |> List.filter (fun (_, e, g) -> e <> g)
            match mismatches with
            | [] -> Ok ()
            | (i, e, g) :: _ -> Error (sprintf "lane %d: expected %u got %u" i e g)

/// F# quotation frontend: write vadd as an F# expression, compile it, lower
/// it to GCN3 bytes, expect byte-identical to LLVM's. This is the headline
/// "we are a compiler" claim, end-to-end.
let private testQuotationVaddLowersToLlvmBytes () : Result<unit, string> =
    let q =
        <@ fun (a: Quotation.Buf<int32>)
               (b: Quotation.Buf<int32>)
               (c: Quotation.Buf<int32>) ->
              let i = Quotation.workitemX ()
              c.[i] <- a.[i] + b.[i] @>
    let k = Quotation.Compile.kernel "vadd" (64, 1, 1) q.Raw
    match AmdBackend.lowerKernelBytes k with
    | Error e -> Error (sprintf "lowering: %s" e)
    | Ok bytes ->
        let expected = readU32s (Path.Combine(testsDir (), "vadd_gfx803.bin"))
        if bytes.Length <> expected.Length then
            Error (sprintf "length mismatch %d vs %d" bytes.Length expected.Length)
        else
            let firstBad =
                [ for i in 0 .. bytes.Length - 1 -> i, expected.[i], bytes.[i] ]
                |> List.tryFind (fun (_, a, b) -> a <> b)
            match firstBad with
            | None -> Ok ()
            | Some (i, a, b) ->
                Error (sprintf "word %d: expected 0x%08x got 0x%08x" i a b)

/// Quotation-compiled kernel: interpreter must produce the same outputs as
/// a CPU reference for the same inputs. Confidence boost that the frontend
/// isn't lying about semantics.
let private testQuotationVaddInterpreted () : Result<unit, string> =
    let q =
        <@ fun (a: Quotation.Buf<int32>)
               (b: Quotation.Buf<int32>)
               (c: Quotation.Buf<int32>) ->
              let i = Quotation.workitemX ()
              c.[i] <- a.[i] + b.[i] @>
    let k = Quotation.Compile.kernel "vadd" (64, 1, 1) q.Raw
    let k = Ir.Optimize.cse k       // not required, but stays exercised
    match Ir.Validate.kernel k with
    | Error e -> Error (sprintf "invalid: %s" e)
    | Ok () ->
        let n = 64
        let bufs = System.Collections.Generic.Dictionary<int, byte []>()
        let mk i (fill: int -> int32) =
            let buf : byte [] = Array.zeroCreate (n * 4)
            for j in 0 .. n - 1 do
                let bs = BitConverter.GetBytes(fill j)
                Buffer.BlockCopy(bs, 0, buf, j * 4, 4)
            bufs.[i] <- buf
        mk 0 (fun j -> int32 (j * 7))
        mk 1 (fun j -> int32 (j * 11 + 13))
        mk 2 (fun _ -> 0)
        Ir.Interp.runCompute k bufs |> ignore
        let mismatches =
            [ for j in 0 .. n - 1 ->
                let got = BitConverter.ToInt32(bufs.[2], j * 4)
                let exp = (int32 (j * 7)) + (int32 (j * 11 + 13))
                j, exp, got ]
            |> List.filter (fun (_, e, g) -> e <> g)
        match mismatches with
        | [] -> Ok ()
        | (j, e, g) :: _ -> Error (sprintf "lane %d: expected %d got %d" j e g)

/// F# quotation for f32 vadd compiles to bytes byte-identical to LLVM 20's
/// vadd_f32_gfx803.bin and executes correctly through our emulator.
let private testQuotationVaddF32 () : Result<unit, string> =
    let q =
        <@ fun (a: Quotation.Buf<float32>)
               (b: Quotation.Buf<float32>)
               (c: Quotation.Buf<float32>) ->
              let i = Quotation.workitemX ()
              c.[i] <- a.[i] + b.[i] @>
    let k = Quotation.Compile.kernel "vadd_f32" (64, 1, 1) q.Raw
    match AmdBackend.lowerKernelBytes k with
    | Error e -> Error (sprintf "lowering: %s" e)
    | Ok bytes ->
        let expected = readU32s (Path.Combine(testsDir (), "vadd_f32_gfx803.bin"))
        if bytes.Length <> expected.Length then
            Error (sprintf "length mismatch %d vs %d" bytes.Length expected.Length)
        else
            let firstBad =
                [ for i in 0 .. bytes.Length - 1 -> i, expected.[i], bytes.[i] ]
                |> List.tryFind (fun (_, a, b) -> a <> b)
            match firstBad with
            | None -> Ok ()
            | Some (i, a, b) ->
                Error (sprintf "word %d: expected 0x%08x got 0x%08x" i a b)

let private testIrVaddF32Interpreted () : Result<unit, string> =
    let k = IrKernels.pointwiseBinary Ir.F32 Ir.BinOp.Add 64
    match Ir.Validate.kernel k with
    | Error e -> Error (sprintf "ir invalid: %s" e)
    | Ok () ->
        let n = 64
        let bufs = System.Collections.Generic.Dictionary<int, byte []>()
        let mk i (fill: int -> float32) =
            let buf : byte [] = Array.zeroCreate (n * 4)
            for j in 0 .. n - 1 do
                let bs = BitConverter.GetBytes(fill j)
                Buffer.BlockCopy(bs, 0, buf, j * 4, 4)
            bufs.[i] <- buf
        mk 0 (fun j -> 0.5f * float32 j)
        mk 1 (fun j -> 0.125f * float32 j + 1.0f)
        mk 2 (fun _ -> 0.0f)
        Ir.Interp.runCompute k bufs |> ignore
        let mismatches =
            [ for j in 0 .. n - 1 ->
                let got = BitConverter.ToSingle(bufs.[2], j * 4)
                let exp = 0.5f * float32 j + (0.125f * float32 j + 1.0f)
                j, exp, got ]
            |> List.filter (fun (_, e, g) -> e <> g)
        match mismatches with
        | [] -> Ok ()
        | (j, e, g) :: _ -> Error (sprintf "lane %d: expected %g got %g" j e g)

let private testIrVaddF32LoweredExecutes () : Result<unit, string> =
    let k = IrKernels.pointwiseBinary Ir.F32 Ir.BinOp.Add 64
    match AmdBackend.lowerKernelBytes k with
    | Error e -> Error (sprintf "lowering: %s" e)
    | Ok bytes ->
        let prog = AmdGcn3.decode bytes
        let nLanes = 64
        let aAddr, bAddr, cAddr, kAddr = 0x1000uL, 0x2000uL, 0x3000uL, 0x4000uL
        let mem = { AmdEmu.Bytes = Array.zeroCreate 0x10000; AmdEmu.Base = 0uL }
        let putF32 (addr: uint64) (v: float32) =
            let bs = BitConverter.GetBytes(v)
            Buffer.BlockCopy(bs, 0, mem.Bytes, int addr, 4)
        let put64 (addr: uint64) (v: uint64) =
            let bs = BitConverter.GetBytes(v)
            Buffer.BlockCopy(bs, 0, mem.Bytes, int addr, 8)
        let a = Array.init nLanes (fun i -> 1.5f * float32 i + 0.25f)
        let b = Array.init nLanes (fun i -> -0.5f * float32 i + 2.0f)
        for i in 0 .. nLanes - 1 do
            putF32 (aAddr + uint64 (i * 4)) a.[i]
            putF32 (bAddr + uint64 (i * 4)) b.[i]
        put64 (kAddr +  0uL) aAddr
        put64 (kAddr +  8uL) bAddr
        put64 (kAddr + 16uL) cAddr
        let w = AmdEmu.initWave ()
        w.Sgpr.[8] <- uint32 (kAddr &&& 0xFFFFFFFFuL)
        w.Sgpr.[9] <- uint32 (kAddr >>> 32)
        for lane in 0 .. nLanes - 1 do
            w.Vgpr.[lane, 0] <- uint32 lane
        match AmdEmu.run w mem prog 1000 with
        | Error e -> Error (sprintf "run failed: %s" e)
        | Ok _ ->
            let mismatches =
                [ for i in 0 .. nLanes - 1 ->
                    let got = BitConverter.ToSingle(mem.Bytes, int (cAddr + uint64 (i * 4)))
                    i, a.[i] + b.[i], got ]
                |> List.filter (fun (_, e, g) -> e <> g)
            match mismatches with
            | [] -> Ok ()
            | (i, e, g) :: _ -> Error (sprintf "lane %d: expected %g got %g" i e g)

/// LDS demo: every lane stores a[tid] into LDS[tid*4], barriers, reads
/// it back, doubles, writes c[tid]. Exercises ds_write_b32 / s_barrier /
/// ds_read_b32 / s_mov_b32 (for m0=-1) end-to-end through the emulator.
let private testGcn3EmulateLdsDemo () : Result<unit, string> =
    let path = Path.Combine(testsDir (), "lds_demo_gfx803.bin")
    let words = readU32s path
    let prog  = AmdGcn3.decode words
    let nLanes = 64
    let aAddr     = 0x1000uL
    let cAddr     = 0x3000uL
    let kAddr     = 0x4000uL
    let mem = { AmdEmu.Bytes = Array.zeroCreate 0x10000; AmdEmu.Base = 0uL }
    let put32 (addr: uint64) (v: uint32) =
        let bs = BitConverter.GetBytes(v)
        Buffer.BlockCopy(bs, 0, mem.Bytes, int addr, 4)
    let put64 (addr: uint64) (v: uint64) =
        let bs = BitConverter.GetBytes(v)
        Buffer.BlockCopy(bs, 0, mem.Bytes, int addr, 8)
    let a = Array.init nLanes (fun i -> uint32 (i * 7 + 3))
    for i in 0 .. nLanes - 1 do
        put32 (aAddr + uint64 (i * 4)) a.[i]
    put64 (kAddr +  0uL) aAddr
    put64 (kAddr +  8uL) cAddr
    let w = AmdEmu.initWave ()
    w.Sgpr.[8] <- uint32 (kAddr &&& 0xFFFFFFFFuL)
    w.Sgpr.[9] <- uint32 (kAddr >>> 32)
    for lane in 0 .. nLanes - 1 do
        w.Vgpr.[lane, 0] <- uint32 lane
    match AmdEmu.run w mem prog 5000 with
    | Error e -> Error (sprintf "run failed: %s" e)
    | Ok _ ->
        let mismatches =
            [ for i in 0 .. nLanes - 1 ->
                let got = BitConverter.ToUInt32(mem.Bytes, int (cAddr + uint64 (i * 4)))
                let exp = a.[i] * 2u
                i, exp, got ]
            |> List.filter (fun (_, e, g) -> e <> g)
        match mismatches with
        | [] -> Ok ()
        | (i, e, g) :: _ -> Error (sprintf "lane %d: expected %u got %u" i e g)

/// f32 max kernel: c[i] = fmax(a[i], b[i]). Exercises v_max_f32 + the
/// LLVM-canonical "v_mul_f32 by 1.0" NaN-canonicalisation idiom.
let private testGcn3EmulateFmax () : Result<unit, string> =
    let path = Path.Combine(testsDir (), "fmax_f32_gfx803.bin")
    let words = readU32s path
    let prog  = AmdGcn3.decode words
    let nLanes = 64
    let aAddr, bAddr, cAddr, kAddr = 0x1000uL, 0x2000uL, 0x3000uL, 0x4000uL
    let mem = { AmdEmu.Bytes = Array.zeroCreate 0x10000; AmdEmu.Base = 0uL }
    let putF32 (addr: uint64) (v: float32) =
        let bs = BitConverter.GetBytes(v)
        Buffer.BlockCopy(bs, 0, mem.Bytes, int addr, 4)
    let put64 (addr: uint64) (v: uint64) =
        let bs = BitConverter.GetBytes(v)
        Buffer.BlockCopy(bs, 0, mem.Bytes, int addr, 8)
    let a = Array.init nLanes (fun i -> 0.5f * float32 i - 8.0f)   // crosses zero
    let b = Array.init nLanes (fun i -> -0.25f * float32 i + 3.0f) // crosses zero
    for i in 0 .. nLanes - 1 do
        putF32 (aAddr + uint64 (i * 4)) a.[i]
        putF32 (bAddr + uint64 (i * 4)) b.[i]
    put64 (kAddr +  0uL) aAddr
    put64 (kAddr +  8uL) bAddr
    put64 (kAddr + 16uL) cAddr
    let w = AmdEmu.initWave ()
    w.Sgpr.[8] <- uint32 (kAddr &&& 0xFFFFFFFFuL)
    w.Sgpr.[9] <- uint32 (kAddr >>> 32)
    for lane in 0 .. nLanes - 1 do
        w.Vgpr.[lane, 0] <- uint32 lane
    match AmdEmu.run w mem prog 1000 with
    | Error e -> Error (sprintf "run failed: %s" e)
    | Ok _ ->
        let mismatches =
            [ for i in 0 .. nLanes - 1 ->
                let got = BitConverter.ToSingle(mem.Bytes, int (cAddr + uint64 (i * 4)))
                i, max a.[i] b.[i], got ]
            |> List.filter (fun (_, e, g) -> e <> g)
        match mismatches with
        | [] -> Ok ()
        | (i, e, g) :: _ -> Error (sprintf "lane %d: expected %g got %g" i e g)

/// Sum-reduce: lane 0 sums all elements of a[] (via LDS) into c[0].
/// Exercises a uniform loop running on a single lane with SCC-based
/// cbranch — the strongest test yet of the emulator's control flow.
let private testGcn3EmulateSumReduce () : Result<unit, string> =
    let path = Path.Combine(testsDir (), "sum_reduce_gfx803.bin")
    let words = readU32s path
    let prog  = AmdGcn3.decode words
    let nLanes = 64
    let aAddr  = 0x1000uL
    let cAddr  = 0x3000uL
    let kAddr  = 0x4000uL
    let mem = { AmdEmu.Bytes = Array.zeroCreate 0x10000; AmdEmu.Base = 0uL }
    let put32 (addr: uint64) (v: uint32) =
        let bs = BitConverter.GetBytes(v)
        Buffer.BlockCopy(bs, 0, mem.Bytes, int addr, 4)
    let put64 (addr: uint64) (v: uint64) =
        let bs = BitConverter.GetBytes(v)
        Buffer.BlockCopy(bs, 0, mem.Bytes, int addr, 8)
    let a = Array.init nLanes (fun i -> uint32 (i + 1))   // 1..64
    let expected = a |> Array.sum                          // 64*65/2 = 2080
    for i in 0 .. nLanes - 1 do
        put32 (aAddr + uint64 (i * 4)) a.[i]
    put64 (kAddr +  0uL) aAddr
    put64 (kAddr +  8uL) cAddr
    let w = AmdEmu.initWave ()
    w.Sgpr.[8] <- uint32 (kAddr &&& 0xFFFFFFFFuL)
    w.Sgpr.[9] <- uint32 (kAddr >>> 32)
    for lane in 0 .. nLanes - 1 do
        w.Vgpr.[lane, 0] <- uint32 lane
    match AmdEmu.run w mem prog 10_000 with
    | Error e -> Error (sprintf "run failed: %s" e)
    | Ok _ ->
        let got = BitConverter.ToUInt32(mem.Bytes, int cAddr)
        if got = expected then Ok ()
        else Error (sprintf "expected sum=%u got=%u" expected got)

/// F# quotation with if/then/else compiles to IR.If and the interpreter
/// produces correct per-lane results. This is the "M2 frontend" deliverable:
/// the user can express control flow.
let private testQuotationAbsInterpreted () : Result<unit, string> =
    let q =
        <@ fun (a: Quotation.Buf<int32>)
               (c: Quotation.Buf<int32>) ->
              let i = Quotation.workitemX ()
              let x = a.[i]
              if x > 0 then
                  c.[i] <- x * 2
              else
                  c.[i] <- -x @>
    let k = Quotation.Compile.kernel "abs_like" (64, 1, 1) q.Raw
    match Ir.Validate.kernel k with
    | Error e -> Error (sprintf "validate: %s" e)
    | Ok () ->
        let n = 64
        let bufs = System.Collections.Generic.Dictionary<int, byte []>()
        let mk i (fill: int -> int32) =
            let buf : byte [] = Array.zeroCreate (n * 4)
            for j in 0 .. n - 1 do
                let bs = BitConverter.GetBytes(fill j)
                Buffer.BlockCopy(bs, 0, buf, j * 4, 4)
            bufs.[i] <- buf
        mk 0 (fun j -> int32 (j - 32))    // -32..-1, 0, 1..31
        mk 1 (fun _ -> 0)
        Ir.Interp.runCompute k bufs |> ignore
        let mismatches =
            [ for j in 0 .. n - 1 ->
                let got = BitConverter.ToInt32(bufs.[1], j * 4)
                let xv  = int32 (j - 32)
                let exp = if xv > 0 then xv * 2 else -xv
                j, exp, got ]
            |> List.filter (fun (_, e, g) -> e <> g)
        match mismatches with
        | [] -> Ok ()
        | (j, e, g) :: _ -> Error (sprintf "lane %d: expected %d got %d" j e g)

/// Branchy kernel: a divergent if/else with separate stores in each branch.
/// Exercises VOPC compares, SOP1/SOP2 EXEC manipulation, and SOPP cbranches
/// end-to-end. Lanes with `a[i] > 0` go through the "yes" path
/// (cyes[i] = a[i]*2); lanes with `a[i] <= 0` go through the "no" path
/// (cno[i] = -a[i]). Both buffers are validated for the inputs we drive.
let private testGcn3EmulateBranchy () : Result<unit, string> =
    let path = Path.Combine(testsDir (), "branchy_gfx803.bin")
    let words = readU32s path
    let prog  = AmdGcn3.decode words
    let nLanes = 64
    // Kernarg layout: a_ptr (8B), cyes_ptr (8B), cno_ptr (8B).
    let aAddr     = 0x1000uL
    let cyesAddr  = 0x2000uL
    let cnoAddr   = 0x3000uL
    let kAddr     = 0x4000uL
    let mem = { AmdEmu.Bytes = Array.zeroCreate 0x10000; AmdEmu.Base = 0uL }
    let put32 (addr: uint64) (v: uint32) =
        let bs = BitConverter.GetBytes(v)
        Buffer.BlockCopy(bs, 0, mem.Bytes, int addr, 4)
    let put64 (addr: uint64) (v: uint64) =
        let bs = BitConverter.GetBytes(v)
        Buffer.BlockCopy(bs, 0, mem.Bytes, int addr, 8)
    // Half lanes have positive, half non-positive.
    let a = Array.init nLanes (fun i -> int32 (i - 32 + (if i = 32 then 1 else 0)))
    // a: -32, -31, ..., -1, 1, 1, 2, 3, ... ; ensure none equal zero (which
    // would be ambiguous since "x > 0" is false for 0 too).
    let a = Array.init nLanes (fun i ->
        let v = i - 32
        if v <= 0 then int32 (v - 1) else int32 v)
    for i in 0 .. nLanes - 1 do
        put32 (aAddr + uint64 (i * 4)) (uint32 a.[i])
        put32 (cyesAddr + uint64 (i * 4)) 0xDEADBEEFu
        put32 (cnoAddr  + uint64 (i * 4)) 0xDEADBEEFu
    put64 (kAddr +  0uL) aAddr
    put64 (kAddr +  8uL) cyesAddr
    put64 (kAddr + 16uL) cnoAddr
    let w = AmdEmu.initWave ()
    w.Sgpr.[8] <- uint32 (kAddr &&& 0xFFFFFFFFuL)
    w.Sgpr.[9] <- uint32 (kAddr >>> 32)
    for lane in 0 .. nLanes - 1 do
        w.Vgpr.[lane, 0] <- uint32 lane
    match AmdEmu.run w mem prog 5000 with
    | Error e -> Error (sprintf "run failed: %s" e)
    | Ok _ ->
        let read32 addr = BitConverter.ToUInt32(mem.Bytes, int addr)
        let mismatches =
            [ for i in 0 .. nLanes - 1 ->
                let yes = read32 (cyesAddr + uint64 (i * 4))
                let no  = read32 (cnoAddr  + uint64 (i * 4))
                if a.[i] > 0 then
                    let exp = uint32 (a.[i] * 2)
                    if yes = exp && no = 0xDEADBEEFu then None
                    else Some (i, sprintf "yes-lane: a=%d exp_yes=%u got_yes=%u got_no=0x%x" a.[i] exp yes no)
                else
                    let exp = uint32 (- a.[i])
                    if no = exp && yes = 0xDEADBEEFu then None
                    else Some (i, sprintf "no-lane: a=%d exp_no=%u got_no=%u got_yes=0x%x" a.[i] exp no yes) ]
            |> List.choose id
        match mismatches with
        | [] -> Ok ()
        | (i, msg) :: _ -> Error (sprintf "lane %d: %s" i msg)

/// SPIR-V emitter: produce a module for the vadd quotation, write it to
/// /tmp, run `spirv-val` on it. Pass criterion: spirv-val exits 0. We don't
/// check byte-equivalence (every SPIR-V tool emits slightly different
/// ordering / IDs); the only invariant is validity.
let private testSpirvVaddValidates () : Result<unit, string> =
    let q =
        <@ fun (a: Quotation.Buf<int32>)
               (b: Quotation.Buf<int32>)
               (c: Quotation.Buf<int32>) ->
              let i = Quotation.workitemX ()
              c.[i] <- a.[i] + b.[i] @>
    let k = Quotation.Compile.kernel "vadd" (64, 1, 1) q.Raw
    let k = Ir.Optimize.cse k
    match SpirV.emit k with
    | Error e -> Error (sprintf "emit: %s" e)
    | Ok words ->
        let path = "/tmp/gpu-vadd.spv"
        let bytes = Array.zeroCreate (words.Length * 4)
        for i in 0 .. words.Length - 1 do
            let bs = BitConverter.GetBytes(words.[i])
            Buffer.BlockCopy(bs, 0, bytes, i * 4, 4)
        File.WriteAllBytes(path, bytes)
        let psi = System.Diagnostics.ProcessStartInfo("spirv-val", path,
                                                       RedirectStandardError=true,
                                                       RedirectStandardOutput=true,
                                                       UseShellExecute=false)
        use p = System.Diagnostics.Process.Start(psi)
        p.WaitForExit()
        if p.ExitCode = 0 then Ok ()
        else
            let err = p.StandardError.ReadToEnd() + p.StandardOutput.ReadToEnd()
            Error (sprintf "spirv-val rejected output: %s" (err.Trim()))

/// SPIR-V f32 vadd validates too.
let private testSpirvVaddF32Validates () : Result<unit, string> =
    let q =
        <@ fun (a: Quotation.Buf<float32>)
               (b: Quotation.Buf<float32>)
               (c: Quotation.Buf<float32>) ->
              let i = Quotation.workitemX ()
              c.[i] <- a.[i] + b.[i] @>
    let k = Quotation.Compile.kernel "vadd_f32" (64, 1, 1) q.Raw
    let k = Ir.Optimize.cse k
    match SpirV.emit k with
    | Error e -> Error (sprintf "emit: %s" e)
    | Ok words ->
        let path = "/tmp/gpu-vadd-f32.spv"
        let bytes = Array.zeroCreate (words.Length * 4)
        for i in 0 .. words.Length - 1 do
            let bs = BitConverter.GetBytes(words.[i])
            Buffer.BlockCopy(bs, 0, bytes, i * 4, 4)
        File.WriteAllBytes(path, bytes)
        let psi = System.Diagnostics.ProcessStartInfo("spirv-val", path,
                                                       RedirectStandardError=true,
                                                       RedirectStandardOutput=true,
                                                       UseShellExecute=false)
        use p = System.Diagnostics.Process.Start(psi)
        p.WaitForExit()
        if p.ExitCode = 0 then Ok ()
        else
            let err = p.StandardError.ReadToEnd() + p.StandardOutput.ReadToEnd()
            Error (sprintf "spirv-val rejected output: %s" (err.Trim()))

/// Unified target abstraction: compile the same quotation for AmdGcn3
/// (bytes byte-identical to LLVM) and for SpirV (spirv-val accepts it).
/// Demonstrates that fsc's driver layer can plug into a single
/// `GpuTarget.compile` entry point regardless of what hardware shows up.
let private testGpuTargetCompileBoth () : Result<unit, string> =
    let q =
        <@ fun (a: Quotation.Buf<int32>)
               (b: Quotation.Buf<int32>)
               (c: Quotation.Buf<int32>) ->
              let i = Quotation.workitemX ()
              c.[i] <- a.[i] + b.[i] @>
    match GpuTarget.compileQuotation GpuTarget.Target.AmdGcn3 "vadd" (64,1,1) q.Raw with
    | Error e -> Error (sprintf "AmdGcn3: %s" e)
    | Ok amdBytes ->
        let expected = readU32s (Path.Combine(testsDir (), "vadd_gfx803.bin"))
        if amdBytes <> expected then
            Error (sprintf "AmdGcn3 bytes don't match LLVM (got %d words, expected %d)"
                           amdBytes.Length expected.Length)
        else
        match GpuTarget.compileQuotation GpuTarget.Target.SpirV "vadd" (64,1,1) q.Raw with
        | Error e -> Error (sprintf "SpirV: %s" e)
        | Ok spvBytes ->
            // Spot-check magic.
            if spvBytes.Length < 5 || spvBytes.[0] <> 0x07230203u then
                Error "SpirV: bad magic"
            else Ok ()

/// detectTarget on this host should return AmdGcn3 if our fake-PCI is up,
/// otherwise SpirV (since this is a virtio-gpu guest). Both are acceptable
/// — we just verify it doesn't crash and returns something sensible.
let private testGpuTargetDetect () : Result<unit, string> =
    let t = GpuTarget.detectTarget ()
    // Whatever we got, it should be representable in the type.
    match t with
    | GpuTarget.Target.AmdGcn3
    | GpuTarget.Target.IntelGen12
    | GpuTarget.Target.SpirV -> Ok ()

/// IR validator should reject a use-before-def.
let private testIrValidatorRejectsBadUse () : Result<unit, string> =
    let bad : Ir.Kernel = {
        Name = "bad"; Stage = Ir.Compute (1,1,1)
        Inputs = []; Outputs = []; Uniforms = []; Buffers = []; Textures = []; SharedBytes = 0
        Body = { Instrs = [
            Ir.Instr.Bin(0, Ir.Scalar Ir.I32, Ir.BinOp.Add, 99, 100)
            Ir.Instr.Return
        ] }
        NextId = 1
    }
    match Ir.Validate.kernel bad with
    | Error _ -> Ok ()
    | Ok ()   -> Error "expected validator to reject use of undefined %99"

let private baseTests : Test list = [
    { Name = "ir_builder_fresh_ids_monotonic";        Run = testIrBuilderIds }
    { Name = "ir_validator_rejects_use_before_def";   Run = testIrValidatorRejectsBadUse }
    { Name = "ir_vadd_interpreted_matches_reference"; Run = testIrVaddInterpreted }
    { Name = "ir_vadd_lowers_to_llvm_bytes";          Run = testIrVaddLowersToLlvmBytes }
    { Name = "ir_mul_lowered_executes_on_emulator";   Run = testIrMulLoweredExecutes }
    { Name = "quotation_vadd_interpreted";            Run = testQuotationVaddInterpreted }
    { Name = "quotation_vadd_lowers_to_llvm_bytes";   Run = testQuotationVaddLowersToLlvmBytes }
    { Name = "ir_vadd_f32_interpreted";               Run = testIrVaddF32Interpreted }
    { Name = "ir_vadd_f32_lowered_executes";          Run = testIrVaddF32LoweredExecutes }
    { Name = "quotation_vadd_f32_lowers_to_llvm_bytes"; Run = testQuotationVaddF32 }
    { Name = "gcn3_emulate_branchy_divergent_wave";   Run = testGcn3EmulateBranchy }
    { Name = "quotation_abs_if_else_interpreted";     Run = testQuotationAbsInterpreted }
    { Name = "gcn3_emulate_lds_demo";                 Run = testGcn3EmulateLdsDemo }
    { Name = "gcn3_emulate_sum_reduce";               Run = testGcn3EmulateSumReduce }
    { Name = "gcn3_emulate_fmax_f32";                 Run = testGcn3EmulateFmax }
    { Name = "spirv_vadd_i32_validates";              Run = testSpirvVaddValidates }
    { Name = "spirv_vadd_f32_validates";              Run = testSpirvVaddF32Validates }
    { Name = "gputarget_compile_amd_and_spirv";       Run = testGpuTargetCompileBoth }
    { Name = "gputarget_detect_returns_a_target";     Run = testGpuTargetDetect }
    { Name = "gcn3_decode_vadd_count";                Run = testGcn3DecodeVaddBytes }
    { Name = "gcn3_disasm_matches_llvm";              Run = testGcn3DisasmMatchesLlvm }
    { Name = "gcn3_emulate_vadd_wavefront";           Run = testGcn3EmulateVadd }
    { Name = "gcn3_emulate_saxpy_wavefront";          Run = testGcn3EmulateSaxpy }
    { Name = "gcn3_encoder_bytes_match_llvm_vadd";    Run = testGcn3EncoderRoundTripBytes "vadd_gfx803.bin" }
    { Name = "gcn3_encoder_bytes_match_llvm_saxpy";   Run = testGcn3EncoderRoundTripBytes "saxpy_gfx803.bin" }
    { Name = "gcn3_codegen_vadd_matches_llvm_bytes";  Run = testGcn3CodegenVaddBytesMatchLlvm }
    { Name = "gcn3_codegen_vadd_executes";            Run = testGcn3CodegenVaddExecutes }
    { Name = "gcn3_codegen_pointwise_mul_executes";   Run = testGcn3CodegenMulExecutes }
]

let private tests : Test list =
    baseTests
    @ [ for (n, f) in IntelTests.tests -> { Name = n; Run = f } ]
    @ [ for (n, f) in IntelBackendTests.tests -> { Name = n; Run = f } ]

let runAll (filter: string) : int =
    let mutable failed = 0
    let tests = tests |> List.filter (fun t -> filter = "" || t.Name.Contains filter)
    for t in tests do
        match t.Run() with
        | Ok ()    -> printfn "  ok   %s" t.Name
        | Error e  -> failed <- failed + 1; printfn "  FAIL %s : %s" t.Name e
    if failed = 0 then
        printfn "%d test(s) passed" (List.length tests); 0
    else
        printfn "%d test(s) failed" failed; 1
