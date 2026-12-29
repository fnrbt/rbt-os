/// fakenic's I226 model on the host bus, driven through the layer (hw/dev/time): the harness a ported
/// drivers/network/igc.fs will run in.
module IgcModelTests
open HostLayer
open Check

let run () =
    group "fakenic I226 on the host bus: config, BAR, reset, MAC, MSI-X" (fun () ->
        let opts = { FakeNic.NicOptions.defaults with Mac = Some [| 0x02uy; 0x11uy; 0x22uy; 0x33uy; 0x44uy; 0x55uy |]; AutoReadNs = 10_000L }
        HostPci.attach 0 7 0 1 (PciTests.InvertDevice()) |> ignore
        let model, _ = HostDevices.Igc.attach 0 8 0 opts
        pciRescan ()
        let i = pciFindId 0x8086 0x125C 0
        check "found by vendor/device" (i >= 0) ""
        let b = pciEntBdf i
        eq "found by class (Ethernet)" i (pciFindClass 0x02 0x00 -1 0)
        eq "class search starts at table index" i (pciFindClass 0x02 0x00 -1 1)
        eq "ID search starts at table index" i (pciFindId 0x8086 -1 1)
        eq "class search past device" -1 (pciFindClass 0x02 0x00 -1 (i + 1))
        let bar = pciBarOf b 0
        check "BAR0: 64-bit memory, 1 MiB" (barIsMem bar && barIs64 bar && barBytes bar = 0x100000L<bytes>) ""
        check "MSI cap (host-built at 0x50)" (pciCapFind b 0x05 = 0x50<regoff>) ""
        check "MSI-X cap (host-built at 0x70)" (pciCapFind b 0x11 = 0x70<regoff>) ""
        check "the model's PM cap is chained after them" (pciCapFind b 0x01 = 0x40<regoff>) ""
        check "and its PCIe cap" (pciCapFind b 0x10 = 0xA0<regoff>) ""
        eq "5 MSI-X vectors" 5 (msixCount b)
        pciEnable b true false true
        let regs = barMap bar
        // device reset, then wait for the NVM auto-read (EECD.AUTO_RD) like the driver does
        regWr32 regs 0x00000<regoff> (regRd32 regs 0x00000<regoff> ||| 0x04000000)
        let r = regWait32 regs 0x00010<regoff> 0x200 0x200 (deadlineInMs 10L<ms>)
        check "EECD.AUTO_RD after reset (virtual time)" (waitMatched r) ""
        eq "RAL0 = MAC low (from NVM)" 0x33221102 (regRd32 regs 0x05400<regoff>)
        eq "RAH0 = MAC high + AV" 0x80005544 (regRd32 regs 0x05404<regoff>)
        // MSI-X: 'other' cause (ICS.LSC) -> IVAR_MISC entry 4 -> vector
        let hits = ResizeArray<int>()
        let v = vectorAlloc ()
        HostIrq.setHandler (int v) (fun () -> hits.Add 1; lapicEoi ())
        check "msixOn" (msixOn b) ""
        msixSetVector b 4 v 0
        regWr32 regs 0x01514<regoff> 0x80000010        // GPIE: MSI-X mode, PBA support
        regWr32 regs 0x01740<regoff> (((4 ||| 0x80) <<< 8))   // IVAR_MISC: other -> entry 4, valid
        regWr32 regs 0x01524<regoff> (1 <<< 4)          // EIMS: entry 4
        regWr32 regs 0x01508<regoff> 0x4                // IMS: LSC
        regWr32 regs 0x01504<regoff> 0x4                // ICS: raise LSC
        VirtualClock.advance 100_000L
        eq "one MSI-X interrupt on the programmed vector" 1 hits.Count
        check "the model saw no programming real hardware would reject" model.Device.Passed (sprintf "lint %d" model.Device.LintCount))
