/// Host build: the whole simulated machine, reset as one (between test groups), and its COM1 console.
namespace HostLayer

module HostSerial =
    let private text = System.Text.StringBuilder()
    /// Everything written to COM1 since the last reset (kernel log, panics).
    let output () = text.ToString()
    let private com1 =
        { new IIoWindow with
            member _.Read(off, _) = if off = 5L then 0x60L else 0L     // LSR: transmitter empty
            member _.Write(off, _, v) = if off = 0L then text.Append(char (v &&& 0xFFL)) |> ignore }
    let reset () =
        text.Clear() |> ignore
        HostMem.mapPorts 0x3F8 8 com1

module HostMachine =
    let reset () =
        HostPci.reset ()       // stops the models of the previous machine first
        HostMem.reset ()
        VirtualClock.reset ()
        HostIrq.reset ()       // re-adds the LAPIC window
        HostPci.reset ()       // re-adds the ECAM window and the 0xCF8 ports
        HostSerial.reset ()
