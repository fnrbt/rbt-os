/// NativeAOT C ABI wrapper (libfakeucsi.so) for the UCSI 1.2 / 2.0 Type-C
/// Power Delivery + DisplayPort Alt-Mode hardware model.
///
/// Every entry point catches all exceptions and returns a neutral value so a
/// managed fault never unwinds across the C ABI boundary.
module FakeUcsi.Native.Exports

#nowarn "9"

open System
open System.Runtime.InteropServices
open FakeUcsi
open FakeUcsi.UcsiRegs

[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type IrqCallbackFn = delegate of nativeint -> unit

[<AllowNullLiteral>]
type UcsiHandle(version: uint16, connectorCount: int) =
    let ctrl = UcsiController(version, connectorCount)
    let mutable irqDelegate : IrqCallbackFn = null
    let mutable irqOpaque : nativeint = 0n

    member _.Controller = ctrl

    member _.SetIrqCallback(cbPtr: nativeint, opaque: nativeint) : unit =
        if cbPtr = 0n then
            irqDelegate <- null
            irqOpaque <- 0n
            ctrl.ClearIrqCallback()
        else
            let d = Marshal.GetDelegateForFunctionPointer<IrqCallbackFn>(cbPtr)
            irqDelegate <- d
            irqOpaque <- opaque
            ctrl.SetIrqCallback(fun () ->
                let fn = irqDelegate
                if not (isNull fn) then
                    fn.Invoke(irqOpaque))

    member _.Dispose() : unit =
        irqDelegate <- null
        irqOpaque <- 0n
        ctrl.ClearIrqCallback()

let private getHandle (h: nativeint) : UcsiHandle =
    if h = 0n then null
    else
        match GCHandle.FromIntPtr(h).Target with
        | :? UcsiHandle as u -> u
        | _ -> null

let inline private guard (fallback: 'a) (f: unit -> 'a) : 'a =
    try f ()
    with _ -> fallback

let inline private withHandle (h: nativeint) (fallback: 'a) (f: UcsiHandle -> 'a) : 'a =
    guard fallback (fun () ->
        let u = getHandle h
        if isNull u then fallback else f u)

[<UnmanagedCallersOnly(EntryPoint = "fakeucsi_abi_version")>]
let abiVersion () : uint32 = 1u

[<UnmanagedCallersOnly(EntryPoint = "fakeucsi_create")>]
let create (connectorCount: int) : nativeint =
    guard 0n (fun () ->
        let count = if connectorCount <= 0 then 2 else connectorCount
        let h = UcsiHandle(Version12, count)
        GCHandle.ToIntPtr(GCHandle.Alloc(h)))

[<UnmanagedCallersOnly(EntryPoint = "fakeucsi_create_version")>]
let createVersion (versionBcd: uint16) (connectorCount: int) : nativeint =
    guard 0n (fun () ->
        let count = if connectorCount <= 0 then 2 else connectorCount
        let ver = if versionBcd = Version20 then Version20 else Version12
        let h = UcsiHandle(ver, count)
        GCHandle.ToIntPtr(GCHandle.Alloc(h)))

[<UnmanagedCallersOnly(EntryPoint = "fakeucsi_destroy")>]
let destroy (h: nativeint) : unit =
    guard () (fun () ->
        if h <> 0n then
            let gh = GCHandle.FromIntPtr h
            try
                match gh.Target with
                | :? UcsiHandle as u -> u.Dispose()
                | _ -> ()
            finally gh.Free())

[<UnmanagedCallersOnly(EntryPoint = "fakeucsi_set_irq_cb")>]
let setIrqCb (h: nativeint) (cbPtr: nativeint) (opaque: nativeint) : int =
    withHandle h 0 (fun u ->
        u.SetIrqCallback(cbPtr, opaque)
        1)

[<UnmanagedCallersOnly(EntryPoint = "fakeucsi_version")>]
let getVersion (h: nativeint) : uint16 =
    withHandle h 0us (fun u -> u.Controller.Version)

[<UnmanagedCallersOnly(EntryPoint = "fakeucsi_connector_count")>]
let connectorCount (h: nativeint) : int =
    withHandle h 0 (fun u -> u.Controller.ConnectorCount)

[<UnmanagedCallersOnly(EntryPoint = "fakeucsi_mailbox_size")>]
let mailboxSize (h: nativeint) : int =
    withHandle h 0 (fun u -> u.Controller.MailboxLength)

[<UnmanagedCallersOnly(EntryPoint = "fakeucsi_mmio_read")>]
let mmioRead (h: nativeint) (offset: uint32) (buf: nativeint) (len: uint32) : int =
    withHandle h 0 (fun u ->
        if buf = 0n || len = 0u then 0
        else
            let data = u.Controller.Read(int offset, int len)
            Marshal.Copy(data, 0, buf, data.Length)
            data.Length)

[<UnmanagedCallersOnly(EntryPoint = "fakeucsi_mmio_write")>]
let mmioWrite (h: nativeint) (offset: uint32) (buf: nativeint) (len: uint32) : int =
    withHandle h 0 (fun u ->
        if buf = 0n || len = 0u then 0
        else
            let data = Array.zeroCreate<byte> (int len)
            Marshal.Copy(buf, data, 0, int len)
            u.Controller.Write(int offset, data)
            int len)

[<UnmanagedCallersOnly(EntryPoint = "fakeucsi_read_cci")>]
let readCci (h: nativeint) : uint32 =
    withHandle h 0u (fun u -> u.Controller.ReadCci())

[<UnmanagedCallersOnly(EntryPoint = "fakeucsi_execute_control")>]
let executeControl (h: nativeint) (control: uint64) : uint32 =
    withHandle h 0u (fun u -> u.Controller.ExecuteControl(control))

[<UnmanagedCallersOnly(EntryPoint = "fakeucsi_tick")>]
let tick (h: nativeint) : unit =
    withHandle h () (fun u -> u.Controller.Tick())

/// Plug a preset partner into 1-based connector.
/// preset 0 = PD Dock (5V/9V/15V/20V, DP Alt-Mode C/D/E, USB 3.2 passive 3A cable).
/// preset 1 = DP Monitor (USB4 active 5A cable, DP Alt-Mode C/D/E).
[<UnmanagedCallersOnly(EntryPoint = "fakeucsi_plug")>]
let plug (h: nativeint) (connector: int) (preset: int) : int =
    withHandle h 0 (fun u ->
        let cfg =
            match preset with
            | 1 -> PartnerConfig.DefaultDpMonitor
            | _ -> PartnerConfig.DefaultPdDock
        if u.Controller.Plug(connector, cfg) then 1 else 0)

[<UnmanagedCallersOnly(EntryPoint = "fakeucsi_unplug")>]
let unplug (h: nativeint) (connector: int) : int =
    withHandle h 0 (fun u ->
        if u.Controller.Unplug(connector) then 1 else 0)

[<UnmanagedCallersOnly(EntryPoint = "fakeucsi_set_hpd")>]
let setHpd (h: nativeint) (connector: int) (asserted: int) (irqPulse: int) : int =
    withHandle h 0 (fun u ->
        if u.Controller.SetHpd(connector, asserted <> 0, irqPulse <> 0) then 1 else 0)

[<UnmanagedCallersOnly(EntryPoint = "fakeucsi_inject_cmd_error")>]
let injectCmdError (h: nativeint) (errorMask: uint16) : int =
    withHandle h 0 (fun u ->
        u.Controller.InjectCommandError(errorMask)
        1)

[<UnmanagedCallersOnly(EntryPoint = "fakeucsi_inject_overcurrent")>]
let injectOvercurrent (h: nativeint) (connector: int) : int =
    withHandle h 0 (fun u ->
        if u.Controller.InjectOvercurrent(connector) then 1 else 0)

[<UnmanagedCallersOnly(EntryPoint = "fakeucsi_inject_hard_reset")>]
let injectHardReset (h: nativeint) (connector: int) : int =
    withHandle h 0 (fun u ->
        if u.Controller.InjectHardReset(connector) then 1 else 0)

[<UnmanagedCallersOnly(EntryPoint = "fakeucsi_get_active_cam")>]
let getActiveCam (h: nativeint) (connector: int) : int =
    withHandle h -1 (fun u -> u.Controller.GetActiveCam(connector))

[<UnmanagedCallersOnly(EntryPoint = "fakeucsi_get_dp_pin_assignment")>]
let getDpPinAssignment (h: nativeint) (connector: int) : byte =
    withHandle h 0uy (fun u -> u.Controller.GetDpPinAssignment(connector))

[<UnmanagedCallersOnly(EntryPoint = "fakeucsi_get_hpd_state")>]
let getHpdState (h: nativeint) (connector: int) : int =
    withHandle h 0 (fun u -> u.Controller.GetHpdState(connector))

[<UnmanagedCallersOnly(EntryPoint = "fakeucsi_get_dp_status_vdo")>]
let getDpStatusVdo (h: nativeint) (connector: int) : uint32 =
    withHandle h 0u (fun u -> u.Controller.GetDpStatusVdo(connector))

[<UnmanagedCallersOnly(EntryPoint = "fakeucsi_get_power_direction")>]
let getPowerDirection (h: nativeint) (connector: int) : int =
    withHandle h -1 (fun u -> u.Controller.GetPowerDirection(connector))

[<UnmanagedCallersOnly(EntryPoint = "fakeucsi_get_data_role")>]
let getDataRole (h: nativeint) (connector: int) : int =
    withHandle h -1 (fun u -> u.Controller.GetDataRole(connector))

[<UnmanagedCallersOnly(EntryPoint = "fakeucsi_get_negotiated_mv")>]
let getNegotiatedMv (h: nativeint) (connector: int) : int =
    withHandle h -1 (fun u -> u.Controller.GetNegotiatedMv(connector))

[<UnmanagedCallersOnly(EntryPoint = "fakeucsi_get_irq_count")>]
let getIrqCount (h: nativeint) : int =
    withHandle h 0 (fun u -> u.Controller.IrqCount)
