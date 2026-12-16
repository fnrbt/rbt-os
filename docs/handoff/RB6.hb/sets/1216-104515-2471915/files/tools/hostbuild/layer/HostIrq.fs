/// Host build: the interrupt side of the simulated machine. A local APIC register window at the usual
/// physical address (ID, EOI), MSI delivery (a device's MSI write to 0xFEExxxxx becomes `deliver vector`)
/// and the vector table the stubs fake installs handlers in. Interrupts are taken synchronously at
/// delivery when enabled (one CPU), else held pending until `sti` re-enables them (Raw.sti -> drain).
namespace HostLayer

open System.Collections.Generic

module HostIrq =
    let LapicPhys = 0xFEE0_0000L
    let private handlers = Dictionary<int, unit -> unit>()
    let private pending = Queue<int>()
    let private delivered = ResizeArray<int>()
    let mutable private eois = 0
    let mutable private enabled = true
    let mutable private lapicVa = 0L

    /// Every vector delivered so far, in order (tests assert on it).
    let deliveredVectors () = List.ofSeq delivered
    let eoiCount () = eois

    /// Install the handler for `vector` (stubs.fs fake: isrWakeStub, isrFsharp, idtSetEntry).
    let setHandler (vector: int) (h: unit -> unit) = handlers[vector] <- h

    let private take (vector: int) =
        delivered.Add vector
        match handlers.TryGetValue vector with
        | true, h -> h ()
        | _ -> ()   // no handler: like a spurious interrupt to an empty IDT slot (recorded, ignored)

    /// A device (or IPI) raises `vector`.
    let deliver (vector: int) =
        if enabled then take vector else pending.Enqueue vector

    let setEnabled (on: bool) =
        enabled <- on
        while enabled && pending.Count > 0 do take (pending.Dequeue())

    /// An MSI/MSI-X message write: address 0xFEE..., data low byte = vector.
    let msiWrite (address: int64) (data: int) =
        if (address &&& 0xFFF0_0000L) <> 0xFEE0_0000L then
            raise (HostFault(sprintf "MSI write to 0x%X is not the LAPIC message window" address))
        deliver (data &&& 0xFF)

    let private lapic =
        { new IIoWindow with
            member _.Read(off, _) =
                match off with
                | 0x20L -> 0L          // LAPIC ID 0 (bits 24-31)
                | 0x30L -> 0x50014L    // version
                | _ -> 0L
            member _.Write(off, _, _) =
                match off with
                | 0xB0L -> eois <- eois + 1
                | _ -> () }

    let reset () =
        handlers.Clear()
        pending.Clear()
        delivered.Clear()
        eois <- 0
        enabled <- true
        // the LAPIC is a device window at its architectural physical address
        lapicVa <- HostMem.addWindowAt LapicPhys 0x1000L lapic
