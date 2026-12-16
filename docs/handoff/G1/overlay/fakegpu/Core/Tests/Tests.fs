module FakeGpu.Tests.Program

open System
open System.IO
open FakeGpu
open FakeGpu.Regs

let mutable failures = 0
let mutable passes = 0
let check name cond =
    if cond then passes <- passes + 1
    else
        failures <- failures + 1
        eprintfn "FAIL: %s" name
let checkEq name (expected: 'a) (actual: 'a) =
    if expected = actual then passes <- passes + 1
    else
        failures <- failures + 1
        eprintfn "FAIL: %s expected %A got %A" name expected actual

let canonicalArgv =
    [| "--socket"; "/x/sock"; "--width"; "320"; "--height"; "200"; "--size"; "0x1000000"
       "--bar1-size"; "0"; "--bar2-size"; "0x10000000"; "--bar3-size"; "0"; "--bar4-size"; "0"
       "--bar5-size"; "0"; "--timeout"; "160"; "--vendor"; "0x8086"; "--device"; "0x4680"
       "--trace-access"; "--trace-bar-all"; "--probe-no-fb"; "--trace-limit"; "5000"
       "--i915-ack-forcewake"; "--i915-virtual-edp"; "--i915-scanout-sniff"
       "--pci-msi-cap"; "--irq-msi-count"; "1" |]

type Harness(?extra: ModelOptions -> ModelOptions) =
    let opts = (ModelOptions.parse canonicalArgv) |> fun o -> { o with DisableTimers = true } |> defaultArg extra id
    let logs = ResizeArray<string>()
    let model = new IntelGpuModel(opts, fun l -> lock logs (fun () -> logs.Add l))
    let dma = MemDma()
    let irq = RecordingIrq()
    do (model :> IPciDeviceModel).Attach(dma, irq)
    member _.M = model :> IPciDeviceModelExt
    member _.Model = model
    member _.Dma = dma
    member _.Irq = irq
    member _.Logs = logs
    member this.W32(off: int, v: uint32) =
        let b = BitConverter.GetBytes v
        this.M.BarWrite(0, uint64 off, b, 0, 4)
    member this.W64(off: int, v: uint64) =
        let b = BitConverter.GetBytes v
        this.M.BarWrite(0, uint64 off, b, 0, 8)
    /// Program XGA timings (1344x806 total, vblank at 768) and enable pipe A.
    member this.EnablePipeA() =
        this.W32(I915_TRANS_HTOTAL 0, (1343u <<< 16) ||| 1023u)
        this.W32(I915_TRANS_VTOTAL 0, (805u <<< 16) ||| 767u)
        this.W32(I915_TRANS_VBLANK 0, (805u <<< 16) ||| 767u)
        this.W32(0x70008, 1u <<< 31)
    member _.Now = model.ManualClock.Value.Now
    member _.AdvanceTo(t: int64) = model.AdvanceTo t
    member _.NextVblank() = model.RunToNextVblank()
    member this.R32(off: int) =
        let b = Array.zeroCreate 4
        this.M.BarRead(0, uint64 off, b, 0, 4)
        BitConverter.ToUInt32(b, 0)

let testOptions () =
    let o = ModelOptions.parse canonicalArgv
    checkEq "opt size" 0x1000000UL o.Bar0Size
    checkEq "opt bar2" 0x10000000UL o.Bar2Size
    checkEq "opt limit" 5000 o.TraceLimit
    check "opt flags" (o.I915AckForcewake && o.I915VirtualEdp && o.I915ScanoutSniff && o.ProbeNoFb && o.TraceAccess && o.PciMsiCap)
    check "opt lint off" (not o.HwLint && o.FrameDumpDir.IsNone && o.FrameDumpMax = 16)
    let o3 = ModelOptions.parse [| "--hw-lint"; "--frame-dump-dir"; "/x/f"; "--frame-dump-max=3" |]
    check "opt lint/frames" (o3.HwLint && o3.FrameDumpDir = Some "/x/f" && o3.FrameDumpMax = 3)
    let o2 = ModelOptions.parse [| "--proof=/a/b"; "--require-flush"; "--unknown"; "zzz" |]
    checkEq "opt proof" (Some "/a/b") o2.Proof
    check "opt rf" o2.RequireFlush

let testConfigAndDefaults () =
    let h = Harness()
    checkEq "ggc cfg" (Some 0xC0u) (h.M.ConfigRead(0x50, 2))
    checkEq "hdr none" None (h.M.ConfigRead(0x00, 4))
    checkEq "raw vendor" 0x46808086u (h.M.RawConfigRead(0, 4))
    checkEq "ggc mmio" 0xC0u (h.R32 I915_GGC_MMIO)
    checkEq "fuse" 0x8FC00000u (h.R32 0x42000)
    checkEq "magic" MAGIC (h.R32 0)
    checkEq "imr default" 0xFFFFFFFFu (h.R32 0x44404)
    checkEq "guc mia in reset" 1u (h.R32 0xC000)
    for iir in [ 0xC4008; 0x60818; 0x63818; 0x44448; 0x44468; 0x44478; 0x444F8 ] do
        h.W32(iir, 0xFFFFFFFFu)
        checkEq (sprintf "iir 0x%x reads 0 after reset write" iir) 0u (h.R32 iir)
    checkEq "bars" [ 0; 2 ] (h.M.Bars |> List.map (fun b -> b.Index))
    h.M.ConfigWrite(0x10, 4, 0xFE000004u)
    checkEq "fb base" (0xFE000000u + 0x1000u) (h.R32 REG_FB_BASE)

let testShims () =
    let h = Harness()
    h.W32(0xA188, 0x00010001u)
    checkEq "fw ack" 1u (h.R32 0x130044)
    h.W32(0x20D0, 0x00010001u)
    checkEq "reset ready" 2u (h.R32 0x20D0)
    h.W32(0x941C, 1u)
    checkEq "self clear" 0u (h.R32 0x941C)
    h.W32(0x45404, 0x2u)
    checkEq "pw" 0x3u (h.R32 0x45404)
    checkEq "pw state in bios copy" 0x1u (h.R32 0x45400)
    h.W32(0x45444, 0x2u)                // AUX A well (driver copy)
    checkEq "aux pw" 0x3u (h.R32 0x45444)
    h.W32(0x45400, 0x2u)                // BIOS also requests PW1
    h.W32(0x45404, 0x0u)
    checkEq "pw held by bios" 0x1u (h.R32 0x45404)
    h.W32(0x45400, 0x0u)
    checkEq "pw off" 0x0u (h.R32 0x45404)
    h.W32(0x45504, 0x1u)
    checkEq "dc_state not a well" 0x1u (h.R32 0x45504)
    h.W32(0x44308, 1u <<< 31)
    checkEq "no fake dbuf" (1u <<< 31) (h.R32 0x44308)
    h.W32(0x45008, 1u <<< 31)
    checkEq "dbuf" 0xC0000000u (h.R32 0x45008)
    h.W32(0x46010, (1u <<< 31) ||| (1u <<< 27) ||| (1u <<< 23))
    checkEq "pll" 0xCC800000u (h.R32 0x46010)
    h.W32(0x46018, 1u <<< 31)
    checkEq "dpll2" 0xC0000000u (h.R32 0x46018)
    h.W32(0x46070, (1u <<< 31) ||| (1u <<< 23))
    checkEq "cdclk freq ack" 0xC0C00000u (h.R32 0x46070)
    h.W32(0x64000, 0u)
    checkEq "ddi idle" 0x80u (h.R32 0x64000)
    h.W32(0x1626A0, 0xA0000000u)         // PHY A TX_DW8_GRP
    checkEq "combo phy grp -> ln0" 0xA0000000u (h.R32 0x1628A0)
    checkEq "combo phy grp -> ln3" 0xA0000000u (h.R32 0x162BA0)
    h.W32(0x64300, 1u <<< 31)
    checkEq "ddi tc1 on" 0x80000000u (h.R32 0x64300)
    h.W32(0x60540, 2u <<< 8)
    checkEq "dptp" (1u <<< 25) (h.R32 0x60544)
    h.W32(0xC7204, 1u)
    checkEq "pps" 0x80000008u (h.R32 0xC7200)
    h.W32(0x138124, 0x8000010Du)
    checkEq "pcu ack" 0x0100u (h.R32 0x138124)
    // QGV point 0 of the ADL-S DDR4 board (PowerMgmt.qgvPoints): DDR4-2133, tRP=tRCD=15
    checkEq "pcu qgv" 0x0F0F0040u (h.R32 0x138128)

let auxXferH (h: Harness) (tx: byte[]) =
    let padded = Array.append tx (Array.zeroCreate (20 - tx.Length))
    for i in 0..4 do
        let v = (uint32 padded.[i*4] <<< 24) ||| (uint32 padded.[i*4+1] <<< 16) ||| (uint32 padded.[i*4+2] <<< 8) ||| uint32 padded.[i*4+3]
        h.W32(0x64014 + i * 4, v)
    h.W32(0x64010, (1u <<< 31) ||| (uint32 tx.Length <<< 20))
    let ctl = h.R32 0x64010
    let n = int ((ctl >>> 20) &&& 0x1Fu)
    let raw = [| for i in 0..4 do
                   let v = h.R32(0x64014 + i * 4)
                   yield! [| byte (v >>> 24); byte (v >>> 16); byte (v >>> 8); byte v |] |]
    ctl, raw.[0 .. n - 1]
let auxXfer h tx = auxXferH h tx

let testIrqChain () =
    let h = Harness()
    h.EnablePipeA()
    checkEq "transconf state" 0xC0000000u (h.R32 0x70008)
    let frameNs = 1e9 / 60.0
    let lineNs = frameNs / 806.0
    checkEq "dsl at line 0" 805u (h.R32 (I915_PIPEDSL 0))
    h.AdvanceTo(int64 (lineNs * 10.5))
    checkEq "dsl at line 10" 9u (h.R32 (I915_PIPEDSL 0))
    checkEq "not in vblank" 0u (h.R32 (I915_DE_PIPE_ISR 0) &&& 1u)
    h.W32(0x190010, 1u <<< 31)
    h.W32(0x44200, 1u <<< 31)
    h.W32(I915_GEN8_DE_PIPE_IER 0, 1u)
    h.W32(I915_GEN8_DE_PIPE_IMR 0, 0xFFFFFFFEu)
    checkEq "unmask: no irq before vblank" 0 h.Irq.Count
    checkEq "iir clear" 0u (h.R32 (I915_GEN8_DE_PIPE_IIR 0))
    h.NextVblank()
    checkEq "vblank time" (int64 (ceil (lineNs * 768.0))) h.Now
    checkEq "irq raised" 1 h.Irq.Count
    checkEq "iir" 1u (h.R32 (I915_GEN8_DE_PIPE_IIR 0))
    checkEq "isr live" 1u (h.R32 (I915_DE_PIPE_ISR 0) &&& 1u)
    checkEq "int_ctl" 0x80010000u (h.R32 0x44200)
    checkEq "mstr" 0x80010000u (h.R32 0x190010)
    checkEq "dsl at vblank start" 767u (h.R32 (I915_PIPEDSL 0))
    checkEq "frmcount" 1u (h.R32 (I915_PIPE_FRMCOUNT 0))
    // Linux: master off, read, INT_CTL off, ack IIR, INT_CTL on, master on.
    h.W32(0x190010, 0u)
    checkEq "mstr status while disabled" 0x00010000u (h.R32 0x190010)
    h.W32(0x44200, 0u)
    h.W32(I915_GEN8_DE_PIPE_IIR 0, 0x8u)
    checkEq "w1c other bit keeps vblank" 1u (h.R32 (I915_GEN8_DE_PIPE_IIR 0))
    h.W32(I915_GEN8_DE_PIPE_IIR 0, 1u)
    checkEq "iir cleared" 0u (h.R32 (I915_GEN8_DE_PIPE_IIR 0))
    h.W32(0x44200, 1u <<< 31)
    h.W32(0x190010, 1u <<< 31)
    checkEq "int_ctl cleared" 0x80000000u (h.R32 0x44200)
    checkEq "mstr cleared" 0x80000000u (h.R32 0x190010)
    checkEq "no extra irq" 1 h.Irq.Count
    h.NextVblank()
    checkEq "tick irq" 2 h.Irq.Count
    checkEq "tick frame" 2u (h.R32 (I915_PIPE_FRMCOUNT 0))
    // pending, not acked: the next vblank is no new edge
    h.NextVblank()
    checkEq "level held, no new msi" 2 h.Irq.Count
    h.W32(I915_GEN8_DE_PIPE_IIR 0, 1u)
    // masked: counters advance, nothing latched
    h.W32(I915_GEN8_DE_PIPE_IMR 0, 0xFFFFFFFFu)
    h.NextVblank()
    checkEq "masked no irq" 2 h.Irq.Count
    checkEq "masked no latch" 0u (h.R32 (I915_GEN8_DE_PIPE_IIR 0))
    checkEq "masked frame" 4u (h.R32 (I915_PIPE_FRMCOUNT 0))
    // IMR open but IER closed: latched, not propagated
    h.W32(I915_GEN8_DE_PIPE_IER 0, 0u)
    h.W32(I915_GEN8_DE_PIPE_IMR 0, 0xFFFFFFFEu)
    h.NextVblank()
    checkEq "ier gates: latched" 1u (h.R32 (I915_GEN8_DE_PIPE_IIR 0))
    checkEq "ier gates: no irq" 2 h.Irq.Count
    h.W32(I915_GEN8_DE_PIPE_IER 0, 1u)
    checkEq "ier enable propagates" 3 h.Irq.Count
    // refresh from link M/N x LINK_BW_SET
    let h2 = Harness()
    h2.W32(I915_TRANS_LINKM1 0, 65000u)
    h2.W32(I915_TRANS_LINKN1 0, 270000u)
    let _ = auxXferH h2 [| 0x80uy; 0x01uy; 0x00uy; 0uy; 0x0Auy |]   // DPCD LINK_BW_SET = HBR
    h2.EnablePipeA()
    let hz = h2.Model.State.Pipes.[0].RefreshHz
    check (sprintf "refresh from pixel clock (%f)" hz) (abs (hz - 65000000.0 / (1344.0 * 806.0)) < 0.001)


/// Drive the eDP link (port A, transcoder A, combo PHY A) like i915 does:
/// DDI/DP_TP/PHY drive programmed, then TPS1 / TPS2 through the DPCD.
/// Returns the lane status after CR and after EQ.
let trainPortA (h: Harness) (rate: byte) (lanes: int) (swing: int[]) =
    let width = match lanes with 1 -> 0u | 2 -> 1u | _ -> 3u
    h.W32(0x60400, 1u <<< 27)                                     // TRANS_DDI_FUNC_CTL A: port A
    h.W32(0x60540, 1u <<< 31)                                     // DP_TP_CTL A: enable, TPS1
    h.W32(0x64000, (1u <<< 31) ||| (width <<< 1))                 // DDI_BUF_CTL A
    let rows = [| [|0xA; 0x35; 0x3F; 0x00; 0x00|]; [|0xA; 0x47; 0x3F; 0x00; 0x00|]; [|0xC; 0x58; 0x3F; 0x00; 0x00|]; [|0x6; 0x7F; 0x3F; 0x00; 0x00|] |]
    let program (vs: int) =
        let r = rows.[vs]
        for ln in 0..3 do
            let b = 0x162000 + 0x880 + ln * 0x100
            h.W32(b + 8, (uint32 (r.[0] >>> 3) <<< 15) ||| (uint32 (r.[0] &&& 7) <<< 11))
            h.W32(b + 16, uint32 r.[2])
            h.W32(b + 28, uint32 r.[1] <<< 24)
    let _ = auxXfer h [| 0x80uy; 0x01uy; 0x00uy; 1uy; rate; byte lanes |]
    let mutable cr = [||]
    for vs in swing do
        program vs
        let _ = auxXfer h [| 0x80uy; 0x01uy; 0x02uy; 0uy; 0x21uy |]
        let _, st = auxXfer h [| 0x90uy; 0x02uy; 0x02uy; 5uy |]
        cr <- st
    h.W32(0x60540, (1u <<< 31) ||| (1u <<< 8))                    // TPS2
    let _ = auxXfer h [| 0x80uy; 0x01uy; 0x02uy; 0uy; 0x22uy |]
    let _, eq = auxXfer h [| 0x90uy; 0x02uy; 0x02uy; 5uy |]
    h.W32(0x60540, (1u <<< 31) ||| (3u <<< 8))                    // normal
    let _ = auxXfer h [| 0x80uy; 0x01uy; 0x02uy; 0uy; 0x00uy |]
    cr, eq

let testAux () =
    let h = Harness()
    let ctl, rx = auxXfer h [| 0x90uy; 0uy; 0uy; 15uy |]
    check "aux done" (ctl &&& (1u <<< 30) <> 0u)
    checkEq "dpcd" [| 0uy; 0x12uy; 0x0Auy; 0x84uy; 0x01uy |] rx.[0..4]
    checkEq "dpcd len" 17 rx.Length
    // i2c write offset 0 to 0x50 then read 16 bytes
    let _ = auxXfer h [| 0x40uy; 0uy; 0x50uy; 0uy; 0uy |]
    let _, edid = auxXfer h [| 0x50uy; 0uy; 0x50uy; 15uy |]
    checkEq "edid" I915_FAKE_EDID.[0..15] edid.[1..]
    let _, edid2 = auxXfer h [| 0x50uy; 0uy; 0x50uy; 15uy |]
    checkEq "edid2" I915_FAKE_EDID.[16..31] edid2.[1..]
    // W1C status: writing DONE clears it, other fields stay
    h.W32(0x64010, (1u <<< 30) ||| (5u <<< 20))
    checkEq "aux done cleared" 0u (h.R32 0x64010 &&& (1u <<< 30))
    // reply length never spills into RECEIVE_ERROR
    let ctl, _ = auxXfer h [| 0x90uy; 0uy; 0uy; 0xFFuy |]
    checkEq "aux no rx error" 0u (ctl &&& (1u <<< 25))
    check "aux size <= 20" ((ctl >>> 20) &&& 0x1Fu <= 20u)
    // DPCD writable shadow and link training status
    let _ = auxXfer h [| 0x80uy; 0x01uy; 0x00uy; 1uy; 0x0Auy; 0x04uy |]
    let _, rb = auxXfer h [| 0x90uy; 0x01uy; 0x00uy; 1uy |]
    checkEq "dpcd link cfg readback" [| 0uy; 0x0Auy; 0x04uy |] rb
    let _, ls0 = auxXfer h [| 0x90uy; 0x02uy; 0x02uy; 2uy |]
    checkEq "lanes untrained" [| 0uy; 0uy; 0uy; 0uy |] ls0
    // TPS1 announced but the source sends nothing: no lock
    let _ = auxXfer h [| 0x80uy; 0x01uy; 0x02uy; 0uy; 0x21uy |]
    let _, ls1 = auxXfer h [| 0x90uy; 0x02uy; 0x02uy; 2uy |]
    checkEq "no lock without source" [| 0uy; 0uy; 0uy; 0uy |] ls1
    // real training: CR at swing 0, EQ with TPS2, lock kept in normal mode
    let cr, eq = trainPortA h 0x0Auy 4 [| 0 |]
    checkEq "cr done" [| 0uy; 0x11uy; 0x11uy; 0x00uy; 0x00uy; 0x00uy; 0x00uy |] cr
    checkEq "eq done" [| 0uy; 0x77uy; 0x77uy; 0x01uy; 0x01uy; 0x00uy; 0x00uy |] eq
    let _, ls = auxXfer h [| 0x90uy; 0x02uy; 0x02uy; 2uy |]
    checkEq "lanes trained" [| 0uy; 0x77uy; 0x77uy; 0x01uy |] ls
    // DDI buffer off: the sink loses lock
    h.W32(0x64000, 0u)
    let _, lsOff = auxXfer h [| 0x90uy; 0x02uy; 0x02uy; 2uy |]
    checkEq "lock lost with ddi off" [| 0uy; 0uy; 0uy; 0uy |] lsOff
    // a long cable: needs swing 2; the sink asks for one more level per try
    let hc = Harness(fun o -> { o with EdpKnobs = Some "min-swing=2" })
    let cr0, _ = trainPortA hc 0x0Auy 4 [| 0 |]
    checkEq "cr fails at swing 0, asks for 1" [| 0uy; 0uy; 0uy; 0uy; 0uy; 0x11uy; 0x11uy |] cr0
    let cr2, eq2 = trainPortA hc 0x0Auy 4 [| 1; 2 |]
    checkEq "cr at swing 2" [| 0x11uy; 0x11uy |] cr2.[1..2]
    checkEq "eq at swing 2" [| 0x77uy; 0x77uy; 0x01uy |] eq2.[1..3]
    // bad cable at HBR: never locks
    let hb = Harness(fun o -> { o with EdpKnobs = Some "fail-rate=0x0a" })
    let crb, eqb = trainPortA hb 0x0Auy 4 [| 0; 1; 2; 3 |]
    checkEq "bad cable no cr" [| 0uy; 0uy |] crb.[1..2]
    checkEq "bad cable no eq" [| 0uy; 0uy |] eqb.[1..2]
    let _, eqr = trainPortA hb 0x06uy 4 [| 0 |]
    checkEq "bad cable ok at RBR" [| 0x77uy; 0x77uy; 0x01uy |] eqr.[1..3]
    // ADL-S port TC1 AUX (USBC1) works too
    let padded = [| 0x90uy; 0uy; 0uy; 0uy |]
    h.W32(0x64314, (uint32 padded.[0] <<< 24) ||| (uint32 padded.[3]))
    h.W32(0x64310, (1u <<< 31) ||| (4u <<< 20))
    check "aux tc1 done" (h.R32 0x64310 &&& (1u <<< 30) <> 0u)

/// Fill guest RAM at `ram` with a gradient fb, map it in GGTT at ggttPage.
let setupFb (h: Harness) (ram: byte[]) (ramBase: uint64) (ggttPage: int) (pages: int) =
    for i in 0 .. ram.Length / 4 - 1 do
        let v = uint32 ((int64 i * 2654435761L) % 0xFFFFFFL) ||| 0xFF000000u
        Buffer.BlockCopy(BitConverter.GetBytes v, 0, ram, i * 4, 4)
    for p in 0 .. pages - 1 do
        h.W64(I915_GGTT_BASE + (ggttPage + p) * 8, (ramBase + uint64 (p * 4096)) ||| 1UL)

let testScanout () =
    let h = Harness()
    let ramBase = 0x40000000UL
    let ram = h.Dma.Map(ramBase, 1024 * 1024)
    h.M.DmaMapChanged(ramBase, 1024UL * 1024UL, true)
    setupFb h ram ramBase 0x302 64
    h.W32(0x70188, 4096u / 64u)          // stride (linear, 64B units)
    h.W32(0x70190, (767u <<< 16) ||| 1023u)
    h.W32(0x70180, 0x84000000u)          // enable, XRGB8888, linear
    h.W32(0x7019C, 0x302000u)
    h.M.DmaMapChanged(0x80000000UL, 0x1000UL, false)
    let line = h.Logs |> Seq.tryFind (fun l -> l.Contains "i915 scanout dma-unmap")
    check "scanout line" line.IsSome
    let expected = Bytes.sampleChecksum ram 0 (4096 * 16)
    match line with
    | Some l ->
        check "scanout fmt" (l.StartsWith(sprintf "[vfio-fakegpu] i915 scanout dma-unmap pipe=A plane=1 ggtt=0x302000 size=1024x768 stride=4096 tile=linear fmt=0x4000000 checksum=0x%08x samples=%d" (fst expected) (snd expected)))
    | None -> ()
    check "passed" h.M.Passed
    let proof = Path.Combine("/home/dave/.cache/tmp/claude-1000/s/403727433924/scratchpad/trackB", "proof.txt")
    let h2 = Harness(fun o -> { o with Proof = Some proof })
    h2.M.Stop()
    check "fail line" (h2.Logs |> Seq.exists (fun l -> l = "[vfio-fakegpu] FAIL saw_flush=False saw_pixels=False checksum=0x00000000 samples=0"))
    check "proof" (File.ReadAllText(proof).Contains "saw_pixels=0")
    h.M.Stop()
    check "pass line" (h.Logs |> Seq.exists (fun l -> l.StartsWith "[vfio-fakegpu] PASS saw_flush=False saw_pixels=True checksum="))

let testFlipDone () =
    let h = Harness()
    h.EnablePipeA()
    h.W32(0x190010, 1u <<< 31)
    h.W32(0x44200, 1u <<< 31)
    h.W32(I915_GEN8_DE_PIPE_IER 0, 1u <<< 3)
    h.W32(I915_GEN8_DE_PIPE_IMR 0, ~~~(1u <<< 3))
    h.W32(0x7019C, 0x1000u)
    h.W32(0x7019C, 0x2000u)
    checkEq "flip waits for vblank" 0 h.Irq.Count
    checkEq "surflive old" 0u (h.R32 (I915_PLANE_SURFLIVE 0 0))
    h.NextVblank()
    checkEq "flip irq" 1 h.Irq.Count
    checkEq "flip iir" 8u (h.R32 (I915_GEN8_DE_PIPE_IIR 0))
    checkEq "surflive" 0x2000u (h.R32 (I915_PLANE_SURFLIVE 0 0))
    checkEq "flipcount" 1u (h.R32 (I915_PIPE_FLIPCOUNT 0))
    h.NextVblank()
    checkEq "no second flip" 1u (h.R32 (I915_PIPE_FLIPCOUNT 0))
    // async flip completes without waiting for vblank
    h.W32(I915_GEN8_DE_PIPE_IIR 0, 0xFFFFFFFFu)
    h.W32(0x70180, 0x84000000u ||| I915_PLANE_CTL_ASYNC_FLIP)
    h.W32(0x7019C, 0x3000u)
    checkEq "async flip irq" 2 h.Irq.Count
    checkEq "async surflive" 0x3000u (h.R32 (I915_PLANE_SURFLIVE 0 0))

let testDsb () =
    let h = Harness()
    h.EnablePipeA()
    h.W32(0x190010, 1u <<< 31)
    h.W32(0x44200, 1u <<< 31)
    h.W32(I915_GEN8_DE_PIPE_IER 0, I915_GEN12_DSB_INT 0)
    h.W32(I915_GEN8_DE_PIPE_IMR 0, ~~~(I915_GEN12_DSB_INT 0))
    let ramBase = 0x10000000UL
    let ram = h.Dma.Map(ramBase, 8192)
    h.W64(I915_GGTT_BASE + 0x10 * 8, ramBase ||| 1UL)
    h.W32(0x70190, 0xAABBCCDDu)
    let cmds = [| 0x5000u; (1u <<< 24) ||| (0xFu <<< 20) ||| 0x7019Cu                      // MMIO_WRITE PLANE_SURF
                  0x11u; (1u <<< 24) ||| (0x1u <<< 20) ||| 0x70190u       // byte-enabled write
                  2u; (9u <<< 24) ||| 0x70188u; 0x40u; 0x1234u            // INDEXED_WRITE x2
                  1u; (4u <<< 24)                                         // WAIT_VBLANKS 1
                  1u; (2u <<< 24)                                         // WAIT_USEC 1
                  0u; (7u <<< 24) |]                                      // INTERRUPT
    cmds |> Array.iteri (fun i v -> Buffer.BlockCopy(BitConverter.GetBytes v, 0, ram, i * 4, 4))
    let b = I915_DSB_BASE
    let tail = 0x10000u + uint32 (cmds.Length * 4)
    h.W32(b + I915_DSB_CTRL_OFF, I915_DSB_CTRL_ENABLE)
    h.W32(b + I915_DSB_INTERRUPT_OFF, I915_DSB_INT_PROG_STATUS ||| I915_DSB_INT_PROG_EN)
    h.W32(b + I915_DSB_HEAD_OFF, 0x10000u)
    h.W32(b + I915_DSB_TAIL_OFF, tail)
    checkEq "dsb surf" 0x5000u (h.R32 0x7019C)
    checkEq "dsb byte enable" 0xAABBCC11u (h.R32 0x70190)
    checkEq "dsb indexed same reg" 0x1234u (h.R32 0x70188)
    checkEq "dsb indexed not reg+4" 0u (h.R32 0x7018C)
    checkEq "dsb busy" 1u (h.R32 (b + I915_DSB_CTRL_OFF) &&& 1u)
    checkEq "no irq yet" 0 h.Irq.Count
    h.NextVblank()
    checkEq "flip latched at vblank" 0x5000u (h.R32 (I915_PLANE_SURFLIVE 0 0))
    h.AdvanceTo(h.Now + 2000L)
    checkEq "dsb idle" 0u (h.R32 (b + I915_DSB_CTRL_OFF) &&& 1u)
    checkEq "dsb head" tail (h.R32 (b + I915_DSB_CURRENT_HEAD_OFF))
    checkEq "dsb int status" (I915_DSB_INT_PROG_EN ||| 1u) (h.R32 (b + I915_DSB_INTERRUPT_OFF))
    checkEq "dsb irq" 1 h.Irq.Count
    checkEq "dsb iir bit" (I915_GEN12_DSB_INT 0) (h.R32 (I915_GEN8_DE_PIPE_IIR 0) &&& I915_GEN12_DSB_INT 0)
    // Linux ack: read + write back DSB_INTERRUPT (W1C status)
    h.W32(b + I915_DSB_INTERRUPT_OFF, h.R32 (b + I915_DSB_INTERRUPT_OFF))
    checkEq "dsb int acked" I915_DSB_INT_PROG_EN (h.R32 (b + I915_DSB_INTERRUPT_OFF))
    // WAIT_DSL_OUT: blocks while the scanline is inside [lo, hi]
    let h3 = Harness()
    h3.EnablePipeA()
    let ram3 = h3.Dma.Map(ramBase, 8192)
    h3.W64(I915_GGTT_BASE + 0x10 * 8, ramBase ||| 1UL)
    let lo, hi = 0u, 400u                // DSL is 805 -> 0 -> ... at t=0..; line 0 hw = 805
    let cmds3 = [| lo ||| (hi <<< 20); (6u <<< 24) ||| (hi >>> 12)
                   0x7000u; (1u <<< 24) ||| (0xFu <<< 20) ||| 0x7019Cu |]
    cmds3 |> Array.iteri (fun i v -> Buffer.BlockCopy(BitConverter.GetBytes v, 0, ram3, i * 4, 4))
    let lineNs = 1e9 / 60.0 / 806.0
    h3.AdvanceTo(int64 (lineNs * 5.5))  // hw DSL 4: inside window
    h3.W32(b + I915_DSB_CTRL_OFF, I915_DSB_CTRL_ENABLE)
    h3.W32(b + I915_DSB_HEAD_OFF, 0x10000u)
    h3.W32(b + I915_DSB_TAIL_OFF, 0x10000u + 16u)
    checkEq "dsl_out waits" 0u (h3.R32 0x7019C)
    h3.AdvanceTo(int64 (lineNs * 401.5))
    checkEq "dsl_out still inside" 0u (h3.R32 0x7019C)
    h3.AdvanceTo(int64 (lineNs * 402.5))
    checkEq "dsl_out released" 0x7000u (h3.R32 0x7019C)

let testSignatureScan () =
    let h = Harness()
    let ramBase = 0x7000000UL
    let ram = h.Dma.Map(ramBase, 9 * 1024 * 1024)   // straddles a scan chunk
    h.M.DmaMapChanged(ramBase, uint64 ram.Length, true)
    let pos = 8 * 1024 * 1024 - 10
    Buffer.BlockCopy(I915_KMS_PROBE_SIGNATURE, 0, ram, pos, I915_KMS_PROBE_SIGNATURE.Length)
    Buffer.BlockCopy(I915_KMS_PROBE_SECONDARY, 0, ram, pos + 4096, I915_KMS_PROBE_SECONDARY.Length)
    h.M.Stop()
    let expected = Bytes.sampleChecksum ram.[pos .. pos + 16 * 1024 - 1] 0 (16 * 1024)
    check "sig scan" (h.Logs |> Seq.exists (fun l ->
        l = sprintf "[vfio-fakegpu] i915 fb-write finish ram=0x%x ggtt=- signature=dual-kms checksum=0x%08x samples=%d" (ramBase + uint64 pos) (fst expected) (snd expected)))
    check "sig pass" h.M.Passed

let testTrace () =
    let h = Harness()
    let b = [| 1uy; 2uy; 3uy; 4uy |]
    h.M.TraceAccess("read", 0, 0x10UL, b, 0, 4)
    h.M.TraceAccess("read", 0, 0x10UL, b, 0, 4)
    h.M.TraceAccess("write", 7, 0x4UL, b, 0, 2)
    checkEq "trace" [ "[vfio-fakegpu] read bar0+0x10 len=4 01 02 03 04"
                      "[vfio-fakegpu] previous access repeated 1 more times"
                      "[vfio-fakegpu] write cfg+0x4 len=2 01 02" ] (List.ofSeq h.Logs)

let testThreads () =
    let o = { (ModelOptions.parse canonicalArgv) with DisableTimers = false }
    let model = IntelModel.createWithLog o ignore :?> IPciDeviceModelExt
    let irq = RecordingIrq()
    model.Attach(MemDma(), irq)
    let w off (v: uint32) = model.BarWrite(0, uint64 off, BitConverter.GetBytes v, 0, 4)
    let r off =
        let b = Array.zeroCreate 4
        model.BarRead(0, uint64 off, b, 0, 4)
        BitConverter.ToUInt32(b, 0)
    w (I915_TRANS_HTOTAL 0) ((1343u <<< 16) ||| 1023u)
    w (I915_TRANS_VTOTAL 0) ((805u <<< 16) ||| 767u)
    w 0x70008 (1u <<< 31)
    w 0x190010 (1u <<< 31)
    w 0x44200 (1u <<< 31)
    w (I915_GEN8_DE_PIPE_IER 0) 1u
    w (I915_GEN8_DE_PIPE_IMR 0) 0xFFFFFFFEu
    // A driver acking every interrupt: wall-clock vblanks at ~60 Hz.
    let sw = Diagnostics.Stopwatch.StartNew()
    let mutable seen = 0
    while sw.ElapsedMilliseconds < 500L do
        if irq.Count > seen then
            seen <- irq.Count
            w 0x190010 0u
            w (I915_GEN8_DE_PIPE_IIR 0) (r (I915_GEN8_DE_PIPE_IIR 0))
            w 0x190010 (1u <<< 31)
        Threading.Thread.Sleep 1
    let frames = r (I915_PIPE_FRMCOUNT 0)
    model.Stop()
    check (sprintf "wall-clock vblank irqs at ~60Hz (%d)" irq.Count) (irq.Count >= 25 && irq.Count <= 35)
    check (sprintf "frame counter ~30 (%d)" frames) (frames >= 28u && frames <= 32u)

// ------------------------------------------------------------- GT / CS ----

/// Guest memory + GGTT + PPGTT + gen12 LRC images for command-streamer tests.
/// Pages (GGTT address ga p, physical ramBase + p*4096):
///   0 rcs HWSP, 1 bcs HWSP, 2-3 ctx A (PPHWSP, state), 4-5 ctx B, 6 ctx C(bcs),
///   7 ctx C state, 8 ring A, 9 ring B, 10 ring C, 11 scratch,
///   12 PML4, 13 PDP, 14 PD, 15 PT, 32.. PPGTT pages (VA 0 = page 32).
type GtRig() =
    let h = Harness()
    let ramBase = 0x20000000UL
    let pages = 128
    let ram = h.Dma.Map(ramBase, pages * 4096)
    do
        for p in 0 .. pages - 1 do h.W64(I915_GGTT_BASE + (0x100 + p) * 8, (ramBase + uint64 (p * 4096)) ||| 1UL)
    let phys (p: int) = ramBase + uint64 (p * 4096)
    let put (p: int) (dwi: int) (v: uint32) = Buffer.BlockCopy(BitConverter.GetBytes v, 0, ram, p * 4096 + dwi * 4, 4)
    let put64 (p: int) (dwi: int) (v: uint64) = put p dwi (uint32 v); put p (dwi + 1) (uint32 (v >>> 32))
    do
        // PPGTT: PML4[0] -> PDP[0] -> PD[0] -> PT; PT[n] -> page 32+n (RW), PT[63] read-only.
        put64 12 0 (phys 13 ||| 3UL)
        put64 13 0 (phys 14 ||| 3UL)
        put64 14 0 (phys 15 ||| 3UL)
        for n in 0 .. 63 do put64 15 (2 * n) (phys (32 + n) ||| (if n = 63 then 1UL else 3UL))
        h.W32(0x190010, 1u <<< 31)
        h.W32(0x190030, (0x8901u <<< 16) ||| 0x8901u)   // rcs | bcs: user, ctx switch, sem, error
        h.W32(0x190090, ~~~(0x8901u <<< 16))
        h.W32(0x1900A0, ~~~(0x8901u <<< 16))
        h.W32(0x2080, 0x100000u)
        h.W32(0x22080, 0x101000u)
        h.W32(0x20B4, 0xFFFFFFFEu)                       // EMR: instruction errors unmasked
    member _.H = h
    member _.Ram = ram
    member _.Ga(p: int) = 0x100000u + uint32 (p * 4096)
    member _.Put p dwi v = put p dwi v
    member _.Get (p: int) (dwi: int) = BitConverter.ToUInt32(ram, p * 4096 + dwi * 4)
    /// PPGTT VA -> backing page dword.
    member _.VaPut (va: int) (v: uint32) = put (32 + va / 4096) ((va % 4096) / 4) v
    member _.VaGet (va: int) = BitConverter.ToUInt32(ram, 32 * 4096 + va)
    member this.Ring (p: int) (cmds: uint32[]) = cmds |> Array.iteri (fun i v -> put p i v)
    /// Gen12 xcs register state (intel_lrc.c gen12_xcs_offsets) at state page `sp`.
    member this.Image (sp: int) (ringPage: int) (head: int) (tail: int) =
        for i in 0 .. 1023 do put sp i 0u
        let lri (n: int) = (0x22u <<< 23) ||| (1u <<< 19) ||| (1u <<< 12) ||| uint32 (2 * n - 1)
        put sp 1 (lri 13)
        let regs1 = [| 0x244; 0x34; 0x30; 0x38; 0x3c; 0x168; 0x140; 0x110; 0x1c0; 0x1c4; 0x1c8; 0x180; 0x2b4 |]
        regs1 |> Array.iteri (fun k r -> put sp (2 + 2 * k) (uint32 r))
        put sp 3 0x00090008u                              // CONTEXT_CONTROL (masked)
        put sp 5 (uint32 head)
        put sp 7 (uint32 tail)
        put sp 9 (this.Ga ringPage)
        put sp 11 0x1u                                    // RING_CTL: 1 page, valid
        put sp 33 (lri 9)
        let regs2 = [| 0x3a8; 0x28c; 0x288; 0x284; 0x280; 0x27c; 0x278; 0x274; 0x270 |]
        regs2 |> Array.iteri (fun k r -> put sp (34 + 2 * k) (uint32 r))
        put sp 49 (uint32 (phys 12 >>> 32))
        put sp 51 (uint32 (phys 12))
        put sp 52 (0x0Au <<< 23 ||| 1u)                   // MI_BATCH_BUFFER_END | 1
    member _.Desc (ppPage: int) (id: int) = uint64 (0x100000u + uint32 (ppPage * 4096)) ||| 1UL ||| (3UL <<< 3) ||| (uint64 id <<< 37)
    member _.Submit (eng: int) (d0: uint64) (d1: uint64) =
        h.W32(eng + 0x510, uint32 d0); h.W32(eng + 0x514, uint32 (d0 >>> 32))
        h.W32(eng + 0x518, uint32 d1); h.W32(eng + 0x51C, uint32 (d1 >>> 32))
        h.W32(eng + 0x550, 1u)
    member _.Run (ns: int64) = h.AdvanceTo(h.Now + ns)
    /// CSB entries written so far on the engine with HWSP page hp: (lower, upper) list.
    member this.Csb (hp: int) (n: int) = [ for i in 0 .. n - 1 -> struct (this.Get hp (0x10 + 2 * i), this.Get hp (0x11 + 2 * i)) ]

let MI_NOOP = 0u
let MI_BBE = 0x0Au <<< 23
let MI_ARB_CHECK = 0x05u <<< 23
let MI_USER_INT = 0x02u <<< 23
let sdiGgtt (a: uint32) (v: uint32) = [| (0x20u <<< 23) ||| (1u <<< 22) ||| 2u; a; 0u; v |]
let sdiPp (a: uint32) (v: uint32) = [| (0x20u <<< 23) ||| 2u; a; 0u; v |]
let bbStart (ppgtt: bool) (a: uint32) = [| (0x31u <<< 23) ||| (if ppgtt then 1u <<< 8 else 0u) ||| 1u; a; 0u |]

let testGt () =
    // 1. Ring with SDI + PIPE_CONTROL + USER_INTERRUPT; promote/complete CSB; IIR selector handshake.
    let r = GtRig()
    let h = r.H
    let ring = Array.concat [ sdiGgtt (r.Ga 11) 7u
                              [| 0x7A000004u; (1u <<< 24) ||| (1u <<< 14); r.Ga 11 + 8u; 0u; 8u; 0u; MI_USER_INT; 0u |] ]
    r.Ring 8 ring
    r.Image 3 8 0 (ring.Length * 4)
    r.Submit 0x2000 (r.Desc 2 5) 0UL
    checkEq "gt not yet" 0 h.Irq.Count
    r.Run 50_000L
    checkEq "seqno written" 7u (r.Get 11 0)
    checkEq "pipe_control written" 8u (r.Get 11 2)
    checkEq "ctx head saved" (uint32 (ring.Length * 4)) (r.Get 3 5)
    checkEq "mmio head=tail" (h.R32 0x2030) (h.R32 0x2034)
    checkEq "mi_mode idle" (1u <<< 9) (h.R32 0x209C &&& (1u <<< 9))
    checkEq "csb write index" 1u (r.Get 0 0x2F)
    checkEq "csb0 promote" (1u ||| (5u <<< 15)) (r.Get 0 0x10)
    checkEq "csb0 away idle" (0x7FFu <<< 15) (r.Get 0 0x11)
    checkEq "csb1 to idle" (0x7FFu <<< 15) (r.Get 0 0x12)
    checkEq "csb1 away ctx" (5u <<< 15) (r.Get 0 0x13)
    checkEq "csb ptr mmio" 1u (h.R32 0x23A0 &&& 0xFu)
    check "gt irq" (h.Irq.Count >= 1)
    checkEq "intr dw0" 1u (h.R32 0x190018)
    h.W32(0x190010, 0u)
    h.W32(0x190070, 1u)
    checkEq "identity" ((1u <<< 31) ||| 0x101u) (h.R32 0x190060)
    h.W32(0x190060, 1u <<< 31)
    h.W32(0x190018, 1u)
    checkEq "intr dw0 cleared" 0u (h.R32 0x190018)
    h.W32(0x190010, 1u <<< 31)
    checkEq "mstr clear" 0x80000000u (h.R32 0x190010)
    h.W32(0x209C, 0x01000100u)
    checkEq "stop ring + idle" 0x300u (h.R32 0x209C)
    h.W32(0x209C, 0x01000000u)
    checkEq "rpm_config0 19.2MHz" 0xEu (h.R32 0xD00)

    // 2. Batch in PPGTT: chained + 2nd level BB, SDI, LRI GPR, MI_MATH, SRM, read-only PTE, predicate.
    let r = GtRig()
    let h = r.H
    let gprLo n = 0x2600 + 8 * n
    let lri (reg: int) (v: uint32) = [| (0x22u <<< 23) ||| 1u; uint32 reg; v |]
    let srmPp (reg: int) (a: uint32) = [| (0x24u <<< 23) ||| 2u; uint32 reg; a; 0u |]
    let alu (o: uint32) (a: uint32) (b: uint32) = (o <<< 20) ||| (a <<< 10) ||| b
    let mathAdd = [| (0x1Au <<< 23) ||| 3u; alu 0x080u 0x20u 0u; alu 0x080u 0x21u 1u; alu 0x100u 0u 0u; alu 0x180u 2u 0x31u |]
    let bb1 = Array.concat [ sdiPp 0x100u 0x11u
                             lri (gprLo 0) 40u; lri (gprLo 1) 2u
                             mathAdd
                             srmPp (gprLo 2) 0x104u
                             sdiPp (63u * 4096u) 0xBADu                      // read-only page: dropped
                             bbStart true 0x2000u ]                          // chain (same level)
    let bb2 = Array.concat [ [| (0x31u <<< 23) ||| (1u <<< 22) ||| (1u <<< 8) ||| 1u; 0x3000u; 0u |]   // 2nd level
                             sdiPp 0x10Cu 0x33u; [| MI_BBE |] ]
    let bb3 = Array.concat [ sdiPp 0x108u 0x22u; [| MI_BBE |] ]
    bb1 |> Array.iteri (fun i v -> r.VaPut (0x1000 + 4 * i) v)
    bb2 |> Array.iteri (fun i v -> r.VaPut (0x2000 + 4 * i) v)
    bb3 |> Array.iteri (fun i v -> r.VaPut (0x3000 + 4 * i) v)
    let ring = Array.concat [ bbStart true 0x1000u; [| MI_NOOP |]; sdiGgtt (r.Ga 11) 1u ]
    r.Ring 8 ring
    r.Image 3 8 0 (ring.Length * 4)
    r.Submit 0x2000 (r.Desc 2 6) 0UL
    r.Run 100_000L
    checkEq "pp sdi" 0x11u (r.VaGet 0x100)
    checkEq "mi_math add + srm" 42u (r.VaGet 0x104)
    checkEq "2nd level returned" 0x22u (r.VaGet 0x108)
    checkEq "after 2nd level" 0x33u (r.VaGet 0x10C)
    checkEq "ro pte dropped" 0u (r.VaGet (63 * 4096))
    checkEq "ring resumed after batch" 1u (r.Get 11 0)

    // 3. Unprivileged batch: GGTT bit ignored (goes to PPGTT), LRI outside whitelist dropped.
    let r = GtRig()
    let h = r.H
    let lri (reg: uint32) (v: uint32) = [| (0x22u <<< 23) ||| 1u; reg; v |]
    let bb = Array.concat [ sdiGgtt 0x200u 0x55u; lri 0x2600u 9u
                            lri 0xB134u 0xA0000000u            // L3ALLOC: user-writable (iris)
                            lri 0x20D8u 0x00100010u            // CS_DEBUG_MODE2 (masked): user-writable
                            lri 0x4200u 0x00ABC000u            // GFX_AUX_TABLE_BASE_ADDR: user-writable
                            lri 0x2580u 0xFFFFFFFFu            // CS_CHICKEN1: privileged
                            lri 0x7304u 0xFFFFFFFFu            // COMMON_SLICE_CHICKEN3: privileged
                            lri 0x22034u 0x40u                 // another engine's RING_HEAD
                            lri 0xA188u 0x00010001u            // forcewake: privileged
                            [| MI_BBE |] ]
    bb |> Array.iteri (fun i v -> r.VaPut (0x1000 + 4 * i) v)
    let ring = Array.append (bbStart true 0x1000u) [| MI_NOOP |]
    r.Ring 8 ring
    r.Image 3 8 0 16
    r.Submit 0x2000 (r.Desc 2 6) 0UL
    r.Run 100_000L
    checkEq "nonpriv ggtt->ppgtt" 0x55u (r.VaGet 0x200)
    checkEq "nonpriv gpr ok" 9u (h.R32 0x2600)
    checkEq "nonpriv L3ALLOC written" 0xA0000000u (h.R32 0xB134)
    checkEq "nonpriv CS_DEBUG_MODE2 written (masked)" 0x10u (h.R32 0x20D8)
    checkEq "nonpriv aux table base written" 0x00ABC000u (h.R32 0x4200)
    check "nonpriv CS_CHICKEN1 dropped" (h.R32 0x2580 <> 0xFFFFFFFFu)
    check "nonpriv slice chicken dropped" (h.R32 0x7304 <> 0xFFFFFFFFu)
    check "nonpriv other ring dropped" (h.R32 0x22034 <> 0x40u)
    check "nonpriv forcewake dropped" (h.R32 0xA188 <> 0x00010001u)

    // 4. Semaphore wait (poll) blocks until memory changes; WAIT_SEMAPHORE interrupt.
    let r = GtRig()
    let h = r.H
    let ring = Array.concat [ [| (0x1Cu <<< 23) ||| (1u <<< 22) ||| (1u <<< 15) ||| (4u <<< 12) ||| 2u; 5u; r.Ga 11 + 0x40u; 0u |]
                              sdiGgtt (r.Ga 11) 0x77u; [| MI_NOOP; MI_NOOP |] ]
    r.Ring 8 ring
    r.Image 3 8 0 (ring.Length * 4)
    r.Submit 0x2000 (r.Desc 2 7) 0UL
    r.Run 200_000L
    checkEq "sem blocked" 0u (r.Get 11 0)
    check "sem not idle" (h.R32 0x209C &&& (1u <<< 9) = 0u)
    checkEq "execlist status hi = ccid" (uint32 ((r.Desc 2 7) >>> 32)) (h.R32 0x2238)
    r.Put 11 0x10 5u
    r.Run 500_000L
    checkEq "sem released" 0x77u (r.Get 11 0)

    // 5. Preemption: spinner (IGT dummyload shape) on ctx A, ctx B submitted -> A preempted at
    //    ARB_CHECK, B runs, then A resubmitted and its loop ended via the COND_BBE word.
    let r = GtRig()
    let h = r.H
    let loopVa = 0x1000u
    let spin = Array.concat [ [| MI_ARB_CHECK |]; Array.create 16 MI_NOOP
                              [| (0x36u <<< 23) ||| (1u <<< 21) ||| 2u; MI_BBE; 0x1800u; 0u |]
                              bbStart true loopVa ]
    spin |> Array.iteri (fun i v -> r.VaPut (int loopVa + 4 * i) v)
    r.VaPut 0x1800 0xFFFFFFFFu
    let ringA = Array.concat [ bbStart true loopVa; [| MI_NOOP |]; sdiGgtt (r.Ga 11) 0xAu ]
    r.Ring 8 ringA
    r.Image 3 8 0 (ringA.Length * 4)
    let ringB = Array.concat [ sdiGgtt (r.Ga 11 + 4u) 0xBu; [| MI_NOOP; MI_NOOP |] ]
    r.Ring 9 ringB
    r.Image 5 9 0 (ringB.Length * 4)
    let dA = r.Desc 2 1
    let dB = r.Desc 4 2
    r.Submit 0x2000 dA 0UL
    r.Run 200_000L
    checkEq "spinning" 0u (r.Get 11 0)
    r.Submit 0x2000 dB 0UL
    r.Run 200_000L
    checkEq "B ran" 0xBu (r.Get 11 1)
    checkEq "A still not done" 0u (r.Get 11 0)
    // CSB: 0 promote A; 1 preempt A->B (new queue); 2 B complete -> idle
    checkEq "csb1 preempt to B" (1u ||| (2u <<< 15)) (r.Get 0 0x12)
    checkEq "csb1 away A" (1u <<< 15) (r.Get 0 0x13)
    checkEq "csb2 idle" (0x7FFu <<< 15) (r.Get 0 0x14)
    r.Submit 0x2000 (dA ||| 4UL) 0UL                  // resubmit A (FORCE_RESTORE)
    r.Run 100_000L
    checkEq "A resumed spinning" 0u (r.Get 11 0)
    r.VaPut 0x1800 MI_BBE
    r.Run 200_000L
    checkEq "A done after cond bbe" 0xAu (r.Get 11 0)

    // 6. Invalid instruction -> EIR, CS master error irq, engine hung; GDRST engine reset recovers.
    let r = GtRig()
    let h = r.H
    r.VaPut 0x1000 0xDEADBEEFu
    let ring = Array.concat [ bbStart true 0x1000u; [| MI_NOOP |] ]
    r.Ring 8 ring
    r.Image 3 8 0 (ring.Length * 4)
    r.Submit 0x2000 (r.Desc 2 3) 0UL
    r.Run 100_000L
    checkEq "eir instruction" 1u (h.R32 0x20B0 &&& 1u)
    checkEq "ipehr" 0xDEADBEEFu (h.R32 0x2068)
    check "not idle while hung" (h.R32 0x209C &&& (1u <<< 9) = 0u)
    h.W32(0x209C, 0x01000100u)                       // STOP_RING
    h.W32(0x941C, 1u <<< 1)                          // GDRST rcs
    checkEq "gdrst cleared" 0u (h.R32 0x941C)
    checkEq "eir reset" 0u (h.R32 0x20B0)
    check "idle after reset" (h.R32 0x209C &&& (1u <<< 9) <> 0u)
    checkEq "status hi idle" 0u (h.R32 0x2238)

/// CPU reference tiling (Gen12 X: 512Bx8, Y: 128Bx32 in 16B OWords).
let tiledOffset (tiling: int) (pitch: int) (xb: int) (y: int) =
    match tiling with
    | 1 -> (y / 8) * pitch * 8 + (xb / 512) * 4096 + (y % 8) * 512 + xb % 512
    | 2 -> (y / 32) * pitch * 32 + (xb / 128) * 4096 + (xb % 128 / 16) * 512 + (y % 32) * 16 + xb % 16
    | _ -> y * pitch + xb

let testTlbInv () =
    // GEN12_*_TLB_INV_CR: request bit reads set until the invalidation completes,
    // then clears (i915 polls up to 4 ms); masked on VD/VE, plain on GFX/BLT.
    // Engines are idle throughout: completion must not depend on them running.
    let r = GtRig()
    let h = r.H
    h.W32(0xCED8, 1u)
    checkEq "tlb gfx pending" 1u (h.R32 0xCED8)
    h.W32(0xCEE4, 1u)
    h.W32(0xCEDC, 0x00040004u)                            // vcs2: _MASKED_BIT_ENABLE(BIT(2))
    checkEq "tlb vd masked pending" 4u (h.R32 0xCEDC)
    h.W32(0xCEE0, 0x00000001u)                            // no mask bit: no request
    checkEq "tlb ve unmasked ignored" 0u (h.R32 0xCEE0)
    r.Run 10_000L
    checkEq "tlb gfx done" 0u (h.R32 0xCED8)
    checkEq "tlb blt done" 0u (h.R32 0xCEE4)
    checkEq "tlb vd done" 0u (h.R32 0xCEDC)

/// ../gpu backend kernel q_global_id (IntelBackendTests): c[i] = a[i] * 3 + workgroupX,
/// local size 64 (4 SIMD16 threads), bindings a = BTI 0, c = BTI 1; per-thread CURBE
/// block of one GRF whose dword 0 is the thread index.
let private kGlobalId =
    [|
        0x00040161u; 0x06050660u; 0x00000024u; 0x00000000u; 0x80030161u; 0x0a054410u; 0x00000000u; 0x76543210u
        0x80030140u; 0x0a858110u; 0x01460a05u; 0x00000008u; 0x00040161u; 0x0b050120u; 0x00580a05u; 0x00000000u
        0x00040169u; 0x0d058220u; 0x02000104u; 0x00000004u; 0x00040140u; 0x0b050220u; 0x02460b05u; 0x00460d05u
        0x00040165u; 0x08058260u; 0x02460b05u; 0x0000003fu; 0x00040169u; 0x04058660u; 0x02460605u; 0x00000006u
        0x00040140u; 0x04050660u; 0x06460405u; 0x00460805u; 0x00040161u; 0x02050660u; 0x00460405u; 0x00000000u
        0x00040161u; 0x0f054660u; 0x00000000u; 0x00000004u; 0x00040141u; 0x11050660u; 0x01460205u; 0x00560f06u
        0x00040141u; 0x13050660u; 0x01460205u; 0x00560f16u; 0x00040140u; 0x11160110u; 0x01561116u; 0x00561306u
        0x00049031u; 0x15140000u; 0xcc001114u; 0x00160000u; 0x80002001u; 0x00010200u; 0x00000000u; 0x00000000u
        0x00040161u; 0x17054660u; 0x00000000u; 0x00000003u; 0x00040141u; 0x19050660u; 0x01461505u; 0x00561706u
        0x00040141u; 0x1b050660u; 0x01461505u; 0x00561716u; 0x00040140u; 0x19160110u; 0x01561916u; 0x00561b06u
        0x00040161u; 0x1d050660u; 0x00460605u; 0x00000000u; 0x00040140u; 0x1f050660u; 0x06461905u; 0x00461d05u
        0x00049031u; 0x00000000u; 0xcc021114u; 0x00961f14u; 0x80002001u; 0x00010200u; 0x00000000u; 0x00000000u
        0x80030161u; 0x7f050220u; 0x00460005u; 0x00000000u; 0x80040131u; 0x00000004u; 0x70007f0cu; 0x00000000u
        0x00000060u; 0x00000000u; 0x00000000u; 0x00000000u; 0x00000060u; 0x00000000u; 0x00000000u; 0x00000000u
        0x00000060u; 0x00000000u; 0x00000000u; 0x00000000u; 0x00000060u; 0x00000000u; 0x00000000u; 0x00000000u
    |]

let testCompute () =
    let r = GtRig()
    let h = r.H
    let groups, local, nThr = 4, 64, 4
    let n = groups * local
    let kva, sva, ava, cva = 0x4000, 0x8000, 0x10000, 0x11000
    kGlobalId |> Array.iteri (fun i w -> r.VaPut (kva + 4 * i) w)
    for i in 0 .. n - 1 do r.VaPut (ava + 4 * i) (uint32 (i * 7 - 300)); r.VaPut (cva + 4 * i) 0xDEADu
    // Surface states (RAW buffers) at +0x000/+0x040, binding table at +0x400.
    let surf (off: int) (va: int) (size: int) =
        let m = uint32 size - 1u
        let ss = Array.zeroCreate<uint32> 16
        ss.[0] <- (4u <<< 29) ||| (511u <<< 18)
        ss.[2] <- (m &&& 0x7Fu) ||| (((m >>> 7) &&& 0x3FFFu) <<< 16)
        ss.[3] <- ((m >>> 21) &&& 0x7FFu) <<< 21
        ss.[8] <- uint32 va
        ss |> Array.iteri (fun i v -> r.VaPut (sva + off + 4 * i) v)
    surf 0x000 ava (4 * n)
    surf 0x040 cva (4 * n)
    r.VaPut (sva + 0x400) 0x000u
    r.VaPut (sva + 0x404) 0x040u
    // IDD at +0x800; CURBE (thread index per per-thread block) at +0xC00.
    let idd = [| 0u; 0u; 0u; 0u; 0x400u ||| 2u; 1u <<< 16; uint32 nThr; 0u |]
    idd |> Array.iteri (fun i v -> r.VaPut (sva + 0x800 + 4 * i) v)
    for t in 0 .. nThr - 1 do
        for d in 0 .. 7 do r.VaPut (sva + 0xC00 + 32 * t + 4 * d) (if d = 0 then uint32 t else 0u)
    let sba = [| 0x61010014u; 1u; 0u; 0u; uint32 sva ||| 1u; 0u; uint32 sva ||| 1u; 0u; 1u; 0u; uint32 kva ||| 1u; 0u
                 0xFFFFF001u; 0xFFFFF001u; 0xFFFFF001u; 0xFFFFF001u; 1u; 0u; 0u; 1u; 0u; 0u |]
    let vfe = [| 0x70000007u; 0u; 0u; (63u <<< 16) ||| (2u <<< 8); 0u; (2u <<< 16) ||| 4u; 0u; 0u; 0u |]
    let curbe = [| 0x70010002u; 0u; uint32 (32 * nThr); 0xC00u |]
    let iddl = [| 0x70020002u; 0u; 32u; 0x800u |]
    let walker = [| 0x7105000Du; 0u; 0u; 0u; (1u <<< 30) ||| uint32 (nThr - 1); 0u; 0u; uint32 groups; 0u; 0u; 1u; 0u; 1u
                    0xFFFFu; 0xFFFFFFFFu |]
    let bb = Array.concat [ [| 0x69040302u |]; sba; vfe; curbe; iddl; walker; [| MI_BBE |] ]
    bb |> Array.iteri (fun i v -> r.VaPut (0x1000 + 4 * i) v)
    let ring = Array.concat [ bbStart true 0x1000u; [| MI_NOOP |]; sdiGgtt (r.Ga 11) 0x77u ]
    r.Ring 8 ring
    r.Image 3 8 0 (ring.Length * 4)
    r.Submit 0x2000 (r.Desc 2 5) 0UL
    r.Run 5_000_000L
    checkEq "compute: batch completed" 0x77u (r.Get 11 0)
    let mutable bad = 0
    for i in 0 .. n - 1 do
        let exp = uint32 ((i * 7 - 300) * 3 + i / local)
        if r.VaGet (cva + 4 * i) <> exp then bad <- bad + 1
    checkEq "compute: gpgpu_walker q_global_id results" 0 bad
    check "compute: no lint" (not (h.Logs |> Seq.exists (fun l -> l.Contains "HWLINT")))

let testFaultRegs () =
    // GEN12_RING_FAULT_REG / FAULT_TLB_DATA0/1 latch the first PPGTT fault.
    let r = GtRig()
    let h = r.H
    let bb = Array.concat [ sdiPp 0x200040u 1u        // PD[1] empty: not present
                            sdiPp 0x300080u 2u        // second fault: register already valid
                            [| MI_BBE |] ]
    bb |> Array.iteri (fun i v -> r.VaPut (0x1000 + 4 * i) v)
    let ring = Array.concat [ bbStart true 0x1000u; [| MI_NOOP |]; sdiGgtt (r.Ga 11) 0x55u ]
    r.Ring 10 ring
    r.Image 7 10 0 (ring.Length * 4)
    r.Submit 0x22000 (r.Desc 6 9) 0UL
    r.Run 1_000_000L
    checkEq "fault: batch continued" 0x55u (r.Get 11 0)
    let f = h.R32 0xCEC4
    checkEq "fault valid" 1u (f &&& 1u)
    checkEq "fault engine id = bcs0 (3<<3)" 24u ((f >>> 12) &&& 0x1Fu)
    checkEq "fault type not-present" 0u ((f >>> 1) &&& 3u)
    checkEq "fault va 43:12 (first fault)" 0x200u (h.R32 0xCEB8)
    checkEq "fault ppgtt" 0u (h.R32 0xCEBC &&& 0x10u)
    // i915 clears with an rmw dropping RING_FAULT_VALID; a write to the
    // read-only page (PT[63]) then latches type 1.
    h.W32(0xCEC4, f &&& ~~~1u)
    let bb2 = Array.concat [ sdiPp 0x3F010u 3u; [| MI_BBE |] ]
    bb2 |> Array.iteri (fun i v -> r.VaPut (0x2000 + 4 * i) v)
    let ring2 = Array.concat [ bbStart true 0x2000u; [| MI_NOOP |]; sdiGgtt (r.Ga 11) 0x66u ]
    let start = ring.Length
    ring2 |> Array.iteri (fun i v -> r.Put 10 (start + i) v)
    r.Put 7 7 (uint32 ((start + ring2.Length) * 4))                  // image RING_TAIL
    r.Submit 0x22000 (r.Desc 6 9) 0UL
    r.Run 1_000_000L
    let f2 = h.R32 0xCEC4
    checkEq "ro fault valid+type1" 3u (f2 &&& 7u)
    checkEq "ro fault va" 0x3Fu (h.R32 0xCEB8)
    checkEq "ro write dropped" 0u (r.VaGet 0x3F010)

let testBlt () =
    let r = GtRig()
    let h = r.H
    // 64x32 32bpp, pitch 512: fast copy linear -> Y, fast copy Y -> X, src copy X -> linear; color fill.
    let w, hgt, pitch = 64, 32, 512
    let srcVa, yVa, xVa, linVa = 0x8000, 0x10000, 0x18000, 0x20000
    for y in 0 .. hgt - 1 do
        for x in 0 .. w - 1 do r.VaPut (srcVa + y * pitch + 4 * x) (uint32 (y * 1000 + x) ||| 0xAB000000u)
    // XY_FAST_COPY_BLT: dst Y (dw0 13:14=2), src linear; dw1 depth 3 (32bpp), pitch bytes for linear, dwords? -> tiled pitch in dwords
    let fast (srcTile: uint32) (srcPitch: uint32) (srcA: uint32) (dstTile: uint32) (dstPitch: uint32) (dstA: uint32) =
        [| (0x2u <<< 29) ||| (0x42u <<< 22) ||| (srcTile <<< 20) ||| (dstTile <<< 13) ||| 8u
           (3u <<< 24) ||| dstPitch; 0u; (uint32 hgt <<< 16) ||| uint32 w; dstA; 0u; 0u; srcPitch; srcA; 0u |]
    // XY_SRC_COPY_BLT X-tiled -> linear (rop 0xCC, 32bpp, rgb+alpha)
    let srcCopy =
        [| (0x2u <<< 29) ||| (0x53u <<< 22) ||| (3u <<< 20) ||| (1u <<< 15) ||| 8u
           (3u <<< 24) ||| (0xCCu <<< 16) ||| uint32 pitch; 0u; (uint32 hgt <<< 16) ||| uint32 w; uint32 linVa; 0u
           0u; uint32 (pitch / 4); uint32 xVa; 0u |]
    let color = [| (0x2u <<< 29) ||| (0x50u <<< 22) ||| (3u <<< 20) ||| 5u; (3u <<< 24) ||| (0xF0u <<< 16) ||| uint32 pitch
                   (2u <<< 16) ||| 2u; (4u <<< 16) ||| 6u; 0x28000u; 0u; 0x12345678u |]
    let bb = Array.concat [ fast 0u (uint32 pitch) (uint32 srcVa) 2u (uint32 pitch / 4u) (uint32 yVa)
                            fast 2u (uint32 pitch / 4u) (uint32 yVa) 1u (uint32 pitch / 4u) (uint32 xVa)
                            srcCopy; color; [| MI_BBE |] ]
    bb |> Array.iteri (fun i v -> r.VaPut (0x1000 + 4 * i) v)
    let ring = Array.concat [ bbStart true 0x1000u; [| MI_NOOP |]
                              [| (0x26u <<< 23) ||| (1u <<< 14) ||| 2u; (r.Ga 11) ||| 4u; 0u; 0x99u |] ]
    r.Ring 10 ring
    r.Image 7 10 0 (ring.Length * 4)
    r.Submit 0x22000 (r.Desc 6 9) 0UL
    r.Run 2_000_000L
    checkEq "bcs flush_dw post-sync" 0x99u (r.Get 11 0)
    let mutable yBad = 0
    let mutable xBad = 0
    let mutable lBad = 0
    for y in 0 .. hgt - 1 do
        for x in 0 .. w - 1 do
            let v = uint32 (y * 1000 + x) ||| 0xAB000000u
            if r.VaGet (yVa + tiledOffset 2 pitch (4 * x) y) <> v then yBad <- yBad + 1
            if r.VaGet (xVa + tiledOffset 1 pitch (4 * x) y) <> v then xBad <- xBad + 1
            if r.VaGet (linVa + y * pitch + 4 * x) <> v then lBad <- lBad + 1
    checkEq "fast copy lin->Y" 0 yBad
    checkEq "fast copy Y->X" 0 xBad
    checkEq "src copy X->lin" 0 lBad
    let mutable cBad = 0
    for y in 0 .. 7 do
        for x in 0 .. 7 do
            let inside = x >= 2 && x < 6 && y >= 2 && y < 4
            let v = r.VaGet (0x28000 + y * pitch + 4 * x)
            if inside <> (v = 0x12345678u) then cBad <- cBad + 1
    checkEq "color blt rect" 0 cBad
    check "no hang" (not (h.Logs |> Seq.exists (fun l -> l.Contains "engine hangs" || l.Contains "invalid instruction")))

let testDumpSeed () =
    let dir = "/home/dave/.cache/tmp/claude-1000/s/403727433924/scratchpad/trackB"
    let path = Path.Combine(dir, "state_test.json")
    let h = Harness(fun o -> { o with DumpState = Some path })
    h.W32(0x45404, 0x2u)                         // driver requests PW1
    h.W32(0x46010, (1u <<< 31) ||| (1u <<< 27))  // DPLL0 on
    let _ = trainPortA h 0x0Auy 4 [| 0 |]       // DDI A on, link trained
    h.EnablePipeA()
    h.W64(I915_GGTT_BASE + 0x302 * 8, 0x40000000UL ||| 1UL)
    h.W32(0x70188, 4096u / 64u)
    h.W32(0x70190, (767u <<< 16) ||| 1023u)
    h.W32(0x70180, 0x84000000u)
    h.W32(0x7019C, 0x302000u)
    h.W32(I915_GEN8_DE_PIPE_IER 0, 1u)
    h.W32(I915_GEN8_DE_PIPE_IMR 0, 0xFFFFFFFEu)
    h.NextVblank()
    h.AdvanceTo(h.Now + 3_000_000L)
    let dsl = h.R32 (I915_PIPEDSL 0)
    h.W32(0x70008, 0u)                           // driver shuts the display off ...
    h.M.Stop()                                   // ... dump keeps the last display-on state
    let text = File.ReadAllText path
    check "dump format" (text.Contains "\"format\": \"fakegpu-intel-state\"" && text.Contains "\"version\": 1")
    check "dump reason" (text.Contains "\"reason\": \"last-pipe-off\"")
    check "dump scanout pages" (text.Contains "\"scanout_pages\"" && text.Contains "0x40000000")
    // boot a fresh device from it
    let s = Harness(fun o -> { o with SeedState = Some path })
    checkEq "seed transconf" 0xC0000000u (s.R32 0x70008)
    check "seed pipe running" s.Model.State.Pipes.[0].Enabled
    checkEq "seed refresh" 60.0 (Math.Round(s.Model.State.Pipes.[0].RefreshHz, 3))
    checkEq "seed dsl phase" dsl (s.R32 (I915_PIPEDSL 0))
    checkEq "seed plane surf" 0x302000u (s.R32 0x7019C)
    checkEq "seed surflive" 0x302000u (s.R32 (I915_PLANE_SURFLIVE 0 0))
    checkEq "seed ggtt" (Some 0x40000000UL) (match s.Model.State.Ggtt.TryGetValue 0x302L with | true, v -> Some v | _ -> None)
    checkEq "seed pw moved to bios" 0x3u (s.R32 0x45400)
    checkEq "seed pw driver clear" 0x1u (s.R32 0x45404)
    checkEq "seed dpll" 0xCC000000u (s.R32 0x46010)
    checkEq "seed imr masked" 0xFFFFFFFFu (s.R32 (I915_GEN8_DE_PIPE_IMR 0))
    checkEq "seed ier clear" 0u (s.R32 (I915_GEN8_DE_PIPE_IER 0))
    checkEq "seed iir clear" 0u (s.R32 (I915_GEN8_DE_PIPE_IIR 0))
    let _, ls = auxXfer s [| 0x90uy; 0x02uy; 0x02uy; 2uy |]
    checkEq "seed link trained" [| 0uy; 0x77uy; 0x77uy; 0x01uy |] ls
    let frames0 = s.R32 (I915_PIPE_FRMCOUNT 0)
    s.NextVblank()
    checkEq "seed vblank runs" (frames0 + 1u) (s.R32 (I915_PIPE_FRMCOUNT 0))
    checkEq "seed no irq (masked)" 0 s.Irq.Count
    // reset re-seeds
    s.W32(0x70008, 0u)
    s.M.Reset()
    checkEq "reset reseeds" 0xC0000000u (s.R32 0x70008)

let lintLines (h: Harness) = h.Logs |> Seq.filter (fun l -> l.Contains "HWLINT") |> List.ofSeq
let hasLint (h: Harness) (rule: string) = lintLines h |> List.exists (fun l -> l.Contains("HWLINT " + rule + ":"))

/// A correctly programmed 1024x768 linear XRGB plane on pipe A (pipe on first).
let goodPlane (h: Harness) (ramBase: uint64) =
    h.W32(0x45404, 0x2AAu)                              // PW1..PW5 requested
    h.W32(0x6001C, (1023u <<< 16) ||| 767u)             // PIPESRC
    h.EnablePipeA()
    for p in 0 .. 767 do h.W64(I915_GGTT_BASE + (0x300 + p) * 8, (ramBase + uint64 (p * 4096)) ||| 1UL)
    h.W32(0x70188, 4096u / 64u)
    h.W32(0x70190, (767u <<< 16) ||| 1023u)
    h.W32(0x7027C, (0x7Fu <<< 16) ||| 0u)                // DDB blocks 0..127
    h.W32(0x70180, 0x84000000u)
    h.W32(0x7019C, 0x300000u)
    h.NextVblank()

let testGucMmio () =
    // MMIO H2G (SOFT_SCRATCH + GUC_HOST_INTERRUPT) reaches the same action
    // handler as the CT: CLIENT_SOFT_RESET on suspend (CT already down).
    let h = Harness()
    let gs = Guc.state h.Model.State
    gs.Running <- true
    let send (action: uint32) =
        h.W32(0x190240, (0u <<< 28) ||| action)                 // host origin, TYPE_REQUEST
        h.W32(0x1901F0, 1u)
        h.AdvanceTo(h.Now + 1_000_000L)
        h.R32 0x190240
    let r = send 0x5507u
    checkEq "mmio CLIENT_SOFT_RESET: success" 0xF0000000u (r &&& 0xF0000000u)
    let r = send 0x7777u
    check "mmio unknown action: GuC failure reply" (r >>> 31 = 1u && (r >>> 28) &&& 7u <> 7u)

let testCsDesync () =
    // Malformed command streams are linted (the CS still does what the dwords say).
    let runRcs (bb: uint32[]) =
        let r = GtRig()
        bb |> Array.iteri (fun i v -> r.VaPut (0x1000 + 4 * i) v)
        let ring = Array.append (bbStart true 0x1000u) [| MI_NOOP |]
        r.Ring 8 ring
        r.Image 3 8 0 (ring.Length * 4)
        r.Submit 0x2000 (r.Desc 2 6) 0UL
        r.Run 100_000L
        r.H
    // GtRig runs with HwLint off: check the engine log line the lint also writes.
    let hasLint (h: Harness) (rule: string) = h.Logs |> Seq.exists (fun l -> l.Contains(" " + rule + ": "))
    // 5-dword PIPE_CONTROL (header says 6): STATE_BASE_ADDRESS's header is
    // swallowed, its address dword 0x05100001 decodes as an MI_BBE with MBZ bits.
    let h = runRcs [| 0x7A000004u; 1u <<< 20; 0u; 0u; 0u; 0x61010014u; 1u; 0u; 0u; 0x05100001u; 0u; MI_BBE |]
    check "desync: stray BBE linted" (hasLint h "cs_desync")
    check "desync: no length lint for a well-formed header" (not (hasLint h "cs_bad_length"))
    // A fixed-length command whose DWord Length disagrees with the spec.
    let h = runRcs [| 0x7A000003u; 1u <<< 20; 0u; 0u; 0u; MI_BBE |]
    check "bad length: PIPE_CONTROL 5 dwords linted" (hasLint h "cs_bad_length")
    // Short gfx9-form 3DSTATE_STENCIL_BUFFER (5 dw, gen12 spec 8): legal, not linted.
    let h = runRcs [| 0x78060003u; 0u; 0u; 0u; 0u; MI_BBE |]
    check "short 3DSTATE: not linted" (not (hasLint h "cs_bad_length" || hasLint h "cs_desync"))
    // Undecodable header: CS error + lint.
    let h = runRcs [| 0x3F800000u; MI_BBE |]
    check "undecodable header linted" (hasLint h "cs_desync")
    // A clean batch stays quiet.
    let h = runRcs [| 0x7A000004u; 1u <<< 20; 0u; 0u; 0u; 0u; MI_BBE |]
    check "clean batch: no lint" (not (hasLint h "cs_desync" || hasLint h "cs_bad_length" || hasLint h "cs_model_length"))

let testLint () =
    let lint o = { o with HwLint = true }
    // clean programming: no lint at all
    let h = Harness(lint)
    let ram = h.Dma.Map(0x40000000UL, 768 * 4096)
    goodPlane h 0x40000000UL
    h.W32(I915_GEN8_DE_PIPE_IIR 0, 0xFFFFFFFFu)        // reset-style clear: fine
    checkEq "lint clean" [] (lintLines h)
    // each rule
    let b = Harness(lint)
    b.Dma.Map(0x40000000UL, 768 * 4096) |> ignore
    b.W32(0x70180, 0x84000000u)
    b.W32(0x7019C, 0x300000u)                           // plane enabled, pipe off
    check "lint plane_on_disabled_pipe" (hasLint b "plane_on_disabled_pipe")
    b.W32(0x71008, 1u <<< 31)                           // pipe B reg, PW_3 off
    check "lint mmio_power_well_off" (hasLint b "mmio_power_well_off")
    b.W32(0x70188, 0x12340040u)
    check "lint reserved_bits" (hasLint b "reserved_bits")
    b.W32(0x70180, 0x84000804u)                          // PLANE_CTL bit 2 + tiling 2
    check "lint reserved PLANE_CTL" (lintLines b |> List.exists (fun l -> l.Contains "PLANE_CTL A1"))
    b.W32(0x7027C, 0x2000u)
    check "lint reserved PLANE_BUF_CFG" (lintLines b |> List.exists (fun l -> l.Contains "PLANE_BUF_CFG A1"))
    b.W32(0x7019C, 0x300800u)
    check "lint plane_surf_unaligned" (hasLint b "plane_surf_unaligned")
    b.W64(I915_GGTT_BASE + 0x10 * 8, 0x40000000UL ||| 0x10UL ||| 1UL)
    check "lint ggtt_pte_reserved_bits" (hasLint b "ggtt_pte_reserved_bits")
    b.W32(I915_GEN8_DE_PIPE_IIR 0, 0x2u)
    check "lint iir_clear_unset_bits" (hasLint b "iir_clear_unset_bits")
    let c = Harness(lint)
    c.Dma.Map(0x40000000UL, 768 * 4096) |> ignore
    goodPlane c 0x40000000UL
    // a real flip to a second view of the buffer (GGTT 0x000..0x2ff), then a
    // second sync flip in the same frame (re-arming the surface already on
    // screen alone is harmless: see Lint.onSurfArm)
    for p in 0 .. 767 do c.W64(I915_GGTT_BASE + p * 8, (0x40000000UL + uint64 (p * 4096)) ||| 1UL)
    c.W32(0x7019C, 0x000000u)
    c.W32(0x7019C, 0x300000u)                           // second sync flip in the same frame
    check "lint flip_while_pending" (hasLint c "flip_while_pending")
    c.W32(0x70188, 2048u / 64u)                         // stride 2 KiB < 1024*4
    c.W32(0x70190, (799u <<< 16) ||| 1023u)             // 1024x800 > PIPESRC 1024x768
    c.W32(0x7027C, 0u)                                  // drop the DDB allocation
    c.W32(0x7019C, 0x600000u)                           // pages 0x600.. beyond the mapped 0x300..0x5ff
    c.NextVblank()
    check "lint stride_too_small" (hasLint c "stride_too_small")
    check "lint plane_exceeds_pipesrc" (hasLint c "plane_exceeds_pipesrc")
    check "lint scanout_ggtt_unmapped" (hasLint c "scanout_ggtt_unmapped")
    check "lint plane_no_ddb" (hasLint c "plane_no_ddb")
    c.W32(0x70008, 0u)
    check "lint pipe_off_with_plane_on" (hasLint c "pipe_off_with_plane_on")
    // once per (rule, register)
    let n = lintLines c |> List.filter (fun l -> l.Contains "flip_while_pending") |> List.length
    c.W32(0x7019C, 0x300000u)
    checkEq "lint dedup" n (lintLines c |> List.filter (fun l -> l.Contains "flip_while_pending") |> List.length)
    // off by default
    let d = Harness()
    d.W32(0x7019C, 0x300800u)
    checkEq "lint off by default" [] (lintLines d)

let testFrameDump () =
    let dir = "/home/dave/.cache/tmp/claude-1000/s/403727433924/scratchpad/trackB/frames_test"
    if Directory.Exists dir then Directory.Delete(dir, true)
    let h = Harness(fun o -> { o with FrameDumpDir = Some dir; FrameDumpMax = 2 })
    let ram = h.Dma.Map(0x40000000UL, 768 * 4096)
    for y in 0 .. 767 do
        for x in 0 .. 1023 do
            let o = y * 4096 + x * 4
            ram.[o] <- byte x; ram.[o + 1] <- byte y; ram.[o + 2] <- byte (x + y); ram.[o + 3] <- 0xFFuy
    goodPlane h 0x40000000UL
    for _ in 1..3 do
        h.W32(0x7019C, 0x300000u)
        h.NextVblank()
    h.M.Stop()
    FrameDump.flush ()
    let files = Directory.GetFiles(dir, "*.png") |> Array.map Path.GetFileName |> Array.sort
    checkEq "frame files (cap 2 + stop)" [| "frame_0001_A1.png"; "frame_0002_A1.png"; "frame_0003_A1.png" |] files
    // decode the PNG: header + inflate IDAT, check pixels
    let png = File.ReadAllBytes(Path.Combine(dir, "frame_0003_A1.png"))
    checkEq "png sig" [| 0x89uy; 0x50uy; 0x4Euy; 0x47uy |] png.[0..3]
    let be (o: int) = (int png.[o] <<< 24) ||| (int png.[o + 1] <<< 16) ||| (int png.[o + 2] <<< 8) ||| int png.[o + 3]
    checkEq "png w" 1024 (be 16)
    checkEq "png h" 768 (be 20)
    let mutable pos = 8
    let idat = new MemoryStream()
    while pos < png.Length do
        let len = be pos
        let kind = Text.Encoding.ASCII.GetString(png, pos + 4, 4)
        if kind = "IDAT" then idat.Write(png, pos + 8, len)
        pos <- pos + 12 + len
    idat.Position <- 0L
    use z = new IO.Compression.ZLibStream(idat, IO.Compression.CompressionMode.Decompress)
    let raw = new MemoryStream()
    z.CopyTo raw
    let raw = raw.ToArray()
    checkEq "png raw size" (768 * (1 + 1024 * 3)) raw.Length
    let px (x: int) (y: int) = let o = y * (1 + 3072) + 1 + x * 3 in raw.[o], raw.[o + 1], raw.[o + 2]
    checkEq "png pixel (5,7)" (byte 12, 7uy, 5uy) (px 5 7)
    checkEq "png pixel (300,600)" (byte 900, byte 600, byte 300) (px 300 600)

let testStolen () =
    let h = Harness(fun o -> { o with StolenMb = 64; StolenBase = 0x20000000UL })
    let ggc = h.M.RawConfigRead(0x50, 2)
    checkEq "stolen GMS 64M" 2u ((ggc >>> 8) &&& 0xFFu)
    checkEq "stolen GGMS kept" 0xC0u (ggc &&& 0xC0u)
    checkEq "stolen BSM lo" 0x20000001u (h.M.RawConfigRead(0xC0, 4))
    checkEq "stolen BSM hi" 0u (h.M.RawConfigRead(0xC4, 4))
    (h.M :> IPciDeviceModel).ConfigWrite(0xC0, 4, 0x12345678u)
    checkEq "stolen BSM locked" 0x20000001u (h.M.RawConfigRead(0xC0, 4))
    checkEq "stolen reserved" (0x20000000u + 63u * 0x100000u ||| 1u) (h.R32 0x1082C0)
    checkEq "gms 4M" 0xF0 (gmsOfMb 4)
    checkEq "gms 60M" 0xFE (gmsOfMb 60)
    checkEq "gms 1G" 32 (gmsOfMb 1024)
    let d = Harness()
    checkEq "no stolen GMS" 0u ((d.M.RawConfigRead(0x50, 2) >>> 8) &&& 0xFFu)

let testSinks () =
    checkEq "legacy edid unchanged" I915_FAKE_EDID Edid.LegacyEdid
    let blockOk (e: byte[]) = [ 0 .. e.Length / 128 - 1 ] |> List.forall (fun b -> (Array.sumBy int e.[b * 128 .. b * 128 + 127]) % 256 = 0)
    let dtdOf (e: byte[]) =
        let clk = (int e.[54] ||| (int e.[55] <<< 8)) * 10
        let ha = int e.[56] ||| ((int e.[58] >>> 4) <<< 8)
        let va = int e.[59] ||| ((int e.[61] >>> 4) <<< 8)
        clk, ha, va
    for (n, _, _, _) in Edid.panelPresets do
        let k = Edid.panel (Some(n + "@60"))
        check ("edid checksum " + n) (k.Edid.Length = 128 && blockOk k.Edid)
        checkEq ("edid dtd " + n) (k.Timing.ClockKHz / 10 * 10, k.Timing.HActive, k.Timing.VActive) (dtdOf k.Edid)
        check ("refresh " + n) (abs (k.Timing.RefreshHz - 60.0) < 0.1)
    for (n, _) in Edid.monitorPresets do
        for kind in [ "dp"; "hdmi" ] do
            let k = Edid.external (kind + ":" + n)
            check ("edid checksum " + kind + n) (blockOk k.Edid && k.Edid.Length = (if kind = "hdmi" then 256 else 128))
            check ("refresh " + kind + n) (abs (k.Timing.RefreshHz - 60.0) < 0.1)
    // HDMI EDID carries the HDMI VSDB (OUI 00-0C-03)
    let he = (Edid.external "hdmi:1920x1080").Edid
    check "hdmi vsdb" (he.[126] = 1uy && he.[128] = 2uy && Array.exists ((=) 0x0Cuy) he.[132 .. 140])
    let threw (f: unit -> 'a) = try f () |> ignore; false with _ -> true
    check "bad panel rejected" (threw (fun () -> Edid.panel (Some "800x600")))
    check "bad ext kind rejected" (threw (fun () -> Edid.external "vga:1920x1080"))
    // DPCD caps per sink
    let h = Harness(fun o -> { o with EdidMode = Some "3840x2160"; ExtSink = Some "dp:1920x1080" })
    let dpcd (k: DpSink) = (Aux.responseFromG h.Model.State k [| 0x90uy; 0uy; 0uy; 3uy |]).[1..4]
    checkEq "edp 4k dpcd" [| 0x14uy; 0x1Euy; 0xC4uy; 0x81uy |] (dpcd h.Model.State.Edp)
    checkEq "ext dp dpcd" [| 0x12uy; 0x14uy; 0xC4uy; 0x01uy |] (dpcd h.Model.State.Ext.Value)
    checkEq "legacy dpcd" [| 0x12uy; 0x0Auy; 0x84uy; 0x01uy |] (dpcd (Harness()).Model.State.Edp)
    check "aux routes ext" (obj.ReferenceEquals(Aux.sinkFor h.Model.State h.Model.State.ExtAuxCtl, h.Model.State.Ext.Value))
    check "aux A is edp" (obj.ReferenceEquals(Aux.sinkFor h.Model.State 0x64010, h.Model.State.Edp))
    // HPD: SDEISR TC3 live only with an external sink
    checkEq "sdeisr hpd" (1u <<< 26) (h.R32 0xC4000 &&& (1u <<< 26))
    checkEq "sdeisr no sink" 0u ((Harness()).R32 0xC4000 &&& (1u <<< 26))
    // GMBUS: NAK without an HDMI sink
    let gm = Harness(fun o -> { o with ExtSink = Some "dp:1920x1080" })
    gm.W32(0xC5100, 11u)
    gm.W32(0xC5104, (1u <<< 30) ||| (1u <<< 25) ||| (128u <<< 16) ||| (0x50u <<< 1) ||| 1u)
    checkEq "gmbus nak" (1u <<< 10) (gm.R32 0xC5108)
    // GMBUS: EDID from an HDMI sink (index read, offset 0)
    let hd = Harness(fun o -> { o with ExtSink = Some "hdmi:1920x1080" })
    hd.W32(0xC5100, 11u)
    hd.W32(0xC5104, (1u <<< 30) ||| (2u <<< 25) ||| (1u <<< 25) ||| (128u <<< 16) ||| (0x50u <<< 1) ||| 1u)
    check "gmbus hw_rdy" (hd.R32 0xC5108 &&& (1u <<< 11) <> 0u)
    let got = [| for _ in 1..32 do yield! BitConverter.GetBytes(hd.R32 0xC510C) |]
    checkEq "gmbus edid" he.[0..127] got
    check "gmbus wait phase" (hd.R32 0xC5108 &&& (1u <<< 14) <> 0u)
    hd.W32(0xC5104, (1u <<< 30) ||| (4u <<< 25))
    checkEq "gmbus stop idle" 0u (hd.R32 0xC5108)
    // HDMI port: AUX on USBC3 times out
    // dump/seed carries the external sink's link state and the sink config
    let path = "/home/dave/.cache/tmp/claude-1000/s/403727433924/scratchpad/trackB/state_ext_test.json"
    let ext = Harness(fun o -> { o with ExtSink = Some "dp:1920x1080" })
    let x = ext.Model.State.Ext.Value
    Aux.responseFromG ext.Model.State x [| 0x80uy; 0x01uy; 0x00uy; 0uy; 0x14uy |] |> ignore
    // (training itself is exercised by the link tests; mark it done here)
    x.Trained <- true
    ext.M.DumpState path
    let txt = File.ReadAllText path
    check "dump sinks" (txt.Contains "\"ext_sink\": \"dp:1920x1080\"" || txt.Contains "\"ext_sink\":\"dp:1920x1080\"")
    let seeded = Harness(fun o -> { o with ExtSink = Some "dp:1920x1080"; SeedState = Some path })
    checkEq "seed ext link bw" 0x14uy seeded.Model.State.Ext.Value.Dpcd.[0x100]
    check "seed ext trained" seeded.Model.State.Ext.Value.Trained
    // HDMI 2.0 sink state survives dump -> seed (the monitor keeps it)
    let hpath = "/home/dave/.cache/tmp/claude-1000/s/403727433924/scratchpad/trackG1/state_hdmi_test.json"
    let hx = Harness(fun o -> { o with ExtSink = Some "hdmi:3840x2160" })
    hx.Model.State.Ext.Value.Scdc.[0x20] <- 3uy
    hx.Model.State.Ext.Value.Scdc.[0x21] <- 1uy
    hx.M.DumpState hpath
    let hs = Harness(fun o -> { o with ExtSink = Some "hdmi:3840x2160"; SeedState = Some hpath })
    checkEq "seed scdc tmds_config" 3uy hs.Model.State.Ext.Value.Scdc.[0x20]
    checkEq "seed scdc scrambler" 1uy hs.Model.State.Ext.Value.Scdc.[0x21]
    check "seed connected" hs.Model.State.Ext.Value.Connected
    let hu = Harness(fun o -> { o with ExtSink = Some "hdmi:3840x2160"; ExtUnplugged = true })
    hu.M.DumpState hpath
    let hus = Harness(fun o -> { o with ExtSink = Some "hdmi:3840x2160"; SeedState = Some hpath })
    check "seed unplugged" (not hus.Model.State.Ext.Value.Connected)
    checkEq "seed unplugged live low" 0u (hus.R32 0xC4000 &&& (1u <<< 26))
    check "seed no warning" (not (seeded.Logs |> Seq.exists (fun l -> l.Contains "seed-state warning")))
    let wrong = Harness(fun o -> { o with SeedState = Some path })
    check "seed sink mismatch warns" (wrong.Logs |> Seq.exists (fun l -> l.Contains "seed-state warning"))
    hd.W32(0x64514, 0x90000003u)
    hd.W32(0x64510, (1u <<< 31) ||| (4u <<< 20))
    check "hdmi aux timeout" (hd.R32 0x64510 &&& (1u <<< 28) <> 0u)
    // 4K monitor preset: VIC 97 preferred, CTA VDB, HDMI VSDB + HF-VSDB
    for kind in [ "dp"; "hdmi" ] do
        let k = Edid.external (kind + ":3840x2160")
        check ("4k edid blocks " + kind) (k.Edid.Length = 256 && blockOk k.Edid.[0..127] && blockOk k.Edid.[128..255])
        checkEq ("4k dtd " + kind) (594000, 3840, 2160) (dtdOf k.Edid)
        checkEq ("4k totals " + kind) (4400, 2250) (k.Timing.HTotal, k.Timing.VTotal)
        check ("4k vdb " + kind) (k.Edid.[132] = 0x44uy && k.Edid.[133] = 97uy && k.Edid.[134] = 95uy)
    let e4 = (Edid.external "hdmi:3840x2160").Edid
    let ext4 = e4.[128..255]
    let hf = [| for i in 4 .. 120 do if ext4.[i] = 0x67uy && ext4.[i + 1] = 0xD8uy && ext4.[i + 2] = 0x5Duy && ext4.[i + 3] = 0xC4uy then yield i |]
    check "hf-vsdb present" (hf.Length = 1)
    if hf.Length = 1 then
        checkEq "hf-vsdb 600MHz" 120uy ext4.[hf.[0] + 5]
        checkEq "hf-vsdb scdc+lte340" 0x88uy ext4.[hf.[0] + 6]
    check "dp 4k no hf-vsdb" (not (Array.exists ((=) 0xD8uy) (Edid.external "dp:3840x2160").Edid.[132 .. 140]))
    // other presets unchanged in size
    checkEq "1080p hdmi edid unchanged size" 256 (Edid.external "hdmi:1920x1080").Edid.Length
    // SCDC at DDC 0x54: write TMDS_Config, read it back + sink version
    let sc = Harness(fun o -> { o with ExtSink = Some "hdmi:3840x2160" })
    sc.W32(0xC5100, 11u)
    sc.W32(0xC510C, 0x0320u)                                           // offset 0x20, data 0x03
    sc.W32(0xC5104, (1u <<< 30) ||| (1u <<< 25) ||| (4u <<< 25) ||| (2u <<< 16) ||| (0x54u <<< 1))
    checkEq "scdc tmds_config written" 3uy sc.Model.State.Ext.Value.Scdc.[0x20]
    sc.W32(0xC5104, (1u <<< 30) ||| (1u <<< 26) ||| (4u <<< 25) ||| (1u <<< 16) ||| (0x01u <<< 8) ||| (0x54u <<< 1) ||| 1u)
    checkEq "scdc sink version" 1u (sc.R32 0xC510C &&& 0xFFu)
    let nsc = Harness(fun o -> { o with ExtSink = Some "hdmi:1920x1080" })
    nsc.W32(0xC5100, 11u)
    nsc.W32(0xC5104, (1u <<< 30) ||| (1u <<< 26) ||| (4u <<< 25) ||| (1u <<< 16) ||| (0x01u <<< 8) ||| (0x54u <<< 1) ||| 1u)
    checkEq "no scdc on hdmi 1.4 sink: nak" (1u <<< 10) (nsc.R32 0xC5108 &&& (1u <<< 10))
    // control channel: unplug drops live status and latches a long pulse once enabled
    let hp = Harness(fun o -> { o with ExtSink = Some "dp:1920x1080" })
    hp.W32(0xC4034, 0x8u <<< 8)                                         // TC3 hotplug detection enable
    hp.W32(0xC4004, ~~~(1u <<< 26))                                     // unmask TC3
    check "ctl unplug ok" ((hp.Model.Control("unplug")).StartsWith("ok"))
    checkEq "live low" 0u (hp.R32 0xC4000 &&& (1u <<< 26))
    hp.AdvanceTo(hp.Now + 5_000_000L)
    checkEq "long pulse latched" (1u <<< 26) (hp.R32 0xC4008 &&& (1u <<< 26))
    checkEq "long status" 2u ((hp.R32 0xC4034 >>> 8) &&& 3u)
    check "ctl plug ok" ((hp.Model.Control("plug dp:2560x1440")).StartsWith("ok"))
    hp.AdvanceTo(hp.Now + 5_000_000L)
    checkEq "live high" (1u <<< 26) (hp.R32 0xC4000 &&& (1u <<< 26))
    checkEq "plugged new monitor" "2560x1440" hp.Model.State.Ext.Value.Spec.Name
    check "ctl kind change rejected" ((hp.Model.Control("plug hdmi:1920x1080")).StartsWith("error"))
    check "ctl unknown rejected" ((hp.Model.Control("frobnicate")).StartsWith("error"))

let testHdcp () =
    // ---- DP: i915 intel_hdcp_auth over AUX, then Ri across 128-frame boundaries
    let h = Harness(fun o -> { o with ExtSink = Some "dp:1920x1080" })
    let st = h.Model.State
    let ctl = st.ExtAuxCtl
    let aux (extra: uint32) (tx: byte[]) =
        let padded = Array.append tx (Array.zeroCreate (20 - tx.Length))
        for i in 0..4 do
            h.W32(ctl + 4 + i * 4, (uint32 padded.[i*4] <<< 24) ||| (uint32 padded.[i*4+1] <<< 16) ||| (uint32 padded.[i*4+2] <<< 8) ||| uint32 padded.[i*4+3])
        h.W32(ctl, (1u <<< 31) ||| extra ||| (uint32 tx.Length <<< 20))
        let n = int ((h.R32 ctl >>> 20) &&& 0x1Fu)
        let raw = [| for i in 0..4 do
                       let v = h.R32(ctl + 4 + i * 4)
                       yield! [| byte (v >>> 24); byte (v >>> 16); byte (v >>> 8); byte v |] |]
        raw.[1 .. n - 1]
    let dpcdW (a: int) (data: byte[]) extra =
        aux extra (Array.append [| byte (0x80 ||| (a >>> 16)); byte (a >>> 8); byte a; byte (data.Length - 1) |] data) |> ignore
    let dpcdR (a: int) (n: int) = aux 0u [| byte (0x90 ||| (a >>> 16)); byte (a >>> 8); byte a; byte (n - 1) |]
    let le (b: byte[]) = Array.foldBack (fun x acc -> (acc <<< 8) ||| uint64 x) b 0UL
    h.EnablePipeA()
    h.W32(I915_TRANS_DDI_FUNC_CTL 0, (1u <<< 31) ||| (st.ExtDdiSelect <<< 27))
    checkEq "hdcp keys not loaded" 0u (h.R32 Hdcp.KEY_STATUS &&& 3u)
    checkEq "dp bcaps capable" [| 1uy |] (dpcdR 0x68028 1)
    let auth () =
        h.W32(0x66404, 0x1234u); h.W32(0x66404, 0x5678u)
        h.W32(0x66400, 1u)
        check "an ready" (h.R32 0x6641C &&& (1u <<< 17) <> 0u)
        let an = uint64 (h.R32 0x66408) ||| (uint64 (h.R32 0x6640C) <<< 32)
        dpcdW 0x6800C (Array.init 8 (fun i -> byte (an >>> (8 * i)))) 0u
        dpcdW 0x68007 (Array.zeroCreate 5) (1u <<< 15)                 // AKSV_SELECT
        let bksv = dpcdR 0x68000 5
        check "bksv valid" (HdcpCipher.ksvValid (le bksv))
        h.W32(0x66410, uint32 (le bksv)); h.W32(0x66414, uint32 (le bksv >>> 32))
        h.W32(0x66400, 3u)
        h.AdvanceTo(h.Now + 110_000_000L)
    h.W32(Hdcp.KEY_CONF, 1u <<< 8)
    checkEq "hdcp keys loaded" 3u (h.R32 Hdcp.KEY_STATUS &&& 3u)
    h.W32(Hdcp.KEY_CONF, 1u <<< 31)
    auth ()
    check "r0 ready" (h.R32 0x6641C &&& (1u <<< 18) <> 0u)
    check "sink r0' ready" ((dpcdR 0x68029 1).[0] &&& 2uy <> 0uy)
    let r0 = dpcdR 0x68005 2
    h.W32(0x66418, uint32 r0.[0] ||| (uint32 r0.[1] <<< 8))
    check "ri match" (h.R32 0x6641C &&& (1u <<< 19) <> 0u)
    check "not yet encrypting" (h.R32 0x6641C &&& (1u <<< 20) = 0u)
    h.NextVblank() |> ignore
    h.NextVblank() |> ignore
    check "encrypting + auth" (h.R32 0x6641C &&& (3u <<< 20) = (3u <<< 20))
    checkEq "no link failure" 0uy ((dpcdR 0x68029 1).[0] &&& 4uy)
    // 300 frames later Ri has rolled (frames 128, 256) on both sides alike
    h.AdvanceTo(h.Now + 300L * 16_700_000L)
    let ri = dpcdR 0x68005 2
    check "ri rolled" (ri <> r0)
    h.W32(0x66418, uint32 ri.[0] ||| (uint32 ri.[1] <<< 8))
    check "ri' matches source ri" (h.R32 0x6641C &&& (1u <<< 19) <> 0u)
    h.W32(0x66418, uint32 r0.[0] ||| (uint32 r0.[1] <<< 8))
    check "stale r0 mismatches" (h.R32 0x6641C &&& (1u <<< 19) = 0u)
    h.W32(0x66400, 0u)
    checkEq "disable clears status" 0u (h.R32 0x6641C)
    // Keys cleared and Aksv never sent: the sink sees an all-zero Aksv
    h.W32(Hdcp.KEY_CONF, 1u <<< 30)
    h.W32(Hdcp.KEY_CONF, 1u <<< 8)
    auth ()
    checkEq "no r0' for zero aksv" 0uy ((dpcdR 0x68029 1).[0] &&& 2uy)
    // Unplug: the monitor forgets its session
    h.W32(Hdcp.KEY_CONF, 1u <<< 31)
    auth ()
    check "r0' again" ((dpcdR 0x68029 1).[0] &&& 2uy <> 0uy)
    Hpd.unplug st st.Ext.Value
    st.Ext.Value.Connected <- true
    checkEq "unplug resets sink" 0uy ((dpcdR 0x68029 1).[0] &&& 2uy)

    // ---- HDMI over GMBUS (slave 0x3A), Aksv via GMBUS0 AKSV_SELECT
    let h = Harness(fun o -> { o with ExtSink = Some "hdmi:1920x1080" })
    let st = h.Model.State
    let pin = uint32 st.ExtGmbusPin
    let gwrite (index: int option) (data: byte[]) (aksv: bool) =
        h.W32(Gmbus.GMBUS0, pin ||| (if aksv then 1u <<< 11 else 0u))
        let dw (o: int) = Array.init 4 (fun i -> if o + i < data.Length then uint32 data.[o + i] <<< (8 * i) else 0u) |> Array.fold (|||) 0u
        h.W32(Gmbus.GMBUS3, dw 0)
        let idx = match index with Some i -> (2u <<< 25) ||| (uint32 i <<< 8) | None -> 0u
        h.W32(Gmbus.GMBUS1, (1u <<< 30) ||| idx ||| (uint32 data.Length <<< 16) ||| (0x3Au <<< 1))
        let mutable o = 4
        while o < data.Length do
            h.W32(Gmbus.GMBUS3, dw o)
            o <- o + 4
        h.W32(Gmbus.GMBUS1, (1u <<< 30) ||| (4u <<< 25))
    let gread (index: int) (n: int) =
        h.W32(Gmbus.GMBUS0, pin)
        h.W32(Gmbus.GMBUS1, (1u <<< 30) ||| (2u <<< 25) ||| (uint32 index <<< 8) ||| (uint32 n <<< 16) ||| (0x3Au <<< 1) ||| 1u)
        let out = [| for _ in 0 .. (n + 3) / 4 - 1 do
                       let v = h.R32 Gmbus.GMBUS3
                       yield! [| byte v; byte (v >>> 8); byte (v >>> 16); byte (v >>> 24) |] |]
        h.W32(Gmbus.GMBUS1, (1u <<< 30) ||| (4u <<< 25))
        out.[0 .. n - 1]
    h.EnablePipeA()
    h.W32(I915_TRANS_DDI_FUNC_CTL 0, (1u <<< 31) ||| (st.ExtDdiSelect <<< 27) ||| (1u <<< 9))   // + HDCP signalling
    h.W32(Hdcp.KEY_CONF, 1u <<< 8); h.W32(Hdcp.KEY_CONF, 1u <<< 31)
    h.W32(0x66404, 7u); h.W32(0x66400, 1u)
    let an = uint64 (h.R32 0x66408) ||| (uint64 (h.R32 0x6640C) <<< 32)
    gwrite None (Array.append [| 0x18uy |] (Array.init 8 (fun i -> byte (an >>> (8 * i))))) false
    gwrite (Some 0x10) (Array.zeroCreate 5) true
    checkEq "hdmi sink got aksv" (Array.init 5 (fun i -> byte (HdcpCipher.SourceAksv >>> (8 * i)))) (gread 0x10 5)
    let bksv = le (gread 0x00 5)
    checkEq "hdmi bksv" HdcpCipher.SinkBksv bksv
    check "hdmi bcaps" (gread 0x40 1 = [| 0x80uy |])
    h.W32(0x66410, uint32 bksv); h.W32(0x66414, uint32 (bksv >>> 32))
    h.W32(0x66400, 3u)
    h.AdvanceTo(h.Now + 110_000_000L)
    let r0 = gread 0x08 2
    h.W32(0x66418, uint32 r0.[0] ||| (uint32 r0.[1] <<< 8))
    check "hdmi r0 match" (h.R32 0x6641C &&& (1u <<< 19) <> 0u)
    h.AdvanceTo(h.Now + 200L * 16_700_000L)
    check "hdmi encrypting" (h.R32 0x6641C &&& (1u <<< 20) <> 0u)
    let ri = gread 0x08 2
    h.W32(0x66418, uint32 ri.[0] ||| (uint32 ri.[1] <<< 8))
    check "hdmi ri' match after 128" (ri <> r0 && h.R32 0x6641C &&& (1u <<< 19) <> 0u)
    // Without HDCP signalling the sink never sees ENC_EN: its Ri' stays R0
    h.W32(I915_TRANS_DDI_FUNC_CTL 0, (1u <<< 31) ||| (st.ExtDdiSelect <<< 27))
    check "hdmi no signalling -> R0" (gread 0x08 2 = r0)
    for (name, ok) in HdcpCipher.selfTest () do check ("cipher " + name) ok

let testAudio () =
    // EDIDs carry basic audio + ADB/SAB (i915 drm_detect_monitor_audio)
    for spec in [ "hdmi:1920x1080"; "hdmi:3840x2160"; "dp:3840x2160" ] do
        let e = (Edid.external spec).Edid
        check ("basic audio " + spec) (e.Length = 256 && e.[131] &&& 0x40uy <> 0uy)
        let ext = e.[128..255]
        let mutable i = 4
        let mutable adb = false
        while i < int ext.[2] do
            if ext.[i] >>> 5 = 1uy && ext.[i + 1] = 0x09uy then adb <- true
            i <- i + 1 + int (ext.[i] &&& 0x1Fuy)
        check ("audio data block " + spec) adb
    // Codec view: presence follows AUDIO_OUTPUT_ENABLE, ELD from the buffer
    let h = Harness(fun o -> { o with ExtSink = Some "hdmi:1920x1080" })
    let st = h.Model.State
    h.W32(I915_TRANS_DDI_FUNC_CTL 1, (1u <<< 31) ||| (st.ExtDdiSelect <<< 27))
    let f0, _ = h.Model.AudioPin 1
    checkEq "audio pin idle" (0u, st.ExtDdiSelect - 1u) (f0 &&& 0xFFu, f0 >>> 16)
    h.W32(0x651B4, 0u)                                       // reset ELD address
    for i in 0 .. 3 do h.W32(0x65150, 0x01020304u + uint32 i)
    h.W32(Audio.PIN_ELD_CP_VLD, (5u <<< 4))                   // trans B: output enable + ELD valid
    let f1, eld = h.Model.AudioPin 1
    checkEq "audio pin live" 7u (f1 &&& 0xFFu)
    checkEq "audio eld dwords" 4u ((f1 >>> 8) &&& 0xFFu)
    checkEq "audio eld bytes" [| 4uy; 3uy; 2uy; 1uy |] eld.[0..3]
    let f2, _ = h.Model.AudioPin 0
    checkEq "audio pin A unrouted" 0xFFu (f2 >>> 16)

let testDsc () =
    let h = Harness(fun o -> { o with ExtSink = Some "dp:3840x2160"; HwLint = true })
    let st = h.Model.State
    let k = st.Ext.Value
    let rd a = (Aux.responseFromG st k [| byte (0x90 ||| (a >>> 16)); byte (a >>> 8); byte a; 0uy |]).[1]
    let wr a (v: byte) = Aux.responseFromG st k [| byte (0x80 ||| (a >>> 16)); byte (a >>> 8); byte a; 0uy; v |] |> ignore
    checkEq "no dsc by default" 0uy (rd 0x060)
    Link.applyKnobs k "dsc=1"
    checkEq "dsc supported" 1uy (rd 0x060)
    checkEq "dsc dpcd 1.4" 0x14uy (rd 0x000)
    checkEq "fec capable" 1uy (rd 0x090)
    h.EnablePipeA()
    h.W32(I915_TRANS_DDI_FUNC_CTL 0, (1u <<< 31) ||| (st.ExtDdiSelect <<< 27))
    h.W32(0x64000 + 0x100 * st.ExtPortIdx, 1u <<< 31)
    wr 0x120 1uy                                        // FEC_READY
    h.W32(0x60540, (1u <<< 31) ||| (3u <<< 8))          // TP idle... then FEC on
    checkEq "fec not live" 0u (h.R32 0x60544 &&& (1u <<< 28))
    h.W32(0x60540, (1u <<< 31) ||| (1u <<< 30) ||| (3u <<< 8))
    check "fec live" (h.R32 0x60544 &&& (1u <<< 28) <> 0u)
    checkEq "fec decode en detected" 1uy (rd 0x280 &&& 1uy)
    wr 0x280 1uy
    checkEq "fec status w1c" 0uy (rd 0x280)
    // compressed stream without the sink told: no picture -> HWLINT
    h.W32(Dsc.dssCtl2 0, 1u <<< 31)
    h.W32(0x60200, 1u <<< 24)
    for _ in 1 .. 4 do h.NextVblank() |> ignore
    check "dsc mismatch lint" (h.Logs |> Seq.exists (fun l -> l.Contains "dp_dsc_config"))
    wr 0x160 1uy
    for _ in 1 .. 2 do h.NextVblank() |> ignore
    check "dsc picture" (h.Logs |> Seq.exists (fun l -> l.Contains "dp sink: picture dsc=True fec=True"))

/// A DSC eDP panel (--edp-knobs dsc=1): eDP 1.4, DSC caps, no FEC; judged
/// on the transcoder that selects DDI A.
let testDscEdp () =
    let h = Harness(fun o -> { o with EdpKnobs = Some "dsc=1"; HwLint = true })
    let st = h.Model.State
    let e = st.Edp
    let rd a = (Aux.responseFromG st e [| byte (0x90 ||| (a >>> 16)); byte (a >>> 8); byte a; 0uy |]).[1]
    let wr a (v: byte) = Aux.responseFromG st e [| byte (0x80 ||| (a >>> 16)); byte (a >>> 8); byte a; 0uy; v |] |> ignore
    checkEq "edp dsc rev 1.4" 0x03uy (rd 0x700)
    checkEq "edp dsc supported" 1uy (rd 0x060)
    checkEq "edp no fec" 0uy (rd 0x090)
    let plain = Harness(fun o -> o)
    checkEq "plain edp rev 1.1" 0x01uy ((Aux.responseFromG plain.Model.State plain.Model.State.Edp [| 0x90uy; 0x07uy; 0x00uy; 0uy |]).[1])
    h.EnablePipeA()
    h.W32(I915_TRANS_DDI_FUNC_CTL 0, (1u <<< 31) ||| (1u <<< 27))     // transcoder A -> DDI A (TGL+: no TRANSCODER_EDP)
    h.W32(0x64000, 1u <<< 31)
    h.W32(Dsc.dssCtl2 0, 1u <<< 31)
    h.W32(0x60200, 1u <<< 24)                                         // PPS SDP on transcoder A
    for _ in 1 .. 4 do h.NextVblank() |> ignore
    check "edp dsc mismatch lint" (h.Logs |> Seq.exists (fun l -> l.Contains "DSC edp panel shows no picture"))
    wr 0x160 1uy
    for _ in 1 .. 2 do h.NextVblank() |> ignore
    check "edp dsc picture" (h.Logs |> Seq.exists (fun l -> l.Contains "edp panel: picture dsc=True"))

/// DP monitor with speakers (MODE-audio): base + CTA extension with basic
/// audio, ADB and SADB; no HDMI VSDB.  Works for MST dock ports too.
let testDpAudioEdid () =
    let s = Edid.external "dp:2560x1440-audio"
    checkEq "dp audio name" "2560x1440-audio" s.Name
    checkEq "dp audio edid len" 256 s.Edid.Length
    checkEq "dp audio ext count" 1uy s.Edid.[126]
    checkEq "dp audio base csum" 0 (Array.sumBy int s.Edid.[0..127] % 256)
    checkEq "dp audio ext csum" 0 (Array.sumBy int s.Edid.[128..255] % 256)
    checkEq "dp audio cta tag" 0x02uy s.Edid.[128]
    check "dp audio basic audio" (s.Edid.[131] &&& 0x40uy <> 0uy)
    checkEq "dp audio adb" Edid.audioBlocks s.Edid.[132 .. 132 + Edid.audioBlocks.Length - 1]
    check "dp audio no hdmi vsdb" (not (s.Edid.[132 .. 160] |> Array.windowed 3 |> Array.exists (fun w -> w = [| 0x03uy; 0x0Cuy; 0x00uy |])))
    checkEq "dp audio digital DP input" 0xA5uy s.Edid.[20]
    checkEq "dp no audio stays 128" 128 (Edid.external "dp:2560x1440").Edid.Length
    let m = Edid.external "mst:2560x1440-audio+1920x1080"
    checkEq "mst audio port spec" "2560x1440-audio+1920x1080" m.Name
    check "bad suffix rejected" (try Edid.external "dp:2560x1440-speakers" |> ignore; false with _ -> true)

/// MST dock state survives dump -> seed (a laptop booting with the dock on).
let testMstSeed () =
    let path = "/home/dave/.cache/tmp/claude-1000/s/403727433924/scratchpad/trackG1/state_mst_test.json"
    let sink = "mst:2560x1440+1920x1080+1280x720"
    let h = Harness(fun o -> { o with ExtSink = Some sink })
    let g = h.Model.State
    let k = g.Ext.Value
    let b = Mst.branchOf k
    Mst.setPort g k 2 None |> ignore                                   // monitor 2 pulled
    k.Dpcd.[0x111] <- 0x07uy                                           // MST_EN | UP_REQ_EN | UPSTREAM_IS_SRC
    b.Allocs.[1] <- (1, 1000)
    for i in 1 .. 22 do b.Slots.[i] <- 1uy
    b.TableStatus <- 3uy
    b.Streams.Add 1
    b.Ports.[0].Dpcd.[0x600] <- 1uy                                    // SET_POWER D0 via REMOTE_DPCD_WRITE
    h.M.DumpState path
    let txt = File.ReadAllText path
    check "mst dump has dock" (txt.Contains "\"mst\"")
    let s = Harness(fun o -> { o with ExtSink = Some sink; SeedState = Some path })
    let sk = s.Model.State.Ext.Value
    let sb = Mst.branchOf sk
    check "mst seed port 1 monitor" (sb.Ports.[0].Connected && sb.Ports.[0].Spec.Value.Name = "2560x1440")
    check "mst seed port 2 pulled" (not sb.Ports.[1].Connected)
    check "mst seed port 2 last" (sb.Ports.[1].Last |> Option.exists (fun l -> l.Name = "1920x1080"))
    check "mst seed port 3" sb.Ports.[2].Connected
    checkEq "mst seed mstm_ctrl" 0x07uy sk.Dpcd.[0x111]
    checkEq "mst seed alloc" (1, 1000) sb.Allocs.[1]
    checkEq "mst seed slots" 22 (sb.Slots |> Array.filter ((=) 1uy) |> Array.length)
    checkEq "mst seed table status" 3uy sb.TableStatus
    checkEq "mst seed streams" [ 1 ] (List.ofSeq sb.Streams)
    checkEq "mst seed remote dpcd" 1uy sb.Ports.[0].Dpcd.[0x600]
    let rd (a: int) = (Aux.responseFromG s.Model.State sk [| 0x90uy ||| byte (a >>> 16); byte (a >>> 8); byte a; 0uy |]).[1]
    checkEq "mst seed sink count" 2uy (rd 0x200 &&& 0x3Fuy)
    checkEq "mst seed payload status" 3uy (rd 0x2C0)
    check "mst seed logged" (s.Logs |> Seq.exists (fun l -> l.Contains "i915 mst: seeded: 2 monitor(s), 1 payload(s), 1 stream(s)"))
    check "mst seed no warning" (not (s.Logs |> Seq.exists (fun l -> l.Contains "seed-state warning")))
    let sst = Harness(fun o -> { o with ExtSink = Some "dp:1920x1080"; SeedState = Some path })
    check "mst seed onto sst warns" (sst.Logs |> Seq.exists (fun l -> l.Contains "seed-state warning"))

let testMst () =
    let h = Harness(fun o -> { o with ExtSink = Some "mst:2560x1440+1920x1080+-"; HwLint = true })
    let st = h.Model.State
    let k = st.Ext.Value
    let rd a n =
        let r = Aux.responseFromG st k [| byte (0x90 ||| (a >>> 16)); byte (a >>> 8); byte a; byte (n - 1) |]
        r.[1..]
    let wr a (v: byte[]) =
        Aux.responseFromG st k (Array.append [| byte (0x80 ||| (a >>> 16)); byte (a >>> 8); byte a; byte (v.Length - 1) |] v) |> ignore
    checkEq "mstm cap" 1uy (rd 0x021 1).[0]
    checkEq "sink count" 2uy (rd 0x200 1).[0]
    checkEq "branch dfp" 1uy (rd 0x005 1).[0]
    wr 0x111 [| 7uy |]
    // one request: chunks written 16 bytes at a time from 0x1000; the reply
    // read back chunk by chunk (DOWN_REP_MSG_RDY, ack, next chunk).
    let send (body: byte[]) =
        for c in Mst.chunks false false 0 body do
            for o in 0 .. 16 .. c.Length - 1 do wr (0x1000 + o) c.[o .. min (c.Length - 1) (o + 15)]
        let msg = ResizeArray<byte>()
        let mutable fin = false
        let mutable guard = 0
        while not fin && guard < 20 do
            guard <- guard + 1
            check "down rep ready" ((rd 0x2003 1).[0] &&& 0x10uy <> 0uy)
            let hdr = rd 0x1400 16
            let len = int hdr.[1] &&& 0x3F
            check "rep hdr crc" (Mst.crc4 hdr 5 = (hdr.[2] &&& 0xFuy))
            let all = Array.concat [ yield hdr; for o in 16 .. 16 .. 3 + len - 1 -> rd (0x1400 + o) (min 16 (3 + len - o)) ]
            check "rep body crc" (Mst.crc8 all 3 (len - 1) = all.[3 + len - 1])
            msg.AddRange(all.[3 .. 3 + len - 2])
            fin <- hdr.[2] &&& 0x40uy <> 0uy
            wr 0x2003 [| 0x10uy |]
        msg.ToArray()
    let la = send [| 0x01uy |]
    checkEq "link address ack" 0x01uy la.[0]
    checkEq "link address ports" 4uy la.[17]
    checkEq "port1 sst sink" 0x31uy la.[20]
    checkEq "port3 empty" 0x03uy la.[20 + 20 + 20]
    let ep = send [| 0x10uy; 0x10uy |]
    checkEq "enum path full pbn" 2560 ((int ep.[2] <<< 8) ||| int ep.[3])
    let edid = send [| 0x22uy; 0x11uy; 0x50uy; 1uy; 0uy; 0uy; 0x50uy; 128uy |]
    checkEq "remote i2c len" 128uy edid.[2]
    check "port1 edid" (edid.[3 .. 130] = (Edid.external "dp:2560x1440").Edid.[0 .. 127])
    let nk = send [| 0x22uy; 0x31uy; 0x50uy; 1uy; 0uy; 0uy; 0x50uy; 128uy |]
    check "empty port nak" (nk.[0] = 0xA2uy)
    let ap = send [| 0x11uy; 0x10uy; 1uy; 0x03uy; 0xE8uy |]
    checkEq "allocate ack pbn" 1000 ((int ap.[3] <<< 8) ||| int ap.[4])
    wr 0x2C0 [| 1uy |]
    wr 0x1C0 [| 1uy; 1uy; 26uy |]
    checkEq "payload table updated" 1uy (rd 0x2C0 1).[0]
    checkEq "slot 1 vcpi" 1uy (rd 0x2C1 1).[0]
    checkEq "slot 27 free" 0uy (rd 0x2DB 1).[0]
    // ACT: VC_PAYLOAD_ALLOC on an MST transcoder of the port, DP_TP_CTL MST
    k.Trained <- true
    h.W32(0x60540, (1u <<< 31) ||| (1u <<< 27) ||| (3u <<< 8))
    h.W32(I915_TRANS_DDI_FUNC_CTL 0, (1u <<< 31) ||| (st.ExtDdiSelect <<< 27) ||| (3u <<< 24))
    h.W32(0x60544, 1u <<< 24)
    checkEq "act not sent yet" 0u (h.R32 0x60544 &&& (1u <<< 24))
    h.W32(I915_TRANS_DDI_FUNC_CTL 0, (1u <<< 31) ||| (st.ExtDdiSelect <<< 27) ||| (3u <<< 24) ||| (1u <<< 8))
    check "act sent" (h.R32 0x60544 &&& (1u <<< 24) <> 0u)
    checkEq "act handled" 3uy (rd 0x2C0 1).[0]
    // downstream unplug: CONNECTION_STATUS_NOTIFY up request
    Mst.setPort st k 2 None |> ignore
    check "up req ready" ((rd 0x2003 1).[0] &&& 0x20uy <> 0uy)
    let up = Array.append (rd 0x1600 16) (rd 0x1610 8)
    checkEq "csn type" 0x02uy up.[3]
    checkEq "csn port" 0x20uy up.[4]
    checkEq "csn unplugged" 0uy up.[21]
    checkEq "sink count after unplug" 1uy (rd 0x200 1).[0]

/// A hub daisy-chained behind dock port 2: LCT 2 requests reach it, replies
/// carry its RAD, allocations land on every link of the path.
let testMstNested () =
    let h = Harness(fun o -> { o with ExtSink = Some "mst:2560x1440+[1920x1080+1280x720]"; HwLint = true })
    let st = h.Model.State
    let k = st.Ext.Value
    let rd a n =
        let r = Aux.responseFromG st k [| byte (0x90 ||| (a >>> 16)); byte (a >>> 8); byte a; byte (n - 1) |]
        r.[1..]
    let wr a (v: byte[]) =
        Aux.responseFromG st k (Array.append [| byte (0x80 ||| (a >>> 16)); byte (a >>> 8); byte a; byte (v.Length - 1) |] v) |> ignore
    wr 0x111 [| 7uy |]
    let send (path: int list) (body: byte[]) =
        for c in Mst.chunksAt path false (body.[0] = 0x11uy) 0 body do
            for o in 0 .. 16 .. c.Length - 1 do wr (0x1000 + o) c.[o .. min (c.Length - 1) (o + 15)]
        let msg = ResizeArray<byte>()
        let mutable fin = false
        let mutable guard = 0
        while not fin && guard < 20 do
            guard <- guard + 1
            check "nested down rep ready" ((rd 0x2003 1).[0] &&& 0x10uy <> 0uy)
            let hdr = rd 0x1400 16
            let lct = int hdr.[0] >>> 4
            checkEq "nested rep lct" (List.length path + 1) lct
            let hl = 3 + lct / 2
            if lct > 1 then checkEq "nested rep rad" (Mst.radBytes path) hdr.[1 .. hl - 3]
            let len = int hdr.[hl - 2] &&& 0x3F
            check "nested rep hdr crc" (Mst.crc4 hdr (hl * 2 - 1) = (hdr.[hl - 1] &&& 0xFuy))
            let all = Array.concat [ yield hdr; for o in 16 .. 16 .. hl + len - 1 -> rd (0x1400 + o) (min 16 (hl + len - o)) ]
            check "nested rep body crc" (Mst.crc8 all hl (len - 1) = all.[hl + len - 1])
            msg.AddRange(all.[hl .. hl + len - 2])
            fin <- hdr.[hl - 1] &&& 0x40uy <> 0uy
            wr 0x2003 [| 0x10uy |]
        msg.ToArray()
    let la = send [] [| 0x01uy |]
    checkEq "dock port2 is a branch" 0x22uy la.[40]
    checkEq "dock port2 mcs+ddps" 0xC0uy la.[41]
    let hubGuid = la.[43 .. 58]
    check "hub guid distinct" (hubGuid <> Mst.Guid && hubGuid |> Array.exists (fun b -> b <> 0uy))
    let hla = send [ 2 ] [| 0x01uy |]
    checkEq "hub link address ack" 0x01uy hla.[0]
    check "hub link address guid" (hla.[1 .. 16] = hubGuid)
    checkEq "hub ports" 3uy hla.[17]
    checkEq "hub input from branch" 0xA0uy hla.[18]
    checkEq "hub port1 sst" 0x31uy hla.[20]
    checkEq "hub port2 sst" 0x32uy hla.[40]
    let edid = send [ 2 ] [| 0x22uy; 0x21uy; 0x50uy; 1uy; 0uy; 0uy; 0x50uy; 128uy |]
    check "hub port2 edid" (edid.[3 .. 130] = (Edid.external "dp:1280x720").Edid.[0 .. 127])
    check "no hub on dock port1" ((send [ 1 ] [| 0x01uy |]).[0] = 0x81uy)
    let ep = send [ 2 ] [| 0x10uy; 0x10uy |]
    checkEq "hub enum full" 2560 ((int ep.[2] <<< 8) ||| int ep.[3])
    // allocate 1000 PBN to hub port 1: the dock allocates it toward port 2
    let ap = send [ 2 ] [| 0x11uy; 0x10uy; 1uy; 0x03uy; 0xE8uy |]
    checkEq "hub allocate ack" 1000 ((int ap.[3] <<< 8) ||| int ap.[4])
    let root = Mst.branchOf k
    checkEq "dock alloc toward hub" (2, 1000) root.Allocs.[1]
    checkEq "hub alloc" (1, 1000) root.Ports.[1].Child.Value.Allocs.[1]
    // the dock's port-1 monitor and the hub share the upstream link
    let ap2 = send [] [| 0x11uy; 0x10uy; 2uy; 0x06uy; 0x40uy |]          // 1600 PBN: 2560 - 1000 left
    check "upstream link full nak" (ap2.[0] = 0x91uy)
    let ep2 = send [ 2 ] [| 0x10uy; 0x20uy |]
    checkEq "hub enum avail" 1560 ((int ep2.[4] <<< 8) ||| int ep2.[5])
    // monitor pulled from hub port 2: CSN carries the hub's GUID
    let _ = Mst.plugAt st k [ 2; 2 ] Mst.Nothing
    check "hub csn ready" ((rd 0x2003 1).[0] &&& 0x20uy <> 0uy)
    let up = Array.append (rd 0x1600 16) (rd 0x1610 8)
    checkEq "hub csn port" 0x20uy up.[4]
    check "hub csn guid" (up.[5 .. 20] = hubGuid)
    wr 0x2003 [| 0x20uy |]
    // the hub pulled out of the dock, then put back
    let _ = Mst.plugAt st k [ 2 ] Mst.Nothing
    let up2 = Array.append (rd 0x1600 16) (rd 0x1610 8)
    checkEq "dock csn hub gone" 0uy up2.[21]
    wr 0x2003 [| 0x20uy |]
    let _ = Mst.plugAt st k [ 2 ] (Mst.Hub "1920x1080+1280x720")
    let up3 = Array.append (rd 0x1600 16) (rd 0x1610 8)
    checkEq "dock csn hub back" 0x32uy up3.[21]
    check "hub back empty allocs" (root.Ports.[1].Child.Value.Allocs.Count = 0)
    // dump/seed keeps the tree
    let path = "/home/dave/.cache/tmp/claude-1000/s/403727433924/scratchpad/trackG1/state_mstn_test.json"
    root.Ports.[1].Child.Value.Allocs.[1] <- (1, 1000)
    h.M.DumpState path
    let s2 = Harness(fun o -> { o with ExtSink = Some "mst:2560x1440+[1920x1080+1280x720]"; SeedState = Some path })
    let r2 = Mst.branchOf s2.Model.State.Ext.Value
    checkEq "seed hub alloc" (1, 1000) r2.Ports.[1].Child.Value.Allocs.[1]
    check "seed hub logged" (s2.Logs |> Seq.exists (fun l -> l.Contains "(1 hub(s))"))
    // spec errors
    check "spec unbalanced" (try Edid.external "mst:1920x1080+[1920x1080" |> ignore; false with _ -> true)

/// DSC through a dock (sink knob dsc=1): DP 1.4 monitors with DSC + FEC
/// behind it (REMOTE_DPCD_READ), the dock passes DSC through; a compressed
/// MST stream the monitor was not told about shows nothing.
let testMstDsc () =
    let h = Harness(fun o -> { o with ExtSink = Some "mst:3840x2160+3840x2160"; SinkKnobs = Some "dsc=1"; HwLint = true })
    let st = h.Model.State
    let k = st.Ext.Value
    let rd a n =
        let r = Aux.responseFromG st k [| byte (0x90 ||| (a >>> 16)); byte (a >>> 8); byte a; byte (n - 1) |]
        r.[1..]
    let wr a (v: byte[]) =
        Aux.responseFromG st k (Array.append [| byte (0x80 ||| (a >>> 16)); byte (a >>> 8); byte a; byte (v.Length - 1) |] v) |> ignore
    checkEq "dock dsc passthrough" 3uy (rd 0x060 1).[0]
    checkEq "dock fec" 1uy (rd 0x090 1).[0]
    wr 0x111 [| 7uy |]
    let send (body: byte[]) =
        for c in Mst.chunks false false 0 body do
            for o in 0 .. 16 .. c.Length - 1 do wr (0x1000 + o) c.[o .. min (c.Length - 1) (o + 15)]
        let msg = ResizeArray<byte>()
        let mutable fin = false
        let mutable guard = 0
        while not fin && guard < 20 do
            guard <- guard + 1
            let hdr = rd 0x1400 16
            let len = int hdr.[1] &&& 0x3F
            let all = Array.concat [ yield hdr; for o in 16 .. 16 .. 3 + len - 1 -> rd (0x1400 + o) (min 16 (3 + len - o)) ]
            msg.AddRange(all.[3 .. 3 + len - 2])
            fin <- hdr.[2] &&& 0x40uy <> 0uy
            wr 0x2003 [| 0x10uy |]
        msg.ToArray()
    let rev = send [| 0x20uy; 0x10uy; 0x00uy; 0x00uy; 1uy |]
    checkEq "monitor dpcd 1.4" 0x14uy rev.[3]
    let caps = send [| 0x20uy; 0x10uy; 0x00uy; 0x60uy; 1uy |]
    checkEq "monitor dsc supported" 1uy caps.[3]
    let fec = send [| 0x20uy; 0x10uy; 0x00uy; 0x90uy; 1uy |]
    checkEq "monitor fec capable" 1uy fec.[3]
    // stream on pipe A to port 1, compressed, monitor not told -> lint
    send [| 0x11uy; 0x10uy; 1uy; 0x03uy; 0x00uy |] |> ignore
    wr 0x1C0 [| 1uy; 1uy; 12uy |]
    k.Trained <- true
    wr 0x100 [| 0x14uy; 0x84uy |]
    h.EnablePipeA()
    h.W32(0x60540, (1u <<< 31) ||| (1u <<< 30) ||| (1u <<< 27) ||| (3u <<< 8))
    h.W32(Dsc.dssCtl2 0, 1u <<< 31)
    h.W32(0x78074, 8u * 16u)                                           // 8 bpp
    h.W32(0x60200, 1u <<< 24)
    h.W32(I915_TRANS_DDI_FUNC_CTL 0, (1u <<< 31) ||| (st.ExtDdiSelect <<< 27) ||| (3u <<< 24) ||| (1u <<< 8))
    for _ in 1 .. 4 do h.NextVblank() |> ignore
    check "mst dsc not told lint" (h.Logs |> Seq.exists (fun l -> l.Contains "source compresses, monitor DSC_ENABLE=0"))
    check "mst fec not ready lint" (h.Logs |> Seq.exists (fun l -> l.Contains "dock not FEC_READY"))
    send [| 0x21uy; 0x10uy; 0x01uy; 0x60uy; 1uy; 1uy |] |> ignore       // REMOTE_DPCD_WRITE DSC_ENABLE
    checkEq "monitor dsc enable stored" 1uy (Mst.branchOf k).Ports.[0].Dpcd.[0x160]

let testCrc () =
    let h = Harness()
    let ram = h.Dma.Map(0x400000UL, 1024 * 768 * 4)
    for i in 0 .. 1024 * 768 * 4 / 4096 - 1 do
        h.W64(I915_GGTT_BASE + (0x100 + i) * 8, (0x400000UL + uint64 i * 4096UL) ||| 1UL)
    for i in 0 .. 1024 * 768 - 1 do
        BitConverter.GetBytes(0xFF000000u ||| uint32 (i * 7)).CopyTo(ram, i * 4)
    h.EnablePipeA()
    h.W32(0x6001C, (1023u <<< 16) ||| 767u)                                  // PIPESRC
    h.W32(0x70188, 4096u / 64u)                                              // stride
    h.W32(0x70190, (767u <<< 16) ||| 1023u)                                  // size
    h.W32(0x70180, (1u <<< 31) ||| (4u <<< 24))                              // XRGB8888 linear
    h.W32(0x7019C, 0x100u * 4096u)                                           // surf
    h.W32(0x44404, ~~~(1u <<< 28))                                           // unmask CRC_DONE
    h.W32(0x60050, (1u <<< 31) ||| (4u <<< 28))                              // CRC on, pipe source
    h.NextVblank() |> ignore
    h.NextVblank() |> ignore
    check "crc done irq" (h.R32 0x44408 &&& (1u <<< 28) <> 0u)
    let c1 = h.R32 0x60064
    h.NextVblank() |> ignore
    checkEq "crc stable" c1 (h.R32 0x60064)
    ram.[4 * (1024 * 300 + 500)] <- ram.[4 * (1024 * 300 + 500)] ^^^ 1uy
    h.NextVblank() |> ignore
    check "crc content dependent" (h.R32 0x60064 <> c1)
    ram.[4 * (1024 * 300 + 500)] <- ram.[4 * (1024 * 300 + 500)] ^^^ 1uy
    h.NextVblank() |> ignore
    checkEq "crc back" c1 (h.R32 0x60064)
    // the same picture from a plane 2 covering plane 1 entirely: same pipe CRC
    h.W32(0x70288, 4096u / 64u)
    h.W32(0x70290, (767u <<< 16) ||| 1023u)
    h.W32(0x70280, (1u <<< 31) ||| (4u <<< 24))
    h.W32(0x7029C, 0x100u * 4096u)
    h.W32(0x7019C, 0x200u * 4096u)                                           // plane 1 now unmapped garbage
    h.NextVblank() |> ignore
    h.NextVblank() |> ignore
    checkEq "crc same picture other plane" c1 (h.R32 0x60064)

let testAperture () =
    let h = Harness(fun o -> { o with HwLint = true })
    let ram = h.Dma.Map(0x100000UL, 0x4000)
    // GGTT pages 5 and 6 -> phys 0x101000 / 0x103000 (non-contiguous); page 7 invalid
    h.W64(I915_GGTT_BASE + 5 * 8, 0x101000UL ||| 1UL)
    h.W64(I915_GGTT_BASE + 6 * 8, 0x103000UL ||| 1UL)
    let w (off: int) (b: byte[]) = h.M.BarWrite(2, uint64 off, b, 0, b.Length)
    let r (off: int) (n: int) = let b = Array.zeroCreate n in h.M.BarRead(2, uint64 off, b, 0, n); b
    for width in [ 1; 2; 4; 8 ] do
        let v = Array.init width (fun i -> byte (0x10 * width + i))
        w (0x5000 + 0x100 + width * 16) v
        checkEq ("aperture write w" + string width) v (Array.sub ram (0x1000 + 0x100 + width * 16) width)
        checkEq ("aperture read w" + string width) v (r (0x5000 + 0x100 + width * 16) width)
    // an 8-byte access straddling pages 5|6 is split onto both backing pages
    w (0x5ffc) [| 1uy; 2uy; 3uy; 4uy; 5uy; 6uy; 7uy; 8uy |]
    checkEq "straddle lo" [| 1uy; 2uy; 3uy; 4uy |] (Array.sub ram 0x1ffc 4)
    checkEq "straddle hi" [| 5uy; 6uy; 7uy; 8uy |] (Array.sub ram 0x3000 4)
    checkEq "straddle read" [| 1uy; 2uy; 3uy; 4uy; 5uy; 6uy; 7uy; 8uy |] (r 0x5ffc 8)
    // BAR2 itself stores nothing: the bytes live only in the backing page
    check "no lint yet" (not (h.Logs |> Seq.exists (fun l -> l.Contains "aperture_unmapped")))
    // invalid PTE: write dropped, read 0, lint once
    w 0x7010 [| 0xAAuy; 0xBBuy; 0xCCuy; 0xDDuy |]
    checkEq "unmapped read" [| 0uy; 0uy; 0uy; 0uy |] (r 0x7010 4)
    checkEq "unmapped lint once" 1 (h.Logs |> Seq.filter (fun l -> l.Contains "HWLINT aperture_unmapped") |> Seq.length)
    // PTE change re-routes immediately (no stale translation)
    h.W64(I915_GGTT_BASE + 5 * 8, 0x102000UL ||| 1UL)
    w 0x5000 [| 0x42uy |]
    checkEq "retarget" 0x42uy ram.[0x2000]
    // Fences detile: GGTT pages 0x10..0x13 -> phys 0x100000.. (contiguous),
    // fence 3 = Y-major, pitch 128 over 0x10000..0x11fff; fence 4 = X-major,
    // pitch 1024 over 0x12000..0x13fff (FENCE_REG_GEN6: lo start|Y<<1|valid,
    // hi end page | pitch/128-1).
    for p in 0 .. 3 do h.W64(I915_GGTT_BASE + (0x10 + p) * 8, (0x100000UL + uint64 (p * 4096)) ||| 1UL)
    h.W32(0x100000 + 8 * 3 + 4, 0x11000u ||| 0u)
    h.W32(0x100000 + 8 * 3, 0x10000u ||| 2u ||| 1u)
    h.W32(0x100000 + 8 * 4 + 4, 0x13000u ||| 7u)
    h.W32(0x100000 + 8 * 4, 0x12000u ||| 1u)
    Array.Clear(ram, 0, ram.Length)
    // Y: linear row 1, byte 20 (OWord 1) -> tile offset 512 + 16 + 4
    w (0x10000 + 128 + 20) [| 0x5Auy |]
    checkEq "fence Y write detiled" 0x5Auy ram.[512 + 16 + 4]
    checkEq "fence Y read" [| 0x5Auy |] (r (0x10000 + 128 + 20) 1)
    // Y: row 33 (second tile row of 32), byte 0 -> 1*128*32 + 16
    w (0x10000 + 33 * 128) [| 0x6Buy |]
    checkEq "fence Y row 33" 0x6Buy ram.[128 * 32 + 16]
    // X: row 1, byte 600 -> tile 1 (4096) + row 1 (512) + 88
    w (0x12000 + 1024 + 600) [| 0x7Cuy |]
    checkEq "fence X write detiled" 0x7Cuy ram.[0x2000 + 4096 + 512 + 88]
    // a 32-byte linear read across two Y OWords gathers from both
    ram.[16 * 0 + 15] <- 0x11uy; ram.[512 + 0] <- 0x22uy
    let rr = r 0x1000F 2
    checkEq "fence Y split read" [| 0x11uy; 0x22uy |] rr
    // invalidating the fence goes back to linear
    h.W32(0x100000 + 8 * 3, 0u)
    w (0x10000 + 128 + 20) [| 0x3Cuy |]
    checkEq "fence off linear" 0x3Cuy ram.[128 + 20]
    // --no-aperture keeps BAR2 as plain memory
    let h2 = Harness(fun o -> { o with NoAperture = true })
    h2.M.BarWrite(2, 0x40UL, [| 9uy |], 0, 1)
    let b = Array.zeroCreate 1
    h2.M.BarRead(2, 0x40UL, b, 0, 1)
    checkEq "no-aperture plain" 9uy b.[0]

let testAdlp () =
    let adlpArgs extra = Array.concat [ canonicalArgv; [| "--platform"; "adl-p" |]; extra ]
    let o = ModelOptions.parse (adlpArgs [||])
    checkEq "adlp device" 0x46A6us o.Device
    checkEq "adlp stolen default" 128 o.StolenMb
    check "adlp opregion" (ModelOptions.hasOpRegion o)
    check "adls no opregion" (not (ModelOptions.hasOpRegion (ModelOptions.parse canonicalArgv)))
    let mk extra = Harness(fun _ -> { ModelOptions.parse (adlpArgs extra) with DisableTimers = true; HwLint = true })
    let h = mk [||]
    checkEq "adlp fuse" 0x8FFC0000u (h.R32 0x42000)
    // DBUF slices S2/S3 and the TC/TBT PLLs ack on ADL-P
    h.W32(0x44304, 0x80000000u)
    checkEq "dbuf s3 state" 0xC0000000u (h.R32 0x44304)
    h.W32(0x46020, 0x80000000u)
    checkEq "tbt pll lock" 0xC0000000u (h.R32 0x46020)
    // VBT
    let panel = h.Model.State.Edp.Spec
    let vbt = Vbt.build panel None Vbt.onDdiB
    checkEq "vbt sig" "$VBT" (System.Text.Encoding.ASCII.GetString(vbt, 0, 4))
    checkEq "vbt checksum" 0 ((vbt |> Array.sumBy int) &&& 0xFF)
    checkEq "vbt size" (int (BitConverter.ToUInt16(vbt, 24))) vbt.Length
    checkEq "bdb sig" "BIOS_DATA_BLOCK " (System.Text.Encoding.ASCII.GetString(vbt, 0x30, 16))
    checkEq "bdb version" 251 (int (BitConverter.ToUInt16(vbt, 0x30 + 16)))
    // walk the blocks
    let blocks = System.Collections.Generic.Dictionary<int, int * int>()
    let mutable p = 0x30 + 22
    while p < vbt.Length do
        let id = int vbt.[p]
        let size = int (BitConverter.ToUInt16(vbt, p + 1))
        blocks.[id] <- (p + 3, size)
        p <- p + 3 + size
    checkEq "vbt blocks" [ 1; 2; 12; 27; 40; 41; 42; 43; 44; 58 ] (blocks.Keys |> Seq.sort |> Seq.toList)
    // LFP data pointers: i915 validate_lfp_data_ptrs / fixup_lfp_data_ptrs
    let (pp, _) = blocks.[41]
    let (ld, ldSize) = blocks.[42]
    let u16 (o: int) = int (BitConverter.ToUInt16(vbt, o))
    let bdbStart = 0x30
    let dataOff = ld - bdbStart
    checkEq "lfp ptr entries" 3 (int vbt.[pp])
    let ptr i k = u16 (pp + 1 + i * 9 + k * 3) - dataOff, int vbt.[pp + 1 + i * 9 + k * 3 + 2]
    let entry = fst (ptr 1 0) - fst (ptr 0 0)
    checkEq "lfp entry size" (snd (ptr 0 0) + 18 + 10) entry
    check "lfp fp_timing >= 32" (snd (ptr 0 0) >= 32)
    for i in 0..15 do
        check ("lfp ptr uniform " + string i) (fst (ptr i 0) = i * entry && fst (ptr i 1) = i * entry + snd (ptr 0 0) && fst (ptr i 2) = fst (ptr i 1) + 18)
        checkEq ("lfp terminator " + string i) 0xFFFF (u16 (ld + fst (ptr i 0) + snd (ptr 0 0) - 2))
    let nameOff = u16 (pp + 1 + 16 * 9) - dataOff
    checkEq "lfp name size" 13 (int vbt.[pp + 1 + 16 * 9 + 2])
    check "lfp tail fits" (nameOff + 310 <= ldSize)
    let pe = ld + Vbt.PanelType * entry
    checkEq "lfp xres" panel.Timing.HActive (u16 pe)
    checkEq "lfp dtd = edid dtd" panel.Edid.[54..71] vbt.[pe + 46 .. pe + 63]
    checkEq "lfp pnp = edid id" panel.Edid.[8..17] vbt.[pe + 64 .. pe + 73]
    let (gd58, gd58Size) = blocks.[58]
    checkEq "gdtd size" 28 (u16 gd58)
    checkEq "gdtd count" 16 ((gd58Size - 2) / 28)
    checkEq "gdtd clock" panel.Timing.ClockKHz (int (BitConverter.ToUInt32(vbt, gd58 + 2 + Vbt.PanelType * 28)))
    let (gd, gdSize) = blocks.[2]
    checkEq "child size" 39 (int vbt.[gd + 4])
    checkEq "child count" 8 ((gdSize - 5) / 39)
    checkEq "tc1 child type-c" 0x03 (int vbt.[gd + 5 + 39 + 33])
    checkEq "tc1 child dvo DPF" 13 (int vbt.[gd + 5 + 39 + 16])
    checkEq "tc4 child aux I" 0x90 (int vbt.[gd + 5 + 4 * 39 + 25])
    checkEq "edp child type" 0x1806 (int (BitConverter.ToUInt16(vbt, gd + 5 + 2)))
    checkEq "edp child handle LFP1" 8 (int (BitConverter.ToUInt16(vbt, gd + 5)))
    checkEq "edp dvo port DPA" 10 (int vbt.[gd + 5 + 16])
    checkEq "edp aux A" 0x40 (int vbt.[gd + 5 + 25])
    let (bl, _) = blocks.[43]
    checkEq "bl entry size" 6 (int vbt.[bl])
    let e = bl + 1 + 6 * Vbt.PanelType
    checkEq "bl type pwm" 2 (int vbt.[e] &&& 3)
    checkEq "bl freq" 200 (int (BitConverter.ToUInt16(vbt, e + 1)))
    checkEq "panel type" Vbt.PanelType (int vbt.[fst blocks.[40]])
    let (ed, _) = blocks.[27]
    checkEq "edp t1t3" 2000 (int (BitConverter.ToUInt16(vbt, ed + 10 * Vbt.PanelType)))
    // external HDMI on DDI B gets an EFP1 child
    let vbt2 = Vbt.build panel (Some(Edid.external "hdmi:1920x1080")) Vbt.onDdiB
    checkEq "efp child hdmi" 0x60D2 (int (BitConverter.ToUInt16(vbt2, 0x30 + 22 + 10 + 3 + 5 + 39 + 2)))
    // OpRegion written to guest memory at ASLS on first read of ASLS
    let addr = ModelOptions.opRegionAddr h.Model.State.Opts
    let ram = h.Dma.Map(addr, 8192)
    checkEq "asls" (Some(uint32 addr)) (h.M.ConfigRead(0xFC, 4))
    checkEq "opregion sig" "IntelGraphicsMem" (System.Text.Encoding.ASCII.GetString(ram, 0, 16))
    checkEq "opregion mboxes" 0x15u (BitConverter.ToUInt32(ram, 0x58))
    checkEq "opregion vbt" "$VBT" (System.Text.Encoding.ASCII.GetString(ram, 0x400, 4))
    checkEq "opregion edid" panel.Edid.[0..127] ram.[0x1C04 .. 0x1C04 + 127]
    checkEq "opregion lid open" 1u (BitConverter.ToUInt32(ram, 0x1AC))
    // PPS: T1+T3 = 200 ms power-up; T10 then the T11+T12 power-cycle delay
    h.W32(0xC7208, (2000u <<< 16) ||| 1u)
    h.W32(0xC720C, (500u <<< 16) ||| 1u)
    let t0 = h.Now
    h.W32(0xC7204, 0x60u ||| 1u)
    checkEq "pps powering up" 0x10000009u (h.R32 0xC7200)
    h.AdvanceTo(t0 + 199_000_000L)
    checkEq "pps still up" 0x10000009u (h.R32 0xC7200)
    h.AdvanceTo(t0 + 201_000_000L)
    checkEq "pps on" 0x80000008u (h.R32 0xC7200)
    // backlight PWM: log + lints
    h.W32(0xC8254, 96000u)
    h.W32(0xC8258, 48000u)
    h.W32(0xC8250, 0x80000000u)
    check "bl log" (h.Logs |> Seq.exists (fun l -> l.Contains "i915 backlight controller=0 pwm=on duty=48000/96000 (50.0%)"))
    h.W32(0xC8258, 99000u)
    check "bl lint over" (h.Logs |> Seq.exists (fun l -> l.Contains "HWLINT backlight_duty_over_period"))
    let t1 = h.Now
    h.W32(0xC7204, 0x60u)
    checkEq "pps powering down" 0xA0000001u (h.R32 0xC7200)
    h.AdvanceTo(t1 + 51_000_000L)
    checkEq "pps cycle delay" 0x08000000u (h.R32 0xC7200)
    // power-on during the cycle delay waits for it (600 ms) first
    let t2 = h.Now
    h.W32(0xC7204, 0x61u)
    h.AdvanceTo(t2 + 500_000_000L)
    check "pps waits cycle" (h.R32 0xC7200 &&& 0x80000000u = 0u)
    h.AdvanceTo(t2 + 900_000_000L)
    checkEq "pps on after cycle" 0x80000008u (h.R32 0xC7200)
    // eDP AUX with panel VDD off -> lint
    let h2 = mk [||]
    h2.W32(0x64010, 0x80000000u ||| (4u <<< 20))
    check "edp aux vdd lint" (h2.Logs |> Seq.exists (fun l -> l.Contains "HWLINT edp_aux_panel_unpowered"))
    // ADL-S keeps the instant PPS and no OpRegion
    let hs = Harness()
    hs.W32(0xC7204, 1u)
    checkEq "adls pps instant" 0x80000008u (hs.R32 0xC7200)
    checkEq "adls no asls" (Some 0u) (hs.M.ConfigRead(0xFC, 4))

let testTc () =
    let mk (extra: string[]) =
        let argv = Array.concat [ canonicalArgv; [| "--platform"; "adl-p" |]; extra ]
        Harness(fun _ -> { ModelOptions.parse argv with DisableTimers = true; HwLint = true })
    let auxWell (h: Harness) (idx: int) (on: bool) =
        let v = h.R32 0x45444
        h.W32(0x45444, if on then v ||| (2u <<< (2 * idx)) else v &&& ~~~(3u <<< (2 * idx)))
    // DP-alt on TC1, 4 lanes
    let h = mk [| "--ext-sink"; "dp:1920x1080"; "--ext-port"; "tc1" |]
    let st = h.Model.State
    checkEq "tc ext aux" 0x64310 st.ExtAuxCtl
    checkEq "tc ddi select" 4u st.ExtDdiSelect
    checkEq "tc de hpd isr" (1u <<< 16) (h.R32 0x44470)
    checkEq "tc no sde live" 0u (h.R32 0xC4000)
    checkEq "tcss status tc1" 0x5u (h.R32 0x161500)
    checkEq "tcss status tc2" 0x4u (h.R32 0x161504)
    // TC-cold: FIA / DKL read all-ones until an AUX USBC well is up
    checkEq "fia cold" 0xFFFFFFFFu (h.R32 0x1638A0)
    check "tc cold lint" (h.Logs |> Seq.exists (fun l -> l.Contains "HWLINT tc_cold_access"))
    auxWell h 3 true
    checkEq "fia dpsp" (0x10u ||| 0x20u ||| 0xFu) (h.R32 0x1638A0)
    checkEq "fia pin C" 3u (h.R32 0x163880 &&& 0xFu)
    // DKL banks through HIP_INDEX_REG0 (TC1 = byte 0)
    h.W32(0x1010A0, 2u)
    check "dkl uc health" (h.R32 0x16836C &&& 0x8000u <> 0u)
    h.W32(0x168200, 0x1234u)        // bank 2: DKL_PLL_DIV0
    h.W32(0x1010A0, 0u)
    checkEq "dkl bank 0 separate" 0u (h.R32 0x168200)
    h.W32(0x1010A0, 2u)
    checkEq "dkl bank 2 kept" 0x1234u (h.R32 0x168200)
    h.W32(0x1010A0, 0x200u)         // TC2 byte selects bank 2 for TC2 only
    checkEq "dkl tc2 own storage" 0u (h.R32 0x169200)
    // FIA main-link lanes outside the assignment
    h.W32(0x1638C0, 0xFu)
    check "fia lanes ok" (not (h.Logs |> Seq.exists (fun l -> l.Contains "tc_fia_lane_unassigned")))
    // DDI_BUF enable without PHY ownership in DP-alt
    h.W32(0x64300, 0x80000000u)
    check "tc not owned lint" (h.Logs |> Seq.exists (fun l -> l.Contains "HWLINT tc_phy_not_owned"))
    h.W32(0x64300, 0u)
    h.W32(0x64300, 0x40u)
    check "tc owned log" (h.Logs |> Seq.exists (fun l -> l.Contains "i915 tc1 phy ownership=display mode=dp-alt"))
    // AUX on TC1: needs the USBC1 well and TBT_IO clear
    let aux (h: Harness) (ctlExtra: uint32) =
        h.W32(0x64314, 0x90000000u)  // native read DPCD 0
        h.W32(0x64310, 0x80000000u ||| (4u <<< 20) ||| ctlExtra)
        h.R32 0x64310
    check "aux ok" (aux h 0u &&& DP_AUX_CH_CTL_TIME_OUT_ERROR = 0u)
    check "aux wrong io" (aux h (1u <<< 11) &&& DP_AUX_CH_CTL_TIME_OUT_ERROR <> 0u)
    auxWell h 3 false
    check "aux well off" (aux h 0u &&& DP_AUX_CH_CTL_TIME_OUT_ERROR <> 0u)
    // 2-lane DP-alt on TC2: pin D, lanes 0..1; MLE outside -> lint
    let h2 = mk [| "--ext-sink"; "dp:1920x1080"; "--ext-port"; "tc2"; "--tc-mode"; "dp-alt:2" |]
    auxWell h2 4 true
    checkEq "tc2 lanes" (0x3u <<< 8) (h2.R32 0x1638A0 &&& 0xF00u)
    checkEq "tc2 pin D" 4u ((h2.R32 0x163880 >>> 4) &&& 0xFu)
    h2.W32(0x1638C0, 0xF0u)
    check "fia lanes lint" (h2.Logs |> Seq.exists (fun l -> l.Contains "HWLINT tc_fia_lane_unassigned"))
    // TBT on TC3 (FIA2), legacy on TC4, HDMI forces legacy
    let h3 = mk [| "--ext-sink"; "dp:1920x1080"; "--ext-port"; "tc3"; "--tc-mode"; "tbt" |]
    checkEq "tbt de hpd" (1u <<< 2) (h3.R32 0x44470)
    checkEq "tbt tcss" 0x6u (h3.R32 0x161508)
    auxWell h3 11 true
    checkEq "tbt fia live" (1u <<< 6) (h3.R32 0x16E8A0 &&& 0x60u)
    let h4 = mk [| "--ext-sink"; "dp:1920x1080"; "--ext-port"; "tc4"; "--tc-mode"; "legacy" |]
    checkEq "legacy sde live" (1u <<< 27) (h4.R32 0xC4000)
    checkEq "legacy no de hpd" 0u (h4.R32 0x44470)
    checkEq "hdmi tc legacy" "legacy" (ModelOptions.parse [| "--platform"; "adl-p"; "--ext-sink"; "hdmi:1920x1080"; "--ext-port"; "tc1" |]).TcMode
    checkEq "legacy gmbus pin" 12u h4.Model.State.ExtGmbusPin
    // ADL-P TC PLL enable registers lock
    h.W32(0x46050, 0x88000000u)
    checkEq "tc4 pll lock" 0xCC000000u (h.R32 0x46050)
    // Display 13 vblank start = vactive + SCL (TRANS_VBLANK ignored)
    h.W32(I915_TRANS_HTOTAL 0, (1343u <<< 16) ||| 1023u)
    h.W32(I915_TRANS_VTOTAL 0, (805u <<< 16) ||| 767u)
    h.W32(I915_TRANS_VBLANK 0, 0u)
    h.W32(0x6007C, 2u)
    auxWell h 5 false
    h.W32(0x45404, h.R32 0x45404 ||| (2u <<< 10))   // PW_A
    h.W32(0x70008, 1u <<< 31)
    checkEq "scl vblank start" 770 h.Model.State.Pipes.[0].VblankStart
    // DKL banks survive dump -> seed
    let json = DeviceState.write h.Model.State "test"
    check "dump dkl" (json.Contains "\"tc1:b2:0x200\": \"0x00001234\"")
    check "dump port" (json.Contains "\"ext_port\": \"tc1\"")
    let seed = DeviceState.parse json
    checkEq "seed dkl" 0x1234u (seed.Dkl |> Array.find (fun (k, _) -> k = ((0 <<< 16) ||| (2 <<< 12) ||| 0x200)) |> snd)

/// Scanout reach: panning inside a larger tiled fb (only fetched pages need
/// PTEs) and the display-13 DPT for tiled surfaces.

/// Scanout reach: panning inside a larger tiled fb (only fetched pages need
/// PTEs) and the display-13 DPT for tiled surfaces.
let testDpt () =
    let lint o = { o with HwLint = true }
    let xplane (h: Harness) (strideBytes: int) (surf: uint32) (ox: int) =
        h.W32(0x45404, 0x2AAu)
        h.W32(0x6001C, (1023u <<< 16) ||| 767u)
        h.EnablePipeA()
        h.W32(0x70188, uint32 (strideBytes / 512))
        h.W32(0x70190, (767u <<< 16) ||| 1023u)
        h.W32(0x701A4, uint32 ox)                         // PLANE_OFFSET x
        h.W32(0x7027C, (0x7Fu <<< 16) ||| 0u)
        h.W32(0x70180, 0x84000400u)                       // XRGB8888, X-tiled
        h.W32(0x7019C, surf)
        h.NextVblank()
    // ADL-S: 2048x768 X-tiled fb (16 tiles x 96 tile rows) panned to x=1024:
    // i915 points PLANE_SURF at the tile column (8 tiles in), PLANE_OFFSET x=0
    let p = Harness(lint)
    p.Dma.Map(0x40000000UL, 1536 * 4096) |> ignore
    for i in 0 .. 1535 do p.W64(I915_GGTT_BASE + (0x300 + i) * 8, (0x40000000UL + uint64 (i * 4096)) ||| 1UL)
    xplane p 8192 (0x300000u + 8u * 4096u) 0
    check "pan: no lint past the fetched tiles" (not (hasLint p "scanout_ggtt_unmapped"))
    p.W64(I915_GGTT_BASE + (0x300 + 1535) * 8, 0UL)   // last tile of the last row: fetched
    p.W32(0x7019C, 0x300000u + 8u * 4096u)
    p.NextVblank()
    check "pan: last fetched tile unmapped" (hasLint p "scanout_ggtt_unmapped")
    let fetch = Dpt.fetchSpan 0x400u 8192L 4L 0L 0L 1024L 768L
    checkEq "pan span" (0L, 95L * 8192L * 8L + 8L * 4096L - 1L) fetch
    checkEq "linear span" (2L * 4096L + 8L, 9L * 4096L + 8L + 16L * 4L - 1L) (Dpt.fetchSpan 0u 4096L 4L 2L 2L 16L 8L)
    // ADL-P: tiled surfaces go through the DPT; PLANE_SURF = GGTT address of
    // the DPT entry for the surface's first page
    let mkP () = Harness(fun o -> { ModelOptions.parse (Array.append canonicalArgv [| "--platform"; "adl-p" |]) with DisableTimers = true; HwLint = true })
    let d = mkP ()
    let fb = d.Dma.Map(0x40000000UL, 768 * 4096)
    let dpt = d.Dma.Map(0x50000000UL, 2 * 4096)
    for i in 0 .. 767 do Array.blit (BitConverter.GetBytes((0x40000000UL + uint64 (i * 4096)) ||| 1UL)) 0 dpt (i * 8) 8
    d.W64(I915_GGTT_BASE + 0x100 * 8, 0x50000000UL ||| 1UL)
    d.W64(I915_GGTT_BASE + 0x101 * 8, 0x50001000UL ||| 1UL)
    fb.[5 * 4096 + 7] <- 0xA5uy
    xplane d 4096 0x100000u 0
    check "dpt: no lint" (not (hasLint d "scanout_ggtt_unmapped"))
    check "dpt: tiled uses dpt" (Dpt.usesDpt d.Model.State 0x84000400u && not (Dpt.usesDpt d.Model.State 0x84000000u))
    checkEq "dpt: read via dpt" (Some 0xA5uy) (Dpt.readBytes d.Model.State true 0x100000L (5L * 4096L + 7L) 1 |> Option.map (fun b -> b.[0]))
    Array.fill dpt (700 * 8) 8 0uy                     // invalidate surface page 700
    d.W32(0x7019C, 0x100000u)
    d.NextVblank()
    check "dpt: invalid entry lint" (hasLint d "scanout_ggtt_unmapped")
    check "dpt: invalid entry named" (d.Logs |> Seq.exists (fun l -> l.Contains "i915 dpt: plane A1 surface page 700 whose DPT entry"))
    // the same GGTT layout read as a plain GGTT surface would fault: ADL-S has no DPT
    check "no dpt on adl-s" (not (Dpt.usesDpt p.Model.State 0x84000400u))


/// Runtime hot-plug on ADL-P Type-C ports: north DE HPD live/latch, TCSS and
/// FIA status following the cable, and moving the cable between ports.

/// Runtime hot-plug on ADL-P Type-C ports: north DE HPD live/latch, TCSS and
/// FIA status following the cable, and moving the cable between ports.
/// IRQ_HPD on a real HPD wire (ADL-S DDI TC3, a native port): a ~1 ms low
/// pulse, live reads low meanwhile, short pulse latched when it rises.
let testIrqHpdWire () =
    let h = Harness(fun _ -> { ModelOptions.parse (Array.append canonicalArgv [| "--ext-sink"; "dp:1920x1080" |]) with DisableTimers = true; HwLint = true })
    let bit = 1u <<< 26
    h.W32(0xC4034, 0x8u <<< 8)                          // SHOTPLUG_CTL_TC: TC3 detection on
    h.W32(0xC4004, ~~~bit)                              // SDEIMR: unmask
    h.W32(0xC400C, bit)                                 // SDEIER
    checkEq "wire live" bit (h.R32 0xC4000 &&& bit)
    let r = h.Model.Control "irq-hpd"
    check ("wire irq-hpd ok: " + r) (r.StartsWith "ok")
    checkEq "wire live low mid-pulse" 0u (h.R32 0xC4000 &&& bit)
    h.AdvanceTo(h.Now + 2_000_000L)
    checkEq "wire live back" bit (h.R32 0xC4000 &&& bit)
    checkEq "wire short status" 0x100u (h.R32 0xC4034 &&& 0x300u)

let testTcHotplug () =
    let mk (extra: string[]) =
        let argv = Array.concat [ canonicalArgv; [| "--platform"; "adl-p" |]; extra ]
        Harness(fun _ -> { ModelOptions.parse argv with DisableTimers = true; HwLint = true })
    let auxWell (h: Harness) (idx: int) (on: bool) =
        let v = h.R32 0x45444
        h.W32(0x45444, if on then v ||| (2u <<< (2 * idx)) else v &&& ~~~(3u <<< (2 * idx)))
    let ok (h: Harness) (cmd: string) = let r = h.Model.Control cmd in check ("ctl ok: " + cmd + " -> " + r) (r.StartsWith "ok"); r
    let err (h: Harness) (cmd: string) = let r = h.Model.Control cmd in check ("ctl error: " + cmd + " -> " + r) (r.StartsWith "error"); r
    let h = mk [| "--ext-sink"; "dp:1920x1080"; "--ext-port"; "tc1" |]
    // i915 gen11_hpd_detection_setup / irq postinstall: TC + TBT detection on, unmasked
    h.W32(0x44038, 0x8888u)
    h.W32(0x44030, 0x8888u)
    h.W32(0x44474, ~~~0x000F000Fu)
    h.W32(0x4447C, 0x000F000Fu)
    auxWell h 3 true
    checkEq "hp tc1 live" (1u <<< 16) (h.R32 0x44470)
    checkEq "hp fia live" (0x10u ||| 0x20u ||| 0xFu) (h.R32 0x1638A0)
    // unplug: live bits drop at once (ISR, TCSS, FIA), long pulse after the filter
    ok h "unplug port=tc1" |> ignore
    checkEq "hp unplug isr" 0u (h.R32 0x44470)
    checkEq "hp unplug tcss: ready only" 0x4u (h.R32 0x161500)
    checkEq "hp unplug fia: modular only" 0x10u (h.R32 0x1638A0)
    checkEq "hp unplug no pin" 0u (h.R32 0x163880 &&& 0xFu)
    checkEq "hp unplug ppms" 0u (h.R32 0x163890 &&& 1u)
    h.AdvanceTo(h.Now + 5_000_000L)
    checkEq "hp unplug iir" (1u <<< 16) (h.R32 0x44478 &&& (1u <<< 16))
    checkEq "hp unplug long status" 2u (h.R32 0x44038 &&& 3u)
    h.W32(0x44478, 1u <<< 16)
    h.W32(0x44038, h.R32 0x44038)                       // i915: rmw(reg, 0, 0) clears status
    checkEq "hp iir cleared" 0u (h.R32 0x44478)
    checkEq "hp status cleared" 0x8u (h.R32 0x44038 &&& 0xFu)
    // i915 releases the PHY (adlp_tc_phy_disconnect): no complaint
    h.W32(0x64300, 0x40u)
    h.W32(0x64300, 0u)
    check "hp release logged" (h.Logs |> Seq.exists (fun l -> l.Contains "i915 tc1 phy ownership=released mode=dp-alt (unplugged)"))
    // plug back: live + FIA lanes/pin, long pulse after 2 ms
    ok h "plug port=tc1" |> ignore
    checkEq "hp plug isr" (1u <<< 16) (h.R32 0x44470)
    checkEq "hp plug tcss" 0x5u (h.R32 0x161500)
    checkEq "hp plug pin C" 3u (h.R32 0x163880 &&& 0xFu)
    h.AdvanceTo(h.Now + 5_000_000L)
    checkEq "hp plug iir" (1u <<< 16) (h.R32 0x44478 &&& (1u <<< 16))
    // IRQ_HPD on DP-alt comes from the IOM (PD Attention VDM): live stays
    // high throughout (i915 reads it once: intel_tc_port_handles_hpd_glitches)
    h.W32(0x44478, 1u <<< 16)
    h.W32(0x44038, h.R32 0x44038)
    ok h "irq-hpd" |> ignore
    checkEq "hp irq_hpd dp-alt live high" (1u <<< 16) (h.R32 0x44470 &&& (1u <<< 16))
    h.AdvanceTo(h.Now + 500_000L)
    checkEq "hp irq_hpd dp-alt live high mid-pulse" (1u <<< 16) (h.R32 0x44470 &&& (1u <<< 16))
    h.AdvanceTo(h.Now + 2_000_000L)
    checkEq "hp irq_hpd short status" 1u (h.R32 0x44038 &&& 3u)
    checkEq "hp irq_hpd iir" (1u <<< 16) (h.R32 0x44478 &&& (1u <<< 16))
    h.W32(0x44478, 1u <<< 16)
    h.W32(0x44038, h.R32 0x44038)
    // addressing: wrong port, move while plugged, bad args
    err h "unplug port=tc2" |> ignore
    err h "plug port=tc2" |> ignore
    err h "plug port=tc9" |> ignore
    err h "unplug tc-mode=tbt" |> ignore
    err h "plug port=ddi-b" |> ignore                    // VBT has no DDI B (booted on TC1)
    check "hp status port" ((ok h "status port=tc1").Contains "port=tc1 (dp-alt)")
    // move the cable to TC3 as a Thunderbolt dock
    ok h "unplug" |> ignore
    h.AdvanceTo(h.Now + 1_000_000L)
    h.W32(0x44478, 0xFFFFFFFFu)
    check "hp move ok" ((ok h "plug port=tc3 tc-mode=tbt").Contains "on tc3 (tbt)")
    let st = h.Model.State
    checkEq "hp moved tc" 3 st.ExtTc
    checkEq "hp moved aux" 0x64510 st.ExtAuxCtl
    checkEq "hp moved gmbus" 11u st.ExtGmbusPin
    checkEq "hp tbt3 isr" (1u <<< 2) (h.R32 0x44470)
    checkEq "hp tc1 idle" 0x4u (h.R32 0x161500)
    checkEq "hp tc3 tbt tcss" 0x6u (h.R32 0x161508)
    auxWell h 11 true
    checkEq "hp tc3 fia tbt live" (1u <<< 6) (h.R32 0x16E8A0 &&& 0x60u)
    checkEq "hp tc1 fia idle" 0x10u (h.R32 0x1638A0)
    h.AdvanceTo(h.Now + 5_000_000L)
    checkEq "hp tbt3 iir" (1u <<< 2) (h.R32 0x44478)
    checkEq "hp tbt3 long status" 2u ((h.R32 0x44030 >>> 8) &&& 3u)
    check "hp dump follows" ((DeviceState.write st "t").Contains "\"ext_port\": \"tc3\"")
    // replug onto TC2 as 2-lane DP-alt: unplug now, plug 100 ms later
    ok h "replug port=tc2 tc-mode=dp-alt:2" |> ignore
    checkEq "hp replug unplugged" 0u (h.R32 0x44470)
    h.AdvanceTo(h.Now + 150_000_000L)
    checkEq "hp replug tc2" 2 st.ExtTc
    checkEq "hp replug isr" (1u <<< 17) (h.R32 0x44470)
    auxWell h 4 true
    checkEq "hp replug lanes" (0x3u <<< 8) (h.R32 0x1638A0 &&& 0xF00u)
    checkEq "hp replug pin D" 4u ((h.R32 0x163880 >>> 4) &&& 0xFu)
    // i915 still driving the old TC1 port: no lint for a hot-plug race
    h.W32(0x64300, 0x80000040u)
    check "hp no disconnect lint" (not (h.Logs |> Seq.exists (fun l -> l.Contains "HWLINT tc_port_disconnected")))
    // legacy TC4: fixed connector, static FIA, SDE live bit
    let hl = mk [| "--ext-sink"; "dp:1920x1080"; "--ext-port"; "tc4"; "--tc-mode"; "legacy" |]
    auxWell hl 6 true
    ok hl "unplug port=tc4" |> ignore
    checkEq "hp legacy live low" 0u (hl.R32 0xC4000 &&& (1u <<< 27))
    checkEq "hp legacy fia static" 0xFu ((hl.R32 0x16E8A0 >>> 8) &&& 0xFu)
    err hl "plug port=tc1" |> ignore
    err hl "plug tc-mode=dp-alt" |> ignore
    ok hl "plug port=tc4" |> ignore
    checkEq "hp legacy live" (1u <<< 27) (hl.R32 0xC4000 &&& (1u <<< 27))
    // booted on DDI B: may move to a USB-C port and back
    let hb = mk [| "--ext-sink"; "dp:1920x1080" |]
    err hb "plug port=tc2" |> ignore                     // still plugged in DDI B
    ok hb "unplug" |> ignore
    checkEq "hp ddib live low" 0u (hb.R32 0xC4000 &&& (1u <<< 17))
    ok hb "plug port=tc2" |> ignore
    checkEq "hp ddib -> tc2" (1u <<< 17) (hb.R32 0x44470)
    checkEq "hp ddib not live" 0u (hb.R32 0xC4000 &&& (1u <<< 17))
    ok hb "unplug" |> ignore
    ok hb "plug port=ddi-b" |> ignore
    checkEq "hp back on ddib" (1u <<< 17) (hb.R32 0xC4000 &&& (1u <<< 17))
    checkEq "hp back on ddib no tc" 0u (hb.R32 0x44470)
    // HDMI cannot go to USB-C; ADL-S has no Type-C ports
    let hh = mk [| "--ext-sink"; "hdmi:1920x1080" |]
    ok hh "unplug" |> ignore
    err hh "plug port=tc1" |> ignore
    let hs = Harness(fun o -> { o with ExtSink = Some "dp:1920x1080" })
    err hs "status port=tc1" |> ignore

/// Scanout reach: panning inside a larger tiled fb (only fetched pages need
/// PTEs) and the display-13 DPT for tiled surfaces.

/// Scanout reach: panning inside a larger tiled fb (only fetched pages need
/// PTEs) and the display-13 DPT for tiled surfaces.

let testBars () =
    let h = Harness()
    let b = h.M.Bars
    checkEq "bars" [ (0, 0x1000000UL, true, false); (2, 0x10000000UL, true, true) ]
        (b |> List.map (fun x -> x.Index, x.Size, x.Is64, x.Prefetchable))
    let h2 = Harness(fun o -> { o with Bar32 = true })
    check "bar32" (h2.M.Bars |> List.forall (fun x -> not x.Is64 && not x.Prefetchable))

let testStolenSeed () =
    let seed = "/home/dave/Dev/fsc/fakegpu/harness/reference/seed_gop_1024x768.json"
    let o = ModelOptions.parse (Array.append canonicalArgv [| "--seed-state"; seed |])
    checkEq "seed adopts stolen mb" 128 o.StolenMb
    checkEq "seed adopts stolen base" 0x28000000UL o.StolenBase
    let o2 = ModelOptions.parse (Array.append canonicalArgv [| "--seed-state"; seed; "--stolen-mb"; "64" |])
    checkEq "explicit stolen wins" 64 o2.StolenMb
    let o3 = ModelOptions.parse (Array.append canonicalArgv [| "--seed-state"; seed; "--stolen-base"; "0x30000000" |])
    check "explicit base kept" (o3.StolenMb = 128 && o3.StolenBase = 0x30000000UL)
    // the firmware fb (GGTT 0x602..) is rebased onto the DSM in use
    let h = Harness(fun o -> { o with StolenMb = 128; StolenBase = 0x30000000UL; SeedState = Some seed })
    checkEq "rebased pte" 0x30000000UL h.Model.State.Ggtt.[0x602L]
    checkEq "rebased last pte" (0x30000000UL + 767UL * 4096UL) h.Model.State.Ggtt.[0x602L + 767L]
    let h2 = Harness(fun o -> { o with StolenMb = 128; StolenBase = 0x28000000UL; SeedState = Some seed })
    checkEq "recorded base pte" 0x28000000UL h2.Model.State.Ggtt.[0x602L]
    // dumps record the stolen config
    let path = "/home/dave/.cache/tmp/claude-1000/s/403727433924/scratchpad/trackB/state_stolen_test.json"
    h.M.DumpState path
    checkEq "dump stolen roundtrip" (Some(128, 0x30000000UL)) (ModelOptions.seedStolen path)

let testPlatformHooks () =
    // Descriptors (Platform.fs) and --platform dg2.
    checkEq "desc adl-s" (false, 12, false, 0x4680us) (let d = Platform.ofName "adl-s" in d.IsDgfx, d.DisplayVer, d.HasTypeC, d.DeviceId)
    checkEq "desc adl-p" (false, 13, true, 0x46A6us) (let d = Platform.ofName "adl-p" in d.IsDgfx, d.DisplayVer, d.HasTypeC, d.DeviceId)
    checkEq "desc dg2" (true, 1255, 0x400000) (let d = Platform.dg2 in d.IsDgfx, d.GraphicsVer, d.MmioSize)
    let o = ModelOptions.parse (Array.append canonicalArgv [| "--platform"; "dg2" |])
    checkEq "dg2 option" ("dg2", 0x56A5us) (o.Platform, o.Device)
    let handler (seen: ResizeArray<int * uint32 * uint32>) =
        { Name = "test"; Owns = (fun r -> r = 0x101010)
          Read = (fun _ -> 0xC0DEu); Write = (fun r old v -> seen.Add((r, old, v))) }
    // ADL: LM GGTT PTEs are not mappings, PPGTT bit 11 is not decoded,
    // MMIO handlers are never consulted.
    let a = Harness()
    let ga = a.Model.State
    checkEq "adl desc" "adl-s" ga.Desc.Name
    let seenA = ResizeArray()
    ga.MmioHandlers.Add(handler seenA)
    a.W32(0x101010, 5u)
    checkEq "adl: handler ignored (read)" 5u (a.R32 0x101010)
    checkEq "adl: handler ignored (write)" 0 seenA.Count
    a.W64(I915_GGTT_BASE + 0x10 * 8, 0x40000000UL ||| 3UL)
    check "adl: LM ggtt pte not mapped" (not (ga.Ggtt.ContainsKey 0x10L))
    checkEq "adl: resolve LM" ValueNone (Mem.resolve ga (0x40000000UL ||| 3UL))
    checkEq "adl: resolve sys" (ValueSome(Mem.Sys 0x40000000UL)) (Mem.resolve ga (0x40000000UL ||| 1UL))
    checkEq "adl: ppgtt bit 11 ignored" 0x40000000UL (Mem.ppgttAddr ga (0x40000800UL ||| 1UL) 0x0000_FFFF_FFFF_F000UL)
    // DG2: handlers own their registers (in order); LM entries resolve to LMEM.
    let d = Harness(fun o -> { ModelOptions.parse (Array.append canonicalArgv [| "--platform"; "dg2" |]) with DisableTimers = true })
    let g = d.Model.State
    let lmem = MemDma()
    let lm = lmem.Map(0UL, 0x40000)
    g.LocalMem <- Some(lmem :> IDmaMemory)
    let seen = ResizeArray()
    g.MmioHandlers.Add(handler seen)
    d.W32(0x101010, 7u)
    checkEq "dg2: handler read" 0xC0DEu (d.R32 0x101010)
    checkEq "dg2: handler write" [ (0x101010, 0u, 7u) ] (List.ofSeq seen)
    d.W32(0x101014, 9u)
    checkEq "dg2: unowned reg built-in" 9u (d.R32 0x101014)
    // GGTT page 0x10 -> LMEM 0x3000, page 0x11 -> system 0x40000000
    let ram = d.Dma.Map(0x40000000UL, 4096)
    lm.[0x3000 + 5] <- 0x5Auy
    ram.[6] <- 0xA6uy
    d.W64(I915_GGTT_BASE + 0x10 * 8, 0x3000UL ||| 3UL)
    d.W64(I915_GGTT_BASE + 0x11 * 8, 0x40000000UL ||| 1UL)
    checkEq "dg2: resolve LM" (ValueSome(Mem.Local 0x3000UL)) (Mem.resolve g (0x3000UL ||| 3UL))
    checkEq "dg2: ggtt read lmem" (Some 0x5Auy) (Ggtt.ggttRead g (0x10L * 4096L + 5L) 1 |> Option.map (fun b -> b.[0]))
    checkEq "dg2: ggtt read sys" (Some 0xA6uy) (Ggtt.ggttRead g (0x11L * 4096L + 6L) 1 |> Option.map (fun b -> b.[0]))
    Ggtt.ggttWrite32 g (0x10L * 4096L + 8L) 0x11223344u
    checkEq "dg2: ggtt write lmem" 0x11223344u (BitConverter.ToUInt32(lm, 0x3008))
    checkEq "dg2: readTarget" (Some [| 0x44uy; 0x33uy |]) (Mem.readTarget g (Mem.Local 0x3008UL) 2)
    // DPT entry (in an LMEM GGTT page) pointing at an LMEM surface page
    Array.blit (BitConverter.GetBytes(0x3000UL ||| 3UL)) 0 lm 0x2000 8
    d.W64(I915_GGTT_BASE + 0x20 * 8, 0x2000UL ||| 3UL)
    checkEq "dg2: dpt read lmem" (Some 0x5Auy) (Dpt.readBytes g true 0x20000L 5L 1 |> Option.map (fun b -> b.[0]))
    // PPGTT (tables in system memory, leaf PTE with LM) -> LMEM page
    let pt = d.Dma.Map(0x50000000UL, 4 * 4096)
    let put (tbl: int) (idx: int) (v: uint64) = Array.blit (BitConverter.GetBytes v) 0 pt (tbl * 4096 + idx * 8) 8
    put 0 0 (0x50001000UL ||| 3UL)
    put 1 0 (0x50002000UL ||| 3UL)
    put 2 0 (0x50003000UL ||| 3UL)
    put 3 1 (0x3000UL ||| 0x800UL ||| 3UL)                 // va 0x1000 -> LMEM 0x3000
    let gm = Ppgtt.GtMem(g)
    let r = gm.Walk(Ppgtt.Ppgtt 0x50000000UL, 0x1005UL)
    checkEq "dg2: ppgtt LM leaf" (Mem.Local 0x3000UL) (Mem.target r)
    let page = gm.PhysPage r
    check "dg2: ppgtt lmem page" (not (isNull page) && page.[5] = 0x5Auy)
    // dg2 compact 64K PT bit is bit 6, not bit 11
    put 2 1 (0x50003000UL ||| 0x40UL ||| 3UL)
    put 3 16 (0x10000UL ||| 0x800UL ||| 3UL)
    gm.BeginSlice()
    checkEq "dg2: 64K PT via bit 6" (Mem.Local 0x13000UL) (Mem.target (gm.Walk(Ppgtt.Ppgtt 0x50000000UL, 0x213000UL)))

let testClock () =
    let c = ManualClock()
    let fired = ResizeArray<int64>()
    let ic = c :> IDeviceClock
    ic.Schedule(300L, fun () -> fired.Add c.Now) |> ignore
    let d = ic.Schedule(200L, fun () -> fired.Add -1L)
    ic.Schedule(100L, fun () -> fired.Add c.Now; ic.Schedule(150L, fun () -> fired.Add c.Now) |> ignore) |> ignore
    d.Dispose()
    c.AdvanceTo 1000L
    checkEq "manual clock order" [ 100L; 150L; 300L ] (List.ofSeq fired)
    checkEq "manual clock now" 1000L c.Now

type RecSink() =
    member val Events = ResizeArray<string * (string * obj) list>()
    interface IEventSink with
        member this.Emit(ev, fields) = lock this (fun () -> this.Events.Add((ev, fields)))

let testEventsSnapshot () =
    let h = Harness()
    let sink = RecSink()
    h.M.SetEventSink sink
    let ramBase = 0x40000000UL
    let ram = h.Dma.Map(ramBase, 1024 * 1024)
    h.M.DmaMapChanged(ramBase, 1024UL * 1024UL, true)
    setupFb h ram ramBase 0x302 64
    h.W32(0x70188, 4096u / 64u)
    h.W32(0x70190, (15u <<< 16) ||| 1023u)
    h.W32(0x70180, 0x84000000u)
    h.W32(0x7019C, 0x302000u)
    h.M.Stop()
    let evs = sink.Events |> Seq.map fst |> List.ofSeq
    check "sample ev" (List.contains "sample" evs)
    checkEq "finish last" "finish" (List.last evs)
    let dir = "/home/dave/.cache/tmp/claude-1000/s/403727433924/scratchpad/trackB/snap_test"
    h.M.DumpSnapshot dir
    check "snapshot json" (File.Exists(Path.Combine(dir, "snapshot.json")))
    checkEq "scanout len" (4096L * 16L) (FileInfo(Path.Combine(dir, "scanout_A1.bin")).Length)
    checkEq "pages" (64L * 4096L) (FileInfo(Path.Combine(dir, "ggtt_pages.bin")).Length)

/// GT frequency (Freq.fs): fused caps, host RPS requests, CAGF in RC6, SLPC.
let testGtFreq () =
    // ADL-P fused limits: RP0 1400, RPe 300, RPn 100 MHz (50 MHz units).
    let hp = Harness(fun o -> { ModelOptions.parse (Array.append canonicalArgv [| "--platform"; "adl-p" |]) with DisableTimers = true })
    checkEq "freq adlp rp_state_cap" (28u ||| (6u <<< 8) ||| (2u <<< 16)) (hp.R32 0x145998)
    checkEq "freq adlp rpe" (6u <<< 8) (hp.R32 0x145EF0)
    // Host RPS (ADL-S): the PLL relocks to the request after the switch latency.
    let r = GtRig()
    let h = r.H
    let cagf () = (h.R32 0x1381B4 >>> 11) &&& 0x1FFu
    checkEq "freq adls caps" (31u ||| (8u <<< 8) ||| (6u <<< 16)) (h.R32 0x145998)
    checkEq "freq boot at RPn" 18u (cagf ())
    h.W32(0xA008, 60u <<< 23)                                  // 1000 MHz
    checkEq "freq request readback" (60u <<< 23) (h.R32 0xA008)
    checkEq "freq relocking" 18u (cagf ())
    r.Run 60_000L
    checkEq "freq relocked" 60u (cagf ())
    h.W32(0xA008, 200u <<< 23)                                 // above RP0: clamped
    r.Run 60_000L
    checkEq "freq clamp rp0" 93u (cagf ())
    // RC6 (HW timers, 10 x 1.28 us): CAGF reads 0 while the GT sleeps.
    h.W32(0xA0AC, 10u)
    h.W32(0xA090, (1u <<< 31) ||| (1u <<< 18))
    r.Run 1_000_000L
    checkEq "freq rc6 core status" 3u (h.R32 0x138060 &&& 7u)
    checkEq "freq cagf 0 in rc6" 0u (h.R32 0x1381B4)
    h.W32(0xA090, 0u)
    r.Run 1_000L
    checkEq "freq cagf after rc6" 93u (cagf ())
    // SLPC: override params from the shared data at reset, then PARAMETER_SET.
    let g = h.Model.State
    (Guc.state g).Running <- true
    let sp = 40
    for i in 0 .. 1023 do r.Put sp i 0u
    r.Put sp 48 (1u <<< 6)                                     // override bit: GLOBAL_MIN
    r.Put sp (56 + 6) 600u                                     // min 600 MHz
    let ga = r.Ga sp
    let slpc ev (args: uint32[]) = Freq.onSlpc g ev (Array.append [| (uint32 ev <<< 8) ||| uint32 args.Length |] args)
    slpc 0 [| ga; 0u |]
    checkEq "slpc reset applies override min" (36u <<< 23) (h.R32 0xA008)
    slpc 6 [| 6u; 300u |]                                      // min 300: floor is RPe (400)
    checkEq "slpc floor rpe" (24u <<< 23) (h.R32 0xA008)
    slpc 6 [| 28u; 1u |]                                       // ignore efficient frequency
    checkEq "slpc floor min" (18u <<< 23) (h.R32 0xA008)
    slpc 5 [| ga; 0u |]
    let fw = r.Get sp 33
    checkEq "slpc query max" 93u (fw &&& 0xFFu)
    checkEq "slpc query min" 18u ((fw >>> 8) &&& 0xFFu)
    checkEq "slpc query gtperf" 1u (r.Get sp 32)
    slpc 6 [| 7u; 300u |]
    slpc 6 [| 6u; 1000u |]                                     // waitboost: min above max wins
    checkEq "slpc min above max" (60u <<< 23) (h.R32 0xA008)
    slpc 6 [| 6u; 300u |]
    slpc 6 [| 7u; 300u |]
    checkEq "slpc min=max" (18u <<< 23) (h.R32 0xA008)
    h.W32(0xA008, 90u <<< 23)                                  // host writes are ignored under SLPC
    r.Run 60_000L
    checkEq "slpc owns request" 18u (cagf ())
    slpc 6 [| 21u; 1u |]                                       // GUCRC_NO_RC6
    checkEq "slpc gucrc override" 1 g.Pm.Gt.GucRcOverride

[<EntryPoint>]
let main _ =
    testOptions ()
    testConfigAndDefaults ()
    testShims ()
    testIrqChain ()
    testAux ()
    testScanout ()
    testFlipDone ()
    testDsb ()
    testSignatureScan ()
    testTrace ()
    testThreads ()
    testClock ()
    testGt ()
    testBlt ()
    testTlbInv ()
    testCompute ()
    testFaultRegs ()
    testCsDesync ()
    testGucMmio ()
    testDumpSeed ()
    testLint ()
    testFrameDump ()
    testStolen ()
    testSinks ()
    testStolenSeed ()
    testAperture ()
    testCrc ()
    testHdcp ()
    testAudio ()
    testDsc ()
    testDscEdp ()
    testDpAudioEdid ()
    testMst ()
    testMstSeed ()
    testMstNested ()
    testMstDsc ()
    testBars ()
    testAdlp ()
    testTc ()
    testIrqHpdWire ()
    testTcHotplug ()
    testDpt ()
    testGtFreq ()
    testEventsSnapshot ()
    testPlatformHooks ()
    printfn "%d passed, %d failed" passes failures
    if failures = 0 then 0 else 1
