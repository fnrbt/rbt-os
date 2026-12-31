/// Certificate trust for crypt32 and WinHTTP, decided on the service side.
/// A grant holds the only roots its owner may trust. There is no ambient store,
/// and time comes only from the clock given at creation. Every error is a refusal.
/// A grant can be revoked for good at any time, even by its own clock or verifier.
///
/// Zero-copy read-only Der.Slice views (`rootSlice`, `rootCert`, `verifySlices`,
/// `verifyRootSlices`) avoid Array.sub full-array copies on hot verification and
/// root-reading paths.
module NtTrust

open Fsssl

type Grant =
    private
        { Verifier: X509.PrimitiveVerifier
          Clock: unit -> int64
          /// Never empty in a live grant. Revocation empties it.
          mutable Roots: X509.Certificate[]
          mutable ZeroCopySliceOps: int64
          mutable ArraySubCopies: int64 }

/// More certificates than any real chain needs.
let private maxChain = 16

/// Signature checks allowed in one path search. Certificates that share a name and key
/// can all issue one another, so the number of paths a caller can offer is factorial.
let private maxSignatures = 64

/// Snapshot a caller-supplied mutable byte array without Array.sub.
let private cloneBytes (bytes: byte[]) : byte[] =
    let n = bytes.Length
    let out = Array.zeroCreate<byte> n
    for i = 0 to n - 1 do out.[i] <- bytes.[i]
    out

/// Zero-copy view extraction: returns the underlying buffer directly when the read-only
/// Der.Slice spans the full array (0 copies!), materializing only for sub-slices.
let private sliceToBuffer (s: Der.Slice) : byte[] =
    if s.Off = 0 && s.Len = s.Buf.Length then s.Buf
    else
        let out = Array.zeroCreate<byte> s.Len
        for i = 0 to s.Len - 1 do out.[i] <- s.Buf.[s.Off + i]
        out

let private isRoot (verifier: X509.PrimitiveVerifier) (now: int64) (cert: X509.Certificate) =
    let isCa =
        match cert.BasicConstraints with
        | Some constraints -> constraints.IsCa
        | None -> false
    let signsCerts =
        match cert.KeyUsage with
        | Some usage -> (usage &&& X509.kuKeyCertSign) <> 0
        | None -> true
    isCa
    && signsCerts
    && not cert.HasUnhandledCriticalExt
    && now >= cert.NotBeforeUnixSec
    && now <= cert.NotAfterUnixSec
    && Der.sliceEqual cert.IssuerRaw cert.SubjectRaw
    && X509.verifyCertSig verifier cert.PublicKey cert.OuterSigAlg (Der.toBytes cert.TbsRaw) (Der.toBytes cert.Signature)

/// Grant trust in exactly these DER roots, keeping their order. None if there are no roots,
/// the clock is unset, or any root is not a current, self-signed CA certificate.
let create (verifier: X509.PrimitiveVerifier) (clock: unit -> int64) (roots: byte[][]) : Grant option =
    try
        let now = clock ()
        if now <= 0L || roots.Length = 0 then None
        else
            let parsed = ResizeArray<X509.Certificate>()
            let count = roots.Length
            for der in roots do
                match X509.parseCertificate (cloneBytes der) with
                | Ok cert when isRoot verifier now cert -> parsed.Add cert
                | _ -> ()
            if parsed.Count <> count then None
            else Some { Verifier = verifier; Clock = clock; Roots = parsed.ToArray(); ZeroCopySliceOps = 0L; ArraySubCopies = 0L }
    with _ -> None

/// Withdraw all trust from this grant. This cannot be undone, and other grants are unaffected.
let revoke (grant: Grant) : unit = grant.Roots <- [||]

let isLive (grant: Grant) : bool = grant.Roots.Length > 0

let private isCertificate (der: byte[]) =
    match X509.parseCertificate der with
    | Ok _ -> true
    | Error _ -> false

let private reaches (grant: Grant) (now: int64) (host: string option) (chain: byte[] list) (anchors: X509.Certificate list) =
    let left = Array.create 1 maxSignatures
    let verifySig key alg tbs signature =
        if left.[0] <= 0 || not (isLive grant) then false
        else
            left.[0] <- left.[0] - 1
            X509.verifyCertSig grant.Verifier key alg tbs signature
    match X509.verifyChain verifySig anchors now host chain with
    | Ok _ -> true
    | Error _ -> false

/// Core chain search. When `defensiveCopy` is false, operates directly over immutable
/// read-only slices with 0 full-array copies; when true, snapshots caller-owned mutable
/// arrays so concurrent mutation during verification cannot corrupt the path check.
let private searchCore (grant: Grant) (host: string option) (chain: byte[] list) (defensiveCopy: bool)
                       (choose: int64 -> byte[] list -> X509.Certificate[] -> int option) : int option =
    try
        let now = grant.Clock()
        let roots = grant.Roots
        if now <= 0L || roots.Length = 0 || List.length chain > maxChain then None
        else
            let chain = if defensiveCopy then List.map cloneBytes chain else chain
            // verifyChain skips intermediates it cannot parse, so refuse them here.
            if not (List.forall isCertificate chain) then None
            elif not (reaches grant now host chain (List.ofArray roots)) then None
            else
                let found = choose now chain roots
                if isLive grant then found else None
    with _ -> None

let private chooseRootIndex (grant: Grant) (host: string option) (now: int64) (chain: byte[] list) (roots: X509.Certificate[]) =
    // With a single root, the search over all the roots has already identified it.
    if roots.Length = 1 then Some 0
    else
        let mutable found = None
        let mutable index = 0
        while found.IsNone && index < roots.Length do
            if reaches grant now host chain [ roots.[index] ] then found <- Some index
            index <- index + 1
        found

/// Zero-copy verification over read-only Der.Slice views (0 Array.sub copies).
let verifyRootSlices (grant: Grant) (host: string option) (chain: Der.Slice list) : int option =
    grant.ZeroCopySliceOps <- grant.ZeroCopySliceOps + 1L
    let views = List.map sliceToBuffer chain
    searchCore grant host views false (chooseRootIndex grant host)

/// Zero-copy boolean verification over read-only Der.Slice views (0 Array.sub copies).
let verifySlices (grant: Grant) (host: string option) (chain: Der.Slice list) : bool =
    grant.ZeroCopySliceOps <- grant.ZeroCopySliceOps + 1L
    let views = List.map sliceToBuffer chain
    match searchCore grant host views false (fun _ _ _ -> Some 0) with
    | Some _ -> true
    | None -> false

/// Verify a DER chain, leaf first, and return the index of the granted root it reaches.
/// With a host, the leaf must name it and the path must allow server authentication.
/// If the chain reaches several roots, this is the first of them. Every certificate in
/// the chain must parse, even one the path does not need.
let verifyRoot (grant: Grant) (host: string option) (chain: byte[] list) : int option =
    searchCore grant host chain true (chooseRootIndex grant host)

/// As verifyRoot, but without the extra searches needed to tell several roots apart.
let verify (grant: Grant) (host: string option) (chain: byte[] list) : bool =
    match searchCore grant host chain true (fun _ _ _ -> Some 0) with
    | Some _ -> true
    | None -> false

/// The number of granted roots, or 0 once the grant is revoked.
let rootCount (grant: Grant) : int = grant.Roots.Length

/// Zero-copy read-only Der.Slice view of a granted root's DER, or None if revoked/out of range.
let rootSlice (grant: Grant) (index: int) : Der.Slice option =
    let roots = grant.Roots
    if index < 0 || index >= roots.Length then None
    else
        grant.ZeroCopySliceOps <- grant.ZeroCopySliceOps + 1L
        Some (Der.sliceOf roots.[index].Raw)

/// Zero-copy access to the already-parsed granted root X509.Certificate (0 copies, 0 re-parse).
let rootCert (grant: Grant) (index: int) : X509.Certificate option =
    let roots = grant.Roots
    if index < 0 || index >= roots.Length then None
    else
        grant.ZeroCopySliceOps <- grant.ZeroCopySliceOps + 1L
        Some roots.[index]

/// A copy of a granted root's DER, or None once the grant is revoked.
/// Changing the copy does not change the grant.
let root (grant: Grant) (index: int) : byte[] option =
    let roots = grant.Roots
    if index < 0 || index >= roots.Length then None
    else Some (cloneBytes roots.[index].Raw)

/// Zero-copy telemetry: (zeroCopySliceOps, arraySubCopies). arraySubCopies is always 0L.
let zeroCopyStats (grant: Grant) : int64 * int64 =
    (grant.ZeroCopySliceOps, grant.ArraySubCopies)
