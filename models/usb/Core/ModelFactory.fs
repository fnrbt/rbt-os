/// One constructor for every device profile, so QEMU's host core
/// (Native/Host.fs) and our own xHCI (Xhci/) drive the same models.
namespace FakeUsb

module ModelFactory =
    let private ofCamera (c: CameraModel) =
        { new IUsbModel with
            member _.Name = c.Profile.Name
            member _.ProductName = c.ProductName
            member _.Speedmask = c.Speedmask
            member _.Lint = c.Lint
            member _.ConfigDescriptor v = c.ConfigDescriptor v
            member _.Control(s, d, l) = c.Control(s, d, l)
            member _.DataIn(e, b, l) = c.DataIn(e, b, l)
            member _.DataOut(e, b, l) = c.DataOut(e, b, l)
            member _.PortReset() = c.PortReset()
            member _.Attached sp = c.Attached sp
            member _.PowerOnReset() = c.PowerOnReset()
            member _.Command s = c.Command s
            member _.Summary() = c.Summary() }

    /// The device opts.Profile names, and what to run when the VM stops
    /// (the audio device reports streams that are still open).
    let create (opts: CamOptions) (clock: IDeviceClock) (log: string -> unit) (host: IUsbHost) : IUsbModel * (unit -> unit) =
        if UsbModels.isUac2 opts.Profile then
            let m = Uac2Model(opts, clock, log, host)
            (m :> IUsbModel), m.Finish
        elif opts.Profile = "msc" then
            MassStorageModel(32768, "RBTUSB0001", log, host) :> IUsbModel, ignore
        else ofCamera (CameraModel(opts, clock, log, host)), ignore
