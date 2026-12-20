/// The firmware image Linux loads (iwlwifi-<mac>-<rf>-<api>.ucode, TLV format):
/// the model reads the same file to know which firmware it is "running" --
/// the command/notification versions it speaks (IWL_UCODE_TLV_CMD_VERSIONS),
/// its capabilities, and the exact sections the host must place in DRAM.
namespace FakeWifi

open System
open System.IO
open System.Collections.Generic
open System.Security.Cryptography

type UcodeSection = { Offset: uint32; Data: byte[] }

type Ucode =
    { Path: string
      Human: string
      /// IWL_UCODE_TLV_FW_VERSION: major, minor, local
      Major: uint32
      Minor: uint32
      Local: uint32
      /// (group, cmd) -> (cmd_ver, notif_ver); 99 = "unknown/not used" in the TLV
      CmdVersions: Dictionary<int * int, int * int>
      Capa: uint32[]
      Api: uint32[]
      Sections: UcodeSection list
      InitSections: UcodeSection list
      Iml: byte[]
      NumStations: int
      NumLinks: int
      NumScanChannels: int
      PhySku: uint32
      Flags: uint32
      /// HW_TYPE TLV (mac type / rf id the image is built for)
      HwType: byte[]
      /// LMAC_DEBUG_ADDRS (iwl_lmac_debug_addrs, 32 bytes) - what ALIVE reports for LMAC1
      LmacDbg: byte[]
      /// UMAC_DEBUG_ADDRS (iwl_umac_debug_addrs, 8 bytes) - what ALIVE reports for the UMAC
      UmacDbg: byte[] }

    member u.CmdVer(group: int, cmd: int, def: int) =
        match u.CmdVersions.TryGetValue((group, cmd)) with
        | true, (c, _) when c <> 99 -> c
        | _ -> def
    member u.NotifVer(group: int, cmd: int, def: int) =
        match u.CmdVersions.TryGetValue((group, cmd)) with
        | true, (_, n) when n <> 99 -> n
        | _ -> def
    member u.HasCapa(bit: int) =
        let i = bit / 32
        i < u.Capa.Length && (u.Capa.[i] >>> (bit % 32)) &&& 1u = 1u
    member u.HasApi(bit: int) =
        let i = bit / 32
        i < u.Api.Length && (u.Api.[i] >>> (bit % 32)) &&& 1u = 1u
    member u.VersionString = $"{u.Major}.{u.Minor:x8}.{u.Local}"

module Ucode =
    let private sha (b: byte[]) = Convert.ToHexString(SHA256.HashData b).ToLowerInvariant()

    let parse (path: string) : Ucode =
        let raw = File.ReadAllBytes path
        if raw.Length < 88 || Le.u32 raw 0 <> 0u || Le.u32 raw 4 <> 0x0a4c5749u then
            failwith ("not an iwlwifi TLV firmware file: " + path)
        let human = Text.Encoding.ASCII.GetString(raw, 8, 64).TrimEnd('\000')
        let cmdv = Dictionary<int * int, int * int>()
        let capa = Array.zeroCreate<uint32> 8
        let api = Array.zeroCreate<uint32> 8
        let secs = List<UcodeSection>()
        let init = List<UcodeSection>()
        let mutable iml = [||]
        let mutable major, minor, local = 0u, 0u, 0u
        let mutable nsta, nlinks, nscan, phySku, flags = 16, 0, 0, 0u, 0u
        let mutable hwType = [||]
        let mutable lmacDbg = Array.zeroCreate<byte> 32
        let mutable umacDbg = Array.zeroCreate<byte> 8
        let mutable off = 88
        while off + 8 <= raw.Length do
            let t = int (Le.u32 raw off)
            let l = int (Le.u32 raw (off + 4))
            let d = Le.sub raw (off + 8) l
            off <- off + 8 + ((l + 3) &&& ~~~3)
            match t with
            | 48 ->
                for i in 0 .. 4 .. l - 4 do
                    cmdv.[(int d.[i + 1], int d.[i])] <- (int d.[i + 2], int d.[i + 3])
            | 30 -> let idx = int (Le.u32 d 0) in if idx < capa.Length then capa.[idx] <- Le.u32 d 4
            | 29 -> let idx = int (Le.u32 d 0) in if idx < api.Length then api.[idx] <- Le.u32 d 4
            | 36 -> major <- Le.u32 d 0; minor <- Le.u32 d 4; local <- Le.u32 d 8
            | 19 -> secs.Add { Offset = Le.u32 d 0; Data = Le.sub d 4 (l - 4) }
            | 20 -> init.Add { Offset = Le.u32 d 0; Data = Le.sub d 4 (l - 4) }
            | 52 -> iml <- d
            | 31 -> nscan <- int (Le.u32 d 0)
            | 23 -> phySku <- Le.u32 d 0
            | 18 -> flags <- Le.u32 d 0
            | 58 -> hwType <- d
            | 54 when d.Length = 8 -> umacDbg <- d
            | 55 when d.Length = 32 -> lmacDbg <- d
            | 0x100 -> nsta <- int (Le.u32 d 0)
            | 0x101 -> nlinks <- int (Le.u32 d 0)
            | _ -> ()
        { Path = path; Human = human; Major = major; Minor = minor; Local = local
          CmdVersions = cmdv; Capa = capa; Api = api; Sections = List.ofSeq secs; Iml = iml
          InitSections = List.ofSeq init
          NumStations = nsta; NumLinks = nlinks; NumScanChannels = nscan; PhySku = phySku
          Flags = flags; HwType = hwType; LmacDbg = lmacDbg; UmacDbg = umacDbg }

    /// The image split as iwl_pcie_init_fw_sec places it in DRAM:
    /// lmac sections, CPU1_CPU2 separator, umac sections, PAGING separator, paging.
    let dramLayout (u: Ucode) =
        let isSep (s: UcodeSection) = s.Offset = 0xFFFFCCCCu || s.Offset = 0xAAAABBBBu
        let secs = Array.ofList u.Sections
        let take start = secs |> Array.skip (min start secs.Length) |> Array.takeWhile (isSep >> not)
        let lmac = take 0
        let umac = take (lmac.Length + 1)
        let paging = take (lmac.Length + umac.Length + 2)
        lmac, umac, paging

    let digest (b: byte[]) = sha b

    /// Expected payloads for the model's ALIVE SKU. The files supplied by
    /// linux-firmware contain independent SKU sections, not one DMA blob.
    let pnvmPayloads (opts: WifiOptions) (path: string) =
        let raw = File.ReadAllBytes path
        let chunks = List<ArraySegment<byte>>()
        let mutable sku, hw, doneSection = false, false, false
        let mutable off = 0
        while not doneSection && off < raw.Length do
            if raw.Length - off < 8 then failwith $"truncated PNVM header at {off}"
            let t, n = Le.i32 raw off, Le.i32 raw (off + 4)
            let d = off + 8
            if n < 0 || n > ((raw.Length - d) &&& ~~~3) then failwith $"truncated PNVM TLV at {off}"
            match t with
            | 64 when hw && chunks.Count > 0 -> doneSection <- true
            | 64 ->
                chunks.Clear()
                hw <- false
                sku <- n >= 12 && Le.u32 raw d = opts.Sku && Le.u64 raw (d + 4) = 0UL
            | 58 when sku && n >= 4 ->
                hw <- hw || (Le.u16 raw d = opts.MacType && Le.u16 raw (d + 2) = 0x10D)
            | 19 when sku && n > 4 && Le.u32 raw d <> 0xDDDDEEEEu ->
                chunks.Add(ArraySegment(raw, d + 4, n - 4))
            | _ -> ()
            off <- d + ((n + 3) &&& ~~~3)
        if not hw || chunks.Count = 0 || chunks.Count > 64 then
            failwith $"no valid {opts.Model} PNVM section for SKU {opts.Sku:x} in {path}"
        chunks.ToArray()
