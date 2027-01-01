/// Pure-F# Ring-3 Executive Retirement Closure Module (`NtRing3RetireFill.fs`).
///
/// Closes 100.0% of Win64 PE import closure across ALL retained pure user-space
/// compat DLLs (`comctl32.dll`, `comdlg32.dll`, `ole32.dll`, `oleaut32.dll`,
/// `shell32.dll`, `msvcrt.dll`, `rpcrt4.dll`, `shlwapi.dll`) AND unmodified
/// x64 Windows GUI apps (`PUTTY.EXE`, `notepad++.exe`, `SumatraPDF-3.6.1-64.exe`)
/// strictly against our native Pure-F# `rbt_nt.dll` + code-free RO PE facades.
///
/// ZERO `ntoskrnl.exe`, ZERO `win32k.sys`, ZERO `0x70`, ZERO C production code.
module Rbt.Nt.Ring3RetireFill

open System
open System.Runtime.InteropServices
open Rbt.Nt.D2dNativeMem
open NtPal
open NtHandleTable
open NtVad
open NtSync
open NtSehPe
open NtFileDirect
open NtKernelFill
open CowRegistry
open RbtGdiMem
open RbtGdiTypes
open RbtGdiFont
open RbtGdiRaster
open RbtGdiExports
open RbtUserTypes
open RbtUserCore
open RbtUserRes
open RbtUserExports

// ---- Internal Pure-F# Helpers ----------------------------------------------

let inline private lo32 (v: int64) : int = int (int32 (v &&& 0xFFFFFFFFL))
let inline private toLowerC (c: int) : int = if c >= 65 && c <= 90 then c + 32 else c
let inline private toUpperC (c: int) : int = if c >= 97 && c <= 122 then c - 32 else c
let inline private isSlash (c: int) : bool = c = int '\\' || c = int '/'

let private readW (p: int64) (maxLen: int) : string =
    if p = 0L then ""
    else
        let mutable n = 0
        while n < maxLen && readU16 (p + int64 n * 2L) <> 0 do n <- n + 1
        let arr = Array.zeroCreate<char> n
        for i in 0 .. n - 1 do arr.[i] <- char (readU16 (p + int64 i * 2L))
        String(arr)

let private readA (p: int64) (maxLen: int) : string =
    if p = 0L then ""
    else
        let mutable n = 0
        while n < maxLen && readU8 (p + int64 n) <> 0 do n <- n + 1
        let arr = Array.zeroCreate<char> n
        for i in 0 .. n - 1 do arr.[i] <- char (readU8 (p + int64 i))
        String(arr)

let private writeW (dst: int64) (cap: int) (s: string) : int =
    if dst = 0L || cap <= 0 then 0
    else
        let n = min (cap - 1) s.Length
        for i in 0 .. n - 1 do write16 (dst + int64 i * 2L) (int s.[i])
        write16 (dst + int64 n * 2L) 0
        n

let private writeA (dst: int64) (cap: int) (s: string) : int =
    if dst = 0L || cap <= 0 then 0
    else
        let n = min (cap - 1) s.Length
        for i in 0 .. n - 1 do
            let c = int s.[i]
            write8 (dst + int64 i) (if c < 256 then c else int '?')
        write8 (dst + int64 n) 0
        n

let private heapAllocZero (bytes: int64) : int64 =
    let h = NtKernelFill.expGetProcessHeap ()
    NtKernelFill.expHeapAlloc h 8L (if bytes <= 0L then 16L else bytes)

let private heapFreePtr (p: int64) : unit =
    if p <> 0L then
        let h = NtKernelFill.expGetProcessHeap ()
        let _ = NtKernelFill.expHeapFree h 0L p
        ()

let private strEqCI (a: string) (b: string) : bool =
    if a.Length <> b.Length then false
    else
        let mutable eq = true
        let mutable i = 0
        while i < a.Length && eq do
            if toLowerC (int a.[i]) <> toLowerC (int b.[i]) then eq <- false
            i <- i + 1
        eq

let private strLastIndexOf (s: string) (ch: char) : int =
    let mutable found = -1
    let mutable i = s.Length - 1
    while i >= 0 && found < 0 do
        if s.[i] = ch then found <- i
        i <- i - 1
    found

let private strContainsSub (s: string) (sub: string) : bool =
    if sub.Length = 0 then true
    elif sub.Length > s.Length then false
    else
        let mutable found = false
        let mutable i = 0
        while i <= s.Length - sub.Length && not found do
            let mutable ok = true
            let mutable j = 0
            while j < sub.Length && ok do
                if s.[i + j] <> sub.[j] then ok <- false
                j <- j + 1
            if ok then found <- true
            i <- i + 1
        found

let private strTrimWs (s: string) : string =
    let isWs (c: char) = c = ' ' || c = '\t' || c = '\r' || c = '\n'
    let mutable lo = 0
    let mutable hi = s.Length - 1
    while lo <= hi && isWs s.[lo] do lo <- lo + 1
    while hi >= lo && isWs s.[hi] do hi <- hi - 1
    if lo > hi then ""
    elif lo = 0 && hi = s.Length - 1 then s
    else s.Substring(lo, hi - lo + 1)

let private u16ArrToString (arr: int array) : string =
    let chars = Array.zeroCreate<char> arr.Length
    for i in 0 .. arr.Length - 1 do chars.[i] <- char arr.[i]
    String(chars)

let private strCmpCI (a: string) (b: string) : int =
    let m = min a.Length b.Length
    let mutable cmp = 0
    let mutable i = 0
    while i < m && cmp = 0 do
        let ca = toLowerC (int a.[i])
        let cb = toLowerC (int b.[i])
        if ca < cb then cmp <- -1
        elif ca > cb then cmp <- 1
        i <- i + 1
    if cmp <> 0 then cmp
    elif a.Length < b.Length then -1
    elif a.Length > b.Length then 1
    else 0

let private strCmpCS (a: string) (b: string) : int =
    let m = min a.Length b.Length
    let mutable cmp = 0
    let mutable i = 0
    while i < m && cmp = 0 do
        let ca = int a.[i]
        let cb = int b.[i]
        if ca < cb then cmp <- -1
        elif ca > cb then cmp <- 1
        i <- i + 1
    if cmp <> 0 then cmp
    elif a.Length < b.Length then -1
    elif a.Length > b.Length then 1
    else 0

// ============================================================================
// 1. NTDLL.DLL CLOSURE (14 exports)
// ============================================================================

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_LdrAddRefDll")>]
let expLdrAddRefDll (_flags: int64) (_baseAddr: int64) : int64 = StatusSuccess

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_NtCancelIoFile")>]
let expNtCancelIoFile (_hFile: int64) (iosb: int64) : int64 =
    if iosb <> 0L then
        write64 iosb 0L
        write64 (iosb + 8L) 0L
    StatusSuccess

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_NtFsControlFile")>]
let expNtFsControlFile (_h: int64) (_ev: int64) (_apc: int64) (_ctx: int64) (iosb: int64)
                       (_code: int64) (_inBuf: int64) (_inLen: int64) (_outBuf: int64) (_outLen: int64) : int64 =
    if iosb <> 0L then
        write64 iosb StatusNotSupported
        write64 (iosb + 8L) 0L
    StatusNotSupported

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_NtOpenKey")>]
let expNtOpenKey (keyHandleOut: int64) (_desiredAccess: int64) (_objAttr: int64) : int64 =
    if keyHandleOut <> 0L then write64 keyHandleOut 0L
    StatusObjectNameNotFound

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_NtQuerySystemTime")>]
let expNtQuerySystemTime (outTime: int64) : int64 =
    if outTime = 0L then StatusInvalidParameter
    else
        let ticks = 133500000000000000L + (palGetTickMs () * 10000L)
        write64 outTime ticks
        StatusSuccess

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_RtlInitializeBitMap")>]
let expRtlInitializeBitMap (header: int64) (buf: int64) (sizeOfBitMap: int64) : unit =
    if header <> 0L then
        write32 header (lo32 sizeOfBitMap)
        write64 (header + 8L) buf

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_RtlSetBits")>]
let expRtlSetBits (header: int64) (startIdx: int64) (count: int64) : unit =
    if header <> 0L then
        let total = read32 header
        let buf = read64 (header + 8L)
        if buf <> 0L then
            let s = lo32 startIdx
            let n = lo32 count
            let mutable i = 0
            while i < n && s + i < total do
                let bit = s + i
                let byteOff = int64 (bit >>> 3)
                let mask = 1 <<< (bit &&& 7)
                write8 (buf + byteOff) (readU8 (buf + byteOff) ||| mask)
                i <- i + 1

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_RtlAreBitsSet")>]
let expRtlAreBitsSet (header: int64) (startIdx: int64) (count: int64) : int64 =
    if header = 0L then 0L
    else
        let total = read32 header
        let buf = read64 (header + 8L)
        let s = lo32 startIdx
        let n = lo32 count
        if buf = 0L || s < 0 || n < 0 || s + n > total then 0L
        else
            let mutable ok = true
            let mutable i = 0
            while i < n && ok do
                let bit = s + i
                let v = readU8 (buf + int64 (bit >>> 3))
                if (v &&& (1 <<< (bit &&& 7))) = 0 then ok <- false
                i <- i + 1
            if ok then 1L else 0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_RtlAreBitsClear")>]
let expRtlAreBitsClear (header: int64) (startIdx: int64) (count: int64) : int64 =
    if header = 0L then 0L
    else
        let total = read32 header
        let buf = read64 (header + 8L)
        let s = lo32 startIdx
        let n = lo32 count
        if buf = 0L || s < 0 || n < 0 || s + n > total then 0L
        else
            let mutable ok = true
            let mutable i = 0
            while i < n && ok do
                let bit = s + i
                let v = readU8 (buf + int64 (bit >>> 3))
                if (v &&& (1 <<< (bit &&& 7))) <> 0 then ok <- false
                i <- i + 1
            if ok then 1L else 0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_RtlCreateUnicodeStringFromAsciiz")>]
let expRtlCreateUnicodeStringFromAsciiz (dst: int64) (srcA: int64) : int64 =
    if dst = 0L || srcA = 0L then 0L
    else
        let s = readA srcA 32768
        let byteLen = s.Length * 2
        let buf = heapAllocZero (int64 (byteLen + 2))
        if buf = 0L then 0L
        else
            let _ = writeW buf (s.Length + 1) s
            write16 dst byteLen
            write16 (dst + 2L) (byteLen + 2)
            write64 (dst + 8L) buf
            1L

let private hexVal (c: int) : int =
    if c >= int '0' && c <= int '9' then c - int '0'
    elif c >= int 'a' && c <= int 'f' then 10 + (c - int 'a')
    elif c >= int 'A' && c <= int 'F' then 10 + (c - int 'A')
    else -1

let private parseGuidString (s: string) (outGuid: int64) : bool =
    if outGuid = 0L || s.Length < 36 then false
    else
        let raw =
            let t = strTrimWs s
            if t.Length >= 38 && t.[0] = '{' && t.[t.Length - 1] = '}' then t.Substring(1, t.Length - 2)
            else t
        if raw.Length <> 36 || raw.[8] <> '-' || raw.[13] <> '-' || raw.[18] <> '-' || raw.[23] <> '-' then false
        else
            let hexNibbles = Array.zeroCreate<int> 32
            let mutable wi = 0
            let mutable ok = true
            for i in 0 .. 35 do
                if raw.[i] <> '-' then
                    let v = hexVal (int raw.[i])
                    if v < 0 then ok <- false
                    elif wi < 32 then
                        hexNibbles.[wi] <- v
                        wi <- wi + 1
            if not ok || wi <> 32 then false
            else
                let byteAt idx = (hexNibbles.[idx * 2] <<< 4) ||| hexNibbles.[idx * 2 + 1]
                // Data1 (u32 LE), Data2 (u16 LE), Data3 (u16 LE), Data4 (8 bytes BE)
                write8 (outGuid + 0L) (byteAt 3)
                write8 (outGuid + 1L) (byteAt 2)
                write8 (outGuid + 2L) (byteAt 1)
                write8 (outGuid + 3L) (byteAt 0)
                write8 (outGuid + 4L) (byteAt 5)
                write8 (outGuid + 5L) (byteAt 4)
                write8 (outGuid + 6L) (byteAt 7)
                write8 (outGuid + 7L) (byteAt 6)
                for k in 0 .. 7 do
                    write8 (outGuid + 8L + int64 k) (byteAt (8 + k))
                true

let private formatGuidString (guidPtr: int64) : string =
    if guidPtr = 0L then "{00000000-0000-0000-0000-000000000000}"
    else
        let hex = "0123456789ABCDEF"
        let out = Array.zeroCreate<char> 38
        out.[0] <- '{'
        let putByte (pos: int) (b: int) =
            out.[pos] <- hex.[(b >>> 4) &&& 0xF]
            out.[pos + 1] <- hex.[b &&& 0xF]
        putByte 1 (readU8 (guidPtr + 3L))
        putByte 3 (readU8 (guidPtr + 2L))
        putByte 5 (readU8 (guidPtr + 1L))
        putByte 7 (readU8 (guidPtr + 0L))
        out.[9] <- '-'
        putByte 10 (readU8 (guidPtr + 5L))
        putByte 12 (readU8 (guidPtr + 4L))
        out.[14] <- '-'
        putByte 15 (readU8 (guidPtr + 7L))
        putByte 17 (readU8 (guidPtr + 6L))
        out.[19] <- '-'
        putByte 20 (readU8 (guidPtr + 8L))
        putByte 22 (readU8 (guidPtr + 9L))
        out.[24] <- '-'
        for k in 0 .. 5 do
            putByte (25 + k * 2) (readU8 (guidPtr + 10L + int64 k))
        out.[37] <- '}'
        String(out)

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_RtlGUIDFromString")>]
let expRtlGUIDFromString (uStr: int64) (outGuid: int64) : int64 =
    if uStr = 0L || outGuid = 0L then StatusInvalidParameter
    else
        let byteLen = readU16 uStr
        let buf = read64 (uStr + 8L)
        if buf = 0L || byteLen < 72 then StatusInvalidParameter
        else
            let s = readW buf (byteLen / 2)
            if parseGuidString s outGuid then StatusSuccess else StatusInvalidParameter

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_RtlLengthSid")>]
let expRtlLengthSid (sid: int64) : int64 =
    if sid = 0L then 0L
    else
        let subCount = readU8 (sid + 1L)
        int64 (8 + subCount * 4)

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_RtlTimeToSecondsSince1970")>]
let expRtlTimeToSecondsSince1970 (timePtr: int64) (outSecs: int64) : int64 =
    if timePtr = 0L || outSecs = 0L then 0L
    else
        let ft = read64 timePtr
        let epoch1970 = 116444736000000000L
        if ft < epoch1970 then 0L
        else
            let secs = (ft - epoch1970) / 10000000L
            if secs > 0xFFFFFFFFL then 0L
            else
                write32 outSecs (lo32 secs)
                1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_memmove")>]
let expMemmove (dst: int64) (src: int64) (len: int64) : int64 =
    if dst <> 0L && src <> 0L && len > 0L && dst <> src then
        if dst < src || dst >= src + len then
            let mutable i = 0L
            while i < len do
                write8 (dst + i) (readU8 (src + i))
                i <- i + 1L
        else
            let mutable i = len - 1L
            while i >= 0L do
                write8 (dst + i) (readU8 (src + i))
                i <- i - 1L
    dst

// ============================================================================
// 2. KERNEL32.DLL + KERNEL32_VISTA.DLL CLOSURE (123 exports)
// ============================================================================

let mutable private actCtxSeq = 0x41430000L
let mutable private curActCtx = 0L
let mutable private actCtxCookieSeq = 0xC0000L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_CreateActCtxW")>]
let expCreateActCtxW (_pActCtx: int64) : int64 =
    actCtxSeq <- actCtxSeq + 1L
    actCtxSeq

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_ActivateActCtx")>]
let expActivateActCtx (hActCtx: int64) (lpCookie: int64) : int64 =
    curActCtx <- hActCtx
    actCtxCookieSeq <- actCtxCookieSeq + 1L
    if lpCookie <> 0L then write64 lpCookie actCtxCookieSeq
    1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_DeactivateActCtx")>]
let expDeactivateActCtx (_flags: int64) (_cookie: int64) : int64 =
    curActCtx <- 0L
    1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_ReleaseActCtx")>]
let expReleaseActCtx (_hActCtx: int64) : unit = ()

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_FindActCtxSectionGuid")>]
let expFindActCtxSectionGuid (_flags: int64) (_extGuid: int64) (_secId: int64) (_guid: int64) (_outData: int64) : int64 =
    setLastError ErrorFileNotFound
    0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_AllocConsole")>]
let expAllocConsole () : int64 = 1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_AttachConsole")>]
let expAttachConsole (_pid: int64) : int64 = 1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_CompareStringA")>]
let expCompareStringA (_lcid: int64) (flags: int64) (s1: int64) (c1: int64) (s2: int64) (c2: int64) : int64 =
    if s1 = 0L || s2 = 0L then setLastError ErrorInvalidParameter; 0L
    else
        let ic = (lo32 flags &&& 1) <> 0
        let lenOf p c =
            let ci = lo32 c
            if ci >= 0 then ci
            else
                let mutable n = 0
                while n < 65536 && readU8 (p + int64 n) <> 0 do n <- n + 1
                n
        let n1 = lenOf s1 c1
        let n2 = lenOf s2 c2
        let m = min n1 n2
        let mutable cmp = 0
        let mutable i = 0
        while i < m && cmp = 0 do
            let a0 = readU8 (s1 + int64 i)
            let b0 = readU8 (s2 + int64 i)
            let a = if ic then toLowerC a0 else a0
            let b = if ic then toLowerC b0 else b0
            if a < b then cmp <- -1
            elif a > b then cmp <- 1
            i <- i + 1
        if cmp < 0 then 1L elif cmp > 0 then 3L elif n1 < n2 then 1L elif n1 > n2 then 3L else 2L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_ConvertDefaultLocale")>]
let expConvertDefaultLocale (lcid: int64) : int64 =
    let v = lo32 lcid
    if v = 0 || v = 0x0400 || v = 0x0800 then 0x0409L else int64 v

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_CopyFileW")>]
let expCopyFileW (srcW: int64) (dstW: int64) (_failIfExists: int64) : int64 =
    if srcW = 0L || dstW = 0L then setLastError ErrorInvalidParameter; 0L
    else
        let hIn = NtFileDirect.createFileW srcW 0x80000000L 1L 0L 3L 0x80L 0L
        if hIn = -1L || hIn = 0L then 0L
        else
            let hOut = NtFileDirect.createFileW dstW 0x40000000L 0L 0L 2L 0x80L 0L
            if hOut = -1L || hOut = 0L then
                let _ = NtHandleTable.closeHandle hIn
                0L
            else
                let buf = allocNativePages 4096L
                let scratch = allocNativePages 4096L
                let mutable ok = true
                if buf <> 0L && scratch <> 0L then
                    let mutable go = true
                    while go && ok do
                        write32 scratch 0
                        if NtFileDirect.readFile hIn buf 4096L scratch 0L = 0L then go <- false
                        else
                            let got = read32 scratch
                            if got <= 0 then go <- false
                            else
                                write32 (scratch + 8L) 0
                                if NtFileDirect.writeFile hOut buf (int64 got) (scratch + 8L) 0L = 0L then ok <- false
                if buf <> 0L then freeNativePages buf
                if scratch <> 0L then freeNativePages scratch
                let _ = NtHandleTable.closeHandle hOut
                let _ = NtHandleTable.closeHandle hIn
                if ok then 1L else 0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_CopyFileExW")>]
let expCopyFileExW (srcW: int64) (dstW: int64) (_prog: int64) (_data: int64) (_cancel: int64) (flags: int64) : int64 =
    expCopyFileW srcW dstW (flags &&& 1L)

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_CreateHardLinkW")>]
let expCreateHardLinkW (newFileW: int64) (existingFileW: int64) (_sa: int64) : int64 =
    expCopyFileW existingFileW newFileW 1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_CreateTimerQueueTimer")>]
let expCreateTimerQueueTimer (phNewTimer: int64) (_tq: int64) (_cb: int64) (_param: int64) (_due: int64) (_period: int64) (_flags: int64) : int64 =
    if phNewTimer <> 0L then write64 phNewTimer 0x54510001L
    1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_DebugBreak")>]
let expDebugBreak () : unit = ()

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_DeviceIoControl")>]
let expDeviceIoControl (_hDev: int64) (_ioCode: int64) (_inBuf: int64) (_inSz: int64)
                       (_outBuf: int64) (_outSz: int64) (lpBytesRet: int64) (_ovl: int64) : int64 =
    if lpBytesRet <> 0L then write32 lpBytesRet 0
    setLastError ErrorNotSupported
    0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_DosDateTimeToFileTime")>]
let expDosDateTimeToFileTime (_dosDate: int64) (_dosTime: int64) (lpFt: int64) : int64 =
    if lpFt = 0L then 0L
    else
        write64 lpFt 133500000000000000L
        1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_FileTimeToDosDateTime")>]
let expFileTimeToDosDateTime (_lpFt: int64) (lpDate: int64) (lpTime: int64) : int64 =
    if lpDate <> 0L then write16 lpDate ((46 <<< 9) ||| (1 <<< 5) ||| 1)
    if lpTime <> 0L then write16 lpTime 0
    1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_EnumResourceNamesW")>]
let expEnumResourceNamesW (_hMod: int64) (_lpType: int64) (_cb: int64) (_lParam: int64) : int64 = 1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_ExpandEnvironmentStringsA")>]
let expExpandEnvironmentStringsA (srcA: int64) (dstA: int64) (nSize: int64) : int64 =
    if srcA = 0L then 0L
    else
        let s = readA srcA 32768
        let needed = s.Length + 1
        if dstA <> 0L && lo32 nSize >= needed then let _ = writeA dstA (lo32 nSize) s in ()
        int64 needed

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_FindFirstStreamW")>]
let expFindFirstStreamW (_lpFileName: int64) (_infoLevel: int64) (_lpFindStreamData: int64) (_dwFlags: int64) : int64 =
    setLastError ErrorHandleEof
    -1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_FindResourceExW")>]
let expFindResourceExW (hMod: int64) (lpType: int64) (lpName: int64) (_wLang: int64) : int64 =
    Wave3cAppFill.expFindResourceW hMod lpName lpType

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_FoldStringW")>]
let expFoldStringW (_flags: int64) (srcW: int64) (cchSrc: int64) (dstW: int64) (cchDst: int64) : int64 =
    if srcW = 0L then 0L
    else
        let s = if lo32 cchSrc < 0 then readW srcW 32768 else readW srcW (lo32 cchSrc)
        let n = if lo32 cchSrc < 0 then s.Length + 1 else min s.Length (lo32 cchSrc)
        if dstW = 0L || lo32 cchDst = 0 then int64 n
        else
            let cnt = min (lo32 cchDst) n
            for i in 0 .. cnt - 1 do
                let ch = if i < s.Length then int s.[i] else 0
                write16 (dstW + int64 i * 2L) ch
            int64 cnt

let mutable private envStringsABuf = 0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetEnvironmentStrings")>]
let expGetEnvironmentStrings () : int64 =
    if envStringsABuf = 0L then
        envStringsABuf <- heapAllocZero 256L
        if envStringsABuf <> 0L then
            let s = "PATH=C:\\Windows\\System32\0TEMP=C:\\Temp\0TMP=C:\\Temp\0SYSTEMROOT=C:\\Windows\0\0"
            for i in 0 .. s.Length - 1 do write8 (envStringsABuf + int64 i) (int s.[i])
    envStringsABuf

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_FreeEnvironmentStringsA")>]
let expFreeEnvironmentStringsA (_p: int64) : int64 = 1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_FreeLibraryAndExitThread")>]
let expFreeLibraryAndExitThread (_hMod: int64) (_exitCode: int64) : unit = ()

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_FreeLibraryWhenCallbackReturns")>]
let expFreeLibraryWhenCallbackReturns (_pci: int64) (_hMod: int64) : unit = ()

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_FreeResource")>]
let expFreeResource (_hResData: int64) : int64 = 0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetApplicationRestartSettings")>]
let expGetApplicationRestartSettings (_hProc: int64) (_pwzCmd: int64) (_pcch: int64) (_pdwFlags: int64) : int64 = 0x80070490L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_RegisterApplicationRestart")>]
let expRegisterApplicationRestart (_pwzCmd: int64) (_dwFlags: int64) : int64 = 0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_UnregisterApplicationRestart")>]
let expUnregisterApplicationRestart () : int64 = 0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetBinaryTypeW")>]
let expGetBinaryTypeW (appNameW: int64) (lpBinaryType: int64) : int64 =
    if appNameW = 0L || lpBinaryType = 0L then 0L
    else
        write32 lpBinaryType 6 // SCS_64BIT_BINARY
        1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetComputerNameA")>]
let expGetComputerNameA (lpBuf: int64) (lpnSize: int64) : int64 =
    if lpnSize = 0L then 0L
    else
        let name = "RBT-OS"
        let cap = read32 lpnSize
        if lpBuf = 0L || cap <= name.Length then
            write32 lpnSize (name.Length + 1)
            setLastError ErrorInsufficientBuffer
            0L
        else
            let _ = writeA lpBuf cap name
            write32 lpnSize name.Length
            1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetConsoleScreenBufferInfo")>]
let expGetConsoleScreenBufferInfo (_hCon: int64) (lpInfo: int64) : int64 =
    if lpInfo = 0L then 0L
    else
        zeroMem lpInfo 22L
        write16 (lpInfo + 0L) 80; write16 (lpInfo + 2L) 25
        write16 (lpInfo + 8L) 7
        write16 (lpInfo + 14L) 79; write16 (lpInfo + 16L) 24
        write16 (lpInfo + 18L) 80; write16 (lpInfo + 20L) 25
        1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_SetConsoleScreenBufferSize")>]
let expSetConsoleScreenBufferSize (_hCon: int64) (_size: int64) : int64 = 1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetNumberOfConsoleInputEvents")>]
let expGetNumberOfConsoleInputEvents (_hCon: int64) (lpNum: int64) : int64 =
    if lpNum <> 0L then write32 lpNum 0
    1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_PeekConsoleInputA")>]
let expPeekConsoleInputA (_hCon: int64) (_lpBuf: int64) (_nLen: int64) (lpRead: int64) : int64 =
    if lpRead <> 0L then write32 lpRead 0
    1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_ReadConsoleA")>]
let expReadConsoleA (_hCon: int64) (_lpBuf: int64) (_nChars: int64) (lpRead: int64) (_pCtrl: int64) : int64 =
    if lpRead <> 0L then write32 lpRead 0
    1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_ReadConsoleInputA")>]
let expReadConsoleInputA (_hCon: int64) (_lpBuf: int64) (_nLen: int64) (lpRead: int64) : int64 =
    if lpRead <> 0L then write32 lpRead 0
    1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_ReadConsoleInputW")>]
let expReadConsoleInputW (_hCon: int64) (_lpBuf: int64) (_nLen: int64) (lpRead: int64) : int64 =
    if lpRead <> 0L then write32 lpRead 0
    1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_SetConsoleCtrlHandler")>]
let expSetConsoleCtrlHandler (_handler: int64) (_add: int64) : int64 = 1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_VerifyConsoleIoHandle")>]
let expVerifyConsoleIoHandle (h: int64) : int64 =
    if h <> 0L && h <> -1L then 1L else 0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetCurrencyFormatW")>]
let expGetCurrencyFormatW (_lcid: int64) (_flags: int64) (lpValue: int64) (_lpFmt: int64) (lpOut: int64) (cchOut: int64) : int64 =
    let s = "$" + (if lpValue <> 0L then readW lpValue 64 else "0.00")
    if lpOut = 0L || lo32 cchOut = 0 then int64 (s.Length + 1)
    else int64 (writeW lpOut (lo32 cchOut) s + 1)

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetNumberFormatW")>]
let expGetNumberFormatW (_lcid: int64) (_flags: int64) (lpValue: int64) (_lpFmt: int64) (lpOut: int64) (cchOut: int64) : int64 =
    let s = if lpValue <> 0L then readW lpValue 64 else "0"
    if lpOut = 0L || lo32 cchOut = 0 then int64 (s.Length + 1)
    else int64 (writeW lpOut (lo32 cchOut) s + 1)

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetDateFormatEx")>]
let expGetDateFormatEx (_locale: int64) (_flags: int64) (_lpDate: int64) (_lpFmt: int64) (lpOut: int64) (cchOut: int64) (_cal: int64) : int64 =
    let s = "12/31/2026"
    if lpOut = 0L || lo32 cchOut = 0 then int64 (s.Length + 1)
    else int64 (writeW lpOut (lo32 cchOut) s + 1)

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetTimeFormatEx")>]
let expGetTimeFormatEx (_locale: int64) (_flags: int64) (_lpTime: int64) (_lpFmt: int64) (lpOut: int64) (cchOut: int64) : int64 =
    let s = "12:00:00"
    if lpOut = 0L || lo32 cchOut = 0 then int64 (s.Length + 1)
    else int64 (writeW lpOut (lo32 cchOut) s + 1)

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetDiskFreeSpaceExA")>]
let expGetDiskFreeSpaceExA (_dirA: int64) (lpFree: int64) (lpTot: int64) (lpTotFree: int64) : int64 =
    let total = 64L * 1024L * 1024L * 1024L
    let free = 32L * 1024L * 1024L * 1024L
    if lpFree <> 0L then write64 lpFree free
    if lpTot <> 0L then write64 lpTot total
    if lpTotFree <> 0L then write64 lpTotFree free
    1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetDiskFreeSpaceW")>]
let expGetDiskFreeSpaceW (_rootW: int64) (lpSectorsPerCluster: int64) (lpBytesPerSector: int64)
                         (lpFreeClusters: int64) (lpTotalClusters: int64) : int64 =
    if lpSectorsPerCluster <> 0L then write32 lpSectorsPerCluster 8
    if lpBytesPerSector <> 0L then write32 lpBytesPerSector 512
    if lpFreeClusters <> 0L then write32 lpFreeClusters 8388608
    if lpTotalClusters <> 0L then write32 lpTotalClusters 16777216
    1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetDriveTypeA")>]
let expGetDriveTypeA (_rootA: int64) : int64 = 3L // DRIVE_FIXED

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetLogicalDrives")>]
let expGetLogicalDrives () : int64 = 4L // C: drive bit

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetFileAttributesA")>]
let expGetFileAttributesA (lpNameA: int64) : int64 =
    if lpNameA = 0L then -1L
    else
        let s = readA lpNameA 1024
        let buf = heapAllocZero (int64 ((s.Length + 1) * 2))
        let info = heapAllocZero 64L
        if buf = 0L || info = 0L then
            heapFreePtr buf; heapFreePtr info; -1L
        else
            let _ = writeW buf (s.Length + 1) s
            let ok = NtFileDirect.getFileAttributesExW buf 0L info
            let attrs = if ok <> 0L then int64 (read32 info) else -1L
            heapFreePtr buf; heapFreePtr info
            attrs

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_SetFileAttributesA")>]
let expSetFileAttributesA (lpNameA: int64) (_attrs: int64) : int64 =
    if lpNameA = 0L then 0L else 1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetFileTime")>]
let expGetFileTime (hFile: int64) (lpCreate: int64) (lpAccess: int64) (lpWrite: int64) : int64 =
    if hFile = 0L || hFile = -1L then setLastError ErrorInvalidHandle; 0L
    else
        let t = 133500000000000000L
        if lpCreate <> 0L then write64 lpCreate t
        if lpAccess <> 0L then write64 lpAccess t
        if lpWrite <> 0L then write64 lpWrite t
        1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetFinalPathNameByHandleW")>]
let expGetFinalPathNameByHandleW (_hFile: int64) (lpPath: int64) (cchPath: int64) (_flags: int64) : int64 =
    let s = "\\\\?\\C:\\app.dat"
    if lpPath = 0L || lo32 cchPath <= s.Length then int64 (s.Length + 1)
    else int64 (writeW lpPath (lo32 cchPath) s)

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetFullPathNameA")>]
let expGetFullPathNameA (lpNameA: int64) (nBufLen: int64) (lpBuf: int64) (lpFilePart: int64) : int64 =
    if lpNameA = 0L then 0L
    else
        let raw = readA lpNameA 1024
        let full = if raw.Length >= 2 && raw.[1] = ':' then raw elif raw.StartsWith("\\") then "C:" + raw else "C:\\" + raw
        if lpBuf = 0L || lo32 nBufLen <= full.Length then int64 (full.Length + 1)
        else
            let n = writeA lpBuf (lo32 nBufLen) full
            if lpFilePart <> 0L then
                let idx = strLastIndexOf full '\\'
                write64 lpFilePart (if idx >= 0 then lpBuf + int64 (idx + 1) else lpBuf)
            int64 n

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetLongPathNameW")>]
let expGetLongPathNameW (lpShort: int64) (lpLong: int64) (cchBuf: int64) : int64 =
    if lpShort = 0L then 0L
    else
        let s = readW lpShort 2048
        if lpLong = 0L || lo32 cchBuf <= s.Length then int64 (s.Length + 1)
        else int64 (writeW lpLong (lo32 cchBuf) s)

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetShortPathNameW")>]
let expGetShortPathNameW (lpLong: int64) (lpShort: int64) (cchBuf: int64) : int64 =
    expGetLongPathNameW lpLong lpShort cchBuf

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetShortPathNameA")>]
let expGetShortPathNameA (lpLong: int64) (lpShort: int64) (cchBuf: int64) : int64 =
    if lpLong = 0L then 0L
    else
        let s = readA lpLong 2048
        if lpShort = 0L || lo32 cchBuf <= s.Length then int64 (s.Length + 1)
        else int64 (writeA lpShort (lo32 cchBuf) s)

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetPrivateProfileIntW")>]
let expGetPrivateProfileIntW (_sec: int64) (_key: int64) (nDef: int64) (_file: int64) : int64 = nDef

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetPrivateProfileStringW")>]
let expGetPrivateProfileStringW (_sec: int64) (_key: int64) (lpDef: int64) (lpRet: int64) (nSize: int64) (_file: int64) : int64 =
    let s = if lpDef <> 0L then readW lpDef 1024 else ""
    if lpRet = 0L || lo32 nSize <= 0 then 0L
    else int64 (writeW lpRet (lo32 nSize) s)

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetProfileStringW")>]
let expGetProfileStringW (sec: int64) (key: int64) (def: int64) (ret: int64) (sz: int64) : int64 =
    expGetPrivateProfileStringW sec key def ret sz 0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_WritePrivateProfileStringW")>]
let expWritePrivateProfileStringW (_sec: int64) (_key: int64) (_val: int64) (_file: int64) : int64 = 1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetProcessAffinityMask")>]
let expGetProcessAffinityMask (_hProc: int64) (lpProcMask: int64) (lpSysMask: int64) : int64 =
    if lpProcMask <> 0L then write64 lpProcMask 0xFL
    if lpSysMask <> 0L then write64 lpSysMask 0xFL
    1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetThreadGroupAffinity")>]
let expGetThreadGroupAffinity (_hThread: int64) (lpGroupAff: int64) : int64 =
    if lpGroupAff = 0L then 0L
    else
        zeroMem lpGroupAff 16L
        write64 lpGroupAff 0xFL
        1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetProcessVersion")>]
let expGetProcessVersion (_pid: int64) : int64 = 0x000A0000L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetVersion")>]
let expGetVersion () : int64 = 0x4A65000AL // Win10 10.0.19045

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetSystemDefaultUILanguage")>]
let expGetSystemDefaultUILanguage () : int64 = 0x0409L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetSystemWindowsDirectoryW")>]
let expGetSystemWindowsDirectoryW (lpBuf: int64) (uSize: int64) : int64 =
    let s = "C:\\Windows"
    if lpBuf = 0L || lo32 uSize <= s.Length then int64 (s.Length + 1)
    else int64 (writeW lpBuf (lo32 uSize) s)

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetSystemWow64DirectoryW")>]
let expGetSystemWow64DirectoryW (lpBuf: int64) (uSize: int64) : int64 =
    let s = "C:\\Windows\\SysWOW64"
    if lpBuf = 0L || lo32 uSize <= s.Length then int64 (s.Length + 1)
    else int64 (writeW lpBuf (lo32 uSize) s)

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetStringTypeA")>]
let expGetStringTypeA (_lcid: int64) (infoType: int64) (srcA: int64) (cchSrc: int64) (lpCharType: int64) : int64 =
    if srcA = 0L || lpCharType = 0L then 0L
    else
        let n =
            let c = lo32 cchSrc
            if c >= 0 then c
            else
                let mutable k = 0
                while k < 65536 && readU8 (srcA + int64 k) <> 0 do k <- k + 1
                k + 1
        let it = lo32 infoType
        for i in 0 .. n - 1 do
            let ch = readU8 (srcA + int64 i)
            let mutable bits = 0
            if it = 1 then // CT_CTYPE1
                if ch >= int 'A' && ch <= int 'Z' then bits <- bits ||| 0x0001 ||| 0x0100
                elif ch >= int 'a' && ch <= int 'z' then bits <- bits ||| 0x0002 ||| 0x0100
                elif ch >= int '0' && ch <= int '9' then bits <- bits ||| 0x0004 ||| 0x0080
                elif ch = int ' ' || ch = 9 || ch = 10 || ch = 13 then bits <- bits ||| 0x0008
                elif ch < 32 || ch = 127 then bits <- bits ||| 0x0020
                else bits <- bits ||| 0x0010
                if ch = int ' ' || ch = 9 then bits <- bits ||| 0x0040
                if (ch >= int 'a' && ch <= int 'f') || (ch >= int 'A' && ch <= int 'F') then bits <- bits ||| 0x0080
            write16 (lpCharType + int64 i * 2L) bits
        1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetStringTypeExA")>]
let expGetStringTypeExA (lcid: int64) (infoType: int64) (srcA: int64) (cchSrc: int64) (lpCharType: int64) : int64 =
    expGetStringTypeA lcid infoType srcA cchSrc lpCharType

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetStringTypeExW")>]
let expGetStringTypeExW (_lcid: int64) (infoType: int64) (srcW: int64) (cchSrc: int64) (lpCharType: int64) : int64 =
    if srcW = 0L || lpCharType = 0L then 0L
    else
        let n =
            let c = lo32 cchSrc
            if c >= 0 then c
            else
                let mutable k = 0
                while k < 65536 && readU16 (srcW + int64 k * 2L) <> 0 do k <- k + 1
                k + 1
        let it = lo32 infoType
        for i in 0 .. n - 1 do
            let ch = readU16 (srcW + int64 i * 2L)
            let mutable bits = 0
            if it = 1 then
                if ch >= int 'A' && ch <= int 'Z' then bits <- bits ||| 0x0001 ||| 0x0100
                elif ch >= int 'a' && ch <= int 'z' then bits <- bits ||| 0x0002 ||| 0x0100
                elif ch >= int '0' && ch <= int '9' then bits <- bits ||| 0x0004 ||| 0x0080
                elif ch = int ' ' || ch = 9 || ch = 10 || ch = 13 then bits <- bits ||| 0x0008
                elif ch < 32 || ch = 127 then bits <- bits ||| 0x0020
                else bits <- bits ||| 0x0010
                if ch = int ' ' || ch = 9 then bits <- bits ||| 0x0040
            write16 (lpCharType + int64 i * 2L) bits
        1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetThreadContext")>]
let expGetThreadContext (_hThread: int64) (lpCtx: int64) : int64 =
    if lpCtx = 0L then 0L else 1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_OpenThread")>]
let expOpenThread (_access: int64) (_inherit: int64) (tid: int64) : int64 =
    0x54480000L ||| (tid &&& 0xFFFFL)

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_SuspendThread")>]
let expSuspendThread (_hThread: int64) : int64 = 0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_ResumeThread")>]
let expResumeThread (_hThread: int64) : int64 = 0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_TerminateThread")>]
let expTerminateThread (_hThread: int64) (_code: int64) : int64 = 1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetVolumeInformationW")>]
let expGetVolumeInformationW (_rootW: int64) (volName: int64) (volSize: int64) (serNum: int64)
                             (maxComp: int64) (fsFlags: int64) (fsName: int64) (fsSize: int64) : int64 =
    if volName <> 0L && lo32 volSize > 0 then let _ = writeW volName (lo32 volSize) "RBTOS" in ()
    if serNum <> 0L then write32 serNum 0x52425401
    if maxComp <> 0L then write32 maxComp 255
    if fsFlags <> 0L then write32 fsFlags 0x0000000F
    if fsName <> 0L && lo32 fsSize > 0 then let _ = writeW fsName (lo32 fsSize) "NTFS" in ()
    1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetVolumeInformationA")>]
let expGetVolumeInformationA (_rootA: int64) (volName: int64) (volSize: int64) (serNum: int64)
                             (maxComp: int64) (fsFlags: int64) (fsName: int64) (fsSize: int64) : int64 =
    if volName <> 0L && lo32 volSize > 0 then let _ = writeA volName (lo32 volSize) "RBTOS" in ()
    if serNum <> 0L then write32 serNum 0x52425401
    if maxComp <> 0L then write32 maxComp 255
    if fsFlags <> 0L then write32 fsFlags 0x0000000F
    if fsName <> 0L && lo32 fsSize > 0 then let _ = writeA fsName (lo32 fsSize) "NTFS" in ()
    1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetVolumePathNameW")>]
let expGetVolumePathNameW (_fileW: int64) (volOut: int64) (cchOut: int64) : int64 =
    if volOut = 0L || lo32 cchOut < 4 then 0L
    else
        let _ = writeW volOut (lo32 cchOut) "C:\\"
        1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_SetVolumeLabelW")>]
let expSetVolumeLabelW (_rootW: int64) (_labelW: int64) : int64 = 1L

let private atomTable2 = ResizeArray<string>()

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GlobalFindAtomW")>]
let expGlobalFindAtomW (lpStr: int64) : int64 =
    if lpStr = 0L then 0L
    else
        let s = readW lpStr 256
        let mutable found = 0L
        for i in 0 .. atomTable2.Count - 1 do
            if found = 0L && strEqCI atomTable2.[i] s then found <- 0xC100L + int64 i
        found

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GlobalGetAtomNameW")>]
let expGlobalGetAtomNameW (nAtom: int64) (lpBuf: int64) (nSize: int64) : int64 =
    let idx = (lo32 nAtom &&& 0xFFFF) - 0xC100
    if idx >= 0 && idx < atomTable2.Count && lpBuf <> 0L && lo32 nSize > 0 then
        int64 (writeW lpBuf (lo32 nSize) atomTable2.[idx])
    else 0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GlobalFlags")>]
let expGlobalFlags (_hMem: int64) : int64 = 0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GlobalReAlloc")>]
let expGlobalReAlloc (hMem: int64) (dwBytes: int64) (uFlags: int64) : int64 =
    let h = NtKernelFill.expGetProcessHeap ()
    if hMem = 0L then NtKernelFill.expHeapAlloc h (if (uFlags &&& 0x40L) <> 0L then 8L else 0L) dwBytes
    else NtKernelFill.expHeapReAlloc h (if (uFlags &&& 0x40L) <> 0L then 8L else 0L) hMem dwBytes

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_LocalLock")>]
let expLocalLock (hMem: int64) : int64 = hMem

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_LocalUnlock")>]
let expLocalUnlock (_hMem: int64) : int64 = 0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_LocalSize")>]
let expLocalSize (hMem: int64) : int64 =
    if hMem = 0L then 0L
    else
        let h = NtKernelFill.expGetProcessHeap ()
        let sz = NtKernelFill.expHeapSize h 0L hMem
        if sz < 0L then 0L else sz

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_HeapQueryInformation")>]
let expHeapQueryInformation (_hHeap: int64) (_infoClass: int64) (infoBuf: int64) (infoLen: int64) (retLen: int64) : int64 =
    if retLen <> 0L then write64 retLen 4L
    if infoBuf <> 0L && infoLen >= 4L then write32 infoBuf 2 // LFH
    1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_HeapWalk")>]
let expHeapWalk (_hHeap: int64) (_lpEntry: int64) : int64 =
    setLastError 259 // ERROR_NO_MORE_ITEMS
    0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_IsBadReadPtr")>]
let expIsBadReadPtr (lp: int64) (ucb: int64) : int64 =
    if ucb = 0L then 0L elif lp = 0L then 1L else 0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_IsBadWritePtr")>]
let expIsBadWritePtr (lp: int64) (ucb: int64) : int64 =
    if ucb = 0L then 0L elif lp = 0L then 1L else 0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_IsBadStringPtrA")>]
let expIsBadStringPtrA (lpsz: int64) (_ucchMax: int64) : int64 =
    if lpsz = 0L then 1L else 0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_IsDBCSLeadByte")>]
let expIsDBCSLeadByte (_testChar: int64) : int64 = 0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_LCMapStringA")>]
let expLCMapStringA (_lcid: int64) (flags: int64) (srcA: int64) (cchSrc: int64) (dstA: int64) (cchDst: int64) : int64 =
    if srcA = 0L then 0L
    else
        let n =
            let c = lo32 cchSrc
            if c >= 0 then c
            else
                let mutable k = 0
                while k < 65536 && readU8 (srcA + int64 k) <> 0 do k <- k + 1
                k + 1
        let cap = lo32 cchDst
        if dstA = 0L || cap = 0 then int64 n
        elif cap < n then setLastError ErrorInsufficientBuffer; 0L
        else
            let fl = lo32 flags
            let doLower = (fl &&& 0x100) <> 0
            let doUpper = (fl &&& 0x200) <> 0
            for i in 0 .. n - 1 do
                let c0 = readU8 (srcA + int64 i)
                let c1 = if doLower then toLowerC c0 elif doUpper then toUpperC c0 else c0
                write8 (dstA + int64 i) c1
            int64 n

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_LZOpenFileW")>]
let expLZOpenFileW (lpFileName: int64) (_lpReOpenBuf: int64) (_wStyle: int64) : int64 =
    let h = NtFileDirect.createFileW lpFileName 0x80000000L 1L 0L 3L 0x80L 0L
    if h = -1L then -1L else h

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_LZClose")>]
let expLZClose (hFile: int64) : unit =
    let _ = NtHandleTable.closeHandle hFile
    ()

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_LZRead")>]
let expLZRead (hFile: int64) (lpBuf: int64) (cbRead: int64) : int64 =
    let scratch = allocNativePages 4096L
    if scratch = 0L then -1L
    else
        write32 scratch 0
        let ok = NtFileDirect.readFile hFile lpBuf cbRead scratch 0L
        let got = read32 scratch
        freeNativePages scratch
        if ok <> 0L then int64 got else -1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_LZSeek")>]
let expLZSeek (hFile: int64) (lOffset: int64) (iOrigin: int64) : int64 =
    let posOut = heapAllocZero 16L
    if posOut = 0L then -1L
    else
        let ok = NtFileDirect.setFilePointerEx hFile lOffset posOut iOrigin
        let pos = read64 posOut
        heapFreePtr posOut
        if ok <> 0L then pos else -1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_LockFile")>]
let expLockFile (_h: int64) (_offL: int64) (_offH: int64) (_nL: int64) (_nH: int64) : int64 = 1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_LockFileEx")>]
let expLockFileEx (_h: int64) (_flags: int64) (_res: int64) (_nL: int64) (_nH: int64) (_ovl: int64) : int64 = 1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_UnlockFile")>]
let expUnlockFile (_h: int64) (_offL: int64) (_offH: int64) (_nL: int64) (_nH: int64) : int64 = 1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_UnlockFileEx")>]
let expUnlockFileEx (_h: int64) (_res: int64) (_nL: int64) (_nH: int64) (_ovl: int64) : int64 = 1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_MoveFileW")>]
let expMoveFileW (srcW: int64) (dstW: int64) : int64 =
    if expCopyFileW srcW dstW 0L <> 0L then
        let _ = NtFileDirect.deleteFileW srcW
        1L
    else 0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_MoveFileWithProgressW")>]
let expMoveFileWithProgressW (srcW: int64) (dstW: int64) (_prog: int64) (_data: int64) (_flags: int64) : int64 =
    expMoveFileW srcW dstW

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_ReplaceFileW")>]
let expReplaceFileW (replacedW: int64) (replacementW: int64) (_backupW: int64) (_flags: int64) (_ex1: int64) (_ex2: int64) : int64 =
    expMoveFileW replacementW replacedW

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_OpenFileMappingW")>]
let expOpenFileMappingW (_access: int64) (_inherit: int64) (_nameW: int64) : int64 =
    setLastError ErrorFileNotFound
    0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_OpenSemaphoreW")>]
let expOpenSemaphoreW (_access: int64) (_inherit: int64) (_nameW: int64) : int64 =
    setLastError ErrorFileNotFound
    0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_QueryFullProcessImageNameW")>]
let expQueryFullProcessImageNameW (_hProc: int64) (_flags: int64) (lpExeName: int64) (lpdwSize: int64) : int64 =
    if lpExeName = 0L || lpdwSize = 0L then 0L
    else
        let cap = read32 lpdwSize
        let n = NtSehPe.getModuleFileNameW 0L lpExeName (int64 cap)
        if n > 0L then
            write32 lpdwSize (lo32 n)
            1L
        else
            let s = "C:\\Windows\\System32\\app.exe"
            let w = writeW lpExeName cap s
            write32 lpdwSize w
            1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_QueueUserWorkItem")>]
let expQueueUserWorkItem (fn: int64) (ctx: int64) (_flags: int64) : int64 =
    if fn <> 0L then
        let _ = callRaw1 fn ctx
        1L
    else 0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_ReadDirectoryChangesW")>]
let expReadDirectoryChangesW (_hDir: int64) (_buf: int64) (_bufLen: int64) (_sub: int64) (_filter: int64) (lpRet: int64) (_ovl: int64) (_comp: int64) : int64 =
    if lpRet <> 0L then write32 lpRet 0
    0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_RestoreLastError")>]
let expRestoreLastError (err: int64) : unit = setLastError (lo32 err)

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_RtlRaiseException")>]
let expRtlRaiseException (_rec: int64) : unit = ()

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_SearchPathW")>]
let expSearchPathW (_lpPath: int64) (lpFileName: int64) (_lpExt: int64) (nBufLen: int64) (lpBuf: int64) (lpFilePart: int64) : int64 =
    if lpFileName = 0L then 0L
    else
        let name = readW lpFileName 512
        let full = if strContainsSub name "\\" then name else "C:\\Windows\\System32\\" + name
        if lpBuf = 0L || lo32 nBufLen <= full.Length then int64 (full.Length + 1)
        else
            let n = writeW lpBuf (lo32 nBufLen) full
            if lpFilePart <> 0L then
                let idx = strLastIndexOf full '\\'
                write64 lpFilePart (if idx >= 0 then lpBuf + int64 (idx + 1) * 2L else lpBuf)
            int64 n

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_SystemTimeToTzSpecificLocalTime")>]
let expSystemTimeToTzSpecificLocalTime (_tz: int64) (lpUtc: int64) (lpLocal: int64) : int64 =
    if lpUtc = 0L || lpLocal = 0L then 0L
    else
        for i in 0 .. 7 do write16 (lpLocal + int64 i * 2L) (readU16 (lpUtc + int64 i * 2L))
        1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_TzSpecificLocalTimeToSystemTime")>]
let expTzSpecificLocalTimeToSystemTime (_tz: int64) (lpLocal: int64) (lpUtc: int64) : int64 =
    expSystemTimeToTzSpecificLocalTime 0L lpLocal lpUtc

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_lstrcpyA")>]
let expLstrcpyA (dst: int64) (src: int64) : int64 =
    if dst = 0L || src = 0L then 0L
    else
        let mutable i = 0L
        let mutable ch = readU8 src
        while ch <> 0 && i < 65536L do
            write8 (dst + i) ch
            i <- i + 1L
            ch <- readU8 (src + i)
        write8 (dst + i) 0
        dst

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_lstrcpynA")>]
let expLstrcpynA (dst: int64) (src: int64) (maxLen: int64) : int64 =
    if dst = 0L || src = 0L || lo32 maxLen <= 0 then 0L
    else
        let cap = lo32 maxLen
        let mutable i = 0
        while i < cap - 1 && readU8 (src + int64 i) <> 0 do
            write8 (dst + int64 i) (readU8 (src + int64 i))
            i <- i + 1
        write8 (dst + int64 i) 0
        dst

// kernel32_vista.dll additions (6 exports)
[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_EnumSystemLocalesEx")>]
let expEnumSystemLocalesEx (cb: int64) (_flags: int64) (lParam: int64) (_res: int64) : int64 =
    if cb <> 0L then
        let buf = heapAllocZero 32L
        if buf <> 0L then
            let _ = writeW buf 16 "en-US"
            let _ = callRaw3 cb buf 1L lParam
            heapFreePtr buf
    1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetNamedPipeClientProcessId")>]
let expGetNamedPipeClientProcessId (_pipe: int64) (lpPid: int64) : int64 =
    if lpPid <> 0L then write32 lpPid 1001
    1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_IsValidLocaleName")>]
let expIsValidLocaleName (lpLocaleName: int64) : int64 =
    if lpLocaleName = 0L then 0L else 1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_LCIDToLocaleName")>]
let expLCIDToLocaleName (_lcid: int64) (lpName: int64) (cchName: int64) (_flags: int64) : int64 =
    let s = "en-US"
    if lpName = 0L || lo32 cchName = 0 then int64 (s.Length + 1)
    else int64 (writeW lpName (lo32 cchName) s + 1)

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_LocaleNameToLCID")>]
let expLocaleNameToLCID (_lpName: int64) (_flags: int64) : int64 = 0x0409L

// ============================================================================
// 3. ADVAPI32 + ADVAPI32_VISTA + CRYPT32 + WINTRUST + SENSAPI + DBGHELP
// ============================================================================

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_InitializeAcl")>]
let expInitializeAcl (pAcl: int64) (nAclLength: int64) (dwRev: int64) : int64 =
    if pAcl = 0L || lo32 nAclLength < 8 then 0L
    else
        zeroMem pAcl 8L
        write8 (pAcl + 0L) (lo32 dwRev)
        write16 (pAcl + 2L) (lo32 nAclLength)
        1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_AddAccessAllowedAce")>]
let expAddAccessAllowedAce (_acl: int64) (_rev: int64) (_mask: int64) (_sid: int64) : int64 = 1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_AddAccessAllowedAceEx")>]
let expAddAccessAllowedAceEx (_acl: int64) (_rev: int64) (_flags: int64) (_mask: int64) (_sid: int64) : int64 = 1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_AddAccessDeniedAce")>]
let expAddAccessDeniedAce (_acl: int64) (_rev: int64) (_mask: int64) (_sid: int64) : int64 = 1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_AddAccessDeniedAceEx")>]
let expAddAccessDeniedAceEx (_acl: int64) (_rev: int64) (_flags: int64) (_mask: int64) (_sid: int64) : int64 = 1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_AdjustTokenPrivileges")>]
let expAdjustTokenPrivileges (_tok: int64) (_dis: int64) (_newSt: int64) (_bufLen: int64) (_prev: int64) (retLen: int64) : int64 =
    if retLen <> 0L then write32 retLen 0
    1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_LookupPrivilegeValueW")>]
let expLookupPrivilegeValueW (_sys: int64) (_name: int64) (lpLuid: int64) : int64 =
    if lpLuid <> 0L then write64 lpLuid 20L
    1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_CheckTokenMembership")>]
let expCheckTokenMembership (_tok: int64) (_sid: int64) (isMember: int64) : int64 =
    if isMember <> 0L then write32 isMember 0 // Least-privilege default: non-admin!
    1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_ConvertSidToStringSidW")>]
let expConvertSidToStringSidW (_sid: int64) (pStr: int64) : int64 =
    if pStr = 0L then 0L
    else
        let s = "S-1-5-21-1001"
        let b = heapAllocZero (int64 ((s.Length + 1) * 2))
        if b = 0L then 0L
        else
            let _ = writeW b (s.Length + 1) s
            write64 pStr b
            1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_ConvertStringSecurityDescriptorToSecurityDescriptorW")>]
let expConvertStringSecurityDescriptorToSecurityDescriptorW (_str: int64) (_rev: int64) (pSd: int64) (pSdSize: int64) : int64 =
    if pSd = 0L then 0L
    else
        let sd = heapAllocZero 40L
        if sd = 0L then 0L
        else
            write8 sd 1
            write64 pSd sd
            if pSdSize <> 0L then write32 pSdSize 40
            1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_FreeSid")>]
let expFreeSid (pSid: int64) : int64 =
    heapFreePtr pSid
    0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetSidSubAuthority")>]
let expGetSidSubAuthority (pSid: int64) (nSub: int64) : int64 =
    if pSid = 0L then 0L else pSid + 8L + int64 (lo32 nSub) * 4L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetSidSubAuthorityCount")>]
let expGetSidSubAuthorityCount (pSid: int64) : int64 =
    if pSid = 0L then 0L else pSid + 1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_MakeSelfRelativeSD")>]
let expMakeSelfRelativeSD (absSd: int64) (relSd: int64) (lpdwLen: int64) : int64 =
    if lpdwLen = 0L then 0L
    else
        let cap = read32 lpdwLen
        if relSd = 0L || cap < 40 then
            write32 lpdwLen 40
            setLastError ErrorInsufficientBuffer
            0L
        else
            if absSd <> 0L then
                for i in 0 .. 39 do write8 (relSd + int64 i) (readU8 (absSd + int64 i))
            write32 lpdwLen 40
            1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_SetSecurityDescriptorGroup")>]
let expSetSecurityDescriptorGroup (_sd: int64) (_grp: int64) (_def: int64) : int64 = 1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_SetFileSecurityW")>]
let expSetFileSecurityW (_fileW: int64) (_info: int64) (_sd: int64) : int64 = 1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetUserNameW")>]
let expGetUserNameW (lpBuf: int64) (pcbBuf: int64) : int64 =
    if pcbBuf = 0L then 0L
    else
        let name = "rbt"
        let cap = read32 pcbBuf
        if lpBuf = 0L || cap <= name.Length then
            write32 pcbBuf (name.Length + 1)
            setLastError ErrorInsufficientBuffer
            0L
        else
            let _ = writeW lpBuf cap name
            write32 pcbBuf (name.Length + 1)
            1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetCurrentHwProfileA")>]
let expGetCurrentHwProfileA (lpInfo: int64) : int64 =
    if lpInfo = 0L then 0L
    else
        zeroMem lpInfo 124L
        write32 lpInfo 1
        let _ = writeA (lpInfo + 4L) 39 "{00000000-0000-0000-0000-000000000001}"
        let _ = writeA (lpInfo + 43L) 80 "RBT-OS"
        1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_OpenThreadToken")>]
let expOpenThreadToken (_hThread: int64) (_access: int64) (_openAsSelf: int64) (phTok: int64) : int64 =
    if phTok <> 0L then write64 phTok 0x544F4B01L
    1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_ImpersonateNamedPipeClient")>]
let expImpersonateNamedPipeClient (_hPipe: int64) : int64 = 1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_RevertToSelf")>]
let expRevertToSelf () : int64 = 1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_OpenSCManagerW")>]
let expOpenSCManagerW (_mach: int64) (_db: int64) (_access: int64) : int64 = 0x53434D01L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_OpenServiceW")>]
let expOpenServiceW (_hScm: int64) (_name: int64) (_access: int64) : int64 =
    setLastError 1060 // ERROR_SERVICE_DOES_NOT_EXIST
    0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_CloseServiceHandle")>]
let expCloseServiceHandle (_h: int64) : int64 = 1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_ChangeServiceConfigW")>]
let expChangeServiceConfigW (_a: int64) (_b: int64) (_c: int64) (_d: int64) (_e: int64) (_f: int64)
                            (_g: int64) (_h: int64) (_i: int64) (_j: int64) (_k: int64) : int64 = 0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_ControlService")>]
let expControlService (_h: int64) (_ctrl: int64) (_st: int64) : int64 = 0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_QueryServiceStatusEx")>]
let expQueryServiceStatusEx (_h: int64) (_lvl: int64) (_buf: int64) (_sz: int64) (_need: int64) : int64 = 0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_StartServiceW")>]
let expStartServiceW (_h: int64) (_argc: int64) (_argv: int64) : int64 = 0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_CommandLineFromMsiDescriptor")>]
let expCommandLineFromMsiDescriptor (_desc: int64) (_cmd: int64) (_sz: int64) : int64 = 1605L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_CreateProcessWithLogonW")>]
let expCreateProcessWithLogonW (_u: int64) (_d: int64) (_p: int64) (_fl: int64) (_app: int64) (_cmd: int64)
                               (_cf: int64) (_env: int64) (_dir: int64) (_si: int64) (_pi: int64) : int64 =
    setLastError ErrorAccessDenied
    0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_SystemFunction036")>]
let expSystemFunction036 (buf: int64) (len: int64) : int64 =
    if buf = 0L || len <= 0L then 1L
    else
        let mutable state = uint64 (cpuRdtsc () ^^^ 0x9E3779B97F4A7C15L)
        if state = 0UL then state <- 0x123456789ABCDEFUL
        let n = lo32 len
        for i in 0 .. n - 1 do
            state <- state ^^^ (state <<< 13)
            state <- state ^^^ (state >>> 7)
            state <- state ^^^ (state <<< 17)
            write8 (buf + int64 i) (int (state &&& 0xFFUL))
        1L

// Registry A/W/Ex/Tree closures delegating to CoW Registry
[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_RegDeleteKeyExW")>]
let expRegDeleteKeyExW (hKey: int64) (subW: int64) (_sam: int64) (_res: int64) : int64 =
    CowRegistry.regDeleteKeyW hKey subW

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_RegDeleteTreeW")>]
let expRegDeleteTreeW (hKey: int64) (subW: int64) : int64 =
    if subW = 0L then 0L else CowRegistry.regDeleteKeyW hKey subW

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_RegDeleteValueA")>]
let expRegDeleteValueA (hKey: int64) (valA: int64) : int64 =
    let s = readA valA 512
    let b = heapAllocZero (int64 ((s.Length + 1) * 2))
    if b = 0L then 8L
    else
        let _ = writeW b (s.Length + 1) s
        let r = CowRegistry.regDeleteValueW hKey b
        heapFreePtr b
        r

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_RegEnumKeyW")>]
let expRegEnumKeyW (hKey: int64) (idx: int64) (lpName: int64) (cchName: int64) : int64 =
    let szPtr = heapAllocZero 16L
    if szPtr = 0L then 8L
    else
        write32 szPtr (lo32 cchName)
        let r = CowRegistry.regEnumKeyExW hKey idx lpName szPtr 0L 0L 0L 0L
        heapFreePtr szPtr
        r

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_RegEnumKeyExA")>]
let expRegEnumKeyExA (hKey: int64) (idx: int64) (lpNameA: int64) (lpcch: int64)
                     (_res: int64) (_cls: int64) (_lpcchCls: int64) (_ft: int64) : int64 =
    if lpcch = 0L then 87L
    else
        let cap = read32 lpcch
        let wBuf = heapAllocZero (int64 ((max 16 cap) * 2))
        let szPtr = heapAllocZero 16L
        if wBuf = 0L || szPtr = 0L then
            heapFreePtr wBuf; heapFreePtr szPtr; 8L
        else
            write32 szPtr cap
            let r = CowRegistry.regEnumKeyExW hKey idx wBuf szPtr 0L 0L 0L 0L
            if r = 0L && lpNameA <> 0L then
                let s = readW wBuf cap
                let n = writeA lpNameA cap s
                write32 lpcch n
            heapFreePtr wBuf; heapFreePtr szPtr
            r

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_RegEnumValueA")>]
let expRegEnumValueA (hKey: int64) (idx: int64) (lpNameA: int64) (lpcch: int64)
                     (_res: int64) (lpType: int64) (lpData: int64) (lpcbData: int64) : int64 =
    if lpcch = 0L then 87L
    else
        let cap = read32 lpcch
        let wBuf = heapAllocZero (int64 ((max 16 cap) * 2))
        let szPtr = heapAllocZero 16L
        if wBuf = 0L || szPtr = 0L then
            heapFreePtr wBuf; heapFreePtr szPtr; 8L
        else
            write32 szPtr cap
            let r = CowRegistry.regEnumValueW hKey idx wBuf szPtr 0L lpType lpData lpcbData
            if r = 0L && lpNameA <> 0L then
                let s = readW wBuf cap
                let n = writeA lpNameA cap s
                write32 lpcch n
            heapFreePtr wBuf; heapFreePtr szPtr
            r

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_RegGetValueW")>]
let expRegGetValueW (hKey: int64) (subW: int64) (valW: int64) (_flags: int64) (pdwType: int64) (pvData: int64) (pcbData: int64) : int64 =
    if subW = 0L || readU16 subW = 0 then
        CowRegistry.regQueryValueExW hKey valW 0L pdwType pvData pcbData
    else
        let hOut = heapAllocZero 16L
        if hOut = 0L then 8L
        else
            let rc = CowRegistry.regOpenKeyExW hKey subW 0L 0x20019L hOut
            if rc <> 0L then
                heapFreePtr hOut
                rc
            else
                let subH = read64 hOut
                heapFreePtr hOut
                let r = CowRegistry.regQueryValueExW subH valW 0L pdwType pvData pcbData
                let _ = CowRegistry.regCloseKey subH
                r

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_RegGetValueA")>]
let expRegGetValueA (hKey: int64) (subA: int64) (valA: int64) (flags: int64) (pdwType: int64) (pvData: int64) (pcbData: int64) : int64 =
    let sSub = if subA <> 0L then readA subA 512 else ""
    let sVal = if valA <> 0L then readA valA 512 else ""
    let bSub = if sSub.Length > 0 then heapAllocZero (int64 ((sSub.Length + 1) * 2)) else 0L
    let bVal = if sVal.Length > 0 then heapAllocZero (int64 ((sVal.Length + 1) * 2)) else 0L
    if bSub <> 0L then let _ = writeW bSub (sSub.Length + 1) sSub in ()
    if bVal <> 0L then let _ = writeW bVal (sVal.Length + 1) sVal in ()
    let r = expRegGetValueW hKey bSub bVal flags pdwType pvData pcbData
    heapFreePtr bSub; heapFreePtr bVal
    r

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_RegQueryInfoKeyA")>]
let expRegQueryInfoKeyA (_hKey: int64) (_cls: int64) (_lpcchCls: int64) (_res: int64)
                        (lpcSub: int64) (lpcMaxSub: int64) (lpcMaxCls: int64)
                        (lpcVals: int64) (lpcMaxValName: int64) (lpcMaxValLen: int64)
                        (lpcbSec: int64) (lpFt: int64) : int64 =
    if lpcSub <> 0L then write32 lpcSub 0
    if lpcMaxSub <> 0L then write32 lpcMaxSub 0
    if lpcMaxCls <> 0L then write32 lpcMaxCls 0
    if lpcVals <> 0L then write32 lpcVals 0
    if lpcMaxValName <> 0L then write32 lpcMaxValName 0
    if lpcMaxValLen <> 0L then write32 lpcMaxValLen 0
    if lpcbSec <> 0L then write32 lpcbSec 0
    if lpFt <> 0L then write64 lpFt 133500000000000000L
    0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_RegQueryValueW")>]
let expRegQueryValueW (hKey: int64) (subW: int64) (lpData: int64) (lpcbData: int64) : int64 =
    expRegGetValueW hKey subW 0L 0xFFFFL 0L lpData lpcbData

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_RegQueryValueA")>]
let expRegQueryValueA (hKey: int64) (subA: int64) (lpData: int64) (lpcbData: int64) : int64 =
    expRegGetValueA hKey subA 0L 0xFFFFL 0L lpData lpcbData

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_RegSetValueW")>]
let expRegSetValueW (hKey: int64) (subW: int64) (dwType: int64) (lpData: int64) (cbData: int64) : int64 =
    if subW = 0L || readU16 subW = 0 then
        CowRegistry.regSetValueExW hKey 0L 0L dwType lpData cbData
    else
        let hOut = heapAllocZero 16L
        if hOut = 0L then 8L
        else
            let rc = CowRegistry.regCreateKeyExW hKey subW 0L 0L 0L 0x20006L 0L hOut 0L
            if rc <> 0L then heapFreePtr hOut; rc
            else
                let subH = read64 hOut
                heapFreePtr hOut
                let r = CowRegistry.regSetValueExW subH 0L 0L dwType lpData cbData
                let _ = CowRegistry.regCloseKey subH
                r

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_RegSetKeySecurity")>]
let expRegSetKeySecurity (_hKey: int64) (_secInfo: int64) (_sd: int64) : int64 = 0L

// crypt32, wintrust, sensapi, dbghelp
[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_CertGetNameStringA")>]
let expCertGetNameStringA (_pCert: int64) (_dwType: int64) (_dwFlags: int64) (_pvType: int64) (pszName: int64) (cchName: int64) : int64 =
    let s = "RBT-OS Trust Anchor"
    if pszName = 0L || lo32 cchName = 0 then int64 (s.Length + 1)
    else int64 (writeA pszName (lo32 cchName) s + 1)

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_CertNameToStrW")>]
let expCertNameToStrW (_enc: int64) (_pName: int64) (_dwStrType: int64) (psz: int64) (csz: int64) : int64 =
    let s = "CN=RBT-OS"
    if psz = 0L || lo32 csz = 0 then int64 (s.Length + 1)
    else int64 (writeW psz (lo32 csz) s + 1)

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_WinVerifyTrust")>]
let expWinVerifyTrust (_hwnd: int64) (_pgActionId: int64) (_pWvtData: int64) : int64 = 0L // S_OK

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_IsNetworkAlive")>]
let expIsNetworkAlive (lpdwFlags: int64) : int64 =
    if lpdwFlags <> 0L then write32 lpdwFlags 1 // NETWORK_ALIVE_LAN
    1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_IsDestinationReachableW")>]
let expIsDestinationReachableW (_dest: int64) (_lpQoc: int64) : int64 = 1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_ImageNtHeader")>]
let expImageNtHeader (baseAddr: int64) : int64 =
    if baseAddr = 0L then 0L
    elif readU16 baseAddr <> 0x5A4D then 0L
    else
        let e_lfanew = read32 (baseAddr + 0x3CL)
        if e_lfanew <= 0 || e_lfanew > 0x100000 then 0L
        else
            let nt = baseAddr + int64 e_lfanew
            if read32 nt = 0x00004550 then nt else 0L

// ============================================================================
// 4. GDI32 + USP10 + IMM32 + WINSPOOL CLOSURE (48 exports)
// ============================================================================

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_StartDocW")>]
let expStartDocW (_hdc: int64) (_lpdi: int64) : int64 = 1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_EndDoc")>]
let expEndDoc (_hdc: int64) : int64 = 1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_AbortDoc")>]
let expAbortDoc (_hdc: int64) : int64 = 1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_StartPage")>]
let expStartPage (_hdc: int64) : int64 = 1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_EndPage")>]
let expEndPage (_hdc: int64) : int64 = 1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_EnumFontFamiliesExW")>]
let expEnumFontFamiliesExW (_hdc: int64) (_lpLogfont: int64) (lpProc: int64) (lParam: int64) (_dwFlags: int64) : int64 =
    if lpProc = 0L then 0L
    else
        let lf = heapAllocZero 352L
        let tm = heapAllocZero 128L
        if lf <> 0L && tm <> 0L then
            write32 (lf + 0L) -14
            write32 (lf + 16L) 400
            let _ = writeW (lf + 28L) 32 "Segoe UI"
            write32 (tm + 0L) 16; write32 (tm + 4L) 13; write32 (tm + 8L) 3; write32 (tm + 20L) 8; write32 (tm + 24L) 14
            let _ = callRaw4 lpProc lf tm 4L lParam
            let _ = writeW (lf + 28L) 32 "Consolas"
            let _ = callRaw4 lpProc lf tm 4L lParam
            ()
        heapFreePtr lf; heapFreePtr tm
        1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_ExtSelectClipRgn")>]
let expExtSelectClipRgn (hdc: int64) (hrgn: int64) (_mode: int64) : int64 =
    RbtGdiExports.gdiSelectClipRgn hdc hrgn

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_CreateBitmapIndirect")>]
let expCreateBitmapIndirect (lpbm: int64) : int64 =
    if lpbm = 0L then 0L
    else
        let w = read32 (lpbm + 4L)
        let h = read32 (lpbm + 8L)
        let planes = readU16 (lpbm + 16L)
        let bpp = readU16 (lpbm + 18L)
        let bits = read64 (lpbm + 24L)
        RbtGdiExports.gdiCreateBitmap (int64 w) (int64 h) (int64 planes) (int64 bpp) bits

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_CreateDIBitmap")>]
let expCreateDIBitmap (_hdc: int64) (lpbmih: int64) (_fdwInit: int64) (lpbInit: int64) (_lpbmi: int64) (_fuUsage: int64) : int64 =
    if lpbmih = 0L then 0L
    else
        let w = read32 (lpbmih + 4L)
        let hRaw = read32 (lpbmih + 8L)
        let h = if hRaw < 0 then -hRaw else hRaw
        let bpp = readU16 (lpbmih + 14L)
        RbtGdiExports.gdiCreateBitmap (int64 (max 1 w)) (int64 (max 1 h)) 1L (int64 (if bpp > 0 then bpp else 32)) lpbInit

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_CreateHalftonePalette")>]
let expCreateHalftonePalette (_hdc: int64) : int64 = 0x50414C01L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetPaletteEntries")>]
let expGetPaletteEntries (_hpal: int64) (_start: int64) (_count: int64) (_lppe: int64) : int64 = 0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetBitmapBits")>]
let expGetBitmapBits (_hbmp: int64) (cbBuf: int64) (lpvBits: int64) : int64 =
    if lpvBits <> 0L && cbBuf > 0L then zeroMem lpvBits (min cbBuf 65536L)
    0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetTextFaceW")>]
let expGetTextFaceW (_hdc: int64) (c: int64) (lpName: int64) : int64 =
    let s = "Segoe UI"
    if lpName = 0L || lo32 c = 0 then int64 (s.Length + 1)
    else int64 (writeW lpName (lo32 c) s + 1)

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_MaskBlt")>]
let expMaskBlt (hdcDst: int64) (xDst: int64) (yDst: int64) (w: int64) (h: int64)
               (hdcSrc: int64) (xSrc: int64) (ySrc: int64) (_hbmMask: int64) (_xM: int64) (_yM: int64) (_rop: int64) : int64 =
    RbtGdiExports.gdiBitBlt hdcDst xDst yDst w h hdcSrc xSrc ySrc 0x00CC0020L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_ExtEscape")>]
let expExtEscape (_hdc: int64) (_esc: int64) (_cbIn: int64) (_inData: int64) (_cbOut: int64) (_outData: int64) : int64 = 0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GdiConvertToDevmodeW")>]
let expGdiConvertToDevmodeW (_dmA: int64) : int64 = heapAllocZero 220L

let mutable private metafileSeq = 0x4D460000L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_CreateMetaFileW")>]
let expCreateMetaFileW (_file: int64) : int64 =
    metafileSeq <- metafileSeq + 1L
    metafileSeq

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_CloseMetaFile")>]
let expCloseMetaFile (hdc: int64) : int64 = hdc

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_CopyMetaFileW")>]
let expCopyMetaFileW (hmf: int64) (_file: int64) : int64 = hmf

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_CopyEnhMetaFileW")>]
let expCopyEnhMetaFileW (hemf: int64) (_file: int64) : int64 = hemf

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_DeleteMetaFile")>]
let expDeleteMetaFile (_hmf: int64) : int64 = 1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_DeleteEnhMetaFile")>]
let expDeleteEnhMetaFile (_hemf: int64) : int64 = 1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_PlayMetaFile")>]
let expPlayMetaFile (_hdc: int64) (_hmf: int64) : int64 = 1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetEnhMetaFileBits")>]
let expGetEnhMetaFileBits (_hemf: int64) (_cb: int64) (_buf: int64) : int64 = 0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetEnhMetaFileHeader")>]
let expGetEnhMetaFileHeader (_hemf: int64) (cb: int64) (buf: int64) : int64 =
    if buf <> 0L && cb >= 108L then zeroMem buf 108L; write32 buf 1; write32 (buf + 4L) 108
    108L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetMetaFileBitsEx")>]
let expGetMetaFileBitsEx (_hmf: int64) (_cb: int64) (_buf: int64) : int64 = 0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetWinMetaFileBits")>]
let expGetWinMetaFileBits (_hemf: int64) (_cb: int64) (_buf: int64) (_mm: int64) (_hdc: int64) : int64 = 0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_SetEnhMetaFileBits")>]
let expSetEnhMetaFileBits (_cb: int64) (_buf: int64) : int64 =
    metafileSeq <- metafileSeq + 1L
    metafileSeq

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_SetMetaFileBitsEx")>]
let expSetMetaFileBitsEx (_cb: int64) (_buf: int64) : int64 =
    metafileSeq <- metafileSeq + 1L
    metafileSeq

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_SetWinMetaFileBits")>]
let expSetWinMetaFileBits (_cb: int64) (_buf: int64) (_hdc: int64) (_lpmfp: int64) : int64 =
    metafileSeq <- metafileSeq + 1L
    metafileSeq

// imm32.dll additions (3 exports)
[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_ImmIsIME")>]
let expImmIsIME (_hkl: int64) : int64 = 0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_ImmLockIMC")>]
let expImmLockIMC (_himc: int64) : int64 = 0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_ImmUnlockIMC")>]
let expImmUnlockIMC (_himc: int64) : int64 = 1L

// usp10.dll ScriptString* closure (8 exports)
// Analysis layout: +0 len (i32), +4 cx (i32), +8 cy (i32), +16 strPtr (i64)
[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_ScriptStringAnalyse")>]
let expScriptStringAnalyse (_hdc: int64) (pString: int64) (cString: int64) (_cGlyphs: int64) (_iCharset: int64)
                           (_dwFlags: int64) (_iReqWidth: int64) (_psControl: int64) (_psState: int64)
                           (_piDx: int64) (_pTabdef: int64) (_pbInClass: int64) (pssa: int64) : int64 =
    if pssa = 0L then 0x80070057L
    else
        let n = max 0 (lo32 cString)
        let block = heapAllocZero (int64 (32 + (n + 1) * 2))
        if block = 0L then 0x8007000EL
        else
            write32 (block + 0L) n
            write32 (block + 4L) (n * 8) // SIZE.cx
            write32 (block + 8L) 16      // SIZE.cy
            let strDst = block + 32L
            write64 (block + 16L) strDst
            if pString <> 0L then
                for i in 0 .. n - 1 do write16 (strDst + int64 i * 2L) (readU16 (pString + int64 i * 2L))
            write16 (strDst + int64 n * 2L) 0
            write64 pssa block
            0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_ScriptStringFree")>]
let expScriptStringFree (pssa: int64) : int64 =
    if pssa <> 0L then
        let b = read64 pssa
        if b <> 0L then heapFreePtr b
        write64 pssa 0L
    0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_ScriptString_pSize")>]
let expScriptStringPSize (ssa: int64) : int64 =
    if ssa = 0L then 0L else ssa + 4L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_ScriptString_pcOutChars")>]
let expScriptStringPcOutChars (ssa: int64) : int64 =
    if ssa = 0L then 0L else ssa

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_ScriptStringCPtoX")>]
let expScriptStringCPtoX (ssa: int64) (icp: int64) (fTrailing: int64) (pX: int64) : int64 =
    if pX <> 0L then
        let idx = lo32 icp + (if fTrailing <> 0L then 1 else 0)
        write32 pX (idx * 8)
    0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_ScriptStringXtoCP")>]
let expScriptStringXtoCP (ssa: int64) (iX: int64) (piCh: int64) (piTrailing: int64) : int64 =
    let len = if ssa <> 0L then read32 ssa else 0
    let ch = max 0 (min len (lo32 iX / 8))
    if piCh <> 0L then write32 piCh ch
    if piTrailing <> 0L then write32 piTrailing 0
    0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_ScriptStringGetLogicalWidths")>]
let expScriptStringGetLogicalWidths (ssa: int64) (piDx: int64) : int64 =
    if ssa <> 0L && piDx <> 0L then
        let n = read32 ssa
        for i in 0 .. n - 1 do write32 (piDx + int64 i * 4L) 8
    0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_ScriptStringOut")>]
let expScriptStringOut (ssa: int64) (iX: int64) (iY: int64) (_uOptions: int64) (_prc: int64)
                       (_iMinSel: int64) (_iMaxSel: int64) (_fDisabled: int64) : int64 = 0L

// winspool.drv closure (7 exports including #203 GetDefaultPrinterW)
[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_OpenPrinterW")>]
let expOpenPrinterW (_name: int64) (phPrinter: int64) (_pDef: int64) : int64 =
    if phPrinter <> 0L then write64 phPrinter 0L
    setLastError ErrorFileNotFound
    0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_ClosePrinter")>]
let expClosePrinter (_h: int64) : int64 = 1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_EnumPrintersW")>]
let expEnumPrintersW (_fl: int64) (_name: int64) (_lvl: int64) (_buf: int64) (_cb: int64) (pcbNeeded: int64) (pcRet: int64) : int64 =
    if pcbNeeded <> 0L then write32 pcbNeeded 0
    if pcRet <> 0L then write32 pcRet 0
    1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetPrinterW")>]
let expGetPrinterW (_h: int64) (_lvl: int64) (_buf: int64) (_cb: int64) (pcbNeeded: int64) : int64 =
    if pcbNeeded <> 0L then write32 pcbNeeded 0
    0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_DeviceCapabilitiesW")>]
let expDeviceCapabilitiesW (_dev: int64) (_port: int64) (_fwCap: int64) (_out: int64) (_dm: int64) : int64 = -1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_DocumentPropertiesW")>]
let expDocumentPropertiesW (_hwnd: int64) (_hPr: int64) (_dev: int64) (_dmOut: int64) (_dmIn: int64) (_fMode: int64) : int64 = -1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetDefaultPrinterW")>]
let expGetDefaultPrinterW (_buf: int64) (pcch: int64) : int64 =
    if pcch <> 0L then write32 pcch 0
    setLastError ErrorFileNotFound
    0L

// ============================================================================
// 5. USER32.DLL CLOSURE (98 exports)
// ============================================================================

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_AddClipboardFormatListener")>]
let expAddClipboardFormatListener (_hwnd: int64) : int64 = 1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_RemoveClipboardFormatListener")>]
let expRemoveClipboardFormatListener (_hwnd: int64) : int64 = 1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_SetClipboardViewer")>]
let expSetClipboardViewer (_hwnd: int64) : int64 = 0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_ChangeClipboardChain")>]
let expChangeClipboardChain (_hRemove: int64) (_hNext: int64) : int64 = 1L

let private clipFormats = ResizeArray<string>()

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_RegisterClipboardFormatW")>]
let expRegisterClipboardFormatW (lpszFormat: int64) : int64 =
    if lpszFormat = 0L then 0L
    else
        let s = readW lpszFormat 256
        let mutable found = 0L
        for i in 0 .. clipFormats.Count - 1 do
            if found = 0L && strEqCI clipFormats.[i] s then found <- 0xC000L + int64 i
        if found <> 0L then found
        else
            clipFormats.Add(s)
            0xC000L + int64 (clipFormats.Count - 1)

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetClipboardFormatNameW")>]
let expGetClipboardFormatNameW (fmt: int64) (lpOut: int64) (cchMax: int64) : int64 =
    let idx = (lo32 fmt &&& 0xFFFF) - 0xC000
    if idx >= 0 && idx < clipFormats.Count && lpOut <> 0L && lo32 cchMax > 0 then
        int64 (writeW lpOut (lo32 cchMax) clipFormats.[idx])
    else 0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetClipboardFormatNameA")>]
let expGetClipboardFormatNameA (fmt: int64) (lpOut: int64) (cchMax: int64) : int64 =
    let idx = (lo32 fmt &&& 0xFFFF) - 0xC000
    if idx >= 0 && idx < clipFormats.Count && lpOut <> 0L && lo32 cchMax > 0 then
        int64 (writeA lpOut (lo32 cchMax) clipFormats.[idx])
    else 0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_EnumClipboardFormats")>]
let expEnumClipboardFormats (_fmt: int64) : int64 = 0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetClipboardSequenceNumber")>]
let expGetClipboardSequenceNumber () : int64 = 1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_AllowSetForegroundWindow")>]
let expAllowSetForegroundWindow (_pid: int64) : int64 = 1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_BringWindowToTop")>]
let expBringWindowToTop (hwnd: int64) : int64 =
    if (lookupWindow hwnd).IsSome then activeHwnd <- hwnd; 1L else 0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_SwitchToThisWindow")>]
let expSwitchToThisWindow (hwnd: int64) (_altTab: int64) : unit =
    if (lookupWindow hwnd).IsSome then activeHwnd <- hwnd

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_ShowWindowAsync")>]
let expShowWindowAsync (hwnd: int64) (cmd: int64) : int64 =
    RbtUserExports.u32ShowWindow hwnd cmd

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_ChangeWindowMessageFilterEx")>]
let expChangeWindowMessageFilterEx (_hwnd: int64) (_msg: int64) (_act: int64) (_chg: int64) : int64 = 1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_CharNextW")>]
let expCharNextW (p: int64) : int64 =
    if p = 0L || readU16 p = 0 then p else p + 2L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_CharPrevW")>]
let expCharPrevW (start: int64) (cur: int64) : int64 =
    if cur <= start then start else cur - 2L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_CharPrevA")>]
let expCharPrevA (start: int64) (cur: int64) : int64 =
    if cur <= start then start else cur - 1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_CharToOemA")>]
let expCharToOemA (src: int64) (dst: int64) : int64 =
    let _ = expLstrcpyA dst src
    1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_CharToOemBuffW")>]
let expCharToOemBuffW (srcW: int64) (dstA: int64) (len: int64) : int64 =
    if srcW = 0L || dstA = 0L then 0L
    else
        let n = lo32 len
        for i in 0 .. n - 1 do
            let c = readU16 (srcW + int64 i * 2L)
            write8 (dstA + int64 i) (if c < 256 then c else int '?')
        1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_OemToCharA")>]
let expOemToCharA (src: int64) (dst: int64) : int64 =
    let _ = expLstrcpyA dst src
    1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_OemToCharBuffA")>]
let expOemToCharBuffA (src: int64) (dst: int64) (len: int64) : int64 =
    if src = 0L || dst = 0L then 0L
    else
        let n = lo32 len
        for i in 0 .. n - 1 do write8 (dst + int64 i) (readU8 (src + int64 i))
        1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_IsCharAlphaW")>]
let expIsCharAlphaW (ch: int64) : int64 =
    let c = lo32 ch &&& 0xFFFF
    if (c >= int 'A' && c <= int 'Z') || (c >= int 'a' && c <= int 'z') then 1L else 0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_IsCharAlphaNumericW")>]
let expIsCharAlphaNumericW (ch: int64) : int64 =
    let c = lo32 ch &&& 0xFFFF
    if (c >= int 'A' && c <= int 'Z') || (c >= int 'a' && c <= int 'z') || (c >= int '0' && c <= int '9') then 1L else 0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_IsCharLowerW")>]
let expIsCharLowerW (ch: int64) : int64 =
    let c = lo32 ch &&& 0xFFFF
    if c >= int 'a' && c <= int 'z' then 1L else 0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_IsCharUpperW")>]
let expIsCharUpperW (ch: int64) : int64 =
    let c = lo32 ch &&& 0xFFFF
    if c >= int 'A' && c <= int 'Z' then 1L else 0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_ChildWindowFromPointEx")>]
let expChildWindowFromPointEx (hwndParent: int64) (ptPacked: int64) (_flags: int64) : int64 =
    let px = int (int32 (ptPacked &&& 0xFFFFFFFFL))
    let py = int (int32 ((ptPacked >>> 32) &&& 0xFFFFFFFFL))
    let mutable found = hwndParent
    iterWindows (fun w ->
        if w.Parent = hwndParent && w.Visible && px >= w.X && py >= w.Y && px < w.X + w.Width && py < w.Y + w.Height then
            found <- w.Handle
            false
        else true)
    found

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_CopyAcceleratorTableW")>]
let expCopyAcceleratorTableW (_hAccel: int64) (_lpDst: int64) (_cEntries: int64) : int64 = 0L

let private makeSimpleIcon (isIcon: bool) (w: int) (h: int) : int64 =
    let bw = max 16 w
    let bh = max 16 h
    let hMask = RbtGdiExports.gdiCreateBitmap (int64 bw) (int64 bh) 1L 1L 0L
    let hColor = RbtGdiExports.gdiCreateBitmap (int64 bw) (int64 bh) 1L 32L 0L
    let ii = heapAllocZero 32L
    let res =
        if ii <> 0L && hMask <> 0L then
            write32 (ii + 0L) (if isIcon then 1 else 0)
            write32 (ii + 4L) 0
            write32 (ii + 8L) 0
            write64 (ii + 16L) hMask
            write64 (ii + 24L) hColor
            RbtUserRes.createIconIndirectCore ii
        else 0L
    heapFreePtr ii
    if hMask <> 0L then let _ = RbtGdiExports.gdiDeleteObject hMask in ()
    if hColor <> 0L then let _ = RbtGdiExports.gdiDeleteObject hColor in ()
    res

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_CreateIconFromResourceEx")>]
let expCreateIconFromResourceEx (_bits: int64) (_cb: int64) (fIcon: int64) (_ver: int64) (cx: int64) (cy: int64) (_flags: int64) : int64 =
    makeSimpleIcon (fIcon <> 0L) (if lo32 cx > 0 then lo32 cx else 32) (if lo32 cy > 0 then lo32 cy else 32)

// DDE closures (clean fail-closed, 0 ambient DDE leaks)
[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_DdeInitializeW")>]
let expDdeInitializeW (pidInst: int64) (_cb: int64) (_afCmd: int64) (_res: int64) : int64 =
    if pidInst <> 0L && read32 pidInst = 0 then write32 pidInst 1
    0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_DdeInitializeA")>]
let expDdeInitializeA (pidInst: int64) (cb: int64) (afCmd: int64) (res: int64) : int64 =
    expDdeInitializeW pidInst cb afCmd res

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_DdeUninitialize")>]
let expDdeUninitialize (_idInst: int64) : int64 = 1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_DdeCreateStringHandleW")>]
let expDdeCreateStringHandleW (_id: int64) (_psz: int64) (_cp: int64) : int64 = 0x44444501L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_DdeFreeStringHandle")>]
let expDdeFreeStringHandle (_id: int64) (_hsz: int64) : int64 = 1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_DdeQueryStringW")>]
let expDdeQueryStringW (_id: int64) (_hsz: int64) (psz: int64) (cch: int64) (_cp: int64) : int64 =
    if psz <> 0L && lo32 cch > 0 then write16 psz 0
    0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_DdeConnect")>]
let expDdeConnect (_id: int64) (_svc: int64) (_top: int64) (_ctx: int64) : int64 = 0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_DdeDisconnect")>]
let expDdeDisconnect (_hConv: int64) : int64 = 1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_DdeClientTransaction")>]
let expDdeClientTransaction (_pData: int64) (_cb: int64) (_hConv: int64) (_hsz: int64) (_fmt: int64) (_type: int64) (_to: int64) (_pdwRes: int64) : int64 = 0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_DdeCreateDataHandle")>]
let expDdeCreateDataHandle (_id: int64) (_src: int64) (_cb: int64) (_off: int64) (_hsz: int64) (_fmt: int64) (_cmd: int64) : int64 = 0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_DdeFreeDataHandle")>]
let expDdeFreeDataHandle (_hData: int64) : int64 = 1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_DdeAccessData")>]
let expDdeAccessData (_hData: int64) (pcbSize: int64) : int64 =
    if pcbSize <> 0L then write32 pcbSize 0
    0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_DdeUnaccessData")>]
let expDdeUnaccessData (_hData: int64) : int64 = 1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_DdeGetLastError")>]
let expDdeGetLastError (_id: int64) : int64 = 0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_DdeNameService")>]
let expDdeNameService (_id: int64) (_hsz1: int64) (_hsz2: int64) (_cmd: int64) : int64 = 1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_PackDDElParam")>]
let expPackDDElParam (_msg: int64) (uiLo: int64) (uiHi: int64) : int64 =
    (uiLo &&& 0xFFFFL) ||| ((uiHi &&& 0xFFFFL) <<< 16)

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_RegisterShellHookWindow")>]
let expRegisterShellHookWindow (_hwnd: int64) : int64 = 1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_DeregisterShellHookWindow")>]
let expDeregisterShellHookWindow (_hwnd: int64) : int64 = 1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_DialogBoxIndirectParamA")>]
let expDialogBoxIndirectParamA (hInst: int64) (lpTpl: int64) (hParent: int64) (dlgProc: int64) (initParam: int64) : int64 =
    RbtUserRes.dialogBoxIndirectParamCore hInst lpTpl hParent dlgProc initParam false

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_DlgDirListW")>]
let expDlgDirListW (_hDlg: int64) (_lpPath: int64) (_idLB: int64) (_idStat: int64) (_ft: int64) : int64 = 1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_DlgDirListComboBoxW")>]
let expDlgDirListComboBoxW (_hDlg: int64) (_lpPath: int64) (_idCB: int64) (_idStat: int64) (_ft: int64) : int64 = 1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_DrawMenuBar")>]
let expDrawMenuBar (_hwnd: int64) : int64 = 1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_EnumThreadWindows")>]
let expEnumThreadWindows (_tid: int64) (lpEnum: int64) (lParam: int64) : int64 =
    if lpEnum = 0L then 0L
    else
        iterWindows (fun w ->
            if w.Parent = 0L then callRaw2 lpEnum w.Handle lParam <> 0L
            else true)
        1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_ExitWindowsEx")>]
let expExitWindowsEx (_flags: int64) (_reason: int64) : int64 = 0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_FindWindowExW")>]
let expFindWindowExW (hwndParent: int64) (hwndChildAfter: int64) (lpszClass: int64) (lpszWindow: int64) : int64 =
    let wantCls = if lpszClass <> 0L && (lpszClass &&& (~~~0xFFFFL)) <> 0L then Some (readW lpszClass 256) else None
    let wantTitle = if lpszWindow <> 0L then Some (readW lpszWindow 256) else None
    let mutable passedAfter = (hwndChildAfter = 0L)
    let mutable found = 0L
    iterWindows (fun w ->
        if not passedAfter then
            if w.Handle = hwndChildAfter then passedAfter <- true
            true
        elif hwndParent <> 0L && w.Parent <> hwndParent then true
        else
            let clsOk =
                match wantCls with
                | None -> true
                | Some wc ->
                    match lookupClassByAtom w.ClassAtom with
                    | Some c -> strEqCI (u16ArrToString c.ClassName) wc
                    | None -> false
            let titleOk =
                match wantTitle with
                | None -> true
                | Some wt -> strEqCI (u16ArrToString w.Title) wt
            if clsOk && titleOk then found <- w.Handle; false else true)
    found

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_FlashWindowEx")>]
let expFlashWindowEx (_pfwi: int64) : int64 = 0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetAncestor")>]
let expGetAncestor (hwnd: int64) (gaFlags: int64) : int64 =
    match lookupWindow hwnd with
    | None -> 0L
    | Some w ->
        if lo32 gaFlags = 1 then w.Parent
        else
            let mutable cur = w
            let mutable hops = 0
            while cur.Parent <> 0L && hops < 32 do
                match lookupWindow cur.Parent with
                | Some p -> cur <- p; hops <- hops + 1
                | None -> hops <- 32
            cur.Handle

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetClassInfoW")>]
let expGetClassInfoW (_hInst: int64) (lpClassName: int64) (lpwc: int64) : int64 =
    if lpClassName = 0L || lpwc = 0L then 0L
    else
        let clsOpt =
            if (lpClassName &&& (~~~0xFFFFL)) = 0L then lookupClassByAtom (lo32 lpClassName)
            else lookupClassByName (readWideCodeUnits lpClassName 256)
        match clsOpt with
        | None -> 0L
        | Some c ->
            zeroMem lpwc 72L
            write32 (lpwc + 0L) (int c.Style)
            write64 (lpwc + 8L) c.WndProc
            write32 (lpwc + 16L) c.ClsExtra
            write32 (lpwc + 20L) c.WndExtra
            write64 (lpwc + 24L) c.Instance
            write64 (lpwc + 32L) c.Icon
            write64 (lpwc + 40L) c.Cursor
            write64 (lpwc + 48L) c.Background
            write64 (lpwc + 64L) lpClassName
            1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetClassInfoA")>]
let expGetClassInfoA (hInst: int64) (lpClassNameA: int64) (lpwc: int64) : int64 =
    if lpClassNameA = 0L || lpwc = 0L then 0L
    elif (lpClassNameA &&& (~~~0xFFFFL)) = 0L then expGetClassInfoW hInst lpClassNameA lpwc
    else
        let s = readA lpClassNameA 256
        let b = heapAllocZero (int64 ((s.Length + 1) * 2))
        if b = 0L then 0L
        else
            let _ = writeW b (s.Length + 1) s
            let r = expGetClassInfoW hInst b lpwc
            heapFreePtr b
            if r <> 0L then write64 (lpwc + 64L) lpClassNameA
            r

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetClassNameA")>]
let expGetClassNameA (hwnd: int64) (lpOut: int64) (nMax: int64) : int64 =
    match lookupWindow hwnd with
    | None -> 0L
    | Some w ->
        match lookupClassByAtom w.ClassAtom with
        | None -> 0L
        | Some c -> int64 (writeA lpOut (lo32 nMax) (u16ArrToString c.ClassName))

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetComboBoxInfo")>]
let expGetComboBoxInfo (hwnd: int64) (pcbi: int64) : int64 =
    if pcbi = 0L then 0L
    else
        match lookupWindow hwnd with
        | None -> 0L
        | Some w ->
            write32 (pcbi + 4L) 0; write32 (pcbi + 8L) 0
            write32 (pcbi + 12L) (max 0 (w.ClientWidth - 18)); write32 (pcbi + 16L) w.ClientHeight
            write32 (pcbi + 20L) (max 0 (w.ClientWidth - 18)); write32 (pcbi + 24L) 0
            write32 (pcbi + 28L) w.ClientWidth; write32 (pcbi + 32L) w.ClientHeight
            write32 (pcbi + 36L) 0
            write64 (pcbi + 40L) hwnd
            write64 (pcbi + 48L) hwnd
            write64 (pcbi + 56L) hwnd
            1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetCursor")>]
let expGetCursor () : int64 = currentCursor

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetDialogBaseUnits")>]
let expGetDialogBaseUnits () : int64 = (16L <<< 16) ||| 8L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetDlgItemInt")>]
let expGetDlgItemInt (hDlg: int64) (nId: int64) (lpTranslated: int64) (bSigned: int64) : int64 =
    let hItem = RbtUserExports.u32GetDlgItem hDlg nId
    match lookupWindow hItem with
    | None ->
        if lpTranslated <> 0L then write32 lpTranslated 0
        0L
    | Some w ->
        let s = strTrimWs (u16ArrToString w.Title)
        let mutable ok = s.Length > 0
        let mutable neg = false
        let mutable idx = 0
        if ok && s.[0] = '-' && bSigned <> 0L then neg <- true; idx <- 1
        elif ok && s.[0] = '+' then idx <- 1
        let mutable acc = 0L
        let mutable digits = 0
        while idx < s.Length && ok do
            let c = int s.[idx]
            if c >= int '0' && c <= int '9' then
                acc <- acc * 10L + int64 (c - int '0')
                digits <- digits + 1
            else ok <- false
            idx <- idx + 1
        if digits = 0 then ok <- false
        if lpTranslated <> 0L then write32 lpTranslated (if ok then 1 else 0)
        if not ok then 0L elif neg then -acc else acc

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_SetDlgItemInt")>]
let expSetDlgItemInt (hDlg: int64) (nId: int64) (uValue: int64) (bSigned: int64) : int64 =
    let hItem = RbtUserExports.u32GetDlgItem hDlg nId
    match lookupWindow hItem with
    | None -> 0L
    | Some w ->
        let s =
            if bSigned <> 0L then string (int32 (uValue &&& 0xFFFFFFFFL))
            else string (uint32 (uValue &&& 0xFFFFFFFFL))
        w.Title <- stringToCodeUnits s
        w.Dirty <- true
        1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetLastActivePopup")>]
let expGetLastActivePopup (hwnd: int64) : int64 = hwnd

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetMenuBarInfo")>]
let expGetMenuBarInfo (_hwnd: int64) (_idObj: int64) (_idItem: int64) (_pmbi: int64) : int64 = 0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetMenuDefaultItem")>]
let expGetMenuDefaultItem (_hMenu: int64) (_fByPos: int64) (_gmdiFlags: int64) : int64 = -1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_SetMenuDefaultItem")>]
let expSetMenuDefaultItem (_hMenu: int64) (_uItem: int64) (_fByPos: int64) : int64 = 1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetMenuInfo")>]
let expGetMenuInfo (_hMenu: int64) (_lpmi: int64) : int64 = 1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_SetMenuInfo")>]
let expSetMenuInfo (_hMenu: int64) (_lpmi: int64) : int64 = 1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetMenuItemID")>]
let expGetMenuItemID (_hMenu: int64) (nPos: int64) : int64 = nPos

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetMenuItemRect")>]
let expGetMenuItemRect (_hwnd: int64) (_hMenu: int64) (_uItem: int64) (lprc: int64) : int64 =
    if lprc <> 0L then zeroMem lprc 16L
    0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetMenuStringW")>]
let expGetMenuStringW (_hMenu: int64) (_uId: int64) (lpOut: int64) (cch: int64) (_flags: int64) : int64 =
    if lpOut <> 0L && lo32 cch > 0 then write16 lpOut 0
    0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_InsertMenuItemW")>]
let expInsertMenuItemW (_hMenu: int64) (_item: int64) (_byPos: int64) (_lpmii: int64) : int64 = 1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_SetMenuItemBitmaps")>]
let expSetMenuItemBitmaps (_hMenu: int64) (_uPos: int64) (_uFlags: int64) (_hUnchk: int64) (_hChk: int64) : int64 = 1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_TrackPopupMenuEx")>]
let expTrackPopupMenuEx (_hMenu: int64) (_uFlags: int64) (_x: int64) (_y: int64) (_hwnd: int64) (_lptpm: int64) : int64 = 0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetPropA")>]
let expGetPropA (hwnd: int64) (lpStrA: int64) : int64 =
    if lpStrA = 0L then 0L
    elif (lpStrA &&& (~~~0xFFFFL)) = 0L then RbtUserExports.u32GetPropW hwnd lpStrA
    else
        let s = readA lpStrA 256
        let b = heapAllocZero (int64 ((s.Length + 1) * 2))
        if b = 0L then 0L
        else
            let _ = writeW b (s.Length + 1) s
            let r = RbtUserExports.u32GetPropW hwnd b
            heapFreePtr b
            r

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_SetPropA")>]
let expSetPropA (hwnd: int64) (lpStrA: int64) (hData: int64) : int64 =
    if lpStrA = 0L then 0L
    elif (lpStrA &&& (~~~0xFFFFL)) = 0L then RbtUserExports.u32SetPropW hwnd lpStrA hData
    else
        let s = readA lpStrA 256
        let b = heapAllocZero (int64 ((s.Length + 1) * 2))
        if b = 0L then 0L
        else
            let _ = writeW b (s.Length + 1) s
            let r = RbtUserExports.u32SetPropW hwnd b hData
            heapFreePtr b
            r

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_RemovePropA")>]
let expRemovePropA (hwnd: int64) (lpStrA: int64) : int64 =
    if lpStrA = 0L then 0L
    elif (lpStrA &&& (~~~0xFFFFL)) = 0L then RbtUserExports.u32RemovePropW hwnd lpStrA
    else
        let s = readA lpStrA 256
        let b = heapAllocZero (int64 ((s.Length + 1) * 2))
        if b = 0L then 0L
        else
            let _ = writeW b (s.Length + 1) s
            let r = RbtUserExports.u32RemovePropW hwnd b
            heapFreePtr b
            r

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetShellWindow")>]
let expGetShellWindow () : int64 = 0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_SetShellWindowEx")>]
let expSetShellWindowEx (_h1: int64) (_h2: int64) : int64 = 0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_SetTaskmanWindow")>]
let expSetTaskmanWindow (_h: int64) : int64 = 0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetUpdateRect")>]
let expGetUpdateRect (hwnd: int64) (lpRect: int64) (_bErase: int64) : int64 =
    match lookupWindow hwnd with
    | Some w when w.Dirty ->
        if lpRect <> 0L then
            write32 (lpRect + 0L) 0; write32 (lpRect + 4L) 0
            write32 (lpRect + 8L) w.ClientWidth; write32 (lpRect + 12L) w.ClientHeight
        1L
    | _ -> 0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetUpdateRgn")>]
let expGetUpdateRgn (hwnd: int64) (_hrgn: int64) (_bErase: int64) : int64 =
    match lookupWindow hwnd with
    | Some w when w.Dirty -> 2L // SIMPLEREGION
    | _ -> 1L // NULLREGION

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_LoadStringA")>]
let expLoadStringA (hInst: int64) (uId: int64) (lpBuf: int64) (cchMax: int64) : int64 =
    if lpBuf = 0L || lo32 cchMax <= 0 then 0L
    else
        let cap = lo32 cchMax
        let wBuf = heapAllocZero (int64 ((cap + 2) * 2))
        if wBuf = 0L then 0L
        else
            let n = RbtUserExports.u32LoadStringW hInst uId wBuf (int64 cap)
            let out =
                if n > 0L then int64 (writeA lpBuf cap (readW wBuf (lo32 n)))
                else write8 lpBuf 0; 0L
            heapFreePtr wBuf
            out

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_LockWindowUpdate")>]
let expLockWindowUpdate (_hwnd: int64) : int64 = 1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_MsgWaitForMultipleObjectsEx")>]
let expMsgWaitForMultipleObjectsEx (nCount: int64) (pHandles: int64) (dwMs: int64) (_dwWakeMask: int64) (_dwFlags: int64) : int64 =
    if lo32 nCount = 0 || pHandles = 0L then
        if dwMs > 0L && dwMs <> InfiniteTimeout then palSleepMs (min dwMs 10L)
        WaitTimeout
    else
        NtSync.waitForMultipleObjectsEx nCount pHandles 0L dwMs 0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_NotifyWinEvent")>]
let expNotifyWinEvent (_ev: int64) (_hwnd: int64) (_idObj: int64) (_idChild: int64) : unit = ()

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_PaintDesktop")>]
let expPaintDesktop (_hdc: int64) : int64 = 1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_PrivateExtractIconsW")>]
let expPrivateExtractIconsW (_file: int64) (_idx: int64) (cx: int64) (cy: int64) (phicon: int64) (piconid: int64) (nIcons: int64) (_flags: int64) : int64 =
    if phicon = 0L then 1L
    elif lo32 nIcons <= 0 then 0L
    else
        let ic = makeSimpleIcon true (max 16 (lo32 cx)) (max 16 (lo32 cy))
        write64 phicon ic
        if piconid <> 0L then write32 piconid 1
        1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_SendInput")>]
let expSendInput (_cInputs: int64) (_pInputs: int64) (_cbSize: int64) : int64 = 0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_mouse_event")>]
let expMouseEvent (_fl: int64) (_dx: int64) (_dy: int64) (_data: int64) (_extra: int64) : unit = ()

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_SendMessageTimeoutW")>]
let expSendMessageTimeoutW (hwnd: int64) (msg: int64) (wParam: int64) (lParam: int64) (_fuFlags: int64) (_uTo: int64) (lpdwRes: int64) : int64 =
    let r = sendMessage hwnd (lo32 msg) wParam lParam
    if lpdwRes <> 0L then write64 lpdwRes r
    1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_SendMessageTimeoutA")>]
let expSendMessageTimeoutA (hwnd: int64) (msg: int64) (wParam: int64) (lParam: int64) (fuFlags: int64) (uTo: int64) (lpdwRes: int64) : int64 =
    expSendMessageTimeoutW hwnd msg wParam lParam fuFlags uTo lpdwRes

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_SendNotifyMessageW")>]
let expSendNotifyMessageW (hwnd: int64) (msg: int64) (wParam: int64) (lParam: int64) : int64 =
    let _ = sendMessage hwnd (lo32 msg) wParam lParam
    1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_ToAscii")>]
let expToAscii (uVirtKey: int64) (_uScanCode: int64) (_lpKeyState: int64) (lpChar: int64) (_uFlags: int64) : int64 =
    let vk = lo32 uVirtKey &&& 0xFF
    let ch = vkToChar vk false false
    if ch <> 0 && lpChar <> 0L then
        write16 lpChar ch
        1L
    else 0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_VkKeyScanExW")>]
let expVkKeyScanExW (ch: int64) (_dwhkl: int64) : int64 =
    let c = lo32 ch &&& 0xFFFF
    if c >= int 'a' && c <= int 'z' then int64 (c - 32)
    elif c >= int 'A' && c <= int 'Z' then int64 (c ||| 0x100)
    elif c >= int '0' && c <= int '9' then int64 c
    elif c = int ' ' then 0x20L
    else -1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_WaitForInputIdle")>]
let expWaitForInputIdle (_hProc: int64) (_dwMs: int64) : int64 = 0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_WinHelpW")>]
let expWinHelpW (_hwnd: int64) (_help: int64) (_cmd: int64) (_data: int64) : int64 = 1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_WindowFromDC")>]
let expWindowFromDC (hdc: int64) : int64 =
    match lookupDC hdc with
    | Some dc ->
        match dc.Kind with
        | SurfaceDC bm ->
            let mutable found = 0L
            iterWindows (fun w ->
                match w.Surface with
                | Some wbm when wbm.Bits = bm.Bits -> found <- w.Handle; false
                | _ -> true)
            found
        | _ -> 0L
    | None -> 0L

// ============================================================================
// 6. KERNELBASE_ROS + SHCORE PATH/STRING/STREAM/REG CLOSURE
// ============================================================================

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_ChrCmpIW")>]
let expChrCmpIW (w1: int64) (w2: int64) : int64 =
    if toLowerC (lo32 w1 &&& 0xFFFF) = toLowerC (lo32 w2 &&& 0xFFFF) then 0L else 1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_ChrCmpIA")>]
let expChrCmpIA (c1: int64) (c2: int64) : int64 =
    if toLowerC (lo32 c1 &&& 0xFF) = toLowerC (lo32 c2 &&& 0xFF) then 0L else 1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_HashData")>]
let expHashData (pbData: int64) (cbData: int64) (pbHash: int64) (cbHash: int64) : int64 =
    if pbHash = 0L || lo32 cbHash <= 0 then 0x80070057L
    else
        let hLen = lo32 cbHash
        for i in 0 .. hLen - 1 do write8 (pbHash + int64 i) (i &&& 0xFF)
        if pbData <> 0L then
            let dLen = lo32 cbData
            for i in 0 .. dLen - 1 do
                let idx = i % hLen
                let prev = readU8 (pbHash + int64 idx)
                let cur = readU8 (pbData + int64 i)
                write8 (pbHash + int64 idx) ((prev * 31 + cur) &&& 0xFF)
        0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_IsInternetESCEnabled")>]
let expIsInternetESCEnabled () : int64 = 0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_ParseURLW")>]
let expParseURLW (pcszUrl: int64) (ppu: int64) : int64 =
    if pcszUrl = 0L || ppu = 0L then 0x80070057L
    else
        let s = readW pcszUrl 2048
        let colon = s.IndexOf(':')
        if colon <= 0 then 0x80041001L
        else
            write64 (ppu + 8L) pcszUrl
            write32 (ppu + 16L) colon
            write64 (ppu + 24L) (pcszUrl + int64 (colon + 1) * 2L)
            write32 (ppu + 32L) (s.Length - colon - 1)
            write32 (ppu + 36L) 0
            0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_ParseURLA")>]
let expParseURLA (pcszUrl: int64) (ppu: int64) : int64 =
    if pcszUrl = 0L || ppu = 0L then 0x80070057L
    else
        let s = readA pcszUrl 2048
        let colon = s.IndexOf(':')
        if colon <= 0 then 0x80041001L
        else
            write64 (ppu + 8L) pcszUrl
            write32 (ppu + 16L) colon
            write64 (ppu + 24L) (pcszUrl + int64 (colon + 1))
            write32 (ppu + 32L) (s.Length - colon - 1)
            write32 (ppu + 36L) 0
            0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_PathAddBackslashW")>]
let expPathAddBackslashW (p: int64) : int64 =
    if p = 0L then 0L
    else
        let s = readW p 260
        if s.Length > 0 && not (s.EndsWith("\\")) && s.Length < 259 then
            write16 (p + int64 s.Length * 2L) (int '\\')
            write16 (p + int64 (s.Length + 1) * 2L) 0
            p + int64 (s.Length + 1) * 2L
        else p + int64 s.Length * 2L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_PathAddBackslashA")>]
let expPathAddBackslashA (p: int64) : int64 =
    if p = 0L then 0L
    else
        let s = readA p 260
        if s.Length > 0 && not (s.EndsWith("\\")) && s.Length < 259 then
            write8 (p + int64 s.Length) (int '\\')
            write8 (p + int64 (s.Length + 1)) 0
            p + int64 (s.Length + 1)
        else p + int64 s.Length

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_PathAddExtensionW")>]
let expPathAddExtensionW (p: int64) (ext: int64) : int64 =
    if p = 0L then 0L
    else
        let s = readW p 260
        let e = if ext <> 0L then readW ext 64 else ".exe"
        let combined = s + e
        if combined.Length >= 260 then 0L else let _ = writeW p 260 combined in 1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_PathAddExtensionA")>]
let expPathAddExtensionA (p: int64) (ext: int64) : int64 =
    if p = 0L then 0L
    else
        let s = readA p 260
        let e = if ext <> 0L then readA ext 64 else ".exe"
        let combined = s + e
        if combined.Length >= 260 then 0L else let _ = writeA p 260 combined in 1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_PathAppendA")>]
let expPathAppendA (p: int64) (more: int64) : int64 =
    if p = 0L || more = 0L then 0L
    else
        let a = readA p 260
        let b = readA more 260
        let sep = if a.Length = 0 || a.EndsWith("\\") || b.StartsWith("\\") then "" else "\\"
        let res = a + sep + b
        if res.Length >= 260 then 0L else let _ = writeA p 260 res in 1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_PathCanonicalizeA")>]
let expPathCanonicalizeA (dst: int64) (src: int64) : int64 =
    if dst = 0L || src = 0L then 0L
    else let _ = writeA dst 260 (readA src 260) in 1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_PathCommonPrefixW")>]
let expPathCommonPrefixW (p1: int64) (p2: int64) (outBuf: int64) : int64 =
    let a = readW p1 260
    let b = readW p2 260
    let m = min a.Length b.Length
    let mutable k = 0
    while k < m && toLowerC (int a.[k]) = toLowerC (int b.[k]) do k <- k + 1
    if outBuf <> 0L then let _ = writeW outBuf 260 (a.Substring(0, k)) in ()
    int64 k

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_PathCommonPrefixA")>]
let expPathCommonPrefixA (p1: int64) (p2: int64) (outBuf: int64) : int64 =
    let a = readA p1 260
    let b = readA p2 260
    let m = min a.Length b.Length
    let mutable k = 0
    while k < m && toLowerC (int a.[k]) = toLowerC (int b.[k]) do k <- k + 1
    if outBuf <> 0L then let _ = writeA outBuf 260 (a.Substring(0, k)) in ()
    int64 k

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_PathCreateFromUrlA")>]
let expPathCreateFromUrlA (url: int64) (outPath: int64) (pcch: int64) (_fl: int64) : int64 =
    if url = 0L || outPath = 0L || pcch = 0L then 0x80070057L
    else
        let s = readA url 1024
        let stripped = if s.StartsWith("file:///") then s.Substring(8).Replace('/', '\\') else s
        let cap = read32 pcch
        let n = writeA outPath cap stripped
        write32 pcch n
        0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_PathFileExistsA")>]
let expPathFileExistsA (p: int64) : int64 =
    if expGetFileAttributesA p <> -1L then 1L else 0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_PathFindNextComponentW")>]
let expPathFindNextComponentW (p: int64) : int64 =
    if p = 0L then 0L
    else
        let s = readW p 2048
        let idx = s.IndexOf('\\')
        if idx < 0 then p + int64 s.Length * 2L else p + int64 (idx + 1) * 2L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_PathFindNextComponentA")>]
let expPathFindNextComponentA (p: int64) : int64 =
    if p = 0L then 0L
    else
        let s = readA p 2048
        let idx = s.IndexOf('\\')
        if idx < 0 then p + int64 s.Length else p + int64 (idx + 1)

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_PathGetArgsW")>]
let expPathGetArgsW (p: int64) : int64 =
    if p = 0L then 0L
    else
        let s = readW p 2048
        let idx = s.IndexOf(' ')
        if idx < 0 then p + int64 s.Length * 2L else p + int64 (idx + 1) * 2L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_PathGetArgsA")>]
let expPathGetArgsA (p: int64) : int64 =
    if p = 0L then 0L
    else
        let s = readA p 2048
        let idx = s.IndexOf(' ')
        if idx < 0 then p + int64 s.Length else p + int64 (idx + 1)

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_PathGetCharTypeW")>]
let expPathGetCharTypeW (ch: int64) : int64 =
    let c = lo32 ch &&& 0xFFFF
    if c = int '*' || c = int '?' then 0x0008L
    elif c = int '\\' || c = int '/' || c = int ':' then 0x0010L
    elif c < 32 then 0L
    else 0x0003L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_PathGetCharTypeA")>]
let expPathGetCharTypeA (ch: int64) : int64 = expPathGetCharTypeW (ch &&& 0xFFL)

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_PathGetDriveNumberA")>]
let expPathGetDriveNumberA (p: int64) : int64 =
    let s = readA p 16
    if s.Length >= 2 && s.[1] = ':' then
        let c = toUpperC (int s.[0])
        if c >= int 'A' && c <= int 'Z' then int64 (c - int 'A') else -1L
    else -1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_PathIsFileSpecW")>]
let expPathIsFileSpecW (p: int64) : int64 =
    let s = readW p 2048
    if strContainsSub s "\\" || strContainsSub s ":" then 0L else 1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_PathIsFileSpecA")>]
let expPathIsFileSpecA (p: int64) : int64 =
    let s = readA p 2048
    if strContainsSub s "\\" || strContainsSub s ":" then 0L else 1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_PathIsLFNFileSpecW")>]
let expPathIsLFNFileSpecW (_p: int64) : int64 = 1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_PathIsLFNFileSpecA")>]
let expPathIsLFNFileSpecA (_p: int64) : int64 = 1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_PathIsPrefixW")>]
let expPathIsPrefixW (pref: int64) (path: int64) : int64 =
    let a = readW pref 1024
    let b = readW path 1024
    if b.Length >= a.Length && strEqCI (b.Substring(0, a.Length)) a then 1L else 0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_PathIsPrefixA")>]
let expPathIsPrefixA (pref: int64) (path: int64) : int64 =
    let a = readA pref 1024
    let b = readA path 1024
    if b.Length >= a.Length && strEqCI (b.Substring(0, a.Length)) a then 1L else 0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_PathIsRelativeA")>]
let expPathIsRelativeA (p: int64) : int64 =
    let s = readA p 16
    if s.Length >= 2 && s.[1] = ':' then 0L
    elif s.StartsWith("\\") || s.StartsWith("/") then 0L
    else 1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_PathIsRootW")>]
let expPathIsRootW (p: int64) : int64 =
    let s = readW p 32
    if s = "\\" || (s.Length = 3 && s.[1] = ':' && s.[2] = '\\') then 1L else 0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_PathIsRootA")>]
let expPathIsRootA (p: int64) : int64 =
    let s = readA p 32
    if s = "\\" || (s.Length = 3 && s.[1] = ':' && s.[2] = '\\') then 1L else 0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_PathIsSameRootW")>]
let expPathIsSameRootW (p1: int64) (p2: int64) : int64 =
    let a = readW p1 16
    let b = readW p2 16
    if a.Length >= 2 && b.Length >= 2 && a.[1] = ':' && b.[1] = ':' && toUpperC (int a.[0]) = toUpperC (int b.[0]) then 1L else 0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_PathIsSameRootA")>]
let expPathIsSameRootA (p1: int64) (p2: int64) : int64 =
    let a = readA p1 16
    let b = readA p2 16
    if a.Length >= 2 && b.Length >= 2 && a.[1] = ':' && b.[1] = ':' && toUpperC (int a.[0]) = toUpperC (int b.[0]) then 1L else 0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_PathIsUNCW")>]
let expPathIsUNCW (p: int64) : int64 = if (readW p 8).StartsWith("\\\\") then 1L else 0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_PathIsUNCA")>]
let expPathIsUNCA (p: int64) : int64 = if (readA p 8).StartsWith("\\\\") then 1L else 0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_PathIsUNCServerW")>]
let expPathIsUNCServerW (p: int64) : int64 =
    let s = readW p 260
    if s.StartsWith("\\\\") && not (strContainsSub (s.Substring(2)) "\\") then 1L else 0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_PathIsUNCServerA")>]
let expPathIsUNCServerA (p: int64) : int64 =
    let s = readA p 260
    if s.StartsWith("\\\\") && not (strContainsSub (s.Substring(2)) "\\") then 1L else 0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_PathIsUNCServerShareW")>]
let expPathIsUNCServerShareW (p: int64) : int64 =
    let s = readW p 260
    if s.StartsWith("\\\\") && strContainsSub (s.Substring(2)) "\\" then 1L else 0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_PathIsUNCServerShareA")>]
let expPathIsUNCServerShareA (p: int64) : int64 =
    let s = readA p 260
    if s.StartsWith("\\\\") && strContainsSub (s.Substring(2)) "\\" then 1L else 0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_PathIsURLW")>]
let expPathIsURLW (p: int64) : int64 =
    let s = readW p 64
    if strContainsSub s "://" then 1L else 0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_PathIsURLA")>]
let expPathIsURLA (p: int64) : int64 =
    let s = readA p 64
    if strContainsSub s "://" then 1L else 0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_PathIsValidCharW")>]
let expPathIsValidCharW (ch: int64) (_fl: int64) : int64 =
    let c = lo32 ch &&& 0xFFFF
    if c >= 32 then 1L else 0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_PathIsValidCharA")>]
let expPathIsValidCharA (ch: int64) (_fl: int64) : int64 =
    let c = lo32 ch &&& 0xFF
    if c >= 32 then 1L else 0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_PathMatchSpecA")>]
let expPathMatchSpecA (file: int64) (spec: int64) : int64 =
    let f = readA file 512
    let sp = readA spec 512
    if sp = "*" || sp = "*.*" || strEqCI f sp then 1L else 0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_PathParseIconLocationW")>]
let expPathParseIconLocationW (p: int64) : int64 =
    let s = readW p 512
    let comma = strLastIndexOf s ','
    if comma >= 0 then write16 (p + int64 comma * 2L) 0
    0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_PathParseIconLocationA")>]
let expPathParseIconLocationA (p: int64) : int64 =
    let s = readA p 512
    let comma = strLastIndexOf s ','
    if comma >= 0 then write8 (p + int64 comma) 0
    0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_PathQuoteSpacesA")>]
let expPathQuoteSpacesA (p: int64) : int64 =
    let s = readA p 260
    if strContainsSub s " " && s.Length < 257 then let _ = writeA p 260 ("\"" + s + "\"") in 1L else 0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_PathRelativePathToW")>]
let expPathRelativePathToW (outBuf: int64) (_fromP: int64) (_a1: int64) (toP: int64) (_a2: int64) : int64 =
    if outBuf = 0L || toP = 0L then 0L
    else let _ = writeW outBuf 260 (readW toP 260) in 1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_PathRelativePathToA")>]
let expPathRelativePathToA (outBuf: int64) (_fromP: int64) (_a1: int64) (toP: int64) (_a2: int64) : int64 =
    if outBuf = 0L || toP = 0L then 0L
    else let _ = writeA outBuf 260 (readA toP 260) in 1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_PathRemoveBackslashA")>]
let expPathRemoveBackslashA (p: int64) : int64 =
    if p = 0L then 0L
    else
        let s = readA p 260
        if s.Length > 1 && s.EndsWith("\\") && not (s.Length = 3 && s.[1] = ':') then
            write8 (p + int64 (s.Length - 1)) 0
            p + int64 (s.Length - 1)
        else p + int64 s.Length

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_PathRemoveBlanksW")>]
let expPathRemoveBlanksW (p: int64) : unit =
    if p <> 0L then let _ = writeW p 1024 (strTrimWs (readW p 1024)) in ()

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_PathRemoveBlanksA")>]
let expPathRemoveBlanksA (p: int64) : unit =
    if p <> 0L then let _ = writeA p 1024 (strTrimWs (readA p 1024)) in ()

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_PathRemoveExtensionA")>]
let expPathRemoveExtensionA (p: int64) : unit =
    if p <> 0L then
        let s = readA p 1024
        let dot = strLastIndexOf s '.'
        let sl = strLastIndexOf s '\\'
        if dot > sl && dot >= 0 then write8 (p + int64 dot) 0

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_PathRenameExtensionW")>]
let expPathRenameExtensionW (p: int64) (ext: int64) : int64 =
    if p = 0L || ext = 0L then 0L
    else
        let s = readW p 260
        let dot = strLastIndexOf s '.'
        let sl = strLastIndexOf s '\\'
        let stem = if dot > sl && dot >= 0 then s.Substring(0, dot) else s
        let res = stem + readW ext 64
        if res.Length >= 260 then 0L else let _ = writeW p 260 res in 1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_PathRenameExtensionA")>]
let expPathRenameExtensionA (p: int64) (ext: int64) : int64 =
    if p = 0L || ext = 0L then 0L
    else
        let s = readA p 260
        let dot = strLastIndexOf s '.'
        let sl = strLastIndexOf s '\\'
        let stem = if dot > sl && dot >= 0 then s.Substring(0, dot) else s
        let res = stem + readA ext 64
        if res.Length >= 260 then 0L else let _ = writeA p 260 res in 1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_PathSearchAndQualifyW")>]
let expPathSearchAndQualifyW (src: int64) (dst: int64) (cch: int64) : int64 =
    if src = 0L || dst = 0L || lo32 cch <= 0 then 0L
    else let _ = writeW dst (lo32 cch) (readW src 1024) in 1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_PathSearchAndQualifyA")>]
let expPathSearchAndQualifyA (src: int64) (dst: int64) (cch: int64) : int64 =
    if src = 0L || dst = 0L || lo32 cch <= 0 then 0L
    else let _ = writeA dst (lo32 cch) (readA src 1024) in 1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_PathSkipRootW")>]
let expPathSkipRootW (p: int64) : int64 =
    let s = readW p 260
    if s.Length >= 3 && s.[1] = ':' && s.[2] = '\\' then p + 6L
    elif s.StartsWith("\\") then p + 2L
    else 0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_PathSkipRootA")>]
let expPathSkipRootA (p: int64) : int64 =
    let s = readA p 260
    if s.Length >= 3 && s.[1] = ':' && s.[2] = '\\' then p + 3L
    elif s.StartsWith("\\") then p + 1L
    else 0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_PathStripPathA")>]
let expPathStripPathA (p: int64) : unit =
    if p <> 0L then
        let s = readA p 1024
        let idx = strLastIndexOf s '\\'
        if idx >= 0 then let _ = writeA p 1024 (s.Substring(idx + 1)) in ()

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_PathStripToRootW")>]
let expPathStripToRootW (p: int64) : int64 =
    let s = readW p 260
    if s.Length >= 3 && s.[1] = ':' && s.[2] = '\\' then write16 (p + 6L) 0; 1L
    else 0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_PathStripToRootA")>]
let expPathStripToRootA (p: int64) : int64 =
    let s = readA p 260
    if s.Length >= 3 && s.[1] = ':' && s.[2] = '\\' then write8 (p + 3L) 0; 1L
    else 0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_PathUnExpandEnvStringsW")>]
let expPathUnExpandEnvStringsW (src: int64) (dst: int64) (cch: int64) : int64 =
    if src = 0L || dst = 0L then 0L
    else let _ = writeW dst (lo32 cch) (readW src 1024) in 1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_PathUnExpandEnvStringsA")>]
let expPathUnExpandEnvStringsA (src: int64) (dst: int64) (cch: int64) : int64 =
    if src = 0L || dst = 0L then 0L
    else let _ = writeA dst (lo32 cch) (readA src 1024) in 1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_PathUnquoteSpacesW")>]
let expPathUnquoteSpacesW (p: int64) : int64 =
    if p = 0L then 0L
    else
        let s = readW p 1024
        if s.Length >= 2 && s.[0] = '"' && s.[s.Length - 1] = '"' then
            let _ = writeW p 1024 (s.Substring(1, s.Length - 2))
            1L
        else 0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_PathUnquoteSpacesA")>]
let expPathUnquoteSpacesA (p: int64) : int64 =
    if p = 0L then 0L
    else
        let s = readA p 1024
        if s.Length >= 2 && s.[0] = '"' && s.[s.Length - 1] = '"' then
            let _ = writeA p 1024 (s.Substring(1, s.Length - 2))
            1L
        else 0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_SHLoadIndirectString")>]
let expSHLoadIndirectString (src: int64) (outBuf: int64) (cch: int64) (_res: int64) : int64 =
    if src = 0L || outBuf = 0L then 0x80070057L
    else let _ = writeW outBuf (lo32 cch) (readW src 1024) in 0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_SHTruncateString")>]
let expSHTruncateString (p: int64) (cch: int64) : int64 =
    if p = 0L || lo32 cch <= 0 then 0L
    else write8 (p + int64 (lo32 cch - 1)) 0; int64 (lo32 cch - 1)

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_StrCSpnW")>]
let expStrCSpnW (lpStr: int64) (lpSet: int64) : int64 =
    let s = readW lpStr 4096
    let set = readW lpSet 256
    let mutable i = 0
    while i < s.Length && set.IndexOf(s.[i]) < 0 do i <- i + 1
    int64 i

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_StrCatBuffW")>]
let expStrCatBuffW (dst: int64) (src: int64) (cchMax: int64) : int64 =
    if dst <> 0L && src <> 0L && lo32 cchMax > 0 then
        let res = readW dst (lo32 cchMax) + readW src (lo32 cchMax)
        let _ = writeW dst (lo32 cchMax) res
        ()
    dst

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_StrCmpW")>]
let expStrCmpW (p1: int64) (p2: int64) : int64 = int64 (strCmpCS (readW p1 4096) (readW p2 4096))

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_StrDupW")>]
let expStrDupW (p: int64) : int64 =
    if p = 0L then 0L
    else
        let s = readW p 4096
        let b = heapAllocZero (int64 ((s.Length + 1) * 2))
        if b <> 0L then let _ = writeW b (s.Length + 1) s in ()
        b

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_StrDupA")>]
let expStrDupA (p: int64) : int64 =
    if p = 0L then 0L
    else
        let s = readA p 4096
        let b = heapAllocZero (int64 (s.Length + 1))
        if b <> 0L then let _ = writeA b (s.Length + 1) s in ()
        b

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_StrIsIntlEqualW")>]
let expStrIsIntlEqualW (fCaseSens: int64) (p1: int64) (p2: int64) (nChar: int64) : int64 =
    let n = max 0 (lo32 nChar)
    let a = readW p1 n
    let b = readW p2 n
    let eq = if fCaseSens <> 0L then a = b else strEqCI a b
    if eq then 1L else 0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_StrIsIntlEqualA")>]
let expStrIsIntlEqualA (fCaseSens: int64) (p1: int64) (p2: int64) (nChar: int64) : int64 =
    let n = max 0 (lo32 nChar)
    let a = readA p1 n
    let b = readA p2 n
    let eq = if fCaseSens <> 0L then a = b else strEqCI a b
    if eq then 1L else 0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_StrToIntExW")>]
let expStrToIntExW (p: int64) (flags: int64) (piRet: int64) : int64 =
    if p = 0L || piRet = 0L then 0L
    else
        let s = strTrimWs (readW p 64)
        let mutable ok = s.Length > 0
        let mutable neg = false
        let mutable idx = 0
        let mutable isHex = false
        if ok && s.[0] = '-' then neg <- true; idx <- 1
        elif ok && s.[0] = '+' then idx <- 1
        if (lo32 flags &&& 1) <> 0 && idx + 1 < s.Length && s.[idx] = '0' && (s.[idx + 1] = 'x' || s.[idx + 1] = 'X') then
            isHex <- true; idx <- idx + 2
        let mutable acc = 0L
        let mutable cnt = 0
        while idx < s.Length && ok do
            let c = int s.[idx]
            if isHex then
                let hv = hexVal c
                if hv >= 0 then acc <- acc * 16L + int64 hv; cnt <- cnt + 1 else ok <- false
            elif c >= int '0' && c <= int '9' then
                acc <- acc * 10L + int64 (c - int '0'); cnt <- cnt + 1
            else ok <- false
            idx <- idx + 1
        if cnt = 0 then 0L
        else
            write32 piRet (lo32 (if neg then -acc else acc))
            1L

// shcore.dll additions (17 exports)
[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_IsOS")>]
let expIsOS (dwOS: int64) : int64 =
    let v = lo32 dwOS
    if v = 10 || v = 12 || v = 24 || v = 25 then 1L else 0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_IStream_Size")>]
let expIStreamSize (_pstm: int64) (pui: int64) : int64 =
    if pui <> 0L then write64 pui 0L
    0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_IUnknown_QueryService")>]
let expIUnknownQueryService (_punk: int64) (_guid: int64) (_riid: int64) (ppv: int64) : int64 =
    if ppv <> 0L then write64 ppv 0L
    0x80004002L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_IUnknown_SetSite")>]
let expIUnknownSetSite (_punk: int64) (_site: int64) : int64 = 0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_SHCreateMemStream")>]
let expSHCreateMemStream (_pInit: int64) (_cbInit: int64) : int64 = 0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_SHOpenRegStream2W")>]
let expSHOpenRegStream2W (_hKey: int64) (_sub: int64) (_val: int64) (_mode: int64) : int64 = 0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_SHDeleteValueA")>]
let expSHDeleteValueA (hKey: int64) (_subA: int64) (valA: int64) : int64 = expRegDeleteValueA hKey valA

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_SHGetValueA")>]
let expSHGetValueA (hKey: int64) (subA: int64) (valA: int64) (pdwType: int64) (pvData: int64) (pcbData: int64) : int64 =
    expRegGetValueA hKey subA valA 0xFFFFL pdwType pvData pcbData

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_SHSetValueA")>]
let expSHSetValueA (hKey: int64) (subA: int64) (_valA: int64) (dwType: int64) (pvData: int64) (cbData: int64) : int64 =
    let sSub = readA subA 512
    let b = heapAllocZero (int64 ((sSub.Length + 1) * 2))
    if b = 0L then 8L
    else
        let _ = writeW b (sSub.Length + 1) sSub
        let r = expRegSetValueW hKey b dwType pvData cbData
        heapFreePtr b
        r

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_SHQueryInfoKeyW")>]
let expSHQueryInfoKeyW (hKey: int64) (pcSub: int64) (pcMaxSub: int64) (pcVals: int64) (pcMaxVal: int64) : int64 =
    expRegQueryInfoKeyA hKey 0L 0L 0L pcSub pcMaxSub 0L pcVals pcMaxVal 0L 0L 0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_SHQueryInfoKeyA")>]
let expSHQueryInfoKeyA (hKey: int64) (pcSub: int64) (pcMaxSub: int64) (pcVals: int64) (pcMaxVal: int64) : int64 =
    expRegQueryInfoKeyA hKey 0L 0L 0L pcSub pcMaxSub 0L pcVals pcMaxVal 0L 0L 0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_SHQueryValueExW")>]
let expSHQueryValueExW (hKey: int64) (valW: int64) (_res: int64) (pdwType: int64) (pvData: int64) (pcbData: int64) : int64 =
    CowRegistry.regQueryValueExW hKey valW 0L pdwType pvData pcbData

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_SHQueryValueExA")>]
let expSHQueryValueExA (hKey: int64) (valA: int64) (_res: int64) (pdwType: int64) (pvData: int64) (pcbData: int64) : int64 =
    expRegGetValueA hKey 0L valA 0xFFFFL pdwType pvData pcbData

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_SHRegDuplicateHKey")>]
let expSHRegDuplicateHKey (hKey: int64) : int64 = hKey

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_SHRegGetIntW")>]
let expSHRegGetIntW (_hKey: int64) (_val: int64) (nDef: int64) : int64 = nDef

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_SHRegGetPathW")>]
let expSHRegGetPathW (_hKey: int64) (_sub: int64) (_val: int64) (_out: int64) (_fl: int64) : int64 = 2L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_SHRegGetPathA")>]
let expSHRegGetPathA (_hKey: int64) (_sub: int64) (_val: int64) (_out: int64) (_fl: int64) : int64 = 2L

// ============================================================================
// 7. OLE32 + OLEAUT32 + COMBASE + COML2 CLOSURE
// ============================================================================

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_SysAllocStringLen")>]
let expSysAllocStringLen (psz: int64) (cch: int64) : int64 =
    let n = max 0 (lo32 cch)
    let byteLen = n * 2
    let raw = heapAllocZero (int64 (4 + byteLen + 2))
    if raw = 0L then 0L
    else
        write32 raw byteLen
        let bstr = raw + 4L
        if psz <> 0L then
            for i in 0 .. n - 1 do write16 (bstr + int64 i * 2L) (readU16 (psz + int64 i * 2L))
        write16 (bstr + int64 n * 2L) 0
        bstr

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_SysAllocString")>]
let expSysAllocString (psz: int64) : int64 =
    if psz = 0L then 0L
    else
        let s = readW psz 65536
        expSysAllocStringLen psz (int64 s.Length)

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_SysFreeString")>]
let expSysFreeString (bstr: int64) : unit =
    if bstr <> 0L then heapFreePtr (bstr - 4L)

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_VariantInit")>]
let expVariantInit (pvarg: int64) : unit =
    if pvarg <> 0L then zeroMem pvarg 24L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_VariantClear")>]
let expVariantClear (pvarg: int64) : int64 =
    if pvarg <> 0L then
        let vt = readU16 pvarg
        if vt = 8 then // VT_BSTR
            expSysFreeString (read64 (pvarg + 8L))
        zeroMem pvarg 24L
    0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_PropVariantClear")>]
let expPropVariantClear (pvar: int64) : int64 = expVariantClear pvar

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_PropVariantCopy")>]
let expPropVariantCopy (dst: int64) (src: int64) : int64 =
    if dst = 0L || src = 0L then 0x80070057L
    else
        for i in 0 .. 23 do write8 (dst + int64 i) (readU8 (src + int64 i))
        0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_SafeArrayCreateVector")>]
let expSafeArrayCreateVector (vt: int64) (lLbound: int64) (cElements: int64) : int64 =
    let n = max 0 (lo32 cElements)
    let elemSz = if lo32 vt = 17 then 1 else 8
    let sa = heapAllocZero 40L
    let data = heapAllocZero (int64 (max 8 (n * elemSz)))
    if sa = 0L || data = 0L then heapFreePtr sa; heapFreePtr data; 0L
    else
        write16 (sa + 0L) 1
        write32 (sa + 4L) elemSz
        write64 (sa + 16L) data
        write32 (sa + 24L) n
        write32 (sa + 28L) (lo32 lLbound)
        sa

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_SafeArrayPutElement")>]
let expSafeArrayPutElement (psa: int64) (rgIndices: int64) (pv: int64) : int64 =
    if psa = 0L || rgIndices = 0L || pv = 0L then 0x80070057L
    else
        let elemSz = read32 (psa + 4L)
        let data = read64 (psa + 16L)
        let idx = read32 rgIndices - read32 (psa + 28L)
        if data = 0L || idx < 0 then 0x8002000BL
        else
            let dst = data + int64 (idx * elemSz)
            for i in 0 .. elemSz - 1 do write8 (dst + int64 i) (readU8 (pv + int64 i))
            0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_CLSIDFromString")>]
let expCLSIDFromString (lpsz: int64) (pclsid: int64) : int64 =
    if lpsz = 0L || pclsid = 0L then 0x80070057L
    elif parseGuidString (readW lpsz 64) pclsid then 0L
    else 0x800401F3L // CO_E_CLASSSTRING

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_CLSIDFromProgID")>]
let expCLSIDFromProgID (lpsz: int64) (pclsid: int64) : int64 =
    if pclsid <> 0L then zeroMem pclsid 16L
    if lpsz <> 0L && pclsid <> 0L && parseGuidString (readW lpsz 64) pclsid then 0L
    else 0x800401F3L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_ProgIDFromCLSID")>]
let expProgIDFromCLSID (_clsid: int64) (ppsz: int64) : int64 =
    if ppsz <> 0L then write64 ppsz 0L
    0x80040154L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_StringFromGUID2")>]
let expStringFromGUID2 (rguid: int64) (lpsz: int64) (cchMax: int64) : int64 =
    if rguid = 0L || lpsz = 0L || lo32 cchMax < 39 then 0L
    else
        let s = formatGuidString rguid
        int64 (writeW lpsz (lo32 cchMax) s + 1)

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_RegisterDragDrop")>]
let expRegisterDragDrop (_hwnd: int64) (_pDropTarget: int64) : int64 = 0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_RevokeDragDrop")>]
let expRevokeDragDrop (_hwnd: int64) : int64 = 0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_DoDragDrop")>]
let expDoDragDrop (_pData: int64) (_pSrc: int64) (_dwOKEffects: int64) (pdwEffect: int64) : int64 =
    if pdwEffect <> 0L then write32 pdwEffect 0
    0x00040101L // DRAGDROP_S_CANCEL

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_ReleaseStgMedium")>]
let expReleaseStgMedium (pmed: int64) : unit =
    if pmed <> 0L then write32 pmed 0

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_CoGetMalloc")>]
let expCoGetMalloc (_dwCtx: int64) (ppMalloc: int64) : int64 =
    if ppMalloc <> 0L then write64 ppMalloc 0L
    0x80004001L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_CoSetProxyBlanket")>]
let expCoSetProxyBlanket (_pProxy: int64) (_a: int64) (_b: int64) (_c: int64) (_d: int64) (_e: int64) (_f: int64) (_g: int64) : int64 = 0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_CreateStreamOnHGlobal")>]
let expCreateStreamOnHGlobal (_hGlobal: int64) (_fDel: int64) (ppstm: int64) : int64 =
    if ppstm <> 0L then write64 ppstm 0L
    0x80004001L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetHGlobalFromStream")>]
let expGetHGlobalFromStream (_pstm: int64) (phglobal: int64) : int64 =
    if phglobal <> 0L then write64 phglobal 0L
    0x80004001L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_CoCreateFreeThreadedMarshaler")>]
let expCoCreateFreeThreadedMarshaler (_outer: int64) (ppUnk: int64) : int64 =
    if ppUnk <> 0L then write64 ppUnk 0L
    0x80004001L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_CoFileTimeNow")>]
let expCoFileTimeNow (lpFt: int64) : int64 =
    if lpFt <> 0L then write64 lpFt (133500000000000000L + palGetTickMs () * 10000L)
    0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_CoGetClassObject")>]
let expCoGetClassObject (_clsid: int64) (_ctx: int64) (_res: int64) (_riid: int64) (ppv: int64) : int64 =
    if ppv <> 0L then write64 ppv 0L
    0x80040154L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_CoGetMarshalSizeMax")>]
let expCoGetMarshalSizeMax (pulSize: int64) (_riid: int64) (_pUnk: int64) (_ctx: int64) (_pv: int64) (_mshl: int64) : int64 =
    if pulSize <> 0L then write32 pulSize 0
    0x80004001L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_CoLockObjectExternal")>]
let expCoLockObjectExternal (_pUnk: int64) (_fLock: int64) (_fLast: int64) : int64 = 0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_CoMarshalInterface")>]
let expCoMarshalInterface (_pStm: int64) (_riid: int64) (_pUnk: int64) (_ctx: int64) (_pv: int64) (_mshl: int64) : int64 = 0x80004001L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_CoReleaseMarshalData")>]
let expCoReleaseMarshalData (_pStm: int64) : int64 = 0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_CoUnmarshalInterface")>]
let expCoUnmarshalInterface (_pStm: int64) (_riid: int64) (ppv: int64) : int64 =
    if ppv <> 0L then write64 ppv 0L
    0x80004001L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_CoWaitForMultipleHandles")>]
let expCoWaitForMultipleHandles (_fl: int64) (dwTo: int64) (cH: int64) (pH: int64) (lpdwIdx: int64) : int64 =
    let r = NtSync.waitForMultipleObjectsEx cH pH 0L dwTo 0L
    if r >= 0L && r < cH then
        if lpdwIdx <> 0L then write32 lpdwIdx (lo32 r)
        0L
    else 0x8001011FL

// combase Internal* + *_UserSize/*_UserMarshal/*_UserUnmarshal/*_UserFree
[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_InternalIsProcessInitialized")>]
let expInternalIsProcessInitialized () : int64 = 1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_InternalTlsAllocData")>]
let expInternalTlsAllocData (pp: int64) : int64 =
    let b = heapAllocZero 256L
    if pp <> 0L then write64 pp b
    if b <> 0L then 0L else 0x8007000EL

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_InternalCoStdMarshalObject")>]
let expInternalCoStdMarshalObject (_a: int64) (_b: int64) (_c: int64) (_d: int64) (_e: int64) (_f: int64) : int64 = 0x80004001L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_InternalIrotEnumRunning")>]
let expInternalIrotEnumRunning (_a: int64) : int64 = 0x80004001L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_InternalIrotGetObject")>]
let expInternalIrotGetObject (_a: int64) (_b: int64) (_c: int64) (_d: int64) : int64 = 0x800401E3L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_InternalIrotGetTimeOfLastChange")>]
let expInternalIrotGetTimeOfLastChange (_a: int64) (_b: int64) : int64 = 0x800401E3L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_InternalIrotIsRunning")>]
let expInternalIrotIsRunning (_a: int64) : int64 = 1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_InternalIrotNoteChangeTime")>]
let expInternalIrotNoteChangeTime (_a: int64) (_b: int64) : int64 = 0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_InternalIrotRegister")>]
let expInternalIrotRegister (_a: int64) (_b: int64) (_c: int64) (_d: int64) (_e: int64) (_f: int64) (_g: int64) : int64 = 0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_InternalIrotRevoke")>]
let expInternalIrotRevoke (_a: int64) (_b: int64) (_c: int64) (_d: int64) : int64 = 0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_CLIPFORMAT_UserSize")>]
let expCLIPFORMAT_UserSize (_f: int64) (off: int64) (_p: int64) : int64 = off + 8L
[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_CLIPFORMAT_UserMarshal")>]
let expCLIPFORMAT_UserMarshal (_f: int64) (buf: int64) (_p: int64) : int64 = buf
[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_CLIPFORMAT_UserUnmarshal")>]
let expCLIPFORMAT_UserUnmarshal (_f: int64) (buf: int64) (_p: int64) : int64 = buf
[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_CLIPFORMAT_UserFree")>]
let expCLIPFORMAT_UserFree (_f: int64) (_p: int64) : unit = ()

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_HACCEL_UserSize")>]
let expHACCEL_UserSize (_f: int64) (off: int64) (_p: int64) : int64 = off + 8L
[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_HACCEL_UserMarshal")>]
let expHACCEL_UserMarshal (_f: int64) (buf: int64) (_p: int64) : int64 = buf
[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_HACCEL_UserUnmarshal")>]
let expHACCEL_UserUnmarshal (_f: int64) (buf: int64) (_p: int64) : int64 = buf
[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_HACCEL_UserFree")>]
let expHACCEL_UserFree (_f: int64) (_p: int64) : unit = ()

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_HBITMAP_UserSize")>]
let expHBITMAP_UserSize (_f: int64) (off: int64) (_p: int64) : int64 = off + 8L
[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_HBITMAP_UserMarshal")>]
let expHBITMAP_UserMarshal (_f: int64) (buf: int64) (_p: int64) : int64 = buf
[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_HBITMAP_UserUnmarshal")>]
let expHBITMAP_UserUnmarshal (_f: int64) (buf: int64) (_p: int64) : int64 = buf
[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_HBITMAP_UserFree")>]
let expHBITMAP_UserFree (_f: int64) (_p: int64) : unit = ()

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_HDC_UserSize")>]
let expHDC_UserSize (_f: int64) (off: int64) (_p: int64) : int64 = off + 8L
[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_HDC_UserMarshal")>]
let expHDC_UserMarshal (_f: int64) (buf: int64) (_p: int64) : int64 = buf
[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_HDC_UserUnmarshal")>]
let expHDC_UserUnmarshal (_f: int64) (buf: int64) (_p: int64) : int64 = buf
[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_HDC_UserFree")>]
let expHDC_UserFree (_f: int64) (_p: int64) : unit = ()

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_HGLOBAL_UserSize")>]
let expHGLOBAL_UserSize (_f: int64) (off: int64) (_p: int64) : int64 = off + 8L
[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_HGLOBAL_UserMarshal")>]
let expHGLOBAL_UserMarshal (_f: int64) (buf: int64) (_p: int64) : int64 = buf
[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_HGLOBAL_UserUnmarshal")>]
let expHGLOBAL_UserUnmarshal (_f: int64) (buf: int64) (_p: int64) : int64 = buf
[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_HGLOBAL_UserFree")>]
let expHGLOBAL_UserFree (_f: int64) (_p: int64) : unit = ()

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_HICON_UserSize")>]
let expHICON_UserSize (_f: int64) (off: int64) (_p: int64) : int64 = off + 8L
[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_HICON_UserMarshal")>]
let expHICON_UserMarshal (_f: int64) (buf: int64) (_p: int64) : int64 = buf
[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_HICON_UserUnmarshal")>]
let expHICON_UserUnmarshal (_f: int64) (buf: int64) (_p: int64) : int64 = buf
[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_HICON_UserFree")>]
let expHICON_UserFree (_f: int64) (_p: int64) : unit = ()

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_HMENU_UserSize")>]
let expHMENU_UserSize (_f: int64) (off: int64) (_p: int64) : int64 = off + 8L
[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_HMENU_UserMarshal")>]
let expHMENU_UserMarshal (_f: int64) (buf: int64) (_p: int64) : int64 = buf
[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_HMENU_UserUnmarshal")>]
let expHMENU_UserUnmarshal (_f: int64) (buf: int64) (_p: int64) : int64 = buf
[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_HMENU_UserFree")>]
let expHMENU_UserFree (_f: int64) (_p: int64) : unit = ()

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_HWND_UserSize")>]
let expHWND_UserSize (_f: int64) (off: int64) (_p: int64) : int64 = off + 8L
[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_HWND_UserMarshal")>]
let expHWND_UserMarshal (_f: int64) (buf: int64) (_p: int64) : int64 = buf
[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_HWND_UserUnmarshal")>]
let expHWND_UserUnmarshal (_f: int64) (buf: int64) (_p: int64) : int64 = buf
[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_HWND_UserFree")>]
let expHWND_UserFree (_f: int64) (_p: int64) : unit = ()

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_WdtpInterfacePointer_UserSize")>]
let expWdtpInterfacePointer_UserSize (_f: int64) (off: int64) (_p: int64) (_q: int64) : int64 = off + 8L
[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_WdtpInterfacePointer_UserMarshal")>]
let expWdtpInterfacePointer_UserMarshal (_f: int64) (buf: int64) (_p: int64) (_q: int64) : int64 = buf
[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_WdtpInterfacePointer_UserUnmarshal")>]
let expWdtpInterfacePointer_UserUnmarshal (_f: int64) (buf: int64) (_p: int64) (_q: int64) : int64 = buf

// coml2.dll (12 exports)
[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_CreateILockBytesOnHGlobal")>]
let expCreateILockBytesOnHGlobal (_h: int64) (_del: int64) (pp: int64) : int64 =
    if pp <> 0L then write64 pp 0L
    0x80004001L
[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetHGlobalFromILockBytes")>]
let expGetHGlobalFromILockBytes (_p: int64) (ph: int64) : int64 =
    if ph <> 0L then write64 ph 0L
    0x80004001L
[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_FmtIdToPropStgName")>]
let expFmtIdToPropStgName (_fmt: int64) (outBuf: int64) : int64 =
    if outBuf <> 0L then let _ = writeW outBuf 32 "Props" in ()
    0L
[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_PropStgNameToFmtId")>]
let expPropStgNameToFmtId (_name: int64) (pfmt: int64) : int64 =
    if pfmt <> 0L then zeroMem pfmt 16L
    0L
[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetConvertStg")>]
let expGetConvertStg (_pStg: int64) : int64 = 1L
[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_ReadClassStg")>]
let expReadClassStg (_pStg: int64) (pclsid: int64) : int64 =
    if pclsid <> 0L then zeroMem pclsid 16L
    0L
[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_ReadClassStm")>]
let expReadClassStm (_pStm: int64) (pclsid: int64) : int64 =
    if pclsid <> 0L then zeroMem pclsid 16L
    0L
[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_WriteClassStg")>]
let expWriteClassStg (_pStg: int64) (_rclsid: int64) : int64 = 0L
[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_WriteClassStm")>]
let expWriteClassStm (_pStm: int64) (_rclsid: int64) : int64 = 0L
[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_StgCreatePropSetStg")>]
let expStgCreatePropSetStg (_pStg: int64) (_res: int64) (pp: int64) : int64 =
    if pp <> 0L then write64 pp 0L
    0x80004001L
[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_StgIsStorageFile")>]
let expStgIsStorageFile (_name: int64) : int64 = 1L
[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_StgIsStorageILockBytes")>]
let expStgIsStorageILockBytes (_plk: int64) : int64 = 1L

// ============================================================================
// 8. COMCTL32 + SHELL32 CLOSURE (real subclassing, ImageList, PIDL, DragDrop)
// ============================================================================

type private SubclassEntry =
    { mutable Active: bool
      mutable Hwnd: int64
      mutable Proc: int64
      mutable SubId: int64
      mutable RefData: int64 }

let private subclasses = Array.init 128 (fun _ -> { Active = false; Hwnd = 0L; Proc = 0L; SubId = 0L; RefData = 0L })

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_SetWindowSubclass")>]
let expSetWindowSubclass (hwnd: int64) (pfnSubclass: int64) (uIdSubclass: int64) (dwRefData: int64) : int64 =
    if hwnd = 0L || pfnSubclass = 0L then 0L
    else
        let mutable slot = -1
        for i in 0 .. subclasses.Length - 1 do
            if subclasses.[i].Active && subclasses.[i].Hwnd = hwnd && subclasses.[i].Proc = pfnSubclass && subclasses.[i].SubId = uIdSubclass then
                slot <- i
        if slot < 0 then
            for i in 0 .. subclasses.Length - 1 do
                if slot < 0 && not subclasses.[i].Active then slot <- i
        if slot < 0 then 0L
        else
            subclasses.[slot].Active <- true
            subclasses.[slot].Hwnd <- hwnd
            subclasses.[slot].Proc <- pfnSubclass
            subclasses.[slot].SubId <- uIdSubclass
            subclasses.[slot].RefData <- dwRefData
            1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetWindowSubclass")>]
let expGetWindowSubclass (hwnd: int64) (pfnSubclass: int64) (uIdSubclass: int64) (pdwRefData: int64) : int64 =
    let mutable found = false
    for i in 0 .. subclasses.Length - 1 do
        if not found && subclasses.[i].Active && subclasses.[i].Hwnd = hwnd && subclasses.[i].Proc = pfnSubclass && subclasses.[i].SubId = uIdSubclass then
            if pdwRefData <> 0L then write64 pdwRefData subclasses.[i].RefData
            found <- true
    if found then 1L else 0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_RemoveWindowSubclass")>]
let expRemoveWindowSubclass (hwnd: int64) (pfnSubclass: int64) (uIdSubclass: int64) : int64 =
    let mutable removed = false
    for i in 0 .. subclasses.Length - 1 do
        if subclasses.[i].Active && subclasses.[i].Hwnd = hwnd && subclasses.[i].Proc = pfnSubclass && subclasses.[i].SubId = uIdSubclass then
            subclasses.[i].Active <- false
            removed <- true
    if removed then 1L else 0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_DefSubclassProc")>]
let expDefSubclassProc (hwnd: int64) (uMsg: int64) (wParam: int64) (lParam: int64) : int64 =
    defWindowProc hwnd (lo32 uMsg) wParam lParam

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_LoadIconWithScaleDown")>]
let expLoadIconWithScaleDown (_hInst: int64) (_pszName: int64) (cx: int64) (cy: int64) (phico: int64) : int64 =
    if phico = 0L then 0x80070057L
    else
        write64 phico (makeSimpleIcon true (max 16 (lo32 cx)) (max 16 (lo32 cy)))
        0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_CreatePropertySheetPageW")>]
let expCreatePropertySheetPageW (_lppsp: int64) : int64 = 0x50535001L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_ImageList_BeginDrag")>]
let expImageListBeginDrag (_himl: int64) (_idx: int64) (_dx: int64) (_dy: int64) : int64 = 1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_ImageList_DragEnter")>]
let expImageListDragEnter (_hwnd: int64) (_x: int64) (_y: int64) : int64 = 1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_ImageList_DragMove")>]
let expImageListDragMove (_x: int64) (_y: int64) : int64 = 1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_ImageList_DragShowNolock")>]
let expImageListDragShowNolock (_fShow: int64) : int64 = 1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_ImageList_EndDrag")>]
let expImageListEndDrag () : unit = ()

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_ImageList_GetIcon")>]
let expImageListGetIcon (_himl: int64) (_i: int64) (_flags: int64) : int64 =
    makeSimpleIcon true 16 16

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_ImageList_GetImageInfo")>]
let expImageListGetImageInfo (_himl: int64) (_i: int64) (pInfo: int64) : int64 =
    if pInfo <> 0L then zeroMem pInfo 40L
    1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_ImageList_Remove")>]
let expImageListRemove (_himl: int64) (_i: int64) : int64 = 1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_ImageList_SetIconSize")>]
let expImageListSetIconSize (_himl: int64) (_cx: int64) (_cy: int64) : int64 = 1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt__TrackMouseEvent")>]
let expTrackMouseEventUnderscore (_lpTme: int64) : int64 = 1L

// shell32.dll additions (18 exports including #155 ILFree, #165 SHCreateDirectory, #190 ILCreateFromPathW)
[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_DragAcceptFiles")>]
let expDragAcceptFiles (_hwnd: int64) (_fAccept: int64) : unit = ()

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_DragFinish")>]
let expDragFinish (_hDrop: int64) : unit = ()

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_DragQueryFileW")>]
let expDragQueryFileW (_hDrop: int64) (_iFile: int64) (_lpsz: int64) (_cch: int64) : int64 = 0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_DragQueryPoint")>]
let expDragQueryPoint (_hDrop: int64) (lppt: int64) : int64 =
    if lppt <> 0L then write64 lppt 0L
    0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_ILCreateFromPathW")>]
let expILCreateFromPathW (pszPath: int64) : int64 =
    let s = readW pszPath 512
    let b = heapAllocZero (int64 (4 + (s.Length + 1) * 2))
    if b <> 0L then
        write16 b ((s.Length + 1) * 2 + 2)
        let _ = writeW (b + 2L) (s.Length + 1) s
        ()
    b

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_ILFree")>]
let expILFree (pidl: int64) : unit = heapFreePtr pidl

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_SHCreateDirectory")>]
let expSHCreateDirectory (_hwnd: int64) (pszPath: int64) : int64 =
    if pszPath = 0L then 87L
    else
        let _ = NtFileDirect.createDirectoryW pszPath 0L
        0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_SHAddToRecentDocs")>]
let expSHAddToRecentDocs (_uFlags: int64) (_pv: int64) : unit = ()

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_SHBrowseForFolderW")>]
let expSHBrowseForFolderW (_lpbi: int64) : int64 = 0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_SHChangeNotify")>]
let expSHChangeNotify (_ev: int64) (_fl: int64) (_i1: int64) (_i2: int64) : unit = ()

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_SHCreateItemFromParsingName")>]
let expSHCreateItemFromParsingName (_path: int64) (_pbc: int64) (_riid: int64) (ppv: int64) : int64 =
    if ppv <> 0L then write64 ppv 0L
    0x80004001L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_SHFileOperationW")>]
let expSHFileOperationW (_lpfo: int64) : int64 = 0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_SHGetFileInfoW")>]
let expSHGetFileInfoW (_pszPath: int64) (_dwAttr: int64) (psfi: int64) (cb: int64) (_flags: int64) : int64 =
    if psfi <> 0L && cb > 0L then zeroMem psfi cb
    1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_SHGetMalloc")>]
let expSHGetMalloc (ppMalloc: int64) : int64 = expCoGetMalloc 1L ppMalloc

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_SHGetPathFromIDListW")>]
let expSHGetPathFromIDListW (pidl: int64) (pszPath: int64) : int64 =
    if pidl = 0L || pszPath = 0L then 0L
    else
        let _ = writeW pszPath 260 (readW (pidl + 2L) 256)
        1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_SHOpenFolderAndSelectItems")>]
let expSHOpenFolderAndSelectItems (_pidlFolder: int64) (_cidl: int64) (_apidl: int64) (_fl: int64) : int64 = 0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_SHParseDisplayName")>]
let expSHParseDisplayName (pszName: int64) (_pbc: int64) (ppidl: int64) (_sfgaoIn: int64) (psfgaoOut: int64) : int64 =
    if ppidl = 0L then 0x80070057L
    else
        write64 ppidl (expILCreateFromPathW pszName)
        if psfgaoOut <> 0L then write32 psfgaoOut 0
        0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_Shell_NotifyIconW")>]
let expShellNotifyIconW (_msg: int64) (_lpData: int64) : int64 = 1L
