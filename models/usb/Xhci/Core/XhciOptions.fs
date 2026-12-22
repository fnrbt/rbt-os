/// Model flags (QEMU `args=` string, split on whitespace).
///   --dev PORT:PROFILE[:iso|:bulk]   device on root port PORT (repeatable);
///        PROFILE: msc | dock-audio | c270 | b751
///   --usb3-ports N / --usb2-ports N  root ports 1..N are USB 3, the next USB 2
///   --intrs N     interrupters (= MSI-X vectors), 1..16
///   --csz 32|64   context size
///   --no-msix / --no-msi             leave the capability out
///   --trace       log every command and port write
namespace FakeXhci

open System
open FakeUsb

type DevSpec = { Port: int; Cam: CamOptions }

type XhciOptions =
    { Devices: DevSpec list
      Usb3Ports: int
      Usb2Ports: int
      Intrs: int
      Csz64: bool
      Msix: bool
      Msi: bool
      Trace: bool }

module XhciOptions =
    let defaults =
        { Devices = []; Usb3Ports = 4; Usb2Ports = 8; Intrs = 8; Csz64 = false; Msix = true; Msi = true; Trace = false }

    let private range name lo hi (s: string) =
        match Int32.TryParse s with
        | true, v when v >= lo && v <= hi -> v
        | _ -> failwith (name + " wants " + string lo + ".." + string hi + ", not " + s)

    let private dev (s: string) =
        match s.Split ':' |> List.ofArray with
        | port :: profile :: rest ->
            let transport = match rest with [] | [ "iso" ] -> Iso | [ "bulk" ] -> Bulk | _ -> failwith ("bad --dev " + s)
            { Port = range "--dev PORT" 1 32 port
              Cam = { CamOptions.defaults with Profile = profile.ToLowerInvariant(); Transport = transport } }
        | _ -> failwith ("--dev PORT:PROFILE[:iso|:bulk], not " + s)

    let parse (argv: string[]) =
        let rec go o args =
            match args with
            | [] -> o
            | "--dev" :: v :: r -> go { o with Devices = o.Devices @ [ dev v ] } r
            | "--usb3-ports" :: v :: r -> go { o with Usb3Ports = range "--usb3-ports" 0 15 v } r
            | "--usb2-ports" :: v :: r -> go { o with Usb2Ports = range "--usb2-ports" 1 15 v } r
            | "--intrs" :: v :: r -> go { o with Intrs = range "--intrs" 1 16 v } r
            | "--csz" :: "32" :: r -> go { o with Csz64 = false } r
            | "--csz" :: "64" :: r -> go { o with Csz64 = true } r
            | "--no-msix" :: r -> go { o with Msix = false } r
            | "--no-msi" :: r -> go { o with Msi = false } r
            | "--trace" :: r -> go { o with Trace = true } r
            | a :: _ -> failwith ("unknown or incomplete model flag " + a)
        let o =
            argv |> Array.collect (fun a -> a.Split([| ' '; '\t' |], StringSplitOptions.RemoveEmptyEntries))
            |> List.ofArray |> go defaults
        for d in o.Devices do
            if d.Port > o.Usb3Ports + o.Usb2Ports then failwith ("no root port " + string d.Port)
        if (o.Devices |> List.distinctBy (fun d -> d.Port)).Length <> o.Devices.Length then failwith "two devices on one port"
        o
