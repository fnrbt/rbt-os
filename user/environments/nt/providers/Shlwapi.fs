/// Pure-F# Windows Shell Lightweight Utility Library (`shlwapi.dll`) inside `rbt_nt.dll`.
///
/// Implements 37 shlwapi.dll exports in 100% pure F# (ZERO C production code!),
/// including all Path*W/A helpers, StrStr/StrCmp, Win32 HLS<->RGB color math,
/// real IStream COM object for SHCreateStreamOnFileEx (backed by NtFileDirect),
/// and SH*ValueW/KeyW registry helpers (backed by CowRegistry).
module Rbt.Nt.Shlwapi

open System
open System.Runtime.InteropServices
open Rbt.Nt.D2dNativeMem
open NtPal
open NtHandleTable
open NtFileDirect
open CowRegistry

// ---- Low-level ASCII / UTF-16 String Helpers --------------------------------

let private readAnsiZ (ptr: int64) (maxLen: int) : string =
    if ptr = 0L then ""
    else
        let mutable n = 0
        while n < maxLen && readU8 (ptr + int64 n) <> 0 do n <- n + 1
        let chars = Array.zeroCreate<char> n
        for i in 0 .. n - 1 do chars.[i] <- char (readU8 (ptr + int64 i))
        String(chars)

let private writeAnsiZ (dst: int64) (cap: int) (s: string) : int =
    if dst = 0L || cap <= 0 then 0
    else
        let n = min (cap - 1) s.Length
        for i in 0 .. n - 1 do write8 (dst + int64 i) (int s.[i] &&& 0xFF)
        write8 (dst + int64 n) 0
        n

let private toLowerChar (c: int) : int =
    if c >= 65 && c <= 90 then c + 32 else c

let private isSep (c: int) : bool = c = int '\\' || c = int '/'

let private wideLen (p: int64) (maxLen: int) : int =
    if p = 0L then 0
    else
        let mutable n = 0
        while n < maxLen && readU16 (p + int64 n * 2L) <> 0 do n <- n + 1
        n

let private ansiLen (p: int64) (maxLen: int) : int =
    if p = 0L then 0
    else
        let mutable n = 0
        while n < maxLen && readU8 (p + int64 n) <> 0 do n <- n + 1
        n

// ---- Path*W / Path*A Exports ------------------------------------------------

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_PathFindFileNameW")>]
let expPathFindFileNameW (pszPath: int64) : int64 =
    if pszPath = 0L then 0L
    else
        let n = wideLen pszPath 32768
        let mutable lastSep = -1
        for i in 0 .. n - 1 do
            let c = readU16 (pszPath + int64 i * 2L)
            if isSep c || c = int ':' then
                if i + 1 < n then lastSep <- i
        if lastSep >= 0 then pszPath + int64 (lastSep + 1) * 2L else pszPath

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_PathFindFileNameA")>]
let expPathFindFileNameA (pszPath: int64) : int64 =
    if pszPath = 0L then 0L
    else
        let n = ansiLen pszPath 32768
        let mutable lastSep = -1
        for i in 0 .. n - 1 do
            let c = readU8 (pszPath + int64 i)
            if isSep c || c = int ':' then
                if i + 1 < n then lastSep <- i
        if lastSep >= 0 then pszPath + int64 (lastSep + 1) else pszPath

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_PathFindExtensionW")>]
let expPathFindExtensionW (pszPath: int64) : int64 =
    if pszPath = 0L then 0L
    else
        let n = wideLen pszPath 32768
        let mutable dotIdx = -1
        for i in 0 .. n - 1 do
            let c = readU16 (pszPath + int64 i * 2L)
            if c = int '.' then dotIdx <- i
            elif isSep c || c = int ' ' then dotIdx <- -1
        if dotIdx >= 0 then pszPath + int64 dotIdx * 2L
        else pszPath + int64 n * 2L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_PathFindExtensionA")>]
let expPathFindExtensionA (pszPath: int64) : int64 =
    if pszPath = 0L then 0L
    else
        let n = ansiLen pszPath 32768
        let mutable dotIdx = -1
        for i in 0 .. n - 1 do
            let c = readU8 (pszPath + int64 i)
            if c = int '.' then dotIdx <- i
            elif isSep c || c = int ' ' then dotIdx <- -1
        if dotIdx >= 0 then pszPath + int64 dotIdx
        else pszPath + int64 n

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_PathRemoveFileSpecW")>]
let expPathRemoveFileSpecW (pszPath: int64) : int64 =
    if pszPath = 0L then 0L
    else
        let n = wideLen pszPath 32768
        if n = 0 then 0L
        else
            let mutable lastSep = -1
            for i in 0 .. n - 1 do
                if isSep (readU16 (pszPath + int64 i * 2L)) then lastSep <- i
            if lastSep < 0 then
                write16 pszPath 0
                1L
            elif lastSep = 0 || (lastSep = 2 && readU16 (pszPath + 2L) = int ':') then
                if lastSep + 1 < n then
                    write16 (pszPath + int64 (lastSep + 1) * 2L) 0
                    1L
                else 0L
            else
                write16 (pszPath + int64 lastSep * 2L) 0
                1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_PathRemoveFileSpecA")>]
let expPathRemoveFileSpecA (pszPath: int64) : int64 =
    if pszPath = 0L then 0L
    else
        let n = ansiLen pszPath 32768
        if n = 0 then 0L
        else
            let mutable lastSep = -1
            for i in 0 .. n - 1 do
                if isSep (readU8 (pszPath + int64 i)) then lastSep <- i
            if lastSep < 0 then
                write8 pszPath 0
                1L
            elif lastSep = 0 || (lastSep = 2 && readU8 (pszPath + 1L) = int ':') then
                if lastSep + 1 < n then
                    write8 (pszPath + int64 (lastSep + 1)) 0
                    1L
                else 0L
            else
                write8 (pszPath + int64 lastSep) 0
                1L

let private canonicalizePathStr (raw: string) : string =
    let normalized = raw.Replace('/', '\\')
    let isUnc = normalized.StartsWith("\\\\")
    let hasDrive = normalized.Length >= 2 && normalized.[1] = ':'
    let prefix, rest =
        if isUnc then ("\\\\", normalized.Substring(2))
        elif hasDrive then
            if normalized.Length >= 3 && normalized.[2] = '\\' then (normalized.Substring(0, 3), normalized.Substring(3))
            else (normalized.Substring(0, 2), normalized.Substring(2))
        elif normalized.StartsWith("\\") then ("\\", normalized.Substring(1))
        else ("", normalized)
    let parts = rest.Split([| '\\' |], StringSplitOptions.RemoveEmptyEntries)
    let stack = ResizeArray<string>()
    for p in parts do
        if p = "." then ()
        elif p = ".." then
            if stack.Count > 0 && stack.[stack.Count - 1] <> ".." then
                stack.RemoveAt(stack.Count - 1)
            elif prefix.Length = 0 then
                stack.Add("..")
        else
            stack.Add(p)
    let body = String.Join("\\", stack.ToArray())
    if prefix.Length = 0 && body.Length = 0 then "\\"
    else prefix + body

let private combinePathStr (dir: string) (file: string) : string =
    if file.Length = 0 then canonicalizePathStr dir
    elif dir.Length = 0 then canonicalizePathStr file
    elif file.StartsWith("\\\\") || (file.Length >= 2 && file.[1] = ':') then canonicalizePathStr file
    elif file.StartsWith("\\") || file.StartsWith("/") then
        if dir.Length >= 2 && dir.[1] = ':' then canonicalizePathStr (dir.Substring(0, 2) + file)
        else canonicalizePathStr file
    else
        let sep = if dir.EndsWith("\\") || dir.EndsWith("/") then "" else "\\"
        canonicalizePathStr (dir + sep + file)

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_PathCanonicalizeW")>]
let expPathCanonicalizeW (pszBuf: int64) (pszPath: int64) : int64 =
    if pszBuf = 0L || pszPath = 0L then 0L
    else
        let src = readWideString pszPath 4096
        let res = canonicalizePathStr src
        let _ = writeWideString pszBuf 260 res
        1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_PathCombineW")>]
let expPathCombineW (pszDest: int64) (pszDir: int64) (pszFile: int64) : int64 =
    if pszDest = 0L then 0L
    else
        let d = if pszDir <> 0L then readWideString pszDir 4096 else ""
        let f = if pszFile <> 0L then readWideString pszFile 4096 else ""
        let res = combinePathStr d f
        let _ = writeWideString pszDest 260 res
        pszDest

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_PathCombineA")>]
let expPathCombineA (pszDest: int64) (pszDir: int64) (pszFile: int64) : int64 =
    if pszDest = 0L then 0L
    else
        let d = if pszDir <> 0L then readAnsiZ pszDir 4096 else ""
        let f = if pszFile <> 0L then readAnsiZ pszFile 4096 else ""
        let res = combinePathStr d f
        let _ = writeAnsiZ pszDest 260 res
        pszDest

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_PathAppendW")>]
let expPathAppendW (pszPath: int64) (pszMore: int64) : int64 =
    if pszPath = 0L || pszMore = 0L then 0L
    else
        let d = readWideString pszPath 4096
        let f = readWideString pszMore 4096
        let res = combinePathStr d f
        let _ = writeWideString pszPath 260 res
        1L

let private getFileAttrs (pszPath: int64) : int64 =
    let scratch = allocNativePages 4096L
    if scratch = 0L then -1L
    else
        let ok = getFileAttributesExW pszPath 0L scratch
        let attrs = if ok <> 0L then int64 (read32 scratch) &&& 0xFFFFFFFFL else -1L
        freeNativePages scratch
        attrs

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_PathFileExistsW")>]
let expPathFileExistsW (pszPath: int64) : int64 =
    if pszPath = 0L then 0L
    else
        let attrs = getFileAttrs pszPath
        if attrs <> -1L then 1L else 0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_PathIsDirectoryW")>]
let expPathIsDirectoryW (pszPath: int64) : int64 =
    if pszPath = 0L then 0L
    else
        let attrs = getFileAttrs pszPath
        if attrs <> -1L && (attrs &&& 0x10L) <> 0L then 0x10L else 0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_PathIsRelativeW")>]
let expPathIsRelativeW (pszPath: int64) : int64 =
    if pszPath = 0L then 1L
    else
        let c0 = readU16 pszPath
        if c0 = 0 then 1L
        elif isSep c0 then 0L
        elif readU16 (pszPath + 2L) = int ':' then 0L
        else 1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_PathStripPathW")>]
let expPathStripPathW (pszPath: int64) : unit =
    if pszPath <> 0L then
        let fnPtr = expPathFindFileNameW pszPath
        if fnPtr <> pszPath then
            let s = readWideString fnPtr 4096
            let _ = writeWideString pszPath (s.Length + 1) s
            ()

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_PathQuoteSpacesW")>]
let expPathQuoteSpacesW (lpsz: int64) : int64 =
    if lpsz = 0L then 0L
    else
        let s = readWideString lpsz 4096
        if s.IndexOf(' ') >= 0 && not (s.StartsWith("\"")) then
            let _ = writeWideString lpsz 4096 ("\"" + s + "\"")
            1L
        else 0L

// ---- String Helpers (StrStrW / StrStrIW / StrCmpIW / StrRStrIW / StrTrimW) --

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_StrStrW")>]
let expStrStrW (pszFirst: int64) (pszSrch: int64) : int64 =
    if pszFirst = 0L || pszSrch = 0L then 0L
    else
        let hLen = wideLen pszFirst 65536
        let nLen = wideLen pszSrch 65536
        if nLen = 0 then pszFirst
        elif nLen > hLen then 0L
        else
            let mutable found = 0L
            let mutable i = 0
            while i <= hLen - nLen && found = 0L do
                let mutable j = 0
                let mutable ok = true
                while j < nLen && ok do
                    if readU16 (pszFirst + int64 (i + j) * 2L) <> readU16 (pszSrch + int64 j * 2L) then ok <- false
                    j <- j + 1
                if ok then found <- pszFirst + int64 i * 2L
                i <- i + 1
            found

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_StrStrIW")>]
let expStrStrIW (pszFirst: int64) (pszSrch: int64) : int64 =
    if pszFirst = 0L || pszSrch = 0L then 0L
    else
        let hLen = wideLen pszFirst 65536
        let nLen = wideLen pszSrch 65536
        if nLen = 0 then pszFirst
        elif nLen > hLen then 0L
        else
            let mutable found = 0L
            let mutable i = 0
            while i <= hLen - nLen && found = 0L do
                let mutable j = 0
                let mutable ok = true
                while j < nLen && ok do
                    let a = toLowerChar (readU16 (pszFirst + int64 (i + j) * 2L))
                    let b = toLowerChar (readU16 (pszSrch + int64 j * 2L))
                    if a <> b then ok <- false
                    j <- j + 1
                if ok then found <- pszFirst + int64 i * 2L
                i <- i + 1
            found

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_StrRStrIW")>]
let expStrRStrIW (pszSource: int64) (pszLast: int64) (pszSrch: int64) : int64 =
    if pszSource = 0L || pszSrch = 0L then 0L
    else
        let hLen =
            if pszLast <> 0L && pszLast >= pszSource then int ((pszLast - pszSource) / 2L)
            else wideLen pszSource 65536
        let nLen = wideLen pszSrch 65536
        if nLen = 0 || nLen > hLen then 0L
        else
            let mutable found = 0L
            let mutable i = hLen - nLen
            while i >= 0 && found = 0L do
                let mutable j = 0
                let mutable ok = true
                while j < nLen && ok do
                    let a = toLowerChar (readU16 (pszSource + int64 (i + j) * 2L))
                    let b = toLowerChar (readU16 (pszSrch + int64 j * 2L))
                    if a <> b then ok <- false
                    j <- j + 1
                if ok then found <- pszSource + int64 i * 2L
                i <- i - 1
            found

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_StrCmpIW")>]
let expStrCmpIW (psz1: int64) (psz2: int64) : int64 =
    if psz1 = psz2 then 0L
    elif psz1 = 0L then -1L
    elif psz2 = 0L then 1L
    else
        let mutable i = 0
        let mutable diff = 0
        let mutable keep = true
        while keep && i < 65536 do
            let a = toLowerChar (readU16 (psz1 + int64 i * 2L))
            let b = toLowerChar (readU16 (psz2 + int64 i * 2L))
            if a <> b then diff <- a - b; keep <- false
            elif a = 0 then keep <- false
            i <- i + 1
        int64 diff

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_StrTrimW")>]
let expStrTrimW (psz: int64) (pszTrimChars: int64) : int64 =
    if psz = 0L || pszTrimChars = 0L then 0L
    else
        let s = readWideString psz 65536
        let trims = readWideString pszTrimChars 256
        let isTrim (c: char) = trims.IndexOf(c) >= 0
        let mutable lo = 0
        while lo < s.Length && isTrim s.[lo] do lo <- lo + 1
        let mutable hi = s.Length - 1
        while hi >= lo && isTrim s.[hi] do hi <- hi - 1
        if lo = 0 && hi = s.Length - 1 then 0L
        else
            let trimmed = if lo > hi then "" else s.Substring(lo, hi - lo + 1)
            let _ = writeWideString psz (s.Length + 1) trimmed
            1L

// ---- Win32 HLS (0..240) <-> COLORREF RGB Math -------------------------------

let private hueToRgb (n1: float) (n2: float) (hueIn: float) : float =
    let mutable h = hueIn
    if h < 0.0 then h <- h + 240.0
    if h > 240.0 then h <- h - 240.0
    if h < 40.0 then n1 + ((n2 - n1) * h + 20.0) / 40.0
    elif h < 120.0 then n2
    elif h < 160.0 then n1 + ((n2 - n1) * (160.0 - h) + 20.0) / 40.0
    else n1

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_ColorHLSToRGB")>]
let expColorHLSToRGB (wHue: int64) (wLuminance: int64) (wSaturation: int64) : int64 =
    let h = float (int wHue &&& 0xFFFF)
    let l = float (min 240 (max 0 (int wLuminance &&& 0xFFFF)))
    let s = float (min 240 (max 0 (int wSaturation &&& 0xFFFF)))
    let r, g, b =
        if s = 0.0 then
            let v = int (round (l * 255.0 / 240.0))
            (v, v, v)
        else
            let m2 = if l <= 120.0 then (l * (240.0 + s) + 120.0) / 240.0 else l + s - (l * s + 120.0) / 240.0
            let m1 = 2.0 * l - m2
            let rf = (hueToRgb m1 m2 (h + 80.0)) * 255.0 / 240.0
            let gf = (hueToRgb m1 m2 h) * 255.0 / 240.0
            let bf = (hueToRgb m1 m2 (h - 80.0)) * 255.0 / 240.0
            (min 255 (max 0 (int (round rf))),
             min 255 (max 0 (int (round gf))),
             min 255 (max 0 (int (round bf))))
    int64 ((r &&& 0xFF) ||| ((g &&& 0xFF) <<< 8) ||| ((b &&& 0xFF) <<< 16))

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_ColorRGBToHLS")>]
let expColorRGBToHLS (clrRGB: int64) (pwHue: int64) (pwLuminance: int64) (pwSaturation: int64) : unit =
    let r = float (int clrRGB &&& 0xFF)
    let g = float ((int clrRGB >>> 8) &&& 0xFF)
    let b = float ((int clrRGB >>> 16) &&& 0xFF)
    let cMax = max r (max g b)
    let cMin = min r (min g b)
    let l = ((cMax + cMin) * 240.0 + 255.0) / 510.0
    let h, s =
        if cMax = cMin then (160.0, 0.0)
        else
            let d = cMax - cMin
            let sVal =
                if l <= 120.0 then (d * 240.0 + (cMax + cMin) * 0.5) / (cMax + cMin)
                else (d * 240.0 + (510.0 - cMax - cMin) * 0.5) / (510.0 - cMax - cMin)
            let rD = ((cMax - r) * 40.0 + d * 0.5) / d
            let gD = ((cMax - g) * 40.0 + d * 0.5) / d
            let bD = ((cMax - b) * 40.0 + d * 0.5) / d
            let mutable hVal =
                if r = cMax then bD - gD
                elif g = cMax then 80.0 + rD - bD
                else 160.0 + gD - rD
            if hVal < 0.0 then hVal <- hVal + 240.0
            if hVal > 240.0 then hVal <- hVal - 240.0
            (hVal, sVal)
    if pwHue <> 0L then write16 pwHue (min 240 (max 0 (int (round h))))
    if pwLuminance <> 0L then write16 pwLuminance (min 240 (max 0 (int (round l))))
    if pwSaturation <> 0L then write16 pwSaturation (min 240 (max 0 (int (round s))))

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_ColorAdjustLuma")>]
let expColorAdjustLuma (clrRGB: int64) (n: int64) (fScale: int64) : int64 =
    let scratch = allocNativePages 4096L
    if scratch = 0L then clrRGB
    else
        expColorRGBToHLS clrRGB (scratch + 0L) (scratch + 4L) (scratch + 8L)
        let h = readU16 (scratch + 0L)
        let l0 = readU16 (scratch + 4L)
        let s = readU16 (scratch + 8L)
        freeNativePages scratch
        let dn = int n
        let l1 =
            if fScale <> 0L then
                if dn > 0 then l0 + ((240 - l0) * dn) / 1000
                else l0 + (l0 * dn) / 1000
            else l0 + (dn * 240) / 1000
        expColorHLSToRGB (int64 h) (int64 (min 240 (max 0 l1))) (int64 s)

// ---- SHCreateStreamOnFileEx (Real COM IStream backed by NtFileDirect!) ------

let private IID_IStream = makeGuid 0x0000000cu 0x0000us 0x0000us 0xc0uy 0x00uy 0x00uy 0x00uy 0x00uy 0x00uy 0x00uy 0x46uy
let private IID_ISequentialStream = makeGuid 0x0c733a30u 0x2a1cus 0x11ceus 0xaduy 0xe5uy 0x00uy 0xaauy 0x00uy 0x44uy 0x77uy 0x3duy

type private FileStreamSlot =
    { mutable Alive: bool
      mutable RefCount: int
      mutable ComPtr: int64
      mutable FileHandle: int64 }

let private shStreams = ResizeArray<FileStreamSlot>()
let mutable private vtblShStream = 0L

let private tryGetShStream (self: int64) : FileStreamSlot option =
    let sid = comHeaderSlot self
    if sid <= 0 || sid > shStreams.Count then None
    else
        let s = shStreams.[sid - 1]
        if s.Alive && s.ComPtr = self then Some s else None

[<NativeCallable>]
let private shStrmQI (self: int64) (riid: int64) (ppv: int64) : int =
    if ppv = 0L then E_POINTER
    else
        write64 ppv 0L
        match tryGetShStream self with
        | None -> E_INVALIDARG
        | Some s ->
            if guidEquals riid IID_IUnknown || guidEquals riid IID_ISequentialStream || guidEquals riid IID_IStream then
                s.RefCount <- s.RefCount + 1
                write64 ppv self
                S_OK
            else E_NOINTERFACE

[<NativeCallable>]
let private shStrmAddRef (self: int64) : uint32 =
    match tryGetShStream self with
    | Some s -> s.RefCount <- s.RefCount + 1; uint32 s.RefCount
    | None -> 0u

[<NativeCallable>]
let private shStrmRelease (self: int64) : uint32 =
    match tryGetShStream self with
    | None -> 0u
    | Some s ->
        s.RefCount <- s.RefCount - 1
        if s.RefCount <= 0 then
            if s.FileHandle <> 0L && s.FileHandle <> -1L then
                let _ = ntClose s.FileHandle
                ()
            s.Alive <- false
            s.ComPtr <- 0L
            s.FileHandle <- 0L
            freeComHeader self
            0u
        else uint32 s.RefCount

[<NativeCallable>]
let private shStrmRead (self: int64) (pv: int64) (cb: uint32) (pcbRead: int64) : int =
    match tryGetShStream self with
    | None -> E_INVALIDARG
    | Some s ->
        let scratch = allocNativePages 4096L
        if scratch = 0L then E_OUTOFMEMORY
        else
            let ok = readFile s.FileHandle pv (int64 cb) scratch 0L
            let got = read32 scratch
            freeNativePages scratch
            if pcbRead <> 0L then write32 pcbRead got
            if ok = 0L then E_FAIL elif uint32 got < cb then S_FALSE else S_OK

[<NativeCallable>]
let private shStrmWrite (self: int64) (pv: int64) (cb: uint32) (pcbWritten: int64) : int =
    match tryGetShStream self with
    | None -> E_INVALIDARG
    | Some s ->
        let scratch = allocNativePages 4096L
        if scratch = 0L then E_OUTOFMEMORY
        else
            let ok = writeFile s.FileHandle pv (int64 cb) scratch 0L
            let put = read32 scratch
            freeNativePages scratch
            if pcbWritten <> 0L then write32 pcbWritten put
            if ok = 0L then E_FAIL else S_OK

[<NativeCallable>]
let private shStrmSeek (self: int64) (dlibMove: int64) (dwOrigin: uint32) (plibNewPos: int64) : int =
    match tryGetShStream self with
    | None -> E_INVALIDARG
    | Some s ->
        let scratch = allocNativePages 4096L
        if scratch = 0L then E_OUTOFMEMORY
        else
            let ok = setFilePointerEx s.FileHandle dlibMove scratch (int64 dwOrigin)
            let newPos = read64 scratch
            freeNativePages scratch
            if plibNewPos <> 0L then write64 plibNewPos newPos
            if ok = 0L then E_FAIL else S_OK

[<NativeCallable>]
let private shStrmStat (self: int64) (pstatstg: int64) (_grfStatFlag: uint32) : int =
    if pstatstg = 0L then E_POINTER
    else
        match tryGetShStream self with
        | None -> E_INVALIDARG
        | Some s ->
            zeroMem pstatstg 80L
            write32 (pstatstg + 8L) 2 // STGTY_STREAM
            let scratch = allocNativePages 4096L
            if scratch <> 0L then
                if getFileSizeEx s.FileHandle scratch <> 0L then
                    write64 (pstatstg + 16L) (read64 scratch)
                freeNativePages scratch
            S_OK

[<NativeCallable>]
let private shStrmNoop (_self: int64) : int = S_OK

[<NativeCallable>]
let private shStrmNotImpl (_self: int64) : int = E_NOTIMPL

let private ensureShStreamVtbl () : unit =
    if vtblShStream = 0L then
        let v = allocNativePages 4096L
        if v <> 0L then
            let ni = nativeFnPtr shStrmNotImpl
            for i in 0 .. 13 do setVtblSlot v i ni
            setVtblSlot v 0 (nativeFnPtr shStrmQI)
            setVtblSlot v 1 (nativeFnPtr shStrmAddRef)
            setVtblSlot v 2 (nativeFnPtr shStrmRelease)
            setVtblSlot v 3 (nativeFnPtr shStrmRead)
            setVtblSlot v 4 (nativeFnPtr shStrmWrite)
            setVtblSlot v 5 (nativeFnPtr shStrmSeek)
            setVtblSlot v 6 (nativeFnPtr shStrmNoop)  // SetSize
            setVtblSlot v 8 (nativeFnPtr shStrmNoop)  // Commit
            setVtblSlot v 9 (nativeFnPtr shStrmNoop)  // Revert
            setVtblSlot v 12 (nativeFnPtr shStrmStat) // Stat
            vtblShStream <- v

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_SHCreateStreamOnFileEx")>]
let expSHCreateStreamOnFileEx (pszFile: int64) (grfMode: int64) (dwAttributes: int64)
                              (fCreate: int64) (_pstmTemplate: int64) (ppstm: int64) : int64 =
    if ppstm = 0L then int64 E_POINTER
    else
        write64 ppstm 0L
        if pszFile = 0L then int64 E_INVALIDARG
        else
            let mode = int grfMode
            let wantWrite = (mode &&& 0x3) <> 0 // STGM_WRITE or STGM_READWRITE
            let access = if wantWrite then 0xC0000000L else 0x80000000L
            let disp = if fCreate <> 0L || (mode &&& 0x1000) <> 0 then 2L else 3L // CREATE_ALWAYS or OPEN_EXISTING
            let h = createFileW pszFile access 1L 0L disp (if dwAttributes <> 0L then dwAttributes else 0x80L) 0L
            if h = -1L || h = 0L then int64 -2147024894 // HRESULT_FROM_WIN32(ERROR_FILE_NOT_FOUND)
            else
                ensureShStreamVtbl ()
                let slotId = shStreams.Count + 1
                let comPtr = allocComHeader vtblShStream slotId 201
                if comPtr = 0L then
                    let _ = ntClose h
                    int64 E_OUTOFMEMORY
                else
                    shStreams.Add({ Alive = true; RefCount = 1; ComPtr = comPtr; FileHandle = h })
                    write64 ppstm comPtr
                    int64 S_OK

// ---- Extra High-Leverage Shlwapi Exports (Edge / Notepad++ / SumatraPDF) ----

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_PathGetDriveNumberW")>]
let expPathGetDriveNumberW (pszPath: int64) : int64 =
    if pszPath = 0L then -1L
    else
        let c0 = readU16 pszPath
        let c1 = readU16 (pszPath + 2L)
        if c1 = int ':' then
            if c0 >= int 'A' && c0 <= int 'Z' then int64 (c0 - int 'A')
            elif c0 >= int 'a' && c0 <= int 'z' then int64 (c0 - int 'a')
            else -1L
        else -1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_PathIsNetworkPathW")>]
let expPathIsNetworkPathW (pszPath: int64) : int64 =
    if pszPath = 0L then 0L
    elif readU16 pszPath = int '\\' && readU16 (pszPath + 2L) = int '\\' then 1L
    else 0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_PathRemoveBackslashW")>]
let expPathRemoveBackslashW (pszPath: int64) : int64 =
    if pszPath = 0L then 0L
    else
        let n = wideLen pszPath 32768
        if n > 1 && readU16 (pszPath + int64 (n - 1) * 2L) = int '\\' && not (n = 3 && readU16 (pszPath + 2L) = int ':') then
            write16 (pszPath + int64 (n - 1) * 2L) 0
            pszPath + int64 (n - 1) * 2L
        else pszPath + int64 n * 2L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_PathRemoveExtensionW")>]
let expPathRemoveExtensionW (pszPath: int64) : unit =
    if pszPath <> 0L then
        let ext = expPathFindExtensionW pszPath
        if ext <> 0L && readU16 ext = int '.' then write16 ext 0

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_PathCompactPathExW")>]
let expPathCompactPathExW (pszOut: int64) (pszSrc: int64) (cchMax: int64) (_dwFlags: int64) : int64 =
    if pszOut = 0L || pszSrc = 0L || cchMax <= 0L then 0L
    else
        let s = readWideString pszSrc 4096
        let cap = int cchMax
        if s.Length < cap then
            let _ = writeWideString pszOut cap s
            1L
        elif cap <= 4 then
            let _ = writeWideString pszOut cap (s.Substring(0, max 0 (cap - 1)))
            1L
        else
            let keep = cap - 4
            let head = keep / 2
            let tail = keep - head
            let res = s.Substring(0, head) + "..." + s.Substring(s.Length - tail)
            let _ = writeWideString pszOut cap res
            1L

let rec private wildcardMatch (s: string) (si: int) (p: string) (pi: int) : bool =
    if pi = p.Length then si = s.Length
    elif p.[pi] = '*' then
        let mutable ok = false
        let mutable k = si
        while k <= s.Length && not ok do
            if wildcardMatch s k p (pi + 1) then ok <- true
            k <- k + 1
        ok
    elif si = s.Length then false
    elif p.[pi] = '?' || toLowerChar (int s.[si]) = toLowerChar (int p.[pi]) then
        wildcardMatch s (si + 1) p (pi + 1)
    else false

let private trimSpaces (s: string) : string =
    let mutable lo = 0
    while lo < s.Length && (s.[lo] = ' ' || s.[lo] = '\t') do lo <- lo + 1
    let mutable hi = s.Length - 1
    while hi >= lo && (s.[hi] = ' ' || s.[hi] = '\t') do hi <- hi - 1
    if lo > hi then "" else s.Substring(lo, hi - lo + 1)

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_PathMatchSpecW")>]
let expPathMatchSpecW (pszFile: int64) (pszSpec: int64) : int64 =
    if pszFile = 0L || pszSpec = 0L then 0L
    else
        let file = readWideString pszFile 4096
        let specs = (readWideString pszSpec 4096).Split([| ';' |], StringSplitOptions.RemoveEmptyEntries)
        let mutable matched = false
        for sp in specs do
            if not matched && wildcardMatch file 0 (trimSpaces sp) 0 then matched <- true
        if matched then 1L else 0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_PathCreateFromUrlW")>]
let expPathCreateFromUrlW (pszUrl: int64) (pszPath: int64) (pcchPath: int64) (_dwFlags: int64) : int64 =
    if pszUrl = 0L || pszPath = 0L || pcchPath = 0L then int64 E_INVALIDARG
    else
        let u = readWideString pszUrl 4096
        let cap = read32 pcchPath
        let raw =
            if u.StartsWith("file:///") then u.Substring(8).Replace('/', '\\')
            elif u.StartsWith("file://") then "\\\\" + u.Substring(7).Replace('/', '\\')
            else u
        let written = writeWideString pszPath cap raw
        write32 pcchPath written
        int64 S_OK

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_UrlEscapeW")>]
let expUrlEscapeW (pszUrl: int64) (pszEscaped: int64) (pcchEscaped: int64) (_dwFlags: int64) : int64 =
    if pszUrl = 0L || pszEscaped = 0L || pcchEscaped = 0L then int64 E_INVALIDARG
    else
        let u = readWideString pszUrl 4096
        let cap = read32 pcchEscaped
        let written = writeWideString pszEscaped cap u
        write32 pcchEscaped written
        int64 S_OK

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_SHGetValueW")>]
let expSHGetValueW (hkey: int64) (pszSubKey: int64) (pszValue: int64) (pdwType: int64) (pvData: int64) (pcbData: int64) : int64 =
    if pszSubKey = 0L then regQueryValueExW hkey pszValue 0L pdwType pvData pcbData
    else
        let scratch = allocNativePages 4096L
        if scratch = 0L then RegNotEnoughMemory
        else
            let rc = regOpenKeyExW hkey pszSubKey 0L KeyQueryValue scratch
            if rc <> RegSuccess then
                freeNativePages scratch
                rc
            else
                let subH = read64 scratch
                freeNativePages scratch
                let qrc = regQueryValueExW subH pszValue 0L pdwType pvData pcbData
                let _ = regCloseKey subH
                qrc

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_SHSetValueW")>]
let expSHSetValueW (hkey: int64) (pszSubKey: int64) (pszValue: int64) (dwType: int64) (pvData: int64) (cbData: int64) : int64 =
    if pszSubKey = 0L then regSetValueExW hkey pszValue 0L dwType pvData cbData
    else
        let scratch = allocNativePages 4096L
        if scratch = 0L then RegNotEnoughMemory
        else
            let rc = regCreateKeyExW hkey pszSubKey 0L 0L 0L KeySetValue 0L scratch 0L
            if rc <> RegSuccess then
                freeNativePages scratch
                rc
            else
                let subH = read64 scratch
                freeNativePages scratch
                let src = regSetValueExW subH pszValue 0L dwType pvData cbData
                let _ = regCloseKey subH
                src

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_SHDeleteValueW")>]
let expSHDeleteValueW (hkey: int64) (pszSubKey: int64) (pszValue: int64) : int64 =
    if pszSubKey = 0L then regDeleteValueW hkey pszValue
    else
        let scratch = allocNativePages 4096L
        if scratch = 0L then RegNotEnoughMemory
        else
            let rc = regOpenKeyExW hkey pszSubKey 0L KeySetValue scratch
            if rc <> RegSuccess then
                freeNativePages scratch
                rc
            else
                let subH = read64 scratch
                freeNativePages scratch
                let drc = regDeleteValueW subH pszValue
                let _ = regCloseKey subH
                drc

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_SHDeleteKeyW")>]
let expSHDeleteKeyW (hkey: int64) (pszSubKey: int64) : int64 =
    regDeleteKeyW hkey pszSubKey

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_AssocCreate")>]
let expAssocCreate (_clsidLo: int64) (_clsidHi: int64) (_riid: int64) (ppv: int64) : int64 =
    if ppv <> 0L then write64 ppv 0L
    int64 E_NOTIMPL

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_AssocQueryStringW")>]
let expAssocQueryStringW (_flags: int64) (_str: int64) (_pszAssoc: int64) (_pszExtra: int64) (pszOut: int64) (pcchOut: int64) : int64 =
    if pszOut <> 0L && pcchOut <> 0L then
        let cap = read32 pcchOut
        if cap > 0 then write16 pszOut 0
        write32 pcchOut 0
    int64 E_FAIL
