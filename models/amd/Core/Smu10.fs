/// SMU 10 (MP1) high-level emulation for Raven/Picasso: the PPSMC mailbox
/// (C2PMSG_66 message, _82 argument/result, _90 response), the DC clock
/// mailbox (C2PMSG_67/_83/_91), table transfers to/from driver DRAM, power
/// gating state (GFX/SDMA/VCN) and the sensors amdgpu reads.
/// Sources: pm/powerplay/smumgr/smu10_smumgr.c, hwmgr/smu10_hwmgr.c,
/// inc/rv_ppsmc.h, inc/smu10_driver_if.h, display rv1_clk_mgr_vbios_smu.c.
namespace FakeAmd

open System
open FakeAmd.RavenRegs

module Ppsmc =
    let TestMessage = 0x01u
    let GetSmuVersion = 0x02u
    let GetDriverIfVersion = 0x03u
    let PowerUpGfx = 0x06u
    let EnableGfxOff = 0x07u
    let DisableGfxOff = 0x08u
    let PowerDownVcn = 0x0Bu
    let PowerUpVcn = 0x0Cu
    let PowerDownSdma = 0x0Du
    let PowerUpSdma = 0x0Eu
    let SetDriverDramAddrHigh = 0x1Au
    let SetDriverDramAddrLow = 0x1Bu
    let TransferTableSmu2Dram = 0x1Cu
    let TransferTableDram2Smu = 0x1Du
    let DeviceDriverReset = 0x1Eu
    let GetGfxclkFrequency = 0x2Au
    let GetFclkFrequency = 0x2Bu
    let GetMinGfxclkFrequency = 0x2Cu
    let GetMaxGfxclkFrequency = 0x2Du
    let SetHardMinGfxClk = 0x31u
    let SetSoftMaxGfxClk = 0x30u
    let GetGfxBusy = 0x3Du
    let Count = 0x42u
    let Result_OK = 0x1u
    let Result_UnknownCmd = 0xFEu
    let Result_Failed = 0xFFu

/// Clock table the SMU firmware reports (DpmClocks_t, 160 bytes): {Freq MHz, Vol mV}.
module Smu10Tables =
    let dcef = [| 300, 750; 600, 900; 600, 900; 600, 900 |]
    let soc = [| 200, 750; 300, 775; 400, 800; 600, 850; 720, 900; 800, 950; 1067, 1000; 1200, 1050 |]
    let fclk = [| 400, 750; 933, 850; 1067, 950; 1200, 1050 |]
    let dpmClocks () =
        let b = Array.zeroCreate<byte> 160
        let put (o: int) (f: int, v: int) =
            BitConverter.TryWriteBytes(Span(b, o, 4), uint32 f) |> ignore
            BitConverter.TryWriteBytes(Span(b, o + 4, 4), uint32 v) |> ignore
        dcef |> Array.iteri (fun i c -> put (0 + 8 * i) c)
        soc |> Array.iteri (fun i c -> put (32 + 8 * i) c)
        fclk |> Array.iteri (fun i c -> put (96 + 8 * i) c)
        fclk |> Array.iteri (fun i c -> put (128 + 8 * i) c)
        b
    let TABLE_WATERMARKS = 1u
    let TABLE_DPMCLOCKS = 4u

type Smu10(ctx: Ctx, gmc: Gmc9) =
    inherit IpBlock(ctx, MP1)
    let r = ctx.Regs
    let view = VmView(gmc.Mm, gmc.Mem, 0)
    let isPicasso = ctx.Chip.DeviceId = 0x15D8
    /// SMU firmware version (raw, program<<24|major<<16|minor<<8|debug):
    /// Raven1 30.85.0 (GFXOFF, GetGfxBusy, non-kicker RLC), Picasso 4.30.60.
    let smuVersion = if isPicasso then 0x00041E3Cu else 0x001E5500u
    let driverIfVersion = 6u
    let gfxMinMhz = 200u
    let gfxMaxMhz = if isPicasso then 1200u else 1100u
    let mutable dramAddr = 0UL
    let mutable gfxOff = false
    let mutable sdmaOn = false
    let mutable vcnOn = false
    let mutable hardMinGfx = gfxMinMhz
    let mutable softMaxGfx = gfxMaxMhz
    let mutable messages = 0
    let mutable unknown = 0
    let mutable watermarks : byte[] = null
    let mutable driverReset : unit -> unit = ignore

    let handle (msg: uint32) (arg: uint32) : uint32 * uint32 =   // (response, return value)
        messages <- messages + 1
        let ok v = Ppsmc.Result_OK, v
        match msg with
        | 0x01u -> ok (arg + 1u)
        | 0x02u -> ok smuVersion
        | 0x03u -> ok driverIfVersion
        | 0x06u -> gfxOff <- false; ok 0u
        | 0x07u -> gfxOff <- true; ok 0u
        | 0x08u -> gfxOff <- false; ok 0u
        | 0x0Bu -> vcnOn <- false; ok 0u
        | 0x0Cu -> vcnOn <- true; ok 0u
        | 0x0Du -> sdmaOn <- false; ok 0u
        | 0x0Eu -> sdmaOn <- true; ok 0u
        | 0x1Au -> dramAddr <- (dramAddr &&& 0xFFFFFFFFUL) ||| (uint64 arg <<< 32); ok 0u
        | 0x1Bu -> dramAddr <- (dramAddr &&& 0xFFFFFFFF00000000UL) ||| uint64 arg; ok 0u
        | 0x1Cu ->
            if arg = Smu10Tables.TABLE_DPMCLOCKS then
                let t = Smu10Tables.dpmClocks ()
                if dramAddr > UInt64.MaxValue - uint64 (t.Length - 1) then
                    ctx.Lint("smu_table_fault", $"write_{arg}:overflow", $"SMU: TABLE_DPMCLOCKS address overflow at 0x{dramAddr:x} ({t.Length} bytes)")
                    Ppsmc.Result_Failed, 0u
                elif view.WriteBytes(dramAddr, t, 0, t.Length) then ok 0u
                else
                    ctx.Lint("smu_table_fault", $"write_{arg}", $"SMU: TABLE_DPMCLOCKS write fault at 0x{dramAddr:x} ({t.Length} bytes)")
                    Ppsmc.Result_Failed, 0u
            elif arg = Smu10Tables.TABLE_WATERMARKS && not (isNull watermarks) then
                if watermarks.Length > 0 && dramAddr > UInt64.MaxValue - uint64 (watermarks.Length - 1) then
                    ctx.Lint("smu_table_fault", $"write_{arg}:overflow", $"SMU: TABLE_WATERMARKS address overflow at 0x{dramAddr:x} ({watermarks.Length} bytes)")
                    Ppsmc.Result_Failed, 0u
                elif view.WriteBytes(dramAddr, watermarks, 0, watermarks.Length) then ok 0u
                else
                    ctx.Lint("smu_table_fault", $"write_{arg}", $"SMU: TABLE_WATERMARKS write fault at 0x{dramAddr:x} ({watermarks.Length} bytes)")
                    Ppsmc.Result_Failed, 0u
            else ok 0u
        | 0x1Du ->
            if arg = Smu10Tables.TABLE_WATERMARKS then
                if dramAddr > UInt64.MaxValue - 123UL then
                    ctx.Lint("smu_table_fault", $"{arg}:overflow", $"SMU: TABLE_WATERMARKS read address overflow at 0x{dramAddr:x} (124 bytes)")
                    Ppsmc.Result_Failed, 0u
                else
                    let tmp = Array.zeroCreate<byte> 124
                    if view.ReadBytes(dramAddr, tmp, 0, 124) then
                        watermarks <- tmp
                        ok 0u
                    else
                        ctx.Lint("smu_table_fault", string arg, $"SMU: TABLE_WATERMARKS read fault at 0x{dramAddr:x} (124 bytes)")
                        Ppsmc.Result_Failed, 0u
            else ok 0u
        | 0x1Eu ->                                         // DeviceDriverReset (mode 2)
            ctx.Log "SMU: DeviceDriverReset, GFX and SDMA reset"
            driverReset ()
            ok 0u
        | 0x2Au -> ok (if gfxOff then 0u else max hardMinGfx (min softMaxGfx gfxMaxMhz))
        | 0x2Bu -> ok 1200u
        | 0x2Cu -> ok gfxMinMhz
        | 0x2Du -> ok gfxMaxMhz
        | 0x30u -> softMaxGfx <- arg; ok 0u
        | 0x31u -> hardMinGfx <- arg; ok 0u
        | 0x3Du -> ok 0u                                   // GetGfxBusy: idle
        | m when m < Ppsmc.Count -> ok 0u                  // settings: accepted
        | m ->
            unknown <- unknown + 1
            ctx.Lint("smu_message", m.ToString("x"), $"""SMU: unknown PPSMC message 0x{m:x} arg 0x{arg:x}""")
            Ppsmc.Result_UnknownCmd, 0u

    /// Mode 2 resets the GFX and SDMA engines; the SMU, PSP and the memory
    /// contents stay up. The device supplies the engines.
    member _.OnDriverReset with set f = driverReset <- f
    member _.Messages = messages
    member _.Unknown = unknown
    member _.GfxOn = not gfxOff
    member _.SdmaPowered = sdmaOn
    member _.VcnPowered = vcnOn

    override _.Reset() =
        dramAddr <- 0UL; gfxOff <- false; sdmaOn <- false; vcnOn <- false
        hardMinGfx <- gfxMinMhz; softMaxGfx <- gfxMaxMhz; messages <- 0; unknown <- 0; watermarks <- null
        r.Plain(Mp.MP1_SMN_C2PMSG_82, 0u)
        r.Plain(Mp.MP1_SMN_C2PMSG_90, Ppsmc.Result_OK)     // idle: last response OK
        r.Plain(Mp.MP1_SMN_C2PMSG_66, 0u)
        r.OnWrite(Mp.MP1_SMN_C2PMSG_66, fun a v ->
            r.[a] <- v
            let resp, ret = handle (v &&& 0xFFFFu) r.[Mp.MP1_SMN_C2PMSG_82]
            r.[Mp.MP1_SMN_C2PMSG_82] <- ret
            r.[Mp.MP1_SMN_C2PMSG_90] <- resp)
        // DC (VBIOS-SMU) mailbox: SetDispclkFreq/SetDprefclkFreq in MHz, echoes the clock.
        r.Plain(Mp.MP1_SMN_C2PMSG_83, 0u)
        r.Plain(Mp.MP1_SMN_C2PMSG_91, Ppsmc.Result_OK)
        r.Plain(Mp.MP1_SMN_C2PMSG_67, 0u)
        r.OnWrite(Mp.MP1_SMN_C2PMSG_67, fun a v ->
            r.[a] <- v
            r.[Mp.MP1_SMN_C2PMSG_91] <- Ppsmc.Result_OK)
        // THM: 45 degC (CUR_TEMP in 1/8 degC at bits 31:21)
        r.Plain(Thm.THM_TCON_CUR_TMP, 360u <<< 21)
        // PWR: GFXOFF status 2 = GFX powered.  The model keeps GFX powered (an
        // EnableGfxOff request is accepted; GFX is back on before any access).
        r.Plain(Pwr.PWR_MISC_CNTL_STATUS, 2u <<< 1)
        r.OnWrite(Pwr.PWR_MISC_CNTL_STATUS, fun a v -> r.[a] <- (v &&& ~~~6u) ||| (2u <<< 1))
