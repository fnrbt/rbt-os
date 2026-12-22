/// SAE (IEEE 802.11-2020 12.4) for ECC group 19 (NIST P-256), AP side:
/// hunting-and-pecking PWE (12.4.4.2.2) and hash-to-element (12.4.4.2.3, SSWU),
/// commit / confirm exchange, PMK and PMKID derivation.
namespace FakeWifi.Air

open System
open System.Numerics
open System.Security.Cryptography

module P256 =
    let private hex (s: string) = BigInteger.Parse("0" + s, Globalization.NumberStyles.HexNumber)
    let p = hex "ffffffff00000001000000000000000000000000ffffffffffffffffffffffff"
    let a = p - BigInteger(3)
    let b = hex "5ac635d8aa3a93e7b3ebbd55769886bc651d06b0cc53b0f63bce3c3e27d2604b"
    let r = hex "ffffffff00000000ffffffffffffffffbce6faada7179e84f3b9cac2fc632551"
    let gx = hex "6b17d1f2e12c4247f8bce6e563a440f277037d812deb33a0f4a13945d898c296"
    let gy = hex "4fe342e2fe1a7f9b8ee7eb4a7c0f9e162bce33576b315ececbb6406837bf51f5"
    let md (x: BigInteger) (m: BigInteger) = let v = BigInteger.Remainder(x, m) in if v.Sign < 0 then v + m else v
    let inv (x: BigInteger) = BigInteger.ModPow(md x p, p - BigInteger(2), p)
    /// big-endian unsigned, fixed length
    let toBytes (x: BigInteger) (len: int) =
        let raw = x.ToByteArray(isUnsigned = true, isBigEndian = true)
        if raw.Length >= len then raw.[raw.Length - len ..]
        else Array.append (Array.zeroCreate (len - raw.Length)) raw
    let ofBytes (b: byte[]) = BigInteger(ReadOnlySpan b, isUnsigned = true, isBigEndian = true)

    type Pt = | Inf | Pt of BigInteger * BigInteger
    let add (p1: Pt) (p2: Pt) =
        match p1, p2 with
        | Inf, q | q, Inf -> q
        | Pt (x1, y1), Pt (x2, y2) ->
            if x1 = x2 && md (y1 + y2) p = BigInteger.Zero then Inf
            else
                let l =
                    if x1 = x2 then md ((BigInteger(3) * x1 * x1 + a) * inv (BigInteger(2) * y1)) p
                    else md ((y2 - y1) * inv (x2 - x1)) p
                let x3 = md (l * l - x1 - x2) p
                let y3 = md (l * (x1 - x3) - y1) p
                Pt (x3, y3)
    let mul (k: BigInteger) (pt: Pt) =
        let mutable res = Inf
        let mutable q = pt
        let mutable n = k
        while n.Sign > 0 do
            if not n.IsEven then res <- add res q
            q <- add q q
            n <- n >>> 1
        res
    let neg (pt: Pt) = match pt with Inf -> Inf | Pt (x, y) -> Pt (x, md (-y) p)
    let onCurve (pt: Pt) =
        match pt with
        | Inf -> false
        | Pt (x, y) -> x < p && y < p && md (y * y - (x * x * x + a * x + b)) p = BigInteger.Zero
    let rhs (x: BigInteger) = md (x * x * x + a * x + b) p
    let isQr (v: BigInteger) = v.IsZero || BigInteger.ModPow(v, (p - BigInteger.One) / BigInteger(2), p) = BigInteger.One
    let sqrt (v: BigInteger) = BigInteger.ModPow(v, (p + BigInteger.One) / BigInteger(4), p)
    let encode (pt: Pt) = match pt with Pt (x, y) -> Array.append (toBytes x 32) (toBytes y 32) | Inf -> Array.zeroCreate 64
    let decode (b: byte[]) = Pt (ofBytes b.[0..31], ofBytes b.[32..63])

module SaeCore =
    open P256
    let private maxMin (a: byte[]) (b: byte[]) =
        if compare (List.ofArray a) (List.ofArray b) >= 0 then Array.append a b else Array.append b a
    /// Hunting-and-pecking PWE for group 19.
    let pweHnP (password: byte[]) (macA: byte[]) (macB: byte[]) : Pt =
        let key = maxMin macA macB
        let pb = toBytes p 32
        let mutable found : Pt option = None
        let mutable counter = 1
        while (found.IsNone || counter <= 40) && counter < 256 do
            let seed = HMACSHA256.HashData(key, Array.append password [| byte counter |])
            let v = ofBytes (Kdf.kdfSha256 seed "SAE Hunting and Pecking" pb 256)
            if found.IsNone && v < p then
                let y2 = rhs v
                if isQr y2 then
                    let y = sqrt y2
                    let odd = seed.[31] &&& 1uy = 1uy
                    let y' = if (not y.IsEven) = odd then y else md (-y) p
                    found <- Some (Pt (v, y'))
            counter <- counter + 1
        found.Value

    /// SSWU (RFC 9380 simplified, as 12.4.4.2.3) for P-256, z = -10.
    let private sswu (u: BigInteger) : Pt =
        let z = md (BigInteger(-10)) p
        let u2 = md (u * u) p
        let t1 = md (z * z * u2 * u2 + z * u2) p
        let x1 =
            if t1.IsZero then md (b * inv (z * a)) p
            else md ((md (-b) p) * inv a * (BigInteger.One + inv t1)) p
        let gx1 = rhs x1
        let x2 = md (z * u2 * x1) p
        let gx2 = rhs x2
        let x, gx = if isQr gx1 then x1, gx1 else x2, gx2
        let y = sqrt gx
        let y' = if y.IsEven = u.IsEven then y else md (-y) p
        Pt (x, y')
    /// Password Element via hash-to-element (PT from SSID/password/identifier, then PWE).
    let pt (ssid: byte[]) (password: byte[]) (identifier: byte[]) : Pt =
        let salt = ssid
        let pwdSeed = HMACSHA256.HashData(salt, Array.append password identifier)   // HKDF-Extract
        let expand (info: string) =
            // HKDF-Expand(pwd-seed, info, len) with len = 48 (p bits + 128 bits)/8
            let infoB = Text.Encoding.ASCII.GetBytes info
            let mutable t = [||]
            let out = Collections.Generic.List<byte>()
            let mutable i = 1
            while out.Count < 48 do
                t <- HMACSHA256.HashData(pwdSeed, Array.concat [ t; infoB; [| byte i |] ])
                out.AddRange t
                i <- i + 1
            out.ToArray().[0..47]
        let u1 = md (ofBytes (expand "SAE Hash to Element u1 P1")) p
        let u2 = md (ofBytes (expand "SAE Hash to Element u2 P2")) p
        add (sswu u1) (sswu u2)
    let pweH2E (ptv: Pt) (macA: byte[]) (macB: byte[]) : Pt =
        let key = maxMin macA macB
        let v = ofBytes (HMACSHA256.HashData(Array.zeroCreate 32, key))
        let val' = md v (r - BigInteger.One) + BigInteger.One
        mul val' ptv

/// One SAE instance (our side of the exchange with one peer).
type SaeInstance(pwe: P256.Pt, h2e: bool) =
    let rnd () =
        let b = Array.zeroCreate<byte> 32
        RandomNumberGenerator.Fill(Span b)
        P256.md (P256.ofBytes b) (P256.r - BigInteger(2)) + BigInteger(2)
    let rand = rnd ()
    let mask = rnd ()
    let scalar = P256.md (rand + mask) P256.r
    let element = P256.neg (P256.mul mask pwe)
    member val Kck : byte[] = null with get, set
    member val Pmk : byte[] = null with get, set
    member val Pmkid : byte[] = null with get, set
    member val PeerScalar = BigInteger.Zero with get, set
    member val PeerElement = P256.Inf with get, set
    member val SendConfirm = 1 with get, set
    member _.H2E = h2e
    member _.Scalar = scalar
    member _.Element = element
    /// group + scalar + element
    member _.CommitBody = Array.concat [ [| 19uy; 0uy |]; P256.toBytes scalar 32; P256.encode element ]
    /// Process the peer's commit (scalar, element bytes); false = reject.
    member this.PeerCommit(ps: byte[], pe: byte[]) =
        let s = P256.ofBytes ps
        let e = P256.decode pe
        if s <= BigInteger.One || s >= P256.r || not (P256.onCurve e) then false
        elif s = scalar && e = element then false               // reflection
        else
            this.PeerScalar <- s
            this.PeerElement <- e
            match P256.mul rand (P256.add (P256.mul s pwe) e) with
            | P256.Inf -> false
            | P256.Pt (kx, _) ->
                let k = P256.toBytes kx 32
                let keyseed = HMACSHA256.HashData(Array.zeroCreate 32, k)
                let sum = P256.toBytes (P256.md (scalar + s) P256.r) 32
                let km = Kdf.kdfSha256 keyseed "SAE KCK and PMK" sum 512
                this.Kck <- km.[0..31]
                this.Pmk <- km.[32..63]
                this.Pmkid <- sum.[0..15]
                true
    member this.Confirm(sc: int, s1: BigInteger, e1: P256.Pt, s2: BigInteger, e2: P256.Pt) =
        let m = Array.concat [ [| byte sc; byte (sc >>> 8) |]; P256.toBytes s1 32; P256.encode e1; P256.toBytes s2 32; P256.encode e2 ]
        HMACSHA256.HashData(this.Kck, m)
    member this.OwnConfirm() = this.Confirm(this.SendConfirm, scalar, element, this.PeerScalar, this.PeerElement)
    member this.CheckPeerConfirm(sc: int, c: byte[]) =
        let exp = this.Confirm(sc, this.PeerScalar, this.PeerElement, scalar, element)
        CryptographicOperations.FixedTimeEquals(ReadOnlySpan exp, ReadOnlySpan c)

module SaeAp =
    /// Anti-clogging token container extension element ID (IEEE 802.11-2020 9.4.2.263).
    [<Literal>]
    let private EidExt = 255
    [<Literal>]
    let private ExtAntiClogToken = 93uy

    let private challengeBody (h2e: bool) (tok: byte[]) =
        if h2e then Array.concat [ [| 19uy; 0uy; byte EidExt; byte (1 + tok.Length); ExtAntiClogToken |]; tok ]
        else Array.append [| 19uy; 0uy |] tok

    let private extractH2eToken (body: byte[]) =
        let mutable off = 98
        let mutable found : byte[] option = None
        let mutable scanning = true
        while scanning && off + 2 <= body.Length do
            let eid = int body.[off]
            let elen = int body.[off + 1]
            if off + 2 + elen > body.Length then
                scanning <- false
            elif eid = EidExt && elen >= 1 && body.[off + 2] = ExtAntiClogToken then
                found <- Some body.[off + 3 .. off + 1 + elen]
                scanning <- false
            else
                off <- off + 2 + elen
        found

    let private tokenMatches (actual: byte[] option) (expected: byte[]) =
        match actual with
        | Some tok when tok.Length = expected.Length ->
            CryptographicOperations.FixedTimeEquals(ReadOnlySpan tok, ReadOnlySpan expected)
        | _ -> false

    /// Install the SAE handler on an AP (Wpa3 / Wpa23).
    let attach (ap: AccessPoint) =
        let ptCache = Collections.Generic.Dictionary<string, P256.Pt>()
        let tokenKey = Array.zeroCreate<byte> 32
        RandomNumberGenerator.Fill(Span tokenKey)
        let expectedToken (mac: byte[]) = HMACSHA256.HashData(tokenKey, mac)
        ap.SaeHandler <- fun ap sta trans f pw ->
            let b = f.Body
            let status = int b.[4] ||| (int b.[5] <<< 8)
            let body = b.[6..]
            match trans with
            | 1 ->
                let h2e = status = 126
                if status <> 0 && status <> 126 then ()
                elif h2e && ap.Spec.SaePwe = 0 || not h2e && ap.Spec.SaePwe = 1 then
                    ap.SendAuth(sta, 3, 1, 77, [||])                 // unsupported finite cyclic group / method
                elif body.Length < 2 || (int body.[0] ||| (int body.[1] <<< 8)) <> 19 then
                    ap.SendAuth(sta, 3, 1, 77, [| 19uy; 0uy |])
                elif body.Length < 2 + 32 + 64 then ap.SendAuth(sta, 3, 1, 1, [||])
                else
                    let commitFields =
                        if not ap.Spec.SaeAntiClog then
                            Some (body.[2..33], body.[34..97])
                        else
                            let expected = expectedToken sta.Mac
                            let tok =
                                if h2e then extractH2eToken body
                                elif body.Length > 98 then Some body.[2 .. body.Length - 97]
                                else None
                            if tokenMatches tok expected then
                                ap.Log($"{Mac.str sta.Mac}: SAE anti-clog token accepted (h2e={h2e})")
                                if h2e then Some (body.[2..33], body.[34..97])
                                else Some (body.[body.Length - 96 .. body.Length - 65], body.[body.Length - 64 .. body.Length - 1])
                            else
                                ap.Log($"{Mac.str sta.Mac}: SAE anti-clog challenge (h2e={h2e})")
                                ap.SendAuth(sta, 3, 1, 76, challengeBody h2e expected)
                                None
                    match commitFields with
                    | None -> ()
                    | Some (peerScalar, peerElement) ->
                        let pwB = Text.Encoding.UTF8.GetBytes(pw: string)
                        let pwe =
                            if h2e then
                                let key = ap.Spec.Ssid + "\u0000" + pw
                                let ptv =
                                    match ptCache.TryGetValue key with
                                    | true, v -> v
                                    | _ -> let v = SaeCore.pt (Text.Encoding.UTF8.GetBytes ap.Spec.Ssid) pwB [||] in ptCache.[key] <- v; v
                                SaeCore.pweH2E ptv ap.Bssid sta.Mac
                            else SaeCore.pweHnP pwB ap.Bssid sta.Mac
                        // the elements of the peer commit start after group; H2E may carry
                        // a rejected-groups / token element after the element
                        let inst = SaeInstance(pwe, h2e)
                        if inst.PeerCommit(peerScalar, peerElement) then
                            sta.Sae <- box inst
                            sta.State <- 1
                            ap.SendAuth(sta, 3, 1, (if h2e then 126 else 0), inst.CommitBody)
                        else ap.SendAuth(sta, 3, 1, 1, [||])
            | 2 ->
                match sta.Sae with
                | :? SaeInstance as inst when body.Length >= 34 ->
                    let sc = int body.[0] ||| (int body.[1] <<< 8)
                    if inst.CheckPeerConfirm(sc, body.[2..33]) then
                        ap.SendAuth(sta, 3, 2, 0, Array.append [| byte inst.SendConfirm; byte (inst.SendConfirm >>> 8) |] (inst.OwnConfirm()))
                        ap.SetPmk(sta, inst.Pmk, inst.Pmkid)
                        sta.State <- 1
                    else ap.SendAuth(sta, 3, 2, 15, [||])        // challenge failure
                | _ -> ap.SendAuth(sta, 3, 2, 1, [||])
            | _ -> ()
