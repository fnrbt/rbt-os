/// AMD SoC power management controller as Linux's amd_pmc driver sees it
/// (drivers/platform/x86/amd/pmc, arch/x86/kernel/amd_node.c, v7.0):
///
/// * The root complex at PCI 00:00.0 (1022:15d0 Raven/Picasso, 1022:1630
///   Renoir/Cezanne) carries the SMN index/data pair at config 0x60/0x64 (and
///   0xb8/0xbc).  amd_pmc reads SMN 0x13B102E8 (base bits 31:20) and
///   0x13B102EC (base bits 47:32 in 15:0) and maps the SMU mailbox at
///   base + 0x10000 (4 KiB).
/// * Mailbox: message 0x538, argument 0x9BC, response 0x980 (0 = busy,
///   1 = OK, 0xFC busy, 0xFD prereq, 0xFE unknown, 0xFF failed).  The
///   response is 0 from the message write until the SMU answers (after
///   ResponseNs); a result goes back in the argument register.
/// * Messages: Picasso 1 TEST, 2 OS_HINT (no logging, no version message);
///   Renoir/Cezanne 1 TEST, 2 GETSMUVERSION, 3 OS_HINT, 4/5 LOG_GETDRAM_ADDR
///   HI/LO, 6 LOG_START, 7 LOG_RESET, 8 LOG_DUMP_DATA, 9 GET_SUP_CONSTRAINTS.
/// * OS hint, argument bit 0 = 1: the OS is about to idle (s2idle prepare);
///   argument 0: the OS is back (restore).  The window between them is the
///   S0i3 residency.  LOG_DUMP_DATA writes struct smu_metrics (592 bytes) to
///   the SMU log window whose address messages 4/5 return.
/// * Cezanne scratch 0x94 (SMU >= 55.37) holds the s0i3 idle mask.
/// * FCH S0i3 timestamps at 0xFED81100 + 0x30/0x34 (entry) and 0x38/0x3C
///   (exit), a 48 MHz count (Linux's s0ix_stats divides by 48).
/// * STB: SMN 0x03E30600 (AMD_STB_PMI_0); a write appends a 32-bit entry,
///   a read returns the oldest one.
namespace FakeFch

open System
open System.Collections.Generic
open FakeHid

type PmcProfile =
    | Picasso
    | Cezanne

type PmcOptions =
    { Profile: PmcProfile
      /// 1 MiB-aligned base reported through SMN; the mailbox is at +0x10000.
      Base: uint64
      /// Guest-physical address of the SMU log window (messages 4/5).
      MetricsAddr: uint64
      SscBase: uint64
      SmuVersion: uint32
      ActiveIps: uint32
      IdleMask: uint32
      ResponseNs: int64 }

module PmcOptions =
    let defaults (p: PmcProfile) =
        { Profile = p
          Base = 0xfed00000UL
          MetricsAddr = 0xfed70000UL
          SscBase = 0xfed81100UL
          // program 0, 64.45.0: below 64.53, where amd_pmc hands the RTC
          // wake to the SMU (not modelled) [unverified version number].
          SmuVersion = 0x00402d00u
          // soc15_ip_blk bits 0..11 less ISP (bit 6) [unverified].
          ActiveIps = 0xfbfu
          IdleMask = 0x3ffffefcu   // [unverified]
          ResponseNs = 20_000L }

    let rootDeviceId (p: PmcProfile) = match p with Picasso -> 0x15d0us | Cezanne -> 0x1630us
    let acpiHid (p: PmcProfile) = match p with Picasso -> "AMDI0005" | Cezanne -> "AMDI0006"
    /// No %A / union formatting: F# structured printing uses reflection, which NativeAOT lacks.
    let name (p: PmcProfile) = match p with Picasso -> "picasso" | Cezanne -> "cezanne"

type PmcStats =
    { mutable Messages: int
      mutable Unknown: int
      mutable Hints: int
      mutable Cycles: int
      mutable LastResidencyUs: int64
      mutable Dumps: int
      mutable StbWrites: int
      mutable Lint: int }

module SmuMsg =
    let test = 0x01u
    let getVersion = 0x02u
    let osHintPco = 0x02u
    let osHintRn = 0x03u
    let dramHi = 0x04u
    let dramLo = 0x05u
    let logStart = 0x06u
    let logReset = 0x07u
    let logDump = 0x08u
    let supConstraints = 0x09u

module SmuResp =
    let ok = 0x01u
    let unknown = 0xfeu

type AmdPmc(opts: PmcOptions, clock: IClock, log: Logger) =
    let regMsg = 0x538
    let regArg = 0x9bc
    let regResp = 0x980
    let regScratch = 0x94
    let smnBaseLo = 0x13B102E8u
    let smnBaseHi = 0x13B102ECu
    let smnStb = 0x03E30600u
    let stbDepth = 4096
    let metricsSize = 592
    let stats =
        { Messages = 0; Unknown = 0; Hints = 0; Cycles = 0; LastResidencyUs = 0L; Dumps = 0; StbWrites = 0; Lint = 0 }
    let lint (s: string) =
        stats.Lint <- stats.Lint + 1
        log ("HWLINT pmc: " + s)
    // root complex config windows 0x60-0x6f and 0xb8-0xbf, as dwords
    let cfg = Dictionary<int, uint32>()
    let mutable resp = SmuResp.ok
    let mutable arg = 0u
    let mutable msg = 0u
    let mutable pending : IDisposable = null
    let metrics = Array.zeroCreate<byte> 0x1000
    let stb = Queue<uint32>()
    // S0i3 bookkeeping
    let mutable logging = false
    let mutable armed = false
    let mutable hintNs = 0L
    let mutable entryTicks = 0UL
    let mutable exitTicks = 0UL
    let mutable hintCount = 0u
    let mutable lastStatus = 0u
    let mutable lastUs = 0L
    let mutable totalUs = 0L
    let mutable unmodelledSmn = 0
    let ticks48 (ns: int64) = uint64 ns * 48UL / 1000UL

    let smnRead (a: uint32) =
        if a = smnBaseLo then uint32 (opts.Base &&& 0xfff00000UL)
        elif a = smnBaseHi then uint32 ((opts.Base >>> 32) &&& 0xffffUL)
        elif a = smnStb then (if stb.Count > 0 then stb.Dequeue() else 0u)   // empty: 0 [unverified]
        else
            if unmodelledSmn < 8 then
                unmodelledSmn <- unmodelledSmn + 1
                log ($"pmc: SMN read 0x{a:x8} not modelled (0)")
            0u

    let smnWrite (a: uint32) (v: uint32) =
        if a = smnStb then
            stats.StbWrites <- stats.StbWrites + 1
            if stb.Count >= stbDepth then stb.Dequeue() |> ignore
            stb.Enqueue v
            log ($"pmc: stb 0x{v:x8}")
        elif a = smnBaseLo || a = smnBaseHi then lint ($"write 0x{v:x8} to read-only SMN 0x{a:x8}")
        elif unmodelledSmn < 8 then
            unmodelledSmn <- unmodelledSmn + 1
            log ($"pmc: SMN write 0x{a:x8} = 0x{v:x8} not modelled (dropped)")

    let put32 (o: int) (v: uint32) = BitConverter.TryWriteBytes(Span<byte>(metrics, o, 4), v) |> ignore
    let put64 (o: int) (v: int64) = BitConverter.TryWriteBytes(Span<byte>(metrics, o, 8), uint64 v) |> ignore

    let dumpMetrics () =
        stats.Dumps <- stats.Dumps + 1
        // struct smu_metrics (packed): version, hint_count, s0i3_last_entry_status,
        // timein_s0i2, then u64 pairs (last capture, total) for entering s0i3,
        // resume to OS, in s0i3, in swdrips, then two u64[32] arrays.
        Array.fill metrics 0 metricsSize 0uy
        put32 0 2u   // table_version [unverified]
        put32 4 hintCount
        put32 8 lastStatus
        put32 12 0u
        put64 48 lastUs
        put64 56 totalUs
        log ($"pmc: metrics dump hints={hintCount} last_status={lastStatus} s0i3_us={lastUs} total_us={totalUs}")

    let osHint (a: uint32) =
        stats.Hints <- stats.Hints + 1
        hintCount <- hintCount + 1u
        let now = clock.NowNs()
        if a &&& 1u <> 0u then
            if armed then lint "OS hint (entry) while already armed"
            armed <- true
            hintNs <- now
            entryTicks <- ticks48 now
            log ($"pmc: os hint entry arg=0x{a:x} -> s0i3 armed")
        else
            if not armed then
                lint "OS hint (exit) without an entry hint"
            else
                armed <- false
                exitTicks <- ticks48 now
                lastUs <- (now - hintNs) / 1000L
                totalUs <- totalUs + lastUs
                lastStatus <- 1u
                stats.Cycles <- stats.Cycles + 1
                stats.LastResidencyUs <- lastUs
                log ($"pmc: os hint exit -> s0i3 cycle {stats.Cycles} residency_us={lastUs}")

    let execute (m: uint32) (a: uint32) : uint32 * uint32 =
        match opts.Profile with
        | Picasso ->
            if m = SmuMsg.test then SmuResp.ok, a + 1u
            elif m = SmuMsg.osHintPco then (osHint a; (SmuResp.ok, a))
            else SmuResp.unknown, a
        | Cezanne ->
            if m = SmuMsg.test then SmuResp.ok, a + 1u
            elif m = SmuMsg.getVersion then SmuResp.ok, opts.SmuVersion
            elif m = SmuMsg.osHintRn then (osHint a; (SmuResp.ok, a))
            elif m = SmuMsg.dramHi then SmuResp.ok, uint32 (opts.MetricsAddr >>> 32)
            elif m = SmuMsg.dramLo then SmuResp.ok, uint32 opts.MetricsAddr
            elif m = SmuMsg.logStart then (logging <- true; (SmuResp.ok, a))
            elif m = SmuMsg.logReset then
                hintCount <- 0u
                lastStatus <- 0u
                lastUs <- 0L
                totalUs <- 0L
                SmuResp.ok, a
            elif m = SmuMsg.logDump then
                if logging then dumpMetrics ()
                SmuResp.ok, a
            elif m = SmuMsg.supConstraints then SmuResp.ok, opts.ActiveIps
            else SmuResp.unknown, a

    let complete () =
        pending <- null
        let r, a = execute msg arg
        if r = SmuResp.unknown then
            stats.Unknown <- stats.Unknown + 1
            log ($"pmc: SMU message 0x{msg:x} unknown on {PmcOptions.name opts.Profile}")
        arg <- a
        resp <- r

    member _.Options = opts
    member _.Stats = stats
    member _.Armed = armed
    member _.StbCount = stb.Count

    member _.SmnRead(a: uint32) = smnRead a
    member _.SmnWrite(a: uint32, v: uint32) = smnWrite a v

    /// Root complex config space (absolute offsets 0x60-0x6f, 0xb8-0xbf).
    member this.HostCfgRead(off: int, len: int) : uint32 =
        let a = off &&& ~~~3
        let v =
            match a with
            | 0x64 -> smnRead (this.CfgDword 0x60)
            | 0xbc -> smnRead (this.CfgDword 0xb8)
            | _ -> this.CfgDword a
        let sh = 8 * (off - a)
        if len >= 4 then v else (v >>> sh) &&& ((1u <<< (8 * len)) - 1u)

    member this.HostCfgWrite(off: int, len: int, value: uint32) =
        let a = off &&& ~~~3
        let sh = 8 * (off - a)
        let merge (old: uint32) =
            if len >= 4 then value
            else
                let mask = ((1u <<< (8 * len)) - 1u) <<< sh
                (old &&& ~~~mask) ||| ((value <<< sh) &&& mask)
        match a with
        | 0x64 | 0xbc ->
            let idx = this.CfgDword(if a = 0x64 then 0x60 else 0xb8)
            if len < 4 then
                lint ($"{len}-byte SMN data write at config 0x{off:x}")
                smnWrite idx (merge (smnRead idx))
            else smnWrite idx value
        | _ -> cfg.[a] <- merge (this.CfgDword a)

    member private _.CfgDword(a: int) = match cfg.TryGetValue a with | true, v -> v | _ -> 0u

    /// SMU mailbox window (base + 0x10000, 4 KiB), 32-bit registers.
    member _.MboxRead(a: int) : uint32 =
        if a = regResp then resp
        elif a = regArg then arg
        elif a = regMsg then msg
        elif a = regScratch then (match opts.Profile with Cezanne -> opts.IdleMask | Picasso -> 0u)
        else 0u

    member _.MboxWrite(a: int, v: uint32) =
        if a = regResp then resp <- v
        elif a = regArg then arg <- v
        elif a = regMsg then
            if not (isNull pending) then lint ($"message 0x{v:x} written while message 0x{msg:x} is in flight")
            else
                stats.Messages <- stats.Messages + 1
                msg <- v
                resp <- 0u
                pending <- clock.Schedule(clock.NowNs() + opts.ResponseNs, complete)
        else lint ($"write 0x{v:x8} to mailbox +0x{a:x}")

    /// SMU log window ("DRAM" from messages 4/5), byte addressed.
    member _.MetricsRead(off: int, buf: byte[]) =
        for k in 0 .. buf.Length - 1 do
            buf.[k] <- if off + k < metrics.Length then metrics.[off + k] else 0uy

    member _.MetricsWrite(off: int, buf: byte[]) =
        for k in 0 .. buf.Length - 1 do
            if off + k < metrics.Length then metrics.[off + k] <- buf.[k]

    /// FCH S0i3 timestamp registers (window at SscBase).
    member _.SscRead(a: int) : uint32 =
        match a with
        | 0x30 -> uint32 entryTicks
        | 0x34 -> uint32 (entryTicks >>> 32)
        | 0x38 -> uint32 exitTicks
        | 0x3c -> uint32 (exitTicks >>> 32)
        | _ -> 0u

    member _.Reset() =
        if not (isNull pending) then pending.Dispose()
        pending <- null
        cfg.Clear()
        resp <- SmuResp.ok
        arg <- 0u
        msg <- 0u
        Array.fill metrics 0 metrics.Length 0uy
        stb.Clear()
        logging <- false
        armed <- false
        hintCount <- 0u
        lastStatus <- 0u
        lastUs <- 0L
        totalUs <- 0L
        entryTicks <- 0UL
        exitTicks <- 0UL
