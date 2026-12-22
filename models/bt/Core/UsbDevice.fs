/// The Bluetooth controller as a USB device (Core 5.3 Vol 4 Part B, USB
/// transport): HCI commands as class requests on EP0, events on the
/// interrupt IN endpoint, ACL on the bulk pair, SCO on the isochronous
/// interface (HCI packets framed across isochronous transactions).
/// Chapter 9 standard requests come from the reference descriptors.
namespace FakeBt

open System
open System.Collections.Generic

type IUsbHost =
    abstract Wakeup : ep: int -> unit
    abstract SetAttached : bool -> unit
    abstract RemoteWakeup : unit -> unit

module UsbRc =
    let STALL = -1
    let NAK = -2

/// Vendor-specific EP0 / transport hooks (MediaTek register and WMT pipes).
type IUsbVendor =
    /// Some rc = handled (bytes returned / >= 0 accepted / STALL).
    abstract Control : setup: byte[] * data: byte[] * len: int -> int option
    /// a class request carrying an HCI command the vendor consumes itself
    abstract HciCommand : pkt: byte[] -> bool

type Descriptors =
    { Device: byte[]
      Config: byte[]
      Bos: byte[]
      Strings: (int * string) list
      Speedmask: int }

type BtUsbDevice(desc: Descriptors, ctl: Controller, host: IUsbHost, log: int -> string -> unit) =
    let evq = Queue<byte[]>()
    let aclq = Queue<byte[]>()
    let scoq = Queue<byte[]>()
    let scoOut = Array.zeroCreate<byte> (3 + ctl.Ident.ScoMtu)
    let mutable scoHead : byte[] = null
    let mutable scoInOff = 0
    let mutable scoOutLen = 0
    let mutable scoPacket = 0
    let alternates = Dictionary<struct (int * int), int>()
    /// interrupt endpoints as described: (address, interface, alternate setting)
    let intrEps = HashSet<struct (int * int * int)>()
    let clearScoRx () =
        scoq.Clear()
        scoHead <- null
        scoInOff <- 0
    let clearSco () =
        clearScoRx ()
        scoOutLen <- 0
    let hasConfigHeader =
        let cfg = desc.Config
        cfg.Length >= 9 && cfg.[0] >= 9uy && int cfg.[0] <= cfg.Length && cfg.[1] = 2uy && Le.u16 cfg 2 >= int cfg.[0]
    do
        if hasConfigHeader then
            let cfg = desc.Config
            let totalLen = min cfg.Length (Le.u16 cfg 2)
            let mutable off = 0
            let mutable iface = -1
            let mutable alt = 0
            let mutable walking = true
            while walking && off < totalLen do
                let rem = totalLen - off
                if rem < 2 then walking <- false
                else
                    let n = int cfg.[off]
                    if n < 2 || n > rem then walking <- false
                    else
                        match cfg.[off + 1] with
                        | 4uy ->
                            if n >= 9 then
                                iface <- int cfg.[off + 2]
                                alt <- int cfg.[off + 3]
                                let key = struct (iface, alt)
                                if not (alternates.ContainsKey key) then alternates.Add(key, 0)
                            else
                                iface <- -1
                        | 5uy when iface >= 0 && n >= 7 && cfg.[off + 3] &&& 3uy = 3uy ->
                            intrEps.Add(struct (int cfg.[off + 2], iface, alt)) |> ignore
                        | 5uy when iface = 1 && n >= 7 && cfg.[off + 2] = 0x83uy ->
                            alternates.[struct (iface, alt)] <- Le.u16 cfg (off + 4) &&& 0x7FF
                        | _ -> ()
                        off <- off + n
    let mutable evHead : byte[] = null
    let mutable evOff = 0
    let mutable address = 0
    let mutable config = 0
    let mutable remoteWakeup = false
    let altSetting = Dictionary<int, int>()
    let halted = HashSet<int>()
    /// ep is an interrupt endpoint of the current configuration and settings
    let activeIntr (ep: int) =
        config <> 0
        && intrEps |> Seq.exists (fun (struct (e, i, a)) ->
            e = ep && a = (match altSetting.TryGetValue i with | true, v -> v | _ -> 0))
    let outBuf = List<byte>()
    let mutable vendor : IUsbVendor option = None
    let mutable bulkCommands : unit -> bool = fun () -> false
    let mutable lint = 0
    let mutable evCount = 0L
    let mutable cmdCount = 0L
    let mutable aclIn = 0L
    let mutable aclOut = 0L
    let mutable pages = 0L
    let mutable auth = 0L
    let hw (msg: string) =
        lint <- lint + 1
        log 1 ($"HWLINT usb: {msg}")

    let intrEp = 0x81
    let bulkInEp = 0x82
    let bulkOutEp = 0x02

    // Remote wakeup.  The host enables the feature and only then suspends the
    // port, and the port ignores a resume signal unless it is suspended.  The
    // device is not told when that happens (hardware infers it from bus idle),
    // so while the feature is on and IN data waits, keep signalling: otherwise
    // data queued just before the suspend would never reach the host.
    let wakeRetryNs = 5_000_000L      // USB 2.0 7.1.7.7: resume only after 5 ms of idle
    let mutable wakeTimer = false
    let inPending () = not (isNull evHead) || evq.Count > 0 || aclq.Count > 0
    let rec signalWake () =
        if remoteWakeup && inPending () then
            host.RemoteWakeup()
            if not wakeTimer then
                wakeTimer <- true
                ctl.After(wakeRetryNs, fun () ->
                    wakeTimer <- false
                    signalWake ())
    let dropIn () =
        evq.Clear()
        aclq.Clear()
        evHead <- null
        evOff <- 0

    do
        ctl.OnEvent <- fun e ->
            evq.Enqueue e
            evCount <- evCount + 1L
            host.Wakeup intrEp
            signalWake ()
        ctl.OnAcl <- fun a ->
            aclq.Enqueue a
            aclIn <- aclIn + 1L
            host.Wakeup bulkInEp
            signalWake ()
        ctl.OnSco <- fun p ->
            // Cap latency and storage independently of the USB host's poll rate.
            if scoPacket > 0 && scoq.Count < ctl.Ident.ScoPkts then scoq.Enqueue p
        // Outstanding OUT TDs may still contain the tail of a packet for
        // the retired handle. Finish parsing it; the controller drops it.
        ctl.OnScoClosed <- clearScoRx

    member _.Controller = ctl
    member _.Speedmask = desc.Speedmask
    member _.Lint = lint
    member _.SetVendor(v: IUsbVendor) = vendor <- Some v
    /// While true, bulk OUT carries HCI commands (Intel bootloader Secure Send).
    member _.SetBulkCommands(f: unit -> bool) = bulkCommands <- f
    member _.Configuration = config
    member _.Summary() = $"cmds={cmdCount} events={evCount} aclOut={aclOut} aclIn={aclIn} pages={pages} auth={auth}"

    /// An event the vendor routes to the bulk IN endpoint.
    member _.BulkEvent(e: byte[]) =
        aclq.Enqueue e
        host.Wakeup bulkInEp
        signalWake ()

    member _.ConfigDescriptor(value: int) =
        if hasConfigHeader && value = int desc.Config.[5] then desc.Config else [||]

    /// Bus reset: back to the Default state with empty endpoint buffers.  The
    /// controller behind them (connections, firmware) keeps running.
    member this.PortReset() =
        address <- 0
        config <- 0
        altSetting.Clear()
        halted.Clear()
        remoteWakeup <- false
        outBuf.Clear()
        dropIn ()
        scoPacket <- 0
        clearSco ()

    member this.Detached() =
        address <- 0
        config <- 0
        altSetting.Clear()
        halted.Clear()
        remoteWakeup <- false
        outBuf.Clear()
        dropIn ()
        scoPacket <- 0
        clearSco ()

    // --------------------------------------------------------------- EP0
    member this.Control(setup: byte[], data: byte[], len: int) : int =
        let bmReq = int setup.[0]
        let bReq = int setup.[1]
        let wValue = Le.u16 setup 2
        let wIndex = Le.u16 setup 4
        let wLength = Le.u16 setup 6
        let typ = (bmReq >>> 5) &&& 3
        let recip = bmReq &&& 0x1F
        let reply (b: byte[]) =
            let n = min b.Length (min len wLength)
            Array.blit b 0 data 0 n
            n
        match vendor |> Option.bind (fun v -> v.Control(setup, data, len)) with
        | Some rc -> rc
        | None ->
        match typ with
        | 1 when bReq = 0 && recip <= 1 ->
            // HCI command packet (class request to the device or interface 0)
            let pkt = data.[0 .. len - 1]
            cmdCount <- cmdCount + 1L
            if pkt.Length >= 3 then
                let op = Le.u16 pkt 0
                if op = Op.CreateConn then pages <- pages + 1L
                elif op = Op.AuthRequested then auth <- auth + 1L
            if pkt.Length < 3 || pkt.Length <> 3 + int pkt.[2] then
                hw ($"malformed HCI command of {pkt.Length} bytes")
            let consumed = match vendor with Some v -> v.HciCommand pkt | None -> false
            if not consumed then ctl.Command pkt
            0
        | 0 ->
            match bReq with
            | 0x06 ->      // GET_DESCRIPTOR
                match wValue >>> 8 with
                | 1 -> reply desc.Device
                | 2 -> reply desc.Config
                | 15 when desc.Bos.Length > 0 -> reply desc.Bos
                | 3 ->
                    let idx = wValue &&& 0xFF
                    if idx = 0 then (if desc.Strings.IsEmpty then UsbRc.STALL else reply [| 4uy; 3uy; 0x09uy; 0x04uy |])
                    else
                        match desc.Strings |> List.tryFind (fun (i, _) -> i = idx) with
                        | Some (_, s) ->
                            let u = Text.Encoding.Unicode.GetBytes s
                            reply (Array.append [| byte (2 + u.Length); 3uy |] u)
                        | None -> UsbRc.STALL
                | _ -> UsbRc.STALL      // device qualifier etc.: a full-speed-only device stalls
            | 0x05 -> address <- wValue; 0
            | 0x09 ->
                if wValue <> 0 && (not hasConfigHeader || wValue <> int desc.Config.[5]) then UsbRc.STALL
                else
                    config <- wValue
                    altSetting.Clear()
                    halted.Clear()
                    scoPacket <- 0
                    clearSco ()
                    0
            | 0x08 -> reply [| byte config |]
            | 0x0B ->
                match alternates.TryGetValue(struct (wIndex, wValue)) with
                | true, packet when config <> 0 && recip = 1 ->
                    altSetting.[wIndex] <- wValue
                    for struct (e, i, _) in intrEps do
                        if i = wIndex then halted.Remove e |> ignore
                    if wIndex = 1 then
                        halted.Remove 0x83 |> ignore
                        halted.Remove 3 |> ignore
                        scoPacket <- packet
                        clearSco ()
                    0
                | _ -> UsbRc.STALL
            | 0x0A -> reply [| byte (match altSetting.TryGetValue wIndex with | true, a -> a | _ -> 0) |]
            | 0x00 ->      // GET_STATUS
                match recip with
                | 0 ->
                    let selfPowered = if hasConfigHeader && desc.Config.[7] &&& 0x40uy <> 0uy then 1uy else 0uy
                    reply [| selfPowered ||| (if remoteWakeup then 2uy else 0uy); 0uy |]
                | 2 -> reply [| (if halted.Contains wIndex then 1uy else 0uy); 0uy |]
                | _ -> reply [| 0uy; 0uy |]
            | 0x01 | 0x03 ->      // CLEAR / SET_FEATURE
                let set = bReq = 0x03
                match recip, wValue with
                | 0, 1 ->
                    remoteWakeup <- set
                    signalWake ()
                    0
                | 2, 0 ->
                    (if set then halted.Add wIndex |> ignore else halted.Remove wIndex |> ignore)
                    0
                | _ -> 0
            | _ -> UsbRc.STALL
        | _ ->
            hw ($"unexpected control request {bmReq:x2}/{bReq:x2}")
            UsbRc.STALL

    // ------------------------------------------------------- data endpoints
    member this.DataIn(ep: int, buf: byte[], len: int) : int =
        if halted.Contains ep then UsbRc.STALL
        elif ep = intrEp then
            if isNull evHead && evq.Count > 0 then
                evHead <- evq.Dequeue()
                evOff <- 0
            if isNull evHead then UsbRc.NAK
            else
                let n = min len (evHead.Length - evOff)
                Array.blit evHead evOff buf 0 n
                evOff <- evOff + n
                if evOff >= evHead.Length then evHead <- null
                n
        elif ep = bulkInEp then
            if aclq.Count = 0 then UsbRc.NAK
            else
                let a = aclq.Peek()
                if a.Length <= len then
                    aclq.Dequeue() |> ignore
                    Array.blit a 0 buf 0 a.Length
                    a.Length
                else
                    // the host reads in pieces: keep the rest for the next transfer
                    Array.blit a 0 buf 0 len
                    aclq.Dequeue() |> ignore
                    let rest = a.[len..]
                    let q = Array.ofSeq aclq
                    aclq.Clear()
                    aclq.Enqueue rest
                    for x in q do aclq.Enqueue x
                    len
        elif ep = 0x83 && scoPacket > 0 then
            let mutable pos = 0
            let limit = min len scoPacket
            let mutable more = true
            while more && pos < limit do
                if isNull scoHead && scoq.Count > 0 then
                    scoHead <- scoq.Dequeue()
                    scoInOff <- 0
                if isNull scoHead then more <- false
                else
                    let n = min (limit - pos) (scoHead.Length - scoInOff)
                    Array.blit scoHead scoInOff buf pos n
                    scoInOff <- scoInOff + n
                    pos <- pos + n
                    if scoInOff = scoHead.Length then scoHead <- null
            pos
        // MT7922 ISO-over-interrupt pipe: this controller has no isochronous
        // channels, so there is never data; idle is NAK, not an error.
        elif activeIntr ep then UsbRc.NAK
        else UsbRc.STALL

    member this.DataOut(ep: int, buf: byte[], len: int) : int =
        if halted.Contains ep then UsbRc.STALL
        elif ep = bulkOutEp then
            for i in 0 .. len - 1 do outBuf.Add buf.[i]
            let cmds = bulkCommands ()
            let mutable go = true
            while go do
                let hdr = if cmds then 3 else 4
                if outBuf.Count < hdr then go <- false
                else
                    let plen = if cmds then int outBuf.[2] else int outBuf.[2] ||| (int outBuf.[3] <<< 8)
                    if outBuf.Count < hdr + plen then go <- false
                    else
                        let pkt = outBuf.GetRange(0, hdr + plen).ToArray()
                        outBuf.RemoveRange(0, hdr + plen)
                        if cmds then
                            cmdCount <- cmdCount + 1L
                            match vendor with
                            | Some v when v.HciCommand pkt -> ()
                            | _ -> ctl.Command pkt
                        else
                            aclOut <- aclOut + 1L
                            ctl.AclFromHost pkt
            len
        elif ep = 3 && scoPacket > 0 && len <= scoPacket then
            let mutable pos = 0
            let mutable malformed = false
            while pos < len && not malformed do
                let target = if scoOutLen < 3 then 3 else 3 + int scoOut.[2]
                let n = min (target - scoOutLen) (len - pos)
                Array.blit buf pos scoOut scoOutLen n
                pos <- pos + n
                scoOutLen <- scoOutLen + n
                if scoOutLen >= 3 then
                    let size = 3 + int scoOut.[2]
                    if size > scoOut.Length then malformed <- true
                    elif scoOutLen = size then
                        ctl.ScoFromHost(scoOut, size)
                        scoOutLen <- 0
            if malformed then scoOutLen <- 0; UsbRc.STALL else len
        // ISO data can only name a handle that does not exist: discarded
        elif activeIntr ep then len
        else UsbRc.STALL
