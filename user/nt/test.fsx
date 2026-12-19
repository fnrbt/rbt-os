#load "../../os/units.fs"
#load "status.fs"
#load "objects.fs"
#load "record.fs"
#load "service.fs"
#load "objects_test.fs"
#load "record_test.fs"
#load "service_test.fs"
#load "environment.fs"
#load "environment_test.fs"
#load "dispatcher.fs"
#load "dispatch_port.fs"
#load "dispatcher_test.fs"

let check name result =
    if result <> 0 then failwithf "%s failed case %d" name result
    printfn "%s PASS" name

check "objects" (NtObjectsTest.check ())
check "record" (NtRecordTest.check ())
check "service" (NtServiceTest.check ())
check "environment" (NtEnvironmentTest.check ())
check "dispatcher" (NtDispatcherTest.check ())
check "dispatcher port" (NtDispatchPort.Tests.check ())
