/// Shared EL0 protocol for the client and console service. Each image links just its own turn function;
/// the tag is fixed at the entry point, not a selector supplied by the launch page.
///
/// Each turn checks the result of the previous system call and chooses the next one. The managed program
/// (user_managed.fs) runs the turns and makes each call through the bridge in user_task.S. All protocol
/// state lives in the task's private page.
module ArmUserTask

// Private data page: uint64 fields. Before launch the kernel writes the ones up to ForeignTicket, and
// GrantTicket and ForeignGrant. Only the client's page also gets GrantSeed.
[<Literal>]
let private Sentinel = 0<bytes>      // the owning task's tag
[<Literal>]
let private Progress = 8<bytes>
[<Literal>]
let TicketA = 16<bytes>
[<Literal>]
let TicketB = 24<bytes>
[<Literal>]
let ConsoleTicket = 32<bytes> // same value in both tasks; only the service may use it
[<Literal>]
let ForeignTicket = 40<bytes> // the other task's lane A ticket
[<Literal>]
let Challenge = 48<bytes>    // stored by user_task.S: nonzero uint32 for the client, else 0
[<Literal>]
let private State = 56<bytes>        // the call whose result the next turn checks
[<Literal>]
let private Arg0 = 64<bytes>         // Arg0 to Sender are shared with user_task.S
[<Literal>]
let private Arg1 = 72<bytes>
[<Literal>]
let private Status = 80<bytes>
[<Literal>]
let Word = 88<bytes>
[<Literal>]
let Sender = 96<bytes>
[<Literal>]
let Words = 104<bytes>       // words sent or received on the current lane
[<Literal>]
let Held = 112<bytes>        // the service's first word, kept while it works
[<Literal>]
let GrantTicket = 120<bytes> // publishes (client) or acquires (service) the shared page
[<Literal>]
let ForeignGrant = 128<bytes> // the other task's grant ticket
[<Literal>]
let GrantVa = 136<bytes>     // stored by user_task.S: where the page is mapped while held
[<Literal>]
let GrantToken = 144<bytes>  // the service's release token
[<Literal>]
let GrantHash = 152<bytes>
[<Literal>]
let GrantLength = 168<bytes> // stored by user_task.S: x3 of the last call, the length after an acquire
[<Literal>]
let GrantSeed = 224<bytes>   // client only: seed of the shared page in the low 32 bits; 0 is valid

// Launch record within this private page. On restart the kernel also supplies two retired tickets
// of the same role. They must fail at the kernel boundary, not just differ from the fresh ones.
[<Literal>]
let LaunchOffset = 0x800<bytes>
[<Literal>]
let private Generation = 104<bytes>
[<Literal>]
let private PreviousA = 112<bytes>
[<Literal>]
let private PreviousGrant = 120<bytes>
[<Literal>]
let private Denied = 128<bytes>      // bit 0: lane A, bit 1: grant

[<Literal>]
let ClientTag = 1UL
[<Literal>]
let ServiceTag = 2UL

// System calls. The managed program fails on 0 instead of a call, and checks its graph before OpExit.
[<Literal>]
let Fatal = 0UL
[<Literal>]
let OpSend = 2UL
[<Literal>]
let OpRecv = 3UL
[<Literal>]
let OpClose = 4UL
[<Literal>]
let OpExit = 5UL
[<Literal>]
let OpOutput = 6UL
[<Literal>]
let private OpPreemptions = 7UL
[<Literal>]
let OpPublish = 8UL
[<Literal>]
let OpAcquire = 9UL
[<Literal>]
let OpRelease = 10UL

// Call results.
[<Literal>]
let Ok = 0UL
[<Literal>]
let BadTicket = 0xFFFFFFFFFFFFFFF7UL  // -9
[<Literal>]
let private FirstError = 0xFFFFFFFFFFFFF001UL // -4095

// States. Exited matches no turn, so returning from exit is fatal.
[<Literal>]
let Start = 0UL
[<Literal>]
let Working = 1UL
[<Literal>]
let private Exited = 2UL
[<Literal>]
let private CheckingLane = 22UL
[<Literal>]
let private CheckingGrant = 23UL

[<Literal>]
let GrantBytes = 4096<bytes>
/// GrantBytes as passed to publish and returned by acquire.
[<Literal>]
let PublishedLength = 4096UL
[<Literal>]
let private BatchSize = 4096
[<Literal>]
let private RequiredPreemptions = 2UL
[<Literal>]
let LaneWords = 8UL
[<Literal>]
let MaxNibble = 15UL
[<Literal>]
let Mask32 = 0xFFFFFFFFUL

let load (page: KPtr) (field: int<bytes>) : uint64 =
    uint64 (kRd64 page field)

let store (page: KPtr) (field: int<bytes>) (value: uint64) : unit =
    kWr64 page field (int64 value)

/// Request call `op`; the next turn checks its result in state `next`.
let call (page: KPtr) (op: uint64) (next: uint64) (arg0: uint64) (arg1: uint64) : uint64 =
    store page State next
    store page Arg0 arg0
    store page Arg1 arg1
    op

let exit (page: KPtr) : uint64 =
    call page OpExit Exited 0UL 0UL

/// Advance the task's progress by `tag` per iteration and publish every value, so a tick during a batch
/// sees how far it got. Then ask how often the timer has preempted this task's F# code.
let work (page: KPtr) (tag: uint64) : uint64 =
    let mutable progress = load page Progress
    let mutable left = BatchSize
    while left > 0 do
        progress <- progress + tag
        store page Progress progress
        left <- left - 1
    call page OpPreemptions Working 0UL 0UL

type Turn = KPtr -> uint64 -> uint64 -> uint64

let matchesPage (page: KPtr) (tag: uint64) : bool =
    (tag = ClientTag || tag = ServiceTag) && load page Sentinel = tag

/// Only the client has a challenge: a nonzero uint32.
let private validChallenge (tag: uint64) (challenge: uint64) : bool =
    if tag = ClientTag then challenge <> 0UL && challenge <= Mask32
    else challenge = 0UL

// Endpoint and grant generations are both positive 15-bit values. Only the initial
// launch has no predecessor; every reissue must probe the immediately retired rights.
let private isRestart (generation: uint64) = generation > 1UL && generation <= 0x7FFFUL

/// Inspect the launch before modifying any state. In particular, never reset a previous session's
/// half-finished turn or reuse its grant token on behalf of the next process.
let freshPage (page: KPtr) (tag: uint64) : bool =
    let launch = kAdd page LaunchOffset
    let generation = load launch Generation
    let oldA = load launch PreviousA
    let oldGrant = load launch PreviousGrant
    let lane = load page TicketA
    let grant = load page GrantTicket
    matchesPage page tag
    && validChallenge tag (load page Challenge)
    && (tag = ClientTag || load page GrantSeed = 0UL)
    && lane <> 0UL && grant <> 0UL
    && ((generation = 1UL && oldA = 0UL && oldGrant = 0UL)
        || (isRestart generation && oldA <> 0UL && oldGrant <> 0UL && oldA <> oldGrant
            && oldA <> lane && oldGrant <> grant))
    && load launch Denied = 0UL
    && load page State = Start && load page Progress = 0UL
    && load page Arg0 = 0UL && load page Arg1 = 0UL
    && load page Status = 0UL && load page Word = 0UL && load page Sender = 0UL
    && load page Words = 0UL && load page Held = 0UL
    && load page GrantToken = 0UL && load page GrantHash = 0UL && load page GrantLength = 0UL

/// Use otherwise valid requests for this role. Only the retired ticket distinguishes a probe
/// from a live transfer; a successful call, EOF, or any other error invalidates the run.
let private startup (page: KPtr) (tag: uint64) (state: uint64) (status: uint64) (turn: Turn) : uint64 =
    let launch = kAdd page LaunchOffset
    let generation = load launch Generation
    if state = Start && generation = 1UL then turn page Start Ok
    elif not (isRestart generation) then Fatal
    elif state = Start then
        call page (if tag = ClientTag then OpSend else OpRecv) CheckingLane (load launch PreviousA) 0UL
    elif status <> BadTicket then Fatal
    elif state = CheckingLane then
        store launch Denied 1UL
        let old = load launch PreviousGrant
        if tag = ClientTag then call page OpPublish CheckingGrant old PublishedLength
        else call page OpAcquire CheckingGrant old 0UL
    elif state = CheckingGrant && load launch Denied = 1UL then
        store launch Denied 3UL
        turn page Start Ok
    else Fatal

/// Run one turn. Returns the system call to make, with its arguments in Arg0 and Arg1, or 0 for a bad
/// tag, another task's page, a bad challenge or an unexpected result. For a bad tag or page, nothing
/// was written.
let userTask (tag: uint64) (data: uint64) (turn: Turn) : uint64 =
    let page = kptrOf (int64 data)
    if not (matchesPage page tag) || not (validChallenge tag (load page Challenge)) then Fatal
    else
        let state = load page State
        let status = load page Status
        if state = Start || state = CheckingLane || state = CheckingGrant then startup page tag state status turn
        elif state = Working && status >= FirstError then Fatal
        elif state = Working && status < RequiredPreemptions then work page tag
        else turn page state status
