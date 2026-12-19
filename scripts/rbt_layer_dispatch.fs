module RbtLayerDispatch

open RbtLayerTest

let check () =
    testInt "environment" (NtEnvironmentTest.check ())
    testInt "dispatcher" (NtDispatcherTest.check ())
    testInt "private" (NtPrivateTest.check ())

let main () = runLayerTest check
