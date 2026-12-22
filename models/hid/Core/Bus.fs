/// Generic plumbing shared by every fakehid device model: virtual time,
/// interrupt wires, and the I2C target interface.
///
/// The I2C target interface is deliberately byte-level and transport-neutral
/// (START/address, data bytes with ACK, STOP), the way the wire works, so the
/// same targets plug into the DesignWare controller model here, into a future
/// fsc OS I2C driver test bench, or into a bit-banged GPIO bus.
namespace FakeHid

open System
open System.Collections.Generic

/// Guest virtual time plus one-shot callbacks on it.
type IClock =
    abstract NowNs: unit -> int64
    /// Run `cb` at guest time `dueNs` (or as soon as possible if in the past).
    /// Dispose the result to cancel.
    abstract Schedule: dueNs: int64 * cb: (unit -> unit) -> IDisposable

/// A level-sensitive interrupt wire.  `true` = asserted (the electrical
/// polarity is described by firmware, e.g. ACPI ActiveLow; the model only
/// says whether the source is requesting service).
type IIrqLine =
    abstract Set: level: bool -> unit

module IrqLine =
    let none = { new IIrqLine with member _.Set _ = () }
    let ofFn (f: bool -> unit) = { new IIrqLine with member _.Set l = f l }

/// A device on an I2C bus.  Calls arrive in bus order:
///   Start(read)  -- START or repeated START followed by our address; return
///                   true to ACK the address byte.
///   Write b      -- master sends a data byte; return true to ACK it.
///   Read ()      -- master clocks a byte in from us (master ACK/NACK follows;
///                   `Read` is not told which: the next call says it).
///   Stop ()      -- STOP condition (the transaction ended).
/// A target sees only the transactions addressed to it.
type II2cTarget =
    abstract Address: int
    abstract Name: string
    abstract Start: read: bool -> bool
    abstract Write: b: byte -> bool
    abstract Read: unit -> byte
    abstract Stop: unit -> unit
    /// Bus-level reset (controller reset or power cycle of the rail).
    abstract BusReset: unit -> unit

/// A multi-drop I2C bus: routes each transaction to the target whose 7-bit
/// address matches.  Unclaimed addresses NACK, as on a real bus.
type I2cBus() =
    let targets = Dictionary<int, II2cTarget>()
    let mutable current : II2cTarget option = None
    member _.Attach(t: II2cTarget) =
        if targets.ContainsKey t.Address then
            failwith $"""I2C address 0x{t.Address:x2} already used by {targets.[t.Address].Name}"""
        targets.[t.Address] <- t
    member _.Targets = targets.Values |> Seq.toList
    /// START (or repeated START) + address byte.  Returns ACK.
    member _.Start(addr7: int, read: bool) : bool =
        match current with
        | Some t when t.Address <> addr7 -> t.Stop()      // restart to another target ends ours
        | _ -> ()
        match targets.TryGetValue addr7 with
        | true, t ->
            if t.Start read then current <- Some t; true
            else current <- None; false
        | _ -> current <- None; false
    member _.Write(b: byte) : bool =
        match current with
        | Some t -> t.Write b
        | None -> false
    /// Data byte read by the master.  An unaddressed bus reads 0xFF (pull-ups).
    member _.Read() : byte =
        match current with
        | Some t -> t.Read()
        | None -> 0xFFuy
    member _.Stop() =
        match current with
        | Some t -> t.Stop()
        | None -> ()
        current <- None
    member _.Reset() =
        current <- None
        for t in targets.Values do t.BusReset()

/// Minimal logger sink shared by the models.
type Logger = string -> unit
