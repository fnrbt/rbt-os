// dotnet fsi user/win/crypt32/tests/trust.fsx
//
// Exercises NtTrust with real certificates: disjoint grants, bad chains, lifetimes,
// clocks, host names, and callers that change arrays after handing them over.
#load "../../../../../rbt-tls/src/Bytes.fs" "../../../../../rbt-tls/src/Der.fs" "../../../../../rbt-tls/src/Constants.fs" "../../../../../rbt-tls/src/Crypto.fs" "../../../../../rbt-tls/src/X509.fs"
#load "../../../../../rbt-tls/src/Alert.fs" "../../../../../rbt-tls/src/Extensions.fs" "../../../../../rbt-tls/src/Messages.fs" "../../../../../rbt-tls/src/Record.fs" "../../../../../rbt-tls/src/Transcript.fs"
#load "../../../../../rbt-tls/src/KeySchedule.fs" "../../../../../rbt-tls/src/RecordProtection.fs" "../../../../../rbt-tls/src/Tls12KeySchedule.fs" "../../../../../rbt-tls/src/Dtls/Dtls12Messages.fs" "../../../../../rbt-tls/src/Tls12.fs"
#load "../../../../../rbt-tls/src/Negotiation.fs" "../../../../../rbt-tls/src/Connection.fs" "../../../../../rbt-tls/src/Stream.fs" "../../../../../rbt-tls/src/Dtls/DtlsRecord.fs" "../../../../../rbt-tls/src/Dtls/DtlsFlight.fs"
#load "../../../../../rbt-tls/src/Dtls/DtlsFingerprint.fs" "../../../../../rbt-tls/src/Dtls/Dtls12Protection.fs" "../../../../../rbt-tls/src/Dtls/Dtls12.fs" "../../../../../rbt-tls/src/BclCrypto.fs"
#load "../NtTrust.fs"

open System
open System.Net
open System.Security.Cryptography
open System.Security.Cryptography.X509Certificates
open Fsssl

let mutable failures = 0
let mutable checks = 0
let check name ok =
    checks <- checks + 1
    if not ok then
        failures <- failures + 1
        printfn "FAIL: %s" name

let mutable signatures = 0

let verifier: X509.PrimitiveVerifier =
    let verifyEc curve size (point: byte[]) (digest: byte[]) (raw: byte[]) =
        signatures <- signatures + 1
        let q = ECPoint(X = Array.sub point 1 size, Y = Array.sub point (1 + size) size)
        use key = ECDsa.Create(ECParameters(Curve = curve, Q = q))
        key.VerifyHash(digest, raw, DSASignatureFormat.IeeeP1363FixedFieldConcatenation)
    { Hash = fun alg data ->
        match alg with
        | 3 -> (BclCrypto.provider.Hash Constants.SHA256).Hash data
        | 4 -> (BclCrypto.provider.Hash Constants.SHA384).Hash data
        | _ -> SHA512.HashData data
      VerifyP256 = verifyEc ECCurve.NamedCurves.nistP256 32
      VerifyP384 = verifyEc ECCurve.NamedCurves.nistP384 48
      VerifyP521 = verifyEc ECCurve.NamedCurves.nistP521 66
      VerifyRsa = fun pss alg modulus exponent digest signature ->
        signatures <- signatures + 1
        let exponent = BitConverter.GetBytes exponent |> Array.rev |> Array.skipWhile ((=) 0uy)
        use key = RSA.Create(RSAParameters(Modulus = modulus, Exponent = exponent))
        let hash = match alg with 3 -> HashAlgorithmName.SHA256 | 4 -> HashAlgorithmName.SHA384 | _ -> HashAlgorithmName.SHA512
        key.VerifyHash(digest, signature, hash, (if pss then RSASignaturePadding.Pss else RSASignaturePadding.Pkcs1)) }

// Certificates

type Key =
    | Ec of ECDsa
    | Rsa of RSA

type Identity = { Name: string; Key: Key; Der: byte[] }

let newEc () = Ec(ECDsa.Create ECCurve.NamedCurves.nistP256)
let newP384 () = Ec(ECDsa.Create ECCurve.NamedCurves.nistP384)
let newRsa () = Rsa(RSA.Create 2048)

let day (n: float) = DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero).AddDays n
let unix (time: DateTimeOffset) = time.ToUnixTimeSeconds()
let now = unix (day 0.0)

let keyUsage (flags: X509KeyUsageFlags) = X509KeyUsageExtension(flags, true) :> X509Extension
let constraints ca pathLen =
    X509BasicConstraintsExtension(ca, Option.isSome pathLen, Option.defaultValue 0 pathLen, true) :> X509Extension
let caExtensions = [ constraints true None; keyUsage X509KeyUsageFlags.KeyCertSign ]
let eku (oid: string) =
    let oids = OidCollection()
    oids.Add(Oid oid) |> ignore
    X509EnhancedKeyUsageExtension(oids, false) :> X509Extension
let critical = X509Extension(Oid "1.3.6.1.4.1.55555.1", [| 5uy; 0uy |], true)
let san (names: string list) =
    let builder = SubjectAlternativeNameBuilder()
    for name in names do
        match IPAddress.TryParse name with
        | true, address -> builder.AddIpAddress address
        | _ -> builder.AddDnsName name
    builder.Build()
let serverAuth = "1.3.6.1.5.5.7.3.1"
let codeSigning = "1.3.6.1.5.5.7.3.3"
let leafExtensions =
    [ constraints false None; keyUsage X509KeyUsageFlags.DigitalSignature; eku serverAuth
      san [ "www.example.test"; "*.wild.example.test"; "192.0.2.7" ] ]

/// Issue a certificate, self-signed when there is no issuer.
let issue name key (extensions: X509Extension list) first last (issuer: Identity option) =
    let subject = X500DistinguishedName("CN=" + name)
    let request =
        match key with
        | Ec ec -> CertificateRequest(subject, ec, HashAlgorithmName.SHA256)
        | Rsa rsa -> CertificateRequest(subject, rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)
    for extension in extensions do request.CertificateExtensions.Add extension
    let issuerName, issuerKey =
        match issuer with
        | Some issuer -> X500DistinguishedName("CN=" + issuer.Name), issuer.Key
        | None -> subject, key
    let generator =
        match issuerKey with
        | Ec ec -> X509SignatureGenerator.CreateForECDsa ec
        | Rsa rsa -> X509SignatureGenerator.CreateForRSA(rsa, RSASignaturePadding.Pkcs1)
    let serial = RandomNumberGenerator.GetBytes 12
    serial.[0] <- (serial.[0] &&& 0x7Fuy) ||| 1uy
    use cert = request.Create(issuerName, generator, first, last, serial)
    { Name = name; Key = key; Der = cert.Export X509ContentType.Cert }

let newRoot name key = issue name key caExtensions (day -100.0) (day 100.0) None
let newCa name issuer = issue name (newEc ()) caExtensions (day -50.0) (day 50.0) (Some issuer)
let newLeaf extensions issuer = issue "leaf" (newEc ()) extensions (day -10.0) (day 10.0) (Some issuer)

let flip index (bytes: byte[]) =
    let copy = Array.copy bytes
    copy.[index] <- copy.[index] ^^^ 1uy
    copy

let rootA = newRoot "Root A" (newEc ())
let rootB = newRoot "Root B" (newRsa ())
let rootC = newRoot "Root C" (newP384 ())
let caA = newCa "CA A" rootA
let caB = newCa "CA B" rootB
let leafA = newLeaf leafExtensions caA
let leafB = newLeaf leafExtensions caB
let leafC = newLeaf leafExtensions rootC
let chainA = [ leafA.Der; caA.Der ]
let chainB = [ leafB.Der; caB.Der ]
let host = Some "www.example.test"

let tryGrantAt time roots = NtTrust.create verifier (fun () -> time) (Array.ofList roots)
let grantOf roots = (tryGrantAt now roots).Value

// Disjoint grants
let first = grantOf [ rootA.Der; rootC.Der ]
let second = grantOf [ rootB.Der ]
check "first grant accepts its chain" (NtTrust.verify first host chainA)
check "second grant accepts its chain" (NtTrust.verify second host chainB)
check "first grant refuses the other chain" (not (NtTrust.verify first host chainB))
check "second grant refuses the other chain" (not (NtTrust.verify second host chainA))
check "index of the first root" (NtTrust.verifyRoot first host chainA = Some 0)
check "index of a later root" (NtTrust.verifyRoot first host [ leafC.Der ] = Some 1)
check "index follows the grant's order" (NtTrust.verifyRoot (grantOf [ rootC.Der; rootB.Der; rootA.Der ]) host chainA = Some 2)
check "no index for an untrusted chain" (NtTrust.verifyRoot second host chainA = None)
check "root counts" (NtTrust.rootCount first = 2 && NtTrust.rootCount second = 1)
check "roots by index" (NtTrust.root first 0 = Some rootA.Der && NtTrust.root first 1 = Some rootC.Der)
check "no root outside the range"
    ([ -1; 2; Int32.MinValue; Int32.MaxValue ] |> List.forall (fun i -> NtTrust.root first i = None))

// Chains
check "chain that includes its root" (NtTrust.verify first host (chainA @ [ rootA.Der ]))
check "unrelated extra is ignored" (NtTrust.verify first host [ leafA.Der; caB.Der; caA.Der ])
check "malformed extra is refused" (not (NtTrust.verify first host [ leafA.Der; [| 1uy |]; caA.Der ]))
check "including a root does not make it trusted" (not (NtTrust.verify first host (chainB @ [ rootB.Der ])))
check "empty chain" (not (NtTrust.verify first None []))
check "empty certificate" (not (NtTrust.verify first None [ [||] ]))
check "null certificate" (not (NtTrust.verify first None [ null ]))
check "missing intermediate" (not (NtTrust.verify first host [ leafA.Der ]))
check "leaf not first" (not (NtTrust.verify first host [ caA.Der; leafA.Der ]))
check "damaged leaf signature" (not (NtTrust.verify first host [ flip (leafA.Der.Length - 1) leafA.Der; caA.Der ]))
check "damaged intermediate signature" (not (NtTrust.verify first host [ leafA.Der; flip (caA.Der.Length - 1) caA.Der ]))
check "truncated leaf" (not (NtTrust.verify first host [ Array.truncate 100 leafA.Der; caA.Der ]))
check "trailing bytes" (not (NtTrust.verify first host [ Array.append leafA.Der [| 0uy |]; caA.Der ]))
let imposter = newRoot "Root A" (newEc ())
check "imposter with a trusted root's name" (not (NtTrust.verify first host [ (newLeaf leafExtensions imposter).Der; imposter.Der ]))
check "issuer that is not a CA" (not (NtTrust.verify first host [ (newLeaf leafExtensions leafA).Der; leafA.Der; caA.Der ]))
let shortRoot = issue "Short" (newEc ()) [ constraints true (Some 0); keyUsage X509KeyUsageFlags.KeyCertSign ] (day -100.0) (day 100.0) None
let shortCa = newCa "Short CA" shortRoot
check "path length allows a direct leaf" (NtTrust.verify (grantOf [ shortRoot.Der ]) host [ (newLeaf leafExtensions shortRoot).Der ])
check "path length refuses an intermediate" (not (NtTrust.verify (grantOf [ shortRoot.Der ]) host [ (newLeaf leafExtensions shortCa).Der; shortCa.Der ]))
check "unknown critical extension" (not (NtTrust.verify first None [ (newLeaf (critical :: leafExtensions) rootA).Der ]))
check "too many certificates" (not (NtTrust.verify first host (chainA @ List.replicate 15 caA.Der)))
check "most certificates allowed" (NtTrust.verify first host (chainA @ List.replicate 14 caA.Der))

// CAs that share a name and key all issue one another, and none reaches a root.
let mesh =
    let key = newEc ()
    List.init 12 (fun _ -> issue "Mesh" key caExtensions (day -50.0) (day 50.0) None)
let meshChain = (newLeaf leafExtensions mesh.Head).Der :: (mesh |> List.map _.Der)
signatures <- 0
check "looping issuers" (not (NtTrust.verify first host meshChain))
check "looping issuers cost a bounded search" (signatures > 0 && signatures <= 64)

// Roots
let refused name der =
    check (name + " alone") ((tryGrantAt now [ der ]).IsNone)
    check (name + " beside a good root") ((tryGrantAt now [ rootA.Der; der ]).IsNone)
check "no roots" ((tryGrantAt now []).IsNone)
check "null roots" ((NtTrust.create verifier (fun () -> now) null).IsNone)
refused "null root" null
refused "malformed root" [| 0x30uy; 0uy |]
refused "leaf as root" leafA.Der
refused "intermediate as root" caA.Der
refused "damaged root" (flip (rootA.Der.Length - 1) rootA.Der)
refused "root without constraints" (issue "R" (newEc ()) [] (day -1.0) (day 1.0) None).Der
refused "root that cannot sign certificates"
    (issue "R" (newEc ()) [ constraints true None; keyUsage X509KeyUsageFlags.DigitalSignature ] (day -1.0) (day 1.0) None).Der
refused "root with an unknown critical extension" (issue "R" (newEc ()) (critical :: caExtensions) (day -1.0) (day 1.0) None).Der
refused "expired root" (issue "R" (newEc ()) caExtensions (day -2.0) (day -1.0) None).Der
refused "future root" (issue "R" (newEc ()) caExtensions (day 1.0) (day 2.0) None).Der

// Lifetimes and the clock. The clock is read again for every verification.
let mutable time = now
let clocked = (NtTrust.create verifier (fun () -> time) [| rootA.Der |]).Value
let at when' chain =
    time <- when'
    NtTrust.verify clocked host chain
check "leaf's first second" (at (unix (day -10.0)) chainA)
check "before the leaf" (not (at (unix (day -10.0) - 1L) chainA))
check "leaf's last second" (at (unix (day 10.0)) chainA)
check "after the leaf" (not (at (unix (day 10.0) + 1L) chainA))
let longLeaf issuer = (issue "leaf" (newEc ()) leafExtensions (day -200.0) (day 200.0) (Some issuer)).Der
let longLeafA = longLeaf caA
let directLeafA = longLeaf rootA
check "expired intermediate" (at (unix (day 49.0)) [ longLeafA; caA.Der ] && not (at (unix (day 51.0)) [ longLeafA; caA.Der ]))
check "root expires after the grant" (at (unix (day 99.0)) [ directLeafA ] && not (at (unix (day 101.0)) [ directLeafA ]))
check "clock set back before the root" (not (at (unix (day -101.0)) [ directLeafA ]))
check "unset clock" (not (at 0L chainA) && not (at -1L chainA))
check "clock recovers" (at now chainA)
check "no grant from an unset clock" ((tryGrantAt 0L [ rootA.Der ]).IsNone && (tryGrantAt -1L [ rootA.Der ]).IsNone)
check "no grant from a failing clock" ((NtTrust.create verifier (fun () -> failwith "clock") [| rootA.Der |]).IsNone)
let mutable broken = false
let failing = (NtTrust.create verifier (fun () -> if broken then failwith "clock" else now) [| rootA.Der |]).Value
broken <- true
check "clock that fails later" (not (NtTrust.verify failing host chainA))
let mutable badVerifier = false
let throwing =
    let hash alg data = if badVerifier then failwith "hash" else verifier.Hash alg data
    (NtTrust.create { verifier with Hash = hash } (fun () -> now) [| rootA.Der |]).Value
badVerifier <- true
check "verifier that fails" (not (NtTrust.verify throwing host chainA))

// Hosts
let accepts name = NtTrust.verify first (Some name) chainA
for name in [ "www.example.test"; "WWW.Example.TEST"; "www.example.test."; "a.wild.example.test"; "192.0.2.7" ] do
    check ("host " + name) (accepts name)
for name in [ ""; "leaf"; "example.test"; "other.example.test"; "wild.example.test"; "a.b.wild.example.test"
              "*.wild.example.test"; "www.example.test\000.evil.test"; "192.0.2.8"; null ] do
    check (sprintf "refused host %A" name) (not (accepts name))
check "no host" (NtTrust.verify first None chainA)
let signer = [ (newLeaf [ keyUsage X509KeyUsageFlags.DigitalSignature; eku codeSigning; san [ "www.example.test" ] ] rootA).Der ]
check "code signing leaf is not a server" (not (NtTrust.verify first host signer))
check "code signing leaf without a host" (NtTrust.verify first None signer)

// Callers that change arrays they handed over or were given
let mine = Array.copy rootA.Der
let roots = [| mine |]
let kept = (NtTrust.create verifier (fun () -> now) roots).Value
Array.fill mine 0 mine.Length 0uy
roots.[0] <- rootB.Der
check "grant keeps its own roots" (NtTrust.verify kept host chainA && not (NtTrust.verify kept host chainB))
let given = (NtTrust.root kept 0).Value
Array.fill given 0 given.Length 0uy
check "returned root is a copy" (NtTrust.root kept 0 = Some rootA.Der && NtTrust.verify kept host chainA)
// The clock runs before the chain is copied and the verifier after, so the verifier can
// stand in for a caller that overwrites its chain during verification.
let shared = chainA |> List.map Array.copy
let mutable overwrite = false
let racing =
    let hash alg data =
        if overwrite then for der in shared do Array.fill der 0 der.Length 0uy
        verifier.Hash alg data
    (NtTrust.create { verifier with Hash = hash } (fun () -> now) [| rootA.Der |]).Value
overwrite <- true
check "chain overwritten during verification" (NtTrust.verify racing host shared)
check "overwritten chain is refused next time" (not (NtTrust.verify racing host shared))

// Revocation
let revoked = grantOf [ rootA.Der; rootC.Der ]
check "live before revocation" (NtTrust.isLive revoked && NtTrust.verify revoked host chainA)
NtTrust.revoke revoked
NtTrust.revoke revoked
check "revoked grant trusts nothing" (not (NtTrust.verify revoked host chainA) && NtTrust.verifyRoot revoked host [ leafC.Der ] = None)
check "revoked grant has no roots" (not (NtTrust.isLive revoked) && NtTrust.rootCount revoked = 0 && NtTrust.root revoked 0 = None)
check "revocation leaves other grants alone" (NtTrust.isLive first && NtTrust.verify first host chainA)
for roots in [ [| rootA.Der |]; [| rootC.Der; rootA.Der |] ] do
    let target: NtTrust.Grant option ref = ref None
    let revokeTarget () = target.Value |> Option.iter NtTrust.revoke
    let fromClock () =
        NtTrust.create verifier (fun () -> revokeTarget (); now) roots
    let fromVerifier () =
        // Answer truthfully, but revoke first.
        let hash alg data =
            revokeTarget ()
            verifier.Hash alg data
        NtTrust.create { verifier with Hash = hash } (fun () -> now) roots
    for name, make in [ "clock", fromClock; "verifier", fromVerifier ] do
        let fresh () =
            target.Value <- None
            let grant = (make ()).Value
            target.Value <- Some grant
            grant
        check (sprintf "revoked by its %s, %d roots" name roots.Length) (not (NtTrust.verify (fresh ()) host chainA))
        check (sprintf "no index when revoked by its %s, %d roots" name roots.Length) (NtTrust.verifyRoot (fresh ()) host chainA = None)

// Zero-copy read-only Der.Slice views (0 Array.sub copies)
let sliceChainA = chainA |> List.map Der.sliceOf
check "verifySlices accepts read-only chain" (NtTrust.verifySlices first host sliceChainA)
check "verifyRootSlices finds root index 0" (NtTrust.verifyRootSlices first host sliceChainA = Some 0)
check "verifyRootSlices finds root index 1" (NtTrust.verifyRootSlices first host [ Der.sliceOf leafC.Der ] = Some 1)
check "verifySlices refuses untrusted chain" (not (NtTrust.verifySlices first host (chainB |> List.map Der.sliceOf)))
match NtTrust.rootSlice first 0, NtTrust.rootCert first 0 with
| Some s0, Some c0 ->
    check "rootSlice matches rootA length" (s0.Off = 0 && s0.Len = rootA.Der.Length)
    check "rootSlice aliases grant root directly (0 copy)" (Object.ReferenceEquals(s0.Buf, c0.Raw))
    check "rootSlice content equals rootA" (Der.toBytes s0 = rootA.Der)
| _ -> check "rootSlice and rootCert returned Some" false
check "rootSlice out of range" (NtTrust.rootSlice first -1 = None && NtTrust.rootSlice first 2 = None)
let zcOps, arraySubCopies = NtTrust.zeroCopyStats first
check "zero-copy slice ops counted" (zcOps >= 6L)
check "zero Array.sub copies in NtTrust" (arraySubCopies = 0L)

if failures > 0 then
    printfn "%d of %d checks failed" failures checks
    exit 1
printfn "PASS: %d trust checks" checks
