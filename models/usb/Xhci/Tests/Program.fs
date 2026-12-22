/// Unit tests of the xHCI model without QEMU.  A small xHC driver (rings and
/// contexts in simulated guest RAM, registers through BAR0) runs the
/// controller and checks what it does to memory, registers and interrupts.
module FakeXhci.Tests.Program

open System
open FakeUsb
open FakeXhci
open FakeXhci.Regs

let mutable failures = 0
let check (name: string) (ok: bool) =
    if ok then printfn "ok   %s" name
    else
        failures <- failures + 1
        printfn "FAIL %s" name
let eq name (want: 'a) (got: 'a) =
    if want = got then check name true else check (sprintf "%s: want %A, got %A" name want got) false

type Bench(args: string) =
    let ram = Array.zeroCreate<byte> 0x400000
    let clock = ManualClock 1_000_000_000L
    let irqs = ResizeArray<int>()
    let logs = ResizeArray<string>()
    let mutable level = false
    let mutable msg = true
    let mutable brk = 0x10000
    let inside (a: uint64) n = a + uint64 n <= uint64 ram.Length
    let host =
        { new IXhciHost with
            member _.DmaRead(a, d, o, n) = inside a n && (Buffer.BlockCopy(ram, int a, d, o, n); true)
            member _.DmaWrite(a, s, o, n) = inside a n && (Buffer.BlockCopy(s, o, ram, int a, n); true)
            member _.IrqRaise v = irqs.Add v
            member _.IrqSetLevel on = level <- on
            member _.MsgIrqEnabled() = msg }
    let ctrl = XhciController(host, clock, XhciOptions.parse [| args |], logs.Add)
    do ctrl.Reset()
    member _.Ram = ram
    member _.Clock = clock
    member _.Irqs = irqs
    member _.Level = level
    member _.UseIntx() = msg <- false
    member _.Logs = logs
    member _.Ctrl = ctrl
    member _.R(off: int) = (let b = Array.zeroCreate 4 in ctrl.BarRead(uint64 off, b); u32 b 0)
    member _.W(off: int, v: uint32) = ctrl.BarWrite(uint64 off, BitConverter.GetBytes v)
    /// Command doorbell, and the time one command takes.
    member b.CmdDoorbell() =
        b.W(DbOff, 0u)
        clock.Advance 50_000L
    member _.W64(off: int, v: uint64) = ctrl.BarWrite(uint64 off, BitConverter.GetBytes v)
    member _.Alloc(n: int) =
        let a = brk
        brk <- (brk + n + 0xFFF) &&& ~~~0xFFF
        a
    member _.Ms(n: int) = clock.Advance(int64 n * 1_000_000L)

/// Producer ring with a toggle-cycle link at its end.
type Ring(b: Bench, trbs: int) =
    let bas = b.Alloc(trbs * 16)
    let mutable idx, cyc = 0, 1u
    member _.Base = uint64 bas
    member _.Tail = uint64 (bas + idx * 16), cyc
    /// Queue one TRB, its cycle bit valid; returns its address.
    member _.Push(typ: int, param: uint64, status: uint32, flags: uint32) =
        if idx = trbs - 1 then
            let chain = u32 b.Ram (bas + (idx - 1) * 16 + 12) &&& TRB_CH
            put64 b.Ram (bas + idx * 16) (uint64 bas)
            put32 b.Ram (bas + idx * 16 + 12) ((uint32 TRB_LINK <<< 10) ||| TRB_TC ||| chain ||| cyc)
            idx <- 0
            cyc <- cyc ^^^ 1u
        let a = bas + idx * 16
        put64 b.Ram a param
        put32 b.Ram (a + 8) status
        put32 b.Ram (a + 12) ((uint32 typ <<< 10) ||| flags ||| cyc)
        idx <- idx + 1
        uint64 a

type Event = { P: uint64; St: uint32; C: uint32 } with
    member e.Type = int (e.C >>> 10) &&& 0x3f
    member e.Cc = int (e.St >>> 24)
    member e.Len = int (e.St &&& 0xFFFFFFu)
    member e.Slot = int (e.C >>> 24)
    member e.Dci = int (e.C >>> 16) &&& 0x1f

let RT = RtsOff + 0x20
type Driver(b: Bench, erTrbs: int) =
    let cmds = Ring(b, 16)
    let segs = [| b.Alloc(erTrbs * 16); b.Alloc(erTrbs * 16) |]
    let dcbaa = b.Alloc 4096
    let csz = if b.R 0x10 &&& 4u <> 0u then 64 else 32
    let mutable seg, idx, ccs = 0, 0, 1u
    member val EpRings = Collections.Generic.Dictionary<int, Ring>() with get
    member val OutCtx = 0 with get, set
    member _.Csz = csz
    member _.Cmds = cmds
    member _.Start(intr: bool) =
        b.W(0x40, CMD_HCRST)
        b.W(0x78, b.R 0x04 &&& 0xFFu)
        let arr = b.Alloc 4096
        for i in 0 .. 3 do put64 b.Ram (arr + i * 8) (uint64 (b.Alloc 4096))
        put64 b.Ram dcbaa (uint64 arr)
        b.W64(0x70, uint64 dcbaa)
        b.W64(0x58, cmds.Base ||| 1UL)
        let erst = b.Alloc 4096
        for i in 0 .. 1 do
            put64 b.Ram (erst + i * 16) (uint64 segs.[i])
            put32 b.Ram (erst + i * 16 + 8) (uint32 erTrbs)
        b.W(RT + 8, 2u)
        b.W64(RT + 0x18, uint64 segs.[0])
        b.W64(RT + 0x10, uint64 erst)
        b.W(RT + 4, 0u)
        if intr then b.W(RT, 2u)
        b.W(0x40, CMD_RS ||| (if intr then CMD_INTE else 0u))
    /// Take every event off the ring; `ack` writes ERDP with EHB.
    member _.Events(?ack: bool) =
        let r = ResizeArray<Event>()
        let mutable go = true
        while go do
            let a = segs.[seg] + idx * 16
            if u32 b.Ram (a + 12) &&& 1u <> ccs then go <- false
            else
                r.Add { P = u64 b.Ram a; St = u32 b.Ram (a + 8); C = u32 b.Ram (a + 12) }
                idx <- idx + 1
                if idx = erTrbs then
                    idx <- 0
                    seg <- seg ^^^ 1
                    if seg = 0 then ccs <- ccs ^^^ 1u
        if defaultArg ack true then b.W64(RT + 0x18, uint64 (segs.[seg] + idx * 16) ||| 8UL)
        List.ofSeq r
    member d.Command(typ: int, param: uint64, flags: uint32) =
        let a = cmds.Push(typ, param, 0u, flags)
        b.CmdDoorbell()
        match d.Events() |> List.tryFind (fun e -> e.Type = EV_COMMAND && e.P = a) with
        | Some e -> e
        | None -> failwithf "no completion for command %d" typ
    member _.InputCtx(slot0: uint32, slot1: uint32, add: uint32, drop: uint32, eps: (int * int * int * int * uint64) list) =
        // eps: dci, type, mps, interval, ring
        let c = b.Alloc 4096
        put32 b.Ram c drop
        put32 b.Ram (c + 4) add
        put32 b.Ram (c + csz) slot0
        put32 b.Ram (c + csz + 4) slot1
        for dci, typ, mps, ival, ring in eps do
            let o = c + (dci + 1) * csz
            put32 b.Ram o (uint32 ival <<< 16)
            put32 b.Ram (o + 4) ((uint32 mps <<< 16) ||| (uint32 typ <<< 3) ||| 6u)
            put64 b.Ram (o + 8) (ring ||| 1UL)
        uint64 c
    member d.ResetPort(port: int) =
        b.W(PortBase + (port - 1) * 16, PORT_PP ||| PORT_PR)
        b.Ms 11
        b.W(PortBase + (port - 1) * 16, PORT_PP ||| PORT_CHANGES)
        d.Events() |> ignore
    /// Enable Slot + Address Device on an enabled port.
    member d.Address(port: int) =
        let slot = d.Command(CR_ENABLE_SLOT, 0UL, 0u).Slot
        d.OutCtx <- b.Alloc 4096
        put64 b.Ram (dcbaa + slot * 8) (uint64 d.OutCtx)
        let ring = Ring(b, 32)
        d.EpRings.[1] <- ring
        let speed = (b.R(PortBase + (port - 1) * 16) >>> 10) &&& 0xFu
        let ctx = d.InputCtx((1u <<< 27) ||| (speed <<< 20), uint32 port <<< 16, 3u, 0u, [ 1, 4, (if speed = 4u then 512 else 64), 0, ring.Base ])
        slot, d.Command(CR_ADDRESS, ctx, uint32 slot <<< 24)
    member d.Ring(slot: int, dci: int) = b.W(DbOff + slot * 4, uint32 dci)
    member d.Control(slot: int, bm: int, req: int, v: int, i: int, data: byte[], ?inLen: int) =
        let inLen = defaultArg inLen 0
        let len = max data.Length inLen
        let buf = b.Alloc(max len 1)
        Buffer.BlockCopy(data, 0, b.Ram, buf, data.Length)
        let r = d.EpRings.[1]
        let p = uint64 bm ||| (uint64 req <<< 8) ||| (uint64 v <<< 16) ||| (uint64 i <<< 32) ||| (uint64 len <<< 48)
        r.Push(TRB_SETUP, p, 8u, TRB_IDT) |> ignore
        if len > 0 then r.Push(TRB_DATA, uint64 buf, uint32 len, TRB_ISP ||| (if inLen > 0 then 0x10000u else 0u)) |> ignore
        r.Push(TRB_STATUS, 0UL, 0u, TRB_IOC ||| (if inLen > 0 then 0u else 0x10000u)) |> ignore
        d.Ring(slot, 1)
        let ev = d.Events() |> List.filter (fun e -> e.Type = EV_TRANSFER)
        let short = ev |> List.tryFind (fun e -> e.Cc = CC_SHORT)
        let got = if inLen = 0 then 0 else len - (match short with Some e -> e.Len | None -> 0)
        ev, Array.sub b.Ram buf got
    member d.Configure(slot: int, port: int, eps: (int * int * int * int) list) =
        let rings = [ for dci, typ, mps, iv in eps -> (let r = Ring(b, 32) in d.EpRings.[dci] <- r; dci, typ, mps, iv, r.Base) ]
        let last = eps |> List.map (fun (dci, _, _, _) -> dci) |> List.max
        let add = eps |> List.fold (fun a (dci, _, _, _) -> a ||| (1u <<< dci)) 1u
        d.Command(CR_CONFIG_EP, d.InputCtx(uint32 last <<< 27, uint32 port <<< 16, add, 0u, rings), uint32 slot <<< 24)
    member d.EpState(dci: int) = int (u32 b.Ram (d.OutCtx + dci * csz) &&& 7u)
    member d.SlotState = int (u32 b.Ram (d.OutCtx + 12) >>> 27)

let transfers = List.filter (fun (e: Event) -> e.Type = EV_TRANSFER)

let registers () =
    let b = Bench "--dev 1:msc --dev 5:msc"
    eq "caps: CAPLENGTH/HCIVERSION" 0x01100040u (b.R 0)
    eq "caps: 12 ports, 8 interrupters, 64 slots" 0x0C000840u (b.R 4)
    let one = Array.zeroCreate 1
    b.Ctrl.BarRead(3UL, one)
    eq "caps: byte read of HCIVERSION high" 1uy one.[0]
    // walk the extended capabilities like a driver
    let rec walk off acc =
        let v = b.R off
        let next = int (v >>> 8) &&& 0xff
        let acc = (off, int v &&& 0xff) :: acc
        if next = 0 then List.rev acc else walk (off + next * 4) acc
    let caps = walk (int (b.R 0x10 >>> 16) * 4) []
    eq "xecp: legacy, USB 3, USB 2" [ 1; 2; 2 ] (List.map snd caps)
    let usb3, usb2 = fst caps.[1], fst caps.[2]
    eq "xecp: port ranges" (0x401u, 0x805u) (b.R(usb3 + 8), b.R(usb2 + 8))
    eq "xecp: revisions" (3u, 2u) (b.R usb3 >>> 24, b.R usb2 >>> 24)
    eq "legsup: BIOS owned" 0x10000u (b.R ExtCap &&& 0x01010000u)
    b.W(ExtCap, b.R ExtCap ||| 0x01000000u)
    eq "legsup: handed to the OS" 0x01000000u (b.R ExtCap &&& 0x01010000u)
    eq "sts: halted after reset, with port changes to look at" (STS_HCH ||| STS_PCD) (b.R 0x44)
    eq "port 1: SuperSpeed trains to U0 by itself" (PORT_CCS ||| PORT_PED ||| PORT_PP ||| (4u <<< 10) ||| PORT_CSC) (b.R PortBase)
    eq "port 5: USB 2 waits for a reset in Polling" (PORT_CCS ||| (7u <<< 5) ||| PORT_PP ||| (3u <<< 10) ||| PORT_CSC) (b.R(PortBase + 0x40))
    eq "port 2: empty, RxDetect" (PORT_PP ||| (5u <<< 5)) (b.R(PortBase + 0x10))
    let m0 = b.R RtsOff
    b.Ms 1
    eq "mfindex: 8 microframes per ms" 8u ((b.R RtsOff - m0) &&& 0x3FFFu)
    eq "config: SBRN 3.0" (ValueSome 0x30u) (b.Ctrl.ConfigRead(0x60, 1))
    eq "config: the header is the host's" ValueNone (b.Ctrl.ConfigRead(0, 4))
    eq "no lint" 0 b.Ctrl.Lint

let enumeration (args: string) =
    let b = Bench("--dev 1:msc --dev 5:msc " + args)
    let d = Driver(b, 64)
    d.Start true
    let ev = d.Events()
    eq (args + " ports report at start") [ 1UL; 5UL ] (ev |> List.filter (fun e -> e.Type = EV_PORT) |> List.map (fun e -> e.P >>> 24))
    check (args + " start raises MSI-X vector 0") (b.Irqs.Count >= 1 && b.Irqs.[0] = 0)
    eq (args + " no-op command") CC_SUCCESS (d.Command(CR_NOOP, 0UL, 0u).Cc)
    b.W(PortBase + 0x40, PORT_PP ||| PORT_PR)
    check (args + " port reset takes time") (b.R(PortBase + 0x40) &&& PORT_PR <> 0u)
    b.Ms 11
    let sc = b.R(PortBase + 0x40)
    check (args + " port reset enables the port") (sc &&& (PORT_PED ||| PORT_PRC ||| PORT_PR) = (PORT_PED ||| PORT_PRC))
    d.Events() |> ignore
    let slot, e = d.Address 5
    eq (args + " address device") (CC_SUCCESS, SLOT_ADDRESSED) (e.Cc, d.SlotState)
    eq (args + " device address in the slot context") (uint32 slot) (u32 b.Ram (d.OutCtx + 12) &&& 0xFFu)
    let ev, dev = d.Control(slot, 0x80, 6, 0x100, 0, [||], 18)
    eq (args + " device descriptor") (18uy, 1uy, 64uy) (dev.[0], dev.[1], dev.[7])
    eq (args + " control: one event, for the status stage") [ CC_SUCCESS ] (ev |> List.map (fun e -> e.Cc))
    let ev, cfg = d.Control(slot, 0x80, 6, 0x200, 0, [||], 255)
    eq (args + " config descriptor, short data stage") 32 cfg.Length
    eq (args + " control short: data event then status") [ CC_SHORT; CC_SUCCESS ] (ev |> List.map (fun e -> e.Cc))
    let ev, _ = d.Control(slot, 0x80, 6, 0x4200, 0, [||], 8)
    eq (args + " unknown descriptor stalls and halts EP0") ([ CC_STALL ], EP_HALTED) (ev |> List.map (fun e -> e.Cc), d.EpState 1)
    let flags = (uint32 slot <<< 24) ||| (1u <<< 16)
    d.Ring(slot, 1)
    eq (args + " doorbell on a halted endpoint is ignored") EP_HALTED (d.EpState 1)
    eq (args + " set deq on a halted endpoint: context state error") CC_CTX_STATE (d.Command(CR_SET_DEQ, 0UL, flags).Cc)
    eq (args + " reset endpoint") (CC_SUCCESS, EP_STOPPED) (d.Command(CR_RESET_EP, 0UL, flags).Cc, d.EpState 1)
    let a, c = d.EpRings.[1].Tail
    eq (args + " set TR dequeue") CC_SUCCESS (d.Command(CR_SET_DEQ, a ||| uint64 c, flags).Cc)
    let _, dev = d.Control(slot, 0x80, 6, 0x100, 0, [||], 18)
    eq (args + " EP0 works again") (18, EP_RUNNING) (dev.Length, d.EpState 1)
    eq (args + " slot 9 is not enabled") CC_SLOT_DISABLED (d.Command(CR_STOP_EP, 0UL, (9u <<< 24) ||| (1u <<< 16)).Cc)
    eq (args + " disable slot") CC_SUCCESS (d.Command(CR_DISABLE_SLOT, 0UL, uint32 slot <<< 24).Cc)
    eq (args + " no lint") 0 b.Ctrl.Lint

let cbw (tag: uint32) (len: int) (dirIn: bool) (cdb: byte[]) =
    let c = Array.zeroCreate<byte> 31
    put32 c 0 0x43425355u
    put32 c 4 tag
    put32 c 8 (uint32 len)
    c.[12] <- if dirIn then 0x80uy else 0uy
    c.[14] <- byte cdb.Length
    Buffer.BlockCopy(cdb, 0, c, 15, cdb.Length)
    c

/// msc on `port`, configured: bulk OUT = EP 2 (DCI 4), bulk IN = EP 1 (DCI 3).
let mscSetup (b: Bench) (port: int) =
    let d = Driver(b, 64)
    d.Start true
    d.ResetPort port
    let slot, _ = d.Address port
    d.Control(slot, 0, 9, 1, 0, [||]) |> ignore
    let mps = if port <= 4 then 1024 else 512
    eq (sprintf "port %d: configure endpoint" port) (CC_SUCCESS, SLOT_CONFIGURED) (d.Configure(slot, port, [ 3, 6, mps, 0; 4, 2, mps, 0 ]).Cc, d.SlotState)
    d, slot

let bulk (port: int) =
    let n = sprintf "bulk port %d: " port
    let b = Bench "--dev 1:msc --dev 5:msc"
    let d, slot = mscSetup b port
    let out (data: byte[]) (split: int list) =
        let buf = b.Alloc(data.Length + 1)
        Buffer.BlockCopy(data, 0, b.Ram, buf, data.Length)
        let mutable o = 0
        split |> List.iteri (fun i len ->
            d.EpRings.[4].Push(TRB_NORMAL, uint64 (buf + o), uint32 len, (if i = split.Length - 1 then TRB_IOC else TRB_CH)) |> ignore
            o <- o + len)
        d.Ring(slot, 4)
    let inp (split: int list) =
        let buf = b.Alloc(List.sum split + 1)
        let mutable o = 0
        split |> List.iteri (fun i len ->
            d.EpRings.[3].Push(TRB_NORMAL, uint64 (buf + o), uint32 len, TRB_ISP ||| (if i = split.Length - 1 then TRB_IOC else TRB_CH)) |> ignore
            o <- o + len)
        d.Ring(slot, 3)
        buf
    let csw tag =
        let a = inp [ 13 ]
        let e = d.Events() |> transfers
        eq (n + "CSW event") [ CC_SUCCESS, 0 ] (e |> List.map (fun e -> e.Cc, e.Len))
        eq (n + "CSW signature and tag") (0x53425355u, tag) (u32 b.Ram a, u32 b.Ram (a + 4))
        u32 b.Ram (a + 8), b.Ram.[a + 12]
    // WRITE(10) of 8 sectors at LBA 5 from a chained TD that crosses the link TRB later on
    let data = Array.init 4096 (fun i -> byte (i * 7 + i / 256))
    let rw op lba = [| op; 0uy; 0uy; 0uy; 0uy; byte lba; 0uy; 0uy; 8uy; 0uy |]
    for round in 1 .. 12 do
        out (cbw (uint32 round) 4096 false (rw 0x2Auy (5 * round))) [ 31 ]
        out data [ 1000; 3000; 96 ]
        d.Events() |> ignore
        if round = 1 then eq (n + "write status") (0u, 0uy) (csw 1u) else (inp [ 13 ] |> ignore; d.Events() |> ignore)
    check (n + "disk holds the data (across ring wraps)") (
        let disk = (b.Ctrl.Device port :?> MassStorageModel).Disk
        seq { 1 .. 12 } |> Seq.forall (fun r -> Array.sub disk (5 * r * 512) 2560 = Array.sub data 0 2560))
    // the IN TD queued before its CBW: NAK, then completed by the device's wakeup path
    out (cbw 50u 4096 true (rw 0x28uy 60)) [ 31 ]
    let a = inp [ 100; 3996 ]
    let e = d.Events() |> transfers |> List.filter (fun e -> e.Dci = 3)
    eq (n + "read: one event for the chained TD") [ CC_SUCCESS, 0 ] (e |> List.map (fun e -> e.Cc, e.Len))
    check (n + "read back") (Array.sub b.Ram a 4096 = data)
    eq (n + "read status") (0u, 0uy) (csw 50u)
    // short packet in the first TRB of a chained TD
    out (cbw 51u 100 true [| 0x12uy; 0uy; 0uy; 0uy; 36uy; 0uy |]) [ 31 ]
    d.Events() |> ignore
    inp [ 50; 50 ] |> ignore
    let e = d.Events() |> transfers
    eq (n + "short packet: one event with the residue") [ CC_SHORT, 14 ] (e |> List.map (fun e -> e.Cc, e.Len))
    eq (n + "short packet residue in the CSW") (64u, 0uy) (csw 51u)
    // unsupported command: the IN pipe stalls, recovers, then reports the failure
    out (cbw 52u 36 true [| 0xEEuy; 0uy; 0uy; 0uy; 0uy; 0uy |]) [ 31 ]
    d.Events() |> ignore
    inp [ 36 ] |> ignore
    eq (n + "stall halts the endpoint") ([ CC_STALL ], EP_HALTED) (d.Events() |> transfers |> List.map (fun e -> e.Cc), d.EpState 3)
    let flags = (uint32 slot <<< 24) ||| (3u <<< 16)
    d.Command(CR_RESET_EP, 0UL, flags) |> ignore
    let t, c = d.EpRings.[3].Tail
    d.Command(CR_SET_DEQ, t ||| uint64 c, flags) |> ignore
    d.Control(slot, 2, 1, 0, 0x81, [||]) |> ignore
    eq (n + "failed command status after recovery") (36u, 1uy) (csw 52u)
    // a TD the device NAKs, then Stop Endpoint
    let trb = d.EpRings.[3].Push(TRB_NORMAL, uint64 (b.Alloc 64), 13u, TRB_IOC)
    d.Ring(slot, 3)
    eq (n + "NAK: nothing happens") 0 (d.Events() |> transfers).Length
    d.Cmds.Push(CR_STOP_EP, 0UL, 0u, flags) |> ignore
    b.CmdDoorbell()
    match d.Events() with
    | [ x; y ] ->
        eq (n + "stop: Stopped event for the TD, then the completion") (EV_TRANSFER, CC_STOPPED, trb, 13, EV_COMMAND) (x.Type, x.Cc, x.P, x.Len, y.Type)
    | l -> check (n + sprintf "stop events %A" l) false
    eq (n + "stopped dequeue pointer") trb (u64 b.Ram (d.OutCtx + 3 * d.Csz + 8) &&& ~~~0xFUL)
    eq (n + "stop again: context state error") CC_CTX_STATE (d.Command(CR_STOP_EP, 0UL, flags).Cc)
    // restart it and pull the cable: the transfer fails, the port reports
    d.Ring(slot, 3)
    b.Ctrl.Command(sprintf "dev %d unplug" port) |> ignore
    b.Ms 1
    let e = d.Events()
    eq (n + "unplug: transaction error") [ CC_TRANSACTION ] (e |> transfers |> List.map (fun e -> e.Cc))
    check (n + "unplug: port status change") (e |> List.exists (fun e -> e.Type = EV_PORT && int (e.P >>> 24) = port))
    eq (n + "unplug: CCS and PED clear, CSC set") PORT_CSC (b.R(PortBase + (port - 1) * 16) &&& (PORT_CCS ||| PORT_PED ||| PORT_CSC))
    eq (n + "no lint") 0 b.Ctrl.Lint

let audio () =
    let b = Bench "--dev 6:dock-audio"
    let d = Driver(b, 64)
    d.Start true
    d.ResetPort 6
    eq "audio: full speed" 1u ((b.R(PortBase + 0x50) >>> 10) &&& 0xFu)
    let slot, _ = d.Address 6
    d.Control(slot, 0, 9, 1, 0, [||]) |> ignore
    // EP 1 OUT iso (DCI 2), EP 4 IN interrupt (DCI 9); FS interval 1 ms = 2^3 microframes
    eq "audio: configure" CC_SUCCESS (d.Configure(slot, 6, [ 2, 1, 384, 3; 9, 7, 35, 3 ]).Cc)
    d.Control(slot, 1, 11, 1, 2, [||]) |> ignore
    let buf = b.Alloc 4096
    let packet k =
        for i in 0 .. 47 do
            let v = ((k * 48 + i) * 3 + 0x1234) &&& 0xFFFF
            let r = v ^^^ 0x5A5A
            for j, x in [ 0, v; 1, v >>> 8; 2, r; 3, r >>> 8 ] do b.Ram.[buf + k * 192 + i * 4 + j] <- byte x
        uint64 (buf + k * 192)
    let isoch k fl = d.EpRings.[2].Push(TRB_ISOCH, packet k, 192u, fl)
    for k in 0 .. 7 do isoch k (TRB_SIA ||| TRB_IOC ||| (if k < 7 then TRB_BEI else 0u)) |> ignore
    b.Irqs.Clear()
    d.Ring(slot, 2)
    eq "iso: nothing before its frame" 0 (d.Events() |> transfers).Length
    b.Ms 4
    let e = d.Events() |> transfers
    check "iso: one TD per millisecond" (e.Length = 4 && e |> List.forall (fun e -> e.Cc = CC_SUCCESS))
    eq "iso: BEI holds the interrupt back" 0 b.Irqs.Count
    b.Ms 6
    let e = d.Events() |> transfers
    eq "iso: the rest, then one underrun" [ 1; 1; 1; 1; CC_UNDERRUN ] (e |> List.map (fun e -> e.Cc))
    check "iso: interrupt for the last TD" (b.Irqs.Count > 0)
    // frame IDs: two frames ahead is served then, a past frame is missed
    let frame () = (b.R RtsOff >>> 3) &&& 0x7FFu
    let f = frame ()
    isoch 8 (TRB_IOC ||| (((f + 3u) &&& 0x7FFu) <<< 20)) |> ignore
    d.Ring(slot, 2)
    b.Ms 2
    eq "iso: frame ID not reached" 0 (d.Events() |> transfers).Length
    b.Ms 2
    eq "iso: frame ID reached" [ CC_SUCCESS ] (d.Events() |> transfers |> List.map (fun e -> e.Cc) |> List.truncate 1)
    b.Ms 3
    d.Events() |> ignore
    isoch 9 (TRB_IOC ||| (((frame () - 5u) &&& 0x7FFu) <<< 20)) |> ignore
    d.Ring(slot, 2)
    eq "iso: past frame ID is a Missed Service Error" [ CC_MISSED ] (d.Events() |> transfers |> List.map (fun e -> e.Cc))
    // Linux looks at the endpoint context when it handles an event, so dropping an
    // endpoint must not overtake an underrun still held back by moderation (40 us)
    b.W(RT + 4, 160u)
    b.Irqs.Clear()
    let ctx = d.InputCtx(9u <<< 27, 6u <<< 16, 1u, 1u <<< 2, [])
    d.Cmds.Push(CR_CONFIG_EP, ctx, 0u, uint32 slot <<< 24) |> ignore
    b.W(DbOff, 0u)
    b.Clock.Advance 40_000L
    eq "command time: the endpoint outlives the moderation interval" EP_RUNNING (d.EpState 2)
    b.Clock.Advance 10_000L
    eq "command time: then it is dropped" EP_DISABLED (d.EpState 2)
    d.Events() |> ignore
    // an endpoint being dropped does not raise its underrun any more
    d.Command(CR_CONFIG_EP, d.InputCtx(9u <<< 27, 6u <<< 16, 5u, 0u, [ 2, 1, 384, 3, (let r = Ring(b, 32) in d.EpRings.[2] <- r; r.Base) ]), uint32 slot <<< 24) |> ignore
    isoch 9 (TRB_SIA ||| TRB_IOC) |> ignore
    d.Ring(slot, 2)
    while (d.Events() |> transfers).Length = 0 do b.Clock.Advance 1_000L
    b.Clock.Advance 980_000L      // the underrun is due in about 20 us
    d.Cmds.Push(CR_CONFIG_EP, ctx, 0u, uint32 slot <<< 24) |> ignore
    b.W(DbOff, 0u)
    b.Ms 2
    eq "no underrun from an endpoint being dropped" [ EV_COMMAND ] (d.Events() |> List.map (fun e -> e.Type))
    // interrupt IN: NAK until the button, one report per interval
    let rep = b.Alloc 256
    for k in 0 .. 1 do d.EpRings.[9].Push(TRB_NORMAL, uint64 (rep + k * 64), 35u, TRB_ISP ||| TRB_IOC) |> ignore
    d.Ring(slot, 9)
    eq "interrupt: NAK" 0 (d.Events() |> transfers).Length
    eq "ctl: button" 0 (b.Ctrl.Command "dev 6 button mute")
    b.Clock.Advance 10_000L
    eq "interrupt: first report, short" [ CC_SHORT, 33 ] (d.Events() |> transfers |> List.map (fun e -> e.Cc, e.Len))
    b.Ms 2
    eq "interrupt: second report in the next interval" 1 (d.Events() |> transfers).Length
    eq "interrupt: press then release" (4uy, 0uy) (b.Ram.[rep + 1], b.Ram.[rep + 65])
    b.Ctrl.Finish()
    check "audio: device saw every frame" (b.Logs |> Seq.exists (fun l -> l.Contains "pattern ok 480 bad 0"))
    eq "audio: no lint" 0 b.Ctrl.Lint

let eventRing () =
    // two 16-TRB segments, software not consuming
    let b = Bench "--dev 5:msc"
    let d = Driver(b, 16)
    d.Start false
    d.Events() |> ignore
    let sent = [ for _ in 1 .. 40 -> (let a = d.Cmds.Push(CR_NOOP, 0UL, 0u, 0u) in b.CmdDoorbell(); a) ]
    let first = d.Events()
    eq "full ring: last event says so" (EV_HC, CC_ER_FULL) (let e = List.last first in e.Type, e.Cc)
    check "full ring: never overwrites unread events" (first.Length = 31)
    let rec drain acc = match d.Events() with [] -> acc | l -> drain (acc @ l)
    let all = first @ drain []
    eq "full ring: every completion arrives once, in order" sent (all |> List.filter (fun e -> e.Type = EV_COMMAND) |> List.map (fun e -> e.P))

let interrupts () =
    let b = Bench ""
    let d = Driver(b, 64)
    d.Start true
    d.Events() |> ignore
    b.Irqs.Clear()
    let noop () = d.Cmds.Push(CR_NOOP, 0UL, 0u, 0u) |> ignore; b.CmdDoorbell()
    noop ()
    noop ()
    eq "EHB: one interrupt until software clears it" 1 b.Irqs.Count
    check "EINT set, IP auto-cleared" (b.R 0x44 &&& STS_EINT <> 0u && b.R RT &&& 1u = 0u)
    b.W(0x44, STS_EINT)
    eq "EINT is write 1 to clear" 0u (b.R 0x44 &&& STS_EINT)
    d.Events() |> ignore
    eq "no interrupt for consumed events" 1 b.Irqs.Count
    b.W(RT + 4, 4000u)      // 1 ms
    noop ()
    d.Events() |> ignore
    noop ()
    eq "IMOD delays the next interrupt" 2 b.Irqs.Count
    b.Ms 1
    eq "IMOD: it comes after the interval" 3 b.Irqs.Count
    // software that takes one of two events and clears EHB is interrupted again
    // (Linux leaves its event loop early after an event it rejects)
    let b = Bench ""
    let d = Driver(b, 64)
    d.Start true
    d.Events() |> ignore
    b.W(RT + 4, 4000u)
    let noop () = d.Cmds.Push(CR_NOOP, 0UL, 0u, 0u) |> ignore; b.CmdDoorbell()
    noop ()
    d.Events() |> ignore
    b.Irqs.Clear()
    let erdp = b.R(RT + 0x18) &&& ~~~0xFu
    noop ()
    noop ()                 // both inside the moderation interval
    b.Ms 1
    eq "two events, one interrupt" 1 b.Irqs.Count
    b.W64(RT + 0x18, uint64 (erdp + 16u) ||| 8UL)
    b.Ms 1
    eq "an event left on the ring interrupts again" 2 b.Irqs.Count
    d.Events() |> ignore
    b.Ms 2
    eq "an empty ring does not" 2 b.Irqs.Count
    // INTx
    let b = Bench ""
    b.UseIntx()
    let d = Driver(b, 64)
    d.Start true
    d.Cmds.Push(CR_NOOP, 0UL, 0u, 0u) |> ignore
    b.CmdDoorbell()
    check "INTx: asserted, IP stays" (b.Level && b.R RT &&& 1u = 1u)
    b.W(RT, 3u)
    check "INTx: clearing IP deasserts" (not b.Level)
    d.Events() |> ignore
    check "INTx: still quiet after ERDP" (not b.Level)

let commandRing () =
    let b = Bench ""
    let d = Driver(b, 64)
    d.Start true
    d.Events() |> ignore
    let a1 = d.Cmds.Push(CR_NOOP, 0UL, 0u, 0u)
    d.Cmds.Push(CR_NOOP, 0UL, 0u, 0u) |> ignore
    b.W(DbOff, 0u)
    eq "command ring: running, nothing complete yet" (8u, 0) (b.R 0x58 &&& 8u, d.Events().Length)
    b.Clock.Advance 50_000L
    eq "command ring: one at a time" [ a1 ] (d.Events() |> List.map (fun e -> e.P))
    b.W(0x58, 4u)
    eq "command abort: Command Ring Stopped, CRR clear" ([ a1 + 16UL, CC_CMD_STOPPED ], 0u) (d.Events() |> List.map (fun e -> e.P, e.Cc), b.R 0x58 &&& 8u)
    b.Ms 1
    eq "command abort: the queued command did not run" 0 (d.Events().Length)
    b.CmdDoorbell()
    eq "command ring: resumes at the queued command" [ a1 + 16UL, CC_SUCCESS ] (d.Events() |> List.map (fun e -> e.P, e.Cc))

let states () =
    let b = Bench "--dev 1:msc --dev 5:msc"
    let d, slot = mscSetup b 5
    // suspend and resume of a USB 2 port
    let ps = PortBase + 0x40
    b.W(ps, PORT_PP ||| PORT_LWS ||| (3u <<< 5))
    eq "suspend: U3" 3u ((b.R ps >>> 5) &&& 0xFu)
    b.W(ps, PORT_PP ||| PORT_LWS ||| (15u <<< 5))
    b.W(ps, PORT_PP ||| PORT_LWS)
    check "resume: U0 with PLC" (b.R ps &&& 0x1E0u = 0u && b.R ps &&& PORT_PLC <> 0u)
    // controller save/restore keeps the event ring position
    let e = d.Command(CR_NOOP, 0UL, 0u)
    eq "before save" CC_SUCCESS e.Cc
    b.W(0x40, 0u)
    check "stopped" (b.R 0x44 &&& STS_HCH <> 0u)
    let ba, dq = b.R(RT + 0x10), b.R(RT + 0x18)
    let a, c = d.Cmds.Tail
    b.W(0x40, CMD_CSS)
    b.W64(RT + 0x18, uint64 (dq &&& ~~~15u))
    b.W64(RT + 0x10, uint64 ba)
    b.W(0x40, CMD_CRS)
    eq "restore: no error" 0u (b.R 0x44 &&& STS_SRE)
    // the command ring pointer is 64-byte aligned: a driver starts a fresh one
    let fresh = Ring(b, 16)
    ignore (a, c)
    b.W64(0x58, fresh.Base ||| 1UL)
    b.W(0x40, CMD_RS ||| CMD_INTE)
    fresh.Push(CR_NOOP, 0UL, 0u, 0u) |> ignore
    b.CmdDoorbell()
    eq "restore: events continue where they stopped" [ EV_COMMAND ] (d.Events() |> List.filter (fun e -> e.Type = EV_COMMAND) |> List.map (fun e -> e.Type))
    fresh.Push(CR_RESET_DEV, 0UL, 0u, uint32 slot <<< 24) |> ignore
    b.CmdDoorbell()
    eq "reset device: default state, endpoints gone" (SLOT_DEFAULT, EP_DISABLED) (d.Events() |> ignore; d.SlotState, d.EpState 3)
    // driver errors are caught, not executed
    let lint = b.Ctrl.Lint
    b.W(DbOff + slot * 4, 3u)
    eq "doorbell of a disabled endpoint is lint" (lint + 1) b.Ctrl.Lint
    b.W(0x40, 0u)
    b.W(0x40, CMD_HCRST)
    b.W(0x40, CMD_CRS)
    check "restore after a reset: SRE" (b.R 0x44 &&& STS_SRE <> 0u)
    // DMA outside memory
    let b = Bench ""
    let d = Driver(b, 64)
    d.Start true
    b.W(0x40, 0u)
    b.W64(0x58, 0xFFFF0000UL ||| 1UL)
    b.W(0x40, CMD_RS)
    b.CmdDoorbell()
    check "bad command ring: host system error, halted" (b.R 0x44 &&& (STS_HSE ||| STS_HCH) = (STS_HSE ||| STS_HCH))

let options () =
    let bad (a: string) = try XhciOptions.parse [| a |] |> ignore; false with _ -> true
    check "options: bad flags are refused"
        ([ "--dev 13:msc"; "--dev 5:msc --dev 5:c270"; "--csz 48"; "--dev msc"; "--intrs 0"; "--bogus" ] |> List.forall bad)
    check "options: a USB 2 device does not fit a USB 3 port" (try Bench "--dev 1:c270" |> ignore; false with _ -> true)

[<EntryPoint>]
let main _ =
    registers ()
    enumeration ""
    enumeration "--csz 64"
    bulk 5
    bulk 1
    audio ()
    eventRing ()
    interrupts ()
    commandRing ()
    states ()
    options ()
    printfn "%s" (if failures = 0 then "ALL PASS" else sprintf "%d FAILED" failures)
    if failures = 0 then 0 else 1
