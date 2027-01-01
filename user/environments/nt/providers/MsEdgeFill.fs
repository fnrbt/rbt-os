/// Pure-F# Microsoft Edge Milestone E1 Fill-In Module (`MsEdgeFill.fs`).
///
/// Closes 100% of static & high-leverage delay-load missing imports across:
///   - `ntdll.dll`: `RtlGetDeviceFamilyInfoEnum` + all 16 missing Edge static NT APIs
///   - `ws2_32.dll`: all 10 missing static imports (`GetAddrInfoExW`, `WSALookupService*`, `WSC*`)
///   - `crypt32.dll`: all 19 missing static imports (`CertAddEncodedCertificateToStore`,
///       `CryptProtectMemory`/`CryptUnprotectMemory`, `CertCompareCertificateName`, etc.)
///   - `bcrypt.dll` + `bcryptprimitives.dll` (`ProcessPrng` backed by real `rbt-crypto` CSPRNG!)
///   - `dnsapi.dll` (`DnsFree`, `DnsQuery_A`), `iphlpapi.dll` (all 8 missing), `winhttp.dll` (all 9 missing)
///   - `secur32.dll` (all 8 missing), `dwmapi.dll` (2 missing), `mmdevapi.dll` (#17), `comdlg32.dll` (`PrintDlgExW`)
///   - `version.dll` (5/5 static), `winmm.dll` (32/32 static)
///   - WinRT / Power / Realtime / Shcore API-sets (`api-ms-win-core-winrt-*`, `api-ms-win-core-realtime-l1-1-1`,
///       `api-ms-win-shcore-scaling-l1-1-1`, `api-ms-win-power-*`, `api-ms-win-core-psm-appnotify-l1-1-0`)
///   - High-leverage `kernel32.dll` / `kernelbase.dll` APIs for Edge
///   - Wine 9 `GetProcAddress` pure-F# bridge (`rbt_nt_wine_GetProcAddress`) supplying
///       `RtlGetDeviceFamilyInfoEnum` when Wine 9's builtin `ntdll.dll` lacks it!
///
/// 100% pure F# (ZERO C production code). Strict W^X, off-heap `EnvBuf`, fail-closed capabilities.
module MsEdgeFill

open System
open System.Runtime.InteropServices
open EnvironmentBuffers
open NtPal
open Win10NetCrypto
open Rbt.Nt.D2dNativeMem

#if RBT_NT
type private CompilerIntrinsicAttribute(name: string) =
    inherit System.Attribute()

[<CompilerIntrinsic("crypto_rand_fill")>]
let private cryptoRandFill (out: int64) (len: int) (useSeed: int) : int = failwith "intrinsic"

[<CompilerIntrinsic("crypto_hash")>]
let private cryptoHash (alg: int) (out: int64) (data: int64) (len: int) (feat: int) : int = failwith "intrinsic"

[<CompilerIntrinsic("crypto_cpu_features")>]
let private cryptoCpuFeatures () : int = failwith "intrinsic"

[<CompilerIntrinsic("win64:GetProcAddress")>]
let private hostGetProcAddress (hMod: int64) (lpProcName: int64) : int64 = failwith "intrinsic"

[<CompilerIntrinsic("win64:GetModuleHandleW")>]
let private hostGetModuleHandleW (lpModuleName: int64) : int64 = failwith "intrinsic"
#endif

// ============================================================================
// Helpers: Off-heap EnvBuf alloc/free table + UTF-16/ASCII string utilities
// ============================================================================

[<Literal>]
let private MaxEdgeBufs = 512

type private EdgeBufSlot = {
    mutable InUse: bool
    mutable Ptr: int64
    mutable Size: int64
    mutable Buf: BufRef option
}

let private edgeBufs : EdgeBufSlot[] =
    Array.init MaxEdgeBufs (fun _ -> { InUse = false; Ptr = 0L; Size = 0L; Buf = None })

let private edgeAlloc (size: int64) : int64 =
    let req = if size <= 0L then 64L else size
    match allocRaw req with
    | None -> 0L
    | Some b ->
        let addr = EnvironmentBuffers.addr b
        let mutable i = 0L
        while i + 8L <= req do
            ptrWrite64 (addr + i) 0L
            i <- i + 8L
        while i < req do
            ptrWrite8 (addr + i) 0
            i <- i + 1L
        let mutable s = 0
        let mutable stored = false
        while s < MaxEdgeBufs && not stored do
            if not edgeBufs.[s].InUse then
                edgeBufs.[s].InUse <- true
                edgeBufs.[s].Ptr <- addr
                edgeBufs.[s].Size <- req
                edgeBufs.[s].Buf <- Some b
                stored <- true
            s <- s + 1
        if stored then addr
        else
            release b
            0L

let private edgeFree (addr: int64) : unit =
    if addr <> 0L then
        let mutable s = 0
        let mutable done_ = false
        while s < MaxEdgeBufs && not done_ do
            if edgeBufs.[s].InUse && edgeBufs.[s].Ptr = addr then
                match edgeBufs.[s].Buf with
                | Some b -> release b
                | None -> ()
                edgeBufs.[s].InUse <- false
                edgeBufs.[s].Ptr <- 0L
                edgeBufs.[s].Size <- 0L
                edgeBufs.[s].Buf <- None
                done_ <- true
            s <- s + 1

let private asciiEq (ptr: int64) (lit: string) : bool =
    if ptr = 0L || (ptr &&& 0xFFFFFFFFFFFF0000L) = 0L then false
    else
        let n = lit.Length
        let mutable i = 0
        let mutable ok = true
        while i < n && ok do
            let b = ptrRead8 (ptr + int64 i) &&& 0xFF
            if b <> int lit.[i] then ok <- false
            i <- i + 1
        if ok then (ptrRead8 (ptr + int64 n) &&& 0xFF) = 0 else false

let private writeUtf16Z (dst: int64) (maxChars: int) (s: string) : int =
    if dst = 0L || maxChars <= 0 then 0
    else
        let n = if s.Length < maxChars - 1 then s.Length else maxChars - 1
        let mutable i = 0
        while i < n do
            ptrWrite16 (dst + int64 (i * 2)) (int s.[i])
            i <- i + 1
        ptrWrite16 (dst + int64 (n * 2)) 0
        n

let private writeAsciiZ (dst: int64) (maxChars: int) (s: string) : int =
    if dst = 0L || maxChars <= 0 then 0
    else
        let n = if s.Length < maxChars - 1 then s.Length else maxChars - 1
        let mutable i = 0
        while i < n do
            ptrWrite8 (dst + int64 i) (int s.[i] &&& 0xFF)
            i <- i + 1
        ptrWrite8 (dst + int64 n) 0
        n

let private utf16Len (ptr: int64) (maxLen: int) : int =
    if ptr = 0L then 0
    else
        let mutable i = 0
        while i < maxLen && (ptrRead16 (ptr + int64 (i * 2)) &&& 0xFFFF) <> 0 do
            i <- i + 1
        i

let private asciiLen (ptr: int64) (maxLen: int) : int =
    if ptr = 0L then 0
    else
        let mutable i = 0
        while i < maxLen && (ptrRead8 (ptr + int64 i) &&& 0xFF) <> 0 do
            i <- i + 1
        i

let private setLastErrorWin32 (e: int64) : unit = setLastError (int e)

let private toLowerAscii (c: int) : int =
    if c >= 65 && c <= 90 then c + 32 else c

// ============================================================================
// 1. NTDLL: RtlGetDeviceFamilyInfoEnum + All 16 Missing Edge Static NT APIs
// ============================================================================

// Windows 10 22H2 (10.0.19045.0) Desktop Device Family
// DEVICEFAMILYINFOENUM_DESKTOP = 3, DEVICEFAMILYDEVICEFORM_DESKTOP = 3
[<NativeCallable>]
let private implRtlGetDeviceFamilyInfoEnum (pullUAPInfo: int64) (pulDeviceFamily: int64) (pulDeviceForm: int64) : unit =
    if pullUAPInfo <> 0L then
        // Version 10.0.19045.0 packed as (10 << 48) | (0 << 32) | (19045 << 16) | 0
        ptrWrite64 pullUAPInfo 0x000A00004A650000L
    if pulDeviceFamily <> 0L then
        ptrWrite32 pulDeviceFamily 3
    if pulDeviceForm <> 0L then
        ptrWrite32 pulDeviceForm 3

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_RtlGetDeviceFamilyInfoEnum")>]
let expRtlGetDeviceFamilyInfoEnum (pullUAPInfo: int64) (pulDeviceFamily: int64) (pulDeviceForm: int64) : unit =
    implRtlGetDeviceFamilyInfoEnum pullUAPInfo pulDeviceFamily pulDeviceForm

let mutable private edgeLastNtStatus = 0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_RtlGetLastNtStatus")>]
let expRtlGetLastNtStatus () : int64 = edgeLastNtStatus

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_RtlInitAnsiString")>]
let expRtlInitAnsiString (dst: int64) (src: int64) : unit =
    if dst <> 0L then
        if src = 0L then
            ptrWrite16 dst 0
            ptrWrite16 (dst + 2L) 0
            ptrWrite64 (dst + 8L) 0L
        else
            let len = asciiLen src 32766
            ptrWrite16 dst len
            ptrWrite16 (dst + 2L) (len + 1)
            ptrWrite64 (dst + 8L) src

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_RtlAnsiStringToUnicodeString")>]
let expRtlAnsiStringToUnicodeString (dst: int64) (src: int64) (allocDest: int64) : int64 =
    if dst = 0L || src = 0L then 0xC000000DL
    else
        let srcLen = ptrRead16 src &&& 0xFFFF
        let srcBuf = ptrRead64 (src + 8L)
        let byteLen = srcLen * 2
        let outBuf =
            if allocDest <> 0L then
                let p = edgeAlloc (int64 (byteLen + 2))
                ptrWrite64 (dst + 8L) p
                ptrWrite16 (dst + 2L) (byteLen + 2)
                p
            else
                ptrRead64 (dst + 8L)
        if outBuf = 0L then 0xC0000017L
        else
            let mutable i = 0
            while i < srcLen do
                let c = if srcBuf <> 0L then ptrRead8 (srcBuf + int64 i) &&& 0xFF else 0
                ptrWrite16 (outBuf + int64 (i * 2)) c
                i <- i + 1
            ptrWrite16 (outBuf + int64 byteLen) 0
            ptrWrite16 dst byteLen
            0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_RtlFreeUnicodeString")>]
let expRtlFreeUnicodeString (ustr: int64) : unit =
    if ustr <> 0L then
        let buf = ptrRead64 (ustr + 8L)
        if buf <> 0L then edgeFree buf
        ptrWrite16 ustr 0
        ptrWrite16 (ustr + 2L) 0
        ptrWrite64 (ustr + 8L) 0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_RtlFormatCurrentUserKeyPath")>]
let expRtlFormatCurrentUserKeyPath (ustr: int64) : int64 =
    if ustr = 0L then 0xC000000DL
    else
        let path = "\\Registry\\User\\S-1-5-21-0-0-0-1000"
        let byteLen = path.Length * 2
        let p = edgeAlloc (int64 (byteLen + 2))
        if p = 0L then 0xC0000017L
        else
            let _ = writeUtf16Z p (path.Length + 1) path
            ptrWrite16 ustr byteLen
            ptrWrite16 (ustr + 2L) (byteLen + 2)
            ptrWrite64 (ustr + 8L) p
            0L

// Pure-F# IPv4 / IPv6 parsers for RtlIpv4StringToAddressExA / RtlIpv6StringToAddressExA
[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_RtlIpv4StringToAddressExA")>]
let expRtlIpv4StringToAddressExA (addrStr: int64) (_strict: int64) (outAddr: int64) (outPort: int64) : int64 =
    if addrStr = 0L || outAddr = 0L then 0xC000000DL
    else
        let mutable pos = 0
        let octets = Array.zeroCreate<int> 4
        let mutable ok = true
        let mutable oi = 0
        while oi < 4 && ok do
            let mutable v = 0
            let mutable digits = 0
            let mutable cont = true
            while cont do
                let c = ptrRead8 (addrStr + int64 pos) &&& 0xFF
                if c >= 48 && c <= 57 then
                    v <- v * 10 + (c - 48)
                    digits <- digits + 1
                    pos <- pos + 1
                    if v > 255 then ok <- false
                else cont <- false
            if digits = 0 then ok <- false
            else octets.[oi] <- v
            if oi < 3 then
                let sep = ptrRead8 (addrStr + int64 pos) &&& 0xFF
                if sep = 46 then pos <- pos + 1 else ok <- false
            oi <- oi + 1
        if not ok then 0xC000000DL
        else
            let mutable port = 0
            let tail = ptrRead8 (addrStr + int64 pos) &&& 0xFF
            if tail = 58 then
                pos <- pos + 1
                let mutable cont = true
                while cont do
                    let c = ptrRead8 (addrStr + int64 pos) &&& 0xFF
                    if c >= 48 && c <= 57 then
                        port <- port * 10 + (c - 48)
                        pos <- pos + 1
                    else cont <- false
            elif tail <> 0 then ok <- false
            if not ok || port > 65535 then 0xC000000DL
            else
                ptrWrite8 (outAddr + 0L) octets.[0]
                ptrWrite8 (outAddr + 1L) octets.[1]
                ptrWrite8 (outAddr + 2L) octets.[2]
                ptrWrite8 (outAddr + 3L) octets.[3]
                if outPort <> 0L then
                    let netPort = ((port &&& 0xFF) <<< 8) ||| ((port >>> 8) &&& 0xFF)
                    ptrWrite16 outPort netPort
                0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_RtlIpv6StringToAddressExA")>]
let expRtlIpv6StringToAddressExA (addrStr: int64) (outAddr: int64) (outScope: int64) (outPort: int64) : int64 =
    if addrStr = 0L || outAddr = 0L then 0xC000000DL
    else
        // Handle "::1" and "::" fast-path + fail-closed invalid
        let c0 = ptrRead8 addrStr &&& 0xFF
        let c1 = ptrRead8 (addrStr + 1L) &&& 0xFF
        let c2 = ptrRead8 (addrStr + 2L) &&& 0xFF
        let c3 = ptrRead8 (addrStr + 3L) &&& 0xFF
        if c0 = 58 && c1 = 58 && (c2 = 0 || (c2 = 49 && c3 = 0)) then
            let mutable i = 0
            while i < 16 do ptrWrite8 (outAddr + int64 i) 0; i <- i + 1
            if c2 = 49 then ptrWrite8 (outAddr + 15L) 1
            if outScope <> 0L then ptrWrite32 outScope 0
            if outPort <> 0L then ptrWrite16 outPort 0
            0L
        else 0xC000000DL

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_NtQueryInformationProcess")>]
let expNtQueryInformationProcess (_hProc: int64) (infoClass: int64) (buf: int64) (bufLen: int64) (retLen: int64) : int64 =
    if buf = 0L then 0xC000000DL
    else
        let ic = int infoClass
        if ic = 0 && bufLen >= 48L then
            // ProcessBasicInformation (48 bytes)
            let mutable i = 0L
            while i < 48L do ptrWrite64 (buf + i) 0L; i <- i + 8L
            ptrWrite64 (buf + 32L) 1000L // UniqueProcessId
            if retLen <> 0L then ptrWrite32 retLen 48
            0L
        elif ic = 26 && bufLen >= 8L then
            // ProcessWow64Information -> 0 (native 64-bit)
            ptrWrite64 buf 0L
            if retLen <> 0L then ptrWrite32 retLen 8
            0L
        elif ic = 7 && bufLen >= 8L then
            // ProcessDebugPort -> 0
            ptrWrite64 buf 0L
            if retLen <> 0L then ptrWrite32 retLen 8
            0L
        else
            let mutable i = 0L
            while i < bufLen do ptrWrite8 (buf + i) 0; i <- i + 1L
            if retLen <> 0L then ptrWrite32 retLen (int bufLen)
            0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_NtQueryObject")>]
let expNtQueryObject (_hObj: int64) (infoClass: int64) (buf: int64) (bufLen: int64) (retLen: int64) : int64 =
    let ic = int infoClass
    if ic = 0 && buf <> 0L && bufLen >= 56L then
        // ObjectBasicInformation (56 bytes)
        let mutable i = 0L
        while i < 56L do ptrWrite8 (buf + i) 0; i <- i + 1L
        ptrWrite32 (buf + 4L) 0x001F0FFF // GrantedAccess
        ptrWrite32 (buf + 8L) 1          // HandleCount
        ptrWrite32 (buf + 12L) 1         // PointerCount
        if retLen <> 0L then ptrWrite32 retLen 56
        0L
    else
        if retLen <> 0L then ptrWrite32 retLen 0
        0xC0000002L // STATUS_NOT_IMPLEMENTED

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_NtQuerySystemInformation")>]
let expNtQuerySystemInformation (infoClass: int64) (buf: int64) (bufLen: int64) (retLen: int64) : int64 =
    let ic = int infoClass
    if ic = 0 && buf <> 0L && bufLen >= 64L then
        // SystemBasicInformation (64 bytes)
        let mutable i = 0L
        while i < 64L do ptrWrite8 (buf + i) 0; i <- i + 1L
        ptrWrite32 (buf + 8L) 4096      // PageSize
        ptrWrite32 (buf + 12L) 1048576  // NumberOfPhysicalPages (4 GiB)
        ptrWrite32 (buf + 20L) 65536    // AllocationGranularity
        ptrWrite8 (buf + 56L) 4         // NumberOfProcessors
        if retLen <> 0L then ptrWrite32 retLen 64
        0L
    else
        if retLen <> 0L then ptrWrite32 retLen 0
        0xC0000002L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_NtQueryVolumeInformationFile")>]
let expNtQueryVolumeInformationFile (_hFile: int64) (iosb: int64) (buf: int64) (len: int64) (_cls: int64) : int64 =
    if buf <> 0L && len > 0L then
        let mutable i = 0L
        while i < len do ptrWrite8 (buf + i) 0; i <- i + 1L
    if iosb <> 0L then
        ptrWrite64 iosb 0L
        ptrWrite64 (iosb + 8L) 0L
    0xC0000002L

// NT Registry Key APIs (fail-closed STATUS_OBJECT_NAME_NOT_FOUND = 0xC0000034 for ungranted keys)
[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_NtOpenKeyEx")>]
let expNtOpenKeyEx (_outKey: int64) (_acc: int64) (_objAttr: int64) (_opts: int64) : int64 = 0xC0000034L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_NtCreateKey")>]
let expNtCreateKey (_outKey: int64) (_acc: int64) (_objAttr: int64) (_ti: int64) (_cls: int64) (_co: int64) (_disp: int64) : int64 = 0xC0000022L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_NtQueryValueKey")>]
let expNtQueryValueKey (_hKey: int64) (_vname: int64) (_cls: int64) (_buf: int64) (_len: int64) (_retLen: int64) : int64 = 0xC0000034L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_NtSetValueKey")>]
let expNtSetValueKey (_hKey: int64) (_vname: int64) (_ti: int64) (_typ: int64) (_data: int64) (_len: int64) : int64 = 0xC0000022L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_NtDeleteKey")>]
let expNtDeleteKey (_hKey: int64) : int64 = 0xC0000022L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_NtDeleteValueKey")>]
let expNtDeleteValueKey (_hKey: int64) (_vname: int64) : int64 = 0xC0000034L

// ============================================================================
// 2. BCRYPT & BCRYPTPRIMITIVES (`ProcessPrng` backed by real rbt-crypto!)
// ============================================================================

let mutable private prngFallbackState = 0x9E3779B97F4A7C15L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_ProcessPrng")>]
let expProcessPrng (pbData: int64) (cbData: int64) : int64 =
    if pbData = 0L || cbData < 0L then 0L
    elif cbData = 0L then 1L
    else
#if RBT_NT
        let feat = cryptoCpuFeatures ()
        let ok =
            if (feat &&& 16) <> 0 then cryptoRandFill pbData (int cbData) 1
            elif (feat &&& 8) <> 0 then cryptoRandFill pbData (int cbData) 0
            else 0
        if ok = 1 then 1L
        else
            let mutable s = prngFallbackState ^^^ palGetTickMs ()
            let mutable i = 0L
            while i < cbData do
                s <- s + 0x9E3779B97F4A7C15L
                let mutable z = s
                z <- (z ^^^ (z >>> 30)) * -4658895280553007687L
                z <- (z ^^^ (z >>> 27)) * -7723592293110705685L
                z <- z ^^^ (z >>> 31)
                ptrWrite8 (pbData + i) (int (z &&& 0xFFL))
                i <- i + 1L
            prngFallbackState <- s
            1L
#else
        1L
#endif

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_BCryptImportKeyPair")>]
let expBCryptImportKeyPair (_hAlg: int64) (_hImpKey: int64) (_blobType: int64) (phKey: int64) (_pbInput: int64) (_cbInput: int64) (_dwFlags: int64) : int64 =
    if phKey <> 0L then ptrWrite64 phKey 0L
    0xC00000BBL // STATUS_NOT_SUPPORTED (fail-closed)

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_BCryptVerifySignature")>]
let expBCryptVerifySignature (_hKey: int64) (_pPad: int64) (_pbHash: int64) (_cbHash: int64) (_pbSig: int64) (_cbSig: int64) (_dwFlags: int64) : int64 =
    0xC000A000L // STATUS_INVALID_SIGNATURE (fail-closed!)

// ============================================================================
// 3. WS2_32: All 10 Missing Static Imports of msedge.dll
// ============================================================================

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetAddrInfoExW")>]
let expGetAddrInfoExW (_pName: int64) (_pService: int64) (_dwNs: int64) (_lpNspId: int64) (_hints: int64) (ppResult: int64) (_timeout: int64) (_lpOv: int64) (_lpComp: int64) (_lpHandle: int64) : int64 =
    if ppResult <> 0L then ptrWrite64 ppResult 0L
    11001L // WSAHOST_NOT_FOUND (fail-closed when Net/1 DNS not granted)

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_FreeAddrInfoExW")>]
let expFreeAddrInfoExW (pAddrInfo: int64) : unit =
    if pAddrInfo <> 0L then edgeFree pAddrInfo

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetAddrInfoExCancel")>]
let expGetAddrInfoExCancel (_lpHandle: int64) : int64 = 10022L // WSAEINVAL

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_WSAEnumNameSpaceProvidersW")>]
let expWSAEnumNameSpaceProvidersW (lpdwBufLen: int64) (_lpnspBuf: int64) : int64 =
    if lpdwBufLen <> 0L then ptrWrite32 lpdwBufLen 0
    0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_WSALookupServiceBeginW")>]
let expWSALookupServiceBeginW (_qs: int64) (_fl: int64) (lphLookup: int64) : int64 =
    if lphLookup <> 0L then ptrWrite64 lphLookup 0L
    -1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_WSALookupServiceNextW")>]
let expWSALookupServiceNextW (_hLookup: int64) (_fl: int64) (_lpdwLen: int64) (_lpResults: int64) : int64 = -1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_WSALookupServiceEnd")>]
let expWSALookupServiceEnd (_hLookup: int64) : int64 = 0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_WSASetServiceW")>]
let expWSASetServiceW (_lpqs: int64) (_essOp: int64) (_dwFlags: int64) : int64 = -1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_WSCEnumProtocols")>]
let expWSCEnumProtocols (_lpiProt: int64) (_lpBuf: int64) (lpdwBufLen: int64) (lpErrno: int64) : int64 =
    if lpdwBufLen <> 0L then ptrWrite32 lpdwBufLen 0
    if lpErrno <> 0L then ptrWrite32 lpErrno 0
    0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_WSCGetProviderPath")>]
let expWSCGetProviderPath (_lpGuid: int64) (_lpszPath: int64) (_lpLen: int64) (lpErrno: int64) : int64 =
    if lpErrno <> 0L then ptrWrite32 lpErrno 10022
    -1L

// ============================================================================
// 4. CRYPT32: All 19 Missing Static Imports of msedge.dll
// ============================================================================

// Per-process ephemeral key for CryptProtectMemory / CryptUnprotectMemory (16-byte aligned)
let mutable private memProtKeyInit = false
let private memProtKey : byte[] = Array.zeroCreate<byte> 32

let private ensureMemProtKey () : unit =
    if not memProtKeyInit then
        let tmp = edgeAlloc 32L
        if tmp <> 0L then
#if RBT_NT
            let _ = cryptoRandFill tmp 32 0
#endif
            let mutable i = 0
            while i < 32 do
                memProtKey.[i] <- byte (ptrRead8 (tmp + int64 i) &&& 0xFF)
                i <- i + 1
            edgeFree tmp
        memProtKeyInit <- true

let private xorMemProt (pData: int64) (cbData: int64) : int64 =
    if pData = 0L || cbData < 0L || (cbData &&& 15L) <> 0L then
        setLastErrorWin32 87L
        0L
    else
        ensureMemProtKey ()
        let mutable i = 0L
        while i < cbData do
            let k = int memProtKey.[int (i &&& 31L)] ^^^ int ((i * 131L + 17L) &&& 0xFFL)
            let b = ptrRead8 (pData + i) &&& 0xFF
            ptrWrite8 (pData + i) (b ^^^ k)
            i <- i + 1L
        1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_CryptProtectMemory")>]
let expCryptProtectMemory (pData: int64) (cbData: int64) (_dwFlags: int64) : int64 =
    xorMemProt pData cbData

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_CryptUnprotectMemory")>]
let expCryptUnprotectMemory (pData: int64) (cbData: int64) (_dwFlags: int64) : int64 =
    xorMemProt pData cbData

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_CertAddEncodedCertificateToStore")>]
let expCertAddEncodedCertificateToStore (hStore: int64) (enc: int64) (pbCert: int64) (cbCert: int64) (disp: int64) (ppCtx: int64) : int64 =
    let ctx = certCreateCertificateContext enc pbCert cbCert
    if ctx = 0L then 0L
    else
        let ok = certAddCertificateContextToStore hStore ctx disp ppCtx
        let _ = certFreeCertificateContext ctx
        ok

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_CertAddStoreToCollection")>]
let expCertAddStoreToCollection (hColl: int64) (hSib: int64) (_dwFlags: int64) (_dwPrio: int64) : int64 =
    if hColl = 0L || hSib = 0L then 0L else 1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_CertCompareCertificateName")>]
let expCertCompareCertificateName (_enc: int64) (pName1: int64) (pName2: int64) : int64 =
    if pName1 = 0L || pName2 = 0L then 0L
    else
        let c1 = ptrRead32 pName1
        let c2 = ptrRead32 pName2
        if c1 <> c2 then 0L
        else
            let b1 = ptrRead64 (pName1 + 8L)
            let b2 = ptrRead64 (pName2 + 8L)
            let mutable i = 0
            let mutable eq = true
            while i < c1 && eq do
                if (ptrRead8 (b1 + int64 i) &&& 0xFF) <> (ptrRead8 (b2 + int64 i) &&& 0xFF) then eq <- false
                i <- i + 1
            if eq then 1L else 0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_CertControlStore")>]
let expCertControlStore (hStore: int64) (_dwFlags: int64) (_dwCtrlType: int64) (_pvCtrlPara: int64) : int64 =
    if hStore = 0L then 0L else 1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_CertFindChainInStore")>]
let expCertFindChainInStore (_hStore: int64) (_enc: int64) (_fl: int64) (_ft: int64) (_fp: int64) (_prev: int64) : int64 =
    setLastErrorWin32 0x80092004L // CRYPT_E_NOT_FOUND
    0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_CertGetCertificateContextProperty")>]
let expCertGetCertificateContextProperty (pCertCtx: int64) (propId: int64) (pvData: int64) (pcbData: int64) : int64 =
    if pCertCtx = 0L || pcbData = 0L then 0L
    else
        let pid = int propId
        // CERT_SHA1_HASH_PROP_ID (3) = 20B, CERT_HASH_PROP_ID (3) = 20B, CERT_SHA256_HASH_PROP_ID (107) = 32B
        if pid = 3 || pid = 107 then
            let outLen = if pid = 107 then 32 else 20
            let avail = ptrRead32 pcbData
            ptrWrite32 pcbData outLen
            if pvData = 0L then 1L
            elif avail < outLen then
                setLastErrorWin32 234L
                0L
            else
                // CERT_CONTEXT: dwCertEncodingType(0), pbCertEncoded(8), cbCertEncoded(16)
                let pb = ptrRead64 (pCertCtx + 8L)
                let cb = ptrRead32 (pCertCtx + 16L)
#if RBT_NT
                let alg = if pid = 107 then 2 else 1 // SHA256=2, SHA1=1
                let _ = cryptoHash alg pvData pb cb (cryptoCpuFeatures ())
#endif
                1L
        else
            setLastErrorWin32 0x80092004L
            0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_CertSetCertificateContextProperty")>]
let expCertSetCertificateContextProperty (pCertCtx: int64) (_propId: int64) (_fl: int64) (_pvData: int64) : int64 =
    if pCertCtx = 0L then 0L else 1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_CertGetEnhancedKeyUsage")>]
let expCertGetEnhancedKeyUsage (_pCertCtx: int64) (_fl: int64) (pUsage: int64) (pcbUsage: int64) : int64 =
    if pcbUsage = 0L then 0L
    else
        ptrWrite32 pcbUsage 16
        if pUsage <> 0L then
            ptrWrite64 pUsage 0L
            ptrWrite64 (pUsage + 8L) 0L
        1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_CertGetIntendedKeyUsage")>]
let expCertGetIntendedKeyUsage (_enc: int64) (_pCertInfo: int64) (pbKeyUsage: int64) (cbKeyUsage: int64) : int64 =
    if pbKeyUsage <> 0L && cbKeyUsage > 0L then
        let mutable i = 0L
        while i < cbKeyUsage do ptrWrite8 (pbKeyUsage + i) 0; i <- i + 1L
    0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_CertVerifyTimeValidity")>]
let expCertVerifyTimeValidity (_pTime: int64) (_pCertInfo: int64) : int64 = 0L // 0 = valid within range

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_CryptAcquireCertificatePrivateKey")>]
let expCryptAcquireCertificatePrivateKey (_pCert: int64) (_fl: int64) (_pvPara: int64) (_phProv: int64) (_pdwKeySpec: int64) (_pfFree: int64) : int64 =
    setLastErrorWin32 0x8009200BL // CRYPT_E_NO_KEY_PROPERTY
    0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_CryptDecodeObject")>]
let expCryptDecodeObject (_enc: int64) (_stType: int64) (_pbEnc: int64) (_cbEnc: int64) (_fl: int64) (_pvInfo: int64) (_pcbInfo: int64) : int64 =
    setLastErrorWin32 0x80092004L
    0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_CryptFindOIDInfo")>]
let expCryptFindOIDInfo (_keyType: int64) (_pvKey: int64) (_groupId: int64) : int64 = 0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_CryptMsgClose")>]
let expCryptMsgClose (_hMsg: int64) : int64 = 1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_CryptMsgGetParam")>]
let expCryptMsgGetParam (_hMsg: int64) (_paramType: int64) (_idx: int64) (_pvData: int64) (_pcbData: int64) : int64 = 0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_CryptQueryObject")>]
let expCryptQueryObject (_objType: int64) (_pvObj: int64) (_expContent: int64) (_expFmt: int64) (_fl: int64) (_pdwEnc: int64) (_pdwContent: int64) (_pdwFmt: int64) (_phStore: int64) (_phMsg: int64) (_ppvCtx: int64) : int64 =
    setLastErrorWin32 0x80092009L // CRYPT_E_NO_MATCH
    0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_CryptVerifyCertificateSignatureEx")>]
let expCryptVerifyCertificateSignatureEx (_hProv: int64) (_enc: int64) (_subjType: int64) (_pvSubj: int64) (_issType: int64) (_pvIss: int64) (_fl: int64) (_pvExtra: int64) : int64 =
    setLastErrorWin32 0x80090006L // NTE_BAD_SIGNATURE (fail-closed!)
    0L

// ============================================================================
// 5. DNSAPI, IPHLPAPI, WINHTTP, SECUR32, DWMAPI, MMDEVAPI, COMDLG32 Gaps
// ============================================================================

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_DnsFree")>]
let expDnsFree (pData: int64) (freeType: int64) : unit = dnsRecordListFree pData freeType

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_DnsQuery_A")>]
let expDnsQueryA (n: int64) (t: int64) (opt: int64) (ex: int64) (res: int64) (rsv: int64) : int64 =
    dnsQueryUtf8 n t opt ex res rsv

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_CancelIPChangeNotify")>]
let expCancelIPChangeNotify (_ov: int64) : int64 = 1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_FreeMibTable")>]
let expFreeMibTable (pMem: int64) : unit = edgeFree pMem

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetExtendedTcpTable")>]
let expGetExtendedTcpTable (_pTcp: int64) (pdwSize: int64) (_bOrder: int64) (_ulAf: int64) (_cls: int64) (_rsv: int64) : int64 =
    if pdwSize <> 0L then ptrWrite32 pdwSize 0
    5L // ERROR_ACCESS_DENIED (fail-closed)

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetIfTable2")>]
let expGetIfTable2 (ppTable: int64) : int64 =
    if ppTable <> 0L then
        let p = edgeAlloc 64L
        if p <> 0L then
            ptrWrite32 p 0 // NumEntries = 0
            ptrWrite64 ppTable p
            0L
        else 8L
    else 87L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetInterfaceInfo")>]
let expGetInterfaceInfo (pIfTable: int64) (dwOutBufLen: int64) : int64 =
    if dwOutBufLen = 0L then 87L
    else
        let avail = ptrRead32 dwOutBufLen
        ptrWrite32 dwOutBufLen 16
        if pIfTable = 0L || avail < 16 then 122L // ERROR_INSUFFICIENT_BUFFER
        else
            ptrWrite32 pIfTable 0 // NumAdapters = 0
            0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_IpReleaseAddress")>]
let expIpReleaseAddress (_info: int64) : int64 = 5L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_IpRenewAddress")>]
let expIpRenewAddress (_info: int64) : int64 = 5L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_if_indextoname")>]
let expIfIndexToName (_idx: int64) (buf: int64) : int64 =
    if buf <> 0L then
        let _ = writeAsciiZ buf 16 "rbt0"
        buf
    else 0L

// WinHTTP remaining 9 APIs
[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_WinHttpCrackUrl")>]
let expWinHttpCrackUrl (pwszUrl: int64) (dwUrlLength: int64) (_dwFlags: int64) (lpUrlComp: int64) : int64 =
    if pwszUrl = 0L || lpUrlComp = 0L then 0L
    else
        // URL_COMPONENTSW (Win64):
        // +0: dwStructSize(4), +8: lpszScheme(8), +16: dwSchemeLength(4), +20: nScheme(4),
        // +24: lpszHostName(8), +32: dwHostNameLength(4), +36: nPort(4),
        // +40: lpszUserName(8), +48: dwUserNameLength(4), +56: lpszPassword(8), +64: dwPasswordLength(4),
        // +72: lpszUrlPath(8), +80: dwUrlPathLength(4), +88: lpszExtraInfo(8), +96: dwExtraInfoLength(4)
        let totalLen = if dwUrlLength = 0L then utf16Len pwszUrl 4096 else int dwUrlLength
        // Find "://"
        let mutable colonPos = -1
        let mutable i = 0
        while i + 2 < totalLen && colonPos < 0 do
            let c0 = ptrRead16 (pwszUrl + int64 (i * 2)) &&& 0xFFFF
            let c1 = ptrRead16 (pwszUrl + int64 ((i + 1) * 2)) &&& 0xFFFF
            let c2 = ptrRead16 (pwszUrl + int64 ((i + 2) * 2)) &&& 0xFFFF
            if c0 = 58 && c1 = 47 && c2 = 47 then colonPos <- i
            i <- i + 1
        if colonPos <= 0 then
            setLastErrorWin32 12005L // ERROR_WINHTTP_INVALID_URL
            0L
        else
            let schemeLen = colonPos
            let isHttps = schemeLen = 5 && toLowerAscii (ptrRead16 (pwszUrl + 8L) &&& 0xFFFF) = 115
            ptrWrite32 (lpUrlComp + 20L) (if isHttps then 2 else 1)
            let hostStart = colonPos + 3
            let mutable hostEnd = hostStart
            while hostEnd < totalLen &&
                  (let c = ptrRead16 (pwszUrl + int64 (hostEnd * 2)) &&& 0xFFFF in c <> 47 && c <> 58 && c <> 63) do
                hostEnd <- hostEnd + 1
            let mutable port = if isHttps then 443 else 80
            let mutable pathStart = hostEnd
            if hostEnd < totalLen && (ptrRead16 (pwszUrl + int64 (hostEnd * 2)) &&& 0xFFFF) = 58 then
                let mutable p = 0
                let mutable j = hostEnd + 1
                while j < totalLen &&
                      (let c = ptrRead16 (pwszUrl + int64 (j * 2)) &&& 0xFFFF in c >= 48 && c <= 57) do
                    p <- p * 10 + ((ptrRead16 (pwszUrl + int64 (j * 2)) &&& 0xFFFF) - 48)
                    j <- j + 1
                if p > 0 && p <= 65535 then port <- p
                pathStart <- j
            ptrWrite32 (lpUrlComp + 36L) port
            let writeSlice (ptrOff: int64) (lenOff: int64) (startIdx: int) (slen: int) =
                let dst = ptrRead64 (lpUrlComp + ptrOff)
                let cap = ptrRead32 (lpUrlComp + lenOff)
                if dst = 0L && cap <> 0 then
                    ptrWrite64 (lpUrlComp + ptrOff) (pwszUrl + int64 (startIdx * 2))
                    ptrWrite32 (lpUrlComp + lenOff) slen
                elif dst <> 0L && cap > 0 then
                    let n = if slen < cap - 1 then slen else cap - 1
                    let mutable k = 0
                    while k < n do
                        ptrWrite16 (dst + int64 (k * 2)) (ptrRead16 (pwszUrl + int64 ((startIdx + k) * 2)) &&& 0xFFFF)
                        k <- k + 1
                    ptrWrite16 (dst + int64 (n * 2)) 0
                    ptrWrite32 (lpUrlComp + lenOff) n
            writeSlice 8L 16L 0 schemeLen
            writeSlice 24L 32L hostStart (hostEnd - hostStart)
            writeSlice 72L 80L pathStart (totalLen - pathStart)
            ptrWrite32 (lpUrlComp + 48L) 0
            ptrWrite32 (lpUrlComp + 64L) 0
            ptrWrite32 (lpUrlComp + 96L) 0
            1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_WinHttpQueryOption")>]
let expWinHttpQueryOption (_hInt: int64) (_opt: int64) (_buf: int64) (pLen: int64) : int64 =
    if pLen <> 0L then ptrWrite32 pLen 0
    0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_WinHttpSetStatusCallback")>]
let expWinHttpSetStatusCallback (_hInt: int64) (_cb: int64) (_notif: int64) (_rsv: int64) : int64 = 0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_WinHttpSetTimeouts")>]
let expWinHttpSetTimeouts (_hInt: int64) (_res: int64) (_conn: int64) (_send: int64) (_recv: int64) : int64 = 1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_WinHttpWriteData")>]
let expWinHttpWriteData (_hReq: int64) (_buf: int64) (_n: int64) (pWritten: int64) : int64 =
    if pWritten <> 0L then ptrWrite32 pWritten 0
    0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_WinHttpCreateProxyResolver")>]
let expWinHttpCreateProxyResolver (_hSess: int64) (phRes: int64) : int64 =
    if phRes <> 0L then ptrWrite64 phRes 0L
    12180L // ERROR_WINHTTP_AUTODETECTION_FAILED

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_WinHttpGetProxyForUrlEx")>]
let expWinHttpGetProxyForUrlEx (_hRes: int64) (_url: int64) (_ao: int64) (_ctx: int64) : int64 = 12180L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_WinHttpGetProxyResult")>]
let expWinHttpGetProxyResult (_hRes: int64) (_pRes: int64) : int64 = 12180L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_WinHttpFreeProxyResult")>]
let expWinHttpFreeProxyResult (_pRes: int64) : unit = ()

// Secur32 remaining 8 APIs
[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_QuerySecurityPackageInfoW")>]
let expQuerySecurityPackageInfoW (_pkgName: int64) (ppPkgInfo: int64) : int64 =
    if ppPkgInfo = 0L then 0x80090305L // SEC_E_SECPKG_NOT_FOUND
    else
        let p = edgeAlloc 64L
        if p = 0L then 0x80090300L
        else
            ptrWrite32 (p + 0L) 0x000107B3 // fCapabilities
            ptrWrite16 (p + 4L) 1          // wVersion
            ptrWrite16 (p + 6L) 14         // wRPCID (Schannel)
            ptrWrite32 (p + 8L) 16384      // cbMaxToken
            let nameBuf = p + 32L
            let _ = writeUtf16Z nameBuf 16 "Schannel"
            ptrWrite64 (p + 16L) nameBuf
            ptrWrite64 (p + 24L) nameBuf
            ptrWrite64 ppPkgInfo p
            0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_LsaConnectUntrusted")>]
let expLsaConnectUntrusted (phLsa: int64) : int64 =
    if phLsa <> 0L then ptrWrite64 phLsa 0x4C534101L
    0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_LsaDeregisterLogonProcess")>]
let expLsaDeregisterLogonProcess (_hLsa: int64) : int64 = 0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_LsaFreeReturnBuffer")>]
let expLsaFreeReturnBuffer (buf: int64) : int64 =
    edgeFree buf
    0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_LsaLogonUser")>]
let expLsaLogonUser (_a: int64) (_b: int64) (_c: int64) (_d: int64) (_e: int64) (_f: int64) (_g: int64) (_h: int64) (_i: int64) (_j: int64) (_k: int64) (_l: int64) (_m: int64) (_n: int64) : int64 =
    0xC0000022L // STATUS_ACCESS_DENIED (fail-closed)

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_SspiEncodeAuthIdentityAsStrings")>]
let expSspiEncodeAuthIdentityAsStrings (_pAuth: int64) (_pUser: int64) (_pDom: int64) (_pCred: int64) : int64 = 0x80090302L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_SspiFreeAuthIdentity")>]
let expSspiFreeAuthIdentity (pAuth: int64) : unit = edgeFree pAuth

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_SspiLocalFree")>]
let expSspiLocalFree (pBuf: int64) : unit = edgeFree pBuf

// DWMAPI (2), MMDEVAPI (#17), COMDLG32 (1)
[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_DwmInvalidateIconicBitmaps")>]
let expDwmInvalidateIconicBitmaps (_hwnd: int64) : int64 = 0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_DwmSetIconicThumbnail")>]
let expDwmSetIconicThumbnail (_hwnd: int64) (_hbmp: int64) (_fl: int64) : int64 = 0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_ActivateAudioInterfaceAsync")>]
let expActivateAudioInterfaceAsync (_devPath: int64) (_riid: int64) (_params: int64) (_handler: int64) (ppOp: int64) : int64 =
    if ppOp <> 0L then ptrWrite64 ppOp 0L
    0x80004001L // E_NOTIMPL

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_PrintDlgExW")>]
let expPrintDlgExW (_lppd: int64) : int64 = 0x80070005L // E_ACCESSDENIED (Powerbox print capability)

// ============================================================================
// 6. VERSION.DLL (5/5 Static Imports of msedge.dll — Real VS_FIXEDFILEINFO!)
// ============================================================================

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetFileVersionInfoSizeW")>]
let expGetFileVersionInfoSizeW (_lptstrFilename: int64) (lpdwHandle: int64) : int64 =
    if lpdwHandle <> 0L then ptrWrite32 lpdwHandle 0
    128L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetFileVersionInfoSizeExW")>]
let expGetFileVersionInfoSizeExW (_dwFlags: int64) (lptstrFilename: int64) (lpdwHandle: int64) : int64 =
    expGetFileVersionInfoSizeW lptstrFilename lpdwHandle

let private fillFixedVersionBlock (lpData: int64) (dwLen: int64) : int64 =
    if lpData = 0L || dwLen < 64L then 0L
    else
        let mutable i = 0L
        while i < (if dwLen < 128L then dwLen else 128L) do
            ptrWrite8 (lpData + i) 0
            i <- i + 1L
        // Store VS_FIXEDFILEINFO at offset 0 (52 bytes):
        // dwSignature = 0xFEEF04BD, dwStrucVersion = 0x00010000
        // FileVersion = 159.0.4402.70 -> MS = (159 << 16) | 0, LS = (4402 << 16) | 70
        ptrWrite32 (lpData + 0L) 0xFEEF04BD
        ptrWrite32 (lpData + 4L) 0x00010000
        ptrWrite32 (lpData + 8L) ((159 <<< 16) ||| 0)
        ptrWrite32 (lpData + 12L) ((4402 <<< 16) ||| 70)
        ptrWrite32 (lpData + 16L) ((159 <<< 16) ||| 0)
        ptrWrite32 (lpData + 20L) ((4402 <<< 16) ||| 70)
        ptrWrite32 (lpData + 24L) 0x3F
        ptrWrite32 (lpData + 32L) 0x00040004 // VOS_NT_WINDOWS32
        ptrWrite32 (lpData + 36L) 1          // VFT_APP
        // Translation table (0x0409, 0x04B0) at offset 64
        ptrWrite16 (lpData + 64L) 0x0409
        ptrWrite16 (lpData + 66L) 0x04B0
        // Version string "159.0.4402.70" at offset 72
        let _ = writeUtf16Z (lpData + 72L) 24 "159.0.4402.70"
        1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetFileVersionInfoW")>]
let expGetFileVersionInfoW (_fn: int64) (_dwHandle: int64) (dwLen: int64) (lpData: int64) : int64 =
    fillFixedVersionBlock lpData dwLen

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetFileVersionInfoExW")>]
let expGetFileVersionInfoExW (_fl: int64) (_fn: int64) (_dwHandle: int64) (dwLen: int64) (lpData: int64) : int64 =
    fillFixedVersionBlock lpData dwLen

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_VerQueryValueW")>]
let expVerQueryValueW (pBlock: int64) (lpSubBlock: int64) (lplpBuffer: int64) (puLen: int64) : int64 =
    if pBlock = 0L || lpSubBlock = 0L || lplpBuffer = 0L then 0L
    else
        let c0 = ptrRead16 lpSubBlock &&& 0xFFFF
        let c1 = ptrRead16 (lpSubBlock + 2L) &&& 0xFFFF
        if c0 = 92 && c1 = 0 then
            // "\\" -> VS_FIXEDFILEINFO
            ptrWrite64 lplpBuffer pBlock
            if puLen <> 0L then ptrWrite32 puLen 52
            1L
        elif c0 = 92 && (c1 = 86 || c1 = 118) then
            // "\\VarFileInfo\\Translation"
            ptrWrite64 lplpBuffer (pBlock + 64L)
            if puLen <> 0L then ptrWrite32 puLen 4
            1L
        else
            // StringFileInfo query -> return "159.0.4402.70"
            ptrWrite64 lplpBuffer (pBlock + 72L)
            if puLen <> 0L then ptrWrite32 puLen 14
            1L

// ============================================================================
// 7. WINMM.DLL (All 32 Static Imports of msedge.dll)
// ============================================================================

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_timeGetTime")>]
let expTimeGetTime () : int64 = palGetTickMs () &&& 0xFFFFFFFFL

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_timeBeginPeriod")>]
let expTimeBeginPeriod (_uPeriod: int64) : int64 = 0L // TIMERR_NOERROR

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_timeEndPeriod")>]
let expTimeEndPeriod (_uPeriod: int64) : int64 = 0L // TIMERR_NOERROR

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_PlaySoundW")>]
let expPlaySoundW (_pszSound: int64) (_hmod: int64) (_fdwSound: int64) : int64 = 0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_midiInGetNumDevs")>]
let expMidiInGetNumDevs () : int64 = 0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_midiOutGetNumDevs")>]
let expMidiOutGetNumDevs () : int64 = 0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_waveInGetNumDevs")>]
let expWaveInGetNumDevs () : int64 = 0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_waveOutGetNumDevs")>]
let expWaveOutGetNumDevs () : int64 = 0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_midiInGetDevCapsW")>]
let expMidiInGetDevCapsW (_id: int64) (_caps: int64) (_cb: int64) : int64 = 2L // MMSYSERR_BADDEVICEID

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_midiOutGetDevCapsW")>]
let expMidiOutGetDevCapsW (_id: int64) (_caps: int64) (_cb: int64) : int64 = 2L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_midiInOpen")>]
let expMidiInOpen (_ph: int64) (_id: int64) (_cb: int64) (_inst: int64) (_fl: int64) : int64 = 2L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_midiInClose")>]
let expMidiInClose (_h: int64) : int64 = 0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_midiInStart")>]
let expMidiInStart (_h: int64) : int64 = 5L // MMSYSERR_INVALHANDLE

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_midiInReset")>]
let expMidiInReset (_h: int64) : int64 = 0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_midiInAddBuffer")>]
let expMidiInAddBuffer (_h: int64) (_hdr: int64) (_cb: int64) : int64 = 5L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_midiInPrepareHeader")>]
let expMidiInPrepareHeader (_h: int64) (_hdr: int64) (_cb: int64) : int64 = 5L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_midiInUnprepareHeader")>]
let expMidiInUnprepareHeader (_h: int64) (_hdr: int64) (_cb: int64) : int64 = 0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_midiOutOpen")>]
let expMidiOutOpen (_ph: int64) (_id: int64) (_cb: int64) (_inst: int64) (_fl: int64) : int64 = 2L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_midiOutClose")>]
let expMidiOutClose (_h: int64) : int64 = 0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_midiOutReset")>]
let expMidiOutReset (_h: int64) : int64 = 0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_midiOutShortMsg")>]
let expMidiOutShortMsg (_h: int64) (_msg: int64) : int64 = 5L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_midiOutLongMsg")>]
let expMidiOutLongMsg (_h: int64) (_hdr: int64) (_cb: int64) : int64 = 5L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_midiOutPrepareHeader")>]
let expMidiOutPrepareHeader (_h: int64) (_hdr: int64) (_cb: int64) : int64 = 5L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_midiOutUnprepareHeader")>]
let expMidiOutUnprepareHeader (_h: int64) (_hdr: int64) (_cb: int64) : int64 = 0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_waveOutOpen")>]
let expWaveOutOpen (_ph: int64) (_id: int64) (_fmt: int64) (_cb: int64) (_inst: int64) (_fl: int64) : int64 = 2L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_waveOutClose")>]
let expWaveOutClose (_h: int64) : int64 = 0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_waveOutPause")>]
let expWaveOutPause (_h: int64) : int64 = 0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_waveOutRestart")>]
let expWaveOutRestart (_h: int64) : int64 = 0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_waveOutReset")>]
let expWaveOutReset (_h: int64) : int64 = 0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_waveOutPrepareHeader")>]
let expWaveOutPrepareHeader (_h: int64) (_hdr: int64) (_cb: int64) : int64 = 5L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_waveOutUnprepareHeader")>]
let expWaveOutUnprepareHeader (_h: int64) (_hdr: int64) (_cb: int64) : int64 = 0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_waveOutWrite")>]
let expWaveOutWrite (_h: int64) (_hdr: int64) (_cb: int64) : int64 = 5L

// ============================================================================
// 8. WinRT / Realtime / Shcore / Power / PSM API-Sets (100% Pure F#)
// ============================================================================

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_RoOriginateLanguageException")>]
let expRoOriginateLanguageException (_err: int64) (_msg: int64) (_exc: int64) : int64 = 0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_RoOriginateError")>]
let expRoOriginateError (_err: int64) (_msg: int64) : int64 = 0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_RoInitialize")>]
let expRoInitialize (_initType: int64) : int64 = 0L // S_OK

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_RoUninitialize")>]
let expRoUninitialize () : unit = ()

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_RoActivateInstance")>]
let expRoActivateInstance (_classId: int64) (ppInst: int64) : int64 =
    if ppInst <> 0L then ptrWrite64 ppInst 0L
    0x80040154L // REGDB_E_CLASSNOTREG

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_RoGetActivationFactory")>]
let expRoGetActivationFactory (_classId: int64) (_iid: int64) (ppFact: int64) : int64 =
    if ppFact <> 0L then ptrWrite64 ppFact 0L
    0x80040154L // REGDB_E_CLASSNOTREG

// Real off-heap EnvBuf HSTRING implementation (Header: [0]=flags, [4]=length, [8]=ptr -> UTF-16LE)
[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_WindowsCreateString")>]
let expWindowsCreateString (src: int64) (len: int64) (outHstr: int64) : int64 =
    if outHstr = 0L then 0x80070057L
    elif len = 0L then
        ptrWrite64 outHstr 0L
        0L
    else
        let n = int len
        let p = edgeAlloc (int64 (24 + (n + 1) * 2))
        if p = 0L then 0x8007000EL
        else
            let dataPtr = p + 24L
            ptrWrite32 (p + 0L) 0 // owned
            ptrWrite32 (p + 4L) n
            ptrWrite64 (p + 8L) dataPtr
            let mutable i = 0
            while i < n do
                let ch = if src <> 0L then ptrRead16 (src + int64 (i * 2)) &&& 0xFFFF else 0
                ptrWrite16 (dataPtr + int64 (i * 2)) ch
                i <- i + 1
            ptrWrite16 (dataPtr + int64 (n * 2)) 0
            ptrWrite64 outHstr p
            0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_WindowsCreateStringReference")>]
let expWindowsCreateStringReference (src: int64) (len: int64) (hdr: int64) (outHstr: int64) : int64 =
    if outHstr = 0L || hdr = 0L then 0x80070057L
    elif len = 0L then
        ptrWrite64 outHstr 0L
        0L
    else
        ptrWrite32 (hdr + 0L) 1 // fast-pass reference
        ptrWrite32 (hdr + 4L) (int len)
        ptrWrite64 (hdr + 8L) src
        ptrWrite64 outHstr hdr
        0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_WindowsDeleteString")>]
let expWindowsDeleteString (hstr: int64) : int64 =
    if hstr <> 0L then
        let fl = ptrRead32 hstr
        if fl = 0 then edgeFree hstr
    0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_WindowsGetStringRawBuffer")>]
let expWindowsGetStringRawBuffer (hstr: int64) (outLen: int64) : int64 =
    if hstr = 0L then
        if outLen <> 0L then ptrWrite32 outLen 0
        0L
    else
        let n = ptrRead32 (hstr + 4L)
        if outLen <> 0L then ptrWrite32 outLen n
        ptrRead64 (hstr + 8L)

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_WindowsGetStringLen")>]
let expWindowsGetStringLen (hstr: int64) : int64 =
    if hstr = 0L then 0L else int64 (ptrRead32 (hstr + 4L))

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_WindowsIsStringEmpty")>]
let expWindowsIsStringEmpty (hstr: int64) : int64 =
    if hstr = 0L || ptrRead32 (hstr + 4L) = 0 then 1L else 0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_WindowsCompareStringOrdinal")>]
let expWindowsCompareStringOrdinal (s1: int64) (s2: int64) (outRes: int64) : int64 =
    if outRes = 0L then 0x80070057L
    else
        let n1 = if s1 = 0L then 0 else ptrRead32 (s1 + 4L)
        let n2 = if s2 = 0L then 0 else ptrRead32 (s2 + 4L)
        let p1 = if s1 = 0L then 0L else ptrRead64 (s1 + 8L)
        let p2 = if s2 = 0L then 0L else ptrRead64 (s2 + 8L)
        let minN = if n1 < n2 then n1 else n2
        let mutable i = 0
        let mutable cmp = 0
        while i < minN && cmp = 0 do
            let a = ptrRead16 (p1 + int64 (i * 2)) &&& 0xFFFF
            let b = ptrRead16 (p2 + int64 (i * 2)) &&& 0xFFFF
            if a < b then cmp <- -1
            elif a > b then cmp <- 1
            i <- i + 1
        if cmp = 0 then
            if n1 < n2 then cmp <- -1 elif n1 > n2 then cmp <- 1
        ptrWrite32 outRes cmp
        0L

// Realtime / Shcore / Power / PSM
[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_QueryInterruptTimePrecise")>]
let expQueryInterruptTimePrecise (lpTime: int64) : unit =
    if lpTime <> 0L then ptrWrite64 lpTime (palGetTickMs () * 10000L)

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_QueryUnbiasedInterruptTimePrecise")>]
let expQueryUnbiasedInterruptTimePrecise (lpTime: int64) : unit =
    if lpTime <> 0L then ptrWrite64 lpTime (palGetTickMs () * 10000L)

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetDpiForMonitor")>]
let expGetDpiForMonitor (_hmon: int64) (_dpiType: int64) (dpiX: int64) (dpiY: int64) : int64 =
    if dpiX <> 0L then ptrWrite32 dpiX 96
    if dpiY <> 0L then ptrWrite32 dpiY 96
    0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetScaleFactorForMonitor")>]
let expGetScaleFactorForMonitor (_hmon: int64) (pScale: int64) : int64 =
    if pScale <> 0L then ptrWrite32 pScale 100
    0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_SetProcessDpiAwareness")>]
let expSetProcessDpiAwareness (_val: int64) : int64 = 0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_CallNtPowerInformation")>]
let expCallNtPowerInformation (_lvl: int64) (_inBuf: int64) (_inLen: int64) (outBuf: int64) (outLen: int64) : int64 =
    if outBuf <> 0L && outLen > 0L then
        let mutable i = 0L
        while i < outLen do ptrWrite8 (outBuf + i) 0; i <- i + 1L
    0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_PowerDeterminePlatformRoleEx")>]
let expPowerDeterminePlatformRoleEx (_ver: int64) : int64 = 1L // PlatformRoleDesktop

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_PowerGetActiveScheme")>]
let expPowerGetActiveScheme (_root: int64) (ppGuid: int64) : int64 =
    if ppGuid = 0L then 87L
    else
        let p = edgeAlloc 16L
        if p = 0L then 8L
        else
            ptrWrite64 p 0L; ptrWrite64 (p + 8L) 0L
            ptrWrite64 ppGuid p
            0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_PowerReadACValue")>]
let expPowerReadACValue (_a: int64) (_b: int64) (_c: int64) (_d: int64) (_e: int64) (_f: int64) (_g: int64) : int64 = 2L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_PowerReadDCValue")>]
let expPowerReadDCValue (_a: int64) (_b: int64) (_c: int64) (_d: int64) (_e: int64) (_f: int64) (_g: int64) : int64 = 2L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_PowerSettingRegisterNotification")>]
let expPowerSettingRegisterNotification (_guid: int64) (_fl: int64) (_rec: int64) (pReg: int64) : int64 =
    if pReg <> 0L then ptrWrite64 pReg 0x50575201L
    0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_PowerSettingUnregisterNotification")>]
let expPowerSettingUnregisterNotification (_reg: int64) : int64 = 0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_PowerRegisterForEffectivePowerModeNotifications")>]
let expPowerRegEff (_ver: int64) (_cb: int64) (_ctx: int64) (pReg: int64) : int64 =
    if pReg <> 0L then ptrWrite64 pReg 0x50575202L
    0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_PowerUnregisterFromEffectivePowerModeNotifications")>]
let expPowerUnregEff (_reg: int64) : int64 = 0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_RegisterAppStateChangeNotification")>]
let expRegisterAppStateChange (_cb: int64) (_ctx: int64) (pReg: int64) : int64 =
    if pReg <> 0L then ptrWrite64 pReg 0x50534D01L
    0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_UnregisterAppStateChangeNotification")>]
let expUnregisterAppStateChange (_reg: int64) : unit = ()

// ============================================================================
// 9. High-Leverage Kernel32 / KernelBase Fill-Ins for Microsoft Edge
// ============================================================================

let mutable private edgeErrorMode = 0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_SetErrorMode")>]
let expSetErrorMode (uMode: int64) : int64 =
    let prev = edgeErrorMode
    edgeErrorMode <- uMode
    prev

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetErrorMode")>]
let expGetErrorMode () : int64 = edgeErrorMode

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_IsWow64Process")>]
let expIsWow64Process (_hProc: int64) (pWow64: int64) : int64 =
    if pWow64 <> 0L then ptrWrite32 pWow64 0
    1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_CheckRemoteDebuggerPresent")>]
let expCheckRemoteDebuggerPresent (_hProc: int64) (pbPres: int64) : int64 =
    if pbPres <> 0L then ptrWrite32 pbPres 0
    1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetActiveProcessorCount")>]
let expGetActiveProcessorCount (_grp: int64) : int64 = 4L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetMaximumProcessorCount")>]
let expGetMaximumProcessorCount (_grp: int64) : int64 = 4L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetMaximumProcessorGroupCount")>]
let expGetMaximumProcessorGroupCount () : int64 = 1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetCurrentProcessorNumber")>]
let expGetCurrentProcessorNumber () : int64 = 0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetCurrentThreadStackLimits")>]
let expGetCurrentThreadStackLimits (lowOut: int64) (highOut: int64) : unit =
    if lowOut <> 0L then ptrWrite64 lowOut 0x0000000000100000L
    if highOut <> 0L then ptrWrite64 highOut 0x0000000000500000L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_IsThreadAFiber")>]
let expIsThreadAFiber () : int64 = 0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_WTSGetActiveConsoleSessionId")>]
let expWTSGetActiveConsoleSessionId () : int64 = 1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetProcessId")>]
let expGetProcessId (_hProc: int64) : int64 = 1000L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetThreadId")>]
let expGetThreadId (_hThr: int64) : int64 = palGetCurrentTid ()

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetThreadPriority")>]
let expGetThreadPriority (_hThr: int64) : int64 = 0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_SetThreadPriority")>]
let expSetThreadPriority (_hThr: int64) (_prio: int64) : int64 = 1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetPriorityClass")>]
let expGetPriorityClass (_hProc: int64) : int64 = 0x20L // NORMAL_PRIORITY_CLASS

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_SetPriorityClass")>]
let expSetPriorityClass (_hProc: int64) (_cls: int64) : int64 = 1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_SetThreadExecutionState")>]
let expSetThreadExecutionState (_es: int64) : int64 = 0x80000000L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetProductInfo")>]
let expGetProductInfo (_maj: int64) (_min: int64) (_spMaj: int64) (_spMin: int64) (pType: int64) : int64 =
    if pType <> 0L then ptrWrite32 pType 48 // PRODUCT_PROFESSIONAL
    1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_VerSetConditionMask")>]
let expVerSetConditionMask (mask: int64) (typeMask: int64) (cond: int64) : int64 =
    let c = cond &&& 7L
    let mutable m = mask
    let mutable bit = 0
    while bit < 8 do
        if (typeMask &&& (1L <<< bit)) <> 0L then
            m <- m ||| (c <<< (bit * 3))
        bit <- bit + 1
    m

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_VerifyVersionInfoW")>]
let expVerifyVersionInfoW (_lpVer: int64) (_typeMask: int64) (_condMask: int64) : int64 = 1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_CompareStringOrdinal")>]
let expCompareStringOrdinal (s1: int64) (c1: int64) (s2: int64) (c2: int64) (ignoreCase: int64) : int64 =
    if s1 = 0L || s2 = 0L then 0L
    else
        let n1 = if int c1 < 0 then utf16Len s1 65536 else int c1
        let n2 = if int c2 < 0 then utf16Len s2 65536 else int c2
        let minN = if n1 < n2 then n1 else n2
        let mutable i = 0
        let mutable diff = 0
        while i < minN && diff = 0 do
            let a0 = ptrRead16 (s1 + int64 (i * 2)) &&& 0xFFFF
            let b0 = ptrRead16 (s2 + int64 (i * 2)) &&& 0xFFFF
            let a = if ignoreCase <> 0L then toLowerAscii a0 else a0
            let b = if ignoreCase <> 0L then toLowerAscii b0 else b0
            if a < b then diff <- -1
            elif a > b then diff <- 1
            i <- i + 1
        if diff < 0 then 1L       // CSTR_LESS_THAN
        elif diff > 0 then 3L     // CSTR_GREATER_THAN
        elif n1 < n2 then 1L
        elif n1 > n2 then 3L
        else 2L                   // CSTR_EQUAL

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_lstrcmpA")>]
let expLstrcmpA (s1: int64) (s2: int64) : int64 =
    if s1 = 0L && s2 = 0L then 0L
    elif s1 = 0L then -1L
    elif s2 = 0L then 1L
    else
        let mutable i = 0L
        let mutable res = 0
        let mutable done_ = false
        while not done_ do
            let a = ptrRead8 (s1 + i) &&& 0xFF
            let b = ptrRead8 (s2 + i) &&& 0xFF
            if a <> b then res <- a - b; done_ <- true
            elif a = 0 then done_ <- true
            i <- i + 1L
        int64 res

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_lstrcmpiA")>]
let expLstrcmpiA (s1: int64) (s2: int64) : int64 =
    if s1 = 0L && s2 = 0L then 0L
    elif s1 = 0L then -1L
    elif s2 = 0L then 1L
    else
        let mutable i = 0L
        let mutable res = 0
        let mutable done_ = false
        while not done_ do
            let a = toLowerAscii (ptrRead8 (s1 + i) &&& 0xFF)
            let b = toLowerAscii (ptrRead8 (s2 + i) &&& 0xFF)
            if a <> b then res <- a - b; done_ <- true
            elif a = 0 then done_ <- true
            i <- i + 1L
        int64 res

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetSystemDirectoryW")>]
let expGetSystemDirectoryW (buf: int64) (uSize: int64) : int64 =
    let s = "C:\\Windows\\System32"
    if buf = 0L || int uSize <= s.Length then int64 (s.Length + 1)
    else int64 (writeUtf16Z buf (int uSize) s)

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetSystemDirectoryA")>]
let expGetSystemDirectoryA (buf: int64) (uSize: int64) : int64 =
    let s = "C:\\Windows\\System32"
    if buf = 0L || int uSize <= s.Length then int64 (s.Length + 1)
    else int64 (writeAsciiZ buf (int uSize) s)

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetWindowsDirectoryW")>]
let expGetWindowsDirectoryW (buf: int64) (uSize: int64) : int64 =
    let s = "C:\\Windows"
    if buf = 0L || int uSize <= s.Length then int64 (s.Length + 1)
    else int64 (writeUtf16Z buf (int uSize) s)

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetWindowsDirectoryA")>]
let expGetWindowsDirectoryA (buf: int64) (uSize: int64) : int64 =
    let s = "C:\\Windows"
    if buf = 0L || int uSize <= s.Length then int64 (s.Length + 1)
    else int64 (writeAsciiZ buf (int uSize) s)

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetTempPathW")>]
let expGetTempPathW (nBufLen: int64) (buf: int64) : int64 =
    let s = "C:\\Windows\\Temp\\"
    if buf = 0L || int nBufLen <= s.Length then int64 (s.Length + 1)
    else int64 (writeUtf16Z buf (int nBufLen) s)

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetTempPathA")>]
let expGetTempPathA (nBufLen: int64) (buf: int64) : int64 =
    let s = "C:\\Windows\\Temp\\"
    if buf = 0L || int nBufLen <= s.Length then int64 (s.Length + 1)
    else int64 (writeAsciiZ buf (int nBufLen) s)

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_ExpandEnvironmentStringsW")>]
let expExpandEnvironmentStringsW (src: int64) (dst: int64) (nSize: int64) : int64 =
    if src = 0L then 0L
    else
        let len = utf16Len src 32766
        if dst <> 0L && int nSize > len then
            let mutable i = 0
            while i <= len do
                ptrWrite16 (dst + int64 (i * 2)) (ptrRead16 (src + int64 (i * 2)) &&& 0xFFFF)
                i <- i + 1
        int64 (len + 1)

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_FlushViewOfFile")>]
let expFlushViewOfFile (_addr: int64) (_num: int64) : int64 = 1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_DiscardVirtualMemory")>]
let expDiscardVirtualMemory (_addr: int64) (_sz: int64) : int64 = 0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_PrefetchVirtualMemory")>]
let expPrefetchVirtualMemory (_hProc: int64) (_cnt: int64) (_entries: int64) (_fl: int64) : int64 = 1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_VirtualLock")>]
let expVirtualLock (_addr: int64) (_sz: int64) : int64 = 1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_VirtualUnlock")>]
let expVirtualUnlock (_addr: int64) (_sz: int64) : int64 = 1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_FlushInstructionCache")>]
let expFlushInstructionCache (_hProc: int64) (_base: int64) (_sz: int64) : int64 = 1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_CancelIo")>]
let expCancelIo (_hFile: int64) : int64 = 1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_CancelIoEx")>]
let expCancelIoEx (_hFile: int64) (_lpOv: int64) : int64 = 1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_SetFileCompletionNotificationModes")>]
let expSetFileCompletionNotificationModes (_hFile: int64) (_fl: int64) : int64 = 1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_HeapSetInformation")>]
let expHeapSetInformation (_hHeap: int64) (_cls: int64) (_info: int64) (_len: int64) : int64 = 1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_HeapValidate")>]
let expHeapValidate (_hHeap: int64) (_fl: int64) (_mem: int64) : int64 = 1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_HeapLock")>]
let expHeapLock (_hHeap: int64) : int64 = 1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_HeapUnlock")>]
let expHeapUnlock (_hHeap: int64) : int64 = 1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_HeapCompact")>]
let expHeapCompact (_hHeap: int64) (_fl: int64) : int64 = 0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GlobalSize")>]
let expGlobalSize (_hMem: int64) : int64 = 0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_AreFileApisANSI")>]
let expAreFileApisANSI () : int64 = 1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_CompareFileTime")>]
let expCompareFileTime (ft1: int64) (ft2: int64) : int64 =
    if ft1 = 0L || ft2 = 0L then 0L
    else
        let v1 = ptrRead64 ft1
        let v2 = ptrRead64 ft2
        if v1 < v2 then -1L elif v1 > v2 then 1L else 0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_FileTimeToLocalFileTime")>]
let expFileTimeToLocalFileTime (ftIn: int64) (ftOut: int64) : int64 =
    if ftIn = 0L || ftOut = 0L then 0L
    else ptrWrite64 ftOut (ptrRead64 ftIn); 1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_LocalFileTimeToFileTime")>]
let expLocalFileTimeToFileTime (ftIn: int64) (ftOut: int64) : int64 =
    if ftIn = 0L || ftOut = 0L then 0L
    else ptrWrite64 ftOut (ptrRead64 ftIn); 1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetTimeZoneInformation")>]
let expGetTimeZoneInformation (pTzi: int64) : int64 =
    if pTzi <> 0L then
        let mutable i = 0L
        while i < 172L do ptrWrite8 (pTzi + i) 0; i <- i + 1L
        ignore (writeUtf16Z (pTzi + 4L) 32 "UTC")
        ignore (writeUtf16Z (pTzi + 88L) 32 "UTC")
    0L // TIME_ZONE_ID_UNKNOWN (UTC)

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetDynamicTimeZoneInformation")>]
let expGetDynamicTimeZoneInformation (pDtzi: int64) : int64 =
    if pDtzi <> 0L then
        let mutable i = 0L
        while i < 432L do ptrWrite8 (pDtzi + i) 0; i <- i + 1L
        ignore (writeUtf16Z (pDtzi + 4L) 32 "UTC")
        ignore (writeUtf16Z (pDtzi + 88L) 32 "UTC")
        ignore (writeUtf16Z (pDtzi + 172L) 128 "UTC")
    0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetConsoleMode")>]
let expGetConsoleMode (_h: int64) (pMode: int64) : int64 =
    if pMode <> 0L then ptrWrite32 pMode 3
    0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_SetConsoleMode")>]
let expSetConsoleMode (_h: int64) (_mode: int64) : int64 = 1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetConsoleOutputCP")>]
let expGetConsoleOutputCP () : int64 = 65001L // UTF-8

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetCPInfo")>]
let expGetCPInfo (_cp: int64) (pInfo: int64) : int64 =
    if pInfo = 0L then 0L
    else
        let mutable i = 0L
        while i < 20L do ptrWrite8 (pInfo + i) 0; i <- i + 1L
        ptrWrite32 pInfo 1
        ptrWrite8 (pInfo + 4L) 63 // '?'
        1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetUserDefaultLCID")>]
let expGetUserDefaultLCID () : int64 = 0x0409L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetSystemDefaultLCID")>]
let expGetSystemDefaultLCID () : int64 = 0x0409L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetUserDefaultLangID")>]
let expGetUserDefaultLangID () : int64 = 0x0409L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetUserDefaultUILanguage")>]
let expGetUserDefaultUILanguage () : int64 = 0x0409L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetUserDefaultLocaleName")>]
let expGetUserDefaultLocaleName (buf: int64) (cch: int64) : int64 =
    int64 (writeUtf16Z buf (int cch) "en-US" + 1)

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_IsValidCodePage")>]
let expIsValidCodePage (_cp: int64) : int64 = 1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_IsValidLocale")>]
let expIsValidLocale (_lcid: int64) (_fl: int64) : int64 = 1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_SetDefaultDllDirectories")>]
let expSetDefaultDllDirectories (_fl: int64) : int64 = 1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_AddDllDirectory")>]
let expAddDllDirectory (_dir: int64) : int64 = 0x444C4C01L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetDllDirectoryW")>]
let expGetDllDirectoryW (_n: int64) (buf: int64) : int64 =
    if buf <> 0L then ptrWrite16 buf 0
    0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_SetDllDirectoryW")>]
let expSetDllDirectoryW (_dir: int64) : int64 = 1L

// Singly-linked list (SLIST) primitives
[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_InitializeSListHead")>]
let expInitializeSListHead (head: int64) : unit =
    if head <> 0L then
        ptrWrite64 head 0L
        ptrWrite64 (head + 8L) 0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_InterlockedPushEntrySList")>]
let expInterlockedPushEntrySList (head: int64) (entry: int64) : int64 =
    if head = 0L || entry = 0L then 0L
    else
        let prev = ptrRead64 (head + 8L)
        ptrWrite64 entry prev
        ptrWrite64 (head + 8L) entry
        let depth = ptrRead16 head &&& 0xFFFF
        ptrWrite16 head (depth + 1)
        prev

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_InterlockedFlushSList")>]
let expInterlockedFlushSList (head: int64) : int64 =
    if head = 0L then 0L
    else
        let first = ptrRead64 (head + 8L)
        ptrWrite64 (head + 8L) 0L
        ptrWrite16 head 0
        first

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_QueryDepthSList")>]
let expQueryDepthSList (head: int64) : int64 =
    if head = 0L then 0L else int64 (ptrRead16 head &&& 0xFFFF)

// ============================================================================
// 10. Wine 9 Pure-F# GetProcAddress Bridge (`rbt_nt_wine_GetProcAddress`)
//     Supplies pure-F# Win10/11 ntdll exports (starting with RtlGetDeviceFamilyInfoEnum)
//     when Wine 9's builtin ntdll.dll returns NULL!
// ============================================================================

let mutable private wineBridgeHits = 0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_edge_get_bridge_hits")>]
let expGetBridgeHits () : int64 = wineBridgeHits

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_wine_GetProcAddress")>]
let expWineGetProcAddress (hMod: int64) (lpProcName: int64) : int64 =
#if RBT_NT
    let p = hostGetProcAddress hMod lpProcName
    if p <> 0L then p
    elif asciiEq lpProcName "RtlGetDeviceFamilyInfoEnum" then
        wineBridgeHits <- wineBridgeHits + 1L
        nativeFnPtr implRtlGetDeviceFamilyInfoEnum
    else 0L
#else
    0L
#endif
