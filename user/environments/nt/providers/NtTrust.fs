/// Certificate trust for crypt32 and WinHTTP, decided on the service side.
/// A grant holds the only roots its owner may trust. There is no ambient store,
/// and time comes only from the clock given at creation. Every error is a refusal.
/// A grant can be revoked for good at any time, even by its own clock or verifier.
module NtTrust

open Fsssl

type Grant =
    private
        { Verifier: X509.PrimitiveVerifier
          Clock: unit -> int64
          /// Never empty in a live grant. Revocation empties it.
          mutable Roots: X509.Certificate[] }

/// More certificates than any real chain needs.
let private maxChain = 16

/// Signature checks allowed in one path search. Certificates that share a name and key
/// can all issue one another, so the number of paths a caller can offer is factorial.
let private maxSignatures = 64

let private copyBytes (bytes: byte[]) : byte[] = Array.sub bytes 0 bytes.Length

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
                match X509.parseCertificate (copyBytes der) with
                | Ok cert when isRoot verifier now cert -> parsed.Add cert
                | _ -> ()
            if parsed.Count <> count then None
            else Some { Verifier = verifier; Clock = clock; Roots = parsed.ToArray() }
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

/// Check a chain against all the roots in one search, then let choose pick the result.
/// choose gets the time, a private copy of the chain, and the roots. The clock, the
/// verifier and choose may each revoke the grant, so nothing is accepted unless it is
/// still live at the end.
let private search (grant: Grant) (host: string option) (chain: byte[] list)
                   (choose: int64 -> byte[] list -> X509.Certificate[] -> int option) : int option =
    try
        let now = grant.Clock()
        let roots = grant.Roots
        if now <= 0L || roots.Length = 0 || List.length chain > maxChain then None
        else
            let chain = List.map copyBytes chain
            // verifyChain skips intermediates it cannot parse, so refuse them here.
            if not (List.forall isCertificate chain) then None
            elif not (reaches grant now host chain (List.ofArray roots)) then None
            else
                let found = choose now chain roots
                if isLive grant then found else None
    with _ -> None

/// Verify a DER chain, leaf first, and return the index of the granted root it reaches.
/// With a host, the leaf must name it and the path must allow server authentication.
/// If the chain reaches several roots, this is the first of them. Every certificate in
/// the chain must parse, even one the path does not need.
let verifyRoot (grant: Grant) (host: string option) (chain: byte[] list) : int option =
    search grant host chain (fun now chain roots ->
        // With a single root, the search over all the roots has already identified it.
        if roots.Length = 1 then Some 0
        else
            let mutable found = None
            let mutable index = 0
            while found.IsNone && index < roots.Length do
                if reaches grant now host chain [ roots.[index] ] then found <- Some index
                index <- index + 1
            found)

/// As verifyRoot, but without the extra searches needed to tell several roots apart.
let verify (grant: Grant) (host: string option) (chain: byte[] list) : bool =
    match search grant host chain (fun _ _ _ -> Some 0) with
    | Some _ -> true
    | None -> false

/// The number of granted roots, or 0 once the grant is revoked.
let rootCount (grant: Grant) : int = grant.Roots.Length

/// A copy of a granted root's DER, or None once the grant is revoked.
/// Changing the copy does not change the grant.
let root (grant: Grant) (index: int) : byte[] option =
    let roots = grant.Roots
    if index < 0 || index >= roots.Length then None
    else Some(copyBytes roots.[index].Raw)
