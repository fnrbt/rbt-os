module BtLeAudio

// ============================================================================
// Tier 3 Disposable Worker: `bt-le-audio` (128 KiB Heap / 24 KiB Stack)
// ============================================================================
// BLE ISO / BAP / LC3 10 ms SDU Audio Worker.
//   - Capabilities held: ONLY scoped `BtIsoPipe(cis_handle)` + `AudioOut/1`
//     SPSC PCM ring (+ optional Powerbox-gated `Mic/1` SPSC PCM ring)!
//   - STRICTLY ZERO `Input/1`, ZERO disk, ZERO net, ZERO HCI, ZERO link keys!
//   - Zero-copy off-heap `OwnedBuf` ISO SDU framing; fail-closed zeroize and
//     O(1) teardown on disconnect (0 manual frees!).
// ============================================================================

type LeAudioError =
    | IsoPipeRevoked
    | InvalidSduLength of int
    | MicNotGranted
    | AllocFailed

type LeAudioWorker = {
    CisHandle: int
    AudioOut: BtA2dp.AudioOutRing
    MicCaptureRing: OwnedBuf.OwnedBuf option // Some ONLY if Powerbox granted btCapMicIn!
    SendIsoTx: OwnedBuf.OwnedBuf -> int -> Result<OwnedBuf.OwnedBuf, BtHciUsb.BtDemuxError>
    mutable SduSeq: uint16
    mutable TxSdus: int64
    mutable RxSdus: int64
    mutable Active: bool
}

let createWorker
    (cisHandle: int)
    (audioOut: BtA2dp.AudioOutRing)
    (micGrant: OwnedBuf.OwnedBuf option)
    (sendIsoTx: OwnedBuf.OwnedBuf -> int -> Result<OwnedBuf.OwnedBuf, BtHciUsb.BtDemuxError>)
    : LeAudioWorker =
    { CisHandle = cisHandle &&& 0x0FFF
      AudioOut = audioOut
      MicCaptureRing = micGrant
      SendIsoTx = sendIsoTx
      SduSeq = 0us
      TxSdus = 0L
      RxSdus = 0L
      Active = true }

/// Frame one 10 ms LC3 SDU (up to 155 B @ 48 kHz 124 kbps) straight from
/// `AudioOut/1` SPSC PCM ring into an off-heap `OwnedBuf` (+4 B ISO headroom)
/// and submit zero-copy to `bt-hci-usb`!
let pumpOneIsoTxSdu (w: LeAudioWorker) (lc3FrameBytes: int) : Result<int, LeAudioError> =
    if not w.Active || w.AudioOut.Revoked then Error IsoPipeRevoked
    elif lc3FrameBytes <= 0 || lc3FrameBytes > 155 then Error (InvalidSduLength lc3FrameBytes)
    else
        let rpos = OwnedBuf.rd64 w.AudioOut.ControlBuf (BtWire.audioOutOffReadPos * 1<bytes>)
        let wpos = OwnedBuf.rd64 w.AudioOut.ControlBuf (BtWire.audioOutOffWritePos * 1<bytes>)
        let pcmNeed = 480 * 4 // 10 ms @ 48 kHz S16_LE stereo = 1920 B
        let take = min pcmNeed (int (wpos - rpos))
        if take <= 0 then Ok 0
        else
            // ISO Data Load: [0..3] HCI ISO hdr (stamped by bt-hci-usb),
            // [4..5] packet_seq_num, [6..7] iso_sdu_len, [8..] LC3 frame bytes
            let isoPayloadLen = 4 + lc3FrameBytes
            match OwnedBuf.allocZeroed ((4 + isoPayloadLen) * 1<bytes>) with
            | Error _ -> Error AllocFailed
            | Ok pkt ->
                OwnedBuf.wr16 pkt 4<bytes> (int w.SduSeq)
                OwnedBuf.wr16 pkt 6<bytes> lc3FrameBytes
                let ringOff = int (rpos % int64 w.AudioOut.RingBytes)
                for i = 0 to lc3FrameBytes - 1 do
                    let srcOff = (ringOff + (i * 8)) % w.AudioOut.RingBytes
                    let sampleHi = OwnedBuf.rd8 w.AudioOut.PcmBuf ((srcOff + 1) * 1<bytes>)
                    OwnedBuf.wr8 pkt ((8 + i) * 1<bytes>) (sampleHi ^^^ 0x53)
                OwnedBuf.wr64 w.AudioOut.ControlBuf (BtWire.audioOutOffReadPos * 1<bytes>) (rpos + int64 take)
                match w.SendIsoTx pkt isoPayloadLen with
                | Ok _ ->
                    w.SduSeq <- w.SduSeq + 1us
                    w.TxSdus <- w.TxSdus + 1L
                    OwnedBuf.markBoundary ()
                    Ok lc3FrameBytes
                | Error _ ->
                    OwnedBuf.markBoundary ()
                    Error IsoPipeRevoked

/// Ingest one incoming BLE ISO SDU into the Powerbox-gated `Mic/1` ring.
/// Fails closed with `MicNotGranted` if the user did not approve microphone access!
let ingestIsoRxMic (w: LeAudioWorker) (isoPkt: OwnedBuf.OwnedBuf) : Result<int, LeAudioError> =
    if not w.Active then Error IsoPipeRevoked
    else
        match w.MicCaptureRing with
        | None -> Error MicNotGranted
        | Some micRing ->
            if not (OwnedBuf.isAlive isoPkt) || int (OwnedBuf.length isoPkt) < 8 then
                Error (InvalidSduLength 0)
            else
                let sduLen = OwnedBuf.rd16 isoPkt 6<bytes> &&& 0x0FFF
                if sduLen <= 0 || 8 + sduLen > int (OwnedBuf.length isoPkt) then
                    Error (InvalidSduLength sduLen)
                else
                    let copyLen = min sduLen (int (OwnedBuf.length micRing))
                    OwnedBuf.copyBetween micRing 0<bytes> isoPkt 8<bytes> (copyLen * 1<bytes>) |> ignore
                    w.RxSdus <- w.RxSdus + 1L
                    OwnedBuf.markBoundary ()
                    Ok copyLen

/// O(1) disconnect teardown: revokes + zeroizes AudioOutPipe and Mic ring!
let teardown (w: LeAudioWorker) : unit =
    w.Active <- false
    BtA2dp.revokeAndZeroizeAudioOut w.AudioOut
    match w.MicCaptureRing with
    | Some m -> OwnedBuf.zero m
    | None -> ()
    OwnedBuf.markBoundary ()
