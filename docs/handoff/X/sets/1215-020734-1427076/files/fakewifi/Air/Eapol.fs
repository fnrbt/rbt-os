/// EAPOL-Key frames (IEEE 802.11-2020 12.7.2) and KDEs.
namespace FakeWifi.Air

open System

module KeyInfo =
    let VER_MASK = 0x0007
    let PAIRWISE = 0x0008
    let INSTALL = 0x0040
    let ACK = 0x0080
    let MIC = 0x0100
    let SECURE = 0x0200
    let ERROR = 0x0400
    let REQUEST = 0x0800
    let ENC_DATA = 0x1000

type EapolKey =
    { Info: int
      KeyLen: int
      Replay: uint64
      Nonce: byte[]
      Iv: byte[]
      Rsc: byte[]
      Mic: byte[]
      Data: byte[] }

module Eapol =
    let ETHERTYPE = 0x888E
    /// Serialise (802.1X v2 header + RSN key descriptor), micLen 16.
    let build (k: EapolKey) : byte[] =
        let body = Array.zeroCreate<byte> (77 + k.Mic.Length + 2 + k.Data.Length)
        body.[0] <- 2uy
        Buffers.Binary.BinaryPrimitives.WriteUInt16BigEndian(Span(body, 1, 2), uint16 k.Info)
        Buffers.Binary.BinaryPrimitives.WriteUInt16BigEndian(Span(body, 3, 2), uint16 k.KeyLen)
        Buffers.Binary.BinaryPrimitives.WriteUInt64BigEndian(Span(body, 5, 8), k.Replay)
        Array.blit k.Nonce 0 body 13 32
        Array.blit k.Iv 0 body 45 16
        Array.blit k.Rsc 0 body 61 8
        // 69..76 reserved
        Array.blit k.Mic 0 body 77 k.Mic.Length
        let o = 77 + k.Mic.Length
        Buffers.Binary.BinaryPrimitives.WriteUInt16BigEndian(Span(body, o, 2), uint16 k.Data.Length)
        Array.blit k.Data 0 body (o + 2) k.Data.Length
        let hdr = [| 2uy; 3uy; byte (body.Length >>> 8); byte body.Length |]
        Array.append hdr body
    let parse (micLen: int) (f: byte[]) : EapolKey option =
        // header(4) + descriptor type .. reserved (77) + MIC + key data length (2)
        if f.Length < 4 + 77 + micLen + 2 || f.[1] <> 3uy || f.[4] <> 2uy then None
        else
            let b = f.[4..]
            let o = 77 + micLen
            let dl = (int b.[o] <<< 8) ||| int b.[o + 1]
            if b.Length < o + 2 + dl then None
            else
                Some { Info = (int b.[1] <<< 8) ||| int b.[2]
                       KeyLen = (int b.[3] <<< 8) ||| int b.[4]
                       Replay = Buffers.Binary.BinaryPrimitives.ReadUInt64BigEndian(ReadOnlySpan(b, 5, 8))
                       Nonce = b.[13..44]; Iv = b.[45..60]; Rsc = b.[61..68]
                       Mic = b.[77 .. 76 + micLen]
                       Data = b.[o + 2 .. o + 1 + dl] }
    /// Frame with the MIC field zeroed (for MIC computation/verification).
    let zeroMic (micLen: int) (frame: byte[]) =
        let z = Array.copy frame
        Array.fill z (4 + 77) micLen 0uy
        z
    let setMic (micLen: int) (frame: byte[]) (mic: byte[]) =
        Array.blit mic 0 frame (4 + 77) micLen
        frame
    /// GTK KDE (00-0F-AC:1).
    let gtkKde (keyId: int) (gtk: byte[]) =
        Array.concat [ [| 0xDDuy; byte (6 + gtk.Length); 0x00uy; 0x0Fuy; 0xACuy; 1uy; byte (keyId &&& 3); 0uy |]; gtk ]
    /// IGTK KDE (00-0F-AC:9): KeyID(2) IPN(6) IGTK.
    let igtkKde (keyId: int) (ipn: uint64) (igtk: byte[]) =
        Array.concat [ [| 0xDDuy; byte (12 + igtk.Length); 0x00uy; 0x0Fuy; 0xACuy; 9uy; byte keyId; byte (keyId >>> 8) |]
                       Array.init 6 (fun i -> byte (ipn >>> (8 * i))); igtk ]
    /// Pad key data for AES key wrap (12.7.2: 0xDD then zeros, to a multiple of 8, min 16).
    let pad (d: byte[]) =
        let n = max 16 ((d.Length + 7) / 8 * 8)
        if n = d.Length then d
        else Array.concat [ d; [| 0xDDuy |]; Array.zeroCreate (n - d.Length - 1) ]
