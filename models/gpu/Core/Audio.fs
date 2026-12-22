/// Display audio, i915 side (HSW+ "AUD_*" registers in the display, the
/// codec side lives in QEMU's hda-intel-hdmi codec):
///
///   HSW_AUD_PIN_ELD_CP_VLD (0x650C0)   per transcoder nibble: ELD_VALID,
///                                       CP_READY, AUDIO_OUTPUT_ENABLE,
///                                       AUDIO_INACTIVE (plain R/W)
///   HSW_AUD_DIP_ELD_CTRL(t) (0x650B4)  ELD buffer address (bits 9:5), reset
///                                       by software; buffer size in 14:10
///   HSW_AUD_EDID_DATA(t)    (0x65050)  ELD buffer data port, auto-increment
///
/// Recent i915 hands the ELD to snd-hda through the audio component and only
/// toggles AUDIO_OUTPUT_ENABLE / ELD_VALID; the hardware ELD buffer is still
/// modelled because the codec's pin widgets (0xF2F ELD data verb, pin sense)
/// read it on real hardware.  `pin` is what fakegpu_audio_pin reports.
module FakeGpu.Audio

open System.Runtime.CompilerServices
open FakeGpu.Regs

let PIN_ELD_CP_VLD = 0x650C0
let private ELD_DWORDS = 21                      // 84-byte hardware ELD buffer

let private dipEldCtrl (t: int) = 0x650B4 + 0x100 * t
let private edidData (t: int) = 0x65050 + 0x100 * t

type private Eld() =
    member val Data : byte[] = Array.zeroCreate (4 * ELD_DWORDS)
    member val Addr = 0 with get, set
    member val Written = 0 with get, set

let private elds = ConditionalWeakTable<Gpu, Eld[]>()
let private eldOf (g: Gpu) (t: int) = (elds.GetValue(g, fun _ -> Array.init 4 (fun _ -> Eld()))).[t]

let private transOf (reg: int) (rbase: int) =
    if reg >= rbase && reg < rbase + 0x400 && (reg - rbase) % 0x100 = 0 then ValueSome((reg - rbase) / 0x100) else ValueNone

let isAudioReg (reg: int) = (transOf reg 0x650B4).IsSome || (transOf reg 0x65050).IsSome

let write (g: Gpu) (reg: int) (v: uint32) =
    match transOf reg 0x650B4, transOf reg 0x65050 with
    | ValueSome t, _ ->
        // Software resets the address field (IBX_ELD_ADDRESS_MASK, 9:5)
        // before writing a new ELD.
        let e = eldOf g t
        e.Addr <- int ((v >>> 5) &&& 0x1Fu) % ELD_DWORDS
        if e.Addr = 0 then e.Written <- 0
        g.Put(reg, v &&& ~~~(0x1Fu <<< 5) &&& ~~~(0x1Fu <<< 10))
    | _, ValueSome t ->
        let e = eldOf g t
        for i in 0..3 do e.Data.[e.Addr * 4 + i] <- byte (v >>> (8 * i))
        e.Addr <- (e.Addr + 1) % ELD_DWORDS
        e.Written <- min ELD_DWORDS (e.Written + 1)
    | _ -> g.Put(reg, v)

let read (g: Gpu) (reg: int) =
    match transOf reg 0x650B4, transOf reg 0x65050 with
    | ValueSome t, _ ->
        let e = eldOf g t
        g.U32 reg ||| (uint32 ELD_DWORDS <<< 10) ||| (uint32 e.Addr <<< 5)
    | _, ValueSome t ->
        let e = eldOf g t
        let v = System.BitConverter.ToUInt32(e.Data, e.Addr * 4)
        e.Addr <- (e.Addr + 1) % ELD_DWORDS
        v
    | _ -> g.U32 reg

/// Codec view of transcoder `t`: (flags, ELD bytes).  flags bit0 presence
/// detect, bit1 ELD valid, bit2 audio output enabled, 15:8 ELD length in
/// dwords, 23:16 the DDI port the transcoder is routed to (0xFF none).
let pin (g: Gpu) (t: int) : uint32 * byte[] =
    let nib = (g.U32 PIN_ELD_CP_VLD >>> (4 * t)) &&& 0xFu
    let outEn = nib &&& 4u <> 0u
    let eldValid = nib &&& 1u <> 0u
    let func = g.U32(I915_TRANS_DDI_FUNC_CTL t)
    let sel = (func >>> 27) &&& 0xFu
    let port = if func &&& (1u <<< 31) <> 0u && sel > 0u then sel - 1u else 0xFFu
    let e = eldOf g t
    let len = if eldValid then e.Written else 0
    let flags =
        (if outEn then 1u else 0u) ||| (if eldValid then 2u else 0u) ||| (if outEn then 4u else 0u)
        ||| (uint32 len <<< 8) ||| (port <<< 16)
    flags, (if eldValid then Array.sub e.Data 0 (4 * len) else [||])
