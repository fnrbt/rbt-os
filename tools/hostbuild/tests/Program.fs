module Program
[<EntryPoint>]
let main _ =
    printfn "host build: layer tests"
    MachineTests.run ()
    MachineTests.runBoot ()
    MemTests.run ()
    OverlayTests.run ()
    PciTests.run ()
    DriverTests.run ()
    RtTests.run ()
    IgcModelTests.run ()
    IgcDriverTests.run ()
    printfn "host build: %d checks passed, %d failed" Check.passes Check.failures
    if Check.failures = 0 then printfn "host build: ALL PASSED"
    Check.failures
