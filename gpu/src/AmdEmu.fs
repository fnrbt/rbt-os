module Gpu.AmdEmu

// AMD GCN3 wavefront emulator (level-zero).
//
// First-slice scope: wave64, EXEC = all ones, no divergence, flat memory
// only. Just enough to run the canonical LLVM-emitted vector-add kernel
// from `tests/vadd_gfx803.o`.

open Gpu.AmdGcn3

/// Per-wavefront state. Lanes are 64. SGPRs are uniform across the wave.
type Wave = {
    mutable Sgpr  : uint32 []   // 128 slots, indexed by raw SGPR number
    mutable Vgpr  : uint32 [,]  // [lane=64, vgpr=256]
    mutable Exec  : uint64
    mutable Vcc   : uint64
    mutable Scc   : bool
    mutable Pc    : int         // index into Program.Instrs
}

let private waveSize = 64

let initWave () : Wave =
    { Sgpr = Array.zeroCreate 128
      Vgpr = Array2D.zeroCreate waveSize 256
      Exec = 0xFFFFFFFFFFFFFFFFuL
      Vcc  = 0uL
      Scc  = false
      Pc   = 0 }

/// Read a 9-bit Operand into a per-lane value. Scalar sources return the
/// same value on every lane.
let private readOperand (w: Wave) (lane: int) (o: Operand) : uint32 =
    match o with
    | OpSgpr s       -> w.Sgpr.[s]
    | OpVcc          -> uint32 (w.Vcc &&& 0xFFFFFFFFuL)
    | OpVccHi        -> uint32 (w.Vcc >>> 32)
    | OpExec         -> uint32 (w.Exec &&& 0xFFFFFFFFuL)
    | OpExecHi       -> uint32 (w.Exec >>> 32)
    | OpM0           -> w.Sgpr.[124]
    | OpInlineInt i  -> uint32 i
    | OpInlineFloat f -> System.BitConverter.SingleToUInt32Bits(f)
    | OpLiteral u    -> u
    | OpVgpr v       -> w.Vgpr.[lane, v]

/// Read a 64-bit value from a consecutive SGPR pair (lo, lo+1).
let readSgprPair64 (w: Wave) (lo: int) : uint64 =
    (uint64 w.Sgpr.[lo]) ||| ((uint64 w.Sgpr.[lo + 1]) <<< 32)

/// Read a 64-bit value from a consecutive VGPR pair on one lane.
let readVgprPair64 (w: Wave) (lane: int) (lo: int) : uint64 =
    (uint64 w.Vgpr.[lane, lo]) ||| ((uint64 w.Vgpr.[lane, lo + 1]) <<< 32)

/// Flat memory model: a single byte buffer indexed by 64-bit address.
/// Out-of-range accesses error so emulator bugs don't silently corrupt.
type Memory = {
    Bytes : byte []
    /// Base virtual address that `Bytes.[0]` represents in the kernel's
    /// flat address space.
    Base  : uint64
}

let private read32 (m: Memory) (addr: uint64) : uint32 =
    let off = int (addr - m.Base)
    if off < 0 || off + 4 > m.Bytes.Length then
        failwithf "flat read out of bounds: addr=0x%016x base=0x%016x size=%d"
            addr m.Base m.Bytes.Length
    System.BitConverter.ToUInt32(m.Bytes, off)

let private write32 (m: Memory) (addr: uint64) (v: uint32) =
    let off = int (addr - m.Base)
    if off < 0 || off + 4 > m.Bytes.Length then
        failwithf "flat write out of bounds: addr=0x%016x base=0x%016x size=%d"
            addr m.Base m.Bytes.Length
    let bs = System.BitConverter.GetBytes(v)
    System.Buffer.BlockCopy(bs, 0, m.Bytes, off, 4)

/// Execute one instruction. Advances PC. Returns false when s_endpgm is hit.
let private step (w: Wave) (mem: Memory) (p: Program) : bool =
    let instr = p.Instrs.[w.Pc]
    match instr with
    | Instr.SEndpgm ->
        false

    | Instr.SWaitcnt(_, _, _) ->
        // Memory ops in this emulator are synchronous, so the wait is a nop.
        w.Pc <- w.Pc + 1; true

    | Instr.SLoadDword(n, sdst, sbase, off, _glc) ->
        let baseAddr = readSgprPair64 w (sbase * 2)
        for k in 0 .. n - 1 do
            let addr = baseAddr + uint64 (off + k * 4)
            w.Sgpr.[sdst + k] <- read32 mem addr
        w.Pc <- w.Pc + 1; true

    | Instr.VMovB32(d, src) ->
        for lane in 0 .. waveSize - 1 do
            if (w.Exec >>> lane) &&& 1uL = 1uL then
                w.Vgpr.[lane, d] <- readOperand w lane src
        w.Pc <- w.Pc + 1; true

    | Instr.VLshlRevB32(d, s0, v1) ->
        for lane in 0 .. waveSize - 1 do
            if (w.Exec >>> lane) &&& 1uL = 1uL then
                let shift = (readOperand w lane s0) &&& 0x1Fu
                let v     = w.Vgpr.[lane, v1]
                w.Vgpr.[lane, d] <- v <<< int shift
        w.Pc <- w.Pc + 1; true

    | Instr.VAddU32(d, s0, v1) ->
        let mutable newVcc = 0uL
        for lane in 0 .. waveSize - 1 do
            if (w.Exec >>> lane) &&& 1uL = 1uL then
                let a = readOperand w lane s0
                let b = w.Vgpr.[lane, v1]
                let sum = uint64 a + uint64 b
                w.Vgpr.[lane, d] <- uint32 sum
                if sum > 0xFFFFFFFFuL then
                    newVcc <- newVcc ||| (1uL <<< lane)
        w.Vcc <- newVcc
        w.Pc <- w.Pc + 1; true

    | Instr.VAddcU32(d, s0, v1) ->
        let mutable newVcc = 0uL
        for lane in 0 .. waveSize - 1 do
            if (w.Exec >>> lane) &&& 1uL = 1uL then
                let a = readOperand w lane s0
                let b = w.Vgpr.[lane, v1]
                let cin = (w.Vcc >>> lane) &&& 1uL
                let sum = uint64 a + uint64 b + cin
                w.Vgpr.[lane, d] <- uint32 sum
                if sum > 0xFFFFFFFFuL then
                    newVcc <- newVcc ||| (1uL <<< lane)
        w.Vcc <- newVcc
        w.Pc <- w.Pc + 1; true

    | Instr.FlatLoadDword(d, a) ->
        for lane in 0 .. waveSize - 1 do
            if (w.Exec >>> lane) &&& 1uL = 1uL then
                let addr = readVgprPair64 w lane a
                w.Vgpr.[lane, d] <- read32 mem addr
        w.Pc <- w.Pc + 1; true

    | Instr.VMulLoU32(d, s0, s1) ->
        for lane in 0 .. waveSize - 1 do
            if (w.Exec >>> lane) &&& 1uL = 1uL then
                let a = readOperand w lane s0
                let b = readOperand w lane s1
                w.Vgpr.[lane, d] <- uint32 ((uint64 a * uint64 b) &&& 0xFFFFFFFFuL)
        w.Pc <- w.Pc + 1; true

    | Instr.FlatStoreDword(a, data) ->
        for lane in 0 .. waveSize - 1 do
            if (w.Exec >>> lane) &&& 1uL = 1uL then
                let addr = readVgprPair64 w lane a
                let v    = w.Vgpr.[lane, data]
                write32 mem addr v
        w.Pc <- w.Pc + 1; true

/// Run until s_endpgm. Step cap is a safety net; vector-add finishes in
/// 18 cycles in this emulator.
let run (w: Wave) (mem: Memory) (p: Program) (maxSteps: int) : Result<int, string> =
    let mutable steps = 0
    let mutable running = true
    let mutable err = None
    while running && steps < maxSteps && err.IsNone do
        try
            running <- step w mem p
            steps <- steps + 1
        with ex ->
            err <- Some ex.Message
    match err with
    | Some msg -> Error msg
    | None when running -> Error (sprintf "step cap %d exceeded" maxSteps)
    | None              -> Ok steps
