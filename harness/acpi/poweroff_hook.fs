// harness/acpi/os_test.sh ACPI_POWEROFF_TEST=1: two quiesce clients and a
// console-like proc that powers off through the ACPI service.
let _ = spawn (fun () ->
    let r = ringCreate 4
    acpiQuiesceRegister r 1000 10 "test-ok" |> ignore
    let m = sync (Recv r) 0
    putS "[acpi-test] test-ok got quiesce target="
    putd (ptrRead32 (msgPayload m + 16))
    nl ()
    acpiQuiesceAck m)
let _ = spawn (fun () ->
    let r = ringCreate 4
    acpiQuiesceRegister r 300 40 "test-stuck" |> ignore
    let m = sync (Recv r) 0
    putS "[acpi-test] test-stuck got quiesce, never acks"
    nl ())
let _ = spawn (fun () ->
    while acpiSvcUp = 0 do yield_ ()
    sync Never (500000 * (if tscPerUs > 0 then tscPerUs else 3000)) |> ignore
    putS "[acpi-test] poweroff via service"
    nl ()
    acpiSvcPoweroff ())
