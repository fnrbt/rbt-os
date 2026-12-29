// dotnet fsi --define:HOST_TEST service.fsx OUT
//
// Runs the test images against the real service: NtResources.dispatch, NtTrustProvider and NtTrust.
// Only the pager's copies are replaced, by the pipe to host.c, and the native signature
// primitives, by .NET's. OUT holds host, consumer.exe, trustguest.exe, trustdeny.exe and
// fixtures.sh's a and b.
#load "../../../../../../rbt-tls/src/Bytes.fs" "../../../../../../rbt-tls/src/Der.fs" "../../../../../../rbt-tls/src/Constants.fs" "../../../../../../rbt-tls/src/Crypto.fs" "../../../../../../rbt-tls/src/X509.fs"
#load "../../../resources/NtResources.fs" "../../NtTrust.fs" "../../NtTrustProvider.fs"

open System
open System.Diagnostics
open System.IO
open System.Security.Cryptography
open System.Security.Cryptography.X509Certificates
open System.Text
open Fsssl
open NtResources
open NtResources.HostPages

let out = fsi.CommandLineArgs.[1]
let file (name: string) = Path.Combine(out, name)

let mutable checks = 0
let check name ok =
    checks <- checks + 1
    if not ok then failwithf "service: %s" name

let verifier: X509.PrimitiveVerifier =
    let verifyEc curve size (point: byte[]) (digest: byte[]) (raw: byte[]) =
        let q = ECPoint(X = Array.sub point 1 size, Y = Array.sub point (1 + size) size)
        use key = ECDsa.Create(ECParameters(Curve = curve, Q = q))
        key.VerifyHash(digest, raw, DSASignatureFormat.IeeeP1363FixedFieldConcatenation)
    { Hash = fun alg data ->
        match alg with
        | 3 -> SHA256.HashData data
        | 4 -> SHA384.HashData data
        | _ -> SHA512.HashData data
      VerifyP256 = verifyEc ECCurve.NamedCurves.nistP256 32
      VerifyP384 = verifyEc ECCurve.NamedCurves.nistP384 48
      VerifyP521 = verifyEc ECCurve.NamedCurves.nistP521 66
      VerifyRsa = fun pss alg modulus exponent digest signature ->
        let exponent = BitConverter.GetBytes exponent |> Array.rev |> Array.skipWhile ((=) 0uy)
        use key = RSA.Create(RSAParameters(Modulus = modulus, Exponent = exponent))
        let hash = match alg with 3 -> HashAlgorithmName.SHA256 | 4 -> HashAlgorithmName.SHA384 | _ -> HashAlgorithmName.SHA512
        key.VerifyHash(digest, signature, hash, (if pss then RSASignaturePadding.Pss else RSASignaturePadding.Pkcs1)) }

// What .NET reads from each certificate, for consumer.c
for path in Seq.append (Directory.GetFiles(file "a", "*.der")) (Directory.GetFiles(file "b", "*.der")) do
    use cert = X509CertificateLoader.LoadCertificateFromFile path
    use info = new BinaryWriter(File.Create(Path.ChangeExtension(path, "info")))
    let blob (bytes: byte[]) =
        info.Write(bytes.Length: int)
        info.Write(bytes: byte[])
    let text (s: string) = blob (Encoding.ASCII.GetBytes s)
    blob (BitConverter.GetBytes(cert.NotBefore.ToFileTimeUtc()))
    blob (BitConverter.GetBytes(cert.NotAfter.ToFileTimeUtc()))
    let serial = Array.rev (cert.SerialNumberBytes.ToArray())
    blob (if serial.Length > 1 && serial.[serial.Length - 1] = 0uy then Array.sub serial 0 (serial.Length - 1) else serial)
    blob cert.IssuerName.RawData
    blob cert.SubjectName.RawData
    text cert.SignatureAlgorithm.Value
    text cert.PublicKey.Oid.Value
    blob cert.PublicKey.EncodedParameters.RawData
    blob cert.PublicKey.EncodedKeyValue.RawData
    for extension in cert.Extensions do
        text extension.Oid.Value
        blob (BitConverter.GetBytes(if extension.Critical then 1 else 0))
        blob extension.RawData

let read name = File.ReadAllBytes(file name)
let clock () = DateTimeOffset.UtcNow.ToUnixTimeSeconds()
let trust roots = (NtTrust.create verifier clock (Array.map read (Array.ofList roots))).Value

let mutable processes = 0
/// A launch with its own resources grant. With no roots, the trust service is not granted at all.
let launch (roots: string list) =
    let provider = if roots.IsEmpty then None else Some(NtTrustProvider.create (trust roots))
    let grant = NtResources.create { Pad = None; Shell = None; Print = None; Trust = provider; Web = None }
    processes <- processes + 1
    let owner = processes
    check "bind" (NtResources.bind grant owner)
    grant, owner

/// One request, as the pager would make it.
let request (grant, owner) service op (buffer: byte[]) =
    let capture page =
        for i = 0 to buffer.Length - 1 do kWr8 page (i * 1<bytes>) (int buffer.[i])
        true
    let mutable reply: byte[] = [||]
    let publish page (size: int64) =
        reply <- Array.init (int size) (fun i -> byte (kRd8 page (i * 1<bytes>)))
        true
    let result = NtResources.dispatch grant owner service op (int64 buffer.Length) capture publish
    result, reply

// --- the protocol, as a hostile client would use it ------------------------------------

let page (words: int list) (data: byte[]) =
    let bytes = Array.zeroCreate<byte> 4096
    words |> List.iteri (fun i word -> BitConverter.GetBytes(word: int).CopyTo(bytes, 4 * i))
    data.CopyTo(bytes, 4 * words.Length)
    bytes
let ask launched op words data = request launched 4L op (page words data)
let denied (result, _) = (result = -1L)
let word (reply: byte[]) index = BitConverter.ToInt32(reply, 4 * index)
let pack ders = ders |> List.collect (fun (der: byte[]) -> [ BitConverter.GetBytes der.Length; der ]) |> Array.concat
let stage launched (data: byte[]) =
    let mutable ok = true
    for offset in 0 .. 4084 .. data.Length - 1 do
        let part = data.[offset .. min data.Length (offset + 4084) - 1]
        ok <- ok && fst (ask launched 3L [ data.Length; offset; part.Length ] part) = 0L
    ok
let verify launched ders (host: string) =
    let data = pack ders
    check "stage" (stage launched data)
    ask launched 4L [ data.Length; List.length ders; host.Length; 0 ] (Encoding.ASCII.GetBytes host)
let verdict (result, reply) = if result < 12L then -1 else word reply 0

let protocol () =
    let a = launch [ "a/root.der"; "a/bigroot.der" ]
    let b = launch [ "b/root.der" ]
    let none = launch []
    let chain family = [ read (family + "/leaf.der"); read (family + "/ca.der") ]
    let host = "www.example.test"

    // Two live grants, disjoint in both directions
    let good = verify a (chain "a") host
    check "own chain" (fst good = 20L && [ for i in 0 .. 4 -> word (snd good) i ] = [ 1; 0; 2; 0; 1 ])
    check "own chain of the other grant" (verdict (verify b (chain "b") host) = 1)
    check "other chain" (verdict (verify a (chain "b") host) = 2 && verdict (verify b (chain "a") host) = 2)
    check "other chain with its root" (verdict (verify a (chain "b" @ [ read "b/root.der" ]) host) = 2)
    check "second root" (word (snd (verify a [ read "a/bigleaf.der"; read "a/bigca.der" ] host)) 1 = 1)
    check "name" (verdict (verify a (chain "a") "other.example.test") = 3)
    check "usage" (verdict (verify a [ read "a/wrongusage.der"; read "a/ca.der" ] host) = 4)
    // The path leaves out what it does not need, wherever that is.
    let padded = verify a [ read "a/leaf.der"; read "b/ca.der"; read "a/root.der"; read "a/ca.der"; read "a/ca.der" ] host
    let path = [ for i in 0 .. word (snd padded) 2 - 1 -> word (snd padded) (3 + i) ]
    check "minimal path" (verdict padded = 1 && (path = [ 0; 3 ] || path = [ 0; 4 ]))

    // Roots
    check "info" (let result, reply = ask a 1L [] [||] in result = 8L && word reply 0 = 1 && word reply 1 = 2)
    check "roots outside the grant"
        ([ 2, 0; -1, 0; Int32.MaxValue, 0; Int32.MinValue, 0; 0, -1; 0, 100000; 0, Int32.MaxValue; 0, (read "a/root.der").Length ]
         |> List.forall (fun (index, offset) -> denied (ask a 2L [ index; offset ] [||])))

    // Requests that are not in the protocol
    check "unknown operations" ([ 0L; 5L; 6L; -1L; Int64.MaxValue ] |> List.forall (fun op -> denied (ask a op [] [||])))
    check "short buffers" ([ 0; 8; 4095 ] |> List.forall (fun size -> denied (request a 4L 1L (Array.zeroCreate size))))
    check "nothing staged" (denied (ask a 4L [ 0; 0; 0; 0 ] [||]))
    let small = pack (chain "a")
    let bad words = denied (ask a 3L words [||])
    check "bad stages"
        (bad [ 0; 0; 1 ] && bad [ 65537; 0; 1 ] && bad [ -1; 0; 1 ] && bad [ 10; 0; 11 ] && bad [ 10; 0; -1 ]
         && bad [ 9000; 0; 4085 ] && bad [ 10; 5; 5 ] && bad [ 10; -5; 5 ] && bad [ 10; 0; 0 ])
    check "gap" (fst (ask a 3L [ 5000; 0; 4000 ] [||]) = 0L && bad [ 5000; 4001; 999 ] && bad [ 5000; 4000; 1000 ])
    check "incomplete" (fst (ask a 3L [ 5000; 0; 4000 ] [||]) = 0L && denied (ask a 4L [ 5000; 2; 0; 0 ] [||]))
    for words in [ [ small.Length + 1; 2; 0; 0 ]; [ small.Length; 1; 0; 0 ]; [ small.Length; 3; 0; 0 ]; [ small.Length; -1; 0; 0 ]
                   [ small.Length; 2; 254; 0 ]; [ small.Length; 2; -1; 0 ]; [ small.Length; 2; 1; 0 ]; [ small.Length; 2; 0; 2 ] ] do
        check "restage" (stage a small)
        check (sprintf "bad verify %A" words) (denied (ask a 4L words [||]))
        check "consumed by a refusal" (denied (ask a 4L [ small.Length; 2; 0; 0 ] [||]))
    for length in [ 0; -1; small.Length; Int32.MaxValue ] do
        let broken = Array.copy small
        BitConverter.GetBytes(length).CopyTo(broken, 0)
        check "restage" (stage a broken)
        check "bad length" (denied (ask a 4L [ broken.Length; 2; 0; 0 ] [||]))
    check "17 certificates" (denied (verify a (List.replicate 17 (read "a/leaf.der")) host))
    check "consumed" (verdict (verify a (chain "a") host) = 1 && denied (ask a 4L [ small.Length; 2; 0; 0 ] [||]))
    check "not granted" (denied (ask none 1L [] [||]) && denied (ask none 2L [ 0; 0 ] [||]) && denied (ask none 3L [ 1; 0; 1 ] [||]))

    // Close ends this grant and no other. It may repeat.
    let owned = trust [ "a/root.der" ]
    let provider = NtTrustProvider.create owned
    provider.Close ()
    provider.Close ()
    check "close revokes" (not (NtTrust.isLive owned))
    NtResources.revoke (fst a)
    check "revoked" (denied (ask a 1L [] [||]) && denied (ask a 2L [ 0; 0 ] [||]))
    check "other grant unaffected" (verdict (verify b (chain "b") host) = 1)
    NtResources.revoke (fst b)
    NtResources.revoke (fst none)
    check "no pages left" (frames.Count = 0)
    printfn "PASS: provider protocol (%d checks)" checks

// --- programs ----------------------------------------------------------------------------

let run name image roots mode own other (accepted: bool) =
    let launched = launch roots
    let start = ProcessStartInfo(file "host", RedirectStandardInput = true, RedirectStandardOutput = true)
    for argument in [ file image; mode; file own; file other ] do start.ArgumentList.Add argument
    use child = Process.Start start
    use killer = new Threading.Timer((fun _ -> child.Kill()), null, 60000, -1)
    let input = child.StandardOutput.BaseStream
    let output = child.StandardInput.BaseStream
    let header = Array.zeroCreate<byte> 24
    let mutable calls = 0
    while input.ReadAtLeast(Span header, 24, false) = 24 do
        let buffer = Array.zeroCreate<byte> (int (BitConverter.ToInt64(header, 16)))
        input.ReadExactly(buffer, 0, buffer.Length)
        let service = BitConverter.ToInt64(header, 0)
        let result, reply =
            if service = -1L then // hostRevoke
                NtResources.revoke (fst launched)
                0L, [||]
            else
                calls <- calls + 1
                request launched service (BitConverter.ToInt64(header, 8)) buffer
        output.Write(BitConverter.GetBytes result, 0, 8)
        output.Write(reply, 0, reply.Length)
        output.Flush()
    child.WaitForExit()
    NtResources.revoke (fst launched)
    if (child.ExitCode = 0) <> accepted || child.ExitCode > 1 then
        failwithf "%s: exit status %d (137 is the timeout, 139 a memory fault)" name child.ExitCode
    printfn "PASS: %s (%d service calls)" name calls

protocol ()
run "consumer, roots of a" "consumer.exe" [ "a/root.der"; "a/bigroot.der" ] "trust" "a" "b" true
run "consumer, roots of b" "consumer.exe" [ "b/root.der"; "b/bigroot.der" ] "trust" "b" "a" true
run "consumer, no trust service" "consumer.exe" [] "deny" "a" "b" true
run "guest, its root" "trustguest.exe" [ "a/root.der" ] "guest" "a" "b" true
run "guest, no trust service" "trustdeny.exe" [] "guest" "a" "b" true
// The guests must notice a wrong setup.
eprintfn "The next three lines are expected:"
run "guest refuses another root" "trustguest.exe" [ "b/root.der" ] "guest" "a" "b" false
run "guest refuses a missing grant" "trustguest.exe" [] "guest" "a" "b" false
run "deny guest refuses a grant" "trustdeny.exe" [ "a/root.der" ] "guest" "a" "b" false
