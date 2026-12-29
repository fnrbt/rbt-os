// End-to-end runtime driver-vs-model interop test suite between the native
// rbt-os driver `drivers/usb/ucsi.fs` and `models/ucsi/Core/UcsiController.fs`.
//
// Run:
//   dotnet fsi --define:HOST_TEST scripts/test_ucsi.fsx

#load "../models/ucsi/Core/UcsiRegs.fs"
#load "../models/ucsi/Core/UcsiController.fs"
#load "../drivers/usb/ucsi.fs"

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

let private unwrapOk<'T> (msg: string) (res: Ucsi.UcsiResult<'T>) : 'T =
    match res with
    | Ucsi.UcsiOk v -> v
    | Ucsi.UcsiErr e -> failwith (sprintf "%s: unexpected error %A" msg e)

let private unwrapErr<'T> (msg: string) (res: Ucsi.UcsiResult<'T>) : Ucsi.UcsiError =
    match res with
    | Ucsi.UcsiErr e -> e
    | Ucsi.UcsiOk v -> failwith (sprintf "%s: expected error, got Ok %A" msg v)

let private makeControllerBus (ctrl: UcsiController) : Ucsi.UcsiBus =
    Ucsi.createHostBus
        (fun off -> ctrl.ReadByte off)
        (fun off v -> ctrl.WriteByte(off, v))
        (fun off -> ctrl.ReadU16 off)
        (fun off -> ctrl.ReadU32 off)
        (fun off -> ctrl.ReadU64 off)
        (fun off v -> ctrl.WriteU64(off, v))
        (fun () -> ())

let private setupPair (version: uint16) (ports: int) =
    let ctrl = UcsiController(version, ports)
    let state = Ucsi.createState (makeControllerBus ctrl)
    ctrl.SetIrqCallback(fun () -> Ucsi.onIrq state)
    let ntfy =
        if version >= Version20 then Ucsi.ALL_NOTIFICATIONS_V20
        else Ucsi.ALL_NOTIFICATIONS_V12
    let cap = unwrapOk "init" (Ucsi.init state ntfy)
    ctrl, state, cap

printfn "=== UCSI Native Driver vs UcsiController Interop Tests ==="

// ---------------------------------------------------------------------------
// 1. Initialization & mailbox layout (UCSI 1.2 and 2.0)
// ---------------------------------------------------------------------------

runTest "Init UCSI 1.2 selects 16-byte mailbox layout and reads capabilities" (fun () ->
    let ctrl, state, cap = setupPair Version12 2
    assertEq Version12 state.Version "Version 1.2 detected"
    assertEq Ucsi.MESSAGE_LEN_V1 state.MessageLen "v1.2 message len = 16"
    assertEq Ucsi.OFF_MESSAGE_OUT_V1 state.OffMessageOut "v1.2 MESSAGE_OUT = 0x20"
    assertTrue state.Initialized "State initialized"
    assertEq 2 cap.NumConnectors "2 connectors"
    assertEq 1 cap.NumAltModes "1 alt mode"
    assertEq 0x0120us cap.BcdBcVersion "BC 1.2"
    assertEq 0x0300us cap.BcdPdVersion "PD 3.0"
    assertEq 0x0130us cap.BcdTypeCVersion "Type-C 1.3"
    assertTrue ((cap.Attributes &&& Ucsi.CAP_ATTR_USB_PD) <> 0u) "USB PD supported"
    assertTrue ((cap.Features &&& Ucsi.CAP_FEAT_ALT_MODE_DETAILS) <> 0u) "Alt-mode details"
    assertTrue ((cap.Features &&& Ucsi.CAP_FEAT_PDO_DETAILS) <> 0u) "PDO details"
    assertTrue ((cap.Features &&& Ucsi.CAP_FEAT_CABLE_DETAILS) <> 0u) "Cable details"
    assertEq Ucsi.ALL_NOTIFICATIONS_V12 ctrl.NotificationMask "Notification mask programmed"
    assertTrue (state.IrqCount >= 1) "IRQ callback observed during init"
    let snap = unwrapOk "getSnapshot" (Ucsi.getSnapshot Ucsi.fullCap state)
    assertEq 2 snap.ConnectorCount "Snapshot connector count"
    assertTrue snap.Ports.[0].CapValid "Port 1 cap valid"
    assertTrue snap.Ports.[0].Capability.IsDrp "Port 1 DRP"
    assertTrue snap.Ports.[0].Capability.SupportsAltMode "Port 1 Alt-Mode"
    assertTrue snap.Ports.[0].Capability.CanSwapToSrc "Port 1 swap to SRC"
    assertTrue snap.Ports.[0].Capability.CanSwapToSnk "Port 1 swap to SNK"
    assertEq 0us snap.Ports.[0].Capability.ExtendedFlags "v1.2 ExtendedFlags = 0"
    assertEq 4 snap.Ports.[0].LocalSourcePdos.Length "Port 1 local source PDOs preloaded"
    assertEq 4 snap.Ports.[0].LocalSinkPdos.Length "Port 1 local sink PDOs preloaded")

runTest "Init UCSI 2.0 selects 256-byte mailbox layout and detects pre-plugged dock" (fun () ->
    let ctrl = UcsiController(Version20, 4)
    assertTrue (ctrl.Plug(2, PartnerConfig.DefaultPdDock)) "Pre-plug dock on port 2"
    let state = Ucsi.createState (makeControllerBus ctrl)
    ctrl.SetIrqCallback(fun () -> Ucsi.onIrq state)
    let cap = unwrapOk "init v2.0" (Ucsi.init state Ucsi.ALL_NOTIFICATIONS_V20)
    assertEq Version20 state.Version "Version 2.0"
    assertEq Ucsi.MESSAGE_LEN_V2 state.MessageLen "v2.0 message len = 256"
    assertEq Ucsi.OFF_MESSAGE_OUT_V2 state.OffMessageOut "v2.0 MESSAGE_OUT = 0x110"
    assertEq 4 cap.NumConnectors "4 connectors"
    let p2 = unwrapOk "port 2 snapshot" (Ucsi.getPortSnapshot Ucsi.fullCap state 2)
    assertTrue p2.Status.Connected "Pre-plugged dock detected"
    assertEq 20000 p2.NegotiatedMv "20V contract detected on init"
    assertEq 3250 p2.NegotiatedMa "3.25A contract detected on init"
    assertTrue p2.Status.SinkPathEnabled "UCSI 2.0 sink path enabled"
    assertTrue p2.HasDisplayPort "DP Alt-Mode detected on pre-plugged dock")

runTest "Init fails cleanly on dead device or invalid version" (fun () ->
    let deadBus =
        Ucsi.createHostBus
            (fun _ -> 0xFFuy)
            (fun _ _ -> ())
            (fun _ -> 0xFFFFus)
            (fun _ -> 0xFFFFFFFFu)
            (fun _ -> 0xFFFFFFFFFFFFFFFFUL)
            (fun _ _ -> ())
            (fun () -> ())
    let deadState = Ucsi.createState deadBus
    assertEq Ucsi.UcsiErrDeviceGone (unwrapErr "dead init" (Ucsi.init deadState Ucsi.ALL_NOTIFICATIONS_V20)) "Dead device"

    let badVerBus =
        Ucsi.createHostBus
            (fun _ -> 0uy)
            (fun _ _ -> ())
            (fun _ -> 0x0050us)
            (fun _ -> 0u)
            (fun _ -> 0UL)
            (fun _ _ -> ())
            (fun () -> ())
    let badVerState = Ucsi.createState badVerBus
    assertEq (Ucsi.UcsiErrInvalidVersion 0x0050us) (unwrapErr "bad ver init" (Ucsi.init badVerState Ucsi.ALL_NOTIFICATIONS_V12)) "Invalid version")

// ---------------------------------------------------------------------------
// 2. PPM_RESET & CANCEL
// ---------------------------------------------------------------------------

runTest "PPM_RESET clears notifications, error latch, and busy state" (fun () ->
    let ctrl, state, _ = setupPair Version20 2
    ctrl.InjectCommandError ErrCcCommError
    let err = unwrapErr "injected err" (Ucsi.getCapability state)
    assertEq (Ucsi.UcsiErrCommand ErrCcCommError) err "Got ErrCcCommError"
    assertEq ErrCcCommError state.LastError "LastError recorded"

    let rstCci = unwrapOk "ppmReset" (Ucsi.ppmReset state)
    assertTrue (Ucsi.cciResetComplete rstCci) "RESET_COMPLETE asserted"
    assertEq 0us ctrl.NotificationMask "Model notification mask cleared"
    assertEq 0us state.NotificationMask "Driver notification mask cleared"
    assertEq ErrNone ctrl.ErrorStatus "Model error latch cleared"
    assertEq ErrNone state.LastError "Driver LastError cleared"
    assertTrue (not ctrl.IsBusy) "Not busy after reset"

    // Re-enable notifications and verify normal command works.
    unwrapOk "re-enable ntfy" (Ucsi.setNotificationEnable state Ucsi.ALL_NOTIFICATIONS_V20)
    assertEq Ucsi.ALL_NOTIFICATIONS_V20 ctrl.NotificationMask "Mask restored"
    let cap = unwrapOk "getCapability post-reset" (Ucsi.getCapability state)
    assertEq 2 cap.NumConnectors "Controller healthy after reset")

runTest "CANCEL works when idle and cancels a held busy command" (fun () ->
    let ctrl, state, _ = setupPair Version12 2
    let idleCci = unwrapOk "idle cancel" (Ucsi.cancel state)
    assertTrue (Ucsi.cciCancelComplete idleCci) "Idle cancel sets CANCEL_COMPLETE"

    // Put controller into held-busy state manually via raw mailbox write.
    ctrl.HoldNextCommandPending(true)
    ctrl.WriteU64(OffControl, Ucsi.ctrlGetCapability ())
    assertTrue ctrl.IsBusy "Controller is busy"
    let cancelCci = unwrapOk "busy cancel" (Ucsi.cancel state)
    assertTrue (Ucsi.cciCancelComplete cancelCci) "CANCEL_COMPLETE set"
    assertTrue (not ctrl.IsBusy) "Controller no longer busy"
    let cap = unwrapOk "cmd after cancel" (Ucsi.getCapability state)
    assertEq 2 cap.NumConnectors "Commands succeed after cancel")

// ---------------------------------------------------------------------------
// 3. CONNECTOR_RESET (hard/data reset) & version guard
// ---------------------------------------------------------------------------

runTest "CONNECTOR_RESET distinguishes data reset vs hard reset on UCSI 2.0 and guards UCSI 1.2" (fun () ->
    let ctrl20, state20, _ = setupPair Version20 2
    assertTrue (ctrl20.Plug(1, PartnerConfig.DefaultPdDock)) "Plug dock"
    let _ = unwrapOk "drain plug" (Ucsi.drainEvents state20 4)
    unwrapOk "enter DP" (Ucsi.enterDpAltMode state20 1 0 (uint32 DpPinD <<< 8))
    assertEq 0 (ctrl20.GetActiveCam 1) "DP active"

    // Data reset keeps 20V contract, exits DP Alt-Mode
    unwrapOk "data reset" (Ucsi.connectorReset state20 1 true)
    assertEq -1 (ctrl20.GetActiveCam 1) "Data reset exited alt-mode"
    assertEq 20000 (ctrl20.GetNegotiatedMv 1) "Data reset kept 20V"
    ctrl20.Tick()
    let evData = unwrapOk "drain data reset" (Ucsi.drainEvents state20 4)
    assertTrue (evData.Length >= 1) "Data reset raised connector change event"
    assertTrue evData.[0].CamChanged "CAM change flagged on data reset"

    // Hard reset exits DP Alt-Mode and renegotiates 5V
    unwrapOk "re-enter DP" (Ucsi.enterDpAltMode state20 1 0 (uint32 DpPinE <<< 8))
    ctrl20.Tick()
    let _ = unwrapOk "drain dp" (Ucsi.drainEvents state20 4)
    unwrapOk "hard reset" (Ucsi.connectorReset state20 1 false)
    assertEq -1 (ctrl20.GetActiveCam 1) "Hard reset exited alt-mode"
    assertEq 5000 (ctrl20.GetNegotiatedMv 1) "Hard reset dropped to 5V"
    ctrl20.Tick()
    let evHard = unwrapOk "drain hard reset" (Ucsi.drainEvents state20 4)
    assertTrue (evHard.Length >= 1) "Hard reset raised event"
    assertTrue evHard.[0].PdResetComplete "PD_RESET_COMPLETE flagged"
    assertEq 5000 evHard.[0].NegotiatedMv "Driver updated contract to 5V"

    // UCSI 1.2 rejects data reset explicitly, supports hard reset
    let ctrl12, state12, _ = setupPair Version12 2
    assertTrue (ctrl12.Plug(1, PartnerConfig.DefaultPdDock)) "Plug dock v1.2"
    let _ = unwrapOk "drain v1.2" (Ucsi.drainEvents state12 4)
    assertEq (Ucsi.UcsiErrNotSupported Ucsi.CMD_CONNECTOR_RESET) (unwrapErr "v1.2 data reset" (Ucsi.connectorReset state12 1 true)) "v1.2 rejects data reset"
    assertEq 20000 (ctrl12.GetNegotiatedMv 1) "Rejected data reset did not disturb 20V"
    unwrapOk "v1.2 hard reset" (Ucsi.connectorReset state12 1 false)
    assertEq 5000 (ctrl12.GetNegotiatedMv 1) "v1.2 hard reset renegotiated 5V"

    // Non-existent connector returns ErrNonExistentConnector
    assertEq (Ucsi.UcsiErrCommand ErrNonExistentConnector) (unwrapErr "bad con reset" (Ucsi.connectorReset state20 9 false)) "Invalid connector error")

// ---------------------------------------------------------------------------
// 4. ACK_CC_CI, notification gating, and racing events
// ---------------------------------------------------------------------------

runTest "ACK_CC_CI preserves events arriving between GET_CONNECTOR_STATUS and ACK" (fun () ->
    let ctrl, state, _ = setupPair Version20 2
    // Wrap ReadByte to plug dock immediately after GET_CONNECTOR_STATUS reads unplug status.
    let mutable injectReplugOnStatusRead = false
    let racingBus =
        Ucsi.createHostBus
            (fun off ->
                let b = ctrl.ReadByte off
                if injectReplugOnStatusRead && off = OffMessageIn + 15 then
                    injectReplugOnStatusRead <- false
                    assertTrue (ctrl.Plug(1, PartnerConfig.DefaultPdDock)) "Re-plug mid-ack"
                b)
            (fun off v -> ctrl.WriteByte(off, v))
            (fun off -> ctrl.ReadU16 off)
            (fun off -> ctrl.ReadU32 off)
            (fun off -> ctrl.ReadU64 off)
            (fun off v -> ctrl.WriteU64(off, v))
            (fun () -> ())
    let racingState = Ucsi.createState racingBus
    let _ = unwrapOk "init racing" (Ucsi.init racingState Ucsi.ALL_NOTIFICATIONS_V20)
    assertTrue (ctrl.Plug(1, PartnerConfig.DefaultPdDock)) "Initial plug"
    let _ = unwrapOk "drain initial" (Ucsi.drainEvents racingState 4)

    assertTrue (ctrl.Unplug 1) "Unplug"
    injectReplugOnStatusRead <- true
    let ev1 = unwrapOk "poll unplug" (Ucsi.pollConnectorChange racingState)
    assertTrue ev1.IsSome "Got unplug event"
    assertTrue (not ev1.Value.Connected) "First event reports disconnected"
    // Second change (re-plug) was NOT lost!
    ctrl.Tick()
    let ev2 = unwrapOk "poll replug" (Ucsi.pollConnectorChange racingState)
    assertTrue ev2.IsSome "Got preserved re-plug event"
    assertTrue ev2.Value.Connected "Second event reports connected"
    assertTrue ev2.Value.ConnectChanged "CONNECT_CHANGE preserved")

runTest "SET_NOTIFICATION_ENABLE 0 suppresses IRQs while status remains readable" (fun () ->
    let ctrl, state, _ = setupPair Version12 2
    unwrapOk "disable ntfy" (Ucsi.setNotificationEnable state 0us)
    let irqsBefore = state.IrqCount
    assertTrue (ctrl.Plug(1, PartnerConfig.DefaultPdDock)) "Plug while masked"
    assertEq irqsBefore state.IrqCount "No IRQ when masked"
    assertEq 0 (Ucsi.cciConnector (Ucsi.readCci state)) "CCI connector remains 0"
    let st = unwrapOk "status while masked" (Ucsi.getConnectorStatus state 1)
    assertTrue st.Connected "Status reports connected even when masked"
    assertTrue ((st.StatusChange &&& NtfyConnectChange) <> 0us) "ConnectChange latched")

// ---------------------------------------------------------------------------
// 5. GET_PDOS (source/sink, paginated offsets)
// ---------------------------------------------------------------------------

runTest "GET_PDOS decodes 5V/9V/15V/20V source and sink PDOs with pagination" (fun () ->
    let ctrl, state, _ = setupPair Version12 2
    assertTrue (ctrl.Plug(1, PartnerConfig.DefaultPdDock)) "Plug dock"
    let _ = unwrapOk "drain" (Ucsi.drainEvents state 4)

    // Full partner source PDOs (4 items)
    let srcAll = unwrapOk "src PDOs" (Ucsi.getPdos state 1 true 0 4 true)
    assertEq 4 srcAll.Length "4 partner source PDOs"
    assertEq 5000 srcAll.[0].VoltageMv "PDO0 5V"
    assertEq 3000 srcAll.[0].CurrentMa "PDO0 3A"
    assertEq 9000 srcAll.[1].VoltageMv "PDO1 9V"
    assertEq 15000 srcAll.[2].VoltageMv "PDO2 15V"
    assertEq 20000 srcAll.[3].VoltageMv "PDO3 20V"
    assertEq 3250 srcAll.[3].CurrentMa "PDO3 3.25A"
    assertTrue srcAll.[0].DualRolePower "PDO0 DRP flag"
    assertTrue srcAll.[0].UsbCommCapable "PDO0 USB comm flag"

    // Paginated local sink PDOs
    let pg0 = unwrapOk "sink page 0" (Ucsi.getPdos state 1 false 0 2 false)
    let pg1 = unwrapOk "sink page 1" (Ucsi.getPdos state 1 false 2 2 false)
    let pgEnd = unwrapOk "sink past end" (Ucsi.getPdos state 1 false 4 2 false)
    assertEq 2 pg0.Length "Page 0 length"
    assertEq 2 pg1.Length "Page 1 length"
    assertEq 0 pgEnd.Length "Past-end length = 0"
    assertEq 5000 pg0.[0].VoltageMv "Page 0 PDO0 = 5V"
    assertEq 9000 pg0.[1].VoltageMv "Page 0 PDO1 = 9V"
    assertEq 15000 pg1.[0].VoltageMv "Page 1 PDO2 = 15V"
    assertEq 20000 pg1.[1].VoltageMv "Page 1 PDO3 = 20V"

    // Invalid params rejected locally
    assertEq Ucsi.UcsiErrInvalidParams (unwrapErr "count=0" (Ucsi.getPdos state 1 true 0 0 true)) "count=0 rejected"
    assertEq Ucsi.UcsiErrInvalidParams (unwrapErr "count=5" (Ucsi.getPdos state 1 true 0 5 true)) "count=5 rejected")

runTest "GET_PDOS and GET_ALTERNATE_MODES paginate across multiple pages (>4 PDOs, >2 modes)" (fun () ->
    // Synthetic bus serving 6 PDOs (across 2 pages) and 5 Alt-Modes (across 3 pages, DP 0xFF01 on page 3).
    let pdos =
        [| makeFixedSourcePdo 5000 3000 true true true true true
           makeFixedSourcePdo 9000 3000 false false false false false
           makeFixedSourcePdo 12000 3000 false false false false false
           makeFixedSourcePdo 15000 3000 false false false false false
           makeFixedSourcePdo 20000 5000 false false false false false
           makeFixedSourcePdo 28000 5000 false false false false false |]
    let modes =
        [| (0x8087us, 0x00000001u)
           (0x17EFus, 0x00000002u)
           (0x04B4us, 0x00000003u)
           (0x05ACus, 0x00000004u)
           (SvidDisplayPort, makeDpModeVdo DpCapBoth true DpPinCDE DpPinCDE) |]
    let msgIn = Array.zeroCreate<byte> 16
    let mutable cci = 0u
    let pagedBus =
        Ucsi.createHostBus
            (fun off -> if off >= OffMessageIn && off < OffMessageIn + 16 then msgIn.[off - OffMessageIn] else 0uy)
            (fun _ _ -> ())
            (fun _ -> Version12)
            (fun off -> if off = OffCci then cci else 0u)
            (fun _ -> 0UL)
            (fun off ctrl ->
                if off = OffControl then
                    let cmd = controlCommand ctrl
                    Array.Clear(msgIn, 0, msgIn.Length)
                    match cmd with
                    | c when c = CmdAckCcCi -> cci <- CciAckCommand
                    | c when c = CmdGetPdos ->
                        let offset = int ((ctrl >>> 24) &&& 0xFFUL)
                        let req = int ((ctrl >>> 32) &&& 0x03UL) + 1
                        let avail = max 0 (pdos.Length - offset)
                        let n = min req avail
                        for i in 0 .. n - 1 do
                            writeU32Le msgIn (i * 4) pdos.[offset + i]
                        cci <- makeCci 0 (n * 4) CciCommandComplete
                    | c when c = CmdGetAlternateModes ->
                        let offset = int ((ctrl >>> 32) &&& 0xFFUL)
                        let req = int ((ctrl >>> 40) &&& 0x03UL) + 1
                        let avail = max 0 (modes.Length - offset)
                        let n = min req avail
                        for i in 0 .. n - 1 do
                            let svid, mid = modes.[offset + i]
                            writeU16Le msgIn (i * 6) svid
                            writeU32Le msgIn (i * 6 + 2) mid
                        cci <- makeCci 0 (n * 6) CciCommandComplete
                    | _ -> cci <- makeCci 0 0 (CciError ||| CciCommandComplete))
            (fun () -> ())
    let state = Ucsi.createState pagedBus
    let gotPdos = unwrapOk "getAllPdos 6" (Ucsi.getAllPdos state 1 true true 8)
    assertEq 6 gotPdos.Length "All 6 PDOs fetched across 2 pages"
    assertEq 12000 gotPdos.[2].VoltageMv "PDO2 = 12V"
    assertEq 28000 gotPdos.[5].VoltageMv "PDO5 = 28V"
    assertEq 5000 gotPdos.[5].CurrentMa "PDO5 = 5A"

    let gotModes = unwrapOk "getAllAlternateModes 5" (Ucsi.getAllAlternateModes state Ucsi.ALTMODE_RECIP_SOP 1 8)
    assertEq 5 gotModes.Length "All 5 alt modes fetched across 3 pages"
    assertEq 0x8087us gotModes.[0].Svid "Mode 0 SVID"
    assertEq SvidDisplayPort gotModes.[4].Svid "Mode 4 SVID = 0xFF01"
    assertTrue gotModes.[4].IsDisplayPort "Mode 4 flagged IsDisplayPort")

// ---------------------------------------------------------------------------
// 6. DisplayPort Alt-Mode (SVID 0xFF01, pins C/D/E, Configure VDO, HPD)
// ---------------------------------------------------------------------------

runTest "DisplayPort Alt-Mode discovery, C/D/E pins, Configure VDO, HPD, and exit" (fun () ->
    let ctrl, state, _ = setupPair Version20 2
    assertTrue (ctrl.Plug(1, PartnerConfig.DefaultDpMonitor)) "Plug DP monitor"
    let evs = unwrapOk "drain plug" (Ucsi.drainEvents state 4)
    assertEq 1 evs.Length "1 plug event"
    assertTrue evs.[0].HasDisplayPort "Plug event discovered DP Alt-Mode"
    assertTrue evs.[0].CamChanged "CAM change set on plug"

    // Query connector & partner (SOP) alt modes directly
    let localModes = unwrapOk "local alt modes" (Ucsi.getAlternateModes state Ucsi.ALTMODE_RECIP_CONNECTOR 1 0 2)
    assertEq 1 localModes.Length "1 local mode"
    assertEq SvidDisplayPort localModes.[0].Svid "Local SVID = 0xFF01"
    assertTrue localModes.[0].IsDisplayPort "Local flagged IsDisplayPort"

    let sopModes = unwrapOk "sop alt modes" (Ucsi.getAlternateModes state Ucsi.ALTMODE_RECIP_SOP 1 0 2)
    assertEq 1 sopModes.Length "1 SOP mode"
    assertEq SvidDisplayPort sopModes.[0].Svid "SOP SVID = 0xFF01"

    assertEq 0x01uy (unwrapOk "cam supported" (Ucsi.getCamSupported state 1)) "CAM 0 supported"
    assertEq -1 (unwrapOk "current cam" (Ucsi.getCurrentCam state 1)) "No active CAM initially"

    // Enter with pins C, D, E and full DP Configure VDOs
    for (vdo, expectedPin) in [| (uint32 DpPinC, DpPinC); (uint32 DpPinD <<< 8, DpPinD); (0x0805u, DpPinD); (0x1006u, DpPinE) |] do
        unwrapOk "enter DP" (Ucsi.enterDpAltMode state 1 0 vdo)
        assertEq 0 (ctrl.GetActiveCam 1) "Controller active CAM = 0"
        assertEq expectedPin (ctrl.GetDpPinAssignment 1) "Controller DP pin matches"
        assertEq 0 (unwrapOk "getCurrentCam" (Ucsi.getCurrentCam state 1)) "Driver current CAM = 0"
        let dp = unwrapOk "dp status" (Ucsi.getDisplayPortStatus Ucsi.fullCap state 1)
        assertTrue dp.HasDisplayPort "HasDisplayPort"
        assertTrue dp.DpAltMode.IsSome "DpAltMode present"
        assertTrue dp.DpAltMode.Value.IsActive "DpAltMode active"
        assertEq DpPinCDE dp.DpAltMode.Value.DfpPinMask "DFP pin mask C|D|E"
        assertTrue dp.DpAltMode.Value.IsReceptacle "Receptacle bit set"

    // Invalid pin rejected
    assertEq (Ucsi.UcsiErrCommand ErrInvalidParams) (unwrapErr "bad pin" (Ucsi.enterDpAltMode state 1 0 0x40u)) "Unsupported pin rejected"

    // HPD assert + IRQ_HPD pulse surfaces NTFY_ATTENTION + NTFY_CAM_CHANGE
    let _ = unwrapOk "drain pre-hpd" (Ucsi.drainEvents state 8)
    assertTrue (ctrl.SetHpd(1, true, true)) "Assert HPD + IRQ_HPD"
    ctrl.Tick()
    let hpdEvs = unwrapOk "drain hpd" (Ucsi.drainEvents state 4)
    assertEq 1 hpdEvs.Length "1 HPD event"
    assertTrue hpdEvs.[0].Attention "UCSI 2.0 Attention bit set on HPD"
    assertTrue hpdEvs.[0].CamChanged "CAM change bit set on HPD"

    // Exit DP Alt-Mode
    unwrapOk "exit DP" (Ucsi.exitAltMode state 1 0)
    assertEq -1 (ctrl.GetActiveCam 1) "Controller exited DP Alt-Mode"
    let dpAfter = unwrapOk "dp status after exit" (Ucsi.getDisplayPortStatus Ucsi.fullCap state 1)
    assertEq -1 dpAfter.ActiveCam "Driver active CAM = -1"
    assertTrue (not dpAfter.DpAltMode.Value.IsActive) "DpAltMode marked inactive")

// ---------------------------------------------------------------------------
// 7. Cable properties & Data / Power role swaps
// ---------------------------------------------------------------------------

runTest "Cable properties and data/power role swaps stay synced with controller" (fun () ->
    let ctrl, state, _ = setupPair Version20 2
    assertTrue ((unwrapOk "unplugged cable" (Ucsi.getCableProperty state 1)).IsNone) "No cable when unplugged"

    assertTrue (ctrl.Plug(1, PartnerConfig.DefaultPdDock)) "Plug dock"
    assertTrue (ctrl.Plug(2, PartnerConfig.DefaultDpMonitor)) "Plug monitor"
    ctrl.Tick()
    let _ = unwrapOk "drain" (Ucsi.drainEvents state 4)

    let c1 = (unwrapOk "cable 1" (Ucsi.getCableProperty state 1)).Value
    assertEq 3000 c1.CurrentCapabilityMa "Passive 3A cable"
    assertTrue (not c1.IsActive) "Passive cable"
    assertTrue c1.VbusInCable "VBUS in cable"
    assertTrue c1.ModeSupport "Mode support"

    let c2 = (unwrapOk "cable 2" (Ucsi.getCableProperty state 2)).Value
    assertEq 5000 c2.CurrentCapabilityMa "Active 5A cable"
    assertTrue c2.IsActive "Active cable"
    assertTrue c2.ConfigurableDirection "Configurable direction"

    // Data role swap DFP -> UFP -> DFP
    unwrapOk "SET_UOR UFP" (Ucsi.setDataRole state 1 (Ucsi.UOR_UFP ||| Ucsi.UOR_ACCEPT_DR_SWAP))
    assertEq 0 (ctrl.GetDataRole 1) "Controller swapped to UFP"
    ctrl.Tick()
    let uorEvs = unwrapOk "drain uor" (Ucsi.drainEvents state 4)
    assertTrue (uorEvs.Length >= 1) "Data role swap raised event"
    assertTrue uorEvs.[0].PartnerChanged "PartnerChanged flagged"
    unwrapOk "SET_UOM DFP" (Ucsi.setDataMode state 1 Ucsi.UOR_DFP)
    assertEq 1 (ctrl.GetDataRole 1) "Controller swapped back to DFP"
    ctrl.Tick()
    let _ = unwrapOk "drain uom" (Ucsi.drainEvents state 4)

    // Power role swap Sink -> Source -> Sink
    unwrapOk "SET_PDR SRC" (Ucsi.setPowerRole state 1 (Ucsi.PDR_PROVIDER ||| Ucsi.PDR_ACCEPT_PR_SWAP))
    assertEq 1 (ctrl.GetPowerDirection 1) "Controller swapped to Provider"
    ctrl.Tick()
    let prEvs = unwrapOk "drain pdr" (Ucsi.drainEvents state 4)
    assertTrue (prEvs.Length >= 1) "Power role swap raised event"
    assertTrue prEvs.[0].PowerRoleChanged "PowerRoleChanged flagged"
    let pdSrc = unwrapOk "pd status src" (Ucsi.getPowerDeliveryStatus Ucsi.fullCap state 1)
    assertTrue pdSrc.IsProvider "Snapshot reports Provider"
    assertEq 5000 pdSrc.NegotiatedMv "Source negotiated 5V"

    unwrapOk "SET_PDM SNK" (Ucsi.setPowerMode state 1 Ucsi.PDR_CONSUMER)
    assertEq 0 (ctrl.GetPowerDirection 1) "Controller swapped back to Sink"
    ctrl.Tick()
    let _ = unwrapOk "drain pdm" (Ucsi.drainEvents state 4)
    let pdSnk = unwrapOk "pd status snk" (Ucsi.getPowerDeliveryStatus Ucsi.fullCap state 1)
    assertTrue (not pdSnk.IsProvider) "Snapshot reports Consumer"
    assertEq 20000 pdSnk.NegotiatedMv "Re-negotiated 20V sink contract")

// ---------------------------------------------------------------------------
// 8. Multi-port plug/unplug drain loop
// ---------------------------------------------------------------------------

runTest "Multi-port plug/unplug drainEvents processes queued changes and clears partner state" (fun () ->
    let ctrl, state, _ = setupPair Version20 2
    // Poll before init returns UcsiErrNotInitialized
    let uninit = Ucsi.createState (makeControllerBus ctrl)
    assertEq Ucsi.UcsiErrNotInitialized (unwrapErr "poll uninit" (Ucsi.pollConnectorChange uninit)) "Uninit rejected"

    assertTrue (ctrl.Plug(1, PartnerConfig.DefaultPdDock)) "Plug port 1"
    assertTrue (ctrl.Plug(2, PartnerConfig.DefaultDpMonitor)) "Plug port 2"
    let ev1 = unwrapOk "poll 1" (Ucsi.pollConnectorChange state)
    assertTrue ev1.IsSome "Port 1 event"
    assertEq 1 ev1.Value.Connector "Port 1 first"
    assertEq 20000 ev1.Value.NegotiatedMv "Port 1 20V"

    // Surface queued port 2 event
    ctrl.Tick()
    let evs2 = unwrapOk "drain port 2" (Ucsi.drainEvents state 8)
    assertEq 1 evs2.Length "Port 2 event drained"
    assertEq 2 evs2.[0].Connector "Port 2 second"
    assertEq 5000 evs2.[0].NegotiatedMv "Port 2 5V"

    // No more pending events
    assertTrue ((unwrapOk "poll empty" (Ucsi.pollConnectorChange state)).IsNone) "Queue empty"
    assertEq 0 (unwrapOk "drain 0" (Ucsi.drainEvents state 0)).Length "maxEvents=0 returns empty"

    // Unplug port 1
    assertTrue (ctrl.Unplug 1) "Unplug port 1"
    let unp = unwrapOk "drain unplug" (Ucsi.drainEvents state 4)
    assertEq 1 unp.Length "Unplug event"
    assertTrue (not unp.[0].Connected) "Disconnected"
    assertTrue (not unp.[0].HasDisplayPort) "No DP after unplug"
    let p1 = unwrapOk "port 1 snap" (Ucsi.getPortSnapshot Ucsi.fullCap state 1)
    assertEq 0 p1.PartnerSourcePdos.Length "Partner PDOs cleared"
    assertEq 0 p1.PartnerAltModes.Length "Partner alt modes cleared"
    assertTrue p1.Cable.IsNone "Cable cleared"
    assertEq -1 p1.ActiveCam "Active CAM cleared"
    assertEq 0 p1.NegotiatedMv "NegotiatedMv cleared")

// ---------------------------------------------------------------------------
// 9. Error, overcurrent, hard-reset, busy, timeout, and dead-device recovery
// ---------------------------------------------------------------------------

runTest "Command error, unknown opcode, overcurrent, and hard-reset recovery" (fun () ->
    let ctrl, state, _ = setupPair Version20 2
    assertTrue (ctrl.Plug(1, PartnerConfig.DefaultPdDock)) "Plug dock"
    let _ = unwrapOk "drain" (Ucsi.drainEvents state 4)
    unwrapOk "enter DP" (Ucsi.enterDpAltMode state 1 0 (uint32 DpPinC <<< 8))
    let _ = unwrapOk "drain cam" (Ucsi.drainEvents state 4)

    // Injected command error auto-reads GET_ERROR_STATUS and clears latch
    ctrl.InjectCommandError ErrContractNegotiation
    let err = unwrapErr "injected err" (Ucsi.getCapability state)
    assertEq (Ucsi.UcsiErrCommand ErrContractNegotiation) err "ErrContractNegotiation returned"
    assertEq ErrNone ctrl.ErrorStatus "Model error latch cleared"
    assertEq ErrNone (unwrapOk "getErrorStatus" (Ucsi.getErrorStatus state)) "Subsequent GET_ERROR_STATUS is empty"
    assertTrue (state.ErrorCount >= 1 && state.RecoveryCount >= 1) "Error & recovery counters incremented"

    // Overcurrent fault
    assertTrue (ctrl.InjectOvercurrent 1) "Inject overcurrent"
    let ocEvs = unwrapOk "drain oc" (Ucsi.drainEvents state 4)
    assertEq 1 ocEvs.Length "OC event"
    assertTrue ocEvs.[0].ErrorFlagged "Error flagged on OC"
    assertEq ErrOvercurrent ocEvs.[0].ErrorStatus "ErrOvercurrent decoded"
    assertEq 0 ocEvs.[0].NegotiatedMv "VBUS dropped to 0"
    assertEq (Ucsi.UcsiErrCommand ErrOvercurrent) (unwrapErr "refuse src" (Ucsi.setPowerRole state 1 Ucsi.PDR_PROVIDER)) "Refuses Provider during OC"
    unwrapOk "recover hard reset" (Ucsi.connectorReset state 1 false)
    let _ = unwrapOk "drain reset" (Ucsi.drainEvents state 4)
    assertEq 5000 (ctrl.GetNegotiatedMv 1) "5V restored after hard reset"

    // Hard reset fault injection
    unwrapOk "re-enter DP" (Ucsi.enterDpAltMode state 1 0 (uint32 DpPinD <<< 8))
    let _ = unwrapOk "drain cam2" (Ucsi.drainEvents state 4)
    assertTrue (ctrl.InjectHardReset 1) "Inject hard reset"
    let hrEvs = unwrapOk "drain hr" (Ucsi.drainEvents state 4)
    assertEq 1 hrEvs.Length "HR event"
    assertTrue hrEvs.[0].PdResetComplete "PD_RESET_COMPLETE flagged"
    assertEq ErrHardReset hrEvs.[0].ErrorStatus "ErrHardReset decoded"
    assertEq -1 (ctrl.GetActiveCam 1) "DP exited on hard reset"
    assertEq 5000 (ctrl.GetNegotiatedMv 1) "5V after hard reset")

runTest "Unplug survives transient GET_CONNECTOR_STATUS failure after partner hard reset" (fun () ->
    let ctrl, state, _ = setupPair Version20 2
    let service msg = unwrapOk msg (Ucsi.drainEvents state 4)
    let assertPower connected mv ma msg =
        let pd = unwrapOk msg (Ucsi.getPowerDeliveryStatus Ucsi.readOnlyCap state 1)
        assertEq (connected, connected, mv, ma)
            (pd.Connected, pd.SinkPathEnabled, pd.NegotiatedMv, pd.NegotiatedMa) msg
    assertTrue (ctrl.Plug(1, PartnerConfig.DefaultPdDock)) "Plug dock"
    service "drain plug" |> ignore
    assertPower true 20000 3250 "20V 3.25A before hard reset"
    assertTrue (ctrl.InjectHardReset 1) "Partner hard reset"
    service "drain hard reset" |> ignore
    assertPower true 5000 3000 "5V 3A after hard reset"

    // The first command servicing the unplug is GET_CONNECTOR_STATUS; it fails once.
    let errorsBefore = state.ErrorCount
    ctrl.InjectCommandError ErrCcCommError
    assertTrue (ctrl.Unplug 1) "Unplug dock"
    let evs = service "drain unplug despite transient status error"
    assertTrue (state.ErrorCount > errorsBefore) "Injected status error was hit"
    assertEq 1 evs.Length "Disconnect event not lost"
    assertTrue (evs.[0].Connector = 1 && evs.[0].ConnectChanged && not evs.[0].Connected) "Actual disconnect reported"
    assertPower false 0 0 "No sink or negotiated power after unplug"

    assertTrue (ctrl.Plug(1, PartnerConfig.DefaultPdDock)) "Reattach dock"
    service "drain reattach" |> ignore
    assertPower true 20000 3250 "20V 3.25A recovered on reattach")

runTest "Stuck-busy timeout recovery cancels command cleanly (pre-command and in-flight)" (fun () ->
    let ctrl, state, _ = setupPair Version12 2
    state.PollLimit <- 16

    // Case 1: In-flight command held busy -> driver times out, sends CANCEL, recovers.
    ctrl.HoldNextCommandPending(true)
    let err1 = unwrapErr "timeout in-flight" (Ucsi.getCapability state)
    assertEq (Ucsi.UcsiErrTimeout Ucsi.CMD_GET_CAPABILITY) err1 "Timed out with UcsiErrTimeout"
    assertTrue (not ctrl.IsBusy) "Controller recovered to non-busy via CANCEL"
    assertTrue (state.TimeoutCount >= 1 && state.RecoveryCount >= 1) "Counters updated"
    assertEq 2 (unwrapOk "post-timeout cap" (Ucsi.getCapability state)).NumConnectors "Subsequent command succeeds"

    // Case 2: Controller already stuck busy before next command -> driver cancels first and succeeds!
    ctrl.HoldNextCommandPending(true)
    ctrl.WriteU64(OffControl, Ucsi.ctrlGetCapability ())
    assertTrue ctrl.IsBusy "Controller pre-busy"
    let cap2 = unwrapOk "recover pre-busy" (Ucsi.getCapability state)
    assertEq 2 cap2.NumConnectors "Pre-busy recovery succeeded"
    assertTrue (not ctrl.IsBusy) "Not busy afterwards"

    // Case 3: Permanently busy bus (ignores CANCEL) terminates strictly within bounded polls.
    let mutable reads = 0
    let hungBus =
        Ucsi.createHostBus
            (fun _ -> 0uy)
            (fun _ _ -> ())
            (fun _ -> Version12)
            (fun _ -> reads <- reads + 1; CciBusy)
            (fun _ -> 0UL)
            (fun _ _ -> ())
            (fun () -> ())
    let hungState = Ucsi.createState hungBus
    hungState.PollLimit <- 8
    assertEq Ucsi.UcsiErrBusy (unwrapErr "permanent busy" (Ucsi.getCapability hungState)) "Bounded UcsiErrBusy"
    assertTrue (reads <= 32) (sprintf "Bounded poll count (reads=%d)" reads))

runTest "pollConnectorChange recovers from stray invalid connector index and dead bus" (fun () ->
    let mutable cci = makeCci 99 0 0u
    let strayBus =
        Ucsi.createHostBus
            (fun _ -> 0uy)
            (fun _ _ -> ())
            (fun _ -> Version12)
            (fun _ -> cci)
            (fun _ -> 0UL)
            (fun _ ctrl ->
                if controlCommand ctrl = CmdAckCcCi then
                    cci <- CciAckCommand)
            (fun () -> ())
    let state = Ucsi.createState strayBus
    state.Initialized <- true
    state.Ports <- [||]
    state.PollLimit <- 8
    assertEq (Ucsi.UcsiErrInvalidConnector 99) (unwrapErr "stray con" (Ucsi.pollConnectorChange state)) "Invalid connector surfaced"
    assertTrue (Ucsi.cciAckCommand cci) "Stray connector change was acknowledged"

    cci <- 0xFFFFFFFFu
    assertEq Ucsi.UcsiErrDeviceGone (unwrapErr "dead poll" (Ucsi.pollConnectorChange state)) "Dead bus surfaced on poll")

// ---------------------------------------------------------------------------
// 10. Capability-oriented snapshot & control API
// ---------------------------------------------------------------------------

runTest "Capability tokens enforce read, control, reset, port scope, attenuation, and revocation" (fun () ->
    let ctrl, state, _ = setupPair Version20 2
    assertTrue (ctrl.Plug(1, PartnerConfig.DefaultPdDock)) "Plug port 1"
    assertTrue (ctrl.Plug(2, PartnerConfig.DefaultDpMonitor)) "Plug port 2"
    ctrl.Tick()
    let _ = unwrapOk "drain" (Ucsi.drainEvents state 4)

    // Unprivileged denied everything
    assertEq Ucsi.UcsiErrCapDenied (unwrapErr "unpriv snap" (Ucsi.getSnapshot Ucsi.unprivilegedCap state)) "unpriv getSnapshot"
    assertEq Ucsi.UcsiErrCapDenied (unwrapErr "unpriv port" (Ucsi.getPortSnapshot Ucsi.unprivilegedCap state 1)) "unpriv getPortSnapshot"
    assertEq Ucsi.UcsiErrCapDenied (unwrapErr "unpriv ctrl" (Ucsi.capEnterDpAltMode Ucsi.unprivilegedCap state 1 0 (uint32 DpPinC))) "unpriv enterDp"
    assertEq Ucsi.UcsiErrCapDenied (unwrapErr "unpriv reset" (Ucsi.capPpmReset Ucsi.unprivilegedCap state)) "unpriv ppmReset"

    // Read-only allowed reads, denied writes/resets
    let roSnap = unwrapOk "ro snap" (Ucsi.getSnapshot Ucsi.readOnlyCap state)
    assertEq 2 roSnap.ConnectorCount "ro snap count"
    assertEq Ucsi.UcsiErrCapDenied (unwrapErr "ro enterDp" (Ucsi.capEnterDpAltMode Ucsi.readOnlyCap state 1 0 (uint32 DpPinC))) "ro control denied"
    assertEq Ucsi.UcsiErrCapDenied (unwrapErr "ro reset" (Ucsi.capResetConnector Ucsi.readOnlyCap state 1 false)) "ro reset denied"

    // Port-scoped cap allows port 1 control, denies port 2 and controller-wide actions
    let p1Cap = Ucsi.forPortCap 1 true false
    let p1Pd = unwrapOk "p1 pd" (Ucsi.getPowerDeliveryStatus p1Cap state 1)
    assertEq 20000 p1Pd.NegotiatedMv "p1 PD 20V"
    unwrapOk "p1 enterDp" (Ucsi.capEnterDpAltMode p1Cap state 1 0 (uint32 DpPinC))
    unwrapOk "p1 exitDp" (Ucsi.capExitAltMode p1Cap state 1 0)
    assertEq Ucsi.UcsiErrCapDenied (unwrapErr "p1->p2 read" (Ucsi.getPortSnapshot p1Cap state 2)) "port 2 read denied"
    assertEq Ucsi.UcsiErrCapDenied (unwrapErr "p1->p2 ctrl" (Ucsi.capEnterDpAltMode p1Cap state 2 0 (uint32 DpPinC))) "port 2 control denied"
    assertEq Ucsi.UcsiErrCapDenied (unwrapErr "p1 snap" (Ucsi.getSnapshot p1Cap state)) "controller-wide snap denied"
    assertEq Ucsi.UcsiErrCapDenied (unwrapErr "p1 reset" (Ucsi.capResetConnector p1Cap state 1 false)) "reset denied"
    assertEq Ucsi.UcsiErrCapDenied (unwrapErr "p1 ppmReset" (Ucsi.capPpmReset p1Cap state)) "ppmReset denied"

    // Attenuation is monotonic
    let atten = Ucsi.attenuateCap p1Cap true true 0x00000003u
    assertTrue (not atten.CanReset) "Cannot escalate CanReset"
    assertEq Ucsi.UcsiErrCapDenied (unwrapErr "atten p2" (Ucsi.getPortSnapshot atten state 2)) "Cannot expand PortMask"

    // Revocation overrides everything
    let rev = Ucsi.revokeCap Ucsi.fullCap
    assertEq Ucsi.UcsiErrCapRevoked (unwrapErr "rev snap" (Ucsi.getSnapshot rev state)) "revoked snap"
    assertEq Ucsi.UcsiErrCapRevoked (unwrapErr "rev ctrl" (Ucsi.capSetDataRole rev state 1 Ucsi.UOR_UFP)) "revoked ctrl"
    assertEq Ucsi.UcsiErrCapRevoked (unwrapErr "rev cancel" (Ucsi.capCancel rev state)) "revoked cancel"

    // Defensive snapshot copy isolation
    let copy1 = unwrapOk "copy1" (Ucsi.getPortSnapshot Ucsi.fullCap state 1)
    let savedMv = copy1.PartnerSourcePdos.[0].VoltageMv
    copy1.PartnerSourcePdos.[0] <- { copy1.PartnerSourcePdos.[0] with VoltageMv = 99999 }
    let copy2 = unwrapOk "copy2" (Ucsi.getPortSnapshot Ucsi.fullCap state 1)
    assertEq savedMv copy2.PartnerSourcePdos.[0].VoltageMv "Snapshot arrays are isolated copies")

printfn "=== Summary: %d passed, %d failed ===" passed failed
if failed <> 0 then exit 1
