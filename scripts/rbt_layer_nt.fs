module RbtLayerNt

open RbtLayerTest

let check () =
    testInt "objects" (NtObjectsTest.check ())
    testInt "record" (NtRecordTest.check ())
    testInt "service" (NtServiceTest.check ())

let main () = runLayerTest check
