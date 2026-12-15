/// HID report descriptor parsing (HID 1.11 section 6.2.2) into a flat field
/// list, plus a bit-level report encoder.  Enough of the spec for the input,
/// output and feature reports of real touchpads/keyboards: global/local item
/// state, push/pop, usage ranges, report IDs, nested collections.
namespace FakeHid

open System
open System.Collections.Generic

type ReportKind =
    | Input = 0
    | Output = 1
    | Feature = 2

/// One main item (Input/Output/Feature) expanded: `Count` values of `Size`
/// bits each, starting at `BitOffset` within the report payload (after the
/// report ID byte, if any).
type HidField =
    { Kind: ReportKind
      ReportId: int
      BitOffset: int
      Size: int
      Count: int
      /// Usages, one per value (the last one repeats, as in the spec).
      Usages: uint32[]
      LogicalMin: int
      LogicalMax: int
      PhysicalMin: int
      PhysicalMax: int
      UnitExponent: int
      Unit: uint32
      Flags: uint32
      /// Index of the innermost Logical collection (finger) the field is in,
      /// -1 if none; collections are numbered in descriptor order.
      LogicalCollection: int
      /// Usage of the enclosing Application collection.
      Application: uint32 }
    member f.IsConstant = f.Flags &&& 1u <> 0u
    member f.IsVariable = f.Flags &&& 2u <> 0u
    member f.UsageAt(i: int) =
        if f.Usages.Length = 0 then 0u
        else f.Usages.[min i (f.Usages.Length - 1)]

type HidReportInfo =
    { Kind: ReportKind
      ReportId: int
      /// Payload bits, excluding the report ID byte.
      Bits: int }
    /// Bytes on the wire including the report ID byte (if numbered).
    member r.WireBytes = (r.Bits + 7) / 8 + (if r.ReportId <> 0 then 1 else 0)

type HidDescriptor =
    { Raw: byte[]
      Fields: HidField list
      Reports: HidReportInfo list }
    member d.Report(kind: ReportKind, id: int) =
        d.Reports |> List.tryFind (fun r -> r.Kind = kind && r.ReportId = id)
    member d.FieldsOf(kind: ReportKind, id: int) =
        d.Fields |> List.filter (fun f -> f.Kind = kind && f.ReportId = id)
    member d.MaxWire(kind: ReportKind) =
        d.Reports |> List.filter (fun r -> r.Kind = kind) |> List.fold (fun m r -> max m r.WireBytes) 0
    /// First field (kind, usage) -> (field, value index).
    member d.FindUsage(kind: ReportKind, usage: uint32) =
        d.Fields
        |> List.tryPick (fun f ->
            if f.Kind <> kind || f.IsConstant then None
            else
                let idx = [ 0 .. f.Count - 1 ] |> List.tryFind (fun i -> f.UsageAt i = usage)
                idx |> Option.map (fun i -> f, i))

module Usage =
    let inline make (page: int) (id: int) = (uint32 page <<< 16) ||| uint32 id
    // Generic Desktop
    let X = make 0x01 0x30
    let Y = make 0x01 0x31
    let Wheel = make 0x01 0x38
    // Buttons
    let Button n = make 0x09 n
    // Digitizers
    let TouchPad = make 0x0d 0x05
    let Finger = make 0x0d 0x22
    let TipSwitch = make 0x0d 0x42
    let Confidence = make 0x0d 0x47
    let ContactId = make 0x0d 0x51
    let InputMode = make 0x0d 0x52
    let ContactCount = make 0x0d 0x54
    let ContactMax = make 0x0d 0x55
    let ScanTime = make 0x0d 0x56
    let SurfaceSwitch = make 0x0d 0x57
    let ButtonSwitch = make 0x0d 0x58
    let PadType = make 0x0d 0x59
    let LatencyMode = make 0x0d 0x60
    let DeviceConfig = make 0x0d 0x0e
    // Vendor (Microsoft PTP certification blob)
    let PtpBlob = make 0xff00 0xc5

module HidDesc =
    let private signExtend (v: uint32) (bytes: int) =
        match bytes with
        | 1 -> int (sbyte (byte v))
        | 2 -> int (int16 (uint16 v))
        | _ -> int v

    type private Globals =
        { mutable Page: int
          mutable LMin: int
          mutable LMax: int
          mutable PMin: int
          mutable PMax: int
          mutable Exp: int
          mutable Unit: uint32
          mutable Size: int
          mutable Count: int
          mutable Id: int }
        member g.Copy() = { g with Page = g.Page }

    let parse (raw: byte[]) : HidDescriptor =
        let mutable g = { Page = 0; LMin = 0; LMax = 0; PMin = 0; PMax = 0; Exp = 0; Unit = 0u; Size = 0; Count = 0; Id = 0 }
        let stack = Stack<Globals>()
        let usages = ResizeArray<uint32>()
        let mutable usageMin = -1L
        let fields = ResizeArray<HidField>()
        let bitPos = Dictionary<struct (ReportKind * int), int>()
        let collStack = Stack<struct (int * int * uint32)>() // (type, logical index, usage)
        let mutable nextLogical = 0
        let mutable application = 0u
        let fullUsage (v: uint32) (size: int) =
            if size = 4 then v else (uint32 g.Page <<< 16) ||| v
        let mutable i = 0
        while i < raw.Length do
            let prefix = raw.[i]
            if prefix = 0xFEuy then
                // long item: skip
                let len = if i + 1 < raw.Length then int raw.[i + 1] else 0
                i <- i + 3 + len
            else
                let sizeCode = int (prefix &&& 3uy)
                let size = if sizeCode = 3 then 4 else sizeCode
                let typ = int ((prefix >>> 2) &&& 3uy)
                let tag = int (prefix >>> 4)
                let mutable v = 0u
                for k in 0 .. size - 1 do
                    if i + 1 + k < raw.Length then v <- v ||| (uint32 raw.[i + 1 + k] <<< (8 * k))
                match typ with
                | 0 -> // main
                    match tag with
                    | 0x8 | 0x9 | 0xB ->
                        let kind =
                            match tag with
                            | 0x8 -> ReportKind.Input
                            | 0x9 -> ReportKind.Output
                            | _ -> ReportKind.Feature
                        let key = struct (kind, g.Id)
                        let off = match bitPos.TryGetValue key with | true, o -> o | _ -> 0
                        let us = usages.ToArray()
                        let logical =
                            collStack |> Seq.tryPick (fun struct (t, idx, _) -> if t = 2 then Some idx else None)
                        fields.Add
                            { Kind = kind; ReportId = g.Id; BitOffset = off; Size = g.Size; Count = g.Count
                              Usages = us; LogicalMin = g.LMin; LogicalMax = g.LMax
                              PhysicalMin = g.PMin; PhysicalMax = g.PMax; UnitExponent = g.Exp; Unit = g.Unit
                              Flags = v; LogicalCollection = defaultArg logical -1; Application = application }
                        bitPos.[key] <- off + g.Size * g.Count
                        usages.Clear()
                        usageMin <- -1L
                    | 0xA -> // collection
                        let u = if usages.Count > 0 then usages.[0] else 0u
                        let t = int v
                        if t = 1 then application <- u
                        let idx = if t = 2 then (nextLogical <- nextLogical + 1; nextLogical - 1) else -1
                        collStack.Push(struct (t, idx, u))
                        usages.Clear()
                        usageMin <- -1L
                    | 0xC -> // end collection
                        if collStack.Count > 0 then collStack.Pop() |> ignore
                        usages.Clear()
                    | _ -> ()
                | 1 -> // global
                    match tag with
                    | 0x0 -> g.Page <- int v
                    | 0x1 -> g.LMin <- signExtend v size
                    | 0x2 -> g.LMax <- (if g.LMin < 0 then signExtend v size else int v)
                    | 0x3 -> g.PMin <- signExtend v size
                    | 0x4 -> g.PMax <- (if g.PMin < 0 then signExtend v size else int v)
                    | 0x5 -> g.Exp <- (let e = int (v &&& 0xFu) in if e >= 8 then e - 16 else e)
                    | 0x6 -> g.Unit <- v
                    | 0x7 -> g.Size <- int v
                    | 0x8 -> g.Id <- int v
                    | 0x9 -> g.Count <- int v
                    | 0xA -> stack.Push(g.Copy())
                    | 0xB -> if stack.Count > 0 then g <- stack.Pop()
                    | _ -> ()
                | 2 -> // local
                    match tag with
                    | 0x0 -> usages.Add(fullUsage v size)
                    | 0x1 -> usageMin <- int64 (fullUsage v size)
                    | 0x2 ->
                        if usageMin >= 0L then
                            let hi = fullUsage v size
                            for u in uint32 usageMin .. hi do usages.Add u
                            usageMin <- -1L
                    | _ -> ()
                | _ -> ()
                i <- i + 1 + size
        let reports =
            bitPos
            |> Seq.map (fun kv -> let struct (k, id) = kv.Key in { Kind = k; ReportId = id; Bits = kv.Value })
            |> Seq.sortBy (fun r -> int r.Kind, r.ReportId)
            |> Seq.toList
        { Raw = raw; Fields = List.ofSeq fields; Reports = reports }

    let ofHex (s: string) =
        s.Split([| ' '; '\n'; '\r'; '\t'; ',' |], StringSplitOptions.RemoveEmptyEntries)
        |> Array.map (fun t -> Convert.ToByte((if t.StartsWith "0x" then t.Substring 2 else t), 16))

/// Builds one report payload bit by bit.
type ReportBuilder(desc: HidDescriptor, kind: ReportKind, id: int) =
    let info =
        match desc.Report(kind, id) with
        | Some r -> r
        | None -> failwith $"""no {kind} report {id} in descriptor"""
    let hdr = if id <> 0 then 1 else 0
    let buf : byte[] = Array.zeroCreate info.WireBytes
    do if id <> 0 then buf.[0] <- byte id
    member _.Bytes = buf
    member _.Info = info
    member _.SetBits(bitOffset: int, size: int, value: int64) =
        for b in 0 .. size - 1 do
            let bit = bitOffset + b
            let idx = hdr + bit / 8
            let m = 1uy <<< (bit % 8)
            if (value >>> b) &&& 1L <> 0L then buf.[idx] <- buf.[idx] ||| m
            else buf.[idx] <- buf.[idx] &&& ~~~m
    member this.Set(f: HidField, index: int, value: int64) =
        this.SetBits(f.BitOffset + index * f.Size, f.Size, value)
    /// Set the n-th occurrence (in descriptor order) of `usage` in this
    /// report, optionally restricted to one logical collection.  Returns
    /// false if the report has no such usage.
    member this.SetUsage(usage: uint32, value: int64, ?collection: int) =
        let fs = desc.FieldsOf(kind, id)
        let hit =
            fs |> List.tryPick (fun f ->
                if f.IsConstant then None
                elif collection.IsSome && f.LogicalCollection <> collection.Value then None
                else
                    [ 0 .. f.Count - 1 ] |> List.tryFind (fun i -> f.UsageAt i = usage) |> Option.map (fun i -> f, i))
        match hit with
        | Some (f, i) ->
            let v =
                if f.LogicalMin <= f.LogicalMax then max (int64 f.LogicalMin) (min (int64 f.LogicalMax) value)
                else value
            this.Set(f, i, v); true
        | None -> false

module ReportReader =
    /// Value of a field element from a payload (report ID byte included if numbered).
    let get (bytes: byte[]) (numbered: bool) (f: HidField) (index: int) : int64 =
        let hdr = if numbered then 1 else 0
        let mutable v = 0L
        for b in 0 .. f.Size - 1 do
            let bit = f.BitOffset + index * f.Size + b
            let idx = hdr + bit / 8
            if idx < bytes.Length && (bytes.[idx] >>> (bit % 8)) &&& 1uy <> 0uy then v <- v ||| (1L <<< b)
        v
