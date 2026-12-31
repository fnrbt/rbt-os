/// Service 4 of NtResources: one process's certificate trust, for crypt32.dll.
///
/// The grant is fixed by the launcher. A caller can read its roots and ask for a chain to be
/// verified against them; no operation adds, replaces or selects a root. Every decision is
/// NtTrust's.
///
/// Each call passes a whole page. Integers are little-endian and 32 bits.
///   1 Info    -> version, roots
///   2 Root    index, offset -> total, count, bytes
///   3 Stage   total, offset, count, bytes -> nothing. In order; offset 0 starts again.
///   4 Verify  bytes, certificates, host length (0: no host), flags, host
///             -> verdict, root index, path length, path as staged indexes, leaf first
/// Staged data is a sequence of length and DER, the leaf first. Verify consumes it. The path is
/// given for a trusted chain only, and does not include the root.
/// The result is the length of the reply, or -1 for a revoked grant and any malformed request.
module NtTrustProvider

open Fsssl
#if HOST_TEST
open NtResources.HostPages
#endif

let private opInfo = 1L
let private opRoot = 2L
let private opStage = 3L
let private opVerify = 4L

let private version = 1
let private pageLength = 4096
let private maxStaged = 65536
let private maxCerts = 16

// Verdicts. A cleared page is none of them.
let private trusted = 1
let private untrusted = 2
let private wrongName = 3
let private wrongUsage = 4

/// Verify flag: the whole path must allow server authentication, even without a host.
let private flagServerAuth = 1

let private denied = -1L

type private Session =
    { Grant: NtTrust.Grant
      mutable Staged: byte[]
      mutable Filled: int }

/// Any value with the top bit set comes back negative, and is refused as such.
let private get32 (page: KPtr) (at: int) : int =
    kRd8 page (at * 1<bytes>)
    ||| (kRd8 page ((at + 1) * 1<bytes>) <<< 8)
    ||| (kRd8 page ((at + 2) * 1<bytes>) <<< 16)
    ||| (kRd8 page ((at + 3) * 1<bytes>) <<< 24)

let private put32 (page: KPtr) (at: int) (value: int) : unit =
    kWr8 page (at * 1<bytes>) (value &&& 0xFF)
    kWr8 page ((at + 1) * 1<bytes>) ((value >>> 8) &&& 0xFF)
    kWr8 page ((at + 2) * 1<bytes>) ((value >>> 16) &&& 0xFF)
    kWr8 page ((at + 3) * 1<bytes>) ((value >>> 24) &&& 0xFF)

let private clearStage (s: Session) : unit =
    s.Staged <- Array.zeroCreate<byte> 0
    s.Filled <- 0

let private readRoot (s: Session) (page: KPtr) : int64 =
    let index = get32 page 0
    let offset = get32 page 4
    match NtTrust.rootSlice s.Grant index with
    | None -> denied
    | Some der ->
        if offset < 0 || offset >= der.Len then denied
        else
            let count = min (pageLength - 8) (der.Len - offset)
            put32 page 0 der.Len
            put32 page 4 count
            for i = 0 to count - 1 do
                kWr8 page ((8 + i) * 1<bytes>) (int der.Buf.[der.Off + offset + i])
            int64 (8 + count)

let private stage (s: Session) (page: KPtr) : int64 =
    let total = get32 page 0
    let offset = get32 page 4
    let count = get32 page 8
    if offset = 0 then
        clearStage s
        if total > 0 && total <= maxStaged then s.Staged <- Array.zeroCreate<byte> total
    if s.Staged.Length = 0 || total <> s.Staged.Length || offset <> s.Filled
       || count <= 0 || count > pageLength - 12 || count > total - offset then
        clearStage s
        denied
    else
        for i = 0 to count - 1 do
            s.Staged.[offset + i] <- byte (kRd8 page ((12 + i) * 1<bytes>))
        s.Filled <- offset + count
        0L

/// The staged certificates, or none at all unless there are exactly `expected`.
let private split (data: byte[]) (expected: int) : byte[][] =
    let certs = ResizeArray<byte[]>()
    let mutable at = 0
    let mutable ok = expected > 0 && expected <= maxCerts
    while ok && at < data.Length do
        if data.Length - at < 4 || certs.Count = expected then ok <- false
        else
            let length =
                int data.[at] ||| (int data.[at + 1] <<< 8) ||| (int data.[at + 2] <<< 16) ||| (int data.[at + 3] <<< 24)
            if length <= 0 || length > data.Length - at - 4 then ok <- false
            else
                let cert = Array.zeroCreate<byte> length
                for i = 0 to length - 1 do cert.[i] <- data.[at + 4 + i]
                certs.Add cert
                at <- at + 4 + length
    if ok && certs.Count = expected then certs.ToArray() else Array.zeroCreate<byte[]> 0

let private readHost (page: KPtr) (length: int) : string =
    let chars = Array.zeroCreate<char> length
    for i = 0 to length - 1 do
        chars.[i] <- char (kRd8 page ((16 + i) * 1<bytes>))
    System.String(chars)

let private isHostText (page: KPtr) (length: int) : bool =
    let mutable ok = true
    for i = 0 to length - 1 do
        let c = kRd8 page ((16 + i) * 1<bytes>)
        if c <= 0x20 || c >= 0x7F then ok <- false
    ok

let private selectSlices (slices: Der.Slice[]) (kept: bool[]) : Der.Slice list =
    let chosen = ResizeArray<Der.Slice>()
    for i = 0 to slices.Length - 1 do
        if kept.[i] then chosen.Add slices.[i]
    List.ofSeq chosen

/// Drop every certificate that reaching this root does not need. What is left is one path.
let private prune (grant: NtTrust.Grant) (host: string option) (slices: Der.Slice[]) (root: int) : bool[] =
    let kept = Array.create slices.Length true
    for step = 1 to slices.Length - 1 do
        let i = slices.Length - step
        kept.[i] <- false
        match NtTrust.verifyRootSlices grant host (selectSlices slices kept) with
        | Some index when index = root -> ()
        | _ -> kept.[i] <- true
    kept

/// Put a path in order by its names, leaf first. None unless it uses all of it and ends at the root.
let private order (certs: X509.Certificate[]) (kept: bool[]) (root: X509.Certificate) : int[] option =
    let left = Array.zeroCreate<bool> kept.Length
    for i = 0 to kept.Length - 1 do left.[i] <- kept.[i]
    let path = ResizeArray<int>()
    let mutable current = 0
    while current >= 0 do
        path.Add current
        left.[current] <- false
        let issuer = certs.[current].IssuerRaw
        // Certificates that renew a key under the same name come before the one that leaves it.
        let mutable next = -1
        let mutable renews = false
        for i = 0 to certs.Length - 1 do
            if left.[i] && not renews && Der.sliceEqual certs.[i].SubjectRaw issuer then
                renews <- Der.sliceEqual certs.[i].IssuerRaw issuer
                if renews || next < 0 then next <- i
        if next < 0 && not (Der.sliceEqual issuer root.SubjectRaw) then path.Clear()
        current <- next
    if path.Count = 0 || Array.exists id left then None else Some(path.ToArray())

let private parse (der: byte[]) : X509.Certificate option =
    match X509.parseCertificate der with
    | Ok cert -> Some cert
    | Error _ -> None

let private allowsServerAuth (cert: X509.Certificate) : bool =
    List.isEmpty cert.ExtKeyUsage || List.contains X509.oidServerAuth cert.ExtKeyUsage

/// Explain a refusal. This never accepts anything.
let private refusal (grant: NtTrust.Grant) (host: string option) (ders: byte[][]) (slices: Der.Slice[]) : int =
    match host with
    | None -> untrusted
    | Some name ->
        if not (NtTrust.verifySlices grant None (List.ofArray slices)) then untrusted
        else
            match parse ders.[0] with
            | None -> untrusted
            | Some leaf -> if X509.matchesHost name leaf then wrongUsage else wrongName

let private answer (page: KPtr) (verdict: int) (root: int) (path: int[]) : int64 =
    put32 page 0 verdict
    put32 page 4 root
    put32 page 8 path.Length
    for i = 0 to path.Length - 1 do
        put32 page (12 + 4 * i) path.[i]
    int64 (12 + 4 * path.Length)

let private refuse (page: KPtr) (verdict: int) : int64 = answer page verdict 0 (Array.zeroCreate<int> 0)

let private judge (s: Session) (page: KPtr) (host: string option) (flags: int) (ders: byte[][]) : int64 =
    let slices = Array.init ders.Length (fun i -> Der.sliceOf ders.[i])
    match NtTrust.verifyRootSlices s.Grant host (List.ofArray slices) with
    | None -> refuse page (refusal s.Grant host ders slices)
    | Some index ->
        let certs = Array.choose parse ders
        match NtTrust.rootCert s.Grant index with
        | None -> denied
        | Some root ->
            if certs.Length = ders.Length then
                match order certs (prune s.Grant host slices index) root with
                | None -> refuse page untrusted
                | Some path ->
                    let usable =
                        flags &&& flagServerAuth = 0
                        || (allowsServerAuth root && Array.forall (fun i -> allowsServerAuth certs.[i]) path)
                    if usable then answer page trusted index path else refuse page wrongUsage
            else refuse page untrusted

let private verify (s: Session) (page: KPtr) : int64 =
    let data = s.Staged
    let complete = data.Length > 0 && s.Filled = data.Length
    clearStage s
    let hostLength = get32 page 8
    let flags = get32 page 12
    if not complete || get32 page 0 <> data.Length || hostLength < 0 || hostLength > 253
       || (flags <> 0 && flags <> flagServerAuth) || not (isHostText page hostLength) then denied
    else
        let certs = split data (get32 page 4)
        if certs.Length = 0 then denied
        else judge s page (if hostLength = 0 then None else Some(readHost page hostLength)) flags certs

let private call (s: Session) (op: int64) (page: KPtr) (length: int64) : int64 =
    if length <> int64 pageLength || not (NtTrust.isLive s.Grant) then denied
    else
        let result =
            try
                if op = opInfo then
                    put32 page 0 version
                    put32 page 4 (NtTrust.rootCount s.Grant)
                    8L
                elif op = opRoot then readRoot s page
                elif op = opStage then stage s page
                elif op = opVerify then verify s page
                else denied
            with _ ->
                clearStage s
                denied
        // The clock and the verifier may revoke the grant during the call.
        if NtTrust.isLive s.Grant then result else denied

/// Serve one grant to one process. Closing the provider revokes the grant.
let create (grant: NtTrust.Grant) : NtResources.Provider =
    let session = { Grant = grant; Staged = Array.zeroCreate<byte> 0; Filled = 0 }
    { Call = (fun op page length -> call session op page length)
      Close = (fun () ->
        NtTrust.revoke session.Grant
        clearStage session) }
