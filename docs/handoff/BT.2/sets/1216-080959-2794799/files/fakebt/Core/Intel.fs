/// Intel AX211 Bluetooth (USB 8087:0033) vendor personality, as btintel
/// (Linux v7.0 drivers/bluetooth/btintel.c, TLV path) drives it:
///   - power-on in the bootloader: HCI_Intel_Read_Version (0xfc05, param 0xff)
///     answers TLVs (CNVi/CNVr top + BT ids, image type 1, secure boot, locks,
///     minimum firmware build, limited CCE 0, SBE type 0 = RSA);
///   - Secure Send (0xfc09) fragments arrive on the bulk OUT endpoint: CSS
///     header (type 0, 128 B), public key (type 3, 256 B), signature (type 2,
///     256 B), then the command buffer (type 1) in 4-byte aligned groups of
///     whole HCI commands; the payload size comes from the CSS header (size
///     and header-length dwords).  The Command Complete of 0xfc09 and the
///     final Secure Send Result vendor event (FF .. 06) go on the bulk IN
///     endpoint, as real bootloaders do (btusb_recv_bulk_intel);
///   - Intel Reset (0xfc01) boots the operational image without a Command
///     Complete (btusb injects one) and sends the bootup vendor event (FF ..
///     02) once booted; with boot_option 0 from the operational image it
///     drops back to the bootloader and re-enumerates;
///   - operational: TLV image type 3 whose timestamp / build number match the
///     Write Boot Params (0xfc0e) found in the downloaded image, DDC writes
///     (0xfc8b), the Intel event mask (0xfc52), offload use cases (0xfc86),
///     fseq info (0xfcb3), SW RFKILL (0xfc3f) and the Microsoft extension
///     (0xfc1e).
namespace FakeBt

open System

type IntelMode =
    | Bootloader
    | Operational

type IntelConfig =
    { /// CNVi top (shared with the Wi-Fi half: track X's CNVI_AUX_MISC_CHIP, ADL-P)
      CnviTop: uint32
      CnvrTop: uint32
      CnviBt: uint32
      CnvrBt: uint32
      DevRevId: int
      /// bootloader TLVs (from a real AX211 dmesg)
      BootTimestamp: int * int
      BootBuildType: int
      BootBuild: int
      MinFw: int * int * int
      /// high bits of the operational build number (low byte = image's fw_build_num)
      OpBuildHigh: int
      OpGitSha1: uint32
      BootDelayNs: int64 }

module IntelConfig =
    let ax211 =
        { CnviTop = 0x00080400u; CnvrTop = 0x00000410u
          CnviBt = 0x00183700u; CnvrBt = 0x00000000u; DevRevId = 0
          BootTimestamp = (40, 19); BootBuildType = 1; BootBuild = 38
          MinFw = (1, 10, 14)
          OpBuildHigh = 0x0001_5D00; OpGitSha1 = 0x5c1a8d2bu
          BootDelayNs = 15_000_000L }

type IntelVendor(cfg: IntelConfig, ctl: Controller, log: int -> string -> unit,
                 sendBulkEvent: byte[] -> unit, reenumerate: unit -> unit) =
    let mutable mode = Bootloader
    let mutable expected = -1L
    let mutable received = 0L
    let mutable gotHeader = false
    let mutable gotKey = false
    let mutable gotSig = false
    let mutable failed = false
    let mutable bootParams : (uint32 * int * int * int) option = None
    let mutable loaded : (uint32 * int * int * int) option = None
    let mutable ddcWrites = 0
    let mutable lint = 0
    let mutable msftFilter = false
    let hw (msg: string) =
        lint <- lint + 1
        log 1 ($"HWLINT intel: {msg}")

    let tlv (t: int) (v: byte[]) = Array.concat [ [| byte t; byte v.Length |]; v ]
    let versionTlv () =
        let (bnum, bww, byy) = match loaded with Some (_, n, w, y) -> (n, w, y) | None -> (0, 0, 0)
        let common =
            [ tlv 0x10 (Le.b32 cfg.CnviTop); tlv 0x11 (Le.b32 cfg.CnvrTop)
              tlv 0x12 (Le.b32 cfg.CnviBt); tlv 0x13 (Le.b32 cfg.CnvrBt)
              tlv 0x16 (Le.b16 cfg.DevRevId) ]
        let rest =
            match mode with
            | Bootloader ->
                let (ww, yy) = cfg.BootTimestamp
                let (mn, mw, my) = cfg.MinFw
                [ tlv 0x1C [| 1uy |]
                  tlv 0x1D [| byte ww; byte yy |]
                  tlv 0x1E [| byte cfg.BootBuildType |]
                  tlv 0x1F (Le.b32 (uint32 cfg.BootBuild))
                  tlv 0x28 [| 1uy |]; tlv 0x2A [| 1uy |]; tlv 0x2B [| 1uy |]; tlv 0x2C [| 0uy |]
                  tlv 0x2D [| byte mn; byte mw; byte my |]
                  tlv 0x2E [| 0uy |]; tlv 0x2F [| 0uy |]
                  tlv 0x30 ctl.Address ]
            | Operational ->
                [ tlv 0x1C [| 3uy |]
                  tlv 0x1D [| byte bww; byte byy |]
                  tlv 0x1E [| 1uy |]
                  tlv 0x1F (Le.b32 (uint32 (cfg.OpBuildHigh ||| bnum)))
                  tlv 0x28 [| 1uy |]; tlv 0x2A [| 1uy |]; tlv 0x2B [| 1uy |]; tlv 0x2C [| 0uy |]
                  tlv 0x30 ctl.Address
                  tlv 0x32 (Le.b32 cfg.OpGitSha1) ]
        Array.concat ([ [| 0uy |] ] @ common @ rest)

    /// Parse a type-1 fragment: whole HCI commands only.
    let checkData (d: byte[]) =
        let mutable o = 0
        let mutable ok = true
        while ok && o < d.Length do
            if o + 3 > d.Length then ok <- false
            else
                let op = Le.u16 d o
                let pl = int d.[o + 2]
                if o + 3 + pl > d.Length then ok <- false
                else
                    if op = 0xfc0e && pl >= 7 then
                        bootParams <- Some (Le.u32 d (o + 3), int d.[o + 7], int d.[o + 8], int d.[o + 9])
                    o <- o + 3 + pl
        ok

    member _.Mode = mode
    member _.InBootloader = mode = Bootloader
    member _.Lint = lint
    member _.DdcWrites = ddcWrites
    member _.Loaded = loaded
    member _.Summary() =
        let fw = match loaded with Some (a, n, w, y) -> $"fw {n}-{w}.{y} boot 0x{a:x}" | None -> "no fw"
        let ms = match mode with Bootloader -> "bootloader" | Operational -> "operational"
        $"intel mode={ms} {fw} ddc={ddcWrites}"

    /// Power-on: ROM bootloader (the operational image lives in RAM).
    member _.PowerOn() =
        mode <- Bootloader
        expected <- -1L; received <- 0L
        gotHeader <- false; gotKey <- false; gotSig <- false; failed <- false
        bootParams <- None
        loaded <- None
        msftFilter <- false

    member private this.SecureSend(p: byte[]) =
        let ret ok = [| (if ok then 0uy else Status.InvalidParams) |]
        if p.Length < 1 then ret false
        else
        let ftype = int p.[0]
        let d = p.[1..]
        let ok =
            match ftype with
            | 0 ->
                // CSS header: the first fragment starts it; 128 bytes in 252-byte fragments
                if not gotHeader && d.Length >= 32 then
                    let hdrLen = Le.u32 d 4
                    let ver = Le.u32 d 8
                    let size = Le.u32 d 24
                    if ver <> 0x00010000u then (hw ($"CSS header version {ver:x8}"); false)
                    else
                        gotHeader <- true
                        expected <- int64 size * 4L - int64 hdrLen * 4L
                        received <- 0L
                        true
                else (hw "second or short CSS header"; false)
            | 3 -> (if not gotHeader then hw "public key before CSS header"); gotKey <- true; gotHeader
            | 2 -> (if not gotKey then hw "signature before public key"); gotSig <- true; gotKey
            | 1 ->
                if not gotSig then (hw "data before signature"; false)
                elif d.Length % 4 <> 0 then (hw ($"data fragment of {d.Length} bytes is not 4-byte aligned"); false)
                elif not (checkData d) then (hw "data fragment splits an HCI command"; false)
                else
                    received <- received + int64 d.Length
                    true
            | t -> (hw ($"unknown secure send fragment type {t}"); false)
        if not ok then failed <- true
        // the bootloader answers every fragment on the bulk endpoint
        sendBulkEvent (Pkt.cmdComplete 1 0xfc09 (ret ok))
        if ftype = 1 && expected > 0L && received >= expected then
            let res = if failed || received <> expected || bootParams.IsNone then 1uy else 0uy
            if res = 0uy then loaded <- bootParams
            log 0 ($"intel: firmware image received ({received} bytes), result {res}")
            ctl.After(5_000_000L, fun () ->
                sendBulkEvent (Pkt.event 0xFF [| 0x06uy; res; 0x09uy; 0xFCuy; 0uy |]))
        [||]

    member private this.IntelReset(p: byte[]) =
        let resetType = if p.Length > 0 then p.[0] else 0uy
        let bootOption = if p.Length > 3 then p.[3] else 0uy
        let bootParam = if p.Length >= 8 then Le.u32 p 4 else 0u
        match mode with
        | Bootloader when loaded.IsSome ->
            let (addr, _, _, _) = loaded.Value
            if bootParam <> addr then hw ($"boot address 0x{bootParam:x} but the image says 0x{addr:x}")
            ctl.After(cfg.BootDelayNs, fun () ->
                mode <- Operational
                ctl.Reset()
                log 0 "intel: operational firmware booted"
                // struct intel_bootup: zero, num_cmds, source, reset_type, reset_reason, ddc_status
                ctl.OnEvent(Pkt.event 0xFF [| 0x02uy; 0uy; 1uy; 0uy; resetType; 0uy; 0uy |]))
        | Bootloader ->
            hw "Intel Reset in the bootloader without a valid image"
        | Operational when bootOption = 0uy && resetType = 1uy ->
            // reset to bootloader: the device re-enumerates
            ctl.After(cfg.BootDelayNs, fun () ->
                this.PowerOn()
                ctl.PowerOff()
                reenumerate ())
        | Operational ->
            ctl.After(cfg.BootDelayNs, fun () ->
                ctl.Reset()
                ctl.OnEvent(Pkt.event 0xFF [| 0x02uy; 0uy; 1uy; 0uy; resetType; 0uy; 0uy |]))
        [||]

    member private this.Msft(p: byte[]) =
        match (if p.Length > 0 then int p.[0] else -1) with
        | 0x00 ->
            // features: RSSI monitor BR/EDR + LE, LE advertisement monitor, curve validity, concurrent monitors
            Array.concat [ [| 0uy; 0uy |]; Le.b64 0x1FUL; [| 0uy |] ]
        | 0x03 -> [| 0uy; 0x03uy; 0uy |]
        | 0x04 -> [| 0uy; 0x04uy |]
        | 0x05 ->
            msftFilter <- p.Length > 1 && p.[1] <> 0uy
            [| 0uy; 0x05uy |]
        | s -> [| Status.UnknownCommand; byte s |]

    interface IVendorExt with
        member this.Command(op, p) =
            match mode, op with
            | _, 0xfc05 -> Some (versionTlv ())
            | Bootloader, 0xfc09 -> Some (this.SecureSend p)
            | _, 0xfc01 -> Some (this.IntelReset p)
            | Bootloader, o when o = Op.Reset -> ctl.Reset(); Some [| 0uy |]
            | Bootloader, _ ->
                hw ($"command {op:x4} in the bootloader")
                Some [| Status.UnknownCommand |]
            | Operational, 0xfc8b ->
                ddcWrites <- ddcWrites + 1
                Some [| 0uy |]
            | Operational, 0xfc52 -> Some [| 0uy |]
            | Operational, 0xfc86 -> Some (Array.zeroCreate 9)
            | Operational, 0xfc3f -> Some [| 0uy |]
            // Read Supported (debug) Features: status, page, max page, page bits
            | Operational, 0xfca6 ->
                let page = if p.Length > 0 then int p.[0] else 1
                let bits = Array.zeroCreate<byte> 16
                if page = 1 then bits.[0] <- 0x3Fuy
                Some (Array.concat [ [| 0uy; byte page; 2uy |]; bits ])
            | Operational, 0xfca1 -> Some [| 0uy |]       // link statistics trace enable
            | Operational, 0xfc0a -> Some [| 0uy |]
            | Operational, 0xfc1e -> Some (this.Msft p)
            | Operational, 0xfcb3 ->
                let u = Le.b32
                Some (Array.concat [ [| 0uy; 0uy |]; u 0u; u 0x00010000u; u 0x00010000u
                                     [| 23uy; 1uy; 0uy; 0uy |]; [| 23uy; 1uy; 0uy; 0uy |]
                                     u 0u; u 0u; u 0u; u 0u; u 0u; u 0u; u 0u; u cfg.CnviTop; u cfg.CnvrTop
                                     u 0u; u 0u; u 0u; u 0u ])
            | Operational, o when (o >>> 10) = 0x3F ->
                log 0 ($"intel: unhandled vendor command {o:x4}")
                Some [| Status.UnknownCommand |]
            | _ -> None
