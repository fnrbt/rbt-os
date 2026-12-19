[<AutoOpen>]
module VmWords

// A session is a pair of directed grants, not a manager ID. Requests use
// the low byte for the op and the remaining 23 bits for a connection-local
// selector. One request outstanding per client; timeout poisons the session
// so a late completion can never be consumed by a subsequent call.
[<Measure>] type vmop
let vmEnumerate = 1<vmop>
let vmCreateSlot = 2<vmop>
let vmStartSlot = 3<vmop>
let vmQuery = 4<vmop>
let vmPause = 5<vmop>
let vmResume = 6<vmop>
let vmReset = 7<vmop>
let vmShutdown = 8<vmop>
let vmDestroy = 9<vmop>
let vmProgress = 10<vmop>
let vmLeave = 11<vmop>
let vmUsage = 12<vmop>
let vmCpuUsage = 13<vmop>
let vmNetworkReady = 14<vmop>
let vmAppReady = 15<vmop> // supervisor only: current agent boot completed its proof
let vmAppStart = 16<vmop>
let vmAppStatus = 17<vmop>
let vmAppStop = 18<vmop>

// Application status uses low bits for state and reaping, higher bits
// for bounded progress. These are not VM lifecycle states.
let vmAppStateMask = 3
let vmAppRunning = 1
let vmAppExited = 2
let vmAppReaped = 4

let vmVacant = 0
let vmCreated = 1
let vmRunning = 2
let vmSuspended = 3
let vmStopping = 4
let vmStopped = 5
let vmDenied = 0x70000001
let vmBadState = 0x70000002
let vmFailed = 0x70000003
let vmNoCapacity = 0x70000004
// Terminal notification is unsolicited and cannot alias an ordinary count.
let vmExited = 0x70000005
let vmRetiredFailed = 0x70000006 // failed run, all worker and RAM grants retired
