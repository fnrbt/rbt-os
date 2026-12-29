/// IEEE 802.11 frame building / parsing helpers (no FCS anywhere).
namespace FakeWifi.Air

open System
open System.Collections.Generic

module Mac =
    let broadcast = Array.create 6 0xFFuy
    let isGroup (a: byte[]) = a.[0] &&& 1uy = 1uy
    let str (a: byte[]) = String.Join(":", a |> Array.map (fun b -> b.ToString("x2")))
    let parse (s: string) = s.Split(':') |> Array.map (fun h -> Convert.ToByte(h, 16))
    let eq (a: byte[]) (b: byte[]) = a.Length = b.Length && Array.forall2 (=) a b

module Fc =
    // type/subtype as the first FC byte (protocol version 0)
    let ASSOC_REQ = 0x00uy
    let ASSOC_RESP = 0x10uy
    let REASSOC_REQ = 0x20uy
    let REASSOC_RESP = 0x30uy
    let PROBE_REQ = 0x40uy
    let PROBE_RESP = 0x50uy
    let BEACON = 0x80uy
    let DISASSOC = 0xA0uy
    let AUTH = 0xB0uy
    let DEAUTH = 0xC0uy
    let ACTION = 0xD0uy
    let ACTION_NOACK = 0xE0uy
    let BAR = 0x84uy
    let BA = 0x94uy
    let PSPOLL = 0xA4uy
    let ACK = 0xD4uy
    let DATA = 0x08uy
    let NULLFUNC = 0x48uy
    let QOS_DATA = 0x88uy
    let QOS_NULL = 0xC8uy
    // FC byte 1 flags
    let TO_DS = 0x01uy
    let FROM_DS = 0x02uy
    let MORE_FRAG = 0x04uy
    let RETRY = 0x08uy
    let PWR_MGT = 0x10uy
    let MORE_DATA = 0x20uy
    let PROTECTED = 0x40uy
    let ORDER = 0x80uy

/// Information elements.
module Ie =
    let SSID = 0
    let SUPP_RATES = 1
    let DS_PARAMS = 3
    let TIM = 5
    let COUNTRY = 7
    let ERP = 42
    let HT_CAP = 45
    let RSN = 48
    let EXT_RATES = 50
    let MDE = 54
    let HT_OPER = 61
    let RM_ENABLED = 70
    let EXT_CAP = 127
    let VHT_CAP = 191
    let VHT_OPER = 192
    let VENDOR = 221
    let EXT = 255
    // element ID extension numbers
    let X_HE_CAP = 35
    let X_HE_OPER = 36
    let X_RSNX = -1        // RSNXE is a normal element (244)
    let RSNX = 244

    let make (id: int) (data: byte[]) = Array.concat [ [| byte id; byte data.Length |]; data ]
    let makeExt (ext: int) (data: byte[]) = Array.concat [ [| 255uy; byte (data.Length + 1); byte ext |]; data ]
    /// Parse a run of elements: (id, extId or -1, data).
    let parse (b: byte[]) (off: int) : (int * int * byte[]) list =
        let res = List<int * int * byte[]>()
        let mutable o = off
        while o + 2 <= b.Length do
            let id = int b.[o]
            let len = int b.[o + 1]
            if o + 2 + len <= b.Length then
                let d = b.[o + 2 .. o + 1 + len]
                if id = 255 && len >= 1 then res.Add((id, int d.[0], d.[1..])) else res.Add((id, -1, d))
            o <- o + 2 + len
        List.ofSeq res
    let find (id: int) (ies: (int * int * byte[]) list) =
        ies |> List.tryPick (fun (i, x, d) -> if i = id && x = -1 then Some d else None)
    let findExt (ext: int) (ies: (int * int * byte[]) list) =
        ies |> List.tryPick (fun (i, x, d) -> if i = 255 && x = ext then Some d else None)

    /// Highest usable downlink MCS for a 20 MHz, single-stream HE SU PPDU.
    /// A truncated optional map or PPE table invalidates the whole element.
    let heSuMcs (ies: (int * int * byte[]) list) =
        match findExt X_HE_CAP ies with
        | Some cap when cap.Length >= 21 ->
            let maps = 1 + System.Numerics.BitOperations.PopCount(uint32 cap.[6] &&& 0x18u)
            let fixedLen = 17 + 4 * maps
            let valid =
                if fixedLen > cap.Length then false
                elif cap.[12] &&& 128uy = 0uy then true
                elif fixedLen = cap.Length then false
                else
                    let ppe = int cap.[fixedLen]
                    let ru = System.Numerics.BitOperations.PopCount(uint32 ppe &&& 0x78u)
                    let bits = 7 + 6 * ru * (1 + (ppe &&& 7))
                    cap.Length >= fixedLen + (bits + 7) / 8
            if not valid || cap.[19] &&& 3uy = 3uy then -1
            else
                match cap.[17] &&& 3uy with
                | 0uy -> 7
                | 1uy -> 9
                | 2uy -> if cap.[7] &&& 0x20uy <> 0uy then 11 else 9
                | _ -> -1
        | _ -> -1

/// Cipher and AKM suite selectors (00-0F-AC:n).
module Suite =
    let oui (n: int) = [| 0x00uy; 0x0Fuy; 0xACuy; byte n |]
    let CCMP = 4
    let GCMP256 = 9
    let CCMP256 = 10
    let GCMP = 8
    let BIP_CMAC = 6
    let BIP_GMAC256 = 12
    let AKM_PSK = 2
    let AKM_PSK256 = 6
    let AKM_SAE = 8
    let AKM_FT_SAE = 9
    /// RSNE body: version 1, group, pairwise list, AKM list, capabilities, [PMKID count 0, group mgmt].
    let rsne (group: int) (pairwise: int list) (akms: int list) (caps: int) (groupMgmt: int option) : byte[] =
        let w = List<byte>()
        w.AddRange [| 1uy; 0uy |]
        w.AddRange(oui group)
        w.AddRange [| byte pairwise.Length; 0uy |]
        for p in pairwise do w.AddRange(oui p)
        w.AddRange [| byte akms.Length; 0uy |]
        for a in akms do w.AddRange(oui a)
        w.AddRange [| byte caps; byte (caps >>> 8) |]
        match groupMgmt with
        | Some g -> w.AddRange [| 0uy; 0uy |]; w.AddRange(oui g)
        | None -> ()
        w.ToArray()
    type Rsn = { Group: int; Pairwise: int list; Akms: int list; Caps: int; Pmkids: byte[] list; GroupMgmt: int option }
    let parseRsne (d: byte[]) : Rsn option =
        try
            let sel o = if d.[o] = 0uy && d.[o + 1] = 0x0Fuy && d.[o + 2] = 0xACuy then int d.[o + 3] else 0x100 ||| int d.[o + 3]
            let mutable o = 2
            let group = if d.Length >= o + 4 then (let s = sel o in o <- o + 4; s) else CCMP
            let readList () =
                if d.Length >= o + 2 then
                    let n = int d.[o] ||| (int d.[o + 1] <<< 8)
                    o <- o + 2
                    [ for i in 0 .. n - 1 -> sel (o + 4 * i) ] |> fun l -> o <- o + 4 * n; l
                else []
            let pw = readList ()
            let akm = readList ()
            let caps = if d.Length >= o + 2 then (let c = int d.[o] ||| (int d.[o + 1] <<< 8) in o <- o + 2; c) else 0
            let pmkids =
                if d.Length >= o + 2 then
                    let n = int d.[o] ||| (int d.[o + 1] <<< 8)
                    o <- o + 2
                    [ for i in 0 .. n - 1 -> d.[o + 16 * i .. o + 16 * i + 15] ] |> fun l -> o <- o + 16 * n; l
                else []
            let gm = if d.Length >= o + 4 then Some (sel o) else None
            Some { Group = group; Pairwise = pw; Akms = akm; Caps = caps; Pmkids = pmkids; GroupMgmt = gm }
        with _ -> None

/// Generic MPDU view.
type Frame(b: byte[]) =
    member _.Bytes = b
    member _.Fc0 = b.[0]
    member _.Fc1 = b.[1]
    member _.Type = (int b.[0] >>> 2) &&& 3
    member _.Subtype = (int b.[0] >>> 4) &&& 0xF
    member _.TypeSub = b.[0] &&& 0xFCuy
    member _.IsMgmt = (int b.[0] >>> 2) &&& 3 = 0
    member _.IsData = (int b.[0] >>> 2) &&& 3 = 2
    member _.IsQos = (int b.[0] >>> 2) &&& 3 = 2 && b.[0] &&& 0x80uy <> 0uy
    member _.Protected = b.[1] &&& Fc.PROTECTED <> 0uy
    member _.ToDs = b.[1] &&& Fc.TO_DS <> 0uy
    member _.FromDs = b.[1] &&& Fc.FROM_DS <> 0uy
    member _.PwrMgt = b.[1] &&& Fc.PWR_MGT <> 0uy
    member _.Retry = b.[1] &&& Fc.RETRY <> 0uy
    member _.Duration = int b.[2] ||| (int b.[3] <<< 8)
    member _.A1 = b.[4..9]
    member _.A2 = if b.Length >= 16 then b.[10..15] else [||]
    member _.A3 = if b.Length >= 22 then b.[16..21] else [||]
    member _.Seq = if b.Length >= 24 then (int b.[22] ||| (int b.[23] <<< 8)) >>> 4 else 0
    member _.Frag = if b.Length >= 24 then int b.[22] &&& 0xF else 0
    member _.HdrLen = Hdr.length b
    member this.Tid = Hdr.tid b
    member this.Body = b.[this.HdrLen ..]

module Mgmt =
    /// 24-byte management header.
    let header (fc0: byte) (da: byte[]) (sa: byte[]) (bssid: byte[]) (seq: int) =
        let h = Array.zeroCreate<byte> 24
        h.[0] <- fc0
        Array.blit da 0 h 4 6; Array.blit sa 0 h 10 6; Array.blit bssid 0 h 16 6
        h.[22] <- byte (seq <<< 4); h.[23] <- byte (seq >>> 4)
        h
    let frame fc0 da sa bssid seq (body: byte[]) = Array.append (header fc0 da sa bssid seq) body
    let u16 (v: int) = [| byte v; byte (v >>> 8) |]
    /// Authentication body: algorithm, transaction seq, status, elements/fields.
    let auth (alg: int) (trans: int) (status: int) (rest: byte[]) = Array.concat [ u16 alg; u16 trans; u16 status; rest ]
    let reason (r: int) = u16 r

/// 802.3 <-> 802.11 data conversion (RFC 1042 / bridge-tunnel LLC SNAP).
module Data =
    let private rfc1042 = [| 0xAAuy; 0xAAuy; 0x03uy; 0x00uy; 0x00uy; 0x00uy |]
    let private bridgeTunnel = [| 0xAAuy; 0xAAuy; 0x03uy; 0x00uy; 0x00uy; 0xF8uy |]
    /// Ethernet frame (dst, src, ethertype, payload) -> 802.11 MPDU (no protection).
    /// toDs: STA->AP (A1=BSSID A2=SA A3=DA); fromDs: AP->STA (A1=DA A2=BSSID A3=SA).
    /// tid: Some t -> QoS data.
    let to80211 (eth: byte[]) (bssid: byte[]) (toDs: bool) (tid: int option) (seq: int) : byte[] =
        let da = eth.[0..5]
        let sa = eth.[6..11]
        let etype = int eth.[12] <<< 8 ||| int eth.[13]
        let qos = tid.IsSome
        let h = Array.zeroCreate<byte> (if qos then 26 else 24)
        h.[0] <- if qos then Fc.QOS_DATA else Fc.DATA
        h.[1] <- if toDs then Fc.TO_DS else Fc.FROM_DS
        let a1, a2, a3 = if toDs then bssid, sa, da else da, bssid, sa
        Array.blit a1 0 h 4 6; Array.blit a2 0 h 10 6; Array.blit a3 0 h 16 6
        h.[22] <- byte (seq <<< 4); h.[23] <- byte (seq >>> 4)
        if qos then h.[24] <- byte (tid.Value &&& 0xF)
        let snap = if etype = 0x80F3 || etype = 0x8137 then bridgeTunnel else rfc1042
        Array.concat [ h; snap; eth.[12..13]; eth.[14..] ]
    /// Addresses (da, sa) of a data MPDU by DS bits.
    let addrs (f: byte[]) =
        let ds = int f.[1] &&& 3
        let a1, a2, a3 = f.[4..9], f.[10..15], f.[16..21]
        match ds with
        | 1 -> a3, a2                      // to DS: DA=A3 SA=A2
        | 2 -> a1, a3                      // from DS: DA=A1 SA=A3
        | 3 -> a3, f.[24..29]              // WDS: DA=A3 SA=A4
        | _ -> a1, a2
    /// 802.11 data MPDU body (already decrypted, header length hlen) -> Ethernet frame.
    let to8023 (f: byte[]) (hlen: int) (body: byte[]) : byte[] option =
        let da, sa = addrs f
        if body.Length >= 8 && (Mac.eq body.[0..5] rfc1042 || Mac.eq body.[0..5] bridgeTunnel) then
            Some (Array.concat [ da; sa; body.[6..7]; body.[8..] ])
        elif body.Length >= 2 then
            // no SNAP: 802.3 length frame
            let len = body.Length
            Some (Array.concat [ da; sa; [| byte (len >>> 8); byte len |]; body ])
        else None
    /// Split an A-MSDU body into (da, sa, payload-with-LLC) subframes.
    let amsduSplit (body: byte[]) : (byte[] * byte[] * byte[]) list =
        let res = List<_>()
        let mutable o = 0
        while o + 14 <= body.Length do
            let len = (int body.[o + 12] <<< 8) ||| int body.[o + 13]
            if o + 14 + len <= body.Length then
                res.Add((body.[o .. o + 5], body.[o + 6 .. o + 11], body.[o + 14 .. o + 13 + len]))
            o <- o + 14 + len
            o <- (o + 3) &&& ~~~3
        List.ofSeq res
    /// True if the frame is EAPOL (ethertype 0x888E) after LLC/SNAP.
    let isEapol (body: byte[]) = body.Length >= 8 && Mac.eq body.[0..5] rfc1042 && body.[6] = 0x88uy && body.[7] = 0x8Euy
