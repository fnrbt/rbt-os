/// The embedded firmware's host-visible behaviour (what iwlwifi-so-a0-gf-a0
/// does on the device's CPUs), judged by iwlmvm: ALIVE, PNVM, the host
/// commands and their responses, notifications.  Versions come from the
/// loaded image's CMD_VERSIONS table (Ucode); anything the model does not
/// implement is an error in the verdict (a real firmware would assert).
namespace FakeWifi

open System
open System.Collections.Generic
open FakeWifi.Air

module Grp =
    let LEGACY = 0
    let LONG = 1
    let SYSTEM = 2
    let MAC_CONF = 3
    let PHY_OPS = 4
    let DATA_PATH = 5
    let SCAN = 6
    let LOCATION = 8
    let BT_COEX = 9
    let PROT_OFFLOAD = 0xb
    let REG_NVM = 0xc
    let DEBUG = 0xf
    let STATISTICS = 0x10

/// A host command as the firmware sees it.
type HostCmd =
    { Group: int
      Cmd: int
      /// version byte of the wide header (0 = default)
      Ver: int
      Seq: int
      Data: byte[] }
    member c.Name = CmdNames.name c.Group c.Cmd

/// Outcome of a handler: the response payload (None = no response packet).
type CmdResult =
    | Resp of byte[]
    | NoResp

type Firmware(opts: WifiOptions, trans: Transport, ucode: Ucode, log: int -> string -> unit) =
    let handlers = Dictionary<int * int, HostCmd -> CmdResult>()
    let unknown = HashSet<string>()
    let errors = List<string>()
    let warns = List<string>()
    let mutable alive = false
    let mutable failScdRemoveCount = 0
    let mutable failInitCmdCount = 0
    let mutable failKeyCmdCount = 0
    let pnvm = opts.Pnvm |> Option.map (Ucode.pnvmPayloads opts)
    do
        if opts.FhBoot then
            let wantMajor = if opts.Iwl7000 then 29u else 36u
            if ucode.Major <> wantMajor || ucode.InitSections.IsEmpty || ucode.Sections.IsEmpty || ucode.Iml.Length <> 0 then
                failwith $"firmware {ucode.Path} lacks API {wantMajor} split INIT/RT images"
        elif ucode.HwType.Length < 4 || Le.u16 ucode.HwType 0 <> opts.MacType ||
             Le.u16 ucode.HwType 2 <> (if opts.Cc then 0x10A else 0x10D) then
            failwith $"firmware {ucode.Path} has wrong MAC/RF for {opts.Model}"
    let mutable cmdCount = 0
    let status0 () = (let b = Array.zeroCreate<byte> 4 in b)

    /// RSS indirection table (128 entries; RX queue numbers) from RSS_CONFIG_CMD
    member val Rss : byte[] = Array.zeroCreate 128 with get, set
    /// current regulatory domain (MCC) the LAR engine applied
    member val Mcc = "00" with get, set
    /// fault injection: drop the next N SCD_QUEUE_CONFIG remove responses
    member _.FailScdRemove
        with get () = failScdRemoveCount > 0
        and set v = failScdRemoveCount <- if v then 1 else 0
    member _.FailScdRemoveCount
        with get () = failScdRemoveCount
        and set v = failScdRemoveCount <- max 0 v
    /// Consume one armed SCD_QUEUE_CONFIG remove fault if present.
    member _.TakeFailScdRemove() =
        if failScdRemoveCount > 0 then
            failScdRemoveCount <- failScdRemoveCount - 1
            true
        else false
    /// fault injection: drop the next N firmware init command responses
    /// (INIT_EXTENDED_CFG_CMD on unified devices; PHY_CONFIGURATION_CMD on FH split boot)
    member _.FailInitCmd
        with get () = failInitCmdCount > 0
        and set v = failInitCmdCount <- if v then 1 else 0
    member _.FailInitCmdCount
        with get () = failInitCmdCount
        and set v = failInitCmdCount <- max 0 v
    /// Consume one armed firmware init-command fault if present.
    member _.TakeFailInitCmd() =
        if failInitCmdCount > 0 then
            failInitCmdCount <- failInitCmdCount - 1
            true
        else false
    /// fault injection: reject the next N key-install commands
    /// (SEC_KEY_CMD add on unified devices; ADD_STA_KEY add on FH split boot)
    member _.FailKeyCmd
        with get () = failKeyCmdCount > 0
        and set v = failKeyCmdCount <- if v then 1 else 0
    member _.FailKeyCmdCount
        with get () = failKeyCmdCount
        and set v = failKeyCmdCount <- max 0 v
    /// Consume one armed key-install fault if present.
    member _.TakeFailKeyCmd() =
        if failKeyCmdCount > 0 then
            failKeyCmdCount <- failKeyCmdCount - 1
            true
        else false
    member _.Errors = errors
    member _.Warns = warns
    member _.Ucode = ucode
    member _.Trans = trans
    member _.Alive = alive
    member _.CmdCount = cmdCount
    member _.Log = log
    member _.Error(msg: string) = errors.Add msg; log 2 msg
    member _.Warn(msg: string) = warns.Add msg; log 1 msg

    /// Register a handler for (group, cmd); LONG_GROUP aliases LEGACY.
    member _.On(group: int, cmd: int, h: HostCmd -> CmdResult) =
        handlers.[(group, cmd)] <- h
        if group = Grp.LEGACY then handlers.[(Grp.LONG, cmd)] <- h

    /// Firmware-originated notification (SEQ_RX_FRAME) on RX queue q.
    member _.Notify(group: int, cmd: int, payload: byte[], ?queue: int) =
        let q = defaultArg queue 0
        if opts.TraceCmds then log 0 ($"notif {CmdNames.name group cmd} len {payload.Length} q{q}")
        trans.PostRx(q, group, cmd, 0x8000, payload)

    member this.Start() =
        alive <- true
        // UCODE_ALIVE_NTFY (iwl_alive_ntf_v7, notif version from CMD_VERSIONS: 6)
        // API 36 stores the ALIVE version in the command column.
        let ver = if opts.FhBoot then ucode.CmdVer(Grp.LEGACY, 1, 0) else ucode.NotifVer(Grp.LEGACY, 1, 6)
        if ver <> (if opts.FhBoot then 3 else 6) then this.Error($"ALIVE notification version {ver} not modelled")
        let w = LeWriter()
        w.U16(0xCAFE).U16(0) |> ignore                       // status OK, flags
        // LMAC1: version + the debug pointers this image declares (LMAC_DEBUG_ADDRS TLV);
        // LMAC2 absent on SO/GF (no CDB): all zero.
        w.U32(ucode.Major).U32(ucode.Minor)
         .U8(if trans.FhInit then 9 else 0).U8(1).U8(0).U8(0)
         .U32(0u)                                              // timestamp
         .Bytes(ucode.LmacDbg) |> ignore
        if ver >= 6 then w.Zero(48) |> ignore
        // UMAC: version + UMAC_DEBUG_ADDRS
        w.U32(ucode.Major).U32(ucode.Minor).Bytes(ucode.UmacDbg) |> ignore
        if ver >= 6 then
            w.U32(opts.Sku).U32(0u).U32(0u) |> ignore
            w.U64(0UL).U32(0u).U32(0u) |> ignore
        trans.RaiseHw Csr.HW_ALIVE
        this.Notify(Grp.LEGACY, 1, w.ToArray())

    /// Run when the firmware stops (device reset / power down): its RAM state is gone.
    member val StopHooks = System.Collections.Generic.List<unit -> unit>()
    member this.Stop() =
        alive <- false
        for h in this.StopHooks do h ()

    member this.Doorbell(v: uint32) =
        if v &&& Prph.DOORBELL_PNVM <> 0u then
            // PNVM: the host put the payloads for our SKU in DRAM and pointed
            // prph_scratch.pnvm_cfg at them.
            let sc = trans.DmaRead(trans.PrphScratch, 32)
            let base' = Le.u64 sc 16
            let size = Le.u32 sc 24
            let valid =
                match pnvm with
                | _ when base' = 0UL || size = 0u -> false
                | None -> true
                | Some chunks ->
                    let fragmented = ucode.HasCapa 32
                    let table = if fragmented then trans.DmaRead(base', chunks.Length * 8) else Array.empty
                    let mutable pos = 0
                    let mutable ok = true
                    for i = 0 to chunks.Length - 1 do
                        let chunk = chunks.[i]
                        let addr = if fragmented then Le.u64 table (i * 8) else base' + uint64 pos
                        if ok then
                            ok <- addr <> 0UL && trans.DmaRead(addr, chunk.Count).AsSpan().SequenceEqual(chunk.AsSpan())
                        pos <- pos + chunk.Count
                    ok && uint32 pos = size
            if not valid then
                this.Error($"PNVM DMA does not match {opts.Model} SKU {opts.Sku:x} ({size} bytes at 0x{base':x})")
            else
                if pnvm.IsSome then log 0 ($"PNVM verified: SKU {opts.Sku:x}, {size} bytes, fragmented={ucode.HasCapa 32}")
                trans.Clock.Schedule(trans.Clock.NowNs() + 2_000_000L, fun () ->
                    if alive then
                        let b = Array.zeroCreate<byte> 4
                        this.Notify(Grp.REG_NVM, 0xFE, b)) |> ignore
        elif v = 1u then
            // NMI: the firmware asserts (as on HW, NMI_INTERRUPT_UMAC/LMAC) and
            // reports it through the SW error interrupt.
            this.Warn("NMI from host: firmware asserts")
            trans.Clock.Schedule(trans.Clock.NowNs() + 100_000L, fun () ->
                alive <- false
                trans.RaiseHw Csr.HW_SW_ERR) |> ignore
        elif v &&& Prph.DOORBELL_RESET_HANDSHAKE = Prph.DOORBELL_RESET_HANDSHAKE then
            // firmware acknowledges the reset handshake and stops
            trans.Clock.Schedule(trans.Clock.NowNs() + 1_000_000L, fun () ->
                trans.RaiseHw Csr.HW_RESET_DONE) |> ignore
        else this.Warn($"doorbell 0x{v:x} not modelled")

    member this.HostCommand (group: int) (cmd: int) (ver: int) (seq: int) (data: byte[]) =
        cmdCount <- cmdCount + 1
        let c = { Group = group; Cmd = cmd; Ver = ver; Seq = seq; Data = data }
        if opts.TraceCmds then log 0 ($"cmd {c.Name} ({group:x}.{cmd:x2}) v{ver} seq 0x{seq:x4} len {data.Length}")
        let lookup = if opts.FhBoot && group = Grp.LEGACY then Grp.LONG else group
        let res =
            match handlers.TryGetValue((lookup, cmd)) with
            | true, h ->
                try h c
                with ex ->
                    this.Error($"handler {c.Name} failed: {ex.Message}")
                    Resp(status0 ())
            | _ ->
                let key = $"{c.Name} ({group:x}.{cmd:x2}) v{ver} len {data.Length}"
                if unknown.Add key then this.Error("unmodelled host command " + key)
                Resp(status0 ())
        match res with
        | Resp p -> trans.PostRx(0, group, cmd, seq, p)
        | NoResp -> ()
