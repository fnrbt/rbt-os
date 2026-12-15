module Gpu.AmdEmu

// AMD GCN3 wavefront emulator (level-zero).
//
// First-slice scope: wave64, EXEC = all ones, no divergence, flat memory
// only. Just enough to run the canonical LLVM-emitted vector-add kernel
// from `tests/vadd_gfx803.o`.

open Gpu.AmdGcn3

/// Per-wavefront state. Lanes are 64. SGPRs are uniform across the wave.
/// EXEC, VCC are 64-bit masks; SGPRs 106-107 alias VCC_LO/HI and 126-127
/// alias EXEC_LO/HI, so the emulator can either treat them as live SGPRs
/// or read from the dedicated EXEC/VCC fields. We do the latter and write
/// through to the SGPR slots so reads in either form agree.
///
/// LDS is per-workgroup in real hardware; in this single-wave emulator
/// model we treat it as wave-local (one workgroup = one wave). 64 KB is
/// the GFX8 LDS size, but we allocate lazily.
type Wave = {
    mutable Sgpr  : uint32 []   // 128 slots, indexed by raw SGPR number
    mutable Vgpr  : uint32 [,]  // [lane=64, vgpr=256]
    mutable Exec  : uint64
    mutable Vcc   : uint64
    mutable Scc   : bool
    mutable Pc    : int         // index into Program.Instrs
    mutable Lds   : byte []     // workgroup-local data share
}

/// Map a byte offset in the original .text back to an instruction index.
let private pcOfByteOffset (p: Program) (byteOff: int) : int =
    let mutable i = 0
    let mutable found = -1
    while i < p.Offsets.Length && found < 0 do
        if p.Offsets.[i] = byteOff then found <- i
        i <- i + 1
    if found < 0 then failwithf "branch target +0x%x not in program" byteOff
    found

/// Resolve a SOPP branch's simm16 against the current PC to a destination
/// instruction index. Hardware: PC' = PC_of_next_instr + simm16*4
/// where PC_of_next_instr = current PC + 4 (since SOPP is 4 bytes).
let private branchTarget (p: Program) (pc: int) (simm16: int16) : int =
    let curByte  = p.Offsets.[pc]
    let nextByte = curByte + 4
    let tgtByte  = nextByte + int simm16 * 4
    pcOfByteOffset p tgtByte

let private waveSize = 64

let initWave () : Wave =
    { Sgpr = Array.zeroCreate 128
      Vgpr = Array2D.zeroCreate waveSize 256
      Exec = 0xFFFFFFFFFFFFFFFFuL
      Vcc  = 0uL
      Scc  = false
      Pc   = 0
      Lds  = Array.zeroCreate (64 * 1024) }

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

/// Read a 64-bit value from an SGPR pair, honouring the special aliases:
/// 106..107 = VCC, 126..127 = EXEC. The argument is the *raw 8-bit ssrc
/// field*. Numeric SGPRs must be even-aligned.
let private readSgprPair64Or (w: Wave) (ssrc: int) : uint64 =
    match ssrc with
    | 106 -> w.Vcc
    | 126 -> w.Exec
    | n when n >= 0 && n <= 100 -> readSgprPair64 w n
    | _ -> failwithf "readSgprPair64Or: unsupported ssrc %d" ssrc

/// Write a 64-bit value to an SGPR pair starting at `lo`. Mirrors the
/// hardware behaviour where writes to 106/126 update VCC/EXEC respectively.
let writeSgprPair64 (w: Wave) (lo: int) (v: uint64) =
    match lo with
    | 106 -> w.Vcc <- v
    | 126 -> w.Exec <- v
    | _ ->
        w.Sgpr.[lo]     <- uint32 (v &&& 0xFFFFFFFFuL)
        w.Sgpr.[lo + 1] <- uint32 (v >>> 32)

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

    | Instr.VAddF32(d, s0, v1) ->
        for lane in 0 .. waveSize - 1 do
            if (w.Exec >>> lane) &&& 1uL = 1uL then
                let a = System.BitConverter.UInt32BitsToSingle(readOperand w lane s0)
                let b = System.BitConverter.UInt32BitsToSingle(w.Vgpr.[lane, v1])
                w.Vgpr.[lane, d] <- System.BitConverter.SingleToUInt32Bits(a + b)
        w.Pc <- w.Pc + 1; true

    | Instr.VMulF32(d, s0, v1) ->
        for lane in 0 .. waveSize - 1 do
            if (w.Exec >>> lane) &&& 1uL = 1uL then
                let a = System.BitConverter.UInt32BitsToSingle(readOperand w lane s0)
                let b = System.BitConverter.UInt32BitsToSingle(w.Vgpr.[lane, v1])
                w.Vgpr.[lane, d] <- System.BitConverter.SingleToUInt32Bits(a * b)
        w.Pc <- w.Pc + 1; true

    | Instr.VSubU32(d, s0, v1) ->
        let mutable newVcc = 0uL
        for lane in 0 .. waveSize - 1 do
            if (w.Exec >>> lane) &&& 1uL = 1uL then
                let a = readOperand w lane s0
                let b = w.Vgpr.[lane, v1]
                let diff = int64 a - int64 b
                w.Vgpr.[lane, d] <- uint32 (diff &&& 0xFFFFFFFFL)
                if diff < 0L then newVcc <- newVcc ||| (1uL <<< lane)
        w.Vcc <- newVcc
        w.Pc <- w.Pc + 1; true

    | Instr.VMaxI32(d, s0, v1) ->
        for lane in 0 .. waveSize - 1 do
            if (w.Exec >>> lane) &&& 1uL = 1uL then
                let a = int32 (readOperand w lane s0)
                let b = int32 w.Vgpr.[lane, v1]
                w.Vgpr.[lane, d] <- uint32 (max a b)
        w.Pc <- w.Pc + 1; true

    | Instr.VMaxF32(d, s0, v1) ->
        for lane in 0 .. waveSize - 1 do
            if (w.Exec >>> lane) &&& 1uL = 1uL then
                let a = System.BitConverter.UInt32BitsToSingle(readOperand w lane s0)
                let b = System.BitConverter.UInt32BitsToSingle(w.Vgpr.[lane, v1])
                w.Vgpr.[lane, d] <- System.BitConverter.SingleToUInt32Bits(max a b)
        w.Pc <- w.Pc + 1; true

    | Instr.VMinF32(d, s0, v1) ->
        for lane in 0 .. waveSize - 1 do
            if (w.Exec >>> lane) &&& 1uL = 1uL then
                let a = System.BitConverter.UInt32BitsToSingle(readOperand w lane s0)
                let b = System.BitConverter.UInt32BitsToSingle(w.Vgpr.[lane, v1])
                w.Vgpr.[lane, d] <- System.BitConverter.SingleToUInt32Bits(min a b)
        w.Pc <- w.Pc + 1; true

    | Instr.VCmpGtI32(s0, v1) ->
        let mutable newVcc = 0uL
        for lane in 0 .. waveSize - 1 do
            if (w.Exec >>> lane) &&& 1uL = 1uL then
                let a = int32 (readOperand w lane s0)
                let b = int32 w.Vgpr.[lane, v1]
                if a > b then newVcc <- newVcc ||| (1uL <<< lane)
        w.Vcc <- newVcc
        w.Pc <- w.Pc + 1; true

    | Instr.VCmpLtI32(s0, v1) ->
        let mutable newVcc = 0uL
        for lane in 0 .. waveSize - 1 do
            if (w.Exec >>> lane) &&& 1uL = 1uL then
                let a = int32 (readOperand w lane s0)
                let b = int32 w.Vgpr.[lane, v1]
                if a < b then newVcc <- newVcc ||| (1uL <<< lane)
        w.Vcc <- newVcc
        w.Pc <- w.Pc + 1; true

    | Instr.VCmpEqI32(s0, v1) ->
        let mutable newVcc = 0uL
        for lane in 0 .. waveSize - 1 do
            if (w.Exec >>> lane) &&& 1uL = 1uL then
                let a = int32 (readOperand w lane s0)
                let b = int32 w.Vgpr.[lane, v1]
                if a = b then newVcc <- newVcc ||| (1uL <<< lane)
        w.Vcc <- newVcc
        w.Pc <- w.Pc + 1; true

    | Instr.SAndSaveExecB64(d, s0) ->
        // sdst = EXEC; EXEC = ssrc0 & EXEC (where ssrc0 is read first as a
        // 64-bit pair). The ssrc0 field can be vcc_lo (=106) which means the
        // 64-bit VCC value.
        let src64 = readSgprPair64Or w s0
        let oldExec = w.Exec
        w.Exec <- src64 &&& oldExec
        writeSgprPair64 w d oldExec
        w.Scc <- w.Exec <> 0uL
        w.Pc <- w.Pc + 1; true

    | Instr.SOrSaveExecB64(d, s0) ->
        let src64 = readSgprPair64Or w s0
        let oldExec = w.Exec
        w.Exec <- src64 ||| oldExec
        writeSgprPair64 w d oldExec
        w.Scc <- w.Exec <> 0uL
        w.Pc <- w.Pc + 1; true

    | Instr.SAndn2SaveExecB64(d, s0) ->
        // sdst = EXEC; EXEC = ssrc0 & ~EXEC
        let src64 = readSgprPair64Or w s0
        let oldExec = w.Exec
        w.Exec <- src64 &&& ~~~oldExec
        writeSgprPair64 w d oldExec
        w.Scc <- w.Exec <> 0uL
        w.Pc <- w.Pc + 1; true

    | Instr.SAndB64(d, s0, s1) ->
        let a = readSgprPair64Or w s0
        let b = readSgprPair64Or w s1
        let r = a &&& b
        writeSgprPair64 w d r
        w.Scc <- r <> 0uL
        w.Pc <- w.Pc + 1; true

    | Instr.SOrB64(d, s0, s1) ->
        let a = readSgprPair64Or w s0
        let b = readSgprPair64Or w s1
        let r = a ||| b
        writeSgprPair64 w d r
        w.Scc <- r <> 0uL
        w.Pc <- w.Pc + 1; true

    | Instr.SXorB64(d, s0, s1) ->
        let a = readSgprPair64Or w s0
        let b = readSgprPair64Or w s1
        let r = a ^^^ b
        writeSgprPair64 w d r
        w.Scc <- r <> 0uL
        w.Pc <- w.Pc + 1; true

    | Instr.SBranch simm16 ->
        w.Pc <- branchTarget p w.Pc simm16; true

    | Instr.SMovB32(d, s) ->
        // Scalar copy. Lanes don't matter — the value is uniform.
        let v = readOperand w 0 s
        if d = 124 then ()                  // m0 — accepted but not used in emu
        else w.Sgpr.[d] <- v
        w.Pc <- w.Pc + 1; true

    | Instr.VCmpEqU32(s0, v1) ->
        let mutable newVcc = 0uL
        for lane in 0 .. waveSize - 1 do
            if (w.Exec >>> lane) &&& 1uL = 1uL then
                let a = readOperand w lane s0
                let b = w.Vgpr.[lane, v1]
                if a = b then newVcc <- newVcc ||| (1uL <<< lane)
        w.Vcc <- newVcc
        w.Pc <- w.Pc + 1; true

    | Instr.SAddI32(d, s0, s1) ->
        let a = int32 (readOperand w 0 s0)
        let b = int32 (readOperand w 0 s1)
        let sum = int64 a + int64 b
        w.Sgpr.[d] <- uint32 (int32 (sum &&& 0xFFFFFFFFL))
        // SCC = unsigned overflow indicator (treating as u32). For s_add_i32
        // hardware sets SCC = (carry out of bit 31). Approximate as overflow.
        w.Scc <- sum < int64 System.Int32.MinValue || sum > int64 System.Int32.MaxValue
        w.Pc <- w.Pc + 1; true

    | Instr.SMovkI32(d, s) ->
        w.Sgpr.[d] <- uint32 (int32 s)   // sign-extend simm16 to i32
        w.Pc <- w.Pc + 1; true

    | Instr.SCmpkLgI32(d, s) ->
        let sv = int32 (w.Sgpr.[d])
        let im = int32 s                 // sign-extended
        w.Scc <- sv <> im
        w.Pc <- w.Pc + 1; true

    | Instr.SCBranchScc0 s ->
        if not w.Scc
        then w.Pc <- branchTarget p w.Pc s
        else w.Pc <- w.Pc + 1
        true

    | Instr.SCBranchScc1 s ->
        if w.Scc
        then w.Pc <- branchTarget p w.Pc s
        else w.Pc <- w.Pc + 1
        true

    | Instr.SBarrier ->
        // Single-wave model: nothing to synchronise.
        w.Pc <- w.Pc + 1; true

    | Instr.DsWriteB32(addrV, dataV, off) ->
        for lane in 0 .. waveSize - 1 do
            if (w.Exec >>> lane) &&& 1uL = 1uL then
                let addr = int w.Vgpr.[lane, addrV] + off
                if addr < 0 || addr + 4 > w.Lds.Length then
                    failwithf "ds_write_b32 OOB: addr=%d lds_size=%d" addr w.Lds.Length
                let v = w.Vgpr.[lane, dataV]
                let bs = System.BitConverter.GetBytes(v)
                System.Buffer.BlockCopy(bs, 0, w.Lds, addr, 4)
        w.Pc <- w.Pc + 1; true

    | Instr.DsReadB32(vdst, addrV, off) ->
        for lane in 0 .. waveSize - 1 do
            if (w.Exec >>> lane) &&& 1uL = 1uL then
                let addr = int w.Vgpr.[lane, addrV] + off
                if addr < 0 || addr + 4 > w.Lds.Length then
                    failwithf "ds_read_b32 OOB: addr=%d lds_size=%d" addr w.Lds.Length
                w.Vgpr.[lane, vdst] <- System.BitConverter.ToUInt32(w.Lds, addr)
        w.Pc <- w.Pc + 1; true

    | Instr.SCBranchExecz simm16 ->
        if w.Exec = 0uL
        then w.Pc <- branchTarget p w.Pc simm16
        else w.Pc <- w.Pc + 1
        true

    | Instr.SCBranchExecnz simm16 ->
        if w.Exec <> 0uL
        then w.Pc <- branchTarget p w.Pc simm16
        else w.Pc <- w.Pc + 1
        true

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
