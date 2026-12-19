// harness/acpi/os_test.sh ACPI_POWEROFF_TEST=1: two quiesce clients and a
// console-like proc that powers off through the ACPI service.
let _ = Rt.spawnProc "acpi-test-ok" 0 (heapSize 0L<bytes>) 0L<bytes> (fun () ->
    let r = ringCreate 4
    acpiQuiesceRegister r 1000 10 "test-ok" |> ignore
    let m = syncUntil (Recv r) deadlineNever
    putS "[acpi-test] test-ok got quiesce target="
    putd (msgReadI32 m 16)
    nl ()
    acpiQuiesceAck m)
let _ = Rt.spawnProc "acpi-test-stuck" 0 (heapSize 0L<bytes>) 0L<bytes> (fun () ->
    let r = ringCreate 4
    acpiQuiesceRegister r 300 40 "test-stuck" |> ignore
    let m = syncUntil (Recv r) deadlineNever
    putS "[acpi-test] test-stuck got quiesce, never acks"
    nl ()
    msgRelease m)
let _ = Rt.spawnProc "acpi-test-poweroff" 0 (heapSize 0L<bytes>) 0L<bytes> (fun () ->
    while acpiSvcUp = 0 do yield_ ()
    syncUntil Never (deadlineInMs 500L<ms>) |> ignore
    putS "[acpi-test] poweroff via service"
    nl ()
    acpiSvcPoweroff ())
