/// Pure-F# Windows Uniscribe (`usp10.dll`) inside `rbt_nt.dll`, backed directly by
/// `Rbt.Nt.DWrite` (`Rbt.OpenType` cmap/hmtx/glyf/kern)!
///
/// Implements all 7 Uniscribe exports (`ScriptItemize`, `ScriptShape`, `ScriptPlace`,
/// `ScriptLayout`, `ScriptBreak`, `ScriptGetLogicalWidths`, `ScriptFreeCache`) in
/// 100% pure F# (ZERO C production code!).
module Rbt.Nt.Usp10

open System.Runtime.InteropServices
open Rbt.Nt.D2dNativeMem
open Rbt.Nt.DWrite

let [<Literal>] private E_PENDING = -2147483638 // 0x8000000A

// ---- SCRIPT_CACHE (opaque pointer stored in caller's *psc) ------------------

type private ScriptCacheEntry =
    { Face: LoadedFontFace
      FontSize: float }

let private scriptCaches = ResizeArray<ScriptCacheEntry option>()
let [<Literal>] private CacheTagBase = 0x55535000L // 'USP\0'

let private ensureCache (psc: int64) : ScriptCacheEntry =
    if psc <> 0L then
        let cur = read64 psc
        let idx = int (cur - CacheTagBase) - 1
        if idx >= 0 && idx < scriptCaches.Count then
            match scriptCaches.[idx] with
            | Some e -> e
            | None ->
                let e = { Face = findFontFace "Arial" DWRITE_FONT_WEIGHT_NORMAL DWRITE_FONT_STYLE_NORMAL; FontSize = 14.0 }
                scriptCaches.[idx] <- Some e
                e
        else
            let e = { Face = findFontFace "Arial" DWRITE_FONT_WEIGHT_NORMAL DWRITE_FONT_STYLE_NORMAL; FontSize = 14.0 }
            scriptCaches.Add(Some e)
            write64 psc (CacheTagBase + int64 scriptCaches.Count)
            e
    else
        { Face = findFontFace "Arial" DWRITE_FONT_WEIGHT_NORMAL DWRITE_FONT_STYLE_NORMAL; FontSize = 14.0 }

// ---- 7 Uniscribe Exports ----------------------------------------------------

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_ScriptFreeCache")>]
let expScriptFreeCache (psc: int64) : int64 =
    if psc <> 0L then
        let cur = read64 psc
        let idx = int (cur - CacheTagBase) - 1
        if idx >= 0 && idx < scriptCaches.Count then
            scriptCaches.[idx] <- None
        write64 psc 0L
    int64 S_OK

/// `ScriptItemize(pwcInChars, cInChars, cMaxItems, psControl, psState, pItems, pcItems)`
/// Splits UTF-16 input into script runs (SCRIPT_ITEM = 8 bytes: int32 iCharPos + SCRIPT_ANALYSIS 4 bytes).
[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_ScriptItemize")>]
let expScriptItemize (pwcInChars: int64) (cInChars: int64) (cMaxItems: int64)
                     (_psControl: int64) (_psState: int64) (pItems: int64) (pcItems: int64) : int64 =
    let n = int cInChars
    let maxItems = int cMaxItems
    if pwcInChars = 0L || pItems = 0L || pcItems = 0L || n <= 0 || maxItems < 2 then int64 E_INVALIDARG
    else
        let isRtlChar (ch: int) = (ch >= 0x0590 && ch <= 0x08FF) || (ch >= 0xFB1D && ch <= 0xFDFF) || (ch >= 0xFE70 && ch <= 0xFEFF)
        let mutable itemCount = 0
        let mutable pos = 0
        while pos < n && itemCount < maxItems - 1 do
            let rtl = isRtlChar (readU16 (pwcInChars + int64 pos * 2L))
            let startPos = pos
            pos <- pos + 1
            while pos < n && isRtlChar (readU16 (pwcInChars + int64 pos * 2L)) = rtl do
                pos <- pos + 1
            let off = pItems + int64 itemCount * 8L
            write32 (off + 0L) startPos
            // SCRIPT_ANALYSIS: bits 0..9 = eScript (1=Latin, 2=Arabic/RTL), bit 10 = fRTL, bit 11 = fLayoutRTL, + 2 bytes SCRIPT_STATE
            let saWord = (if rtl then (2 ||| (1 <<< 10) ||| (1 <<< 11)) else 1)
            let stateWord = if rtl then 1 else 0 // uBidiLevel = 1 for RTL
            write16 (off + 4L) saWord
            write16 (off + 6L) stateWord
            itemCount <- itemCount + 1
        // Sentinel item at end with iCharPos = n
        let sentOff = pItems + int64 itemCount * 8L
        write32 (sentOff + 0L) n
        write32 (sentOff + 4L) 0
        write32 pcItems itemCount
        if pos < n then int64 E_OUTOFMEMORY else int64 S_OK

/// `ScriptShape(hdc, psc, pwcChars, cChars, cMaxGlyphs, psa, pwOutGlyphs, pwLogClust, psva, pcGlyphs)`
/// Shapes UTF-16 run into OpenType glyph IDs via `Rbt.Nt.DWrite.mapCodepointToGlyph`!
[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_ScriptShape")>]
let expScriptShape (_hdc: int64) (psc: int64) (pwcChars: int64) (cChars: int64) (cMaxGlyphs: int64)
                   (_psa: int64) (pwOutGlyphs: int64) (pwLogClust: int64) (psva: int64) (pcGlyphs: int64) : int64 =
    let n = int cChars
    let maxG = int cMaxGlyphs
    if pwcChars = 0L || pwOutGlyphs = 0L || pwLogClust = 0L || psva = 0L || pcGlyphs = 0L || n < 0 then int64 E_INVALIDARG
    elif maxG < n then int64 E_OUTOFMEMORY
    else
        let cache = ensureCache psc
        for i in 0 .. n - 1 do
            let ch = readU16 (pwcChars + int64 i * 2L)
            let gid = mapCodepointToGlyph cache.Face ch
            write16 (pwOutGlyphs + int64 i * 2L) gid
            write16 (pwLogClust + int64 i * 2L) i
            // SCRIPT_VISATTR (2 bytes): uJustification = 2 (blank) for space else 1, fClusterStart = 1 (bit 4)
            let va = (if ch = 32 then 2 else 1) ||| (1 <<< 4)
            write16 (psva + int64 i * 2L) va
        write32 pcGlyphs n
        int64 S_OK

/// `ScriptPlace(hdc, psc, pwGlyphs, cGlyphs, psva, psa, piAdvance, pGoffset, pABC)`
/// Computes OpenType glyph advances, offsets, and overall ABC widths!
[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_ScriptPlace")>]
let expScriptPlace (_hdc: int64) (psc: int64) (pwGlyphs: int64) (cGlyphs: int64)
                   (_psva: int64) (_psa: int64) (piAdvance: int64) (pGoffset: int64) (pABC: int64) : int64 =
    let n = int cGlyphs
    if pwGlyphs = 0L || piAdvance = 0L || n < 0 then int64 E_INVALIDARG
    else
        let cache = ensureCache psc
        let scale = cache.FontSize / float cache.Face.UnitsPerEm
        let mutable totalAdv = 0
        for i in 0 .. n - 1 do
            let gid = readU16 (pwGlyphs + int64 i * 2L)
            let advPx = max 1 (int (round (float (getGlyphAdvanceUnits cache.Face gid) * scale)))
            write32 (piAdvance + int64 i * 4L) advPx
            if pGoffset <> 0L then
                write32 (pGoffset + int64 i * 8L) 0
                write32 (pGoffset + int64 i * 8L + 4L) 0
            totalAdv <- totalAdv + advPx
        if pABC <> 0L then
            write32 (pABC + 0L) 0        // abcA
            write32 (pABC + 4L) totalAdv // abcB
            write32 (pABC + 8L) 0        // abcC
        int64 S_OK

/// `ScriptLayout(cRuns, pbLevel, piVisualToLogical, piLogicalToVisual)`
/// Standard UAX #9 L2 bidi run reordering by embedding level!
[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_ScriptLayout")>]
let expScriptLayout (cRuns: int64) (pbLevel: int64) (piVisualToLogical: int64) (piLogicalToVisual: int64) : int64 =
    let n = int cRuns
    if pbLevel = 0L || n < 0 then int64 E_INVALIDARG
    else
        let levels = Array.init n (fun i -> readU8 (pbLevel + int64 i))
        let v2l = Array.init n id
        let mutable maxLvl = 0
        for i in 0 .. n - 1 do
            if levels.[i] > maxLvl then maxLvl <- levels.[i]
        // Reverse contiguous spans at each level from maxLvl down to 1
        let mutable lvl = maxLvl
        while lvl >= 1 do
            let mutable i = 0
            while i < n do
                if levels.[v2l.[i]] >= lvl then
                    let start = i
                    while i < n && levels.[v2l.[i]] >= lvl do i <- i + 1
                    let mutable lo = start
                    let mutable hi = i - 1
                    while lo < hi do
                        let tmp = v2l.[lo]
                        v2l.[lo] <- v2l.[hi]
                        v2l.[hi] <- tmp
                        lo <- lo + 1
                        hi <- hi - 1
                else i <- i + 1
            lvl <- lvl - 1
        if piVisualToLogical <> 0L then
            for i in 0 .. n - 1 do write32 (piVisualToLogical + int64 i * 4L) v2l.[i]
        if piLogicalToVisual <> 0L then
            for vis in 0 .. n - 1 do
                write32 (piLogicalToVisual + int64 v2l.[vis] * 4L) vis
        int64 S_OK

/// `ScriptBreak(pwcChars, cChars, psa, psla)`
/// Populates 1-byte `SCRIPT_LOGATTR` per char (fSoftBreak=1, fWhiteSpace=2, fCharStop=4, fWordStop=8).
[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_ScriptBreak")>]
let expScriptBreak (pwcChars: int64) (cChars: int64) (_psa: int64) (psla: int64) : int64 =
    let n = int cChars
    if pwcChars = 0L || psla = 0L || n < 0 then int64 E_INVALIDARG
    else
        let isWs c = c = 0x20 || c = 0x09 || c = 0x0A || c = 0x0D
        for i in 0 .. n - 1 do
            let ch = readU16 (pwcChars + int64 i * 2L)
            let ws = isWs ch
            let prevWs = i = 0 || isWs (readU16 (pwcChars + int64 (i - 1) * 2L))
            let flags =
                4 // fCharStop
                ||| (if ws then 2 else 0) // fWhiteSpace
                ||| (if i > 0 && prevWs && not ws then 1 ||| 8 else 0) // fSoftBreak | fWordStop
                ||| (if i = 0 then 8 else 0)
            write8 (psla + int64 i) flags
        int64 S_OK

/// `ScriptGetLogicalWidths(psa, cChars, cGlyphs, piGlyphWidth, pwLogClust, psva, piDx)`
[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_ScriptGetLogicalWidths")>]
let expScriptGetLogicalWidths (_psa: int64) (cChars: int64) (cGlyphs: int64)
                              (piGlyphWidth: int64) (pwLogClust: int64) (_psva: int64) (piDx: int64) : int64 =
    let nc = int cChars
    let ng = int cGlyphs
    if piGlyphWidth = 0L || pwLogClust = 0L || piDx = 0L || nc < 0 || ng < 0 then int64 E_INVALIDARG
    else
        for i in 0 .. nc - 1 do
            let gi = readU16 (pwLogClust + int64 i * 2L)
            let w = if gi >= 0 && gi < ng then read32 (piGlyphWidth + int64 gi * 4L) else 0
            write32 (piDx + int64 i * 4L) w
        int64 S_OK
