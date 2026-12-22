/// ACPI Embedded Controller (ACPI 6.5 ch. 12) of a laptop, with the
/// platform it fronts: lid switch, AC adapter, one battery, brightness,
/// volume/mute and power hotkeys.  The EC sits on fixed legacy ports (data 0x62, command/
/// status 0x66) and signals the OS through one GPE (the EC SCI).
///
/// Interface behaviour, as on a real EC (and as Linux drivers/acpi/ec.c
/// expects it):
///   * a write to either port sets IBF (and CMD for 0x66); the EC firmware
///     takes the byte some microseconds later (`--ec-latency-us`), clears
///     IBF and, for commands that answer, puts a byte in the output buffer
///     (OBF).  A data-port read clears OBF.
///   * the EC raises an SCI (a GPE pulse) whenever IBF goes 0 or OBF goes 1
///     during a transaction, and when it sets SCI_EVT for a pending event.
///   * RD_EC 0x80 addr -> data; WR_EC 0x81 addr data; BE_EC 0x82 -> 0x90
///     and BURST=1; BD_EC 0x83 -> BURST=0; QR_EC 0x84 -> next query number
///     (0 = none), SCI_EVT cleared while answering and set again (with a
///     new SCI) once the host has read the answer if more events wait.
///
/// EC RAM map (what the generated SSDT's OperationRegion fields describe):
///   0x00 ECVR  r   interface version (1)
///   0x01 ECOS  rw  OS handshake: _REG writes 1 when the EC space connects
///   0x04 LIDS  r   bit0 lid open
///   0x05 ACEX  r   bit0 AC adapter online
///   0x06 BTEX  r   bit0 battery present
///   0x08 BRTL  rw  backlight level 0..10 (written by _BCM)
///   0x10 BSTS  r   battery state: bit0 discharging, bit1 charging, bit2 critical
///   0x12 BRTE  r   present rate, mW (16-bit LE)
///   0x14 BRCP  r   remaining capacity, mWh
///   0x16 BPVL  r   present voltage, mV
///   0x18 BFCC  r   last full charge capacity, mWh
///   0x1a BDCP  r   design capacity, mWh
///   0x1c BDVL  r   design voltage, mV
///   0x1e BCYC  r   cycle count
///   0x20 BWRN  r   design capacity of warning, mWh
///   0x22 BLOW  r   design capacity of low, mWh
///   0xf0 HTRG  w   harness trigger: 0xA5 starts a `start guest` script
///   0xf2 HDON  r   harness: 0x5A once the script has run to its end
///
/// Query numbers (the SSDT's _Qxx methods):
///   0x10 lid changed -> Notify(LID0, 0x80)
///   0x11 AC changed -> Notify(ADP1, 0x80), Notify(BAT0, 0x80)
///   0x12 battery status changed -> Notify(BAT0, 0x80)
///   0x13 battery inserted/removed -> Notify(BAT0, 0x81)
///   0x14 / 0x15 brightness up / down -> Notify(<video output>, 0x86 / 0x87)
///   0x16 power button -> Notify(PWRB, 0x80)
///   0x17 / 0x18 / 0x19 volume up / volume down / mute (Fn hotkeys through
///        the Intel HID event filter, INT33D5): HIDD.HDEV = key index
///        (17 / 18 / 16), Notify(HIDD, 0xC0); the OS reads it back with HDEM
namespace FakeHid

open System
open System.Collections.Generic
open System.IO

module EcRam =
    let ECVR = 0x00
    let ECOS = 0x01
    let LIDS = 0x04
    let ACEX = 0x05
    let BTEX = 0x06
    let BRTL = 0x08
    let BSTS = 0x10
    let BRTE = 0x12
    let BRCP = 0x14
    let BPVL = 0x16
    let BFCC = 0x18
    let BDCP = 0x1a
    let BDVL = 0x1c
    let BCYC = 0x1e
    let BWRN = 0x20
    let BLOW = 0x22
    let HTRG = 0xf0
    let HDON = 0xf2
    /// bytes the host may write (everything else is EC-owned)
    let writable = set [ ECOS; BRTL; HTRG ]

module EcQuery =
    let Lid = 0x10uy
    let Ac = 0x11uy
    let BatStatus = 0x12uy
    let BatInfo = 0x13uy
    let BrightUp = 0x14uy
    let BrightDown = 0x15uy
    let Power = 0x16uy
    let VolUp = 0x17uy
    let VolDown = 0x18uy
    let Mute = 0x19uy

module EcStatus =
    let OBF = 0x01uy
    let IBF = 0x02uy
    let CMD = 0x08uy
    let BURST = 0x10uy
    let SCI_EVT = 0x20uy

type private EcPhase =
    | Idle
    | ReadAddr
    | WriteAddr
    | WriteData of int

/// The EC host interface (ports 0x62/0x66) and its RAM.
type EcChip(clock: IClock, sci: IIrqLine, log: Logger, latencyNs: int64, burstLatencyNs: int64, trace: bool) =
    let ram = Array.zeroCreate<byte> 256
    let mutable status = 0uy
    let mutable outByte = 0uy
    let mutable inByte = 0uy
    let mutable inIsCmd = false
    let mutable phase = Idle
    let mutable pendingWork : IDisposable = null
    let queries = Queue<byte>()
    // the QR_EC answer is in the output buffer: re-arm SCI_EVT once read
    let mutable queryAnswerOut = false
    // counters
    let mutable nRd = 0
    let mutable nWr = 0
    let mutable nQr = 0
    let mutable nQrEmpty = 0
    let mutable nBurst = 0
    let mutable nSci = 0
    let mutable nLint = 0
    let mutable nStrayRead = 0
    let lint (msg: string) =
        nLint <- nLint + 1
        log ("HWLINT ec: " + msg)
    let hasStatus (b: byte) = status &&& b <> 0uy
    let setStatus (b: byte) (on: bool) = status <- (if on then status ||| b else status &&& ~~~b)
    let pulse (why: string) =
        nSci <- nSci + 1
        if trace then log $"""ec: sci ({why}) sts=0x{status:x2}"""
        sci.Set true
        sci.Set false
    let raiseEvent () =
        if queries.Count > 0 && not (hasStatus EcStatus.SCI_EVT) && not queryAnswerOut then
            setStatus EcStatus.SCI_EVT true
            pulse "sci_evt"
    let output (b: byte) =
        outByte <- b
        setStatus EcStatus.OBF true
    /// Hook for writes the platform owns (ECOS handshake, BRTL, HTRG).
    member val OnRamWrite : int -> byte -> unit = (fun _ _ -> ()) with get, set
    member _.Ram = ram
    member _.Status = status
    member _.PendingQueries = queries.Count
    member _.Counters =
        $"""rd={nRd} wr={nWr} qr={nQr} qr_empty={nQrEmpty} burst={nBurst} sci={nSci} stray_reads={nStrayRead} lints={nLint}"""
    member _.Lints = nLint

    /// Queue a query event (the EC firmware noticed something).
    member _.Event(q: byte) =
        queries.Enqueue q
        raiseEvent ()

    member private this.Process() =
        pendingWork <- null
        let b = inByte
        let isCmd = inIsCmd
        setStatus EcStatus.IBF false
        setStatus EcStatus.CMD false
        let mutable answered = false
        if isCmd then
            if phase <> Idle then lint $"""command 0x{b:x2} aborted an unfinished transaction ({phase})"""
            phase <- Idle
            match b with
            | 0x80uy -> phase <- ReadAddr
            | 0x81uy -> phase <- WriteAddr
            | 0x82uy ->
                nBurst <- nBurst + 1
                setStatus EcStatus.BURST true
                output 0x90uy
                answered <- true
            | 0x83uy -> setStatus EcStatus.BURST false
            | 0x84uy ->
                nQr <- nQr + 1
                setStatus EcStatus.SCI_EVT false
                let q = if queries.Count > 0 then queries.Dequeue() else 0uy
                if q = 0uy then nQrEmpty <- nQrEmpty + 1
                else log $"""ec: query 0x{q:x2} delivered t_ns={clock.NowNs()} pending={queries.Count}"""
                queryAnswerOut <- true
                output q
                answered <- true
            | _ -> lint $"""unknown command 0x{b:x2} ignored"""
        else
            match phase with
            | Idle -> lint $"""data byte 0x{b:x2} written outside a transaction"""
            | ReadAddr ->
                nRd <- nRd + 1
                let v = ram.[int b]
                if trace then log $"""ec: rd [0x{b:x2}] = 0x{v:x2}"""
                output v
                answered <- true
                phase <- Idle
            | WriteAddr -> phase <- WriteData(int b)
            | WriteData a ->
                nWr <- nWr + 1
                phase <- Idle
                if EcRam.writable.Contains a then
                    ram.[a] <- b
                    log $"""ec: wr [0x{a:x2}] = 0x{b:x2}"""
                    this.OnRamWrite a b
                else lint $"""write 0x{b:x2} to EC-owned RAM byte 0x{a:x2} ignored"""
        pulse (if answered then "obf" else "ibf")

    member this.Write(port: int, v: byte) =
        if hasStatus EcStatus.IBF then
            lint $"""write 0x{v:x2} to port 0x{port:x2} while IBF=1 (previous byte 0x{inByte:x2} lost)"""
            if not (isNull pendingWork) then pendingWork.Dispose()
        inByte <- v
        inIsCmd <- (port = 0x66)
        setStatus EcStatus.IBF true
        setStatus EcStatus.CMD inIsCmd
        if inIsCmd && trace then log $"""ec: cmd 0x{v:x2}"""
        let lat = if hasStatus EcStatus.BURST then burstLatencyNs else latencyNs
        if lat <= 0L then this.Process()
        else pendingWork <- clock.Schedule(clock.NowNs() + lat, fun () -> this.Process())

    member _.Read(port: int) : byte =
        if port = 0x66 then status
        else
            if not (hasStatus EcStatus.OBF) then nStrayRead <- nStrayRead + 1
            setStatus EcStatus.OBF false
            if queryAnswerOut then
                queryAnswerOut <- false
                raiseEvent ()
            outByte

    member _.Reset() =
        if not (isNull pendingWork) then pendingWork.Dispose()
        pendingWork <- null
        status <- 0uy
        phase <- Idle
        queryAnswerOut <- false
        raiseEvent ()

type BatteryState =
    { mutable Present: bool
      mutable DesignCapacity: int    // mWh
      mutable FullCapacity: int      // mWh
      mutable Remaining: int         // mWh
      mutable DesignVoltage: int     // mV
      mutable DischargeRate: int     // mW on battery
      mutable ChargeRate: int        // mW on AC while not full
      mutable Cycles: int }

/// Lid, AC, battery and hotkeys behind the EC.  Every change updates EC RAM
/// first, then queues the query (so the _Qxx method reads the new state).
type LaptopPlatform(ec: EcChip, clock: IClock, log: Logger) =
    let ram = ec.Ram
    let mutable lidOpen = true
    let mutable acOnline = true
    let bat =
        { Present = true; DesignCapacity = 52000; FullCapacity = 49400; Remaining = 39520
          DesignVoltage = 11400; DischargeRate = 7500; ChargeRate = 24000; Cycles = 87 }
    let mutable nEvents = 0
    let w16 (a: int) (v: int) =
        let v = max 0 (min 0xffff v)
        ram.[a] <- byte (v &&& 0xff)
        ram.[a + 1] <- byte (v >>> 8)
    let pct () = if bat.FullCapacity <= 0 then 0 else bat.Remaining * 100 / bat.FullCapacity
    let warnCap () = bat.FullCapacity * 5 / 100
    let lowCap () = bat.FullCapacity * 2 / 100
    let batStateBits () =
        if not bat.Present then 0
        elif acOnline then (if bat.Remaining < bat.FullCapacity then 2 else 0)
        else 1 ||| (if bat.Remaining <= lowCap () then 4 else 0)
    let rate () =
        if not bat.Present then 0
        else
            match batStateBits () &&& 3 with
            | 1 -> bat.DischargeRate
            | 2 -> bat.ChargeRate
            | _ -> 0
    let voltage () =
        // ~3.0..4.2 V per cell, 3 cells, linear in charge; design is the nominal 3.8 V
        let full = bat.DesignVoltage * 42 / 38
        let empty = bat.DesignVoltage * 30 / 38
        empty + (full - empty) * pct () / 100
    let sync () =
        ram.[EcRam.ECVR] <- 1uy
        ram.[EcRam.LIDS] <- (if lidOpen then 1uy else 0uy)
        ram.[EcRam.ACEX] <- (if acOnline then 1uy else 0uy)
        ram.[EcRam.BTEX] <- (if bat.Present then 1uy else 0uy)
        ram.[EcRam.BSTS] <- byte (batStateBits ())
        w16 EcRam.BRTE (rate ())
        w16 EcRam.BRCP (if bat.Present then bat.Remaining else 0)
        w16 EcRam.BPVL (if bat.Present then voltage () else 0)
        w16 EcRam.BFCC bat.FullCapacity
        w16 EcRam.BDCP bat.DesignCapacity
        w16 EcRam.BDVL bat.DesignVoltage
        w16 EcRam.BCYC bat.Cycles
        w16 EcRam.BWRN (warnCap ())
        w16 EcRam.BLOW (lowCap ())
    do
        ram.[EcRam.BRTL] <- 7uy
        sync ()
    let describe () =
        $"""lid={(if lidOpen then "open" else "closed")} ac={(if acOnline then 1 else 0)} bat={(if bat.Present then 1 else 0)} pct={pct ()} remaining={bat.Remaining} full={bat.FullCapacity} state={batStateBits ()} rate={rate ()} voltage={voltage ()}"""
    let event (cmd: string) (qs: byte list) =
        sync ()
        nEvents <- nEvents + 1
        let qtext = qs |> List.map (fun q -> $"""0x{q:x2}""") |> String.concat ","
        log $"""ec: event n={nEvents} t_ns={clock.NowNs()} cmd='{cmd}' q={qtext} {describe ()}"""
        for q in qs do ec.Event q

    member _.LidOpen = lidOpen
    member _.AcOnline = acOnline
    member _.Battery = bat
    member _.Percent = pct ()
    member _.Events = nEvents
    member _.Describe() = describe ()

    /// One platform command (script line or ctl).  Returns an error text.
    member _.Command(line: string) : string option =
        let p = line.Split([| ' '; '\t' |], StringSplitOptions.RemoveEmptyEntries)
        let cmd = String.Join(" ", p)
        let num (s: string) =
            match Int32.TryParse s with
            | true, v -> Some v
            | _ -> None
        match p with
        | [| "lid"; ("open" | "close" as s) |] ->
            let want = (s = "open")
            if want = lidOpen then Some $"""lid already {s}"""
            else
                lidOpen <- want
                event cmd [ EcQuery.Lid ]
                None
        | [| "ac"; ("on" | "off" as s) |] ->
            let want = (s = "on")
            if want = acOnline then Some $"""ac already {s}"""
            else
                acOnline <- want
                event cmd [ EcQuery.Ac ]
                None
        | [| "battery"; "remove" |] ->
            if not bat.Present then Some "battery already removed"
            else
                bat.Present <- false
                event cmd [ EcQuery.BatInfo ]
                None
        | [| "battery"; "insert" |] ->
            if bat.Present then Some "battery already present"
            else
                bat.Present <- true
                event cmd [ EcQuery.BatInfo ]
                None
        | [| "battery"; n |] ->
            match num n with
            | Some v when v >= 0 && v <= 100 ->
                bat.Remaining <- (bat.FullCapacity * v + 50) / 100
                // the integer percentage Linux derives must come out as v
                while bat.Remaining * 100 / bat.FullCapacity < v do bat.Remaining <- bat.Remaining + 1
                event cmd [ EcQuery.BatStatus ]
                None
            | _ -> Some $"""battery: expected 0..100, remove or insert: {n}"""
        | [| "rate"; n |] ->
            match num n with
            | Some v when v >= 0 && v <= 0xffff ->
                bat.DischargeRate <- v
                event cmd [ EcQuery.BatStatus ]
                None
            | _ -> Some $"""rate: expected mW 0..65535: {n}"""
        | [| "key"; k |] ->
            match k with
            | "brightup" -> event cmd [ EcQuery.BrightUp ]; None
            | "brightdown" -> event cmd [ EcQuery.BrightDown ]; None
            | "power" -> event cmd [ EcQuery.Power ]; None
            | "volup" -> event cmd [ EcQuery.VolUp ]; None
            | "voldown" -> event cmd [ EcQuery.VolDown ]; None
            | "mute" -> event cmd [ EcQuery.Mute ]; None
            | _ -> Some $"""key: brightup, brightdown, volup, voldown, mute or power: {k}"""
        | [| "query"; q |] ->
            // raw query number, for firmware bring-up (no state change)
            let ok, v = Int32.TryParse((if q.StartsWith "0x" then q.Substring 2 else q), Globalization.NumberStyles.HexNumber, null)
            if ok && v > 0 && v < 256 then event cmd [ byte v ]; None
            else Some $"""query: expected hex 01..ff: {q}"""
        | _ -> Some $"""unknown command '{cmd}'"""

/// Scripted platform events:
///   start host MS | start guest   when to begin: at guest time MS, or when
///                                 the guest writes 0xA5 to EC RAM 0xF0
///   wait MS                       pause
///   <platform command>            lid open|close, ac on|off, battery N|remove|insert,
///                                 rate MW, key brightup|brightdown|volup|voldown|mute|power,
///                                 query XX
/// At the end the EC sets RAM 0xF2 = 0x5A.
type EcScript =
    { StartGuest: bool
      StartMs: float
      Steps: (float * string) list }   // (delay before, command)

module EcScript =
    let parse (text: string) : EcScript =
        let mutable startGuest = false
        let mutable startMs = 0.0
        let steps = ResizeArray<float * string>()
        let mutable delay = 0.0
        for raw in text.Split('\n') do
            let line = (match raw.IndexOf '#' with -1 -> raw | i -> raw.Substring(0, i)).Trim()
            if line <> "" then
                let p = line.Split([| ' '; '\t' |], StringSplitOptions.RemoveEmptyEntries)
                match p with
                | [| "start"; "guest" |] -> startGuest <- true
                | [| "start"; "host"; ms |] -> startGuest <- false; startMs <- float ms
                | [| "wait"; ms |] -> delay <- delay + float ms
                | _ ->
                    steps.Add((delay, String.Join(" ", p)))
                    delay <- 0.0
        { StartGuest = startGuest; StartMs = startMs; Steps = List.ofSeq steps }

type EcOptions =
    { Script: string option
      Gpe: int
      LatencyUs: float
      BurstLatencyUs: float
      Trace: bool }

module EcOptions =
    let defaults = { Script = None; Gpe = 0x16; LatencyUs = 20.0; BurstLatencyUs = 2.0; Trace = false }
    let parse (argv: string[]) =
        let mutable o = defaults
        let mutable i = 0
        let next () =
            i <- i + 1
            if i >= argv.Length then failwith $"""missing value for {argv.[i - 1]}"""
            argv.[i]
        let num (s: string) =
            if s.StartsWith "0x" then Convert.ToInt32(s.Substring 2, 16) else int s
        while i < argv.Length do
            match argv.[i] with
            | "--ec-script" -> o <- { o with Script = Some(next ()) }
            | "--ec-gpe" -> o <- { o with Gpe = num (next ()) }
            | "--ec-latency-us" -> o <- { o with LatencyUs = float (next ()) }
            | "--ec-burst-latency-us" -> o <- { o with BurstLatencyUs = float (next ()) }
            | "--ec-trace" -> o <- { o with Trace = true }
            | "--device" -> next () |> ignore
            | a when a.Trim() = "" -> ()
            | a -> failwith $"""unknown EC option {a}"""
            i <- i + 1
        o

/// The EC device as the platform host sees it: two 1-byte I/O windows, a
/// GPE line, and a command channel.
type EcModel(opts: EcOptions, clock: IClock, gpe: IIrqLine, log: Logger) =
    let ec = EcChip(clock, gpe, log, int64 (opts.LatencyUs * 1000.0), int64 (opts.BurstLatencyUs * 1000.0), opts.Trace)
    let platform = LaptopPlatform(ec, clock, log)
    let script = opts.Script |> Option.map (File.ReadAllText >> EcScript.parse)
    let mutable scriptStarted = false
    let mutable scriptDone = false
    let mutable scriptErrors = 0
    let runScript (s: EcScript) =
        scriptStarted <- true
        log $"""ec: script start t_ns={clock.NowNs()} steps={s.Steps.Length}"""
        let rec step (rest: (float * string) list) =
            match rest with
            | [] ->
                scriptDone <- true
                ec.Ram.[EcRam.HDON] <- 0x5Auy
                log $"""ec: script done t_ns={clock.NowNs()} errors={scriptErrors}"""
            | (delay, cmd) :: tail ->
                let go () =
                    match platform.Command cmd with
                    | Some err ->
                        scriptErrors <- scriptErrors + 1
                        log $"""ec: script error: {err}"""
                    | None -> ()
                    step tail
                if delay <= 0.0 then go ()
                else clock.Schedule(clock.NowNs() + int64 (delay * 1e6), go) |> ignore
        step s.Steps
    do
        ec.OnRamWrite <- fun a v ->
            if a = EcRam.ECOS then log $"""ec: os handshake ECOS={v}"""
            elif a = EcRam.BRTL then log $"""ec: backlight level {v}"""
            elif a = EcRam.HTRG then
                match script with
                | Some s when s.StartGuest && not scriptStarted && v = 0xA5uy -> runScript s
                | Some _ when scriptStarted -> log "ec: guest trigger ignored (script already started)"
                | _ -> log $"""ec: guest trigger 0x{v:x2} ignored"""
        log $"""ec: model up gpe=0x{opts.Gpe:x2} latency_us={opts.LatencyUs} {platform.Describe()}"""
        match script with
        | Some s when not s.StartGuest ->
            clock.Schedule(int64 (s.StartMs * 1e6), fun () -> runScript s) |> ignore
        | Some _ -> log "ec: script waits for the guest trigger (EC RAM 0xF0 = 0xA5)"
        | None -> ()

    /// (port, size) of the fixed I/O windows: data, command/status.
    member _.AuxIo = [| (0x62us, 1us); (0x66us, 1us) |]
    member _.IoRead(i: int, off: int) : byte =
        match i with
        | 0 when off = 0 -> ec.Read 0x62
        | 1 when off = 0 -> ec.Read 0x66
        | _ -> 0xffuy
    member _.IoWrite(i: int, off: int, v: byte) =
        match i with
        | 0 when off = 0 -> ec.Write(0x62, v)
        | 1 when off = 0 -> ec.Write(0x66, v)
        | _ -> ()
    member _.Chip = ec
    member _.Platform = platform
    member _.Gpe = opts.Gpe
    /// ctl channel: platform commands plus `status` and `script start`.
    member _.Control(cmd: string) : int =
        let c = cmd.Trim()
        log $"""ec: ctl '{c}'"""
        match c with
        | "status" ->
            log $"""ec: status {platform.Describe()} sts=0x{ec.Status:x2} pending={ec.PendingQueries} {ec.Counters}"""
            0
        | "script start" ->
            match script with
            | Some s when not scriptStarted -> runScript s; 0
            | _ -> log "ec: ctl error: no script or already started"; 1
        | _ ->
            match platform.Command c with
            | None -> 0
            | Some err -> log $"""ec: ctl error: {err}"""; 1
    member _.Reset() = ec.Reset()
    member _.RamHex = Convert.ToHexString(ec.Ram).ToLowerInvariant()
    member _.Summary() =
        $"""ec: summary events={platform.Events} script={(if scriptDone then "done" elif scriptStarted then "running" else "not-started")} script_errors={scriptErrors} pending={ec.PendingQueries} {ec.Counters}"""
