/// The two modelled cameras.
///
///  c270  Logitech Webcam C270 (046d:0825, bcdDevice 0.12, UVC 1.00): a
///        common external USB 2.0 webcam with a UAC1 microphone.  Descriptors
///        from a verbatim lsusb -v (bbs.archlinux.org topic 236828); control
///        ranges from two real `v4l2-ctl --all` dumps (pikvm/ustreamer#271,
///        joelpurra/uvcc#3).  Serial 4EA35A20 (from the former).
///  b751  Chicony "Integrated Camera" 04f2:b751 (bcdDevice 54.20, Realtek
///        ISP) in a Lenovo ThinkPad X1 Carbon Gen 10 (Alder Lake): a
///        composite RGB (UVC 1.10) + IR (UVC 1.50, Windows Hello) + DFU
///        device behind the PCH xHCI's internal USB 2 port 8.  Descriptors
///        from linux-hardware.org probe a3dd4fadf3 (lsusb -v); that collector
///        hashes GUIDs, so the standard ones are restored (YUY2, MSXU 1.5,
///        KSMEDIA L8_IR, Realtek XU, MS OS 2.0) and two vendor XU GUIDs stay
///        as published.  Control ranges: typical Realtek RTS58xx values (no
///        public v4l2-ctl dump of this camera) -- see models/usb/README.md.
namespace FakeUsb

open System
open FakeUsb.Profiles

type Profile =
    { Name: string
      Device: byte[]
      /// configuration descriptor at high speed
      Config: byte[]
      Bos: byte[]
      Strings: Map<int, string>
      Info: ConfigInfo
      /// per-video-function controls (by VC interface)
      Controls: Map<int, CtrlSpec list>
      /// has a physical privacy shutter reported through CT_PRIVACY
      Shutter: bool
      /// UAC1 microphone (C270)
      HasMic: bool }

module Profile =
    open Uvc

    /// The streaming interfaces as one bulk alt 0 (bulk option): every
    /// VS interface keeps alt 0 + a 512-byte bulk IN endpoint at the iso
    /// endpoint's address; iso alts are dropped.
    let toBulk (cfg: byte[]) =
        let ds = DescParse.split cfg
        let out = Collections.Generic.List<byte>()
        let mutable skipping = false
        let mutable vsAlt0Pending : int option = None
        let isoAddr = Collections.Generic.Dictionary<int, int>()
        // first pass: iso endpoint address per VS interface
        let mutable curIf = -1
        let mutable curSub = -1
        for d in ds do
            if d.[1] = 4uy && d.Length >= 7 then
                curIf <- int d.[2]
                curSub <- (if d.[5] = 14uy then int d.[6] else -1)
            elif d.[1] = 5uy && d.Length >= 4 && curSub = 2 && (d.[3] &&& 3uy) = 1uy then isoAddr.[curIf] <- int d.[2]
        let flushEp () =
            match vsAlt0Pending with
            | Some n when isoAddr.ContainsKey n ->
                out.AddRange [| 7uy; 5uy; byte isoAddr.[n]; 2uy; 0uy; 2uy; 0uy |]
                vsAlt0Pending <- None
            | _ -> vsAlt0Pending <- None
        for d in ds do
            if (d.[1] = 4uy && d.Length >= 7) || d.[1] = 11uy then
                flushEp ()
                let isVs = d.[1] = 4uy && d.[5] = 14uy && d.[6] = 2uy
                skipping <- isVs && d.[3] <> 0uy
                if not skipping then
                    if isVs && isoAddr.ContainsKey(int d.[2]) then
                        let d2 = Array.copy d
                        d2.[4] <- 1uy
                        out.AddRange d2
                        vsAlt0Pending <- Some(int d.[2])
                    else out.AddRange d
            elif not skipping then out.AddRange d
        flushEp ()
        let b = out.ToArray()
        if b.Length >= 4 then
            b.[2] <- byte b.Length
            b.[3] <- byte (b.Length >>> 8)
        b

    /// Controls of one video function from its entity bitmaps, with values
    /// from `values` (entity kind, selector) -> spec; unknown ones get a
    /// generic spec so every advertised control answers.
    let private buildControls (vf: VideoFunction) (ctVal: int -> int -> CtrlSpec option)
                              (puVal: int -> int -> CtrlSpec option) (xuLen: byte[] -> int -> int) =
        [ for e in vf.Entities do
            let bitsOf (bm: byte[]) = [ for i in 0 .. bm.Length * 8 - 1 do if (bm.[i / 8] >>> (i % 8)) &&& 1uy = 1uy then yield i ]
            match e.Kind with
            | CameraTerminal bm ->
                for bit in bitsOf bm do
                    match Map.tryFind bit Uvc.ctBits with
                    | Some (sel, len) ->
                        yield (match ctVal e.Id sel with
                               | Some s -> s
                               | None -> CtrlSpec.scalar e.Id sel (Uvc.ctName sel) len false 0x03 0L 0L 1L 0L)
                    | None -> ()
            | ProcessingUnit (bm, _) ->
                for bit in bitsOf bm do
                    match Map.tryFind bit Uvc.puBits with
                    | Some (sel, len) ->
                        yield (match puVal e.Id sel with
                               | Some s -> s
                               | None -> CtrlSpec.scalar e.Id sel (Uvc.puName sel) len false 0x03 0L 255L 1L 0L)
                    | None -> ()
            | ExtensionUnit (guid, _, bm) ->
                for bit in bitsOf bm do
                    let sel = bit + 1
                    let len = xuLen guid sel
                    let z = Array.zeroCreate<byte> len
                    let mx = Array.create len 0xffuy
                    yield CtrlSpec.opaque e.Id sel ("xu" + string e.Id + "-" + string sel) len 0x03 z mx (Uvc.le len 1L) z
            | _ -> () ]

    let private msxu = [| 0xdcuy; 0x95uy; 0x3fuy; 0x0fuy; 0x32uy; 0x26uy; 0x4euy; 0x4cuy; 0x92uy; 0xc9uy; 0xa0uy; 0x47uy; 0x82uy; 0xf4uy; 0x3buy; 0xc8uy |]

    /// MSXU 1.5 control lengths (Microsoft "UVC extensions 1.5", 2.2.2).
    let private msxuLen sel =
        match sel with
        | 1 -> 8 | 2 -> 8 | 3 -> 8 | 4 -> 8 | 6 -> 9 | 7 -> 8 | 8 -> 8 | 9 -> 4 | 0x0a -> 8
        | 0x0b -> 8 | 0x0c -> 8 | 0x0d -> 8 | 0x0e -> 8 | 0x0f -> 8 | 0x10 -> 8 | _ -> 4

    let private xuLenGeneric (guid: byte[]) sel = if guid = msxu then msxuLen sel else 4

    let private c270 () =
        let info = DescParse.parse C270.config
        let vf = info.Video.Head
        let ct ent sel =
            match sel with
            | 0x02 -> Some(CtrlSpec.bitmap ent sel "ae-mode" 0x09 0x08)
            | 0x03 -> Some(CtrlSpec.scalar ent sel "ae-priority" 1 false 0x03 0L 1L 1L 0L)
            | 0x04 -> Some(CtrlSpec.scalar ent sel "exposure-abs" 4 false 0x03 1L 10000L 1L 166L)
            | _ -> None
        let pu ent sel =
            let s len mn mx res df = Some(CtrlSpec.scalar ent sel (Uvc.puName sel) len false 0x03 mn mx res df)
            match sel with
            | 0x02 -> s 2 0L 255L 1L 128L       // brightness
            | 0x03 -> s 2 0L 255L 1L 32L        // contrast
            | 0x07 -> s 2 0L 255L 1L 32L        // saturation
            | 0x08 -> s 2 0L 255L 1L 24L        // sharpness
            | 0x0a -> s 2 0L 10000L 10L 4000L   // white balance temperature
            | 0x01 -> s 2 0L 1L 1L 0L           // backlight compensation
            | 0x04 -> s 2 0L 255L 1L 64L        // gain
            | 0x05 -> s 1 0L 2L 1L 2L           // power line frequency (60 Hz)
            | 0x0b -> s 1 0L 1L 1L 1L           // white balance temperature, auto
            | _ -> None
        { Name = "c270"; Device = C270.device; Config = C270.config; Bos = C270.bos
          Strings = Map.ofList C270.strings; Info = info
          Controls = Map.ofList [ vf.VcInterface, buildControls vf ct pu xuLenGeneric ]
          Shutter = false; HasMic = true }

    let private b751 () =
        let info = DescParse.parse ChiconyB751.config
        let ctFor ent sel =
            match sel with
            | 0x02 -> Some(CtrlSpec.bitmap ent sel "ae-mode" 0x09 0x08)
            | 0x03 -> Some(CtrlSpec.scalar ent sel "ae-priority" 1 false 0x03 0L 1L 1L 0L)
            | 0x04 -> Some(CtrlSpec.scalar ent sel "exposure-abs" 4 false 0x03 2L 1250L 1L 156L)
            // read-only, follows the shutter; change interrupts (autoupdate)
            | 0x11 -> Some { CtrlSpec.scalar ent sel "privacy" 1 false (Uvc.INFO_GET ||| Uvc.INFO_AUTOUPDATE) 0L 1L 1L 0L with Scalar = true }
            | _ -> None
        let pu ent sel =
            let s len signed mn mx res df = Some(CtrlSpec.scalar ent sel (Uvc.puName sel) len signed 0x03 mn mx res df)
            match sel with
            | 0x02 -> s 2 true -64L 64L 1L 0L
            | 0x03 -> s 2 false 0L 100L 1L 50L
            | 0x06 -> s 2 true -180L 180L 1L 0L
            | 0x07 -> s 2 false 0L 100L 1L 64L
            | 0x08 -> s 2 false 0L 100L 1L 50L
            | 0x09 -> s 2 false 90L 150L 1L 120L
            | 0x0a -> s 2 false 2800L 6500L 1L 4600L
            | 0x01 -> s 2 false 0L 2L 1L 1L
            | 0x05 -> s 1 false 0L 2L 1L 1L
            | 0x0b -> s 1 false 0L 1L 1L 1L
            | _ -> None
        let controls =
            [ for vf in info.Video ->
                let specs = buildControls vf ctFor pu xuLenGeneric
                // ROI (CT 0x14): rectangle within the default frame + auto controls
                let specs =
                    specs |> List.map (fun s ->
                        if s.Selector = Uvc.CT_ROI && (vf.Entities |> List.exists (fun e -> e.Id = s.Entity && (match e.Kind with CameraTerminal _ -> true | _ -> false))) then
                            let fr = vf.Streams.Head.Formats.Head.Frames.Head
                            let r (t: int) (l: int) (b: int) (rr: int) (a: int) =
                                Array.concat [ Uvc.le 2 (int64 t); Uvc.le 2 (int64 l); Uvc.le 2 (int64 b); Uvc.le 2 (int64 rr); Uvc.le 2 (int64 a) ]
                            CtrlSpec.opaque s.Entity s.Selector "roi" 10 0x03 (r 0 0 0 0 0)
                                (r (fr.Height - 1) (fr.Width - 1) (fr.Height - 1) (fr.Width - 1) 0x00ff)
                                (r 1 1 1 1 1) (r 0 0 (fr.Height - 1) (fr.Width - 1) 0x0001)
                        else s)
                vf.VcInterface, specs ]
        { Name = "b751"; Device = ChiconyB751.device; Config = ChiconyB751.config; Bos = ChiconyB751.bos
          Strings = Map.ofList ChiconyB751.strings; Info = info; Controls = Map.ofList controls
          Shutter = true; HasMic = false }

    let load (o: CamOptions) =
        let p =
            match o.Profile with
            | "c270" | "logitech-c270" | "external" -> c270 ()
            | "b751" | "chicony-b751" | "x1c10" | "integrated" -> b751 ()
            | x -> failwith ("unknown --profile " + x + " (c270 | b751)")
        match o.Transport with
        | Iso -> p
        | Bulk ->
            let cfg = toBulk p.Config
            { p with Config = cfg; Info = DescParse.parse cfg }
