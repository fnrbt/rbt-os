/// MediaTek MT7922 Bluetooth (USB) vendor personality, as btmtk (Linux v7.0
/// drivers/bluetooth/btmtk.c, btmtk_usb_setup 79xx path) drives it:
///   - id registers by vendor control IN bRequest 0x63: 0x80000008 (legacy
///     chip id, 0 here), 0x70010200 dev id 0x7922, 0x80021004 fw version
///     (low byte 0 -> BT_RAM_CODE_MT7922_1_1_hdr.bin), 0x70010020 flavor;
///   - "uhw" registers by bRequest 0x01/0xDE (read) and 0x02/0x5E (write)
///     (EP reset option, subsys reset, misc, WDT);
///   - WMT commands as HCI command 0xfc6f on EP0 with no Command Complete;
///     the WMT event (0xE4) is fetched by polling vendor control IN
///     (bRequest 1, wValue 48, 64 bytes): a zero-length answer means "not
///     yet", like the real chip;
///   - PATCH_DWNLD: per section a flag-0 header (the 52 section-map bytes
///     after the common part) answered "undone" (flag 0) or "done" (flag 2,
///     already in RAM), then dlsize bytes in flag 1/2/3 blocks of <= 250
///     (single-chunk sections <= 250 use flag 1 per btmtk_setup_firmware_79xx);
///   - FUNC_CTRL (op 6) param 1 turns the BT function on (status 0x404);
///     HCI is only served while the function is on;
///   - MSFT 0xFD30, AOSP 0xFD53 (v1.00, quality report), TCI sleep 0xFC7A.
namespace FakeBt

open System
open System.Collections.Generic

type MtkConfig =
    { DevId: uint32
      FwVersion: uint32
      Flavor: uint32
      /// sections the patch file carries with dlsize > 0 (validated by size)
      ExpectSections: int
      ActivateNs: int64 }

module MtkConfig =
    let mt7922 = { DevId = 0x7922u; FwVersion = 0x8A00u; Flavor = 0u; ExpectSections = 2; ActivateNs = 2_000_000L }

type MtkVendor(cfg: MtkConfig, ctl: Controller, log: int -> string -> unit) =
    let wmtEvents = Queue<byte[]>()
    let uhw = Dictionary<uint32, uint32>()
    let loadedSections = HashSet<uint32>()
    let mutable sectionAddr = 0u
    let mutable sectionLeft = -1
    let mutable expectFlag = -1
    let mutable funcOn = false
    let mutable isoOverIntr = false
    let mutable lint = 0
    let hw (msg: string) =
        lint <- lint + 1
        log 1 ($"HWLINT mtk: {msg}")
    let wmtEvent (op: int) (flag: int) (extra: byte[]) =
        let body = Array.concat [ [| 2uy; byte op |]; Le.b16 (1 + extra.Length); [| byte flag |]; extra ]
        wmtEvents.Enqueue(Array.concat [ [| 0xE4uy; byte body.Length |]; body ])

    member _.Lint = lint
    member _.FunctionOn = funcOn
    member _.Summary() = $"mtk func={funcOn} sections={loadedSections.Count} iso-over-intr={isoOverIntr}"

    /// Power loss: RAM patch and function state are gone.
    member _.PowerOn() =
        wmtEvents.Clear()
        loadedSections.Clear()
        funcOn <- false
        isoOverIntr <- false
        sectionLeft <- -1
        expectFlag <- -1
        uhw.Clear()

    member private this.Wmt(pkt: byte[]) =
        // 6f fc len | dir op dlen(2) flag | data
        if pkt.Length < 8 || pkt.[3] <> 1uy then hw "malformed WMT command"
        else
        let op = int pkt.[4]
        let dlen = Le.u16 pkt 5 - 1
        let flag = int pkt.[7]
        let data = Le.sub pkt 8 (pkt.Length - 8)
        if data.Length <> dlen then hw ($"WMT dlen {dlen} but {data.Length} data bytes")
        match op with
        | 0x01 when flag = 0 ->
            if data.Length < 9 || data.[0] <> 0uy then
                hw "PATCH_DWNLD section header malformed"
                wmtEvent 1 1 [||]
            else
                let addr = Le.u32 data 1
                let size = int (Le.u32 data 5)
                if sectionLeft > 0 then hw ($"new section while {sectionLeft} bytes of the last are missing")
                if size <= 0 then
                    hw ($"PATCH_DWNLD invalid section size {size}")
                    sectionLeft <- -1
                    expectFlag <- -1
                    wmtEvent 1 1 [||]
                elif loadedSections.Contains addr then
                    sectionLeft <- -1
                    expectFlag <- -1
                    wmtEvent 1 2 [||]
                else
                    sectionAddr <- addr
                    sectionLeft <- size
                    expectFlag <- 1
                    wmtEvent 1 0 [||]
        | 0x01 ->
            if sectionLeft <= 0 then hw "PATCH_DWNLD data without a section header"
            elif flag <> expectFlag && not (expectFlag = 2 && flag = 3) then
                hw ($"PATCH_DWNLD block flag {flag}, expected {expectFlag}")
            else
                sectionLeft <- sectionLeft - data.Length
                let over = data.Length > 250
                if over then hw "PATCH_DWNLD block over 250 bytes"
                if flag = 3 || sectionLeft <= 0 then
                    // btmtk_setup_firmware_79xx checks first_block before end-of-section,
                    // so a single-chunk section (<= 250 B) is sent with flag 1.
                    let endOk = sectionLeft = 0 && (flag = 3 || (expectFlag = 1 && flag = 1))
                    if not endOk then hw ($"section ends with flag {flag}, {sectionLeft} bytes left")
                    elif not over then
                        loadedSections.Add sectionAddr |> ignore
                        log 0 ($"mtk: patch section 0x{sectionAddr:x8} loaded")
                    sectionLeft <- -1
                    expectFlag <- -1
                else expectFlag <- 2
            wmtEvent 1 0 [||]
        | 0x06 ->
            let on = data.Length > 0 && data.[0] = 1uy
            if on && loadedSections.Count < cfg.ExpectSections then hw "FUNC_CTRL on before the patch is loaded"
            if on && not funcOn then ctl.Reset()
            funcOn <- on
            wmtEvent 6 0 [| 0x04uy; (if on then 0x04uy else 0x00uy) |]
        | 0x17 -> wmtEvent 0x17 (if loadedSections.Count >= cfg.ExpectSections then 1 else 2) [||]
        | 0x07 -> funcOn <- false; wmtEvent 7 0 [||]
        | o ->
            log 0 ($"mtk: WMT op {o:x2} flag {flag}")
            wmtEvent o 0 [||]

    interface IUsbVendor with
        member this.HciCommand(pkt) =
            if pkt.Length >= 2 && Le.u16 pkt 0 = 0xfc6f then
                this.Wmt pkt
                true
            elif not funcOn then
                hw ($"HCI command {Le.u16 pkt 0:x4} while the BT function is off")
                true
            else false
        member this.Control(setup, data, len) =
            let bm = int setup.[0]
            let req = int setup.[1]
            let reg = (uint32 (Le.u16 setup 2) <<< 16) ||| uint32 (Le.u16 setup 4)
            let put (v: uint32) =
                let b = Le.b32 v
                let n = min 4 len
                Array.blit b 0 data 0 n
                n
            match bm, req with
            | 0xC0, 0x63 ->
                Some (put (match reg with
                           | 0x80000008u -> 0u
                           | 0x70010200u -> cfg.DevId
                           | 0x80021004u -> cfg.FwVersion
                           | 0x70010020u -> cfg.Flavor <<< 7
                           | r -> log 0 ($"mtk: read reg {r:x8}"); 0u))
            | 0xC0, 0x01 when Le.u16 setup 2 = 48 ->
                if wmtEvents.Count = 0 then Some 0
                else
                    let e = wmtEvents.Dequeue()
                    let n = min e.Length len
                    Array.blit e 0 data 0 n
                    Some n
            | 0xDE, 0x01 ->
                let v = match uhw.TryGetValue reg with | true, v -> v | _ -> 0u
                let v = if reg = 0x70002610u then v ||| 0x100u else v   // MTK_BT_RST_DONE
                Some (put v)
            | 0x5E, 0x02 ->
                uhw.[reg] <- Le.u32 data 0
                Some 0
            | _ -> None

    interface IVendorExt with
        member this.Command(op, p) =
            match op with
            | 0xfd30 ->
                match (if p.Length > 0 then int p.[0] else -1) with
                | 0x00 -> Some (Array.concat [ [| 0uy; 0uy |]; Le.b64 0x3FUL; [| 0uy |] ])
                | s -> Some [| 0uy; byte s |]
            | 0xfd53 ->
                Some (Array.concat [ [| 0uy; 0x10uy; 1uy |]; Le.b16 0; [| 0x10uy; 1uy; 0x10uy; 0uy |]; Le.b16 0x0100
                                     Le.b16 0; [| 0uy; 0uy; 0uy |]; Le.b32 0u; [| 1uy |]; Le.b32 0u ])
            | 0xfc7a -> Some [| 0uy |]
            // btmtk_usb_isointf_init selects ISO over the interrupt interface.
            | 0xfd98 when p.Length = 2 && p.[0] = 8uy && p.[1] = 1uy ->
                isoOverIntr <- true
                Some [| Status.Success |]
            | 0xfd98 -> Some [| Status.InvalidParams |]
            | o when (o >>> 10) = 0x3F ->
                log 0 ($"mtk: unhandled vendor command {o:x4}")
                Some [| Status.UnknownCommand |]
            | _ -> None
