/// UCSI 1.2 / 2.0 Platform Policy Manager (PPM) hardware model for multi-port
/// USB Type-C Power Delivery and VESA DisplayPort Alt-Mode (SVID 0xFF01).
///
/// Implements the OPM/PPM mailbox (48 bytes, 528 from UCSI 2.0 on), all standard UCSI commands
/// (0x01..0x13), async connector-change notifications with IRQ callbacks,
/// ACK_CC_CI handshakes, PDO advertisement (5V/9V/15V/20V), DP Alt-Mode pin
/// assignments (C/D/E) + HPD notifications, cable properties, and fault
/// injection (command error, overcurrent, hard reset).
namespace FakeUcsi

open System
open System.Collections.Generic
open FakeUcsi.UcsiRegs

/// Alternate mode descriptor (6-byte UCSI representation: 16-bit SVID + 32-bit MID).
[<Struct>]
type UcsiAltMode =
    { Svid: uint16
      Mid: uint32 }

/// Cable properties attached to a Type-C port (GET_CABLE_PROPERTY).
type CableConfig =
    { SpeedSupported: uint16
      CurrentCapabilityMa: int
      VbusInCable: bool
      IsActive: bool
      ConfigurableDirection: bool
      PlugType: byte
      ModeSupport: bool
      Latency: byte }

    static member DefaultUsb32Passive3A =
        { SpeedSupported = makeCableSpeed 10us 3   // 10 Gbps
          CurrentCapabilityMa = 3000
          VbusInCable = true
          IsActive = false
          ConfigurableDirection = false
          PlugType = CablePlugTypeC
          ModeSupport = true
          Latency = 1uy }

    static member DefaultUsb4Active5A =
        { SpeedSupported = makeCableSpeed 40us 3   // 40 Gbps
          CurrentCapabilityMa = 5000
          VbusInCable = true
          IsActive = true
          ConfigurableDirection = true
          PlugType = CablePlugTypeC
          ModeSupport = true
          Latency = 2uy }

/// Partner attachment configuration for Plug().
type PartnerConfig =
    { PartnerType: uint16
      SupportsUsb: bool
      SupportsAltMode: bool
      PowerDirectionProvider: bool   // True if partner acts as Source (so local port starts as Sink)
      PowerOpMode: uint16
      SourcePdos: uint32[]
      SinkPdos: uint32[]
      AltModes: UcsiAltMode[]
      Cable: CableConfig
      PreferredVoltageMv: int }

    static member DefaultPdDock =
        { PartnerType = ConStatPartnerTypeUfp
          SupportsUsb = true
          SupportsAltMode = true
          PowerDirectionProvider = true
          PowerOpMode = ConStatOpModePd
          SourcePdos =
            [| makeFixedSourcePdo 5000 3000 true true true true true
               makeFixedSourcePdo 9000 3000 false false false false false
               makeFixedSourcePdo 15000 3000 false false false false false
               makeFixedSourcePdo 20000 3250 false false false false false |]
          SinkPdos =
            [| makeFixedSinkPdo 5000 3000 true true true true true
               makeFixedSinkPdo 9000 3000 false false false false false
               makeFixedSinkPdo 15000 3000 false false false false false
               makeFixedSinkPdo 20000 3250 false false false false false |]
          AltModes =
            [| { Svid = SvidDisplayPort
                 Mid = makeDpModeVdo DpCapBoth true DpPinCDE DpPinCDE } |]
          Cable = CableConfig.DefaultUsb32Passive3A
          PreferredVoltageMv = 20000 }

    static member DefaultDpMonitor =
        { PartnerType = ConStatPartnerTypeUfp
          SupportsUsb = true
          SupportsAltMode = true
          PowerDirectionProvider = false
          PowerOpMode = ConStatOpModePd
          SourcePdos =
            [| makeFixedSourcePdo 5000 1500 false false false true false |]
          SinkPdos =
            [| makeFixedSinkPdo 5000 3000 false true false true false
               makeFixedSinkPdo 9000 3000 false false false false false
               makeFixedSinkPdo 15000 3000 false false false false false
               makeFixedSinkPdo 20000 3250 false false false false false |]
          AltModes =
            [| { Svid = SvidDisplayPort
                 Mid = makeDpModeVdo DpCapUfpD true DpPinCDE DpPinCDE } |]
          Cable = CableConfig.DefaultUsb4Active5A
          PreferredVoltageMv = 5000 }

/// Per-connector mutable hardware state.
type ConnectorState(index1Based: int) =
    let defaultSourcePdos =
        [| makeFixedSourcePdo 5000 3000 true true true true true
           makeFixedSourcePdo 9000 3000 false false false false false
           makeFixedSourcePdo 15000 3000 false false false false false
           makeFixedSourcePdo 20000 3250 false false false false false |]

    let defaultSinkPdos =
        [| makeFixedSinkPdo 5000 3000 true true true true true
           makeFixedSinkPdo 9000 3000 false false false false false
           makeFixedSinkPdo 15000 3000 false false false false false
           makeFixedSinkPdo 20000 3250 false false false false false |]

    let defaultAltModes =
        [| { Svid = SvidDisplayPort
             Mid = makeDpModeVdo DpCapBoth true DpPinCDE DpPinCDE } |]

    member _.Index = index1Based
    member val Connected = false with get, set
    member val StatusChange = 0us with get, set
    /// StatusChange bits the OPM has been told about; ACK_CC_CI clears only these.
    member val ReportedChange = 0us with get, set
    member val PowerOpMode = ConStatOpModeNone with get, set
    member val IsProvider = false with get, set          // Local port power direction (true=Source, false=Sink)
    member val IsDfp = true with get, set                // Local port data role (true=DFP, false=UFP)
    member val AcceptDrSwap = true with get, set
    member val AcceptPrSwap = true with get, set
    member val PartnerType = ConStatPartnerTypeNone with get, set
    member val PartnerUsb = false with get, set
    member val PartnerAltMode = false with get, set
    member val BcStatus = 0uy with get, set
    member val OvercurrentFault = false with get, set
    member val LocalSourcePdos = defaultSourcePdos with get, set
    member val LocalSinkPdos = defaultSinkPdos with get, set
    member val PartnerSourcePdos : uint32[] = [||] with get, set
    member val PartnerSinkPdos : uint32[] = [||] with get, set
    member val LocalAltModes = defaultAltModes with get, set
    member val PartnerAltModes : UcsiAltMode[] = [||] with get, set
    member val Cable : CableConfig option = None with get, set
    member val ActiveCam = -1 with get, set              // -1 = none, 0..N-1 = active connector alt-mode index
    member val DpPinAssignment = 0uy with get, set       // DpPinC / DpPinD / DpPinE
    member val DpConfigured = false with get, set
    member val HpdAsserted = false with get, set
    member val HpdIrq = false with get, set
    member val NegotiatedMv = 0 with get, set
    member val NegotiatedMa = 0 with get, set
    member val Rdo = 0u with get, set

    member this.NegotiateContract(preferredMv: int) : unit =
        let pdos =
            if this.IsProvider then
                if this.LocalSourcePdos.Length > 0 then this.LocalSourcePdos else [||]
            else
                if this.PartnerSourcePdos.Length > 0 then this.PartnerSourcePdos else [||]
        if pdos.Length = 0 || this.OvercurrentFault then
            this.NegotiatedMv <- 0
            this.NegotiatedMa <- 0
            this.Rdo <- 0u
        else
            let mutable bestIdx = 0
            for i in 0 .. pdos.Length - 1 do
                let mv = pdoVoltageMv pdos.[i]
                if mv = preferredMv then
                    bestIdx <- i
            let chosen = pdos.[bestIdx]
            let mv = pdoVoltageMv chosen
            let ma = pdoCurrentMa chosen
            this.NegotiatedMv <- mv
            this.NegotiatedMa <- ma
            this.Rdo <- makeFixedRdo (bestIdx + 1) ma ma this.PartnerUsb

    member this.BuildDpStatusVdo() : uint32 =
        let mutable vdo = 0u
        if this.Connected && this.ActiveCam >= 0 then
            vdo <- vdo ||| (if this.IsDfp then DpStatusConnectedUfp else DpStatusConnectedDfp)
            if this.DpConfigured then vdo <- vdo ||| DpStatusEnabled
            if this.HpdAsserted then vdo <- vdo ||| DpStatusHpdState
            if this.HpdIrq then vdo <- vdo ||| DpStatusIrqHpd
        vdo

    member this.ResetAltMode() : unit =
        this.ActiveCam <- -1
        this.DpPinAssignment <- 0uy
        this.DpConfigured <- false
        this.HpdAsserted <- false
        this.HpdIrq <- false

/// Multi-port UCSI 1.2 / 2.0 hardware model.
type UcsiController(version: uint16, connectorCount: int) =
    do
        if version <> Version12 && version <> Version20 then
            raise (ArgumentOutOfRangeException("version", "Expected UCSI 0x0120 or 0x0200"))
        if connectorCount < 1 || connectorCount > 127 then
            raise (ArgumentOutOfRangeException("connectorCount", "Connector count must be 1..127"))

    let gate = obj ()
    let mailbox = Array.zeroCreate<byte> (if version >= Version20 then MailboxSizeV2 else MailboxSize)
    let messageLen = if version >= Version20 then MessageLenV2 else MessageLen
    let offMessageOut = if version >= Version20 then OffMessageOutV2 else OffMessageOut
    let ports = Array.init connectorCount (fun i -> ConnectorState(i + 1))
    let pendingChanges = ResizeArray<int>()

    let mutable notificationMask = 0us
    let mutable errorStatus = ErrNone
    let mutable injectedCmdError = ErrNone
    let mutable activeConnectorChange = 0
    let mutable busy = false
    let mutable holdNextCommand = false
    let mutable pendingControl = 0UL
    let mutable irqCallback : (unit -> unit) option = None
    let mutable irqCount = 0

    do
        writeU16Le mailbox OffVersion version
        writeU16Le mailbox OffReserved 0us

    let clearMessageIn () =
        Array.Clear(mailbox, OffMessageIn, messageLen)

    let setCci (v: uint32) =
        writeU32Le mailbox OffCci v

    let getCci () =
        readU32Le mailbox OffCci

    let fireIrq () =
        irqCount <- irqCount + 1
        match irqCallback with
        | Some cb -> cb ()
        | None -> ()

    let getPort (con1Based: int) : ConnectorState option =
        if con1Based >= 1 && con1Based <= ports.Length then
            Some ports.[con1Based - 1]
        else
            None

    let enqueueConnectorChange (con1Based: int) =
        if not (pendingChanges.Contains con1Based) then
            pendingChanges.Add con1Based

    /// Reports the next queued connector change.  COMMAND_COMPLETE / ERROR
    /// await ACK_CC_CI(ACK_COMMAND_COMPLETE) first.  An ACK_COMMAND indicator
    /// stays set next to the connector number: the OPM may not have read the
    /// CCI of its ACK_CC_CI yet, and would time out if it vanished.
    let surfaceNextConnectorChange () =
        // changes the OPM read together with an earlier one need no second report
        pendingChanges.RemoveAll(fun con -> ports.[con - 1].StatusChange = 0us) |> ignore
        let cmdRespPending = (getCci () &&& (CciCommandComplete ||| CciError)) <> 0u
        if not busy && not cmdRespPending && activeConnectorChange = 0 && pendingChanges.Count > 0 then
            let nextCon = pendingChanges.[0]
            pendingChanges.RemoveAt 0
            activeConnectorChange <- nextCon
            let port = ports.[nextCon - 1]
            port.ReportedChange <- port.StatusChange
            setCci (makeCci nextCon 0 (getCci () &&& CciAckCommand))
            fireIrq ()

    let raisePortEvent (port: ConnectorState) (changeBits: uint16) =
        port.StatusChange <- port.StatusChange ||| changeBits
        port.ReportedChange <- port.ReportedChange &&& ~~~changeBits   // happened again: report again
        if (changeBits &&& notificationMask) <> 0us then
            enqueueConnectorChange port.Index
            surfaceNextConnectorChange ()

    let completeCommand (dataLen: int) (extraFlags: uint32) =
        busy <- false
        let flags = CciCommandComplete ||| extraFlags
        setCci (makeCci activeConnectorChange dataLen flags)
        if (notificationMask &&& NtfyCmdComplete) <> 0us then
            fireIrq ()

    /// GET_ERROR_STATUS describes the command that just failed, not faults
    /// left over from earlier.
    let completeError (errBits: uint16) =
        errorStatus <- errBits
        clearMessageIn ()
        busy <- false
        setCci (makeCci activeConnectorChange 0 (CciError ||| CciCommandComplete))
        if (notificationMask &&& (NtfyCmdComplete ||| NtfyError)) <> 0us then
            fireIrq ()

    let handlePpmReset () =
        clearMessageIn ()
        notificationMask <- 0us
        errorStatus <- ErrNone
        injectedCmdError <- ErrNone
        activeConnectorChange <- 0
        pendingChanges.Clear()
        busy <- false
        holdNextCommand <- false
        pendingControl <- 0UL
        for p in ports do
            p.StatusChange <- 0us
            p.ReportedChange <- 0us
        setCci CciResetComplete
        fireIrq ()

    let handleCancel () =
        clearMessageIn ()
        if busy then
            busy <- false
            pendingControl <- 0UL
            setCci (makeCci activeConnectorChange 0 (CciCancelComplete ||| CciCommandComplete))
        else
            setCci (makeCci activeConnectorChange 0 (CciCancelComplete ||| CciCommandComplete))
        if (notificationMask &&& NtfyCmdComplete) <> 0us then
            fireIrq ()

    let handleConnectorReset (ctrl: uint64) =
        let con = int ((ctrl >>> 16) &&& 0x7FUL)
        let isHard = version < Version20 || (ctrl &&& ConnectorResetData) = 0UL
        match getPort con with
        | None -> completeError ErrNonExistentConnector
        | Some p ->
            clearMessageIn ()
            p.ResetAltMode()
            if isHard then
                p.OvercurrentFault <- false
                if p.Connected then
                    p.PowerOpMode <- ConStatOpModePd
                    p.NegotiateContract 5000
                else
                    p.PowerOpMode <- ConStatOpModeNone
                    p.NegotiatedMv <- 0
                    p.NegotiatedMa <- 0
                    p.Rdo <- 0u
                completeCommand 0 0u
                raisePortEvent p (NtfyPdResetComplete ||| NtfyCamChange ||| NtfyPwrLevelChange ||| NtfyPwrOpmodeChange)
            else
                completeCommand 0 0u
                raisePortEvent p (NtfyCamChange ||| NtfyPartnerChange)

    let handleAckCcCi (ctrl: uint64) =
        let ackCi = (ctrl &&& AckConnectorChange) <> 0UL
        let ackCc = (ctrl &&& AckCommandComplete) <> 0UL
        clearMessageIn ()
        if ackCi then
            if activeConnectorChange <> 0 then
                // Changes since the OPM read the status are still to be reported.
                let p = ports.[activeConnectorChange - 1]
                p.StatusChange <- p.StatusChange &&& ~~~p.ReportedChange
                p.ReportedChange <- 0us
                activeConnectorChange <- 0
            else
                for p in ports do
                    if not (pendingChanges.Contains p.Index) then p.StatusChange <- 0us
        if ackCc then
            busy <- false
        // Per UCSI spec, ACK_CC_CI completes with ACK_COMMAND_INDICATOR.
        setCci (makeCci activeConnectorChange 0 CciAckCommand)
        if (notificationMask &&& NtfyCmdComplete) <> 0us then
            fireIrq ()

    let handleSetNotificationEnable (ctrl: uint64) =
        notificationMask <- uint16 ((ctrl >>> 16) &&& 0xFFFFUL)
        clearMessageIn ()
        completeCommand 0 0u

    let handleGetCapability () =
        clearMessageIn ()
        let attrs =
            CapAttrDisabledState
            ||| CapAttrBatteryCharging
            ||| CapAttrUsbPd
            ||| CapAttrTypeCCurrent
            ||| CapAttrPwrSrcAc
            ||| CapAttrPwrSrcVbus
        let features =
            CapFeatSetUom
            ||| CapFeatSetPdm
            ||| CapFeatAltModeDetails
            ||| CapFeatAltModeOverride
            ||| CapFeatPdoDetails
            ||| CapFeatCableDetails
            ||| CapFeatExtSupplyNtfy
            ||| CapFeatPdResetNtfy
        writeU32Le mailbox OffMessageIn attrs
        mailbox.[OffMessageIn + 4] <- byte ports.Length
        mailbox.[OffMessageIn + 5] <- byte features
        mailbox.[OffMessageIn + 6] <- byte (features >>> 8)
        mailbox.[OffMessageIn + 7] <- byte (features >>> 16)
        mailbox.[OffMessageIn + 8] <- 1uy       // bNumAltModes (DP Alt-Mode)
        mailbox.[OffMessageIn + 9] <- 0uy       // Reserved
        writeU16Le mailbox (OffMessageIn + 10) 0x0120us // bcdBCVersion (BC 1.2)
        writeU16Le mailbox (OffMessageIn + 12) 0x0300us // bcdPDVersion (PD 3.0)
        writeU16Le mailbox (OffMessageIn + 14) 0x0130us // bcdTypeCVersion (Type-C 1.3)
        completeCommand 16 0u

    let handleGetConnectorCapability (ctrl: uint64) =
        let con = int ((ctrl >>> 16) &&& 0x7FUL)
        match getPort con with
        | None -> completeError ErrNonExistentConnector
        | Some _ ->
            clearMessageIn ()
            let opMode =
                ConCapOpDrp
                ||| ConCapOpAnalogAudio
                ||| ConCapOpDebugAcc
                ||| ConCapOpUsb2
                ||| ConCapOpUsb3
                ||| ConCapOpAltMode
            let flags =
                ConCapFlagProvider
                ||| ConCapFlagConsumer
                ||| ConCapFlagSwapToDfp
                ||| ConCapFlagSwapToUfp
                ||| ConCapFlagSwapToSrc
                ||| ConCapFlagSwapToSnk
            mailbox.[OffMessageIn] <- byte opMode
            mailbox.[OffMessageIn + 1] <- byte flags
            if version >= Version20 then
                mailbox.[OffMessageIn + 2] <- 0uy
                mailbox.[OffMessageIn + 3] <- 0uy
                completeCommand 4 0u
            else
                completeCommand 2 0u

    let handleSetDataRole (ctrl: uint64) =
        let con = int ((ctrl >>> 16) &&& 0x7FUL)
        let role = byte ((ctrl >>> 23) &&& 0x7UL)
        match getPort con with
        | None -> completeError ErrNonExistentConnector
        | Some p ->
            clearMessageIn ()
            if (role &&& (UorDfp ||| UorUfp ||| UorAcceptDrSwap)) = 0uy then
                completeError ErrInvalidParams
            else
                if (role &&& UorAcceptDrSwap) <> 0uy then
                    p.AcceptDrSwap <- true
                let wantDfp = (role &&& UorDfp) <> 0uy
                let wantUfp = (role &&& UorUfp) <> 0uy
                if wantDfp && wantUfp then
                    // Dual role advertised; leave current role unchanged unless disconnected.
                    completeCommand 0 0u
                else
                    let newDfp = wantDfp
                    let changed = p.IsDfp <> newDfp
                    if changed then
                        p.IsDfp <- newDfp
                        if p.Connected then
                            p.PartnerType <- if newDfp then ConStatPartnerTypeUfp else ConStatPartnerTypeDfp
                    completeCommand 0 0u
                    if changed then raisePortEvent p NtfyPartnerChange

    let handleSetPowerRole (ctrl: uint64) =
        let con = int ((ctrl >>> 16) &&& 0x7FUL)
        let role = byte ((ctrl >>> 23) &&& 0x7UL)
        match getPort con with
        | None -> completeError ErrNonExistentConnector
        | Some p ->
            clearMessageIn ()
            if (role &&& (PdrProvider ||| PdrConsumer ||| PdrAcceptPrSwap)) = 0uy then
                completeError ErrInvalidParams
            elif p.OvercurrentFault && (role &&& PdrProvider) <> 0uy then
                completeError ErrOvercurrent
            else
                if (role &&& PdrAcceptPrSwap) <> 0uy then
                    p.AcceptPrSwap <- true
                let wantSrc = (role &&& PdrProvider) <> 0uy
                let wantSnk = (role &&& PdrConsumer) <> 0uy
                if wantSrc && wantSnk then
                    completeCommand 0 0u
                else
                    let newSrc = wantSrc
                    let changed = p.IsProvider <> newSrc
                    if changed then
                        p.IsProvider <- newSrc
                        if p.Connected && p.PowerOpMode = ConStatOpModePd then
                            p.NegotiateContract (if newSrc then 5000 else 20000)
                    completeCommand 0 0u
                    if changed then raisePortEvent p (NtfyPowerDirChange ||| NtfyPwrLevelChange)

    let handleGetAlternateModes (ctrl: uint64) =
        let recipient = byte ((ctrl >>> 16) &&& 0xFFUL)
        let con = int ((ctrl >>> 24) &&& 0x7FUL)
        let offset = int ((ctrl >>> 32) &&& 0xFFUL)
        let numModes = int ((ctrl >>> 40) &&& 0x03UL) + 1   // 0=1 mode, 1=2 modes
        match getPort con with
        | None -> completeError ErrNonExistentConnector
        | Some p ->
            clearMessageIn ()
            let src =
                match recipient with
                | AltModeRecipientConnector -> p.LocalAltModes
                | AltModeRecipientSop ->
                    if p.Connected && p.PartnerAltMode then p.PartnerAltModes else [||]
                | AltModeRecipientSopPrime
                | AltModeRecipientSopDoublePrime -> [||]
                | _ -> [||]
            if recipient > AltModeRecipientSopDoublePrime then
                completeError ErrInvalidParams
            elif offset >= src.Length then
                completeCommand 0 0u
            else
                let maxReturn = min numModes (min 2 (src.Length - offset))
                for i in 0 .. maxReturn - 1 do
                    let am = src.[offset + i]
                    let baseOff = OffMessageIn + (i * 6)
                    writeU16Le mailbox baseOff am.Svid
                    writeU32Le mailbox (baseOff + 2) am.Mid
                completeCommand (maxReturn * 6) 0u

    let handleGetCamSupported (ctrl: uint64) =
        let con = int ((ctrl >>> 16) &&& 0x7FUL)
        match getPort con with
        | None -> completeError ErrNonExistentConnector
        | Some p ->
            clearMessageIn ()
            let mutable mask = 0uy
            let count = min 8 p.LocalAltModes.Length
            for i in 0 .. count - 1 do
                mask <- mask ||| (1uy <<< i)
            mailbox.[OffMessageIn] <- mask
            completeCommand 1 0u

    let handleGetCurrentCam (ctrl: uint64) =
        let con = int ((ctrl >>> 16) &&& 0x7FUL)
        match getPort con with
        | None -> completeError ErrNonExistentConnector
        | Some p ->
            clearMessageIn ()
            mailbox.[OffMessageIn] <- if p.ActiveCam >= 0 then byte p.ActiveCam else 0xFFuy
            completeCommand 1 0u

    let handleSetNewCam (ctrl: uint64) =
        let con = int ((ctrl >>> 16) &&& 0x7FUL)
        let enter = ((ctrl >>> 23) &&& 1UL) <> 0UL
        let newCam = int ((ctrl >>> 24) &&& 0xFFUL)
        let amSpecific = uint32 ((ctrl >>> 32) &&& 0xFFFF_FFFFUL)
        match getPort con with
        | None -> completeError ErrNonExistentConnector
        | Some p ->
            clearMessageIn ()
            if not p.Connected then
                completeError ErrIncompatiblePartner
            elif newCam < 0 || newCam >= p.LocalAltModes.Length then
                completeError ErrInvalidParams
            elif enter then
                if not p.PartnerAltMode || p.PartnerAltModes.Length = 0 then
                    completeError ErrIncompatiblePartner
                else
                    let am = p.LocalAltModes.[newCam]
                    if am.Svid = SvidDisplayPort then
                        // AM specific is the DisplayPort Configure VDO: pin mask in
                        // bits 15:8, connection and signalling in 5:0 (Ubuntu 7.0.0-38
                        // sends 0x805).  Mainline v7.0 sends just the pin mask.
                        let rawPin =
                            let low = byte (amSpecific &&& 0xFFu)
                            let mid = byte ((amSpecific >>> 8) &&& 0xFFu)
                            if mid <> 0uy then mid
                            elif low <> 0uy then low
                            else DpPinC
                        let validPins =
                            // Support pin assignments C, D, and E.
                            let partnerPins =
                                if p.PartnerAltModes.Length > 0 then
                                    byte ((p.PartnerAltModes.[0].Mid >>> 8) &&& 0xFFu) ||| byte ((p.PartnerAltModes.[0].Mid >>> 16) &&& 0xFFu)
                                else
                                    DpPinCDE
                            rawPin &&& DpPinCDE &&& partnerPins
                        if validPins = 0uy || (rawPin &&& ~~~DpPinCDE) <> 0uy then
                            completeError ErrInvalidParams
                        else
                            p.ActiveCam <- newCam
                            p.DpPinAssignment <- validPins
                            p.DpConfigured <- true
                            completeCommand 0 0u
                            raisePortEvent p NtfyCamChange
                    else
                        p.ActiveCam <- newCam
                        completeCommand 0 0u
                        raisePortEvent p NtfyCamChange
            else
                let active = p.ActiveCam = newCam
                if active then p.ResetAltMode()
                completeCommand 0 0u
                if active then raisePortEvent p NtfyCamChange

    let handleGetPdos (ctrl: uint64) =
        let con = int ((ctrl >>> 16) &&& 0x7FUL)
        let isPartner = ((ctrl >>> 23) &&& 1UL) <> 0UL
        let offset = int ((ctrl >>> 24) &&& 0xFFUL)
        let numPdos = int ((ctrl >>> 32) &&& 0x03UL) + 1   // 0..3 => 1..4 PDOs
        let isSource = ((ctrl >>> 34) &&& 1UL) <> 0UL
        match getPort con with
        | None -> completeError ErrNonExistentConnector
        | Some p ->
            clearMessageIn ()
            let src =
                match isPartner, isSource with
                | false, true -> p.LocalSourcePdos
                | false, false -> p.LocalSinkPdos
                | true, true -> if p.Connected then p.PartnerSourcePdos else [||]
                | true, false -> if p.Connected then p.PartnerSinkPdos else [||]
            if offset >= src.Length then
                completeCommand 0 0u
            else
                let count = min numPdos (min 4 (src.Length - offset))
                for i in 0 .. count - 1 do
                    writeU32Le mailbox (OffMessageIn + i * 4) src.[offset + i]
                completeCommand (count * 4) 0u

    let handleGetCableProperty (ctrl: uint64) =
        let con = int ((ctrl >>> 16) &&& 0x7FUL)
        match getPort con with
        | None -> completeError ErrNonExistentConnector
        | Some p ->
            clearMessageIn ()
            match p.Cable with
            | None ->
                completeCommand 0 0u
            | Some c ->
                writeU16Le mailbox OffMessageIn c.SpeedSupported
                mailbox.[OffMessageIn + 2] <- makeCableCurrentMa c.CurrentCapabilityMa
                let mutable flags = c.PlugType &&& 0x18uy
                if c.VbusInCable then flags <- flags ||| CableFlagVbus
                if c.IsActive then flags <- flags ||| CableFlagActive
                if c.ConfigurableDirection then flags <- flags ||| CableFlagConfigurableDir
                if c.ModeSupport then flags <- flags ||| CableFlagModeSupport
                if version >= Version20 then flags <- flags ||| 0x80uy // PD 3.0 cable revision
                mailbox.[OffMessageIn + 3] <- flags
                mailbox.[OffMessageIn + 4] <- c.Latency &&& 0x0Fuy
                completeCommand 5 0u

    let handleGetConnectorStatus (ctrl: uint64) =
        let con = int ((ctrl >>> 16) &&& 0x7FUL)
        match getPort con with
        | None -> completeError ErrNonExistentConnector
        | Some p ->
            clearMessageIn ()
            writeU16Le mailbox OffMessageIn p.StatusChange
            if activeConnectorChange = con then p.ReportedChange <- p.StatusChange
            let mutable flags = p.PowerOpMode &&& 0x0007us
            if p.Connected then
                flags <- flags ||| ConStatConnected
                if p.PartnerUsb then flags <- flags ||| ConStatPartnerFlagUsb
                if p.PartnerAltMode then flags <- flags ||| ConStatPartnerFlagAltMode
                flags <- flags ||| ((p.PartnerType &&& 0x0007us) <<< ConStatPartnerTypeShift)
            if p.IsProvider then flags <- flags ||| ConStatPowerDirProvider
            writeU16Le mailbox (OffMessageIn + 2) flags
            writeU32Le mailbox (OffMessageIn + 4) (if p.Connected then p.Rdo else 0u)
            mailbox.[OffMessageIn + 8] <- p.BcStatus &&& 0x03uy
            if version >= Version20 then
                if p.Connected && not p.IsProvider && not p.OvercurrentFault && p.NegotiatedMv > 0 then
                    mailbox.[OffMessageIn + 10] <- ConStatSinkPathEnabled
                completeCommand 16 0u
            else
                completeCommand 9 0u

    let handleGetErrorStatus () =
        clearMessageIn ()
        writeU16Le mailbox OffMessageIn errorStatus
        errorStatus <- ErrNone
        completeCommand 16 0u

    let dispatchControl (ctrl: uint64) =
        let cmd = controlCommand ctrl
        // PPM_RESET, CANCEL, and ACK_CC_CI always run immediately.
        match cmd with
        | CmdPpmReset -> handlePpmReset ()
        | CmdCancel -> handleCancel ()
        | CmdAckCcCi -> handleAckCcCi ctrl
        | _ ->
            if holdNextCommand then
                holdNextCommand <- false
                busy <- true
                pendingControl <- ctrl
                setCci (makeCci activeConnectorChange 0 CciBusy)
            elif injectedCmdError <> ErrNone then
                let err = injectedCmdError
                injectedCmdError <- ErrNone
                completeError err
            else
                match cmd with
                | CmdConnectorReset -> handleConnectorReset ctrl
                | CmdSetNotificationEnable -> handleSetNotificationEnable ctrl
                | CmdGetCapability -> handleGetCapability ()
                | CmdGetConnectorCapability -> handleGetConnectorCapability ctrl
                | CmdSetUom
                | CmdSetUor -> handleSetDataRole ctrl
                | CmdSetPdm
                | CmdSetPdr -> handleSetPowerRole ctrl
                | CmdGetAlternateModes -> handleGetAlternateModes ctrl
                | CmdGetCamSupported -> handleGetCamSupported ctrl
                | CmdGetCurrentCam -> handleGetCurrentCam ctrl
                | CmdSetNewCam -> handleSetNewCam ctrl
                | CmdGetPdos -> handleGetPdos ctrl
                | CmdGetCableProperty -> handleGetCableProperty ctrl
                | CmdGetConnectorStatus -> handleGetConnectorStatus ctrl
                | CmdGetErrorStatus -> handleGetErrorStatus ()
                | _ -> completeError ErrUnrecognizedCommand

    // -----------------------------------------------------------------------
    // Public Properties
    // -----------------------------------------------------------------------

    member _.Version = version
    member _.ConnectorCount = ports.Length
    member _.MailboxLength = mailbox.Length
    member _.IrqCount = lock gate (fun () -> irqCount)
    member _.NotificationMask = lock gate (fun () -> notificationMask)
    member _.IsBusy = lock gate (fun () -> busy)
    member _.ErrorStatus = lock gate (fun () -> errorStatus)

    member _.SetIrqCallback(cb: unit -> unit) =
        lock gate (fun () -> irqCallback <- Some cb)

    member _.ClearIrqCallback() =
        lock gate (fun () -> irqCallback <- None)

    // -----------------------------------------------------------------------
    // OPM/PPM Mailbox MMIO Access
    // -----------------------------------------------------------------------

    member _.ReadByte(offset: int) : byte =
        lock gate (fun () ->
            if offset >= 0 && offset < mailbox.Length then mailbox.[offset] else 0uy)

    member _.WriteByte(offset: int, value: byte) : unit =
        lock gate (fun () ->
            // VERSION (0x00..0x01), RESERVED (0x02..0x03), CCI (0x04..0x07), MESSAGE_IN are read-only.
            if offset >= OffControl && offset < OffControl + 8 then
                mailbox.[offset] <- value
                if offset = OffControl + 7 then
                    dispatchControl (readU64Le mailbox OffControl)
            elif offset >= offMessageOut && offset < offMessageOut + messageLen then
                mailbox.[offset] <- value)

    member this.Read(offset: int, len: int) : byte[] =
        lock gate (fun () ->
            let out = Array.zeroCreate<byte> len
            for i in 0 .. len - 1 do
                let idx = offset + i
                if idx >= 0 && idx < mailbox.Length then
                    out.[i] <- mailbox.[idx]
            out)

    member _.Write(offset: int, data: byte[]) : unit =
        lock gate (fun () ->
            let mutable triggerControl = false
            for i in 0 .. data.Length - 1 do
                let idx = offset + i
                if idx >= OffControl && idx < OffControl + 8 then
                    mailbox.[idx] <- data.[i]
                    if idx = OffControl + 7 then
                        triggerControl <- true
                elif idx >= offMessageOut && idx < offMessageOut + messageLen then
                    mailbox.[idx] <- data.[i]
            if triggerControl then
                dispatchControl (readU64Le mailbox OffControl))

    member _.ReadU16(offset: int) : uint16 =
        lock gate (fun () ->
            if offset >= 0 && offset + 1 < mailbox.Length then readU16Le mailbox offset else 0us)

    member _.ReadU32(offset: int) : uint32 =
        lock gate (fun () ->
            if offset >= 0 && offset + 3 < mailbox.Length then readU32Le mailbox offset else 0u)

    member _.ReadU64(offset: int) : uint64 =
        lock gate (fun () ->
            if offset >= 0 && offset + 7 < mailbox.Length then readU64Le mailbox offset else 0UL)

    member _.WriteU64(offset: int, value: uint64) : unit =
        lock gate (fun () ->
            if offset = OffControl then
                writeU64Le mailbox OffControl value
                dispatchControl value
            elif offset >= offMessageOut && offset + 7 < offMessageOut + messageLen then
                writeU64Le mailbox offset value)

    member _.ReadCci() : uint32 =
        lock gate getCci

    member _.GetMailboxSnapshot() : byte[] =
        lock gate (fun () -> Array.copy mailbox)

    member _.ExecuteControl(ctrl: uint64) : uint32 =
        lock gate (fun () ->
            writeU64Le mailbox OffControl ctrl
            dispatchControl ctrl
            getCci ())

    // -----------------------------------------------------------------------
    // Async Tick / Pending Connector-Change Delivery
    // -----------------------------------------------------------------------

    /// Promotes the next queued connector change (if idle and no active change
    /// is awaiting ACK_CC_CI) and invokes the IRQ callback.
    member _.Tick() : unit =
        lock gate (fun () ->
            surfaceNextConnectorChange ())

    /// If a command was held busy via HoldNextCommandPending, completes it now.
    member _.CompleteHeldCommand() : unit =
        lock gate (fun () ->
            if busy then
                let ctrl = pendingControl
                pendingControl <- 0UL
                busy <- false
                dispatchControl ctrl)

    // -----------------------------------------------------------------------
    // Physical Type-C Events (Plug / Unplug / DP HPD)
    // -----------------------------------------------------------------------

    member _.Plug(connector1Based: int, cfg: PartnerConfig) : bool =
        lock gate (fun () ->
            match getPort connector1Based with
            | None -> false
            | Some p ->
                p.Connected <- true
                p.OvercurrentFault <- false
                p.PartnerType <- cfg.PartnerType
                p.PartnerUsb <- cfg.SupportsUsb
                p.PartnerAltMode <- cfg.SupportsAltMode
                p.IsProvider <- not cfg.PowerDirectionProvider
                p.IsDfp <- (cfg.PartnerType <> ConStatPartnerTypeDfp)
                p.PowerOpMode <- cfg.PowerOpMode
                p.PartnerSourcePdos <- Array.copy cfg.SourcePdos
                p.PartnerSinkPdos <- Array.copy cfg.SinkPdos
                p.PartnerAltModes <- Array.copy cfg.AltModes
                p.Cable <- Some cfg.Cable
                p.ResetAltMode()
                if cfg.PowerOpMode = ConStatOpModePd then
                    p.NegotiateContract cfg.PreferredVoltageMv
                else
                    p.NegotiatedMv <- 5000
                    p.NegotiatedMa <- 1500
                    p.Rdo <- 0u
                let mutable change = NtfyConnectChange ||| NtfyPartnerChange ||| NtfyPwrOpmodeChange ||| NtfyPowerDirChange
                if cfg.PowerOpMode = ConStatOpModePd then
                    change <- change ||| NtfyPwrLevelChange ||| NtfySupportedProviderCaps
                if cfg.SupportsAltMode then
                    change <- change ||| NtfyCamChange
                raisePortEvent p change
                true)

    member _.Unplug(connector1Based: int) : bool =
        lock gate (fun () ->
            match getPort connector1Based with
            | None -> false
            | Some p ->
                p.Connected <- false
                p.OvercurrentFault <- false
                p.PartnerType <- ConStatPartnerTypeNone
                p.PartnerUsb <- false
                p.PartnerAltMode <- false
                p.PowerOpMode <- ConStatOpModeNone
                p.PartnerSourcePdos <- [||]
                p.PartnerSinkPdos <- [||]
                p.PartnerAltModes <- [||]
                p.Cable <- None
                p.ResetAltMode()
                p.NegotiatedMv <- 0
                p.NegotiatedMa <- 0
                p.Rdo <- 0u
                raisePortEvent p (NtfyConnectChange ||| NtfyPartnerChange ||| NtfyPwrOpmodeChange)
                true)

    member _.SetHpd(connector1Based: int, asserted: bool, irqPulse: bool) : bool =
        lock gate (fun () ->
            match getPort connector1Based with
            | None -> false
            | Some p ->
                if not p.Connected || p.ActiveCam < 0 then
                    false
                else
                    p.HpdAsserted <- asserted
                    p.HpdIrq <- irqPulse
                    let change =
                        if version >= Version20 then NtfyAttention ||| NtfyCamChange
                        else NtfyCamChange
                    raisePortEvent p change
                    true)

    // -----------------------------------------------------------------------
    // Fault Injection
    // -----------------------------------------------------------------------

    /// Causes the next non-reset/cancel/ack command to fail with CCI_ERROR and
    /// latch the supplied GET_ERROR_STATUS bitmask.
    member _.InjectCommandError(errorMask: uint16) : unit =
        lock gate (fun () -> injectedCmdError <- errorMask)

    /// Holds the next non-reset/cancel/ack command in CCI_BUSY state (for CANCEL tests).
    member _.HoldNextCommandPending(hold: bool) : unit =
        lock gate (fun () -> holdNextCommand <- hold)

    /// Injects a VBUS overcurrent fault on the specified connector.
    member _.InjectOvercurrent(connector1Based: int) : bool =
        lock gate (fun () ->
            match getPort connector1Based with
            | None -> false
            | Some p ->
                p.OvercurrentFault <- true
                p.PowerOpMode <- ConStatOpModeNone
                p.NegotiatedMv <- 0
                p.NegotiatedMa <- 0
                p.Rdo <- 0u
                errorStatus <- errorStatus ||| ErrOvercurrent
                raisePortEvent p (NtfyError ||| NtfyPwrOpmodeChange ||| NtfyPwrLevelChange)
                true)

    /// Injects a USB PD Hard Reset on the specified connector.
    member _.InjectHardReset(connector1Based: int) : bool =
        lock gate (fun () ->
            match getPort connector1Based with
            | None -> false
            | Some p ->
                p.ResetAltMode()
                if p.Connected then
                    p.PowerOpMode <- ConStatOpModePd
                    p.NegotiateContract 5000
                errorStatus <- errorStatus ||| ErrHardReset
                raisePortEvent p (NtfyPdResetComplete ||| NtfyCamChange ||| NtfyPwrLevelChange ||| NtfyError)
                true)

    // -----------------------------------------------------------------------
    // Observability Helpers (for tests / Native C ABI inspection)
    // -----------------------------------------------------------------------

    member _.GetPortSnapshot(connector1Based: int) =
        lock gate (fun () ->
            getPort connector1Based
            |> Option.map (fun p ->
                {| Connected = p.Connected
                   StatusChange = p.StatusChange
                   PowerOpMode = p.PowerOpMode
                   IsProvider = p.IsProvider
                   IsDfp = p.IsDfp
                   ActiveCam = p.ActiveCam
                   DpPinAssignment = p.DpPinAssignment
                   DpConfigured = p.DpConfigured
                   DpStatusVdo = p.BuildDpStatusVdo()
                   HpdAsserted = p.HpdAsserted
                   HpdIrq = p.HpdIrq
                   NegotiatedMv = p.NegotiatedMv
                   NegotiatedMa = p.NegotiatedMa
                   Rdo = p.Rdo
                   OvercurrentFault = p.OvercurrentFault |}))

    member _.GetActiveCam(connector1Based: int) : int =
        lock gate (fun () ->
            match getPort connector1Based with
            | Some p -> p.ActiveCam
            | None -> -1)

    member _.GetDpPinAssignment(connector1Based: int) : byte =
        lock gate (fun () ->
            match getPort connector1Based with
            | Some p -> p.DpPinAssignment
            | None -> 0uy)

    member _.GetHpdState(connector1Based: int) : int =
        lock gate (fun () ->
            match getPort connector1Based with
            | Some p ->
                (if p.HpdAsserted then 1 else 0) ||| (if p.HpdIrq then 2 else 0)
            | None -> 0)

    member _.GetPowerDirection(connector1Based: int) : int =
        lock gate (fun () ->
            match getPort connector1Based with
            | Some p -> if p.IsProvider then 1 else 0
            | None -> -1)

    member _.GetDataRole(connector1Based: int) : int =
        lock gate (fun () ->
            match getPort connector1Based with
            | Some p -> if p.IsDfp then 1 else 0
            | None -> -1)

    member _.GetNegotiatedMv(connector1Based: int) : int =
        lock gate (fun () ->
            match getPort connector1Based with
            | Some p -> p.NegotiatedMv
            | None -> -1)

    member _.GetDpStatusVdo(connector1Based: int) : uint32 =
        lock gate (fun () ->
            match getPort connector1Based with
            | Some p -> p.BuildDpStatusVdo()
            | None -> 0u)
