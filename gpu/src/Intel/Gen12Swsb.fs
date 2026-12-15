module Gpu.Intel.Gen12Swsb

// Software scoreboard (SWSB) annotation for Gfx12.0 code: fills each
// instruction's RegDist / SBID fields and inserts SYNC instructions, so that
// the program is free of data hazards on hardware that does not interlock
// GRF access (see Gen12Emu's strict mode, which checks exactly this).
//
// The dependency model is Mesa's (brw_lower_scoreboard.cpp) for Gfx12.0:
//  * in-order instructions (everything except send/math/sync) form one pipe
//    and are counted; RegDist N waits for the in-order instruction N back
//    (and, completing in order, all before it). Producers more than 10 back
//    are complete. RaW needs a wait; WaW between in-order instructions does
//    not; WaR only when one side is out-of-order.
//  * send/math are out-of-order and each sets an SBID token, allocated
//    round-robin over 16 (setting a busy token stalls until it is free).
//    A consumer of their destination waits $n.dst; an overwrite of their
//    sources waits $n.src.
//  * Wa_1407528679: a NoMask producer is only waited for by NoMask
//    instructions (a masked instruction that runs with every channel
//    disabled skips its waits), so such waits go in a (W) sync.nop.
//
// Control flow is handled structurally rather than with Mesa's global
// dataflow (the input is the structured IF/ELSE/ENDIF/WHILE/BREAK/CONT code
// IntelBackend emits):
//  * every branch instruction carries RegDist 1, so no in-order dependency
//    crosses a branch;
//  * a (W) sync.allwr precedes every WHILE/BREAK/CONT, so no out-of-order
//    dependency crosses a loop edge;
//  * the else arm starts from the merge of the state at IF and at the end of
//    the then arm (divergent channels run both arms in sequence), and at
//    ENDIF the pending out-of-order dependencies of both arms are merged.
// Simple and sound; a dataflow version would need fewer waits.

open System.Collections.Generic
open Gpu.Intel.Gen12Types
open Gpu.Intel.Gen12Decode

/// Number of scoreboarded registers: r0..r127, then acc0..acc9.
let private NRegs = 138

/// Registers an instruction reads and writes (static; direct operands only).
let footprint (inst: Inst) : int list * int list =
    let reads = HashSet<int>()
    let writes = HashSet<int>()
    let op = inst.Op
    let fmt = Ops.format op
    let regOf (o: Operand) (byteOff: int) : int =
        if o.File = File.Grf then byteOff / 32
        else 128 + byteOff / 32                       // accumulator
    let tracked (o: Operand) =
        o.File = File.Grf || (o.File = File.Arf && (o.Nr &&& 0xF0) = Arf.Accumulator)
    let baseOf (o: Operand) =
        if o.File = File.Grf then o.Nr * 32 + o.SubNr else (o.Nr &&& 0xF) * 32 + o.SubNr
    match fmt with
    | Format.Send ->
        let desc = inst.DescImm
        if inst.DescIsReg || inst.ExDescIsReg then failwith "swsb: register send descriptors are not supported"
        let mlen = int ((desc >>> 25) &&& 0xFu)
        let rlen = int ((desc >>> 20) &&& 0x1Fu)
        let exMlen = int ((inst.ExDescImm >>> 6) &&& 0x1Fu)
        let add (set: HashSet<int>) (o: Operand) n =
            if o.File = File.Grf then
                for r in o.Nr .. min 127 (o.Nr + n - 1) do set.Add r |> ignore
        add reads inst.Src0 mlen
        add reads inst.Src1 exMlen
        add writes inst.Dst rlen
    | Format.OneSrc | Format.TwoSrc | Format.ThreeSrc ->
        let three = (fmt = Format.ThreeSrc)
        for k in 0 .. numSources inst - 1 do
            let o = inst.Src k
            if tracked o then
                if o.Indirect then failwith "swsb: indirect operands are not supported"
                let size = Ty.sizeBytes o.Type
                let w = max 1 o.Width
                for i in 0 .. inst.ExecSize - 1 do
                    let inner =
                        if three && k = 2 then i * o.HStride * size
                        else ((i / w) * o.VStride + (i % w) * o.HStride) * size
                    let off = baseOf o + inner
                    reads.Add (regOf o off) |> ignore
                    reads.Add (regOf o (off + size - 1)) |> ignore
        let d = inst.Dst
        if Ops.hasDst op && tracked d then
            if d.Indirect then failwith "swsb: indirect operands are not supported"
            let size = Ty.sizeBytes d.Type
            for i in 0 .. inst.ExecSize - 1 do
                let off = baseOf d + i * (max 1 d.HStride) * size
                writes.Add (regOf d off) |> ignore
                writes.Add (regOf d (off + size - 1)) |> ignore
    | _ -> ()
    (List.ofSeq reads, List.ofSeq writes)

/// Pending out-of-order dependencies: per register, tokens of in-flight
/// writers and readers.
type private Pending() =
    member val Writers : HashSet<int>[] = Array.init NRegs (fun _ -> HashSet<int>())
    member val Readers : HashSet<int>[] = Array.init NRegs (fun _ -> HashSet<int>())
    member p.Copy () =
        let q = Pending()
        for r in 0 .. NRegs - 1 do
            q.Writers.[r].UnionWith p.Writers.[r]
            q.Readers.[r].UnionWith p.Readers.[r]
        q
    member p.Merge (q: Pending) =
        for r in 0 .. NRegs - 1 do
            p.Writers.[r].UnionWith q.Writers.[r]
            p.Readers.[r].UnionWith q.Readers.[r]
    member p.ResolveDst (t: int) =
        for r in 0 .. NRegs - 1 do
            p.Writers.[r].Remove t |> ignore
            p.Readers.[r].Remove t |> ignore
    member p.ResolveSrc (t: int) =
        for r in 0 .. NRegs - 1 do p.Readers.[r].Remove t |> ignore
    member p.Clear () =
        for r in 0 .. NRegs - 1 do
            p.Writers.[r].Clear()
            p.Readers.[r].Clear()

let private sync (func: int) (sw: Swsb) =
    let i = Inst(Op = Ops.SYNC, ExecSize = 1, NoMask = true, SyncFunc = func, Swsb = sw,
                 Dst = Operand(File = File.Arf, Nr = Arf.Null, Type = Ty.UD, HStride = 1),
                 Src0 = Operand(File = File.Arf, Nr = Arf.Null, Type = Ty.UD, VStride = 0, Width = 1, HStride = 0))
    i.Src1 <- Operand(File = File.Bad)
    i

let private noSwsb : Swsb = { RegDist = 0; Pipe = Pipe.None; Sbid = 0; Mode = 0 }

/// Annotate `insts` (structured control flow, SWSB fields ignored) and
/// insert SYNC instructions. WHILE JIPs, which must be set on input, are
/// remapped; other jump targets are left unset (File.Bad) for
/// Gen12Encode.fillJumps.
let schedule (insts: Inst[]) : Inst[] =
    let out = List<Inst>()
    let firstOut = Array.zeroCreate (insts.Length + 1)
    // in-order state
    let wJp = Array.create NRegs System.Int64.MinValue
    let wNoMask = Array.zeroCreate<bool> NRegs
    let rJp = Array.create NRegs System.Int64.MinValue
    let rNoMask = Array.zeroCreate<bool> NRegs
    let mutable jp = 0L
    let mutable doneUpTo = -1L
    // out-of-order state
    let mutable pend = Pending()
    let tokNoMask = Array.zeroCreate<bool> 16
    let mutable nextTok = 0
    // IF stack: (state after IF, then-arm state once ELSE is seen)
    let ifStack = Stack<Pending * Pending option>()
    let whileSrc = Dictionary<int, int>()         // index of WHILE -> old loop start
    for k in 0 .. insts.Length - 1 do
        let inst = insts.[k]
        if inst.Op = Ops.WHILE then
            whileSrc.[k] <- k + int (int32 (uint32 inst.Src0.Imm)) / 16
    for k in 0 .. insts.Length - 1 do
        let inst = insts.[k]
        firstOut.[k] <- out.Count
        let op = inst.Op
        let unord = isUnordered op
        let isEot = Ops.isSend op && inst.Eot
        let isBranch = Ops.isBranch op
        let inOrder = not unord && op <> Ops.SYNC
        if op = Ops.WHILE || op = Ops.BREAK || op = Ops.CONT then
            out.Add (sync 3 noSwsb)                   // sync.allwr
            pend.Clear()
        let c = jp
        let (reads, writes) = footprint inst
        let live (p: int64) = p > doneUpTo && c - p <= 10L
        // ordered dependencies: (distance, producer NoMask)
        let ordered = List<int64 * bool>()
        for r in reads do
            if live wJp.[r] then ordered.Add((c - wJp.[r], wNoMask.[r]))
        if unord then
            for r in writes do
                if live wJp.[r] then ordered.Add((c - wJp.[r], wNoMask.[r]))
                if live rJp.[r] then ordered.Add((c - rJp.[r], rNoMask.[r]))
        // unordered dependencies: token -> needs dst (true) or only src (false)
        let waits = SortedDictionary<int, bool>()
        let need t isDst = waits.[t] <- (isDst || (match waits.TryGetValue t with | true, v -> v | _ -> false))
        for r in reads do
            for t in pend.Writers.[r] do need t true
        for r in writes do
            for t in pend.Writers.[r] do need t true
            for t in pend.Readers.[r] do need t false
        // RegDist: branches always wait for everything in-order
        let mutable dist = if isBranch then 1L else (if ordered.Count = 0 then 0L else ordered |> Seq.map fst |> Seq.min)
        let distNoMask = ordered |> Seq.exists (fun (d, nm) -> nm && d <= 10L)
        let mutable sw = noSwsb
        let bakeDist = dist > 0L && (inst.NoMask || not distNoMask || isBranch)
        if dist > 0L && not bakeDist then
            out.Add (sync 0 { noSwsb with RegDist = int (min 7L dist) })
        if bakeDist then sw <- { sw with RegDist = int (min 7L dist) }
        // unordered waits: bake at most one into the instruction itself
        let mutable baked = -1
        if not unord && not isEot then
            for KeyValue (t, isDst) in waits do
                if baked < 0 && (inst.NoMask || not tokNoMask.[t]) && (isDst || sw.RegDist = 0) then
                    baked <- t
                    sw <- { sw with Sbid = t; Mode = (if isDst then SbidMode.Dst else SbidMode.Src) }
        for KeyValue (t, isDst) in waits do
            if t <> baked then
                out.Add (sync 0 { noSwsb with Sbid = t; Mode = (if isDst then SbidMode.Dst else SbidMode.Src) })
        // effects of the waits
        if dist > 0L then doneUpTo <- max doneUpTo (c - dist)
        for KeyValue (t, isDst) in waits do
            if isDst then pend.ResolveDst t else pend.ResolveSrc t
        // the instruction itself
        if unord && not isEot then
            let t = nextTok
            nextTok <- (nextTok + 1) % 16
            pend.ResolveDst t                          // setting a busy token stalls
            tokNoMask.[t] <- inst.NoMask
            sw <- { sw with Sbid = t; Mode = SbidMode.Set }
            for r in writes do
                pend.Writers.[r].Clear()
                pend.Writers.[r].Add t |> ignore
            for r in reads do pend.Readers.[r].Add t |> ignore
        inst.Swsb <- sw
        out.Add inst
        if inOrder then
            for r in writes do
                wJp.[r] <- c
                wNoMask.[r] <- inst.NoMask
            for r in reads do
                rJp.[r] <- c
                rNoMask.[r] <- inst.NoMask
            jp <- c + 1L
        // structured control flow
        if op = Ops.IF then ifStack.Push((pend.Copy(), None))
        elif op = Ops.ELSE then
            let (atIf, _) = ifStack.Pop()
            ifStack.Push((atIf, Some pend))
            // SIMD divergence: the else arm runs after the then arm for the
            // other channels, or straight from the IF when no channel took
            // the then arm, so it starts from both states.
            let elseIn = pend.Copy()
            elseIn.Merge atIf
            pend <- elseIn
        elif op = Ops.ENDIF then
            match ifStack.Pop() with
            | (atIf, None) -> pend.Merge atIf
            | (atIf, Some thenArm) ->
                // either arm (or, with no channel enabled, both) may be skipped
                pend.Merge thenArm
                pend.Merge atIf
    firstOut.[insts.Length] <- out.Count
    let res = out.ToArray()
    for KeyValue (k, start) in whileSrc do
        let at = firstOut.[k] + (res.[firstOut.[k] ..] |> Array.findIndex (fun i -> obj.ReferenceEquals(i, insts.[k])))
        insts.[k].Src0 <- Operand(File = File.Imm, Type = Ty.D, Imm = uint64 (uint32 (16 * (firstOut.[start] - at))))
    res
