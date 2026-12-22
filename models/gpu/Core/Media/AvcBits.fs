/// Bitstream writer (with H.264 emulation prevention) and the CABAC
/// arithmetic encoder (ITU-T H.264 9.3.4) for the VDBox PAK model.
module FakeGpu.Media.AvcBits

open System
open FakeGpu.Media.AvcTables

/// MSB-first bit writer.  Bytes pass through the emulation-prevention filter
/// (0x000000..0x000003 -> 0x000003xx) while `Ep` is set, as the PAK's
/// bitstream output unit does for slice data and for insert objects that ask
/// for it (MFX_PAK_INSERT_OBJECT EmulationFlag).
type BitWriter() =
    let out = ResizeArray<byte>(1 <<< 16)
    let mutable acc = 0u
    let mutable nacc = 0
    let mutable zeros = 0
    /// Emulation prevention for bytes completed from now on.
    member val Ep = false with get, set
    /// Bytes still exempt from emulation prevention (start code + NAL header).
    member val EpSkip = 0 with get, set
    member _.Bytes = out
    member _.Count = out.Count
    member _.PendingBits = nacc
    member _.ByteAligned = nacc = 0
    member this.PutByte(b: byte) =
        if this.EpSkip > 0 then
            this.EpSkip <- this.EpSkip - 1
            out.Add b
            zeros <- (if b = 0uy then zeros + 1 else 0)
        else
            if this.Ep && zeros >= 2 && b <= 3uy then
                out.Add 3uy
                zeros <- 0
            out.Add b
            zeros <- (if b = 0uy then zeros + 1 else 0)
    /// Forget the zero run (a new NAL unit starts; start codes are not filtered).
    member _.ResetEp() = zeros <- 0
    member this.Bit(b: int) =
        acc <- (acc <<< 1) ||| uint32 (b &&& 1)
        nacc <- nacc + 1
        if nacc = 8 then
            this.PutByte(byte acc)
            acc <- 0u
            nacc <- 0
    /// n bits (n <= 32) of v, MSB first.
    member this.U(n: int, v: uint32) =
        for i in n - 1 .. -1 .. 0 do this.Bit(int ((v >>> i) &&& 1u))
    member this.Ue(v: int) =
        let x = uint32 v + 1u
        let len = 32 - Numerics.BitOperations.LeadingZeroCount x
        this.U(len - 1, 0u)
        this.U(len, x)
    member this.Se(v: int) = this.Ue(if v > 0 then 2 * v - 1 else -2 * v)
    /// rbsp_trailing_bits: stop bit + zero alignment.
    member this.Trailing() =
        this.Bit 1
        while nacc <> 0 do this.Bit 0
    member this.AlignZero() = while nacc <> 0 do this.Bit 0
    member this.AlignOne() = while nacc <> 0 do this.Bit 1

/// CABAC context models: pStateIdx and valMPS per ctxIdx.
type CabacCtx() =
    member val State = Array.zeroCreate<byte> 1024
    member val Mps = Array.zeroCreate<byte> 1024
    /// 9.3.1.1 initialisation for a slice (cabacInitIdc -1 = I/SI slice).
    member this.Init(sliceQp: int, cabacInitIdc: int) =
        let qp = max 0 (min 51 sliceQp)
        for i in 0 .. 1023 do
            let m, n =
                if cabacInitIdc < 0 then cabacInitI.[2 * i], cabacInitI.[2 * i + 1]
                else
                    let b = (cabacInitIdc * 1024 + i) * 2
                    cabacInitPB.[b], cabacInitPB.[b + 1]
            let pre = max 1 (min 126 (((m * qp) >>> 4) + n))
            if pre <= 63 then
                this.State.[i] <- byte (63 - pre)
                this.Mps.[i] <- 0uy
            else
                this.State.[i] <- byte (pre - 64)
                this.Mps.[i] <- 1uy

/// CABAC arithmetic encoder (9.3.4.2-9.3.4.6) writing into a BitWriter.
type CabacEnc(w: BitWriter, ctx: CabacCtx) =
    let mutable low = 0
    let mutable range = 510
    let mutable firstBit = true
    let mutable outstanding = 0
    let putBit (b: int) =
        if firstBit then firstBit <- false else w.Bit b
        while outstanding > 0 do
            w.Bit(1 - b)
            outstanding <- outstanding - 1
    let renorm () =
        while range < 256 do
            if low < 256 then putBit 0
            elif low >= 512 then
                low <- low - 512
                putBit 1
            else
                low <- low - 256
                outstanding <- outstanding + 1
            range <- range <<< 1
            low <- low <<< 1
    /// Number of bins coded (statistics).
    member val Bins = 0 with get, set
    member _.Ctx = ctx
    member this.Decision(ctxIdx: int, bin: int) =
        this.Bins <- this.Bins + 1
        let s = int ctx.State.[ctxIdx]
        let mps = int ctx.Mps.[ctxIdx]
        let rLps = rangeTabLps.[4 * s + ((range >>> 6) &&& 3)]
        range <- range - rLps
        if bin <> mps then
            low <- low + range
            range <- rLps
            if s = 0 then ctx.Mps.[ctxIdx] <- byte (1 - mps)
            ctx.State.[ctxIdx] <- byte transIdxLps.[s]
        else
            ctx.State.[ctxIdx] <- byte (min (s + 1) 62)
        renorm ()
    member this.Bypass(bin: int) =
        this.Bins <- this.Bins + 1
        low <- low <<< 1
        if bin <> 0 then low <- low + range
        if low >= 1024 then
            putBit 1
            low <- low - 1024
        elif low < 512 then putBit 0
        else
            low <- low - 512
            outstanding <- outstanding + 1
    /// Terminate bin (end_of_slice_flag, I_PCM); bin 1 flushes the engine,
    /// writing the rbsp_stop_one_bit as its last bit (9.3.4.5).
    member this.Terminate(bin: int) =
        this.Bins <- this.Bins + 1
        range <- range - 2
        if bin <> 0 then
            low <- low + range
            range <- 2
            renorm ()
            putBit ((low >>> 9) &&& 1)
            w.U(2, uint32 (((low >>> 7) &&& 3) ||| 1))
        else renorm ()
