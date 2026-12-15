/// Parse the reference configuration descriptor into the tables the
/// firmware works from (interfaces/alt settings/endpoints, UVC entities,
/// VS formats/frames, UAC1 units).  The descriptors are the single source of
/// truth: the model never invents a format, frame, unit or bandwidth.
namespace FakeUsb

open System

type EndpointDesc =
    { Address: int; Attributes: int; MaxPacketRaw: int; Interval: int }
    member e.IsIn = e.Address &&& 0x80 <> 0
    member e.Type = e.Attributes &&& 3       // 0 ctrl 1 iso 2 bulk 3 intr
    /// bytes per (micro)frame: size * (1 + mult)
    member e.Payload = (e.MaxPacketRaw &&& 0x7ff) * (1 + ((e.MaxPacketRaw >>> 11) &&& 3))

type InterfaceDesc =
    { Number: int; Alt: int; Class: int; SubClass: int; Protocol: int; StrIndex: int
      Endpoints: EndpointDesc list
      /// class-specific descriptors (raw), in order
      Extra: byte[] list }

type UvcEntityKind =
    | CameraTerminal of controls: byte[]
    | InputTerminal of termType: int
    | ProcessingUnit of controls: byte[] * maxMult: int
    | ExtensionUnit of guid: byte[] * numControls: int * controls: byte[]
    | SelectorUnit
    | OutputTerminal of termType: int * source: int
    | EncodingUnit of controls: byte[]

type UvcEntity = { Id: int; Kind: UvcEntityKind }

type FrameDesc =
    { Index: int; Caps: int; Width: int; Height: int
      MinBitRate: int64; MaxBitRate: int64; MaxBufferSize: int
      DefaultInterval: int
      /// discrete intervals (100 ns), or [min; max; step] when Continuous
      Intervals: int list; Continuous: bool }

type FormatKind =
    | Uncompressed of guid: byte[] * bpp: int
    | Mjpeg of flags: int
    | OtherFormat of subtype: int

type FormatDesc =
    { Index: int; Kind: FormatKind; DefaultFrame: int; Frames: FrameDesc list
      /// still image frame descriptor sizes (method 2/3), if any
      StillSizes: (int * int) list }

type VsInterface =
    { Number: int; EndpointAddr: int; Info: int; TerminalLink: int
      StillMethod: int; TriggerSupport: int; TriggerUsage: int
      Formats: FormatDesc list
      /// alternate settings (alt, endpoint) with an endpoint
      Alts: (int * EndpointDesc) list }

type VideoFunction =
    { VcInterface: int; BcdUvc: int; ClockHz: int64
      Entities: UvcEntity list
      StatusEndpoint: EndpointDesc option
      Streams: VsInterface list }

type ConfigInfo =
    { Value: int; Attributes: int; MaxPower: int
      Interfaces: InterfaceDesc list
      Video: VideoFunction list }

module DescParse =
    let u16 (b: byte[]) o = int b.[o] ||| (int b.[o + 1] <<< 8)
    let u32 (b: byte[]) o = int64 b.[o] ||| (int64 b.[o + 1] <<< 8) ||| (int64 b.[o + 2] <<< 16) ||| (int64 b.[o + 3] <<< 24)

    /// Split a descriptor set into raw descriptors.
    let split (b: byte[]) =
        let rec go o acc =
            if o + 2 > b.Length then List.rev acc
            else
                let l = int b.[o]
                if l < 2 || o + l > b.Length then List.rev acc
                else go (o + l) (b.[o .. o + l - 1] :: acc)
        go 0 []

    let interfaces (cfg: byte[]) : InterfaceDesc list =
        let mutable cur : InterfaceDesc option = None
        let out = Collections.Generic.List<InterfaceDesc>()
        let flush () = cur |> Option.iter (fun i -> out.Add { i with Endpoints = List.rev i.Endpoints; Extra = List.rev i.Extra })
        for d in split cfg do
            match int d.[1] with
            | 4 when d.Length >= 9 ->
                flush ()
                cur <- Some { Number = int d.[2]; Alt = int d.[3]; Class = int d.[5]; SubClass = int d.[6]
                              Protocol = int d.[7]; StrIndex = int d.[8]; Endpoints = []; Extra = [] }
            | 5 when d.Length >= 7 ->
                cur <- cur |> Option.map (fun i ->
                    { i with Endpoints = { Address = int d.[2]; Attributes = int d.[3]; MaxPacketRaw = u16 d 4
                                           Interval = int d.[6] } :: i.Endpoints })
            | 2 | 11 -> ()
            | _ -> cur <- cur |> Option.map (fun i -> { i with Extra = d :: i.Extra })
        flush ()
        List.ofSeq out

    let private parseFrame (d: byte[]) : FrameDesc =
        // FRAME_UNCOMPRESSED (5) / FRAME_MJPEG (7): same layout
        let n = int d.[25]
        let ivs = if n = 0 then [ for i in 0 .. 2 -> int (u32 d (26 + 4 * i)) ]
                  else [ for i in 0 .. n - 1 -> int (u32 d (26 + 4 * i)) ]
        { Index = int d.[3]; Caps = int d.[4]; Width = u16 d 5; Height = u16 d 7
          MinBitRate = u32 d 9; MaxBitRate = u32 d 13; MaxBufferSize = int (u32 d 17)
          DefaultInterval = int (u32 d 21); Intervals = ivs; Continuous = (n = 0) }

    let private parseVs (alts: InterfaceDesc list) : VsInterface option =
        match alts |> List.tryFind (fun i -> i.Alt = 0) with
        | None -> None
        | Some a0 ->
            let ex = a0.Extra |> List.filter (fun d -> d.Length >= 3 && d.[1] = 0x24uy)
            match ex |> List.tryFind (fun d -> d.[2] = 1uy) with
            | None -> None
            | Some hdr ->
                let formats = Collections.Generic.List<FormatDesc>()
                let mutable cur : FormatDesc option = None
                let push () = cur |> Option.iter (fun f -> formats.Add { f with Frames = List.rev f.Frames })
                for d in ex do
                    match int d.[2] with
                    | 4 ->
                        push ()
                        cur <- Some { Index = int d.[3]; Kind = Uncompressed(d.[5 .. 20], int d.[21])
                                      DefaultFrame = int d.[22]; Frames = []; StillSizes = [] }
                    | 6 ->
                        push ()
                        cur <- Some { Index = int d.[3]; Kind = Mjpeg(int d.[5]); DefaultFrame = int d.[6]
                                      Frames = []; StillSizes = [] }
                    | 0x10 | 0x0c | 0x12 ->
                        push ()
                        cur <- Some { Index = int d.[3]; Kind = OtherFormat(int d.[2]); DefaultFrame = 1
                                      Frames = []; StillSizes = [] }
                    | 5 | 7 -> cur <- cur |> Option.map (fun f -> { f with Frames = parseFrame d :: f.Frames })
                    | 3 ->
                        let n = int d.[4]
                        let sizes = [ for i in 0 .. n - 1 -> (u16 d (5 + 4 * i), u16 d (7 + 4 * i)) ]
                        cur <- cur |> Option.map (fun f -> { f with StillSizes = sizes })
                    | _ -> ()
                push ()
                Some { Number = a0.Number; EndpointAddr = int hdr.[6]; Info = int hdr.[7]; TerminalLink = int hdr.[8]
                       StillMethod = int hdr.[9]; TriggerSupport = int hdr.[10]; TriggerUsage = int hdr.[11]
                       Formats = List.ofSeq formats
                       Alts = [ for i in alts do for e in i.Endpoints -> (i.Alt, e) ] |> List.sortBy fst }

    let private parseEntities (vc: InterfaceDesc) =
        [ for d in vc.Extra do
            if d.Length >= 4 && d.[1] = 0x24uy then
                match int d.[2] with
                | 2 ->
                    let tt = u16 d 4
                    if tt = 0x0201 && d.Length >= 15 then
                        let n = int d.[14]
                        yield { Id = int d.[3]; Kind = CameraTerminal(d.[15 .. 15 + n - 1]) }
                    else yield { Id = int d.[3]; Kind = InputTerminal tt }
                | 3 -> yield { Id = int d.[3]; Kind = OutputTerminal(u16 d 4, int d.[7]) }
                | 4 -> yield { Id = int d.[3]; Kind = SelectorUnit }
                | 5 ->
                    let n = int d.[7]
                    yield { Id = int d.[3]; Kind = ProcessingUnit(d.[8 .. min (d.Length - 1) (8 + n - 1)], u16 d 5) }
                | 6 ->
                    let p = int d.[21]
                    let n = int d.[22 + p]
                    yield { Id = int d.[3]; Kind = ExtensionUnit(d.[4 .. 19], int d.[20], d.[23 + p .. 23 + p + n - 1]) }
                | 7 -> yield { Id = int d.[3]; Kind = EncodingUnit(d.[7 .. 7 + int d.[6] - 1]) }
                | _ -> () ]

    let parse (cfg: byte[]) : ConfigInfo =
        let ifs = interfaces cfg
        let byNum = ifs |> List.groupBy (fun i -> i.Number)
        let video =
            [ for i in ifs do
                if i.Class = 14 && i.SubClass = 1 && i.Alt = 0 then
                    let hdr = i.Extra |> List.find (fun d -> d.[1] = 0x24uy && d.[2] = 1uy)
                    let n = int hdr.[11]
                    let vsNums = [ for k in 0 .. n - 1 -> int hdr.[12 + k] ]
                    yield { VcInterface = i.Number; BcdUvc = u16 hdr 3; ClockHz = u32 hdr 7
                            Entities = parseEntities i
                            StatusEndpoint = i.Endpoints |> List.tryFind (fun e -> e.Type = 3)
                            Streams = [ for v in vsNums do
                                          match byNum |> List.tryFind (fun (k, _) -> k = v) with
                                          | Some (_, alts) -> yield! Option.toList (parseVs alts)
                                          | None -> () ] } ]
        { Value = int cfg.[5]; Attributes = int cfg.[7]; MaxPower = int cfg.[8]; Interfaces = ifs; Video = video }
