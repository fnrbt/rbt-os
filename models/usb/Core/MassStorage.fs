/// USB mass storage: one LUN behind Bulk-Only Transport 1.0 (class 08/06/50),
/// high speed or SuperSpeed depending on the port it is attached to.  A RAM
/// disk with 512-byte sectors.  It is the bulk IN + bulk OUT + STALL recovery
/// device for the xHCI model (Xhci/): the cameras only have IN endpoints and
/// the dock audio only iso/interrupt ones.
///
/// BOT rules followed (section numbers of the BOT 1.0 specification):
///   5.1/6.2 a CBW is valid only when 31 bytes long, signed and addressed to
///           LUN 0; an invalid one stalls both pipes until Reset Recovery;
///   6.7.2   Hi > Di: whatever data exists is sent; the IN pipe is halted when
///           there is none, and the CSW follows once the halt is cleared;
///   6.7.3   Ho > Do: the data the command does not want makes the OUT pipe
///           stall; the CSW reports the residue;
///   3.1/3.2 Mass Storage Reset and Get Max LUN.
namespace FakeUsb

open System
open System.Collections.Generic
open System.Text

type private BotState =
    | Command
    | DataIn
    | DataOut
    | Status
    /// invalid CBW: both pipes stall until Bulk-Only Mass Storage Reset
    | Dead

type MassStorageModel(sectors: int, serial: string, log: string -> unit, host: IUsbHost) =
    let blockSize = 512
    let epIn, epOut = 0x81, 0x02
    let disk : byte[] = Array.zeroCreate (sectors * blockSize)
    let le16 (v: int) = [| byte v; byte (v >>> 8) |]
    let be16 (b: byte[]) o = (int b.[o] <<< 8) ||| int b.[o + 1]
    let be32 (b: byte[]) o = (uint32 b.[o] <<< 24) ||| (uint32 b.[o + 1] <<< 16) ||| (uint32 b.[o + 2] <<< 8) ||| uint32 b.[o + 3]
    let toBe32 (v: uint32) = [| byte (v >>> 24); byte (v >>> 16); byte (v >>> 8); byte v |]
    let toBe64 (v: uint64) = Array.append (toBe32 (uint32 (v >>> 32))) (toBe32 (uint32 v))
    let padded (n: int) (s: string) = Encoding.ASCII.GetBytes((s.PadRight n).Substring(0, n))

    // ---- chapter 9
    let mutable speed = 2
    let mutable address = 0
    let mutable config = 0
    let mutable remoteWakeup = false
    let mutable u1, u2 = false, false
    let halted = HashSet<int>()
    let super () = speed = 3
    let strings = [| ""; "RBT"; "Fake USB Disk"; serial |]
    let deviceDesc () =
        Array.concat
            [ [| 18uy; 1uy |]; le16 (if super () then 0x0300 else 0x0200); [| 0uy; 0uy; 0uy; (if super () then 9uy else 64uy) |]
              le16 0x46f4; le16 0x0001; le16 0x0100; [| 1uy; 2uy; 3uy; 1uy |] ]
    let configDesc () =
        let ep (a: int) =
            Array.concat
                [ [| 7uy; 5uy; byte a; 2uy |]; le16 (if super () then 1024 else 512); [| 0uy |]
                  (if super () then [| 6uy; 0x30uy; 15uy; 0uy; 0uy; 0uy |] else [||]) ]
        let body = Array.concat [ [| 9uy; 4uy; 0uy; 0uy; 2uy; 8uy; 6uy; 0x50uy; 0uy |]; ep epIn; ep epOut ]
        Array.concat [ [| 9uy; 2uy |]; le16 (9 + body.Length); [| 1uy; 1uy; 0uy; 0x80uy; (if super () then 112uy else 250uy) |]; body ]
    let bos =
        [| 5uy; 15uy; 22uy; 0uy; 2uy
           7uy; 16uy; 2uy; 2uy; 0uy; 0uy; 0uy                      // USB 2.0 extension (LPM)
           10uy; 16uy; 3uy; 0uy; 0x0cuy; 0uy; 2uy; 1uy; 0uy; 0uy |] // SuperSpeed: HS + SS
    // same class data at full speed: the host must know we lose speed there
    let qualifier = [| 10uy; 6uy; 0uy; 2uy; 0uy; 0uy; 0uy; 64uy; 1uy; 0uy |]

    // ---- BOT / SCSI
    let mutable state = Command
    let mutable tag = 0u
    let mutable expected = 0            // dCBWDataTransferLength
    let mutable hostIn = false
    let mutable moved = 0
    let mutable csw = 0uy
    let mutable inData : byte[] = [||]
    let mutable outBase, outLen = 0, 0  // disk range of a WRITE
    let mutable sense = struct (0uy, 0uy, 0uy)
    let mutable lint, stalls, commands, resets = 0, 0L, 0L, 0
    let mutable bytesIn, bytesOut = 0L, 0L
    let lintMsg (m: string) = lint <- lint + 1; log ("HWLINT msc: " + m)

    let resetBot () =
        state <- Command
        inData <- [||]
        moved <- 0
    let fail key asc ascq = sense <- struct (key, asc, ascq); csw <- 1uy

    let inquiry (cdb: byte[]) =
        if cdb.[1] &&& 1uy = 0uy then
            if cdb.[2] <> 0uy then fail 5uy 0x24uy 0uy; [||]
            else
                Array.concat [ [| 0uy; 0x80uy; 6uy; 2uy; 31uy; 0uy; 0uy; 0uy |]; padded 8 "RBT"; padded 16 "Fake USB Disk"; padded 4 "1.00" ]
        else
            let page (body: byte[]) = Array.concat [ [| 0uy; cdb.[2]; 0uy; byte body.Length |]; body ]
            match cdb.[2] with
            | 0x00uy -> page [| 0x00uy; 0x80uy; 0x83uy |]
            | 0x80uy -> page (Encoding.ASCII.GetBytes serial)
            | 0x83uy ->
                let id = Array.append (padded 8 "RBT") (Encoding.ASCII.GetBytes serial)
                page (Array.append [| 2uy; 1uy; 0uy; byte id.Length |] id)
            | _ -> fail 5uy 0x24uy 0uy; [||]

    /// Bounds-checked disk range of a READ/WRITE, in bytes.
    let range (lba: uint64) (count: uint32) =
        if lba > uint64 sectors || uint64 count > uint64 sectors - lba then
            fail 5uy 0x21uy 0uy
            None
        else Some(int lba * blockSize, int count * blockSize)

    let run (cdb: byte[]) =
        csw <- 0uy
        inData <- [||]
        outLen <- 0
        let alloc (n: int) (b: byte[]) = inData <- (if b.Length > n then Array.sub b 0 n else b)
        let read r = match r with Some(o, n) -> inData <- Array.sub disk o n | None -> ()
        let write r = match r with Some(o, n) -> outBase <- o; outLen <- n | None -> ()
        let be64 o = (uint64 (be32 cdb o) <<< 32) ||| uint64 (be32 cdb (o + 4))
        match cdb.[0] with
        | 0x00uy | 0x1buy | 0x1euy | 0x2fuy | 0x35uy -> ()  // TUR, START STOP, PREVENT, VERIFY, SYNC CACHE
        | 0x03uy ->
            let struct (k, a, q) = sense
            let b = Array.zeroCreate<byte> 18
            b.[0] <- 0x70uy; b.[2] <- k; b.[7] <- 10uy; b.[12] <- a; b.[13] <- q
            sense <- struct (0uy, 0uy, 0uy)
            alloc (int cdb.[4]) b
        | 0x12uy -> alloc (be16 cdb 3) (inquiry cdb)
        | 0x1auy -> alloc (int cdb.[4]) [| 3uy; 0uy; 0uy; 0uy |]
        | 0x5auy -> alloc (be16 cdb 7) [| 0uy; 6uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy |]
        | 0x25uy -> inData <- Array.append (toBe32 (uint32 (sectors - 1))) (toBe32 (uint32 blockSize))
        | 0x9euy when cdb.[1] &&& 0x1fuy = 0x10uy ->
            alloc (int (be32 cdb 10)) (Array.concat [ toBe64 (uint64 (sectors - 1)); toBe32 (uint32 blockSize); Array.zeroCreate 20 ])
        | 0xa0uy -> alloc (int (be32 cdb 6)) [| 0uy; 0uy; 0uy; 8uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy |]
        | 0x28uy -> read (range (uint64 (be32 cdb 2)) (uint32 (be16 cdb 7)))
        | 0x2auy -> write (range (uint64 (be32 cdb 2)) (uint32 (be16 cdb 7)))
        | 0x88uy -> read (range (be64 2) (be32 cdb 10))
        | 0x8auy -> write (range (be64 2) (be32 cdb 10))
        | _ -> fail 5uy 0x20uy 0uy

    let command (b: byte[]) (len: int) : int =
        let sg = if len = 31 then BitConverter.ToUInt32(b, 0) else 0u
        if len <> 31 || sg <> 0x43425355u || b.[13] <> 0uy || b.[14] = 0uy || b.[14] > 16uy then
            lintMsg ($"invalid CBW: {len} bytes, signature {sg:x8}")
            state <- Dead
            halted.Add epIn |> ignore
            halted.Add epOut |> ignore
            UsbRc.STALL
        else
            commands <- commands + 1L
            tag <- BitConverter.ToUInt32(b, 4)
            expected <- int (min (BitConverter.ToUInt32(b, 8)) 0x7fffffffu)
            hostIn <- b.[12] &&& 0x80uy <> 0uy
            moved <- 0
            run (Array.sub b 15 16)
            if inData.Length > 0 && not hostIn || outLen > 0 && hostIn then csw <- 2uy    // phase error (6.7, cases 8/10)
            state <- if expected = 0 then Status elif hostIn then DataIn else DataOut
            len

    let halt ep = halted.Add ep |> ignore; stalls <- stalls + 1L; UsbRc.STALL

    let standard (bmReq: int) (bReq: int) (wValue: int) (wIndex: int) (data: byte[]) (len: int) : int =
        let dirIn = bmReq &&& 0x80 <> 0
        let reply (b: byte[]) =
            let n = min len b.Length
            Buffer.BlockCopy(b, 0, data, 0, n)
            n
        match bReq, bmReq &&& 0x1f with
        | 0x06, 0 when dirIn ->
            match wValue >>> 8, wValue &&& 0xff with
            | 1, _ -> reply (deviceDesc ())
            | 2, 0 -> reply (configDesc ())
            | 3, 0 -> reply [| 4uy; 3uy; 9uy; 4uy |]
            | 3, i when i < strings.Length ->
                let u = Encoding.Unicode.GetBytes strings.[i]
                reply (Array.append [| byte (2 + u.Length); 3uy |] u)
            | 6, _ when not (super ()) -> reply qualifier
            | 15, _ when super () -> reply bos
            | _ -> UsbRc.STALL
        | 0x05, 0 when not dirIn -> (if wValue > 127 then UsbRc.STALL else address <- wValue; 0)
        | 0x08, 0 when dirIn -> reply [| byte config |]
        | 0x09, 0 when not dirIn ->
            if wValue > 1 then UsbRc.STALL
            else
                config <- wValue
                halted.Clear()
                resetBot ()
                0
        | 0x0a, 1 when dirIn && config <> 0 && wIndex = 0 -> reply [| 0uy |]
        | 0x0b, 1 when not dirIn && config <> 0 && wIndex = 0 && wValue = 0 ->
            halted.Clear()
            0
        | 0x00, 0 when dirIn -> reply [| byte ((if remoteWakeup then 2 else 0) ||| (if u1 then 4 else 0) ||| (if u2 then 8 else 0)); 0uy |]
        | 0x00, 1 when dirIn -> reply [| 0uy; 0uy |]
        | 0x00, 2 when dirIn -> reply [| (if halted.Contains(wIndex &&& 0x8f) then 1uy else 0uy); 0uy |]
        | (0x01 | 0x03), 2 when not dirIn && wValue = 0 ->
            let ep = wIndex &&& 0x8f
            // Clear Feature(HALT) does not end the "invalid CBW" state (BOT 6.6.1)
            if bReq = 3 then halted.Add ep |> ignore
            elif state <> Dead then halted.Remove ep |> ignore
            0
        | (0x01 | 0x03), 0 when not dirIn && super () && wValue = 48 -> u1 <- (bReq = 3); 0
        | (0x01 | 0x03), 0 when not dirIn && super () && wValue = 49 -> u2 <- (bReq = 3); 0
        | (0x01 | 0x03), 1 when not dirIn && super () && wValue = 0 -> 0      // FUNCTION_SUSPEND
        | 0x30, 0 when not dirIn && super () && len = 6 -> 0                 // SET_SEL
        | 0x31, 0 when not dirIn && super () -> 0                            // SET_ISOCH_DELAY
        | _ -> UsbRc.STALL

    let defaultState () =
        address <- 0
        config <- 0
        remoteWakeup <- false
        u1 <- false
        u2 <- false
        halted.Clear()
        resetBot ()

    member _.Disk = disk
    member _.Configuration = config
    member _.Lint = lint
    member _.Halted ep = halted.Contains ep

    member _.Control(setup: byte[], data: byte[], len: int) : int =
        if setup.Length < 8 || len < 0 || len > data.Length then UsbRc.STALL
        else
            let bmReq, bReq = int setup.[0], int setup.[1]
            let wValue = int setup.[2] ||| (int setup.[3] <<< 8)
            let wIndex = int setup.[4] ||| (int setup.[5] <<< 8)
            let rc =
                match bmReq, bReq with
                | b, _ when (b >>> 5) &&& 3 = 0 -> standard bmReq bReq wValue wIndex data len
                | 0x21, 0xff when config <> 0 && wIndex = 0 ->
                    resets <- resets + 1
                    resetBot ()
                    0
                | 0xa1, 0xfe when config <> 0 && wIndex = 0 && len >= 1 -> data.[0] <- 0uy; 1
                | _ -> UsbRc.STALL
            if rc < 0 then stalls <- stalls + 1L
            rc

    member _.DataOut(ep: int, buf: byte[], len: int) : int =
        if config = 0 || ep <> epOut || halted.Contains ep then UsbRc.STALL
        else
            match state with
            | Command -> command buf len
            | DataOut ->
                if moved >= outLen || csw <> 0uy then
                    state <- Status
                    halt epOut
                else
                    let n = min len (outLen - moved)
                    Buffer.BlockCopy(buf, 0, disk, outBase + moved, n)
                    moved <- moved + n
                    bytesOut <- bytesOut + int64 n
                    if moved >= expected then state <- Status
                    len
            | _ ->
                lintMsg "bulk OUT data in the wrong phase"
                halt epOut

    member _.DataIn(ep: int, buf: byte[], len: int) : int =
        if config = 0 || ep <> epIn || halted.Contains ep then UsbRc.STALL
        else
            match state with
            | Command -> UsbRc.NAK
            | DataOut -> UsbRc.NAK
            | DataIn ->
                let total = if csw = 2uy then 0 else min expected inData.Length
                let n = min len (total - moved)
                if total = 0 then
                    state <- Status
                    halt epIn
                else
                    Buffer.BlockCopy(inData, moved, buf, 0, n)
                    moved <- moved + n
                    bytesIn <- bytesIn + int64 n
                    // a short packet ends the data phase; an exact fit ends it only
                    // when the host asked for no more than that
                    if n < len || moved >= expected then state <- Status
                    n
            | Status ->
                let b = Array.zeroCreate<byte> 13
                BitConverter.TryWriteBytes(Span<byte>(b, 0, 4), 0x53425355u) |> ignore
                BitConverter.TryWriteBytes(Span<byte>(b, 4, 4), tag) |> ignore
                BitConverter.TryWriteBytes(Span<byte>(b, 8, 4), expected - moved) |> ignore
                b.[12] <- csw
                let n = min len 13
                Buffer.BlockCopy(b, 0, buf, 0, n)
                resetBot ()
                // a CBW the host queued behind this CSW is accepted now
                host.Wakeup epOut
                n
            | Dead -> UsbRc.STALL

    member _.Summary() =
        $"commands={commands} in={bytesIn} out={bytesOut} stalls={stalls} bot-resets={resets} lint={lint}"

    interface IUsbModel with
        member _.Name = "msc"
        member _.ProductName = strings.[2]
        member _.Speedmask = (1 <<< 2) ||| (1 <<< 3)
        member _.Lint = lint
        member _.ConfigDescriptor v = if v = 1 then configDesc () else [||]
        member this.Control(s, d, l) = this.Control(s, d, l)
        member this.DataIn(e, b, l) = this.DataIn(e, b, l)
        member this.DataOut(e, b, l) = this.DataOut(e, b, l)
        member _.PortReset() = defaultState ()
        member _.Attached sp =
            defaultState ()
            if sp >= 0 then speed <- sp
        member _.PowerOnReset() = defaultState ()
        member this.Command c =
            match c.Trim() with
            | "unplug" -> host.SetAttached false; 0
            | "plug" -> host.SetAttached true; 0
            | "status" -> log ("status " + this.Summary()); 0
            | _ -> 1
        member this.Summary() = this.Summary()
