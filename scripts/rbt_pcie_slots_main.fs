module RbtPcieSlotsMain

// Focused EFI entry: boot the production PCI inventory, scheduler and slot
// owners with the same platform grant as the full native boot.
let main () =
    uartInit ()
    picDisable ()
    let ecam = acpiInit ()
    pageInit ()
    rtScratchInit ()
    pciEnumInit ()
    pciTablePrint ()
    nativeExceptionsInit ()
    let apicMsr = hwReadMsr 0x1B
    if apicMsr &&& 0x400L <> 0L then hwWriteMsr 0x1B (apicMsr &&& ~~~0xC00L)
    hwWriteMsr 0x1B (int64 lapicMmio ||| (apicMsr &&& 0x100L) ||| 0x800L)
    let spurious = stubInstall "spurious" [| 0x48uy; 0xCFuy |] []
    idtSetEntry 255<vector> spurious
    ioapicInit ()
    procInit (int (procPitTicks () / 10000L<tsc>))
    rtConsoleInit ()
    hwEnableInterrupts ()
    pageGuardShootdownInit 0xF1<vector>
    PciSlots.boot ecam (fwcfgFind "opt/fsc/pcie_native")
    procSchedule 0
    0L
