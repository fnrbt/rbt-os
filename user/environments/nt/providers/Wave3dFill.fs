/// Pure-F# Wave 3d High-Leverage Win32 Fill (`kernel32` / `user32` / `advapi32`)
/// inside `rbt_nt.dll` — unlocking Edge 159 + OpenTTD 16.0 + Notepad++ 8.9.9.1 + SumatraPDF 3.6.1!
///
/// 100% pure F# (ZERO C production code!):
/// - `kernel32.dll` / `kernelbase.dll`: LocaleEx, CompareStringEx, LCMapStringEx,
///   GetTempFileNameW, SetFileTime, GetFileInformationByHandle, GetDiskFreeSpaceExW,
///   Toolhelp32 snapshots, K32 process/module queries, Global atoms, DisableThreadLibraryCalls.
/// - `user32.dll`: Full menu item manipulation (`GetMenuItemCount`, `GetMenuItemInfoW`,
///   `SetMenuItemInfoW`, `InsertMenuW`, `ModifyMenuW`, `RemoveMenu`), Accelerator tables
///   (`CreateAcceleratorTableW`, `LoadAcceleratorsW`, `TranslateAcceleratorW`),
///   Multi-monitor (`EnumDisplayMonitors`, `MonitorFromPoint`), `SetLayeredWindowAttributes`,
///   `GetWindowThreadProcessId`.
/// - `advapi32.dll`: CryptoAPI (`CryptAcquireContextW`, `CryptReleaseContext`,
///   `CryptCreateHash`, `CryptHashData`, `CryptGetHashParam`, `CryptDestroyHash`,
///   `CryptGenRandom`) delegating DIRECTLY to our pure-F# `NtBcrypt` / `rbt-crypto`,
///   plus `OpenProcessToken`, `GetTokenInformation`, `RegOpenKeyA`, `RegQueryInfoKeyW`.
module Rbt.Nt.Wave3dFill

open System
open System.Runtime.InteropServices
open Rbt.Nt.D2dNativeMem
open NtPal
open NtSync
open NtFileDirect
open NtSehPe
open CowRegistry
open NtBcrypt
open RbtUserTypes
open RbtUserCore
open RbtUserRes

// ============================================================================
// 1. KERNEL32 / KERNELBASE HIGH-LEVERAGE FILL (20 NEW EXPORTS)
// ============================================================================

let private toLowerU16 (c: int) : int =
    if c >= 65 && c <= 90 then c + 32 else c

let private toUpperU16 (c: int) : int =
    if c >= 97 && c <= 122 then c - 32 else c

let private localeValueForType (lctype: int) : string =
    let baseType = lctype &&& 0x0000FFFF
    match baseType with
    | 0x0001 -> "0409"     // LOCALE_ILANGUAGE
    | 0x0002 -> "English (United States)" // LOCALE_SLANGUAGE
    | 0x0003 -> "ENU"      // LOCALE_SABBREVLANGNAME
    | 0x0006 -> "United States" // LOCALE_SCOUNTRY
    | 0x0007 -> "USA"      // LOCALE_SABBREVCTRYNAME
    | 0x000B -> "1252"     // LOCALE_IDEFAULTANSICODEPAGE
    | 0x000C -> ","        // LOCALE_SLIST
    | 0x000E -> "."        // LOCALE_SDECIMAL
    | 0x000F -> ","        // LOCALE_STHOUSAND
    | 0x0010 -> "3;0"      // LOCALE_SGROUPING
    | 0x0011 -> "2"        // LOCALE_IDIGITS
    | 0x0014 -> "$"        // LOCALE_SCURRENCY
    | 0x001D -> "/"        // LOCALE_SDATE
    | 0x001E -> ":"        // LOCALE_STIME
    | 0x001F -> "M/d/yyyy" // LOCALE_SSHORTDATE
    | 0x0020 -> "dddd, MMMM d, yyyy" // LOCALE_SLONGDATE
    | 0x0028 -> "AM"       // LOCALE_S1159
    | 0x0029 -> "PM"       // LOCALE_S2359
    | 0x0059 -> "en"       // LOCALE_SISO639LANGNAME
    | 0x005A -> "US"       // LOCALE_SISO3166CTRYNAME
    | 0x005C -> "en-US"    // LOCALE_SNAME
    | 0x1003 -> "h:mm:ss tt" // LOCALE_STIMEFORMAT
    | _      -> "en-US"

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetLocaleInfoEx")>]
let expGetLocaleInfoEx (_lpLocaleName: int64) (lctype: int64) (lpLCData: int64) (cchData: int64) : int64 =
    let lt = int lctype
    let cap = int cchData
    if (lt &&& 0x20000000) <> 0 then // LOCALE_RETURN_NUMBER
        if lpLCData <> 0L && cap >= 2 then
            let num =
                match lt &&& 0xFFFF with
                | 0x000B -> 1252
                | 0x0011 -> 2
                | _ -> 1
            write32 lpLCData num
        2L
    else
        let s = localeValueForType lt
        let needed = s.Length + 1
        if cap = 0 || lpLCData = 0L then int64 needed
        elif cap < needed then
            setLastError 122 // ERROR_INSUFFICIENT_BUFFER
            0L
        else
            let _ = writeWideString lpLCData cap s
            int64 needed

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_CompareStringEx")>]
let expCompareStringEx (_lpLocaleName: int64) (dwCmpFlags: int64)
                       (lpString1: int64) (cchCount1: int64)
                       (lpString2: int64) (cchCount2: int64)
                       (_lpVersionInfo: int64) (_lpReserved: int64) (_lParam: int64) : int64 =
    if lpString1 = 0L || lpString2 = 0L then
        setLastError ErrorInvalidParameter
        0L
    else
        let ignoreCase = (int dwCmpFlags &&& 0x00000001) <> 0 // NORM_IGNORECASE
        let lenOf ptr cnt =
            let c = int cnt
            if c >= 0 then c
            else
                let mutable n = 0
                while n < 65536 && readU16 (ptr + int64 n * 2L) <> 0 do n <- n + 1
                n
        let n1 = lenOf lpString1 cchCount1
        let n2 = lenOf lpString2 cchCount2
        let m = min n1 n2
        let mutable cmp = 0
        let mutable i = 0
        while i < m && cmp = 0 do
            let a0 = readU16 (lpString1 + int64 i * 2L)
            let b0 = readU16 (lpString2 + int64 i * 2L)
            let a = if ignoreCase then toLowerU16 a0 else a0
            let b = if ignoreCase then toLowerU16 b0 else b0
            if a < b then cmp <- -1
            elif a > b then cmp <- 1
            i <- i + 1
        if cmp < 0 then 1L // CSTR_LESS_THAN
        elif cmp > 0 then 3L // CSTR_GREATER_THAN
        elif n1 < n2 then 1L
        elif n1 > n2 then 3L
        else 2L // CSTR_EQUAL

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_LCMapStringEx")>]
let expLCMapStringEx (_lpLocaleName: int64) (dwMapFlags: int64)
                     (lpSrcStr: int64) (cchSrc: int64)
                     (lpDestStr: int64) (cchDest: int64)
                     (_lpVersionInfo: int64) (_lpReserved: int64) (_sortHandle: int64) : int64 =
    if lpSrcStr = 0L then
        setLastError ErrorInvalidParameter
        0L
    else
        let flags = int dwMapFlags
        let nSrc =
            let c = int cchSrc
            if c >= 0 then c
            else
                let mutable n = 0
                while n < 65536 && readU16 (lpSrcStr + int64 n * 2L) <> 0 do n <- n + 1
                n + 1
        let cap = int cchDest
        if cap = 0 || lpDestStr = 0L then int64 nSrc
        elif cap < nSrc then
            setLastError 122
            0L
        else
            let doLower = (flags &&& 0x00000100) <> 0 // LCMAP_LOWERCASE
            let doUpper = (flags &&& 0x00000200) <> 0 // LCMAP_UPPERCASE
            for i in 0 .. nSrc - 1 do
                let c0 = readU16 (lpSrcStr + int64 i * 2L)
                let c1 = if doLower then toLowerU16 c0 elif doUpper then toUpperU16 c0 else c0
                write16 (lpDestStr + int64 i * 2L) c1
            int64 nSrc

let mutable private tempFileSeq = 1

let private hex4 (v: int) : string =
    let digits = "0123456789ABCDEF"
    let cs = [| digits.[(v >>> 12) &&& 15]; digits.[(v >>> 8) &&& 15]; digits.[(v >>> 4) &&& 15]; digits.[v &&& 15] |]
    String(cs)

let private strEqCI (a: string) (b: string) : bool =
    if a.Length <> b.Length then false
    else
        let mutable ok = true
        let mutable i = 0
        while i < a.Length && ok do
            if toLowerU16 (int a.[i]) <> toLowerU16 (int b.[i]) then ok <- false
            i <- i + 1
        ok

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetTempFileNameW")>]
let expGetTempFileNameW (lpPathName: int64) (lpPrefixString: int64) (uUnique: int64) (lpTempFileName: int64) : int64 =
    if lpPathName = 0L || lpTempFileName = 0L then
        setLastError ErrorInvalidParameter
        0L
    else
        let dir = readWideString lpPathName 240
        let prefRaw = if lpPrefixString <> 0L then readWideString lpPrefixString 16 else "tmp"
        let pref = if prefRaw.Length > 3 then prefRaw.Substring(0, 3) else prefRaw
        let num =
            let u = int uUnique &&& 0xFFFF
            if u <> 0 then u
            else
                let s = tempFileSeq
                tempFileSeq <- ((tempFileSeq + 1) &&& 0xFFFF)
                if tempFileSeq = 0 then tempFileSeq <- 1
                s
        let sep = if dir.EndsWith("\\") || dir.EndsWith("/") then "" else "\\"
        let hex = hex4 num
        let full = dir + sep + pref + hex + ".TMP"
        let _ = writeWideString lpTempFileName 260 full
        int64 num

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_SetFileTime")>]
let expSetFileTime (hFile: int64) (_lpCreation: int64) (_lpLastAccess: int64) (_lpLastWrite: int64) : int64 =
    if hFile = 0L || hFile = -1L then
        setLastError ErrorInvalidHandle
        0L
    else 1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetFileInformationByHandle")>]
let expGetFileInformationByHandle (hFile: int64) (lpFileInfo: int64) : int64 =
    if hFile = 0L || hFile = -1L || lpFileInfo = 0L then
        setLastError ErrorInvalidParameter
        0L
    else
        zeroMem lpFileInfo 52L // sizeof(BY_HANDLE_FILE_INFORMATION)
        write32 (lpFileInfo + 0L) 0x80 // FILE_ATTRIBUTE_NORMAL
        write64 (lpFileInfo + 4L) 133500000000000000L  // ftCreationTime
        write64 (lpFileInfo + 12L) 133500000000000000L // ftLastAccessTime
        write64 (lpFileInfo + 20L) 133500000000000000L // ftLastWriteTime
        write32 (lpFileInfo + 28L) 0x52425401          // dwVolumeSerialNumber
        let scratch = allocNativePages 4096L
        if scratch <> 0L then
            if getFileSizeEx hFile scratch <> 0L then
                let sz = read64 scratch
                write32 (lpFileInfo + 32L) (int ((sz >>> 32) &&& 0xFFFFFFFFL)) // nFileSizeHigh
                write32 (lpFileInfo + 36L) (int (sz &&& 0xFFFFFFFFL))          // nFileSizeLow
            freeNativePages scratch
        write32 (lpFileInfo + 40L) 1 // nNumberOfLinks
        write32 (lpFileInfo + 44L) 0 // nFileIndexHigh
        write32 (lpFileInfo + 48L) (int (hFile &&& 0x7FFFFFFFL)) // nFileIndexLow
        1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetDiskFreeSpaceExW")>]
let expGetDiskFreeSpaceExW (_lpDirName: int64) (lpFreeToCaller: int64) (lpTotalBytes: int64) (lpTotalFree: int64) : int64 =
    let total = 64L * 1024L * 1024L * 1024L // 64 GiB
    let free = 32L * 1024L * 1024L * 1024L  // 32 GiB
    if lpFreeToCaller <> 0L then write64 lpFreeToCaller free
    if lpTotalBytes <> 0L then write64 lpTotalBytes total
    if lpTotalFree <> 0L then write64 lpTotalFree free
    1L

// ---- Toolhelp32 Snapshot Engine (Process / Thread / Module Enumeration) -----

type private SnapEntry =
    { mutable Alive: bool
      mutable Flags: int
      mutable ProcIdx: int
      mutable ThreadIdx: int
      mutable ModIdx: int }

let private snapSlots = ResizeArray<SnapEntry>()
let [<Literal>] private SnapHandleBase = 0x54485300L // 'THS\0'

let private tryGetSnap (h: int64) : SnapEntry option =
    let idx = int (h - SnapHandleBase) - 1
    if idx >= 0 && idx < snapSlots.Count && snapSlots.[idx].Alive then Some snapSlots.[idx]
    else None

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_CreateToolhelp32Snapshot")>]
let expCreateToolhelp32Snapshot (dwFlags: int64) (_th32ProcessID: int64) : int64 =
    snapSlots.Add({ Alive = true; Flags = int dwFlags; ProcIdx = 0; ThreadIdx = 0; ModIdx = 0 })
    SnapHandleBase + int64 snapSlots.Count

let private writeProcEntryW (lppe: int64) : int64 =
    if lppe = 0L || read32 lppe < 568 then
        setLastError ErrorInvalidParameter
        0L
    else
        let sz = read32 lppe
        zeroMem lppe (int64 sz)
        write32 (lppe + 0L) sz
        write32 (lppe + 8L) 1001  // th32ProcessID
        write32 (lppe + 28L) 1    // cntThreads
        write32 (lppe + 32L) 4    // th32ParentProcessID
        write32 (lppe + 36L) 8    // pcPriClassBase
        let _ = writeWideString (lppe + 44L) 260 "app.exe"
        1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_Process32FirstW")>]
let expProcess32FirstW (hSnap: int64) (lppe: int64) : int64 =
    match tryGetSnap hSnap with
    | None -> setLastError ErrorInvalidHandle; 0L
    | Some s ->
        s.ProcIdx <- 1
        writeProcEntryW lppe

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_Process32NextW")>]
let expProcess32NextW (hSnap: int64) (_lppe: int64) : int64 =
    match tryGetSnap hSnap with
    | None -> setLastError ErrorInvalidHandle; 0L
    | Some _ -> setLastError 18; 0L // ERROR_NO_MORE_FILES

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_Thread32First")>]
let expThread32First (hSnap: int64) (lpte: int64) : int64 =
    match tryGetSnap hSnap with
    | None -> setLastError ErrorInvalidHandle; 0L
    | Some s ->
        if lpte = 0L || read32 lpte < 28 then setLastError ErrorInvalidParameter; 0L
        else
            s.ThreadIdx <- 1
            write32 (lpte + 4L) 0
            write32 (lpte + 8L) (int (getCurrentThreadId ()))
            write32 (lpte + 12L) 1001
            write32 (lpte + 16L) 8
            write32 (lpte + 20L) 0
            write32 (lpte + 24L) 0
            1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_Thread32Next")>]
let expThread32Next (hSnap: int64) (_lpte: int64) : int64 =
    match tryGetSnap hSnap with
    | None -> setLastError ErrorInvalidHandle; 0L
    | Some _ -> setLastError 18; 0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_Module32FirstW")>]
let expModule32FirstW (hSnap: int64) (lpme: int64) : int64 =
    match tryGetSnap hSnap with
    | None -> setLastError ErrorInvalidHandle; 0L
    | Some s ->
        if lpme = 0L || read32 lpme < 1080 then setLastError ErrorInvalidParameter; 0L
        else
            s.ModIdx <- 1
            let sz = read32 lpme
            zeroMem lpme (int64 sz)
            write32 (lpme + 0L) sz
            write32 (lpme + 4L) 1
            write32 (lpme + 8L) 1001
            write32 (lpme + 12L) 0xFFFF
            write32 (lpme + 16L) 0xFFFF
            let hMain = getModuleHandleW 0L
            write64 (lpme + 24L) hMain
            write32 (lpme + 32L) 0x10000
            write64 (lpme + 40L) hMain
            let _ = writeWideString (lpme + 48L) 256 "app.exe"
            let _ = getModuleFileNameW hMain (lpme + 560L) 260L
            1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_Module32NextW")>]
let expModule32NextW (hSnap: int64) (_lpme: int64) : int64 =
    match tryGetSnap hSnap with
    | None -> setLastError ErrorInvalidHandle; 0L
    | Some _ -> setLastError 18; 0L

// ---- K32 Process/Module Queries (also aliased by psapi.dll!) ----------------

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_K32GetProcessMemoryInfo")>]
let expK32GetProcessMemoryInfo (_hProcess: int64) (ppsmemCounters: int64) (cb: int64) : int64 =
    if ppsmemCounters = 0L || cb < 72L then
        setLastError ErrorInvalidParameter
        0L
    else
        zeroMem ppsmemCounters cb
        write32 (ppsmemCounters + 0L) (int cb)
        let ws = 16L * 1024L * 1024L
        write64 (ppsmemCounters + 8L) ws   // PeakWorkingSetSize
        write64 (ppsmemCounters + 16L) ws  // WorkingSetSize
        write64 (ppsmemCounters + 56L) ws  // PagefileUsage
        write64 (ppsmemCounters + 64L) ws  // PeakPagefileUsage
        1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_K32EnumProcessModules")>]
let expK32EnumProcessModules (_hProcess: int64) (lphModule: int64) (cb: int64) (lpcbNeeded: int64) : int64 =
    if lpcbNeeded = 0L then setLastError ErrorInvalidParameter; 0L
    else
        write32 lpcbNeeded 8
        if lphModule <> 0L && cb >= 8L then
            write64 lphModule (getModuleHandleW 0L)
        1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_K32GetModuleFileNameExW")>]
let expK32GetModuleFileNameExW (_hProcess: int64) (hModule: int64) (lpFilename: int64) (nSize: int64) : int64 =
    getModuleFileNameW hModule lpFilename nSize

// ---- Global Atom Table + DisableThreadLibraryCalls --------------------------

let private globalAtoms = ResizeArray<string * int>() // (name, refCount)
let [<Literal>] private AtomBase = 0xC000

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GlobalAddAtomW")>]
let expGlobalAddAtomW (lpString: int64) : int64 =
    if lpString = 0L then 0L
    elif (lpString &&& (~~~0xFFFFL)) = 0L then lpString &&& 0xFFFFL
    else
        let s = readWideString lpString 256
        if s.Length = 0 then 0L
        else
            let mutable found = -1
            let mutable i = 0
            while i < globalAtoms.Count && found < 0 do
                let name, rc = globalAtoms.[i]
                if rc > 0 && strEqCI name s then
                    globalAtoms.[i] <- (name, rc + 1)
                    found <- i
                i <- i + 1
            if found >= 0 then int64 (AtomBase + found)
            else
                globalAtoms.Add((s, 1))
                int64 (AtomBase + globalAtoms.Count - 1)

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GlobalDeleteAtom")>]
let expGlobalDeleteAtom (nAtom: int64) : int64 =
    let a = int nAtom &&& 0xFFFF
    let idx = a - AtomBase
    if idx >= 0 && idx < globalAtoms.Count then
        let name, rc = globalAtoms.[idx]
        if rc > 0 then globalAtoms.[idx] <- (name, rc - 1)
    0L // returns 0 on success!

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_DisableThreadLibraryCalls")>]
let expDisableThreadLibraryCalls (_hLibModule: int64) : int64 = 1L

// ============================================================================
// 2. USER32 HIGH-LEVERAGE FILL (13 NEW EXPORTS)
// ============================================================================

let private findMenuItemIndex (m: UserMenu) (item: int64) (byPos: bool) : int =
    if byPos then
        let p = int item
        if p >= 0 && p < m.Count then p else -1
    else
        let mutable found = -1
        let mutable i = 0
        while i < m.Count && found < 0 do
            if m.Items.[i].Active && m.Items.[i].Id = item then found <- i
            i <- i + 1
        found

let private readWideToIntArr (ptr: int64) (maxChars: int) : int[] =
    if ptr = 0L then Array.zeroCreate 0
    else
        let mutable n = 0
        while n < maxChars && readU16 (ptr + int64 n * 2L) <> 0 do n <- n + 1
        Array.init n (fun i -> readU16 (ptr + int64 i * 2L))

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetMenuItemCount")>]
let expGetMenuItemCount (hMenu: int64) : int64 =
    match lookupMenu hMenu with
    | Some m -> int64 m.Count
    | None -> -1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetMenuItemInfoW")>]
let expGetMenuItemInfoW (hMenu: int64) (item: int64) (fByPosition: int64) (lpmii: int64) : int64 =
    if lpmii = 0L then 0L
    else
        match lookupMenu hMenu with
        | None -> 0L
        | Some m ->
            let idx = findMenuItemIndex m item (fByPosition <> 0L)
            if idx < 0 then 0L
            else
                let it = m.Items.[idx]
                let fMask = readU32 (lpmii + 4L)
                if (fMask &&& 0x01u) <> 0u then // MIIM_STATE
                    let st = (it.Flags &&& (MF_GRAYED ||| MF_DISABLED ||| MF_CHECKED ||| MF_HILITE))
                    write32 (lpmii + 12L) (int st)
                if (fMask &&& 0x02u) <> 0u then // MIIM_ID
                    write32 (lpmii + 16L) (int it.Id)
                if (fMask &&& 0x04u) <> 0u then // MIIM_SUBMENU
                    write64 (lpmii + 24L) it.SubMenu
                if (fMask &&& 0x10u) <> 0u || (fMask &&& 0x100u) <> 0u then // MIIM_TYPE | MIIM_FTYPE
                    let ft = if (it.Flags &&& MF_SEPARATOR) <> 0u then 0x800 else 0
                    write32 (lpmii + 8L) ft
                if (fMask &&& 0x40u) <> 0u || (fMask &&& 0x10u) <> 0u then // MIIM_STRING | MIIM_TYPE
                    let dst = read64 (lpmii + 56L)
                    let cch = read32 (lpmii + 64L)
                    if dst <> 0L && cch > 0 then
                        let copyN = min (cch - 1) it.Text.Length
                        for k in 0 .. copyN - 1 do write16 (dst + int64 k * 2L) it.Text.[k]
                        write16 (dst + int64 copyN * 2L) 0
                        write32 (lpmii + 64L) copyN
                    else
                        write32 (lpmii + 64L) it.Text.Length
                1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_SetMenuItemInfoW")>]
let expSetMenuItemInfoW (hMenu: int64) (item: int64) (fByPosition: int64) (lpmii: int64) : int64 =
    if lpmii = 0L then 0L
    else
        match lookupMenu hMenu with
        | None -> 0L
        | Some m ->
            let idx = findMenuItemIndex m item (fByPosition <> 0L)
            if idx < 0 then 0L
            else
                let it = m.Items.[idx]
                let fMask = readU32 (lpmii + 4L)
                if (fMask &&& 0x01u) <> 0u then
                    let st = readU32 (lpmii + 12L)
                    it.Flags <- (it.Flags &&& (~~~(MF_GRAYED ||| MF_DISABLED ||| MF_CHECKED ||| MF_HILITE))) ||| st
                if (fMask &&& 0x02u) <> 0u then
                    it.Id <- int64 (readU32 (lpmii + 16L))
                if (fMask &&& 0x04u) <> 0u then
                    it.SubMenu <- read64 (lpmii + 24L)
                    if it.SubMenu <> 0L then it.Flags <- it.Flags ||| MF_POPUP
                if (fMask &&& 0x40u) <> 0u || (fMask &&& 0x10u) <> 0u then
                    let src = read64 (lpmii + 56L)
                    if src <> 0L then it.Text <- readWideToIntArr src 256
                1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_InsertMenuW")>]
let expInsertMenuW (hMenu: int64) (uPosition: int64) (uFlags: int64) (uIDNewItem: int64) (lpNewItem: int64) : int64 =
    match lookupMenu hMenu with
    | None -> 0L
    | Some m ->
        if m.Count >= m.Items.Length then 0L
        else
            let fl = uint32 uFlags
            let byPos = (fl &&& MF_BYPOSITION) <> 0u
            let insIdx =
                if byPos then
                    let p = int uPosition
                    if p < 0 || p >= m.Count then m.Count else p
                else
                    let f = findMenuItemIndex m uPosition false
                    if f < 0 then m.Count else f
            let mutable j = m.Count
            while j > insIdx do
                m.Items.[j] <- m.Items.[j - 1]
                j <- j - 1
            let txt =
                if (fl &&& (MF_SEPARATOR ||| MF_OWNERDRAW)) <> 0u || lpNewItem = 0L then Array.zeroCreate 0
                else readWideToIntArr lpNewItem 256
            let subM = if (fl &&& MF_POPUP) <> 0u then uIDNewItem else 0L
            m.Items.[insIdx] <- { Active = true; Id = uIDNewItem; SubMenu = subM; Flags = fl; Text = txt }
            m.Count <- m.Count + 1
            1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_ModifyMenuW")>]
let expModifyMenuW (hMenu: int64) (uPosition: int64) (uFlags: int64) (uIDNewItem: int64) (lpNewItem: int64) : int64 =
    match lookupMenu hMenu with
    | None -> 0L
    | Some m ->
        let fl = uint32 uFlags
        let idx = findMenuItemIndex m uPosition ((fl &&& MF_BYPOSITION) <> 0u)
        if idx < 0 then 0L
        else
            let it = m.Items.[idx]
            it.Id <- uIDNewItem
            it.Flags <- fl
            it.SubMenu <- if (fl &&& MF_POPUP) <> 0u then uIDNewItem else 0L
            if (fl &&& (MF_SEPARATOR ||| MF_OWNERDRAW)) = 0u && lpNewItem <> 0L then
                it.Text <- readWideToIntArr lpNewItem 256
            1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_RemoveMenu")>]
let expRemoveMenu (hMenu: int64) (uPosition: int64) (uFlags: int64) : int64 =
    if deleteMenuCore hMenu uPosition (uint32 uFlags) then 1L else 0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_CreateAcceleratorTableW")>]
let expCreateAcceleratorTableW (paccel: int64) (cAccel: int64) : int64 =
    let n = int cAccel
    if paccel = 0L || n <= 0 || n > 4096 then 0L
    else
        // ACCEL struct = 6 bytes: BYTE fVirt (+0), WORD key (+2), WORD cmd (+4)
        let entries = Array.init n (fun i ->
            let off = paccel + int64 (i * 6)
            { FVirt = readU8 (off + 0L)
              Key = readU16 (off + 2L)
              Cmd = readU16 (off + 4L) })
        createAccelTableFromEntries entries

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_LoadAcceleratorsW")>]
let expLoadAcceleratorsW (hInstance: int64) (lpTableName: int64) : int64 =
    loadAcceleratorsCore hInstance lpTableName true

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_TranslateAcceleratorW")>]
let expTranslateAcceleratorW (hwnd: int64) (hAccTable: int64) (lpMsg: int64) : int64 =
    if hAccTable = 0L || lpMsg = 0L then 0L
    else
        let msg : QueuedMsg =
            { Hwnd = read64 (lpMsg + 0L)
              Message = read32 (lpMsg + 8L)
              WParam = read64 (lpMsg + 16L)
              LParam = read64 (lpMsg + 24L)
              Time = readU32 (lpMsg + 32L)
              PtX = read32 (lpMsg + 36L)
              PtY = read32 (lpMsg + 40L) }
        if translateAcceleratorCore hwnd hAccTable msg then 1L else 0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_EnumDisplayMonitors")>]
let expEnumDisplayMonitors (hdc: int64) (_lprcClip: int64) (lpfnEnum: int64) (dwData: int64) : int64 =
    if lpfnEnum = 0L then 0L
    else
        let rcBuf = allocNativePages 4096L
        if rcBuf = 0L then 0L
        else
            write32 (rcBuf + 0L) 0
            write32 (rcBuf + 4L) 0
            write32 (rcBuf + 8L) 1920
            write32 (rcBuf + 12L) 1080
            let _ = callRaw4 lpfnEnum 0x00010001L hdc rcBuf dwData
            freeNativePages rcBuf
            1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_MonitorFromPoint")>]
let expMonitorFromPoint (_ptPacked: int64) (_dwFlags: int64) : int64 = 0x00010001L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_SetLayeredWindowAttributes")>]
let expSetLayeredWindowAttributes (_hwnd: int64) (_crKey: int64) (_bAlpha: int64) (_dwFlags: int64) : int64 = 1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetWindowThreadProcessId")>]
let expGetWindowThreadProcessId (_hwnd: int64) (lpdwProcessId: int64) : int64 =
    if lpdwProcessId <> 0L then write32 lpdwProcessId 1001
    getCurrentThreadId ()

// ============================================================================
// 3. ADVAPI32 CRYPTOAPI (DELEGATING TO PURE-F# NtBcrypt!) + TOKEN + REGISTRY
// ============================================================================

type private CapiProvSlot =
    { mutable Alive: bool
      mutable ProvType: int }

type private CapiHashSlot =
    { mutable Alive: bool
      mutable AlgId: int
      mutable BAlgHandle: int64
      mutable BHashHandle: int64
      mutable DigestLen: int
      mutable Finished: bool
      mutable Digest: byte[] }

let private capiProvs = ResizeArray<CapiProvSlot>()
let private capiHashes = ResizeArray<CapiHashSlot>()
let [<Literal>] private CapiProvBase = 0x43500000L // 'CP\0\0'
let [<Literal>] private CapiHashBase = 0x43480000L // 'CH\0\0'

let private tryGetCapiProv (h: int64) : CapiProvSlot option =
    let idx = int (h - CapiProvBase) - 1
    if idx >= 0 && idx < capiProvs.Count && capiProvs.[idx].Alive then Some capiProvs.[idx] else None

let private tryGetCapiHash (h: int64) : CapiHashSlot option =
    let idx = int (h - CapiHashBase) - 1
    if idx >= 0 && idx < capiHashes.Count && capiHashes.[idx].Alive then Some capiHashes.[idx] else None

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_CryptAcquireContextW")>]
let expCryptAcquireContextW (phProv: int64) (_szContainer: int64) (_szProvider: int64)
                            (dwProvType: int64) (_dwFlags: int64) : int64 =
    if phProv = 0L then setLastError ErrorInvalidParameter; 0L
    else
        capiProvs.Add({ Alive = true; ProvType = int dwProvType })
        write64 phProv (CapiProvBase + int64 capiProvs.Count)
        1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_CryptReleaseContext")>]
let expCryptReleaseContext (hProv: int64) (_dwFlags: int64) : int64 =
    match tryGetCapiProv hProv with
    | Some p -> p.Alive <- false; 1L
    | None -> setLastError ErrorInvalidHandle; 0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_CryptCreateHash")>]
let expCryptCreateHash (hProv: int64) (algId: int64) (_hKey: int64) (_dwFlags: int64) (phHash: int64) : int64 =
    if phHash = 0L then setLastError ErrorInvalidParameter; 0L
    else
        match tryGetCapiProv hProv with
        | None -> setLastError ErrorInvalidHandle; 0L
        | Some _ ->
            let aid = int algId
            let algName, dLen =
                match aid with
                | 0x8003 -> ("MD5", 16)    // CALG_MD5
                | 0x8004 -> ("SHA1", 20)   // CALG_SHA1
                | 0x800C -> ("SHA256", 32) // CALG_SHA_256
                | 0x800D -> ("SHA384", 48) // CALG_SHA_384
                | 0x800E -> ("SHA512", 64) // CALG_SHA_512
                | _      -> ("", 0)
            if dLen = 0 then
                setLastError -2146893816 // NTE_BAD_ALGID
                0L
            else
                let scratch = allocNativePages 4096L
                if scratch = 0L then 0L
                else
                    let namePtr = scratch + 64L
                    let _ = writeWideString namePtr 32 algName
                    let st1 = bcryptOpenAlgorithmProvider (scratch + 0L) namePtr 0L 0L
                    let hAlg = read64 (scratch + 0L)
                    let st2 = if st1 = 0L then bcryptCreateHash hAlg (scratch + 8L) 0L 0L 0L 0L 0L else st1
                    let hBHash = read64 (scratch + 8L)
                    freeNativePages scratch
                    if st2 <> 0L then
                        if hAlg <> 0L then let _ = bcryptCloseAlgorithmProvider hAlg 0L in ()
                        setLastError -2146893816
                        0L
                    else
                        capiHashes.Add({ Alive = true; AlgId = aid; BAlgHandle = hAlg; BHashHandle = hBHash
                                         DigestLen = dLen; Finished = false; Digest = Array.zeroCreate<byte> dLen })
                        write64 phHash (CapiHashBase + int64 capiHashes.Count)
                        1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_CryptHashData")>]
let expCryptHashData (hHash: int64) (pbData: int64) (dwDataLen: int64) (_dwFlags: int64) : int64 =
    match tryGetCapiHash hHash with
    | None -> setLastError ErrorInvalidHandle; 0L
    | Some h ->
        if h.Finished then 0L
        else
            let st = bcryptHashData h.BHashHandle pbData dwDataLen 0L
            if st = 0L then 1L else 0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_CryptGetHashParam")>]
let expCryptGetHashParam (hHash: int64) (dwParam: int64) (pbData: int64) (pdwDataLen: int64) (_dwFlags: int64) : int64 =
    if pdwDataLen = 0L then setLastError ErrorInvalidParameter; 0L
    else
        match tryGetCapiHash hHash with
        | None -> setLastError ErrorInvalidHandle; 0L
        | Some h ->
            match int dwParam with
            | 1 -> // HP_ALGID
                let cap = read32 pdwDataLen
                write32 pdwDataLen 4
                if pbData <> 0L && cap >= 4 then write32 pbData h.AlgId
                1L
            | 4 -> // HP_HASHSIZE
                let cap = read32 pdwDataLen
                write32 pdwDataLen 4
                if pbData <> 0L && cap >= 4 then write32 pbData h.DigestLen
                1L
            | 2 -> // HP_HASHVAL
                if not h.Finished then
                    let scratch = allocNativePages 4096L
                    if scratch <> 0L then
                        let st = bcryptFinishHash h.BHashHandle scratch (int64 h.DigestLen) 0L
                        if st = 0L then
                            for i in 0 .. h.DigestLen - 1 do
                                h.Digest.[i] <- byte (readU8 (scratch + int64 i))
                            h.Finished <- true
                        freeNativePages scratch
                let cap = read32 pdwDataLen
                write32 pdwDataLen h.DigestLen
                if pbData = 0L then 1L
                elif cap < h.DigestLen then
                    setLastError 234 // ERROR_MORE_DATA
                    0L
                else
                    for i in 0 .. h.DigestLen - 1 do write8 (pbData + int64 i) (int h.Digest.[i])
                    1L
            | _ -> setLastError ErrorInvalidParameter; 0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_CryptDestroyHash")>]
let expCryptDestroyHash (hHash: int64) : int64 =
    match tryGetCapiHash hHash with
    | None -> setLastError ErrorInvalidHandle; 0L
    | Some h ->
        if h.BHashHandle <> 0L then let _ = bcryptDestroyHash h.BHashHandle in ()
        if h.BAlgHandle <> 0L then let _ = bcryptCloseAlgorithmProvider h.BAlgHandle 0L in ()
        h.Alive <- false
        h.BHashHandle <- 0L
        h.BAlgHandle <- 0L
        1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_CryptGenRandom")>]
let expCryptGenRandom (_hProv: int64) (dwLen: int64) (pbBuffer: int64) : int64 =
    if dwLen = 0L then 1L
    elif pbBuffer = 0L then setLastError ErrorInvalidParameter; 0L
    else
        // Delegate directly to NtBcrypt CSPRNG with BCRYPT_USE_SYSTEM_PREFERRED_RNG (2)!
        let st = bcryptGenRandom 0L pbBuffer dwLen 2L
        if st = 0L then 1L else 0L

// ---- Process Token & Registry Fill ------------------------------------------

let [<Literal>] private PseudoProcessToken = 0x544F4B01L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_OpenProcessToken")>]
let expOpenProcessToken (_hProcess: int64) (_desiredAccess: int64) (tokenHandleOut: int64) : int64 =
    if tokenHandleOut = 0L then setLastError ErrorInvalidParameter; 0L
    else
        write64 tokenHandleOut PseudoProcessToken
        1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetTokenInformation")>]
let expGetTokenInformation (_hToken: int64) (tokenInfoClass: int64) (tokenInfo: int64)
                           (tokenInfoLen: int64) (returnLenOut: int64) : int64 =
    if returnLenOut = 0L then setLastError ErrorInvalidParameter; 0L
    else
        let cls = int tokenInfoClass
        let cap = int tokenInfoLen
        match cls with
        | 20 -> // TokenElevation (4 bytes: TokenIsElevated = 0)
            write32 returnLenOut 4
            if tokenInfo = 0L || cap < 4 then setLastError 122; 0L
            else write32 tokenInfo 0; 1L
        | 18 -> // TokenElevationType (4 bytes: TokenElevationTypeDefault = 1)
            write32 returnLenOut 4
            if tokenInfo = 0L || cap < 4 then setLastError 122; 0L
            else write32 tokenInfo 1; 1L
        | 1 -> // TokenUser (TOKEN_USER: PSID + Attributes + inline 12-byte SID S-1-5-1000)
            let needed = 28
            write32 returnLenOut needed
            if tokenInfo = 0L || cap < needed then setLastError 122; 0L
            else
                let sidPtr = tokenInfo + 16L
                write64 (tokenInfo + 0L) sidPtr
                write32 (tokenInfo + 8L) 0
                write8 (sidPtr + 0L) 1  // Revision = 1
                write8 (sidPtr + 1L) 1  // SubAuthorityCount = 1
                write8 (sidPtr + 2L) 0; write8 (sidPtr + 3L) 0; write8 (sidPtr + 4L) 0
                write8 (sidPtr + 5L) 0; write8 (sidPtr + 6L) 0; write8 (sidPtr + 7L) 5 // NT Authority
                write32 (sidPtr + 8L) 1000
                1L
        | 25 -> // TokenIntegrityLevel (TOKEN_MANDATORY_LABEL: Medium = 0x2000)
            let needed = 28
            write32 returnLenOut needed
            if tokenInfo = 0L || cap < needed then setLastError 122; 0L
            else
                let sidPtr = tokenInfo + 16L
                write64 (tokenInfo + 0L) sidPtr
                write32 (tokenInfo + 8L) 0x60 // SE_GROUP_INTEGRITY | SE_GROUP_INTEGRITY_ENABLED
                write8 (sidPtr + 0L) 1
                write8 (sidPtr + 1L) 1
                write8 (sidPtr + 2L) 0; write8 (sidPtr + 3L) 0; write8 (sidPtr + 4L) 0
                write8 (sidPtr + 5L) 0; write8 (sidPtr + 6L) 0; write8 (sidPtr + 7L) 16 // Mandatory Label
                write32 (sidPtr + 8L) 0x2000 // SECURITY_MANDATORY_MEDIUM_RID
                1L
        | _ ->
            write32 returnLenOut 4
            if tokenInfo = 0L || cap < 4 then setLastError 122; 0L
            else write32 tokenInfo 0; 1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_RegOpenKeyA")>]
let expRegOpenKeyA (hKey: int64) (lpSubKeyA: int64) (phkResult: int64) : int64 =
    if phkResult = 0L then RegInvalidParameter
    elif lpSubKeyA = 0L then
        write64 phkResult hKey
        RegSuccess
    else
        let scratch = allocNativePages 4096L
        if scratch = 0L then RegNotEnoughMemory
        else
            let mutable i = 0
            while i < 1023 && readU8 (lpSubKeyA + int64 i) <> 0 do
                write16 (scratch + int64 i * 2L) (readU8 (lpSubKeyA + int64 i))
                i <- i + 1
            write16 (scratch + int64 i * 2L) 0
            let rc = regOpenKeyExW hKey scratch 0L KeyRead phkResult
            freeNativePages scratch
            rc

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_RegQueryInfoKeyW")>]
let expRegQueryInfoKeyW (_hKey: int64) (lpClass: int64) (lpcchClass: int64) (_lpReserved: int64)
                        (lpcSubKeys: int64) (lpcbMaxSubKeyLen: int64) (lpcbMaxClassLen: int64)
                        (lpcValues: int64) (lpcbMaxValueNameLen: int64) (lpcbMaxValueLen: int64)
                        (lpcbSecurityDescriptor: int64) (lpftLastWriteTime: int64) : int64 =
    if lpClass <> 0L && lpcchClass <> 0L && read32 lpcchClass > 0 then write16 lpClass 0
    if lpcchClass <> 0L then write32 lpcchClass 0
    if lpcSubKeys <> 0L then write32 lpcSubKeys 0
    if lpcbMaxSubKeyLen <> 0L then write32 lpcbMaxSubKeyLen 0
    if lpcbMaxClassLen <> 0L then write32 lpcbMaxClassLen 0
    if lpcValues <> 0L then write32 lpcValues 0
    if lpcbMaxValueNameLen <> 0L then write32 lpcbMaxValueNameLen 0
    if lpcbMaxValueLen <> 0L then write32 lpcbMaxValueLen 0
    if lpcbSecurityDescriptor <> 0L then write32 lpcbSecurityDescriptor 0
    if lpftLastWriteTime <> 0L then write64 lpftLastWriteTime 133500000000000000L
    RegSuccess

// ============================================================================
// 4. COMCTL32 COMMON CONTROLS FILL (UNBLOCKS ZERO-WINE PUTTY + NOTEPAD++ + SUMATRA)
// ============================================================================

let mutable private nextImageListHandle = 0x494C0001L // 'IL\0\1'

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_InitCommonControls")>]
let expInitCommonControls () : unit = ()

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_InitCommonControlsEx")>]
let expInitCommonControlsEx (_lpInitCtrls: int64) : int64 = 1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_MakeDragList")>]
let expMakeDragList (_hLB: int64) : int64 = 1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_LBItemFromPt")>]
let expLBItemFromPt (_hLB: int64) (_ptPacked: int64) (_bAutoScroll: int64) : int64 = -1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_DrawInsert")>]
let expDrawInsert (_handParent: int64) (_hLB: int64) (_nItem: int64) : unit = ()

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_ImageList_Create")>]
let expImageListCreate (_cx: int64) (_cy: int64) (_flags: int64) (_cInit: int64) (_cGrow: int64) : int64 =
    let h = nextImageListHandle
    nextImageListHandle <- nextImageListHandle + 1L
    h

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_ImageList_Destroy")>]
let expImageListDestroy (_himl: int64) : int64 = 1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_ImageList_Add")>]
let expImageListAdd (_himl: int64) (_hbmImage: int64) (_hbmMask: int64) : int64 = 0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_ImageList_AddMasked")>]
let expImageListAddMasked (_himl: int64) (_hbmImage: int64) (_crMask: int64) : int64 = 0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_ImageList_ReplaceIcon")>]
let expImageListReplaceIcon (_himl: int64) (_i: int64) (_hicon: int64) : int64 = 0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_ImageList_Draw")>]
let expImageListDraw (_himl: int64) (_i: int64) (_hdcDst: int64) (_x: int64) (_y: int64) (_fStyle: int64) : int64 = 1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_ImageList_GetIconSize")>]
let expImageListGetIconSize (_himl: int64) (cx: int64) (cy: int64) : int64 =
    if cx <> 0L then write32 cx 16
    if cy <> 0L then write32 cy 16
    1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_ImageList_GetImageCount")>]
let expImageListGetImageCount (_himl: int64) : int64 = 0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_CreateStatusWindowW")>]
let expCreateStatusWindowW (_style: int64) (_lpszText: int64) (_hwndParent: int64) (_wID: int64) : int64 = 0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_CreateToolbarEx")>]
let expCreateToolbarEx (_hwnd: int64) (_ws: int64) (_wID: int64) (_nBitmaps: int64) (_hBMInst: int64)
                       (_wBMID: int64) (_lpButtons: int64) (_iNumButtons: int64) (_dxBtn: int64)
                       (_dyBtn: int64) (_dxBmp: int64) (_dyBmp: int64) (_uStructSize: int64) : int64 = 0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_PropertySheetW")>]
let expPropertySheetW (_lppsph: int64) : int64 = 0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_TaskDialog")>]
let expTaskDialog (_hwndOwner: int64) (_hInst: int64) (_title: int64) (_mainInst: int64)
                  (_content: int64) (_dwCommonButtons: int64) (_pszIcon: int64) (pnButton: int64) : int64 =
    if pnButton <> 0L then write32 pnButton 1 // IDOK
    int64 S_OK

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_TaskDialogIndirect")>]
let expTaskDialogIndirect (_pConfig: int64) (pnButton: int64) (pnRadio: int64) (pfVerif: int64) : int64 =
    if pnButton <> 0L then write32 pnButton 1 // IDOK
    if pnRadio <> 0L then write32 pnRadio 0
    if pfVerif <> 0L then write32 pfVerif 0
    int64 S_OK
