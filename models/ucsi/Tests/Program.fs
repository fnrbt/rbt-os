module FakeUcsi.Tests.Program

open System
open FakeUcsi
open FakeUcsi.UcsiRegs

let mutable private passed = 0
let mutable private failed = 0

let private assertTrue (cond: bool) (msg: string) =
    if not cond then failwith msg

let private assertEq<'T when 'T : equality> (expected: 'T) (actual: 'T) (msg: string) =
    if expected <> actual then
        failwith (sprintf "%s (expected=%A, actual=%A)" msg expected actual)

let private runTest (name: string) (fn: unit -> unit) =
    try
        fn ()
        passed <- passed + 1
        printfn "  [PASS] %s" name
    with ex ->
        failed <- failed + 1
        printfn "  [FAIL] %s: %s" name ex.Message

// ---------------------------------------------------------------------------
// UCSI OPM control builders (mirrors Linux drivers/usb/typec/ucsi/ucsi.c)
// ---------------------------------------------------------------------------

let private cmdPpmReset = uint64 CmdPpmReset
let private cmdCancel = uint64 CmdCancel

/// Raw CONTROL bit 23, encoded per version like ucsi_reset_connector().
let private cmdConnectorReset (con: int) (bit23: bool) =
    uint64 CmdConnectorReset
    ||| ((uint64 (con &&& 0x7F)) <<< 16)
    ||| (if bit23 then ConnectorResetData else 0UL)

let private cmdAckCcCi (ackCi: bool) (ackCc: bool) =
    uint64 CmdAckCcCi
    ||| (if ackCi then AckConnectorChange else 0UL)
    ||| (if ackCc then AckCommandComplete else 0UL)

let private cmdSetNtfy (mask: uint16) =
    uint64 CmdSetNotificationEnable ||| ((uint64 mask) <<< 16)

let private cmdGetCapability = uint64 CmdGetCapability

let private cmdGetConCap (con: int) =
    uint64 CmdGetConnectorCapability ||| ((uint64 (con &&& 0x7F)) <<< 16)

let private cmdSetUom (con: int) (role: byte) =
    uint64 CmdSetUom ||| ((uint64 (con &&& 0x7F)) <<< 16) ||| ((uint64 role) <<< 23)

let private cmdSetUor (con: int) (role: byte) =
    uint64 CmdSetUor ||| ((uint64 (con &&& 0x7F)) <<< 16) ||| ((uint64 role) <<< 23)

let private cmdSetPdm (con: int) (role: byte) =
    uint64 CmdSetPdm ||| ((uint64 (con &&& 0x7F)) <<< 16) ||| ((uint64 role) <<< 23)

let private cmdSetPdr (con: int) (role: byte) =
    uint64 CmdSetPdr ||| ((uint64 (con &&& 0x7F)) <<< 16) ||| ((uint64 role) <<< 23)

let private cmdGetAltModes (recipient: byte) (con: int) (offset: int) (numModes: int) =
    uint64 CmdGetAlternateModes
    ||| ((uint64 recipient) <<< 16)
    ||| ((uint64 (con &&& 0x7F)) <<< 24)
    ||| ((uint64 (offset &&& 0xFF)) <<< 32)
    ||| ((uint64 ((numModes - 1) &&& 0x3)) <<< 40)

let private cmdGetCamSupported (con: int) =
    uint64 CmdGetCamSupported ||| ((uint64 (con &&& 0x7F)) <<< 16)

let private cmdGetCurrentCam (con: int) =
    uint64 CmdGetCurrentCam ||| ((uint64 (con &&& 0x7F)) <<< 16)

let private cmdSetNewCam (con: int) (enter: bool) (camIdx: int) (amSpecific: uint32) =
    uint64 CmdSetNewCam
    ||| ((uint64 (con &&& 0x7F)) <<< 16)
    ||| (if enter then (1UL <<< 23) else 0UL)
    ||| ((uint64 (camIdx &&& 0xFF)) <<< 24)
    ||| ((uint64 amSpecific) <<< 32)

let private cmdGetPdos (con: int) (partner: bool) (offset: int) (numPdos: int) (source: bool) =
    uint64 CmdGetPdos
    ||| ((uint64 (con &&& 0x7F)) <<< 16)
    ||| (if partner then (1UL <<< 23) else 0UL)
    ||| ((uint64 (offset &&& 0xFF)) <<< 24)
    ||| ((uint64 ((numPdos - 1) &&& 0x3)) <<< 32)
    ||| (if source then (1UL <<< 34) else 0UL)

let private cmdGetCableProp (con: int) =
    uint64 CmdGetCableProperty ||| ((uint64 (con &&& 0x7F)) <<< 16)

let private cmdGetConStatus (con: int) =
    uint64 CmdGetConnectorStatus ||| ((uint64 (con &&& 0x7F)) <<< 16)

let private cmdGetErrorStatus = uint64 CmdGetErrorStatus

let private readMsgIn (ctrl: UcsiController) (len: int) =
    ctrl.Read(OffMessageIn, len)

let private allNotifications =
    NtfyCmdComplete
    ||| NtfyExtSupplyChange
    ||| NtfyPwrOpmodeChange
    ||| NtfyAttention
    ||| NtfySupportedProviderCaps
    ||| NtfyPwrLevelChange
    ||| NtfyPdResetComplete
    ||| NtfyCamChange
    ||| NtfyBatteryChargingChange
    ||| NtfyPartnerChange
    ||| NtfyPowerDirChange
    ||| NtfySinkPathStatusChange
    ||| NtfyConnectChange
    ||| NtfyError

let private initController (version: uint16) (ports: int) =
    let ctrl = UcsiController(version, ports)
    let mutable irqs = 0
    ctrl.SetIrqCallback(fun () -> irqs <- irqs + 1)
    let cciReset = ctrl.ExecuteControl(cmdPpmReset)
    assertEq CciResetComplete cciReset "PPM_RESET must assert RESET_COMPLETE"
    let cciNtfy = ctrl.ExecuteControl(cmdSetNtfy allNotifications)
    assertTrue ((cciNtfy &&& CciCommandComplete) <> 0u) "SET_NOTIFICATION_ENABLE must complete"
    ctrl, (fun () -> irqs)

[<EntryPoint>]
let main _argv =
    printfn "=== FakeUcsi Behavioral Tests ==="

    // 1. Mailbox layout & versions
    runTest "UCSI 1.2 48-byte mailbox layout and UCSI 1.2 / 2.0 versions" (fun () ->
        let c12 = UcsiController(Version12, 2)
        let snap12 = c12.GetMailboxSnapshot()
        assertEq MailboxSize snap12.Length "Mailbox must be 48 bytes"
        assertEq Version12 (c12.ReadU16 OffVersion) "Version 1.2 BCD"
        assertEq 0us (c12.ReadU16 OffReserved) "Reserved field must be 0"
        // VERSION and CCI must be read-only
        c12.WriteByte(OffVersion, 0xFFuy)
        c12.WriteByte(OffCci, 0xAAuy)
        assertEq Version12 (c12.ReadU16 OffVersion) "VERSION must remain read-only"
        assertEq 0u (c12.ReadU32 OffCci) "CCI must remain read-only"

        // MESSAGE_OUT is read/write
        let payload = [| 1uy; 2uy; 3uy; 4uy; 5uy; 6uy; 7uy; 8uy |]
        c12.Write(OffMessageOut, payload)
        assertEq payload (c12.Read(OffMessageOut, 8)) "MESSAGE_OUT round-trip"

        let c20 = UcsiController(Version20, 4)
        assertEq Version20 (c20.ReadU16 OffVersion) "Version 2.0 BCD"
        assertEq 4 c20.ConnectorCount "4-port controller")

    // 2. PPM_RESET & CANCEL
    runTest "PPM_RESET clears notifications, errors, and triggers IRQ" (fun () ->
        let ctrl, getIrqs = initController Version20 2
        assertTrue (getIrqs () >= 1) "PPM_RESET must raise IRQ"
        ctrl.InjectCommandError ErrCcCommError
        let errCci = ctrl.ExecuteControl(cmdGetCapability)
        assertTrue ((errCci &&& CciError) <> 0u) "Injected error expected"
        assertEq ErrCcCommError ctrl.ErrorStatus "Error latched before reset"

        let rstCci = ctrl.ExecuteControl(cmdPpmReset)
        assertEq CciResetComplete rstCci "RESET_COMPLETE set"
        assertEq 0us ctrl.NotificationMask "Notification mask cleared"
        assertEq ErrNone ctrl.ErrorStatus "Error status cleared"
        assertTrue (not ctrl.IsBusy) "Not busy after reset")

    runTest "CANCEL cancels held in-flight command and works when idle" (fun () ->
        let ctrl, _ = initController Version12 2
        // Idle cancel
        let idleCci = ctrl.ExecuteControl(cmdCancel)
        assertTrue ((idleCci &&& CciCancelComplete) <> 0u) "Idle CANCEL sets CANCEL_COMPLETE"
        assertTrue ((idleCci &&& CciCommandComplete) <> 0u) "Idle CANCEL sets COMMAND_COMPLETE"

        // Busy cancel
        ctrl.HoldNextCommandPending(true)
        let busyCci = ctrl.ExecuteControl(cmdGetCapability)
        assertTrue ((busyCci &&& CciBusy) <> 0u) "Held command must set CCI_BUSY"
        assertTrue ctrl.IsBusy "Controller reports busy"
        let cancelCci = ctrl.ExecuteControl(cmdCancel)
        assertTrue ((cancelCci &&& CciCancelComplete) <> 0u) "CANCEL completes busy command"
        assertTrue (not ctrl.IsBusy) "Busy cleared after CANCEL")

    // 3. GET_CAPABILITY & GET_CONNECTOR_CAPABILITY
    runTest "GET_CAPABILITY returns PD 3.0, Type-C 1.3, BC 1.2, features, and port count" (fun () ->
        let ctrl, _ = initController Version12 3
        let cci = ctrl.ExecuteControl(cmdGetCapability)
        assertTrue ((cci &&& CciCommandComplete) <> 0u) "COMMAND_COMPLETE"
        assertEq 16 (cciDataLength cci) "GET_CAPABILITY length = 16"
        let m = readMsgIn ctrl 16
        let attrs = readU32Le m 0
        assertTrue ((attrs &&& CapAttrUsbPd) <> 0u) "USB PD supported"
        assertTrue ((attrs &&& CapAttrBatteryCharging) <> 0u) "BC supported"
        assertTrue ((attrs &&& CapAttrTypeCCurrent) <> 0u) "Type-C current supported"
        assertEq 3uy m.[4] "bNumConnectors = 3"
        let feats = uint32 m.[5] ||| (uint32 m.[6] <<< 8) ||| (uint32 m.[7] <<< 16)
        assertTrue ((feats &&& CapFeatAltModeDetails) <> 0u) "Alt-mode details supported"
        assertTrue ((feats &&& CapFeatPdoDetails) <> 0u) "PDO details supported"
        assertTrue ((feats &&& CapFeatCableDetails) <> 0u) "Cable details supported"
        assertEq 1uy m.[8] "bNumAltModes = 1"
        assertEq 0x0120us (readU16Le m 10) "bcdBCVersion = 1.2"
        assertEq 0x0300us (readU16Le m 12) "bcdPDVersion = 3.0"
        assertEq 0x0130us (readU16Le m 14) "bcdTypeCVersion = 1.3")

    runTest "GET_CONNECTOR_CAPABILITY returns 2 bytes in UCSI 1.2 and 4 bytes in UCSI 2.0, both with swaps" (fun () ->
        let c12, _ = initController Version12 2
        let cci12 = c12.ExecuteControl(cmdGetConCap 1)
        assertEq 2 (cciDataLength cci12) "UCSI 1.2 length = 2"
        let m12 = readMsgIn c12 2
        assertTrue ((m12.[0] &&& ConCapOpDrp) <> 0uy) "DRP supported"
        assertTrue ((m12.[0] &&& ConCapOpAltMode) <> 0uy) "Alt-Mode supported"
        assertTrue ((m12.[1] &&& ConCapFlagProvider) <> 0uy) "Provider supported"
        assertTrue ((m12.[1] &&& ConCapFlagConsumer) <> 0uy) "Consumer supported"
        // Linux: UCSI_CONCAP_SWAP_TO_*_V1_1, bits 10-13
        assertEq 0x3Cuy (m12.[1] &&& 0xFCuy) "Swap capabilities reported since UCSI 1.1"

        let c20, _ = initController Version20 2
        let cci20 = c20.ExecuteControl(cmdGetConCap 2)
        assertEq 4 (cciDataLength cci20) "UCSI 2.0 length = 4"
        let m20 = readMsgIn c20 4
        assertTrue ((m20.[1] &&& ConCapFlagSwapToDfp) <> 0uy) "Swap to DFP"
        assertTrue ((m20.[1] &&& ConCapFlagSwapToUfp) <> 0uy) "Swap to UFP"
        assertTrue ((m20.[1] &&& ConCapFlagSwapToSrc) <> 0uy) "Swap to SRC"
        assertTrue ((m20.[1] &&& ConCapFlagSwapToSnk) <> 0uy) "Swap to SNK"

        // Out-of-range connector
        let badCci = c20.ExecuteControl(cmdGetConCap 9)
        assertTrue ((badCci &&& CciError) <> 0u) "Invalid connector sets ERROR"
        ignore (c20.ExecuteControl(cmdGetErrorStatus))
        assertEq ErrNonExistentConnector (readU16Le (readMsgIn c20 16) 0) "ErrNonExistentConnector")

    // 4. Notification gating
    runTest "SET_NOTIFICATION_ENABLE suppresses IRQs when masked" (fun () ->
        let ctrl = UcsiController(Version12, 2)
        let mutable irqs = 0
        ctrl.SetIrqCallback(fun () -> irqs <- irqs + 1)
        ignore (ctrl.ExecuteControl(cmdPpmReset))
        let afterReset = irqs
        // Notifications are disabled after PPM_RESET
        assertTrue (ctrl.Plug(1, PartnerConfig.DefaultPdDock)) "Plug port 1"
        assertEq afterReset irqs "No IRQ when notifications disabled"
        assertEq 0 (cciConnector (ctrl.ReadCci())) "CCI connector change stays 0 when disabled"
        // Status is still readable via GET_CONNECTOR_STATUS
        ignore (ctrl.ExecuteControl(cmdGetConStatus 1))
        let m = readMsgIn ctrl 9
        assertTrue ((readU16Le m 0 &&& NtfyConnectChange) <> 0us) "Connect change latched"
        assertTrue ((readU16Le m 2 &&& ConStatConnected) <> 0us) "Port reports connected")

    // 5. Plug/unplug + multi-port async queue + ACK_CC_CI handshake
    runTest "Multi-port plug/unplug triggers async CCI connector change, IRQ, and ACK_CC_CI handshake" (fun () ->
        let ctrl, getIrqs = initController Version20 2
        // Clear pending command complete from init
        ignore (ctrl.ExecuteControl(cmdAckCcCi false true))
        let beforePlug = getIrqs ()

        assertTrue (ctrl.Plug(1, PartnerConfig.DefaultPdDock)) "Plug dock on port 1"
        assertEq (beforePlug + 1) (getIrqs ()) "Plug on port 1 fires IRQ"
        assertEq 1 (cciConnector (ctrl.ReadCci())) "CCI signals connector 1"

        // Second port plugged while port 1 change is still unacknowledged -> queued
        assertTrue (ctrl.Plug(2, PartnerConfig.DefaultDpMonitor)) "Plug monitor on port 2"
        assertEq 1 (cciConnector (ctrl.ReadCci())) "Port 1 stays active until ACK_CC_CI"

        // Read port 1 status
        let stCci = ctrl.ExecuteControl(cmdGetConStatus 1)
        assertEq 16 (cciDataLength stCci) "UCSI 2.0 status len = 16"
        assertEq 1 (cciConnector stCci) "CCI retains connector 1 until ACK"
        let s1 = readMsgIn ctrl 16
        assertTrue ((readU16Le s1 0 &&& NtfyConnectChange) <> 0us) "Connect change bit set"
        let flags1 = readU16Le s1 2
        assertTrue ((flags1 &&& ConStatConnected) <> 0us) "Port 1 connected"
        assertEq ConStatOpModePd (flags1 &&& 0x7us) "PD mode"
        assertEq 0us (flags1 &&& ConStatPowerDirProvider) "Sink when dock provides power"
        assertTrue ((flags1 &&& ConStatPartnerFlagUsb) <> 0us) "Partner USB flag"
        assertTrue ((flags1 &&& ConStatPartnerFlagAltMode) <> 0us) "Partner Alt-Mode flag"
        // struct ucsi_connector status bit 87 (UCSI_CONSTAT_SINK_PATH_STATUS_V2_0)
        assertEq 0x80uy s1.[10] "UCSI 2.0 sink path enabled = bit 87, normal orientation = bit 86 clear"
        assertEq 0uy s1.[8] "Nothing but BC status in byte 8"
        // Preferred 20V contract negotiated -> RDO object position 4
        let rdo = readU32Le s1 4
        assertEq 4u ((rdo >>> 28) &&& 0x7u) "RDO selects PDO 4 (20V)"
        assertEq 20000 (ctrl.GetNegotiatedMv 1) "Negotiated 20V"

        // ACK_CC_CI clears port 1 change and returns ACK_COMMAND
        let ack1 = ctrl.ExecuteControl(cmdAckCcCi true true)
        assertTrue ((ack1 &&& CciAckCommand) <> 0u) "ACK_CC_CI asserts ACK_COMMAND"
        assertEq 0 (cciConnector ack1) "Connector 1 cleared"

        // Tick promotes queued port 2 change
        let beforeTick = getIrqs ()
        ctrl.Tick()
        assertEq (beforeTick + 1) (getIrqs ()) "Tick fires IRQ for queued port 2"
        assertEq 2 (cciConnector (ctrl.ReadCci())) "CCI now signals connector 2"
        ignore (ctrl.ExecuteControl(cmdAckCcCi true true))

        // Unplug port 1
        assertTrue (ctrl.Unplug(1)) "Unplug port 1"
        assertEq 1 (cciConnector (ctrl.ReadCci())) "Unplug raises connector 1 change"
        ignore (ctrl.ExecuteControl(cmdGetConStatus 1))
        let unpFlags = readU16Le (readMsgIn ctrl 16) 2
        assertEq 0us (unpFlags &&& ConStatConnected) "Port 1 disconnected"
        assertEq ConStatOpModeNone (unpFlags &&& 0x7us) "No power op mode"
        assertEq 0 (ctrl.GetNegotiatedMv 1) "0 mV when unplugged"
        ignore (ctrl.ExecuteControl(cmdAckCcCi true true))
        // After ACK, StatusChange is cleared
        ignore (ctrl.ExecuteControl(cmdGetConStatus 1))
        assertEq 0us (readU16Le (readMsgIn ctrl 16) 0) "StatusChange cleared after ACK")

    // 6. GET_PDOS (5V/9V/15V/20V)
    runTest "GET_PDOS returns exact 5V/9V/15V/20V fixed supply PDOs with pagination" (fun () ->
        let ctrl, _ = initController Version12 2
        assertTrue (ctrl.Plug(1, PartnerConfig.DefaultPdDock)) "Plug dock"
        ignore (ctrl.ExecuteControl(cmdAckCcCi true true))

        // Partner Source PDOs: all 4 in one call
        let cciAll = ctrl.ExecuteControl(cmdGetPdos 1 true 0 4 true)
        assertEq 16 (cciDataLength cciAll) "4 PDOs = 16 bytes"
        let buf = readMsgIn ctrl 16
        let p0 = readU32Le buf 0
        let p1 = readU32Le buf 4
        let p2 = readU32Le buf 8
        let p3 = readU32Le buf 12
        assertEq 5000 (pdoVoltageMv p0) "PDO 0 voltage = 5V"
        assertEq 3000 (pdoCurrentMa p0) "PDO 0 current = 3.0A"
        assertEq 9000 (pdoVoltageMv p1) "PDO 1 voltage = 9V"
        assertEq 3000 (pdoCurrentMa p1) "PDO 1 current = 3.0A"
        assertEq 15000 (pdoVoltageMv p2) "PDO 2 voltage = 15V"
        assertEq 3000 (pdoCurrentMa p2) "PDO 2 current = 3.0A"
        assertEq 20000 (pdoVoltageMv p3) "PDO 3 voltage = 20V"
        assertEq 3250 (pdoCurrentMa p3) "PDO 3 current = 3.25A"

        // Local Sink PDOs paginated at offset 2, count 2
        let cciPage = ctrl.ExecuteControl(cmdGetPdos 1 false 2 2 false)
        assertEq 8 (cciDataLength cciPage) "2 PDOs = 8 bytes"
        let pg = readMsgIn ctrl 8
        assertEq 15000 (pdoVoltageMv (readU32Le pg 0)) "Paginated PDO 2 = 15V"
        assertEq 20000 (pdoVoltageMv (readU32Le pg 4)) "Paginated PDO 3 = 20V"

        // Offset past end returns 0 bytes
        let cciEnd = ctrl.ExecuteControl(cmdGetPdos 1 false 4 2 true)
        assertEq 0 (cciDataLength cciEnd) "Offset past end = 0 bytes")

    // 7. DisplayPort Alt-Mode (SVID = 0xFF01, pin assignments C/D/E) + HPD
    runTest "DisplayPort Alt-Mode discovery, C/D/E pin negotiation, exit, and HPD notifications" (fun () ->
        let ctrl, getIrqs = initController Version20 2
        assertTrue (ctrl.Plug(1, PartnerConfig.DefaultDpMonitor)) "Plug DP monitor"
        ignore (ctrl.ExecuteControl(cmdAckCcCi true true))

        // Connector alt modes
        let amCci = ctrl.ExecuteControl(cmdGetAltModes AltModeRecipientConnector 1 0 2)
        assertEq 6 (cciDataLength amCci) "1 alt mode = 6 bytes"
        let amBuf = readMsgIn ctrl 6
        assertEq SvidDisplayPort (readU16Le amBuf 0) "Connector SVID = 0xFF01"
        let mid = readU32Le amBuf 2
        assertEq DpPinCDE (byte ((mid >>> 8) &&& 0xFFu)) "DFP pins C|D|E"
        assertEq DpPinCDE (byte ((mid >>> 16) &&& 0xFFu)) "UFP pins C|D|E"

        // Partner (SOP) alt modes
        let sopCci = ctrl.ExecuteControl(cmdGetAltModes AltModeRecipientSop 1 0 2)
        assertEq 6 (cciDataLength sopCci) "SOP DP alt mode = 6 bytes"
        assertEq SvidDisplayPort (readU16Le (readMsgIn ctrl 6) 0) "Partner SVID = 0xFF01"

        // CAM supported & current CAM (none initially)
        ignore (ctrl.ExecuteControl(cmdGetCamSupported 1))
        assertEq 0x01uy (readMsgIn ctrl 1).[0] "CAM 0 supported"
        ignore (ctrl.ExecuteControl(cmdGetCurrentCam 1))
        assertEq 0xFFuy (readMsgIn ctrl 1).[0] "No active CAM initially"

        // Enter DP Alt-Mode with Pin C, then D, then E (via bits 15:8 like DP Configure VDO)
        for pin in [| DpPinC; DpPinD; DpPinE |] do
            let cci = ctrl.ExecuteControl(cmdSetNewCam 1 true 0 ((uint32 pin) <<< 8))
            assertTrue ((cci &&& CciCommandComplete) <> 0u) "SET_NEW_CAM enter succeeds"
            assertEq 0 (ctrl.GetActiveCam 1) "Active CAM = 0"
            assertEq pin (ctrl.GetDpPinAssignment 1) "Selected DP pin matches"
            ignore (ctrl.ExecuteControl(cmdGetCurrentCam 1))
            assertEq 0uy (readMsgIn ctrl 1).[0] "GET_CURRENT_CAM = 0"

        // As ucsi_displayport_configure() sends it: the whole Configure VDO
        // (pin D, HBR3 signalling, UFP_U as DFP_D), or only the pin mask
        for (vdo, pin) in [| (0x0805u, DpPinD); (0x1006u, DpPinE); (uint32 DpPinC, DpPinC) |] do
            assertEq 0u (ctrl.ExecuteControl(cmdSetNewCam 1 true 0 vdo) &&& CciError) "Configure VDO accepted"
            assertEq pin (ctrl.GetDpPinAssignment 1) "Pin taken from the Configure VDO"

        // Invalid pin assignment rejected
        let badPin = ctrl.ExecuteControl(cmdSetNewCam 1 true 0 0x40u)
        assertTrue ((badPin &&& CciError) <> 0u) "Unsupported pin fails"
        ignore (ctrl.ExecuteControl(cmdGetErrorStatus))
        assertEq ErrInvalidParams (readU16Le (readMsgIn ctrl 16) 0) "ErrInvalidParams"

        // HPD assert + IRQ_HPD pulse + deassert
        ignore (ctrl.ExecuteControl(cmdAckCcCi true true))
        let beforeHpd = getIrqs ()
        assertTrue (ctrl.SetHpd(1, true, true)) "SetHpd asserted + IRQ_HPD"
        assertEq (beforeHpd + 1) (getIrqs ()) "HPD triggers IRQ"
        let vdo = ctrl.GetDpStatusVdo 1
        assertTrue ((vdo &&& DpStatusEnabled) <> 0u) "DP enabled"
        assertTrue ((vdo &&& DpStatusHpdState) <> 0u) "HPD asserted bit set"
        assertTrue ((vdo &&& DpStatusIrqHpd) <> 0u) "IRQ_HPD bit set"
        ignore (ctrl.ExecuteControl(cmdGetConStatus 1))
        let hpdChg = readU16Le (readMsgIn ctrl 16) 0
        assertTrue ((hpdChg &&& NtfyAttention) <> 0us) "UCSI 2.0 Attention set on HPD"
        assertTrue ((hpdChg &&& NtfyCamChange) <> 0us) "CAM change set on HPD"
        ignore (ctrl.ExecuteControl(cmdAckCcCi true true))
        assertTrue (ctrl.SetHpd(1, false, false)) "HPD deassert"
        assertEq 0u (ctrl.GetDpStatusVdo 1 &&& (DpStatusHpdState ||| DpStatusIrqHpd)) "HPD cleared"

        // Exit DP Alt-Mode
        ignore (ctrl.ExecuteControl(cmdSetNewCam 1 false 0 0u))
        assertEq -1 (ctrl.GetActiveCam 1) "Exited DP Alt-Mode"
        assertEq 0uy (ctrl.GetDpPinAssignment 1) "Pin cleared"
        ignore (ctrl.ExecuteControl(cmdGetCurrentCam 1))
        assertEq 0xFFuy (readMsgIn ctrl 1).[0] "GET_CURRENT_CAM = 0xFF after exit")

    // 8. Data & Power Role Swaps
    runTest "SET_UOR/SET_UOM and SET_PDR/SET_PDM swap data and power roles" (fun () ->
        let ctrl, _ = initController Version12 2
        assertTrue (ctrl.Plug(1, PartnerConfig.DefaultPdDock)) "Plug dock"
        ignore (ctrl.ExecuteControl(cmdAckCcCi true true))

        // Initial: DFP (1), Sink/Consumer (0)
        assertEq 1 (ctrl.GetDataRole 1) "Initial data role = DFP"
        assertEq 0 (ctrl.GetPowerDirection 1) "Initial power role = Sink"

        // Data role swap to UFP via SET_UOR
        let cciUor = ctrl.ExecuteControl(cmdSetUor 1 (UorUfp ||| UorAcceptDrSwap))
        assertTrue ((cciUor &&& CciCommandComplete) <> 0u) "SET_UOR succeeds"
        assertEq 0 (ctrl.GetDataRole 1) "Swapped to UFP"
        ignore (ctrl.ExecuteControl(cmdGetConStatus 1))
        let flagsAfterUor = readU16Le (readMsgIn ctrl 9) 2
        assertEq ConStatPartnerTypeDfp ((flagsAfterUor >>> ConStatPartnerTypeShift) &&& 0x7us) "Partner becomes DFP"
        assertTrue ((readU16Le (readMsgIn ctrl 9) 0 &&& NtfyPartnerChange) <> 0us) "PARTNER_CHANGE set"

        // Swap back to DFP via SET_UOM
        ignore (ctrl.ExecuteControl(cmdSetUom 1 UorDfp))
        assertEq 1 (ctrl.GetDataRole 1) "Swapped back to DFP via SET_UOM"

        // Power role swap to Source/Provider via SET_PDR
        let cciPdr = ctrl.ExecuteControl(cmdSetPdr 1 (PdrProvider ||| PdrAcceptPrSwap))
        assertTrue ((cciPdr &&& CciCommandComplete) <> 0u) "SET_PDR succeeds"
        assertEq 1 (ctrl.GetPowerDirection 1) "Swapped to Source/Provider"
        ignore (ctrl.ExecuteControl(cmdGetConStatus 1))
        let flagsAfterPdr = readU16Le (readMsgIn ctrl 9) 2
        assertTrue ((flagsAfterPdr &&& ConStatPowerDirProvider) <> 0us) "Provider bit set"
        assertTrue ((readU16Le (readMsgIn ctrl 9) 0 &&& NtfyPowerDirChange) <> 0us) "POWER_DIR_CHANGE set"

        // Swap back to Sink/Consumer via SET_PDM
        ignore (ctrl.ExecuteControl(cmdSetPdm 1 PdrConsumer))
        assertEq 0 (ctrl.GetPowerDirection 1) "Swapped back to Sink via SET_PDM"
        assertEq 20000 (ctrl.GetNegotiatedMv 1) "Re-negotiated 20V sink contract")

    // 9. GET_CABLE_PROPERTY
    runTest "GET_CABLE_PROPERTY reports passive 3A USB 3.2 and active 5A USB4 cables" (fun () ->
        let ctrl, _ = initController Version20 2
        // Unplugged -> 0 bytes
        let emptyCci = ctrl.ExecuteControl(cmdGetCableProp 1)
        assertEq 0 (cciDataLength emptyCci) "No cable when unplugged"

        // Passive 3A 10Gbps cable
        assertTrue (ctrl.Plug(1, PartnerConfig.DefaultPdDock)) "Plug dock"
        let cci1 = ctrl.ExecuteControl(cmdGetCableProp 1)
        assertEq 5 (cciDataLength cci1) "Cable property = 5 bytes"
        let p1 = readMsgIn ctrl 5
        assertEq (makeCableSpeed 10us 3) (readU16Le p1 0) "10 Gbps cable speed"
        assertEq 60uy p1.[2] "3A = 60 * 50mA"
        assertTrue ((p1.[3] &&& CableFlagVbus) <> 0uy) "VBUS in cable"
        assertEq 0uy (p1.[3] &&& CableFlagActive) "Passive cable"
        assertEq CablePlugTypeC (p1.[3] &&& 0x18uy) "Type-C plug"
        assertTrue ((p1.[3] &&& CableFlagModeSupport) <> 0uy) "Mode support"
        assertEq 1uy p1.[4] "Latency 1"

        // Active 5A 40Gbps cable
        assertTrue (ctrl.Plug(2, PartnerConfig.DefaultDpMonitor)) "Plug DP monitor"
        let cci2 = ctrl.ExecuteControl(cmdGetCableProp 2)
        assertEq 5 (cciDataLength cci2) "Cable property = 5 bytes"
        let p2 = readMsgIn ctrl 5
        assertEq (makeCableSpeed 40us 3) (readU16Le p2 0) "40 Gbps cable speed"
        assertEq 100uy p2.[2] "5A = 100 * 50mA"
        assertTrue ((p2.[3] &&& CableFlagActive) <> 0uy) "Active cable"
        assertTrue ((p2.[3] &&& CableFlagConfigurableDir) <> 0uy) "Configurable direction")

    // 10. CONNECTOR_RESET.  Linux ucsi_reset_connector(): before 2.0 there is no
    // data reset and bit 23 is not sent; from 2.0 on bit 23 = data reset.
    runTest "CONNECTOR_RESET: UCSI 2.0 bit 23 selects a data reset, clear is a hard reset" (fun () ->
        let ctrl, _ = initController Version20 2
        assertTrue (ctrl.Plug(1, PartnerConfig.DefaultPdDock)) "Plug dock (20V)"
        ignore (ctrl.ExecuteControl(cmdSetNewCam 1 true 0 (uint32 DpPinD <<< 8)))
        assertEq 0 (ctrl.GetActiveCam 1) "DP active"

        ignore (ctrl.ExecuteControl(cmdConnectorReset 1 true))
        assertEq -1 (ctrl.GetActiveCam 1) "Data reset exited alt-mode"
        assertEq 20000 (ctrl.GetNegotiatedMv 1) "Data reset kept 20V contract"

        ignore (ctrl.ExecuteControl(cmdSetNewCam 1 true 0 (uint32 DpPinE <<< 8)))
        ignore (ctrl.ExecuteControl(cmdConnectorReset 1 false))
        assertEq -1 (ctrl.GetActiveCam 1) "Hard reset exited alt-mode"
        assertEq 5000 (ctrl.GetNegotiatedMv 1) "Hard reset renegotiated 5V"
        ignore (ctrl.ExecuteControl(cmdGetConStatus 1))
        assertTrue ((readU16Le (readMsgIn ctrl 9) 0 &&& NtfyPdResetComplete) <> 0us) "PD_RESET_COMPLETE set")

    runTest "CONNECTOR_RESET: UCSI 1.2 has only the hard reset" (fun () ->
        for bit23 in [| false; true |] do
            let ctrl, _ = initController Version12 2
            assertTrue (ctrl.Plug(1, PartnerConfig.DefaultPdDock)) "Plug dock (20V)"
            ignore (ctrl.ExecuteControl(cmdConnectorReset 1 bit23))
            assertEq 5000 (ctrl.GetNegotiatedMv 1) "Reset renegotiated 5V")

    // 11. Fault injection & GET_ERROR_STATUS recovery
    runTest "Fault injection: command error, unknown command, overcurrent, hard reset, and recovery" (fun () ->
        let ctrl, getIrqs = initController Version20 2
        assertTrue (ctrl.Plug(1, PartnerConfig.DefaultPdDock)) "Plug dock"
        ignore (ctrl.ExecuteControl(cmdSetNewCam 1 true 0 (uint32 DpPinC <<< 8)))
        ignore (ctrl.ExecuteControl(cmdAckCcCi true true))

        // Injected command error
        ctrl.InjectCommandError ErrContractNegotiation
        let errCci = ctrl.ExecuteControl(cmdGetCapability)
        assertTrue ((errCci &&& CciError) <> 0u) "Injected cmd error sets CCI_ERROR"
        let getErrCci = ctrl.ExecuteControl(cmdGetErrorStatus)
        assertEq 16 (cciDataLength getErrCci) "GET_ERROR_STATUS = 16 bytes"
        assertEq ErrContractNegotiation (readU16Le (readMsgIn ctrl 16) 0) "Returned ErrContractNegotiation"
        // Cleared after reading
        ignore (ctrl.ExecuteControl(cmdGetErrorStatus))
        assertEq ErrNone (readU16Le (readMsgIn ctrl 16) 0) "Error status cleared after read"

        // Unrecognized command
        let unkCci = ctrl.ExecuteControl(0x0000_0000_0000_00FEUL)
        assertTrue ((unkCci &&& CciError) <> 0u) "Unknown cmd sets CCI_ERROR"
        ignore (ctrl.ExecuteControl(cmdGetErrorStatus))
        assertEq ErrUnrecognizedCommand (readU16Le (readMsgIn ctrl 16) 0) "ErrUnrecognizedCommand"

        // Overcurrent fault
        ignore (ctrl.ExecuteControl(cmdAckCcCi true true))
        let beforeOc = getIrqs ()
        assertTrue (ctrl.InjectOvercurrent 1) "Inject overcurrent"
        assertEq (beforeOc + 1) (getIrqs ()) "Overcurrent triggers IRQ"
        assertEq 0 (ctrl.GetNegotiatedMv 1) "Overcurrent drops VBUS"
        ignore (ctrl.ExecuteControl(cmdGetConStatus 1))
        assertTrue ((readU16Le (readMsgIn ctrl 16) 0 &&& NtfyError) <> 0us) "StatusChange ERROR set"
        ignore (ctrl.ExecuteControl(cmdGetErrorStatus))
        assertEq ErrOvercurrent (readU16Le (readMsgIn ctrl 16) 0) "ErrOvercurrent reported"
        // Refuses swap to Provider while overcurrent fault active
        let refuseCci = ctrl.ExecuteControl(cmdSetPdr 1 PdrProvider)
        assertTrue ((refuseCci &&& CciError) <> 0u) "Cannot become source during overcurrent"
        ignore (ctrl.ExecuteControl(cmdGetErrorStatus))
        // Recover via hard CONNECTOR_RESET
        ignore (ctrl.ExecuteControl(cmdConnectorReset 1 false))
        assertEq 5000 (ctrl.GetNegotiatedMv 1) "5V restored after hard reset recovery"

        // Hard reset fault injection
        ignore (ctrl.ExecuteControl(cmdSetNewCam 1 true 0 (uint32 DpPinD <<< 8)))
        ignore (ctrl.ExecuteControl(cmdAckCcCi true true))
        assertTrue (ctrl.InjectHardReset 1) "Inject hard reset"
        assertEq -1 (ctrl.GetActiveCam 1) "Hard reset exited DP alt-mode"
        assertEq 5000 (ctrl.GetNegotiatedMv 1) "Hard reset dropped contract to 5V"
        ignore (ctrl.ExecuteControl(cmdGetErrorStatus))
        assertEq ErrHardReset (readU16Le (readMsgIn ctrl 16) 0) "ErrHardReset reported"
        ignore (ctrl.ExecuteControl(cmdGetErrorStatus))
        assertEq ErrNone (readU16Le (readMsgIn ctrl 16) 0) "Error latch clear after recovery")

    // 12. Raw byte-by-byte MMIO CONTROL write execution
    runTest "Raw MMIO byte-wise and qword CONTROL writes trigger command execution" (fun () ->
        let ctrl = UcsiController(Version12, 2)
        // Write PPM_RESET one byte at a time (0x08..0x0F)
        let bytes = BitConverter.GetBytes(cmdPpmReset)
        for i in 0 .. 6 do
            ctrl.WriteByte(OffControl + i, bytes.[i])
            assertEq 0u (ctrl.ReadU32 OffCci) "Command must not execute before byte 0x0F"
        ctrl.WriteByte(OffControl + 7, bytes.[7])
        assertEq CciResetComplete (ctrl.ReadU32 OffCci) "Command executes when byte 0x0F is written"

        // Full 64-bit write of GET_CAPABILITY at offset 0x08
        ctrl.WriteU64(OffControl, cmdGetCapability)
        assertTrue ((ctrl.ReadU32 OffCci &&& CciCommandComplete) <> 0u) "qword write executes command"
        assertEq 16 (cciDataLength (ctrl.ReadU32 OffCci)) "GET_CAPABILITY returned 16 bytes")

    // 13. Changes caused by a command are reported once the OPM acknowledged it
    // (ucsi_dr_swap / ucsi_pr_swap wait for this event, or fail after 5 s).
    runTest "Role swaps, resets and alternate mode changes raise a connector change after the ACK" (fun () ->
        let cases =
            [| "SET_UOR", cmdSetUor 1 (UorUfp ||| UorAcceptDrSwap), NtfyPartnerChange
               "SET_PDR", cmdSetPdr 1 (PdrProvider ||| PdrAcceptPrSwap), NtfyPowerDirChange
               "SET_NEW_CAM", cmdSetNewCam 1 true 0 (uint32 DpPinC), NtfyCamChange
               "CONNECTOR_RESET", cmdConnectorReset 1 false, NtfyPdResetComplete |]
        for (name, cmd, bit) in cases do
            let ctrl, getIrqs = initController Version20 2
            ignore (ctrl.ExecuteControl(cmdAckCcCi false true))
            assertTrue (ctrl.Plug(1, PartnerConfig.DefaultPdDock)) "Plug dock"
            ignore (ctrl.ExecuteControl(cmdGetConStatus 1))
            ignore (ctrl.ExecuteControl(cmdAckCcCi true true))
            let cci = ctrl.ExecuteControl cmd
            assertEq 0u (cci &&& CciError) (name + " accepted")
            ctrl.Tick()
            assertEq cci (ctrl.ReadCci()) (name + ": completion must survive until its ACK")
            ignore (ctrl.ExecuteControl(cmdAckCcCi false true))
            let before = getIrqs ()
            ctrl.Tick()
            assertEq (before + 1) (getIrqs ()) (name + " raises an event")
            assertEq 1 (cciConnector (ctrl.ReadCci())) (name + " event names connector 1")
            assertTrue ((ctrl.ReadCci() &&& CciAckCommand) <> 0u) (name + ": ACK indicator still readable next to the event")
            ignore (ctrl.ExecuteControl(cmdGetConStatus 1))
            assertTrue ((readU16Le (readMsgIn ctrl 16) 0 &&& bit) <> 0us) (name + " change bit reported")
            ignore (ctrl.ExecuteControl(cmdAckCcCi true true))
            let settled = getIrqs ()
            ctrl.Tick()
            assertEq settled (getIrqs ()) (name + " reported once"))

    // 14. A change between GET_CONNECTOR_STATUS and its ACK_CC_CI
    runTest "ACK_CC_CI keeps changes that arrived after the status was read" (fun () ->
        let ctrl, _ = initController Version20 2
        ignore (ctrl.ExecuteControl(cmdAckCcCi false true))
        assertTrue (ctrl.Plug(1, PartnerConfig.DefaultPdDock)) "Plug"
        ignore (ctrl.ExecuteControl(cmdGetConStatus 1))
        ignore (ctrl.ExecuteControl(cmdAckCcCi true true))
        assertTrue (ctrl.Unplug 1) "Unplug"
        ignore (ctrl.ExecuteControl(cmdGetConStatus 1))
        assertEq 0us (readU16Le (readMsgIn ctrl 16) 2 &&& ConStatConnected) "OPM read: disconnected"
        assertTrue (ctrl.Plug(1, PartnerConfig.DefaultPdDock)) "Plug before the ACK"
        ignore (ctrl.ExecuteControl(cmdAckCcCi true true))
        ctrl.Tick()
        assertEq 1 (cciConnector (ctrl.ReadCci())) "Second change signalled"
        ignore (ctrl.ExecuteControl(cmdGetConStatus 1))
        let m = readMsgIn ctrl 16
        assertTrue ((readU16Le m 0 &&& NtfyConnectChange) <> 0us) "CONNECT_CHANGE not lost"
        assertTrue ((readU16Le m 2 &&& ConStatConnected) <> 0us) "Connected")

    // 15. ucsi_read_error() decodes exactly one error bit
    runTest "GET_ERROR_STATUS reports the failed command, not an earlier fault" (fun () ->
        let ctrl, _ = initController Version20 2
        assertTrue (ctrl.Plug(1, PartnerConfig.DefaultPdDock)) "Plug"
        assertTrue (ctrl.InjectOvercurrent 1) "Overcurrent"
        ctrl.InjectCommandError ErrCcCommError
        assertTrue ((ctrl.ExecuteControl cmdGetCapability &&& CciError) <> 0u) "Command fails"
        ignore (ctrl.ExecuteControl cmdGetErrorStatus)
        assertEq ErrCcCommError (readU16Le (readMsgIn ctrl 16) 0) "Only the command's error")

    // 16. UCSI 2.0 mailbox
    runTest "UCSI 2.0 mailbox has 256-byte messages with MESSAGE_OUT at 272" (fun () ->
        let c = UcsiController(Version20, 1)
        assertEq 528 (c.GetMailboxSnapshot().Length) "Mailbox size"
        let payload = Array.init 256 (fun i -> byte (i ^^^ 0x5A))
        c.Write(272, payload)
        assertEq payload (c.Read(272, 256)) "MESSAGE_OUT round-trip"
        c.Write(OffMessageIn, payload)
        assertEq (Array.zeroCreate<byte> 256) (c.Read(OffMessageIn, 256)) "MESSAGE_IN is read-only over its full length")

    printfn "=== Summary: %d passed, %d failed ===" passed failed
    if failed = 0 then 0 else 1
