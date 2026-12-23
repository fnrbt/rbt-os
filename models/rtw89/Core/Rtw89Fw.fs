/// RTL8852AE WCPU firmware download handshake over the CH12 FWCMD BD ring,
/// IEEE CRC32 integrity verification, `R_AX_WCPU_FW_CTRL` status transitions,
/// H2C command parsing, and C2H completion/ACK packet emission onto RPQ.
namespace FakeRtw89

open System
open System.Collections.Generic

/// Standard IEEE 802.3 CRC32 helper used to validate firmware images/sections.
module Rtw89Crc32 =
    let private table =
        let t = Array.zeroCreate<uint32> 256
        for i in 0 .. 255 do
            let mutable c = uint32 i
            for _ in 0 .. 7 do
                c <- if (c &&& 1u) <> 0u then 0xEDB88320u ^^^ (c >>> 1) else c >>> 1
            t.[i] <- c
        t

    let compute (data: byte[]) (offset: int) (length: int) : uint32 =
        let mutable c = 0xFFFFFFFFu
        for i in offset .. offset + length - 1 do
            c <- table.[int ((c ^^^ uint32 data.[i]) &&& 0xFFu)] ^^^ (c >>> 8)
        ~~~c

    let computeAll (data: byte[]) = compute data 0 data.Length

/// Parsed firmware section descriptor (`struct rtw89_fw_hdr_section`, 16 bytes).
type Rtw89FwSection =
    { DlAddr: uint32
      Size: uint32
      SectionType: byte
      Offset: uint32
      Crc32: uint32 }

/// Parsed firmware image header (`struct rtw89_fw_hdr`, 32 bytes).
type Rtw89FwHeader =
    { Magic: uint32
      ChipId: uint16
      Version: uint16
      PayloadSize: uint32
      SectionCount: uint16
      Flags: uint16
      FeatureFlags: uint32
      CutVersion: uint32
      SubVersion: uint32
      PayloadCrc32: uint32
      Sections: Rtw89FwSection[] }

/// Parsed 8-byte H2C command header.
type Rtw89H2cCmd =
    { Category: byte
      Class: byte
      Func: byte
      Seq: byte
      TotalLen: int
      Payload: byte[] }

/// Helpers to construct and parse firmware headers and H2C/C2H packets.
module Rtw89FwFormat =
    /// Builds a valid RTL8852AE firmware image blob (header + section table + payload).
    let buildHeader (chipId: uint16) (cutVersion: uint32) (version: uint16) (sections: (uint32 * byte * byte[])[]) =
        let payloadBuf = List<byte>()
        let secHdrs = List<Rtw89FwSection>()
        for (dlAddr, secType, data) in sections do
            let off = uint32 payloadBuf.Count
            let crc = Rtw89Crc32.computeAll data
            secHdrs.Add({ DlAddr = dlAddr; Size = uint32 data.Length; SectionType = secType; Offset = off; Crc32 = crc })
            payloadBuf.AddRange data

        let payload = payloadBuf.ToArray()
        let payloadCrc = Rtw89Crc32.computeAll payload
        let hdrSize = Rtw89Regs.RTW89_FW_HDR_SIZE + secHdrs.Count * Rtw89Regs.RTW89_FW_SECTION_SIZE
        let hdr = Array.zeroCreate<byte> hdrSize
        Le.put32 hdr 0  Rtw89Regs.RTW89_FW_MAGIC
        Le.put16 hdr 4  (int chipId)
        Le.put16 hdr 6  (int version)
        Le.put32 hdr 8  (uint32 payload.Length)
        Le.put16 hdr 12 secHdrs.Count
        Le.put16 hdr 14 0
        Le.put32 hdr 16 0u // feature flags
        Le.put32 hdr 20 cutVersion
        Le.put32 hdr 24 0u // sub version
        Le.put32 hdr 28 payloadCrc

        for i in 0 .. secHdrs.Count - 1 do
            let s = secHdrs.[i]
            let o = Rtw89Regs.RTW89_FW_HDR_SIZE + i * Rtw89Regs.RTW89_FW_SECTION_SIZE
            Le.put32 hdr (o + 0) s.DlAddr
            Le.put32 hdr (o + 4) ((s.Size &&& 0x00FFFFFFu) ||| (uint32 s.SectionType <<< 24))
            Le.put32 hdr (o + 8) s.Offset
            Le.put32 hdr (o + 12) s.Crc32

        hdr, payload

    let tryParseHeader (buf: byte[]) : Result<Rtw89FwHeader, FwdlStatus * string> =
        if buf.Length < Rtw89Regs.RTW89_FW_HDR_SIZE then
            Error (FwdlStatus.SecurityFail, $"FW header too short: {buf.Length} bytes")
        else
            let magic = Le.u32 buf 0
            if magic <> Rtw89Regs.RTW89_FW_MAGIC then
                Error (FwdlStatus.SecurityFail, $"Invalid FW magic: 0x{magic:x8}")
            else
                let chipId = uint16 (Le.u16 buf 4)
                let version = uint16 (Le.u16 buf 6)
                let payloadSize = Le.u32 buf 8
                let secCount = uint16 (Le.u16 buf 12)
                let flags = uint16 (Le.u16 buf 14)
                let feat = Le.u32 buf 16
                let cv = Le.u32 buf 20
                let subVer = Le.u32 buf 24
                let crc = Le.u32 buf 28
                let needLen = Rtw89Regs.RTW89_FW_HDR_SIZE + int secCount * Rtw89Regs.RTW89_FW_SECTION_SIZE
                if buf.Length < needLen then
                    Error (FwdlStatus.SecurityFail, $"FW header truncated for {secCount} sections: need {needLen}, got {buf.Length}")
                else
                    let secs =
                        [| for i in 0 .. int secCount - 1 do
                            let o = Rtw89Regs.RTW89_FW_HDR_SIZE + i * Rtw89Regs.RTW89_FW_SECTION_SIZE
                            let w1 = Le.u32 buf (o + 4)
                            { DlAddr = Le.u32 buf (o + 0)
                              Size = w1 &&& 0x00FFFFFFu
                              SectionType = byte (w1 >>> 24)
                              Offset = Le.u32 buf (o + 8)
                              Crc32 = Le.u32 buf (o + 12) } |]
                    Ok { Magic = magic
                         ChipId = chipId
                         Version = version
                         PayloadSize = payloadSize
                         SectionCount = secCount
                         Flags = flags
                         FeatureFlags = feat
                         CutVersion = cv
                         SubVersion = subVer
                         PayloadCrc32 = crc
                         Sections = secs }

    /// Encodes an 8-byte H2C command packet with payload.
    let buildH2c (category: byte) (cls: byte) (func: byte) (seq: byte) (payload: byte[]) : byte[] =
        let total = Rtw89Regs.RTW89_H2C_HDR_SIZE + payload.Length
        let buf = Array.zeroCreate<byte> total
        buf.[0] <- cls
        buf.[1] <- func
        buf.[2] <- category
        buf.[3] <- seq
        Le.put16 buf 4 total
        Le.put16 buf 6 0
        if payload.Length > 0 then
            Array.blit payload 0 buf Rtw89Regs.RTW89_H2C_HDR_SIZE payload.Length
        buf

    /// Encodes an 8-byte C2H event/ACK packet with payload.
    let buildC2h (category: byte) (cls: byte) (func: byte) (seq: byte) (payload: byte[]) : byte[] =
        let total = Rtw89Regs.RTW89_C2H_HDR_SIZE + payload.Length
        let buf = Array.zeroCreate<byte> total
        buf.[0] <- cls
        buf.[1] <- func
        buf.[2] <- category
        buf.[3] <- seq
        Le.put16 buf 4 total
        Le.put16 buf 6 0
        if payload.Length > 0 then
            Array.blit payload 0 buf Rtw89Regs.RTW89_C2H_HDR_SIZE payload.Length
        buf

    let tryParseH2c (buf: byte[]) : Rtw89H2cCmd option =
        if buf.Length < Rtw89Regs.RTW89_H2C_HDR_SIZE then None
        else
            let cls = buf.[0]
            let func = buf.[1]
            let cat = buf.[2]
            let seq = buf.[3]
            let declaredLen = Le.u16 buf 4
            if declaredLen < Rtw89Regs.RTW89_H2C_HDR_SIZE || declaredLen > buf.Length then None
            else
                let totalLen = declaredLen
                let payloadLen = totalLen - Rtw89Regs.RTW89_H2C_HDR_SIZE
                let payload = Array.zeroCreate<byte> payloadLen
                if payloadLen > 0 then
                    Array.blit buf Rtw89Regs.RTW89_H2C_HDR_SIZE payload 0 payloadLen
                Some { Category = cat; Class = cls; Func = func; Seq = seq; TotalLen = totalLen; Payload = payload }

type Rtw89Fw() =
    let supportedChipId = uint16 Rtw89Regs.RTW89_FW_CHIP_8852A
    let supportedCutVersion = 1u

    let mutable status = FwdlStatus.InitialState
    let mutable fwdlEn = false
    let mutable h2cPathRdy = false
    let mutable fwdlPathRdy = false
    let mutable activeHeader: Rtw89FwHeader option = None
    let payloadAccum = List<byte>()
    let mutable realFwMode = false
    let mutable realExpectedBytes = 0
    let mutable realReceivedBytes = 0
    let mutable chunkCount = 0
    let mutable lastError = ""
    let mutable fwVersion = 0us
    let mutable currentChannel = 1
    let mutable currentBandwidth = 0
    let mutable psMode = 0
    let mutable h2cCount = 0
    let mutable c2hCount = 0
    let mutable h2cInvalidCount = 0

    let mutable onEmitC2h: (byte[] -> unit) = fun _ -> ()
    let mutable onFwdlError: (FwdlStatus * string -> unit) = fun _ -> ()
    let mutable onFwReady: (unit -> unit) = fun () -> ()
    let mutable onScanRequest: (int -> unit) = fun _ -> ()

    let mutable faultForceBadChecksum = false
    let mutable faultForceSecurityFail = false

    let failWith (st: FwdlStatus) (msg: string) =
        status <- st
        lastError <- msg
        h2cPathRdy <- false
        payloadAccum.Clear()
        activeHeader <- None
        realFwMode <- false
        realExpectedBytes <- 0
        realReceivedBytes <- 0
        onFwdlError (st, msg)

    let emitC2h (cat: byte) (cls: byte) (func: byte) (seq: byte) (payload: byte[]) =
        c2hCount <- c2hCount + 1
        onEmitC2h (Rtw89FwFormat.buildC2h cat cls func seq payload)

    let finalizeDownload (hdr: Rtw89FwHeader) =
        let data = payloadAccum.ToArray()
        if faultForceBadChecksum then
            failWith FwdlStatus.ChecksumFail "Injected FW checksum failure"
        elif data.Length <> int hdr.PayloadSize then
            failWith FwdlStatus.ChecksumFail $"FW payload size mismatch: expected {hdr.PayloadSize}, got {data.Length}"
        else
            let actualCrc = Rtw89Crc32.computeAll data
            if actualCrc <> hdr.PayloadCrc32 then
                failWith FwdlStatus.ChecksumFail $"FW CRC32 mismatch: expected 0x{hdr.PayloadCrc32:x8}, got 0x{actualCrc:x8}"
            else
                // Validate every declared section bounds & CRC32.
                let mutable sectionErr: string option = None
                for s in hdr.Sections do
                    if sectionErr.IsNone then
                        if uint64 s.Offset + uint64 s.Size > uint64 data.Length then
                            sectionErr <- Some $"Section @0x{s.DlAddr:x8} out of bounds (off={s.Offset}, size={s.Size}, len={data.Length})"
                        else
                            let secCrc = Rtw89Crc32.compute data (int s.Offset) (int s.Size)
                            if secCrc <> s.Crc32 then
                                sectionErr <- Some $"Section @0x{s.DlAddr:x8} CRC32 mismatch: expected 0x{s.Crc32:x8}, got 0x{secCrc:x8}"
                match sectionErr with
                | Some err -> failWith FwdlStatus.ChecksumFail err
                | None ->
                    status <- FwdlStatus.WcpuFwInitRdy
                    fwVersion <- hdr.Version
                    h2cPathRdy <- true
                    fwdlPathRdy <- true
                    lastError <- ""
                    payloadAccum.Clear()
                    onFwReady ()

    let handleH2cCommand (cmd: Rtw89H2cCmd) =
        h2cCount <- h2cCount + 1
        match int cmd.Class, int cmd.Func with
        | Rtw89Regs.RTW89_MAC_CLASS_CFG, Rtw89Regs.RTW89_MAC_FUNC_ECHO ->
            // Echo back payload verbatim.
            emitC2h cmd.Category cmd.Class cmd.Func cmd.Seq cmd.Payload
        | Rtw89Regs.RTW89_MAC_CLASS_CFG, Rtw89Regs.RTW89_MAC_FUNC_FW_INFO ->
            let resp = Array.zeroCreate<byte> 12
            Le.put16 resp 0 (int Rtw89Regs.PCI_DEVICE_ID_RTL8852AE)
            Le.put16 resp 2 (int fwVersion)
            Le.put16 resp 4 currentChannel
            Le.put16 resp 6 currentBandwidth
            Le.put32 resp 8 (uint32 chunkCount)
            emitC2h cmd.Category cmd.Class cmd.Func cmd.Seq resp
        | Rtw89Regs.RTW89_MAC_CLASS_CFG, Rtw89Regs.RTW89_MAC_FUNC_SET_CHANNEL ->
            if cmd.Payload.Length >= 2 then
                currentChannel <- int cmd.Payload.[0]
                currentBandwidth <- int cmd.Payload.[1]
            let ack = [| 0uy; byte currentChannel; byte currentBandwidth; 0uy |]
            emitC2h (byte Rtw89Regs.RTW89_C2H_CAT_MAC) (byte Rtw89Regs.RTW89_MAC_CLASS_FW_ACK) cmd.Func cmd.Seq ack
        | Rtw89Regs.RTW89_MAC_CLASS_CFG, Rtw89Regs.RTW89_MAC_FUNC_SCAN ->
            let chCount = if cmd.Payload.Length >= 1 then int cmd.Payload.[0] else 0
            let ack = [| 0uy; byte chCount; 0uy; 0uy |]
            emitC2h (byte Rtw89Regs.RTW89_C2H_CAT_MAC) (byte Rtw89Regs.RTW89_MAC_CLASS_FW_ACK) cmd.Func cmd.Seq ack
            onScanRequest chCount
        | Rtw89Regs.RTW89_MAC_CLASS_CFG, Rtw89Regs.RTW89_MAC_FUNC_PS_MODE ->
            if cmd.Payload.Length >= 1 then
                psMode <- int cmd.Payload.[0]
            let ack = [| 0uy; byte psMode; 0uy; 0uy |]
            emitC2h (byte Rtw89Regs.RTW89_C2H_CAT_MAC) (byte Rtw89Regs.RTW89_MAC_CLASS_FW_ACK) cmd.Func cmd.Seq ack
        | 0xFF, _ ->
            // Explicitly rejected command class: return non-zero FW_ACK status (0x02).
            let ack = [| 0x02uy; cmd.Class; cmd.Func; cmd.Seq |]
            emitC2h (byte Rtw89Regs.RTW89_C2H_CAT_MAC) (byte Rtw89Regs.RTW89_MAC_CLASS_FW_ACK) cmd.Func cmd.Seq ack
        | _ ->
            // Generic ACK for unrecognized MAC/OUTSRC commands once FW is ready.
            let ack = [| 0uy; cmd.Class; cmd.Func; cmd.Seq |]
            emitC2h (byte Rtw89Regs.RTW89_C2H_CAT_MAC) (byte Rtw89Regs.RTW89_MAC_CLASS_FW_ACK) cmd.Func cmd.Seq ack

    member _.Status = status
    member _.IsReady = status = FwdlStatus.WcpuFwInitRdy
    member _.LastError = lastError
    member _.FwVersion = fwVersion
    member _.ChunkCount = chunkCount
    member _.CurrentChannel = currentChannel
    member _.CurrentBandwidth = currentBandwidth
    member _.PsMode = psMode
    member _.H2cCount = h2cCount
    member _.C2hCount = c2hCount
    member _.H2cInvalidCount = h2cInvalidCount
    member _.H2cPathReady = h2cPathRdy
    member _.FwdlPathReady = fwdlPathRdy

    member _.SetEmitC2hCallback(cb: byte[] -> unit) = onEmitC2h <- cb
    member _.SetFwdlErrorCallback(cb: FwdlStatus * string -> unit) = onFwdlError <- cb
    member _.SetFwReadyCallback(cb: unit -> unit) = onFwReady <- cb
    member _.SetScanHandler(cb: int -> unit) = onScanRequest <- cb
    member _.EmitRawC2h(pkt: byte[]) =
        c2hCount <- c2hCount + 1
        onEmitC2h pkt

    member _.InjectBadChecksum(enabled: bool) = faultForceBadChecksum <- enabled
    member _.InjectSecurityFail(enabled: bool) = faultForceSecurityFail <- enabled

    /// Called by MAC/device when power & platform are enabled so WCPU advertises FWDL readiness.
    member _.EnterBootRom() =
        if status = FwdlStatus.InitialState then
            fwdlPathRdy <- true
            status <- FwdlStatus.WcpuFwdlRdy

    member _.ReadCtrl() : uint32 =
        let mutable v = uint32 (int status) <<< Rtw89Regs.B_AX_WCPU_FWDL_STS_SHIFT
        if fwdlEn then v <- v ||| Rtw89Regs.B_AX_WCPU_FWDL_EN
        if h2cPathRdy then v <- v ||| Rtw89Regs.B_AX_H2C_PATH_RDY
        if fwdlPathRdy then v <- v ||| Rtw89Regs.B_AX_FWDL_PATH_RDY
        v

    member _.WriteCtrl(value: uint32) =
        fwdlEn <- (value &&& Rtw89Regs.B_AX_WCPU_FWDL_EN) <> 0u
        if fwdlEn && (status = FwdlStatus.InitialState || status = FwdlStatus.ChecksumFail || status = FwdlStatus.SecurityFail || status = FwdlStatus.CvNotMatch) then
            fwdlPathRdy <- true
            h2cPathRdy <- true
            activeHeader <- None
            payloadAccum.Clear()
            realFwMode <- false
            realExpectedBytes <- 0
            realReceivedBytes <- 0
            chunkCount <- 0
            lastError <- ""
            status <- FwdlStatus.WcpuFwdlRdy
        elif fwdlEn && status = FwdlStatus.WcpuFwdlRdy then
            fwdlPathRdy <- true
            h2cPathRdy <- true

    member _.Reset() =
        status <- FwdlStatus.InitialState
        fwdlEn <- false
        h2cPathRdy <- false
        fwdlPathRdy <- false
        activeHeader <- None
        payloadAccum.Clear()
        realFwMode <- false
        realExpectedBytes <- 0
        realReceivedBytes <- 0
        chunkCount <- 0
        lastError <- ""
        fwVersion <- 0us
        currentChannel <- 1
        currentBandwidth <- 0
        psMode <- 0
        h2cCount <- 0
        c2hCount <- 0
        h2cInvalidCount <- 0
        faultForceBadChecksum <- false
        faultForceSecurityFail <- false

    /// Processes a packet DMA'd from the CH12 FWCMD TX BD ring.
    /// Before `WcpuFwInitRdy`, packets drive the firmware download state machine.
    /// After `WcpuFwInitRdy`, packets are parsed as H2C commands.
    member _.ProcessCh12Packet(pkt: byte[]) =
        match status with
        | FwdlStatus.WcpuFwInitRdy ->
            match Rtw89FwFormat.tryParseH2c pkt with
            | Some cmd -> handleH2cCommand cmd
            | None ->
                h2cInvalidCount <- h2cInvalidCount + 1
                let errFunc = if pkt.Length >= 2 then pkt.[1] else 0xFFuy
                let errSeq = if pkt.Length >= 4 then pkt.[3] else 0uy
                let ack = [| 0x01uy; byte pkt.Length; 0uy; 0uy |]
                emitC2h (byte Rtw89Regs.RTW89_C2H_CAT_MAC) (byte Rtw89Regs.RTW89_MAC_CLASS_FW_ACK) errFunc errSeq ack
        | FwdlStatus.InitialState
        | FwdlStatus.WcpuFwdlRdy ->
            if faultForceSecurityFail then
                failWith FwdlStatus.SecurityFail "Injected FW security failure"
            elif pkt.Length >= 64 && pkt.[2] = 0x0Cuy && (Le.u32 pkt 32 &&& 0xFFFF0000u) = 0x88520000u then
                // Real Linux rtw89 v1 firmware download header packet on CH12:
                //   [0..23]   TXWD body (24 B, pkt[2]=0x0c, u32[2]=payload len)
                //   [24..31]  H2C FWDL header (8 B)
                //   [32..63]  rtw89_fw_hdr (32 B, chip_id/ver/sec_num at +0x19)
                //   [64..]    sec_num * 16 B rtw89_fw_hdr_section descriptors
                let hdrOff = 32
                let secNum = int pkt.[hdrOff + 0x19]
                let secTableEnd = hdrOff + 0x20 + secNum * 16
                if secNum > 0 && pkt.Length >= secTableEnd then
                    let mutable total = 0
                    for i in 0 .. secNum - 1 do
                        let w1 = Le.u32 pkt (hdrOff + 0x20 + i * 16 + 4)
                        total <- total + int (w1 &&& 0x00FFFFFFu)
                    realFwMode <- true
                    realExpectedBytes <- total
                    realReceivedBytes <- 0
                    activeHeader <- None
                    payloadAccum.Clear()
                    chunkCount <- 0
                    fwVersion <- uint16 ((Le.u32 pkt (hdrOff + 4) >>> 8) &&& 0xFFFFu)
                    status <- FwdlStatus.FwdlOngoing
                else
                    failWith FwdlStatus.SecurityFail $"Invalid real FW v1 header: secNum={secNum}, len={pkt.Length}"
            else
                match Rtw89FwFormat.tryParseHeader pkt with
                | Error (st, msg) -> failWith st msg
                | Ok hdr ->
                    if hdr.ChipId <> supportedChipId then
                        failWith FwdlStatus.SecurityFail $"FW chipId mismatch: expected 0x{supportedChipId:x4}, got 0x{hdr.ChipId:x4}"
                    elif hdr.CutVersion <> supportedCutVersion then
                        failWith FwdlStatus.CvNotMatch $"FW cutVersion mismatch: expected {supportedCutVersion}, got {hdr.CutVersion}"
                    else
                        realFwMode <- false
                        activeHeader <- Some hdr
                        payloadAccum.Clear()
                        chunkCount <- 0
                        status <- FwdlStatus.FwdlOngoing
                        // Allow single-buffer download if payload was appended immediately after header+sections.
                        let hdrTotalLen = Rtw89Regs.RTW89_FW_HDR_SIZE + int hdr.SectionCount * Rtw89Regs.RTW89_FW_SECTION_SIZE
                        if pkt.Length > hdrTotalLen then
                            let tailLen = pkt.Length - hdrTotalLen
                            for i in hdrTotalLen .. pkt.Length - 1 do
                                payloadAccum.Add pkt.[i]
                            chunkCount <- chunkCount + 1
                            if payloadAccum.Count >= int hdr.PayloadSize then
                                finalizeDownload hdr
        | FwdlStatus.FwdlOngoing ->
            if realFwMode then
                if pkt.Length >= 24 && pkt.[2] = 0x1Cuy then
                    let declared = int (Le.u32 pkt 8)
                    let bodyLen = if declared > 0 && 24 + declared <= pkt.Length then declared else pkt.Length - 24
                    chunkCount <- chunkCount + 1
                    realReceivedBytes <- realReceivedBytes + bodyLen
                    if realReceivedBytes >= realExpectedBytes then
                        status <- FwdlStatus.WcpuFwInitRdy
                        h2cPathRdy <- true
                        fwdlPathRdy <- true
                        realFwMode <- false
                        lastError <- ""
                        onFwReady ()
                else
                    failWith FwdlStatus.ChecksumFail $"Unexpected real FWDL chunk len={pkt.Length} b2=0x{pkt.[2]:x2}"
            else
                match activeHeader with
                | None -> failWith FwdlStatus.SecurityFail "Missing active FW header"
                | Some hdr ->
                    chunkCount <- chunkCount + 1
                    payloadAccum.AddRange pkt
                    if payloadAccum.Count >= int hdr.PayloadSize then
                        finalizeDownload hdr
        | FwdlStatus.ChecksumFail
        | FwdlStatus.SecurityFail
        | FwdlStatus.CvNotMatch
        | _ ->
            // Ignore further packets while in error state until host resets/re-enables FWDL.
            ()
