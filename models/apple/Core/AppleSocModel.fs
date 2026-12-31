namespace FakeApple

open System

/// Top-level pure-F# Apple Silicon M1–M3 Virtual SoC Model (`AppleSocModel`).
/// Owns AICv1/v2 + Fast-IPI, DART T8020/T8110 16 KB IOMMU, SART, PMGR + RVBAR SMP,
/// S5L UART, RTKit ASC mailboxes, SMC, ANS2 NVMe, and WDT.
type AppleSocModel(host: IHost) =
    let gate = obj()
    let aic = AppleAicModel(host)
    let dart = AppleDartModel(host, fun lvl -> aic.SetHwIrq(0, IrqMap.DartFault, lvl))
    let sart = AppleSartModel(host.Profile)
    let uart0 = AppleS5lUartModel(host, fun lvl -> aic.SetHwIrq(0, IrqMap.Uart0, lvl))
    let pmgr = ApplePmgrModel(host)
    let pmgrMini = ApplePmgrModel(host)
    let wdt = AppleWdtModel()

    let smcMbox = AppleAscMailbox(
        (fun lvl -> aic.SetHwIrq(0, IrqMap.SmcMboxSendE, lvl)),
        (fun lvl -> aic.SetHwIrq(0, IrqMap.SmcMboxRecvNE, lvl)))
    let smc = AppleSmcModel(host, smcMbox)

    let ansMbox = AppleAscMailbox(
        (fun lvl -> aic.SetHwIrq(0, IrqMap.AnsMboxSendE, lvl)),
        (fun lvl -> aic.SetHwIrq(0, IrqMap.AnsMboxRecvNE, lvl)))
    let ansNvme = AppleAns2NvmeModel(host, ansMbox, dart, sart, fun lvl -> aic.SetHwIrq(0, IrqMap.AnsNvme, lvl))

    member _.MmioRead(devId: int, off: uint64, size: uint32) : uint64 =
        lock gate (fun () ->
            match devId with
            | DevId.Uart0     -> uart0.Read(off)
            | DevId.Aic       -> aic.Read(off)
            | DevId.Aic2Event -> aic.ReadEvent()
            | DevId.Pmgr      -> pmgr.Read(off)
            | DevId.PmgrMini  -> pmgrMini.Read(off)
            | DevId.Wdt       -> wdt.Read(off)
            | DevId.Smc       -> smc.ReadReg(off)
            | DevId.SmcSram   -> smc.ReadSram(off, size)
            | DevId.SmcMbox   -> smcMbox.Read(off, size)
            | DevId.AnsCoproc -> ansNvme.ReadCoproc(off)
            | DevId.AnsMbox   -> ansMbox.Read(off, size)
            | DevId.Sart      -> sart.Read(off)
            | DevId.AnsNvme   -> ansNvme.ReadNvme(off, size)
            | DevId.Dart      -> dart.Read(off)
            | _ -> 0UL)

    member _.MmioWrite(devId: int, off: uint64, value: uint64, size: uint32) =
        lock gate (fun () ->
            match devId with
            | DevId.Uart0     -> uart0.Write(off, value)
            | DevId.Aic       -> aic.Write(off, value)
            | DevId.Aic2Event -> ()
            | DevId.Pmgr      -> pmgr.Write(off, value)
            | DevId.PmgrMini  -> pmgrMini.Write(off, value)
            | DevId.Wdt       -> wdt.Write(off, value)
            | DevId.Smc       -> smc.WriteReg(off, value)
            | DevId.SmcSram   -> smc.WriteSram(off, value, size)
            | DevId.SmcMbox   -> smcMbox.Write(off, value, size)
            | DevId.AnsCoproc -> ansNvme.WriteCoproc(off, value)
            | DevId.AnsMbox   -> ansMbox.Write(off, value, size)
            | DevId.Sart      -> sart.Write(off, value)
            | DevId.AnsNvme   -> ansNvme.WriteNvme(off, value, size)
            | DevId.Dart      -> dart.Write(off, value)
            | _ -> ())

    member _.SysRegRead(cpu: int, regId: uint32) : uint64 =
        lock gate (fun () -> aic.SysRegRead(cpu, regId))

    member _.SysRegWrite(cpu: int, regId: uint32, value: uint64) =
        lock gate (fun () -> aic.SysRegWrite(cpu, regId, value))

    member _.UartRxPush(ch: byte) =
        lock gate (fun () -> uart0.PushRx(ch))

    member _.SetHwIrq(die: int, irq: int, level: bool) =
        lock gate (fun () -> aic.SetHwIrq(die, irq, level))

    member _.FormatStats() : string =
        lock gate (fun () ->
            let sb = System.Text.StringBuilder(256)
            let b (v: bool) = if v then "true" else "false"
            sb.Append("profile=").Append(if host.Profile = SocProfile.M2_T8112 then "m2-t8112" else "m1-t8103")
              .Append(" aic_v2=").Append(b aic.IsV2)
              .Append(" hw_irqs=").Append(aic.HwIrqsDelivered)
              .Append(" fast_ipis=").Append(aic.FastIpisSent)
              .Append(" dart_xlate=").Append(dart.Translations)
              .Append(" dart_tlb_hits=").Append(dart.TlbHits)
              .Append(" dart_tlb_inval=").Append(dart.TlbInvalidations)
              .Append(" dart_faults=").Append(dart.Faults)
              .Append(" dart_bypass=").Append(dart.BypassOps)
              .Append(" sart_adds=").Append(sart.AddEvents)
              .Append(" sart_ok=").Append(b ansNvme.SartCheckedOk)
              .Append(" rtkit_ans=").Append(b ansNvme.Rtkit.BootedEver)
              .Append(" rtkit_smc=").Append(b smc.Rtkit.BootedEver)
              .Append(" smc_init=").Append(b smc.Initialized)
              .Append(" smc_cmds=").Append(smc.CmdsHandled)
              .Append(" smc_pwroff=").Append(b smc.PoweroffRequested)
              .Append(" nvme_admin=").Append(ansNvme.AdminCmds)
              .Append(" nvme_rd=").Append(ansNvme.IoReads)
              .Append(" nvme_wr=").Append(ansNvme.IoWrites)
              .Append(" sec_rd=").Append(ansNvme.SectorsRead)
              .Append(" sec_wr=").Append(ansNvme.SectorsWritten)
              .Append(" pmgr_ps=").Append(pmgr.PsTransitions)
              .Append(" pmgr_cpus=").Append(pmgr.CpuStarts)
              .Append(" uart_tx=").Append(uart0.TxBytes)
              .ToString())
