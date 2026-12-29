/// Gen9/12 lossless render compression. SKL stores two bits per Y-tiled
/// cache-line pair in an explicit auxiliary surface. TGL/ADL use AUX-TT.
///
/// AUX-TT (BSpec 44930; Mesa intel_aux_map.c): GFX_AUX_TABLE_BASE_ADDR
/// (render engine 0x4200/0x4204) points to the L3 table.  A 48-bit main
/// surface VA is split 47:36 (L3 index) / 35:24 (L2) / 23:16 (L1) / 15:0.
/// L3 entry: bit 0 valid, bits 47:15 the L2 table; L2 entry: bit 0 valid,
/// bits 47:13 the L1 table; L1 entry: bit 0 valid, bits 47:8 the CCS data
/// for that 64 KiB of main surface, 1 CCS byte per 256 B (ratio 1:256).
///
/// CCS byte values: 0 = uncompressed (the main surface holds the data; this
/// is the documented value, Mesa blorp_ccs_ambiguate).  Intel does not
/// document its compressed / clear encodings and no software decodes them
/// (Mesa and IGT only test "zero or not"), so the model uses its own:
/// CLEAR (the block reads as the surface's clear colour; main is stale) and
/// COMPRESSED (the block was written while compressed; the model keeps the
/// data in the main surface unchanged, i.e. an identity "compression").
module FakeGpu.RenderCcs

open FakeGpu.Ppgtt

let [<Literal>] Uncompressed = 0uy
let [<Literal>] Compressed = 0x11uy
let [<Literal>] Clear = 0xCCuy

/// GFX_AUX_TABLE_BASE_ADDR of the render engine.
let [<Literal>] AUX_TABLE_RCS = 0x4200

/// AUX-TT walker for one engine's address space.  `reg` reads an MMIO
/// register.  Lookups are cached per 64 KiB of main surface for the life
/// of the object (one draw / one sampler message batch).
type Ccs(mem: GtMem, space: Space, reg: int -> uint32, gen9: bool) =
    let tableBase =
        if gen9 then 0UL
        else ((uint64 (reg (AUX_TABLE_RCS + 4)) <<< 32) ||| uint64 (reg AUX_TABLE_RCS)) &&& 0xFFFF_FFFF_8000UL
    let buf = Array.zeroCreate<byte> 1
    let cache = System.Collections.Generic.Dictionary<uint64, uint64>()
    let mutable lastFault = ""
    member _.Gen9 = gen9
    member _.Enabled = gen9 || tableBase <> 0UL
    /// The last translation failure ("" when none): an invalid AUX-TT entry
    /// for a surface the guest marked compressed.
    member _.LastFault = lastFault
    /// VA of the CCS byte for main surface VA `va`, or 0 when the AUX-TT has
    /// no valid entry.
    member _.ByteVa(va: uint64) : uint64 =
        if tableBase = 0UL then 0UL
        else
        let page = va >>> 16
        let aux =
            match cache.TryGetValue page with
            | true, a -> a
            | _ ->
                let l3 = mem.Read64(space, tableBase + 8UL * ((va >>> 36) &&& 0xFFFUL))
                let a =
                    if l3 &&& 1UL = 0UL then (lastFault <- $"L3 entry for 0x{va:x} invalid"; 0UL)
                    else
                    let l2 = mem.Read64(space, (l3 &&& 0xFFFF_FFFF_8000UL) + 8UL * ((va >>> 24) &&& 0xFFFUL))
                    if l2 &&& 1UL = 0UL then (lastFault <- $"L2 entry for 0x{va:x} invalid"; 0UL)
                    else
                    let l1 = mem.Read64(space, (l2 &&& 0xFFFF_FFFF_E000UL) + 8UL * ((va >>> 16) &&& 0xFFUL))
                    if l1 &&& 1UL = 0UL then (lastFault <- $"L1 entry for 0x{va:x} invalid"; 0UL)
                    else l1 &&& 0xFFFF_FFFF_FF00UL
                cache.[page] <- a
                a
        if aux = 0UL then 0UL else aux + ((va &&& 0xFFFFUL) >>> 8)
    /// Byte address and bit shift. SKL PRM Vol 7, MCS Buffer for Render
    /// Target(s): LODs align to 128x64 pixels independently of main.
    /// Each Y-tiled CCS cache line covers 16x16 pairs of main cache lines.
    member this.Entry(s: RenderSurf.Surf, x: int, y: int, slice: int, lod: int, va: uint64) =
        if not gen9 then struct (this.ByteVa va, 0)
        else
            let mutable ox, oy = 0, 0
            if lod > 0 then
                oy <- (s.Height + 63) &&& ~~~63
                if lod > 1 then
                    ox <- (max 1 (s.Width >>> 1) + 127) &&& ~~~127
                    for level = 2 to lod - 1 do
                        oy <- oy + ((max 1 (s.Height >>> level) + 63) &&& ~~~63)
            let qpitch = int (s.Raw.[6] >>> 16) &&& 0x7fff
            let bx = (ox + s.XOff + x) * s.Fmt.Cpp / 32
            let by = (oy + s.YOff + y) / 4 + slice * qpitch
            let tile = (by / 128) * s.AuxPitch + bx / 128
            let line = (bx / 16 % 8) * 8 + by / 16 % 8
            let offset = tile * 4096 + line * 64 + (by % 16) * 4 + bx % 16 / 4
            struct (s.AuxBase + uint64 offset, (bx % 4) * 2)
    member _.State(struct (b, shift)) : byte =
        if b = 0UL || not (mem.Read(space, b, buf, 0, 1)) then Uncompressed
        elif not gen9 then buf.[0]
        else
            match (buf.[0] >>> shift) &&& 3uy with
            | 0uy -> Uncompressed
            | 3uy -> Clear
            | _ -> Compressed
    member _.SetState(struct (b, shift), v: byte) =
        if b <> 0UL then
            if gen9 then
                let code = if v = Clear then 3uy elif v = Compressed then 1uy else 0uy
                mem.Read(space, b, buf, 0, 1) |> ignore
                buf.[0] <- (buf.[0] &&& ~~~(3uy <<< shift)) ||| (code <<< shift)
            else buf.[0] <- v
            mem.Write(space, b, buf, 0, 1) |> ignore

/// Aux modes that use the CCS on Gen12 (AUX_CCS_D = 1, AUX_CCS_E = 5).
let usesCcs (auxMode: int) = auxMode = 1 || auxMode = 5

/// The surface's clear colour in its own format (the bytes a CLEAR block
/// stands for): the raw CLEAR_COLOR dwords at ClearValueAddr, sRGB-encoded
/// for sRGB formats, then packed.  Zero when the surface has no clear address.
let clearBytes (ccs: Ccs) (mem: GtMem) (space: Space) (s: RenderSurf.Surf) : byte[] =
    let f = s.Fmt
    let b = Array.zeroCreate<byte> 16
    if not (isNull f) && (ccs.Gen9 || s.ClearValueAddrEnable) then
        let cv =
            if ccs.Gen9 then s.Raw.[12..15]
            else Array.init 4 (fun i -> mem.Read32(space, s.ClearValueAddr + 4UL * uint64 i))
        if f.Srgb && not f.IsInt then
            for c in 0 .. 2 do
                cv.[c] <- System.BitConverter.SingleToUInt32Bits(RenderSurf.linearToSrgb (System.BitConverter.UInt32BitsToSingle cv.[c]))
        RenderSurf.encode f cv 0xF b 0
    b
