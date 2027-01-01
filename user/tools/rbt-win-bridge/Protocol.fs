module Rbt.WinBridge.Protocol

// ============================================================================
// Pure-F# Transport Framing & Shared Wire Helpers for rbt-win-bridge
// (user/tools/rbt-win-bridge/Protocol.fs).
//
// Shares `RemoteDisplayWire` verbatim with RBT-OS kernel/services — ZERO C,
// ZERO duplicate codecs, identical Noise_IK_25519_ChaChaPoly_BLAKE2s crypto!
// ============================================================================

open System.IO
open RemoteDisplayWire

[<Literal>]
let FRAME_KIND_NOISE_INIT = 1uy

[<Literal>]
let FRAME_KIND_NOISE_RESP = 2uy

[<Literal>]
let FRAME_KIND_RDB_ENVELOPE = 3uy

[<Literal>]
let BRIDGE_CODEC_MASK_H264 = 0x01u

[<Literal>]
let BRIDGE_CODEC_MASK_HEVC = 0x02u

[<Literal>]
let BRIDGE_CODEC_MASK_VP9  = 0x04u

[<Literal>]
let BRIDGE_CODEC_MASK_AV1  = 0x08u

[<Literal>]
let BRIDGE_CODEC_MASK_ALL  = 0x0Fu

/// Encode one length-prefixed wire frame: [kind:u8][len:u32 LE][payload].
let encodeStreamFrame (kind: byte) (payload: byte[]) : byte[] =
    let out = Array.zeroCreate<byte> (5 + payload.Length)
    out.[0] <- kind
    let len = uint32 payload.Length
    out.[1] <- byte (len &&& 0xFFu)
    out.[2] <- byte ((len >>> 8) &&& 0xFFu)
    out.[3] <- byte ((len >>> 16) &&& 0xFFu)
    out.[4] <- byte ((len >>> 24) &&& 0xFFu)
    if payload.Length > 0 then
        System.Buffer.BlockCopy(payload, 0, out, 5, payload.Length)
    out

let private readExact (stream: Stream) (dst: byte[]) (count: int) : bool =
    let mutable off = 0
    let mutable eof = false
    while off < count && not eof do
        let n = stream.Read(dst, off, count - off)
        if n <= 0 then eof <- true
        else off <- off + n
    off = count

/// Write one framed packet to a TCP/pipe stream.
let writeStreamFrame (stream: Stream) (kind: byte) (payload: byte[]) : unit =
    let framed = encodeStreamFrame kind payload
    stream.Write(framed, 0, framed.Length)
    stream.Flush()

/// Read one framed packet from a TCP/pipe stream with strict fail-closed bounds.
let tryReadStreamFrame (stream: Stream) : Result<byte * byte[], string> =
    let hdr = Array.zeroCreate<byte> 5
    if not (readExact stream hdr 5) then
        Result.Error "stream_eof"
    else
        let kind = hdr.[0]
        let len =
            uint32 hdr.[1]
            ||| (uint32 hdr.[2] <<< 8)
            ||| (uint32 hdr.[3] <<< 16)
            ||| (uint32 hdr.[4] <<< 24)
        let maxLen = uint32 (RDB_ENVELOPE_HDR_BYTES + RDB_MAX_FRAME_PAYLOAD + RDB_AEAD_TAG_BYTES)
        if len > maxLen then
            Result.Error "stream_frame_too_large"
        else
            let payload = Array.zeroCreate<byte> (int len)
            if int len > 0 && not (readExact stream payload (int len)) then
                Result.Error "stream_payload_truncated"
            else
                Result.Ok (kind, payload)
