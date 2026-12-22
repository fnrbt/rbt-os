/// What a controller reports about itself: versions, LMP/LE feature masks,
/// supported-commands bitmap (built from the opcodes the model implements
/// through the Core 5.3 Vol 4 Part E 6.27 table), buffer sizes and lists.
namespace FakeBt

open System.Collections.Generic

/// Supported Commands bitmap position (octet, bit) per opcode.
module CmdBits =
    let table : (int * int * int) list =
        [ Op.Inquiry, 0, 0; Op.InquiryCancel, 0, 1; Op.PeriodicInquiry, 0, 2; Op.ExitPeriodicInquiry, 0, 3
          Op.CreateConn, 0, 4; Op.Disconnect, 0, 5; Op.CreateConnCancel, 0, 7
          Op.AcceptConnReq, 1, 0; Op.RejectConnReq, 1, 1; Op.LinkKeyReply, 1, 2; Op.LinkKeyNegReply, 1, 3
          Op.PinCodeReply, 1, 4; Op.PinCodeNegReply, 1, 5; Op.ChangeConnPtype, 1, 6; Op.AuthRequested, 1, 7
          Op.SetConnEncrypt, 2, 0; Op.RemoteNameReq, 2, 3; Op.RemoteNameReqCancel, 2, 4
          Op.ReadRemoteFeatures, 2, 5; Op.ReadRemoteExtFeatures, 2, 6; Op.ReadRemoteVersion, 2, 7
          Op.ReadClockOffset, 3, 0
          Op.SniffMode, 4, 2; Op.ExitSniffMode, 4, 3; Op.RoleDiscovery, 4, 7
          Op.SwitchRole, 5, 0; Op.ReadLinkPolicy, 5, 1; Op.WriteLinkPolicy, 5, 2; Op.ReadDefLinkPolicy, 5, 3
          Op.WriteDefLinkPolicy, 5, 4; Op.SetEventMask, 5, 6; Op.Reset, 5, 7
          Op.SetEventFilter, 6, 0; Op.ReadStoredLinkKey, 6, 5; Op.WriteStoredLinkKey, 6, 6; Op.DeleteStoredLinkKey, 6, 7
          Op.WriteLocalName, 7, 0; Op.ReadLocalName, 7, 1; Op.ReadConnAcceptTimeout, 7, 2; Op.WriteConnAcceptTimeout, 7, 3
          Op.ReadPageTimeout, 7, 4; Op.WritePageTimeout, 7, 5; Op.ReadScanEnable, 7, 6; Op.WriteScanEnable, 7, 7
          Op.ReadPageScanActivity, 8, 0; Op.WritePageScanActivity, 8, 1; Op.ReadInquiryScanActivity, 8, 2
          Op.WriteInquiryScanActivity, 8, 3; Op.ReadAuthEnable, 8, 4; Op.WriteAuthEnable, 8, 5
          Op.ReadClassOfDev, 9, 0; Op.WriteClassOfDev, 9, 1; Op.ReadVoiceSetting, 9, 2; Op.WriteVoiceSetting, 9, 3
          Op.ReadAutoFlushTimeout, 9, 4
          Op.ReadTxPower, 10, 2; Op.WriteSyncFlowctl, 10, 4; Op.SetHostFlowctl, 10, 5; Op.HostBufferSize, 10, 6
          Op.HostNumCompPkts, 10, 7
          Op.ReadLinkSupervTimeout, 11, 0; Op.WriteLinkSupervTimeout, 11, 1; Op.ReadNumSupportedIac, 11, 2
          Op.ReadCurrentIacLap, 11, 3; Op.WriteCurrentIacLap, 11, 4
          Op.SetAfhChannels, 12, 1; Op.ReadInquiryScanType, 12, 4; Op.WriteInquiryScanType, 12, 5
          Op.ReadInquiryMode, 12, 6; Op.WriteInquiryMode, 12, 7
          Op.ReadPageScanType, 13, 0; Op.WritePageScanType, 13, 1
          Op.ReadLocalVersion, 14, 3; Op.ReadLocalFeatures, 14, 5; Op.ReadLocalExtFeatures, 14, 6; Op.ReadBufferSize, 14, 7
          Op.ReadBdAddr, 15, 1; Op.ReadFailedContact, 15, 2; Op.ReadLinkQuality, 15, 4; Op.ReadRssi, 15, 5
          Op.ReadAfhMap, 15, 6; Op.ReadClock, 15, 7
          Op.SetupSyncConn, 16, 3; Op.AcceptSyncConnReq, 16, 4; Op.RejectSyncConnReq, 16, 5
          Op.ReadEir, 17, 0; Op.WriteEir, 17, 1; Op.SniffSubrate, 17, 4; Op.ReadSspMode, 17, 5; Op.WriteSspMode, 17, 6
          Op.ReadLocalOobData, 17, 7
          Op.ReadInqRspTxPower, 18, 0; Op.ReadDefErrDataReporting, 18, 2; Op.WriteDefErrDataReporting, 18, 3
          Op.IoCapReply, 18, 7
          Op.UserConfirmReply, 19, 0; Op.UserConfirmNegReply, 19, 1; Op.UserPasskeyReply, 19, 2
          Op.UserPasskeyNegReply, 19, 3; Op.RemoteOobDataReply, 19, 4; Op.WriteSspDebugMode, 19, 5
          Op.RemoteOobDataNegReply, 19, 7
          Op.IoCapNegReply, 20, 3; Op.ReadEncKeySize, 20, 4
          Op.SetEventMaskPage2, 22, 2
          Op.ReadLeHostSupported, 24, 5; Op.WriteLeHostSupported, 24, 6
          Op.LeSetEventMask, 25, 0; Op.LeReadBufferSize, 25, 1; Op.LeReadLocalFeatures, 25, 2; Op.LeSetRandomAddr, 25, 4
          Op.LeSetAdvParam, 25, 5; Op.LeReadAdvTxPower, 25, 6; Op.LeSetAdvData, 25, 7
          Op.LeSetScanRspData, 26, 0; Op.LeSetAdvEnable, 26, 1; Op.LeSetScanParam, 26, 2; Op.LeSetScanEnable, 26, 3
          Op.LeCreateConn, 26, 4; Op.LeCreateConnCancel, 26, 5; Op.LeReadAcceptListSize, 26, 6; Op.LeClearAcceptList, 26, 7
          Op.LeAddToAcceptList, 27, 0; Op.LeDelFromAcceptList, 27, 1; Op.LeConnUpdate, 27, 2; Op.LeSetHostChannels, 27, 3
          Op.LeReadChannelMap, 27, 4; Op.LeReadRemoteFeatures, 27, 5; Op.LeEncrypt, 27, 6; Op.LeRand, 27, 7
          Op.LeStartEnc, 28, 0; Op.LeLtkReply, 28, 1; Op.LeLtkNegReply, 28, 2; Op.LeReadSupportedStates, 28, 3
          Op.EnhancedSetupSyncConn, 29, 3; Op.ReadLocalCodecs, 29, 5
          Op.GetMwsTransportConfig, 30, 3
          Op.ReadSyncTrainParams, 31, 7
          Op.RemoteOobExtDataReply, 32, 1; Op.ReadScSupport, 32, 2; Op.WriteScSupport, 32, 3
          Op.ReadAuthPayloadTo, 32, 4; Op.WriteAuthPayloadTo, 32, 5; Op.ReadLocalOobExtData, 32, 6
          Op.LeConnParamReqReply, 33, 4; Op.LeConnParamReqNegReply, 33, 5; Op.LeSetDataLen, 33, 6; Op.LeReadDefDataLen, 33, 7
          Op.LeWriteDefDataLen, 34, 0; Op.LeReadLocalP256, 34, 1; Op.LeGenerateDhkey, 34, 2; Op.LeAddToResolvList, 34, 3
          Op.LeDelFromResolvList, 34, 4; Op.LeClearResolvList, 34, 5; Op.LeReadResolvListSize, 34, 6
          Op.LeSetAddrResolvEnable, 35, 1; Op.LeSetRpaTimeout, 35, 2; Op.LeReadMaxDataLen, 35, 3; Op.LeReadPhy, 35, 4
          Op.LeSetDefaultPhy, 35, 5; Op.LeSetPhy, 35, 6
          Op.LeSetAdvSetRandAddr, 36, 1; Op.LeSetExtAdvParams, 36, 2; Op.LeSetExtAdvData, 36, 3; Op.LeSetExtScanRspData, 36, 4
          Op.LeSetExtAdvEnable, 36, 5; Op.LeReadMaxAdvDataLen, 36, 6; Op.LeReadNumSupportedAdvSets, 36, 7
          Op.LeRemoveAdvSet, 37, 0; Op.LeClearAdvSets, 37, 1; Op.LeSetPerAdvParams, 37, 2; Op.LeSetPerAdvData, 37, 3
          Op.LeSetPerAdvEnable, 37, 4; Op.LeSetExtScanParams, 37, 5; Op.LeSetExtScanEnable, 37, 6; Op.LeExtCreateConn, 37, 7
          Op.LeReadTransmitPower, 38, 7
          Op.LeSetPrivacyMode, 39, 2
          Op.ReadLocalPairingOpts, 41, 3
          Op.ReadLocalCodecsV2, 45, 2; Op.ReadLocalCodecCaps, 45, 3; Op.ReadLocalCtrlDelay, 45, 4 ]
    let private map = table |> List.map (fun (o, oc, b) -> o, (oc, b)) |> dict
    let position (op: int) = match map.TryGetValue op with | true, p -> Some p | _ -> None
    let build (ops: int seq) =
        let b = Array.zeroCreate<byte> 64
        for o in ops do
            match position o with
            | Some (oc, bit) -> b.[oc] <- b.[oc] ||| byte (1 <<< bit)
            | None -> ()
        b
    let supports (bits: byte[]) (op: int) =
        match position op with
        | Some (oc, bit) -> bits.[oc] &&& byte (1 <<< bit) <> 0uy
        | None -> false

type Identity =
    { HciVer: int
      HciRev: int
      LmpVer: int
      Manufacturer: int
      LmpSubver: int
      /// LMP features page 0 (8 bytes) and page 2; page 1 is the host's
      Features: byte[]
      Features2: byte[]
      LeFeatures: byte[]
      LeStates: byte[]
      /// opcodes reported as supported (bitmap built from them)
      Commands: int list
      AclMtu: int
      AclPkts: int
      ScoMtu: int
      ScoPkts: int
      LeAclMtu: int
      LeAclPkts: int
      AcceptListSize: int
      ResolvListSize: int
      NumAdvSets: int
      MaxAdvDataLen: int
      MaxTxOctets: int
      MaxTxTime: int
      MaxRxOctets: int
      MaxRxTime: int
      InqRspTxPower: int
      AdvTxPower: int
      MinTxPower: int
      MaxTxPower: int
      NumSupportedIac: int
      /// standard codec ids (Read Local Supported Codecs)
      Codecs: int list
      /// max encryption key size (Read Local Simple Pairing Options)
      MaxEncKeySize: int }

module Identity =
    /// Every opcode the generic controller implements (vendor commands are
    /// not part of the bitmap).
    let implemented =
        [ Op.Inquiry; Op.InquiryCancel; Op.PeriodicInquiry; Op.ExitPeriodicInquiry; Op.CreateConn; Op.Disconnect
          Op.CreateConnCancel; Op.AcceptConnReq; Op.RejectConnReq; Op.LinkKeyReply; Op.LinkKeyNegReply
          Op.SetupSyncConn; Op.AcceptSyncConnReq; Op.RejectSyncConnReq
          Op.PinCodeReply; Op.PinCodeNegReply; Op.ChangeConnPtype; Op.AuthRequested; Op.SetConnEncrypt
          Op.RemoteNameReq; Op.RemoteNameReqCancel; Op.ReadRemoteFeatures; Op.ReadRemoteExtFeatures
          Op.ReadRemoteVersion; Op.ReadClockOffset; Op.SniffMode; Op.ExitSniffMode; Op.RoleDiscovery
          Op.SwitchRole; Op.ReadLinkPolicy; Op.WriteLinkPolicy; Op.ReadDefLinkPolicy; Op.WriteDefLinkPolicy
          Op.SetEventMask; Op.Reset; Op.SetEventFilter; Op.ReadStoredLinkKey; Op.WriteStoredLinkKey
          Op.DeleteStoredLinkKey; Op.WriteLocalName; Op.ReadLocalName; Op.ReadConnAcceptTimeout
          Op.WriteConnAcceptTimeout; Op.ReadPageTimeout; Op.WritePageTimeout; Op.ReadScanEnable; Op.WriteScanEnable
          Op.ReadPageScanActivity; Op.WritePageScanActivity; Op.ReadInquiryScanActivity; Op.WriteInquiryScanActivity
          Op.ReadAuthEnable; Op.WriteAuthEnable; Op.ReadClassOfDev; Op.WriteClassOfDev; Op.ReadVoiceSetting
          Op.WriteVoiceSetting; Op.ReadAutoFlushTimeout; Op.ReadTxPower; Op.WriteSyncFlowctl
          Op.ReadLinkSupervTimeout; Op.WriteLinkSupervTimeout; Op.ReadNumSupportedIac; Op.ReadCurrentIacLap
          Op.WriteCurrentIacLap; Op.SetAfhChannels; Op.ReadInquiryScanType; Op.WriteInquiryScanType
          Op.ReadInquiryMode; Op.WriteInquiryMode; Op.ReadPageScanType; Op.WritePageScanType
          Op.ReadLocalVersion; Op.ReadLocalFeatures; Op.ReadLocalExtFeatures; Op.ReadBufferSize; Op.ReadBdAddr
          Op.ReadFailedContact; Op.ReadLinkQuality; Op.ReadRssi; Op.ReadAfhMap; Op.ReadClock
          Op.ReadEir; Op.WriteEir; Op.SniffSubrate; Op.ReadSspMode; Op.WriteSspMode; Op.ReadLocalOobData
          Op.ReadInqRspTxPower; Op.ReadDefErrDataReporting; Op.WriteDefErrDataReporting; Op.IoCapReply
          Op.UserConfirmReply; Op.UserConfirmNegReply; Op.UserPasskeyReply; Op.UserPasskeyNegReply
          Op.RemoteOobDataReply; Op.WriteSspDebugMode; Op.RemoteOobDataNegReply; Op.IoCapNegReply
          Op.ReadEncKeySize; Op.SetEventMaskPage2; Op.ReadLeHostSupported; Op.WriteLeHostSupported
          Op.LeSetEventMask; Op.LeReadBufferSize; Op.LeReadLocalFeatures; Op.LeSetRandomAddr; Op.LeSetAdvParam
          Op.LeReadAdvTxPower; Op.LeSetAdvData; Op.LeSetScanRspData; Op.LeSetAdvEnable; Op.LeSetScanParam
          Op.LeSetScanEnable; Op.LeCreateConn; Op.LeCreateConnCancel; Op.LeReadAcceptListSize
          Op.LeClearAcceptList; Op.LeAddToAcceptList; Op.LeDelFromAcceptList; Op.LeConnUpdate
          Op.LeSetHostChannels; Op.LeReadChannelMap; Op.LeReadRemoteFeatures; Op.LeEncrypt; Op.LeRand
          Op.LeStartEnc; Op.LeLtkReply; Op.LeLtkNegReply; Op.LeReadSupportedStates; Op.ReadLocalCodecs
          Op.ReadScSupport; Op.WriteScSupport; Op.ReadAuthPayloadTo; Op.WriteAuthPayloadTo
          Op.ReadLocalOobExtData; Op.RemoteOobExtDataReply
          Op.LeConnParamReqReply; Op.LeConnParamReqNegReply; Op.LeSetDataLen; Op.LeReadDefDataLen
          Op.LeWriteDefDataLen; Op.LeAddToResolvList; Op.LeDelFromResolvList; Op.LeClearResolvList
          Op.LeReadResolvListSize; Op.LeSetAddrResolvEnable; Op.LeSetRpaTimeout; Op.LeReadMaxDataLen
          Op.LeReadPhy; Op.LeSetDefaultPhy; Op.LeSetPhy; Op.LeSetAdvSetRandAddr; Op.LeSetExtAdvParams
          Op.LeSetExtAdvData; Op.LeSetExtScanRspData; Op.LeSetExtAdvEnable; Op.LeReadMaxAdvDataLen
          Op.LeReadNumSupportedAdvSets; Op.LeRemoveAdvSet; Op.LeClearAdvSets; Op.LeSetExtScanParams
          Op.LeSetExtScanEnable; Op.LeExtCreateConn; Op.LeReadTransmitPower; Op.LeSetPrivacyMode
          Op.ReadLocalPairingOpts ]
