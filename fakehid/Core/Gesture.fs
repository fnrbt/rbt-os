/// Scripted touch gestures: a small line-oriented language expanded into a
/// timeline of contact frames, as a touchpad's firmware would scan them.
///
///   # comment
///   rate 8                      frame period in ms while fingers are down
///   start ptp 3000              start 3000 ms after the host selects the
///                               touchpad input mode (default)
///   start power 1000            ...or after the device is powered/reset
///   start host 200              ...or after the host test tool writes the
///                               vendor feature trigger (see Ptp.fs)
///   wait 400                    idle gap (no contacts, no reports)
///   tap X Y [dur=60]            one finger down and up
///   drag X0 Y0 X1 Y1 [dur=400] [button=1]
///                               one finger moving in a straight line,
///                               optionally with the clickpad button held
///   scroll2 X Y DX DY [dur=400] [sep=200]
///                               two fingers side by side (sep apart in X)
///                               moving together by DX,DY
///   click X Y [dur=120]         finger down, button pressed, released, up
///   tap2 X Y [dur=60] [sep=200] two-finger tap
///   stick DX DY BUTTONS [id=94] one ELAN TrackPoint packet; relative axes,
///                               button bits L/R/M, report ID 94 or 95
///
/// Coordinates are the device's logical units.  Each gesture ends with a
/// lift frame (tip switch 0 at the last position), as Precision Touchpads
/// report a lifted contact once before dropping it.
namespace FakeHid

open System
open System.IO

type Contact =
    { Id: int
      Tip: bool
      X: int
      Y: int }

type StickPacket = { Dx: int; Dy: int; Buttons: int; ReportId: byte }
type Frame =
    { /// ms from script start
      T: float
      Contacts: Contact list
      Button: bool
      Stick: StickPacket option
      /// name of the gesture this frame belongs to
      Gesture: string }

type StartMode =
    | AfterPtpMode
    | AfterPower
    /// a test harness on the host asks for it: SET_FEATURE of the vendor
    /// report (0x0f on the XPS 9360 pad) with payload "GS" (go, script)
    | AfterHostTrigger

type Script =
    { Start: StartMode
      StartDelayMs: float
      RateMs: float
      Frames: Frame list
      Gestures: (string * float * float) list } // name, t0, t1

module Gesture =
    let private kv (toks: string[]) (key: string) (dflt: float) =
        toks
        |> Array.tryPick (fun t ->
            if t.StartsWith(key + "=") then Some(float (t.Substring(key.Length + 1))) else None)
        |> Option.defaultValue dflt

    let private positional (toks: string[]) =
        toks
        |> Array.filter (fun t -> not (t.Contains "="))
        |> Array.choose (fun t ->
            match Double.TryParse(t, Globalization.NumberStyles.Float, Globalization.CultureInfo.InvariantCulture) with
            | true, v -> Some v
            | _ -> None)

    let parse (text: string) : Script =
        let mutable rate = 8.0
        let mutable start = AfterPtpMode
        let mutable delay = 3000.0
        let mutable t = 0.0
        let frames = ResizeArray<Frame>()
        let gestures = ResizeArray<string * float * float>()
        let mutable gi = 0
        /// tracks: per contact, position as a function of u in [0,1]
        let emit (name: string) (dur: float) (tracks: (int * (float -> float * float)) list) (button: float -> bool) =
            let label = $"""{name}#{gi}"""
            gi <- gi + 1
            let t0 = t
            let n = max 1 (int (Math.Round(dur / rate)))
            for k in 0 .. n do
                let u = float k / float n
                frames.Add
                    { T = t + float k * rate
                      Contacts = [ for (id, f) in tracks -> let (x, y) = f u in { Id = id; Tip = true; X = int (Math.Round x); Y = int (Math.Round y) } ]
                      Button = button u
                      Stick = None
                      Gesture = label }
            // lift frame
            frames.Add
                { T = t + float (n + 1) * rate
                  Contacts = [ for (id, f) in tracks -> let (x, y) = f 1.0 in { Id = id; Tip = false; X = int (Math.Round x); Y = int (Math.Round y) } ]
                  Button = false
                  Stick = None
                  Gesture = label }
            t <- t + float (n + 2) * rate
            gestures.Add(label, t0, t)
        let lines = text.Split('\n')
        for raw in lines do
            let line = (match raw.IndexOf '#' with | -1 -> raw | i -> raw.Substring(0, i)).Trim()
            if line <> "" then
                let toks = line.Split([| ' '; '\t' |], StringSplitOptions.RemoveEmptyEntries)
                let args = toks.[1..]
                let p = positional args
                let need k = if p.Length < k then failwith $"""gesture line needs {k} numbers: {line}"""
                match toks.[0].ToLowerInvariant() with
                | "rate" -> need 1; rate <- p.[0]
                | "start" ->
                    if args.Length < 1 then failwith $"""start needs a mode: {line}"""
                    start <-
                        match args.[0] with
                        | "ptp" -> AfterPtpMode
                        | "power" -> AfterPower
                        | "host" -> AfterHostTrigger
                        | m -> failwith $"""unknown start mode {m}"""
                    if args.Length > 1 then delay <- float args.[1]
                | "wait" -> need 1; t <- t + p.[0]
                | "stick" ->
                    let id = kv args "id" 94.0
                    if p.Length <> 3 || (id <> 94.0 && id <> 95.0) ||
                       Array.exists (fun v -> not (Double.IsInteger v) || abs v > 255.0) p ||
                       p.[2] < 0.0 || p.[2] > 7.0 then
                        failwith $"invalid TrackPoint packet: {line}"
                    let packet = { Dx = int p.[0]; Dy = int p.[1]; Buttons = int p.[2]; ReportId = byte id }
                    let label = $"stick#{gi}"
                    gi <- gi + 1
                    frames.Add { T = t; Contacts = []; Button = false; Gesture = label; Stick = Some packet }
                    gestures.Add(label, t, t + rate)
                    t <- t + rate
                | "tap" ->
                    need 2
                    let x, y = p.[0], p.[1]
                    emit "tap" (kv args "dur" 60.0) [ 0, (fun _ -> x, y) ] (fun _ -> false)
                | "tap2" ->
                    need 2
                    let x, y = p.[0], p.[1]
                    let sep = kv args "sep" 200.0
                    emit "tap2" (kv args "dur" 60.0) [ 0, (fun _ -> x - sep / 2.0, y); 1, (fun _ -> x + sep / 2.0, y) ] (fun _ -> false)
                | "drag" ->
                    need 4
                    let x0, y0, x1, y1 = p.[0], p.[1], p.[2], p.[3]
                    let btn = kv args "button" 0.0 <> 0.0
                    emit "drag" (kv args "dur" 400.0) [ 0, (fun u -> x0 + (x1 - x0) * u, y0 + (y1 - y0) * u) ] (fun _ -> btn)
                | "scroll2" ->
                    need 4
                    let x, y, dx, dy = p.[0], p.[1], p.[2], p.[3]
                    let sep = kv args "sep" 200.0
                    emit "scroll2" (kv args "dur" 400.0)
                        [ 0, (fun u -> x - sep / 2.0 + dx * u, y + dy * u)
                          1, (fun u -> x + sep / 2.0 + dx * u, y + dy * u) ]
                        (fun _ -> false)
                | "click" ->
                    need 2
                    let x, y = p.[0], p.[1]
                    emit "click" (kv args "dur" 120.0) [ 0, (fun _ -> x, y) ] (fun u -> u > 0.2 && u < 0.8)
                | other -> failwith $"""unknown gesture command '{other}'"""
        { Start = start; StartDelayMs = delay; RateMs = rate; Frames = List.ofSeq frames; Gestures = List.ofSeq gestures }

    let load (path: string) = parse (File.ReadAllText path)

    let formatContacts (cs: Contact list) =
        cs |> List.map (fun c -> $"""{c.Id}:{(if c.Tip then 1 else 0)}:{c.X}:{c.Y}""") |> String.concat ","
