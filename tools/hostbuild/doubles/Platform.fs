// Platform services for the simulated host machine.
[<AutoOpen>]
module HostPlatform

open System.Collections.Generic
open HostLayer

let delayUs us = VirtualClock.advance (int64 us * 1000L)
let bspLapicId = 0

// The host fixture starts with no fw_cfg entries or ACPI interrupt routes.
let private config = Dictionary<string, int * byte[]>()
let mutable private selected = [||]
let mutable private position = 0
let hostFwCfgSet name (value: byte[]) =
    let key = config.Count + 1
    config[name] <- (key, value)
let fwcfgFind name =
    match config.TryGetValue name with
    | true, (key, _) -> key
    | _ -> 0
let fwcfgSel key =
    selected <- config.Values |> Seq.find (fun (k, _) -> k = key) |> snd
    position <- 0
let fwcfgByte () =
    let b = if position < selected.Length then int selected[position] else 0
    position <- position + 1
    b
let private routes = Dictionary<struct (int * int * int), int>()
let pciIrqRoute bus dev pin =
    match routes.TryGetValue(struct (bus, dev, pin)) with
    | true, route -> route
    | _ -> -1
// No IOAPIC is attached to the host machine; an unroutable GSI is rejected.
let ioapicRouteGsi _gsi _vector _dest _activeLow _level = 0
