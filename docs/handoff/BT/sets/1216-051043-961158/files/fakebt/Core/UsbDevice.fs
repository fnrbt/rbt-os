/// The Bluetooth controller as a USB device (Core 5.3 Vol 4 Part B, USB
/// transport): HCI commands as class requests on EP0, events on the
/// interrupt IN endpoint, ACL on the bulk pair, SCO on the isochronous
/// interface (alternate settings accepted; voice data is silence).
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
    let mutable evHead : byte[] = null
    let mutable evOff = 0
    let mutable address = 0
    let mutable config = 0
    let mutable remoteWakeup = false
    let altSetting = Dictionary<int, int>()
    let halted = HashSet<int>()
    let outBuf = List<byte>()
    let mutable vendor : IUsbVendor option = None
    let mutable bulkCommands : unit -> bool = fun () -> false
    let mutable lint = 0
    let mutable evCount = 0L
    let mutable cmdCount = 0L
    let mutable aclIn = 0L
    let mutable aclOut = 0L
    let hw (msg: string) =
        lint <- lint + 1
        log 1 ($"HWLINT usb: {msg}")

    let intrEp = 0x81
    let bulkInEp = 0x82
    let bulkOutEp = 0x02

    do
        ctl.OnEvent <- fun e ->
            evq.Enqueue e
            evCount <- evCount + 1L
            host.Wakeup intrEp
            if remoteWakeup then host.RemoteWakeup()
        ctl.OnAcl <- fun a ->
            aclq.Enqueue a
            aclIn <- aclIn + 1L
            host.Wakeup bulkInEp
            if remoteWakeup then host.RemoteWakeup()

    member _.Controller = ctl
    member _.Speedmask = desc.Speedmask
    member _.Lint = lint
    member _.SetVendor(v: IUsbVendor) = vendor <- Some v
    /// While true, bulk OUT carries HCI commands (Intel bootloader Secure Send).
    member _.SetBulkCommands(f: unit -> bool) = bulkCommands <- f
    member _.Configuration = config
    member _.Summary() = $"cmds={cmdCount} events={evCount} aclOut={aclOut} aclIn={aclIn}"

    /// An event the vendor routes to the bulk IN endpoint.
    member _.BulkEvent(e: byte[]) =
        aclq.Enqueue e
        host.Wakeup bulkInEp

    member _.ConfigDescriptor(value: int) =
        if value = int desc.Config.[5] then desc.Config else [||]

    member this.PortReset() =
        address <- 0
        config <- 0
        altSetting.Clear()
        halted.Clear()
        remoteWakeup <- false
        outBuf.Clear()

    member this.Detached() =
        evq.Clear(); aclq.Clear(); evHead <- null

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
                if wValue = 0 then config <- 0; 0
                elif wValue = int desc.Config.[5] then
                    config <- wValue
                    altSetting.Clear()
                    halted.Clear()
                    0
                else UsbRc.STALL
            | 0x08 -> reply [| byte config |]
            | 0x0B ->
                if config = 0 then UsbRc.STALL
                else
                    altSetting.[wIndex] <- wValue
                    halted.Clear()
                    0
            | 0x0A -> reply [| byte (match altSetting.TryGetValue wIndex with | true, a -> a | _ -> 0) |]
            | 0x00 ->      // GET_STATUS
                match recip with
                | 0 -> reply [| (if desc.Config.[7] &&& 0x40uy <> 0uy then 1uy else 0uy) ||| (if remoteWakeup then 2uy else 0uy); 0uy |]
                | 2 -> reply [| (if halted.Contains wIndex then 1uy else 0uy); 0uy |]
                | _ -> reply [| 0uy; 0uy |]
            | 0x01 | 0x03 ->      // CLEAR / SET_FEATURE
                let set = bReq = 0x03
                match recip, wValue with
                | 0, 1 -> remoteWakeup <- set; 0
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
        elif ep &&& 0x0F = 3 then 0      // SCO in: silence (zero-length)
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
        elif ep &&& 0x0F = 3 then len
        else UsbRc.STALL
