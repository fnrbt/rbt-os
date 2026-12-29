// dotnet fsi scripts/test_machines_core.fsx
#load "../user/machines/MachineProtocol.fs" "../user/machines/MachineServer.fs"
#load "test_machines_core.fs"

let area code =
    match code / 100 with
    | 1 -> "wire codec"
    | 2 -> "delegation and lane isolation"
    | 3 -> "handle lifetime"
    | 4 -> "provider changed under a held handle"
    | 5 -> "field validation"
    | 6 -> "pins"
    | 7 -> "revocation and closing"
    | 8 -> "actor framing"
    | _ -> "unknown area"

let code = MachineCoreTest.main 0
if code <> 0 then
    failwithf "machine core: check %d failed (%s); find that number in scripts/test_machines_core.fs" code (area code)
printfn "PASS: machine codec, isolation, handles, changes, fields, pins, revocation, framing"
