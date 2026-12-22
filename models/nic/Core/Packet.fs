/// Ethernet/IP helpers used by the MAC model: Internet checksum, Ethernet
/// FCS (CRC-32), SCTP CRC-32c, the Microsoft Toeplitz RSS hash and a small
/// header parser (what the I225 parser recognises: optional 802.1Q tag,
/// IPv4 / IPv6 (with the common extension headers), TCP / UDP / SCTP).
module FakeNic.Packet

open System

let inline be16 (b: byte[]) (o: int) = (int b.[o] <<< 8) ||| int b.[o + 1]
let inline be32 (b: byte[]) (o: int) =
    (uint32 b.[o] <<< 24) ||| (uint32 b.[o + 1] <<< 16) ||| (uint32 b.[o + 2] <<< 8) ||| uint32 b.[o + 3]
let inline put16be (b: byte[]) (o: int) (v: int) =
    b.[o] <- byte (v >>> 8)
    b.[o + 1] <- byte v
let inline put32be (b: byte[]) (o: int) (v: uint32) =
    b.[o] <- byte (v >>> 24)
    b.[o + 1] <- byte (v >>> 16)
    b.[o + 2] <- byte (v >>> 8)
    b.[o + 3] <- byte v
let inline le32 (b: byte[]) (o: int) = BitConverter.ToUInt32(b, o)
let inline le64 (b: byte[]) (o: int) = BitConverter.ToUInt64(b, o)
let inline put32le (b: byte[]) (o: int) (v: uint32) = BitConverter.TryWriteBytes(Span<byte>(b, o, 4), v) |> ignore
let inline put16le (b: byte[]) (o: int) (v: uint16) = BitConverter.TryWriteBytes(Span<byte>(b, o, 2), v) |> ignore

// ---------------------------------------------------------------- checksums

/// One's-complement partial sum of b[o .. o+len) as big-endian 16-bit words
/// (odd trailing byte padded with zero).  Not folded.
let sum16 (b: byte[]) (o: int) (len: int) : uint64 =
    let mutable s = 0UL
    let mutable i = o
    let e = o + len
    while i + 1 < e do
        s <- s + uint64 ((int b.[i] <<< 8) ||| int b.[i + 1])
        i <- i + 2
    if i < e then s <- s + uint64 (int b.[i] <<< 8)
    s

let fold (s: uint64) : int =
    let mutable v = s
    while v > 0xFFFFUL do v <- (v &&& 0xFFFFUL) + (v >>> 16)
    int v

/// Internet checksum (inverted, folded) of b[o .. o+len).
let inetChecksum (b: byte[]) (o: int) (len: int) = (~~~(fold (sum16 b o len))) &&& 0xFFFF

let private crcTable =
    Array.init 256 (fun n ->
        let mutable c = uint32 n
        for _ in 0 .. 7 do
            c <- if c &&& 1u <> 0u then 0xEDB88320u ^^^ (c >>> 1) else c >>> 1
        c)

/// Ethernet FCS (IEEE 802.3 CRC-32), as transmitted: little-endian.
let crc32 (b: byte[]) (o: int) (len: int) : uint32 =
    let mutable c = 0xFFFFFFFFu
    for i in o .. o + len - 1 do
        c <- crcTable.[int ((c ^^^ uint32 b.[i]) &&& 0xFFu)] ^^^ (c >>> 8)
    ~~~c

let private crc32cTable =
    Array.init 256 (fun n ->
        let mutable c = uint32 n
        for _ in 0 .. 7 do
            c <- if c &&& 1u <> 0u then 0x82F63B78u ^^^ (c >>> 1) else c >>> 1
        c)

/// CRC-32c (Castagnoli), as SCTP stores it (little-endian in the header).
let crc32c (b: byte[]) (o: int) (len: int) : uint32 =
    let mutable c = 0xFFFFFFFFu
    for i in o .. o + len - 1 do
        c <- crc32cTable.[int ((c ^^^ uint32 b.[i]) &&& 0xFFu)] ^^^ (c >>> 8)
    ~~~c

// ---------------------------------------------------------------- RSS

/// Toeplitz hash of `input` with a 40-byte key (MS RSS spec).
let toeplitz (key: byte[]) (input: byte[]) : uint32 =
    let mutable result = 0u
    // 32-bit window into the key, advanced bit by bit.
    let mutable window = be32 key 0
    let mutable nextKeyBit = 32
    for b in input do
        for bit in 7 .. -1 .. 0 do
            if (int b >>> bit) &&& 1 = 1 then result <- result ^^^ window
            let kb =
                if nextKeyBit < key.Length * 8 then
                    (int key.[nextKeyBit / 8] >>> (7 - nextKeyBit % 8)) &&& 1
                else 0
            window <- (window <<< 1) ||| uint32 kb
            nextKeyBit <- nextKeyBit + 1
    result

// ---------------------------------------------------------------- parsing

type L3 =
    | NoL3 = 0
    | Ipv4 = 1
    | Ipv6 = 2

/// What the receive parser found in a frame (offsets from the frame start).
[<Struct>]
type Parsed =
    { EtherType: int          // after any VLAN tag
      VlanTagged: bool
      L3: L3
      L3Off: int
      L3HdrLen: int           // IPv4 IHL*4; IPv6 40 + extension headers
      Ipv6Ext: bool           // IPv6 with extension headers
      Fragment: bool          // IPv4 MF/offset or IPv6 fragment header
      L4Proto: int            // 6 TCP, 17 UDP, 132 SCTP, else other / -1
      L4Off: int
      Len: int }

let parse (f: byte[]) (len: int) : Parsed =
    let none =
        { EtherType = 0; VlanTagged = false; L3 = L3.NoL3; L3Off = 0; L3HdrLen = 0; Ipv6Ext = false
          Fragment = false; L4Proto = -1; L4Off = 0; Len = len }
    if len < 14 then none
    else
        let mutable et = be16 f 12
        let mutable off = 14
        let mutable tagged = false
        if (et = 0x8100 || et = 0x88A8) && len >= 18 then
            tagged <- true
            et <- be16 f 16
            off <- 18
        let p = { none with EtherType = et; VlanTagged = tagged; L3Off = off }
        if et = 0x0800 && len >= off + 20 && (f.[off] >>> 4) = 4uy then
            let ihl = int (f.[off] &&& 0x0Fuy) * 4
            let frag = (be16 f (off + 6) &&& 0x3FFF) <> 0
            if ihl < 20 || len < off + ihl then { p with L3 = L3.Ipv4; L3HdrLen = max ihl 20 }
            else
                { p with L3 = L3.Ipv4; L3HdrLen = ihl; Fragment = frag
                         L4Proto = (if frag then -1 else int f.[off + 9]); L4Off = off + ihl }
        elif et = 0x86DD && len >= off + 40 && (f.[off] >>> 4) = 6uy then
            let mutable nh = int f.[off + 6]
            let mutable o = off + 40
            let mutable ext = false
            let mutable frag = false
            let mutable go = true
            while go do
                match nh with
                | 0 | 43 | 60 when len >= o + 8 ->        // hop-by-hop, routing, dest opts
                    ext <- true
                    nh <- int f.[o]
                    o <- o + (int f.[o + 1] + 1) * 8
                | 44 when len >= o + 8 ->                  // fragment
                    ext <- true
                    frag <- true
                    nh <- int f.[o]
                    o <- o + 8
                | _ -> go <- false
            { p with L3 = L3.Ipv6; L3HdrLen = o - off; Ipv6Ext = ext; Fragment = frag
                     L4Proto = (if frag then -1 else nh); L4Off = o }
        else p

/// Verify the transport checksum of a parsed TCP/UDP packet.  Returns
/// Some true/false, or None when it cannot be checked.
let verifyL4 (f: byte[]) (p: Parsed) : bool option =
    if p.L3 = L3.NoL3 || p.Fragment then None
    elif p.L4Proto <> 6 && p.L4Proto <> 17 then None
    else
        let l4len =
            if p.L3 = L3.Ipv4 then be16 f (p.L3Off + 2) - p.L3HdrLen
            else be16 f (p.L3Off + 4) - (p.L3HdrLen - 40)
        if l4len <= 0 || p.L4Off + l4len > p.Len then Some false
        elif p.L4Proto = 17 && be16 f (p.L4Off + 6) = 0 && p.L3 = L3.Ipv4 then None   // no UDP checksum
        else
            let pseudo =
                if p.L3 = L3.Ipv4 then sum16 f (p.L3Off + 12) 8
                else sum16 f (p.L3Off + 8) 32
            let s = pseudo + uint64 p.L4Proto + uint64 l4len + sum16 f p.L4Off l4len
            Some(fold s = 0xFFFF)
