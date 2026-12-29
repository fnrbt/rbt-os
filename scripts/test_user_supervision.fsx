// dotnet fsi --define:HOST_TEST scripts/test_user_supervision.fsx
// Delegated supervision and broker mailboxes in os/user_process.fs: ticket authenticity,
// withdrawal, budgets and teardown. Page ownership is in test_user_supervision_mmu.fsx.
#load "../os/user_process.fs"

open UserProcess

let mutable passed = 0
let mutable failed = 0

let check name cond =
    if cond then passed <- passed + 1
    else
        failed <- failed + 1
        printfn "FAIL: %s" name

let equal name expected actual =
    if expected <> actual then printfn "  %s: expected %A, got %A" name expected actual
    check name (expected = actual)

let expectOk name res =
    match res with
    | Ok v ->
        passed <- passed + 1
        v
    | Error e -> failwithf "FAIL: %s (unexpected Error %A)" name e

let expectErr name expected res =
    match res with
    | Error e -> equal name expected e
    | Ok _ -> check (name + ": expected an error, got Ok") false

let need name (value: 'a option) =
    match value with
    | Some v -> v
    | None -> failwithf "FAIL: %s (got None)" name

let targetA, targetB, targetC = 0x1000L, 0x2000L, 0x3000L

/// An owner and the holder of its lease.
let pair children threads =
    let owner = need "owner" (createSupervisionOwner children threads)
    owner, openDelegatedSupervisor (need "lease" (leaseSupervision owner))

let delegated name owner target threads =
    let serial = delegateChild owner target threads
    check (name + " delegated") (serial <> 0L)
    serial

let trapped name thread nonce syscall =
    equal (name + " traps") nonce (trapDelegatedThread thread nonce syscall)

/// Nothing may be done with this ticket on this thread, and trying changes nothing.
let refused name thread ticket =
    check (name + ": not open") (not (delegatedTrapOpen thread ticket))
    check (name + ": no service") (not (takeDelegatedService thread ticket))
    check (name + ": no reply") (not (replyDelegatedTrap thread ticket 7L))
    check (name + ": no retry") (not (retryDelegatedFault thread ticket))
    check (name + ": no reload") (not (reloadDelegatedThread thread ticket))

// ---- authority to supervise --------------------------------------------------

let testDelegationAuthority () =
    check "no children" (Option.isNone (createSupervisionOwner 0 1))
    check "no threads" (Option.isNone (createSupervisionOwner 1 0))
    check "too many children" (Option.isNone (createSupervisionOwner 127 1))
    check "unbounded threads" (Option.isNone (createSupervisionOwner 126 System.Int32.MaxValue))

    let owner = need "owner" (createSupervisionOwner 2 4)
    let lease = need "first lease" (leaseSupervision owner)
    check "a lease is issued once" (Option.isNone (leaseSupervision owner))
    let holder = openDelegatedSupervisor lease
    expectErr "undelegated target" Denied (spawnDelegatedChild holder targetA)
    expectErr "null target" Denied (spawnDelegatedChild holder 0L)
    equal "null target cannot be delegated" 0L (delegateChild owner 0L 1)

    let serial = delegated "A" owner targetA 1
    equal "one delegation per target" 0L (delegateChild owner targetA 1)
    let other, otherHolder = pair 2 4
    expectErr "another owner's holder" Denied (spawnDelegatedChild otherHolder targetA)
    check "another owner cannot withdraw" (not (withdrawChild other serial))

    let child = expectOk "claim" (spawnDelegatedChild holder targetA)
    equal "serial names the delegation" serial (delegatedChildSerial child)
    expectErr "second claim" AlreadyExists (spawnDelegatedChild holder targetA)
    closeDelegatedSupervisor holder
    closeDelegatedSupervisor otherHolder
    check "closing the holder ends its child" (not (delegatedChildLive child))
    expectErr "a closed holder has no authority" Denied (spawnDelegatedChild holder targetA)
    revokeDelegatedChild child
    releaseSupervisionOwner owner
    releaseSupervisionOwner other

// ---- tickets: authentic, single-use, bound to one thread ---------------------

let testTickets () =
    let owner, holder = pair 2 4
    delegated "A" owner targetA 2 |> ignore
    delegated "B" owner targetB 2 |> ignore
    let a = expectOk "child A" (spawnDelegatedChild holder targetA)
    let b = expectOk "child B" (spawnDelegatedChild holder targetB)
    let a1 = expectOk "A1" (spawnDelegatedThread a)
    let a2 = expectOk "A2" (spawnDelegatedThread a)
    let b1 = expectOk "B1" (spawnDelegatedThread b)

    refused "nothing trapped" a1 0L
    equal "zero nonce" 0L (trapDelegatedThread a1 0L true)
    trapped "A1" a1 10L true
    trapped "A2" a2 11L true
    trapped "B1" b1 12L true
    check "a stopped thread cannot run" (not (delegatedThreadRunnable a1))
    equal "a stopped thread cannot trap" 0L (trapDelegatedThread a1 13L true)

    refused "guessed ticket" a1 99L
    refused "sibling thread's ticket" a1 11L
    refused "sibling child's ticket" a1 12L
    refused "own ticket on another child" b1 10L
    check "forgery leaves every trap open"
        (delegatedTrapOpen a1 10L && delegatedTrapOpen a2 11L && delegatedTrapOpen b1 12L)

    // One service, then one reply.
    check "service" (takeDelegatedService a1 10L)
    check "second service" (not (takeDelegatedService a1 10L))
    check "service leaves the trap open" (delegatedTrapOpen a1 10L && not (delegatedThreadRunnable a1))
    check "a syscall is not a fault" (not (retryDelegatedFault a1 10L) && delegatedTrapOpen a1 10L)
    check "reply" (replyDelegatedTrap a1 10L 5L)
    check "reply resumes only its own thread"
        (delegatedThreadRunnable a1 && not (delegatedThreadRunnable a2) && not (delegatedThreadRunnable b1))
    refused "consumed ticket" a1 10L

    // A new stop does not revive an old ticket, even an unused service.
    equal "a nonce is never reissued" 0L (trapDelegatedThread a1 10L true)
    equal "nor one below a sibling's" 0L (trapDelegatedThread a1 11L true)
    trapped "A1 again" a1 20L true
    refused "stale ticket" a1 10L
    check "reply without service" (replyDelegatedTrap a1 20L 0L)
    trapped "A1 third" a1 21L true
    check "unused service expired" (not (takeDelegatedService a1 20L))
    check "service is per stop" (takeDelegatedService a1 21L)
    check "reload" (reloadDelegatedThread a1 21L)
    refused "reloaded ticket" a1 21L

    trapped "A1 fault" a1 22L false
    check "a fault has no service" (not (takeDelegatedService a1 22L))
    check "a fault has no result" (not (replyDelegatedTrap a1 22L 1L) && delegatedTrapOpen a1 22L)
    check "retry" (retryDelegatedFault a1 22L)
    refused "retried ticket" a1 22L

    // An interruption is neither: only a reload resumes it.
    equal "an interrupt never reissues a nonce" 0L (trapDelegatedInterrupt a1 22L)
    equal "A1 interrupted" 23L (trapDelegatedInterrupt a1 23L)
    check "an interrupted thread cannot run" (not (delegatedThreadRunnable a1))
    equal "nor be interrupted again" 0L (trapDelegatedInterrupt a1 24L)
    equal "nor trap" 0L (trapDelegatedThread a1 24L true)
    refused "stale ticket on an interrupt" a1 22L
    refused "sibling's ticket on an interrupt" a1 11L
    check "an interrupt has no service" (not (takeDelegatedService a1 23L))
    check "an interrupt has no result" (not (replyDelegatedTrap a1 23L 1L))
    check "an interrupt is not a fault" (not (retryDelegatedFault a1 23L))
    check "denials leave the interrupt open" (delegatedTrapOpen a1 23L && not (delegatedThreadRunnable a1))
    check "reload after interrupt" (reloadDelegatedThread a1 23L && delegatedThreadRunnable a1)
    refused "reloaded interrupt ticket" a1 23L
    equal "a stopped sibling cannot be interrupted" 0L (trapDelegatedInterrupt a2 24L)

    check "siblings untouched" (delegatedTrapOpen a2 11L && delegatedTrapOpen b1 12L)
    retireDelegatedThread a2
    refused "retired thread's ticket" a2 11L
    let a3 = expectOk "replacement thread" (spawnDelegatedThread a)
    refused "replacement inherits no ticket" a3 11L
    check "replacement is runnable" (delegatedThreadRunnable a3)
    closeDelegatedSupervisor holder
    releaseSupervisionOwner owner

// ---- two interrupted siblings, reloaded together or not at all ---------------

let testPairReload () =
    let owner, holder = pair 2 5
    let serial = delegated "A" owner targetA 3
    delegated "B" owner targetB 2 |> ignore
    let a = expectOk "child A" (spawnDelegatedChild holder targetA)
    let b = expectOk "child B" (spawnDelegatedChild holder targetB)
    let a1 = expectOk "A1" (spawnDelegatedThread a)
    let a2 = expectOk "A2" (spawnDelegatedThread a)
    let a3 = expectOk "A3" (spawnDelegatedThread a)
    let b1 = expectOk "B1" (spawnDelegatedThread b)
    let b2 = expectOk "B2" (spawnDelegatedThread b)
    let interrupted name thread nonce =
        equal (name + " interrupted") nonce (trapDelegatedInterrupt thread nonce)
    /// The reload failed, and all of these stops are still outstanding.
    let denied name stops reloaded =
        check (name + ": denied") (not reloaded)
        check (name + ": every stop is still open")
            (List.forall (fun (thread, ticket) ->
                delegatedTrapOpen thread ticket && not (delegatedThreadRunnable thread)) stops)

    check "running siblings" (delegatedPairRunnable a a1 a2 && delegatedPairRunnable a a2 a1)
    check "one thread is not a pair" (not (delegatedPairRunnable a a1 a1))
    check "another child's pair" (not (delegatedPairRunnable b a1 a2))
    check "a foreign thread" (not (delegatedPairRunnable a a1 b1) && not (delegatedPairRunnable a b1 a1))
    denied "nothing stopped" [] (reloadDelegatedPair a a1 0L a2 0L)
    check "running siblings are undisturbed" (delegatedPairRunnable a a1 a2)

    interrupted "A1" a1 1L
    check "one stopped" (not (delegatedPairRunnable a a1 a2) && not (delegatedPairRunnable a a2 a1))
    denied "one still running" [ a1, 1L ] (reloadDelegatedPair a a1 1L a2 2L)
    interrupted "A2" a2 2L
    // Tickets are per child, so B's can have the same numbers.
    interrupted "B1" b1 1L
    interrupted "B2" b2 2L
    let stops = [ a1, 1L; a2, 2L; b1, 1L; b2, 2L ]
    denied "same thread twice" stops (reloadDelegatedPair a a1 1L a1 1L)
    denied "same thread, both tickets" stops (reloadDelegatedPair a a1 1L a1 2L)
    denied "wrong child" stops (reloadDelegatedPair b a1 1L a2 2L)
    denied "foreign second" stops (reloadDelegatedPair a a1 1L b2 2L)
    denied "foreign first" stops (reloadDelegatedPair a b1 1L a2 2L)
    denied "foreign pair" stops (reloadDelegatedPair a b1 1L b2 2L)
    denied "wrong second ticket" stops (reloadDelegatedPair a a1 1L a2 99L)
    denied "wrong first ticket" stops (reloadDelegatedPair a a1 99L a2 2L)
    denied "swapped tickets" stops (reloadDelegatedPair a a1 2L a2 1L)

    // A ticket from a rejected pair still works, once.
    check "single reload" (reloadDelegatedThread a1 1L && delegatedThreadRunnable a1)
    interrupted "A1 again" a1 3L
    let stops = [ a1, 3L; a2, 2L; b1, 1L; b2, 2L ]
    denied "stale first ticket" stops (reloadDelegatedPair a a1 1L a2 2L)
    denied "stale second ticket" stops (reloadDelegatedPair a a2 2L a1 1L)

    // Only interruptions are taken.
    trapped "A3 syscall" a3 4L true
    denied "syscall second" ((a3, 4L) :: stops) (reloadDelegatedPair a a1 3L a3 4L)
    denied "syscall first" ((a3, 4L) :: stops) (reloadDelegatedPair a a3 4L a1 3L)
    check "the syscall is still served and answered"
        (takeDelegatedService a3 4L && replyDelegatedTrap a3 4L 0L)
    trapped "A3 fault" a3 5L false
    denied "fault second" ((a3, 5L) :: stops) (reloadDelegatedPair a a1 3L a3 5L)
    denied "fault first" ((a3, 5L) :: stops) (reloadDelegatedPair a a3 5L a1 3L)
    check "the fault is still retried" (retryDelegatedFault a3 5L)

    interrupted "A3" a3 6L
    check "reload both" (reloadDelegatedPair a a1 3L a2 2L)
    check "both may run" (delegatedPairRunnable a a1 a2)
    let others = [ a3, 6L; b1, 1L; b2, 2L ]
    denied "replay" others (reloadDelegatedPair a a1 3L a2 2L)
    refused "first ticket consumed" a1 3L
    refused "second ticket consumed" a2 2L
    check "replay does not stop them" (delegatedPairRunnable a a1 a2)

    interrupted "A1 third" a1 7L
    interrupted "A2 again" a2 8L
    let stops = [ a1, 7L; a2, 8L ]
    denied "replay on new stops" (stops @ others) (reloadDelegatedPair a a1 3L a2 2L)
    retireDelegatedThread a3
    denied "retired sibling" stops (reloadDelegatedPair a a1 7L a3 6L)

    // Withdrawal while both are stopped.
    check "withdraw" (withdrawChild owner serial)
    let gone name =
        check (name + ": no reload") (not (reloadDelegatedPair a a1 7L a2 8L))
        check (name + ": not runnable") (not (delegatedPairRunnable a a1 a2))
    gone "withdrawn"
    let second = delegated "A again" owner targetA 3
    gone "re-delegated"
    revokeDelegatedChild a
    let fresh = expectOk "fresh claim" (spawnDelegatedChild holder targetA)
    let f1 = expectOk "F1" (spawnDelegatedThread fresh)
    let f2 = expectOk "F2" (spawnDelegatedThread fresh)
    interrupted "F1" f1 7L
    interrupted "F2" f2 8L
    let stops = [ f1, 7L; f2, 8L ]
    gone "claimed again"
    denied "old threads, new child" stops (reloadDelegatedPair fresh a1 7L a2 8L)
    denied "old child, new threads" stops (reloadDelegatedPair a f1 7L f2 8L)

    // Withdrawal after the reload, but before either runs.
    check "reload the fresh pair" (reloadDelegatedPair fresh f1 7L f2 8L && delegatedPairRunnable fresh f1 f2)
    check "withdraw again" (withdrawChild owner second)
    check "a reloaded pair is stopped" (not (delegatedPairRunnable fresh f1 f2))
    delegated "A third" owner targetA 3 |> ignore
    check "and not revived" (not (delegatedPairRunnable fresh f1 f2))

    // Revoking one child, whose target stays delegated.
    check "B was never touched" (delegatedTrapOpen b1 1L && delegatedTrapOpen b2 2L)
    revokeDelegatedChild b
    check "revoked pair" (not (reloadDelegatedPair b b1 1L b2 2L) && not (delegatedPairRunnable b b1 b2))
    let reclaimed = expectOk "reclaim B" (spawnDelegatedChild holder targetB)
    check "reclaiming does not revive it"
        (not (reloadDelegatedPair b b1 1L b2 2L) && not (reloadDelegatedPair reclaimed b1 1L b2 2L) &&
         not (delegatedPairRunnable b b1 b2) && not (delegatedPairRunnable reclaimed b1 b2))

    // Revoking the owner, with a live pair.
    let r1 = expectOk "R1" (spawnDelegatedThread reclaimed)
    let r2 = expectOk "R2" (spawnDelegatedThread reclaimed)
    interrupted "R1" r1 1L
    interrupted "R2" r2 2L
    revokeSupervision owner
    check "owner revoked" (not (reloadDelegatedPair reclaimed r1 1L r2 2L) && not (delegatedPairRunnable reclaimed r1 r2))
    closeDelegatedSupervisor holder
    releaseSupervisionOwner owner

// ---- withdrawal while stopped ------------------------------------------------

let testWithdrawalWhileStopped () =
    let owner, holder = pair 2 4
    let first = delegated "A" owner targetA 2
    delegated "B" owner targetB 2 |> ignore
    let a = expectOk "child A" (spawnDelegatedChild holder targetA)
    let b = expectOk "child B" (spawnDelegatedChild holder targetB)
    let a1 = expectOk "A1" (spawnDelegatedThread a)
    let a2 = expectOk "A2" (spawnDelegatedThread a)
    let b1 = expectOk "B1" (spawnDelegatedThread b)
    trapped "A1" a1 1L true
    trapped "B1" b1 2L true

    check "withdraw" (withdrawChild owner first)
    check "withdraw once" (not (withdrawChild owner first))
    refused "withdrawn" a1 1L
    check "no thread of it runs" (not (delegatedThreadRunnable a1) && not (delegatedThreadRunnable a2))
    equal "a running thread's next stop has no ticket" 0L (trapDelegatedThread a2 3L true)
    equal "nor does its interruption" 0L (trapDelegatedInterrupt a2 3L)
    expectErr "no new threads" Revoked (spawnDelegatedThread a)
    check "withdrawn child is not live" (not (delegatedChildLive a))
    check "sibling still answerable" (delegatedChildLive b && replyDelegatedTrap b1 2L 0L)

    // The same target in the same slot is a different delegation.
    let second = delegated "A again" owner targetA 2
    check "serials are not reused" (second <> first)
    refused "re-delegation does not revive a ticket" a1 1L
    check "nor the old child" (not (delegatedChildLive a))
    expectErr "the old child holds its budget until torn down" BudgetExceeded (spawnDelegatedChild holder targetA)
    revokeDelegatedChild a
    let fresh = expectOk "fresh claim" (spawnDelegatedChild holder targetA)
    equal "fresh serial" second (delegatedChildSerial fresh)
    revokeDelegatedChild a
    expectErr "stale teardown cannot release the new claim" AlreadyExists (spawnDelegatedChild holder targetA)
    let f1 = expectOk "fresh thread" (spawnDelegatedThread fresh)
    trapped "fresh thread" f1 5L true
    refused "old thread, new ticket" a1 5L
    check "fresh reply" (replyDelegatedTrap f1 5L 0L)

    // Revoking the owner stops everything at once.
    trapped "B1 again" b1 6L true
    trapped "fresh again" f1 7L true
    check "service before revocation" (takeDelegatedService b1 6L)
    revokeSupervision owner
    refused "B after revocation" b1 6L
    refused "A after revocation" f1 7L
    equal "no delegation after revocation" 0L (delegateChild owner targetC 1)
    closeDelegatedSupervisor holder
    releaseSupervisionOwner owner

// ---- budgets -----------------------------------------------------------------

let testBudgets () =
    let owner, holder = pair 2 3
    equal "holder limits" (struct (0, 2 * 2 + 3)) (delegatedSupervisorPages holder)
    equal "thread budget over the owner's" 0L (delegateChild owner targetA 4)
    equal "empty thread budget" 0L (delegateChild owner targetA 0)
    let serialA = delegated "A" owner targetA 2
    equal "threads left over" 0L (delegateChild owner targetB 2)
    delegated "B" owner targetB 1 |> ignore
    equal "no slot left" 0L (delegateChild owner targetC 1)

    let a = expectOk "child A" (spawnDelegatedChild holder targetA)
    equal "a root costs two pages" (struct (2, 4)) (delegatedChildPages a)
    equal "A reserves its ceiling" (struct (4, 7)) (delegatedSupervisorPages holder)
    let b = expectOk "child B" (spawnDelegatedChild holder targetB)
    equal "both fit exactly" (struct (7, 7)) (delegatedSupervisorPages holder)

    let a1 = expectOk "A1" (spawnDelegatedThread a)
    let a2 = expectOk "A2" (spawnDelegatedThread a)
    equal "a thread costs one page" (struct (4, 4)) (delegatedChildPages a)
    expectErr "A thread budget" BudgetExceeded (spawnDelegatedThread a)
    equal "denial charges nothing" (struct (4, 4)) (delegatedChildPages a)
    let b1 = expectOk "a full sibling does not block B" (spawnDelegatedThread b)
    expectErr "B thread budget" BudgetExceeded (spawnDelegatedThread b)

    retireDelegatedThread a1
    equal "retirement refunds" (struct (3, 4)) (delegatedChildPages a)
    retireDelegatedThread a1
    equal "once" (struct (3, 4)) (delegatedChildPages a)
    let a3 = expectOk "the slot is reusable" (spawnDelegatedThread a)
    retireDelegatedThread a1
    equal "a stale retirement refunds nothing" (struct (4, 4)) (delegatedChildPages a)
    check "nor ends a sibling" (delegatedThreadRunnable a2 && delegatedThreadRunnable a3)

    // The owner may delegate again at once, but the holder still pays for A.
    check "withdraw A" (withdrawChild owner serialA)
    delegated "C" owner targetC 2 |> ignore
    expectErr "C waits for A's teardown" BudgetExceeded (spawnDelegatedChild holder targetC)
    equal "denied child reserves nothing" (struct (7, 7)) (delegatedSupervisorPages holder)
    revokeDelegatedChild a
    equal "teardown releases A" (struct (3, 7)) (delegatedSupervisorPages holder)
    revokeDelegatedChild a
    retireDelegatedThread a2
    equal "late teardown refunds nothing" (struct (3, 7)) (delegatedSupervisorPages holder)
    equal "nor goes negative" (struct (0, 4)) (delegatedChildPages a)
    let c = expectOk "child C" (spawnDelegatedChild holder targetC)
    equal "C took A's place" (struct (7, 7)) (delegatedSupervisorPages holder)
    check "B kept its thread" (delegatedThreadRunnable b1 && delegatedChildLive c)
    closeDelegatedSupervisor holder
    equal "close releases all" (struct (0, 7)) (delegatedSupervisorPages holder)
    releaseSupervisionOwner owner

// ---- teardown of one child ---------------------------------------------------

let testOneChildTeardown () =
    let owner, holder = pair 2 4
    let serial = delegated "A" owner targetA 2
    delegated "B" owner targetB 2 |> ignore
    let a = expectOk "child A" (spawnDelegatedChild holder targetA)
    let b = expectOk "child B" (spawnDelegatedChild holder targetB)
    let a1 = expectOk "A1" (spawnDelegatedThread a)
    let b1 = expectOk "B1" (spawnDelegatedThread b)
    let b2 = expectOk "B2" (spawnDelegatedThread b)
    trapped "A1" a1 1L true
    trapped "B1" b1 2L true
    let before = delegatedChildPages b

    revokeDelegatedChild a
    refused "torn-down child's ticket" a1 1L
    check "torn down" (not (delegatedChildLive a) && not (delegatedThreadRunnable a1))
    expectErr "no thread in a torn-down child" Revoked (spawnDelegatedThread a)
    equal "B keeps its pages" before (delegatedChildPages b)
    check "B keeps running" (delegatedChildLive b && delegatedThreadRunnable b2)
    check "B's trap survives" (takeDelegatedService b1 2L && replyDelegatedTrap b1 2L 0L)
    trapped "B1 again" b1 3L false

    // Teardown alone does not withdraw the target: it may be claimed again.
    let again = expectOk "reclaim A" (spawnDelegatedChild holder targetA)
    equal "same delegation" serial (delegatedChildSerial again)
    let fresh = expectOk "fresh A thread" (spawnDelegatedThread again)
    refused "old ticket in the new child" fresh 1L
    refused "old thread stays dead" a1 1L
    check "B unaffected" (retryDelegatedFault b1 3L)
    closeDelegatedSupervisor holder
    releaseSupervisionOwner owner

// ---- asynchronous supervision decisions ---------------------------------------
//
// os/usermode.fs makes every one of these decisions with the same functions. What follows
// also drives them as a worker and a holder that share words, one step at a time.

let step want job stopped polling =
    match asyncWorkerStep want job stopped polling with
    | AsyncStep.Execute -> "execute"
    | AsyncStep.Poll -> "poll"
    | AsyncStep.Park -> "park"
    | AsyncStep.Quit -> "quit"

let collected runnable job stopped quiescent =
    match asyncCollect runnable job stopped quiescent with
    | AsyncCollect.Pending -> "pending"
    | AsyncCollect.Stopped -> "stopped"
    | AsyncCollect.Revoked -> "revoked"

let testAsyncDecisions () =
    equal "park bound" 500L asyncParkUs
    equal "pending is EAGAIN" -11L asyncPending

    equal "new worker" "park" (step asyncHold 0L 0L false)
    equal "no job to run" "park" (step asyncRun 0L 0L false)
    equal "submitted" "execute" (step asyncRun 1L 0L false)
    equal "waiting for a reply" "poll" (step asyncRun 1L 0L true)
    equal "stopped" "park" (step asyncRun 1L 1L false)
    equal "stopped while polling" "park" (step asyncRun 1L 1L true)
    equal "next job after an old stop" "execute" (step asyncRun 2L 1L false)
    for polling in [ false; true ] do
        for job in 0L .. 2L do
            for stopped in 0L .. 2L do
                equal "held" "park" (step asyncHold job stopped polling)
                equal "suspended" "park" (step asyncSuspend job stopped polling)
                equal "quitting" "quit" (step asyncQuit job stopped polling)

    // Only the current, wanted, unstopped job may be touched.
    for want in [ asyncHold; asyncRun; asyncQuit; asyncSuspend ] do
        for current in 0L .. 2L do
            for stopped in 0L .. 2L do
                for job in 0L .. 2L do
                    equal "may touch" (want = asyncRun && job > 0L && job = current && job <> stopped)
                        (asyncMayTouch want current stopped job)

    equal "nothing yet" asyncPending (asyncPollResult 0 false)
    equal "timeout" 0L (asyncPollResult 0 true)
    for expired in [ false; true ] do
        equal "readable, even at the deadline" 1L (asyncPollResult 1 expired)
        equal "disconnected" -32L (asyncPollResult -32 expired)
        equal "a broken link is disconnected" -32L (asyncPollResult -71 expired)

    check "holder sleeps while the job runs" (not (asyncHolderWakes asyncRun 2L 1L 0))
    check "a stop wakes it" (asyncHolderWakes asyncRun 2L 2L 0)
    check "a request wakes it" (asyncHolderWakes asyncRun 2L 1L 1)
    check "a disconnect wakes it" (asyncHolderWakes asyncRun 2L 1L -32)
    check "it never sleeps on a held job" (asyncHolderWakes asyncHold 2L 1L 0)

    equal "running" "pending" (collected true 2L 1L true)
    equal "stop published, worker not out yet" "pending" (collected true 2L 2L false)
    equal "stopped and quiescent" "stopped" (collected true 2L 2L true)
    equal "no job" "pending" (collected true 0L 0L true)
    equal "withdrawn while running" "revoked" (collected false 2L 1L true)
    equal "withdrawal wins over a stop" "revoked" (collected false 2L 2L true)

let outcome value =
    match value with
    | AsyncOutcome.Continue -> "continue"
    | AsyncOutcome.Wait -> "wait"
    | AsyncOutcome.Stopped -> "stopped"
    | AsyncOutcome.Interrupted -> "interrupted"
    | AsyncOutcome.Withdrawn -> "withdrawn"

let testBudgetDecisions () =
    for budget in [ 0L; 1L; 500L; 16000L; 1000000L ] do
        check (sprintf "budget %d" budget) (asyncBudgetValid budget)
    for budget in [ -1L; 1000001L; 1L <<< 32; System.Int64.MinValue; System.Int64.MaxValue ] do
        check (sprintf "no budget %d" budget) (not (asyncBudgetValid budget))

    equal "no limit" 500L (asyncWaitUs System.Int64.MaxValue)
    equal "a long budget" 500L (asyncWaitUs 501L)
    equal "exact" 500L (asyncWaitUs 500L)
    equal "the rest of the budget" 499L (asyncWaitUs 499L)
    equal "spent" 0L (asyncWaitUs 0L)
    equal "overdue" 0L (asyncWaitUs -5L)

    equal "may run" "continue" (outcome (asyncBeforeSlice true 1L))
    equal "spent before it ran" "interrupted" (outcome (asyncBeforeSlice true 0L))
    for left in [ -1L; 0L; 1L; System.Int64.MaxValue ] do
        equal "a withdrawn target never runs" "withdrawn" (outcome (asyncBeforeSlice false left))
        // Whatever the budget, the thread's own stop is kept.
        equal "syscall" "stopped" (outcome (asyncSliceOutcome 1 false left))
        equal "fault" "stopped" (outcome (asyncSliceOutcome 3 false left))
        equal "wait" "wait" (outcome (asyncSliceOutcome 1 true left))
    equal "timer" "continue" (outcome (asyncSliceOutcome 2 false 1L))
    equal "timer at the end of the budget" "interrupted" (outcome (asyncSliceOutcome 2 false 0L))

    // Sleeping without a timeout: exactly when there is no job to come back to.
    equal "new worker" true (asyncWorkerIdle asyncHold 0L 0L)
    equal "cancelled job" true (asyncWorkerIdle asyncHold 2L 1L)
    equal "stopped job" true (asyncWorkerIdle asyncRun 2L 2L)
    equal "suspended job" false (asyncWorkerIdle asyncSuspend 2L 1L)
    for want in [ asyncHold; asyncRun; asyncQuit; asyncSuspend ] do
        for job in 0L .. 2L do
            for stopped in 0L .. 2L do
                if asyncWorkerIdle want job stopped then
                    equal "an idle worker has no step to take" "park" (step want job stopped false)

/// The worker's loop on a simulated clock. The thread computes for ever, or waits for a reply
/// that never comes; the holder suspends it for a while, or resubmits it with the same deadline.
let testBudgetTimeline () =
    let run budget waits suspendAt suspendFor resubmitAt =
        let mutable now = 1000L
        let until = now + budget
        let mutable job, stopped, reason, slices = 1L, 0L, -1, 0
        let mutable pollJob, pollUntil, rax = 0L, 0L, -1L
        let mutable suspended, resubmitted, steps = false, false, 0
        while stopped <> job && steps < 100000 do
            steps <- steps + 1
            if not suspended && now >= 1000L + suspendAt then
                suspended <- true
                equal "suspended" "park" (step asyncSuspend job stopped (pollJob = job))
                now <- now + suspendFor
            if not resubmitted && now >= 1000L + resubmitAt then
                resubmitted <- true
                job <- job + 1L
            match asyncWorkerStep asyncRun job stopped (pollJob = job) with
            | AsyncStep.Poll ->
                let result = asyncPollResult 0 (now >= pollUntil)
                if result = asyncPending then now <- pollUntil
                else
                    rax <- result
                    pollJob <- 0L
            | AsyncStep.Execute ->
                match asyncBeforeSlice true (until - now) with
                | AsyncOutcome.Interrupted ->
                    reason <- asyncReasonInterrupted
                    stopped <- job
                | _ ->
                    slices <- slices + 1
                    if not waits then now <- now + asyncWaitUs (until - now)
                    match asyncSliceOutcome (if waits then 1 else 2) waits (until - now) with
                    | AsyncOutcome.Wait ->
                        rax <- -1L
                        pollJob <- job
                        pollUntil <- now + asyncWaitUs (until - now)
                    | AsyncOutcome.Interrupted ->
                        reason <- asyncReasonInterrupted
                        stopped <- job
                    | _ -> ()
            | _ -> failwith "nothing to do"
        equal "interrupted" asyncReasonInterrupted reason
        if waits then equal "the wait timed out first" 0L rax
        now - 1000L, slices
    let never = System.Int64.MaxValue - 1000L
    for waits in [ false; true ] do
        for budget in [ 1L; 499L; 500L; 501L; 16000L; 1000000L ] do
            let elapsed, slices = run budget waits never 0L never
            equal "stops at its deadline" budget elapsed
            equal "in turns of 500 us" ((budget + 499L) / 500L) (int64 slices)
        equal "a suspension does not extend it" 16000L (fst (run 16000L waits 3000L 2000L never))
        equal "nor does a resubmission" 16000L (fst (run 16000L waits never 0L 3000L))
        equal "it may end while suspended" 23000L (fst (run 16000L waits 3000L 20000L never))

/// What the worker checks for itself, against what the holder sees.
let testWorkerWithdrawal () =
    let owner, holder = pair 2 4
    let serial = delegated "A" owner targetA 1
    delegated "B" owner targetB 1 |> ignore
    let a = expectOk "child A" (spawnDelegatedChild holder targetA)
    let b = expectOk "child B" (spawnDelegatedChild holder targetB)
    let a1 = expectOk "A1" (spawnDelegatedThread a)
    let b1 = expectOk "B1" (spawnDelegatedThread b)
    let struct (cellA, slotA, serialA) = delegatedThreadLease a1
    let struct (cellB, slotB, serialB) = delegatedThreadLease b1
    equal "lease serial" serial serialA
    let current () = delegationCurrent cellA slotA serialA, delegationCurrent cellB slotB serialB
    equal "both delegated" (true, true) (current ())
    check "no serial" (not (delegationCurrent cellA slotA 0L))
    check "another slot" (not (delegationCurrent cellA slotB serialA))
    check "withdraw" (withdrawChild owner serial)
    equal "one withdrawn" (false, true) (current ())
    delegated "A again" owner targetA 1 |> ignore
    equal "a new delegation is not the old one" (false, true) (current ())
    revokeSupervision owner
    equal "all revoked" (false, false) (current ())
    equal "no interruption ticket" 0L (trapDelegatedInterrupt b1 1L)
    closeDelegatedSupervisor holder
    releaseSupervisionOwner owner

/// Interleave a parking side (publish, test, sleep) with a producer (store, signal) in every
/// order. A signal reaches only a published sleeper, as rtSignalWaiter does. The sleeper must
/// end up awake without its deadline.
let testAsyncWakeups () =
    let rec merge a b =
        match a, b with
        | [], rest | rest, [] -> [ rest ]
        | x :: xs, y :: ys -> List.map (fun r -> x :: r) (merge xs b) @ List.map (fun r -> y :: r) (merge a ys)
    let orders = merge [ "publish"; "test" ] [ "store"; "signal" ]
    equal "interleavings" 6 orders.Length
    let case name initial (ready: int64[] -> bool) word value =
        for order in orders do
            let words : int64[] = Array.copy initial
            let mutable published = false
            let mutable asleep = false
            for action in order do
                match action with
                | "publish" -> published <- true
                | "test" -> asleep <- not (ready words)
                | "store" -> words.[word] <- value
                | _ -> if published then (published <- false; asleep <- false)
            check (sprintf "%s: no lost wakeup in %A" name order) (not asleep)
    let holder (w: int64[]) = asyncHolderWakes w.[0] w.[1] w.[2] (int w.[3])
    let idle (w: int64[]) = step w.[0] w.[1] w.[2] false <> "park"
    let running = [| asyncRun; 1L; 0L; 0L |]
    case "stop to holder" running holder 2 1L
    case "request to holder" running holder 3 1L
    case "submission to worker" [| asyncHold; 1L; 0L; 0L |] idle 0 asyncRun
    case "quit to worker" [| asyncHold; 1L; 1L; 0L |] idle 0 asyncQuit
    case "first submission to worker" [| asyncHold; 1L; 0L; 0L |] idle 0 asyncRun
    case "submission after a stop" [| asyncHold; 2L; 1L; 0L |] idle 0 asyncRun
    case "continuation to worker" [| asyncSuspend; 1L; 0L; 0L |] idle 0 asyncRun
    case "quit to stopped worker" [| asyncRun; 1L; 1L; 0L |] idle 0 asyncQuit

/// Cancellation, interruption and stale stops, on a real delegated thread.
let testAsyncLifecycle () =
    let owner, holder = pair 1 2
    let serial = delegated "A" owner targetA 2
    let a = expectOk "child A" (spawnDelegatedChild holder targetA)
    let first = expectOk "first" (spawnDelegatedThread a)
    let mutable want, job, stopped = asyncHold, 0L, 0L
    let mutable pollJob = 0L
    let submit () =
        job <- job + 1L
        want <- asyncRun
    let worker () = step want job stopped (pollJob = job)
    let collect thread = collected (delegatedThreadRunnable thread) job stopped true

    submit ()
    equal "runs" "execute" (worker ())
    pollJob <- job
    equal "waits for a reply" "poll" (worker ())

    // An interruption keeps the job, and the wait it was in.
    want <- asyncSuspend
    equal "interrupted" "park" (worker ())
    check "no memory access while interrupted" (not (asyncMayTouch want job stopped job))
    check "interruption leaves the thread runnable" (delegatedThreadRunnable first)
    equal "interruption is not a stop" "pending" (collect first)
    want <- asyncRun
    equal "continues where it was" "poll" (worker ())

    // Cancellation retires the thread. A worker that still holds the old job number is
    // refused, and its number cannot complete the next job.
    let old = job
    want <- asyncHold
    retireDelegatedThread first
    let second = expectOk "second" (spawnDelegatedThread a)
    submit ()
    check "stale job refused" (not (asyncMayTouch want job stopped old))
    stopped <- old
    equal "stale stop ignored" "pending" (collect second)
    equal "the old wait does not carry over" "execute" (worker ())

    // One stop, one ticket.
    stopped <- job
    equal "nothing runs after the stop" "park" (worker ())
    equal "collected" "stopped" (collect second)
    trapped "collected" second 1L true
    equal "not collected twice" "revoked" (collect second)

    // Withdrawal while the job runs.
    check "reload" (reloadDelegatedThread second 1L)
    submit ()
    equal "running again" "pending" (collect second)
    check "withdraw" (withdrawChild owner serial)
    equal "withdrawal is seen" "revoked" (collect second)
    stopped <- job
    equal "even after a stop" "revoked" (collect second)
    equal "and leaves no ticket" 0L (trapDelegatedThread second 2L true)
    want <- asyncQuit
    equal "worker ends" "quit" (worker ())
    closeDelegatedSupervisor holder
    releaseSupervisionOwner owner

/// Where a worker may run, and what it reads there.
let testApPlacement () =
    let asked = ResizeArray<int>()
    let ready cpus cpu =
        asked.Add cpu
        List.contains cpu cpus
    equal "one CPU" 0 (asyncPlacement 1 (ready [ 0; 1 ]))
    equal "nothing to ask" 0 asked.Count
    equal "disabled or refused" 0 (asyncPlacement 4 (ready []))
    equal "every AP was asked, and not the BSP" [ 1; 2; 3 ] (List.ofSeq asked)
    equal "ready APs only" 0b1010 (asyncPlacement 4 (ready [ 0; 1; 3 ]))
    equal "offline CPUs do not count" 0b10 (asyncPlacement 2 (ready [ 1; 2; 3 ]))

    let mutable gates = 0
    let local answer () =
        gates <- gates + 1
        answer
    check "BSP worker" (asyncMayDispatch 0 0 (local false))
    check "BSP worker elsewhere" (not (asyncMayDispatch 0 1 (local true)))
    check "AP worker on another AP" (not (asyncMayDispatch 1 2 (local true)))
    check "AP worker on the BSP" (not (asyncMayDispatch 1 0 (local true)))
    equal "no gate is asked on the wrong CPU" 0 gates
    check "AP gate not local" (not (asyncMayDispatch 2 2 (local false)))
    check "AP worker" (asyncMayDispatch 2 2 (local true))

    let owner, holder = pair 1 1
    let serial = delegated "A" owner targetA 1
    let a = expectOk "child A" (spawnDelegatedChild holder targetA)
    let thread = expectOk "A1" (spawnDelegatedThread a)
    let struct (cell, slot, leased) = delegatedThreadLease thread
    check "delegated" (asyncDelegationCurrent cell slot leased)
    check "no serial" (not (asyncDelegationCurrent cell slot 0L))
    check "slot out of range" (not (asyncDelegationCurrent cell -1 leased || asyncDelegationCurrent cell 124 leased))
    check "withdraw" (withdrawChild owner serial)
    check "withdrawn" (not (asyncDelegationCurrent cell slot leased))
    let again = delegated "A again" owner targetA 1
    check "a reused slot does not revive it" (not (asyncDelegationCurrent cell slot leased))
    check "but serves its own serial" (asyncDelegationCurrent cell slot again)
    revokeSupervision owner
    check "revoked" (not (asyncDelegationCurrent cell slot again))
    closeDelegatedSupervisor holder
    releaseSupervisionOwner owner

/// The shared words, both wait cells, and a program counter and locals for each side. Memory
/// is the job whose state, root and link are intact; 0 while the holder may change or free them.
[<Struct>]
type Race =
    { Want: int64; Job: int64; Stopped: int64; Phase: int; Memory: int64
      Parked: bool; HostCell: int; WorkerCell: int
      W: int; WJob: int64; WWant: int64; WCurrent: int64
      H: int; HStep: int }

type HostOp =
    | Submit          // hold, edit, name the next job, run, signal
    | Take of int64   // hold or suspend
    | Continue        // run the same job after a suspension
    | AwaitStop
    | Quit

/// Every interleaving of one worker and one host, one shared access at a time. No wait has a
/// timeout here, so a lost signal is a deadlock. `careless` drops the worker's second test.
let explore careless (program: HostOp list) =
    let program = Array.ofList program
    let seen = System.Collections.Generic.HashSet<Race>()
    let work = System.Collections.Generic.Stack<Race>()
    let mutable badTouch, deadlocks, finished = 0, 0, 0
    let start =
        { Want = asyncHold; Job = 0L; Stopped = 0L; Phase = 0; Memory = 0L
          Parked = false; HostCell = 0; WorkerCell = 0
          W = 0; WJob = 0L; WWant = 0L; WCurrent = 0L; H = 0; HStep = 0 }
    work.Push start
    // rtSignalWaiter tests the cell and then writes it, so the write can come late.
    let worker (s: Race) =
        match s.W with
        | 0 -> [ { s with WJob = s.Job; W = 1 } ]
        | 1 -> [ { s with WWant = s.Want; W = 2 } ]
        | 2 ->
            match asyncWorkerStep s.WWant s.WJob s.Stopped false with
            | AsyncStep.Quit -> [ { s with W = 99 } ]
            | AsyncStep.Park -> [ { s with W = 20 } ]
            | _ -> [ { s with W = 3 } ]
        // Claim.
        | 3 -> [ { s with Phase = 1; W = 4 } ]
        | 4 -> [ { s with WWant = s.Want; W = 5 } ]
        | 5 -> [ { s with WCurrent = s.Job; W = 6 } ]
        | 6 ->
            let granted = careless || asyncMayTouch s.WWant s.WCurrent s.Stopped s.WJob
            [ { s with W = if granted then 7 else 10 } ]
        // Two accesses, then either the timer or a stop.
        | 7 | 8 ->
            if s.Memory <> s.WJob then badTouch <- badTouch + 1
            [ { s with W = s.W + 1 } ]
        | 9 -> [ { s with W = 10 }; { s with Stopped = s.WJob; W = 10 } ]
        // Release, and signal a parked host if it waits for this.
        | 10 -> [ { s with Phase = 0; W = 11 } ]
        | 11 -> [ { s with W = if asyncHolderReleased s.Want s.Job s.Stopped then 12 else 0 } ]
        | 12 -> [ { s with W = if s.Parked then 13 else 0 } ]
        | 13 -> [ { s with W = if s.HostCell = 3 then 14 else 0 } ]
        | 14 -> [ { s with HostCell = 4; W = 0 } ]
        // Park: publish, test, sleep.
        | 20 -> [ { s with WorkerCell = 3; W = 21 } ]
        | 21 ->
            match asyncWorkerStep s.Want s.Job s.Stopped false with
            | AsyncStep.Park -> [ { s with W = 22 } ]
            | _ -> [ { s with WorkerCell = 0; W = 0 } ]
        | 22 when s.WorkerCell <> 3 -> [ { s with W = 20 } ]
        | _ -> []
    let host (s: Race) =
        let go step = { s with HStep = step }
        let next (s: Race) = { s with H = s.H + 1; HStep = 0 }
        // Steps 10 to 14 wait until `ready`, and then go to `after`.
        let await ready after =
            match s.HStep with
            | 10 -> [ { go 11 with Parked = true } ]
            | 11 -> [ { go 12 with HostCell = 3 } ]
            | 12 -> [ if ready then { go 14 with HostCell = 0 } else go 13 ]
            | 13 when s.HostCell <> 3 -> [ go 11 ]
            | 14 -> [ { go after with Parked = false } ]
            | _ -> []
        let signal () =
            match s.HStep with
            | 20 -> [ if s.WorkerCell = 3 then go 21 else next s ]
            | _ -> [ next { s with WorkerCell = 4 } ]
        let take want after =
            match s.HStep with
            | 0 -> [ { go 1 with Want = want } ]
            | 1 -> [ go (if s.Phase = 0 then after else 10) ]
            | _ -> await (s.Phase = 0) 1
        if s.H = program.Length then []
        else
            match program.[s.H] with
            | Submit when s.HStep < 2 || (s.HStep >= 10 && s.HStep < 20) -> take asyncHold 2
            | Submit ->
                match s.HStep with
                | 2 -> [ { go 3 with Memory = 0L } ]
                | 3 -> [ { go 4 with Memory = s.Job + 1L } ]
                | 4 -> [ { go 5 with Job = s.Job + 1L } ]
                | 5 -> [ { go 20 with Want = asyncRun } ]
                | _ -> signal ()
            | Take want ->
                match s.HStep with
                | 2 -> [ next { s with Memory = 0L } ]
                | _ -> take want 2
            | Continue ->
                match s.HStep with
                | 0 -> [ { go 1 with Memory = s.Job } ]
                | 1 -> [ { go 20 with Want = asyncRun } ]
                | _ -> signal ()
            | AwaitStop ->
                match s.HStep with
                | 0 -> [ if asyncHolderWakes s.Want s.Job s.Stopped 0 then next s else go 10 ]
                | _ -> await (asyncHolderWakes s.Want s.Job s.Stopped 0) 0
            | Quit ->
                match s.HStep with
                | 0 -> [ { go 20 with Want = asyncQuit } ]
                | _ -> signal ()
    while work.Count > 0 do
        let s = work.Pop()
        if seen.Add s then
            let steps = worker s @ host s
            if steps.IsEmpty then
                if s.W = 99 && s.H = program.Length && s.Phase = 0 then finished <- finished + 1
                else deadlocks <- deadlocks + 1
            for step in steps do work.Push step
    badTouch, deadlocks, finished

let testApRaces () =
    let hold, suspend = Take asyncHold, Take asyncSuspend
    for name, program in
        [ "cancel", [ Submit; hold; Quit ]
          "cancel, then submit", [ Submit; hold; Submit; hold; Quit ]
          "submit after a stop, without a yield", [ Submit; AwaitStop; hold; Submit; AwaitStop; hold; Quit ]
          "suspend, change mappings, continue", [ Submit; suspend; Continue; suspend; Continue; AwaitStop; hold; Quit ]
          "cancel while suspended", [ Submit; suspend; hold; Submit; hold; Quit ]
          "quit without a job", [ Quit ] ] do
        let badTouch, deadlocks, finished = explore false program
        equal (name + ": no access outside a valid claim") 0 badTouch
        equal (name + ": no lost signal") 0 deadlocks
        check (name + ": joins") (finished > 0)
    // The model does see the race that the second test closes.
    let badTouch, _, _ = explore true [ Submit; hold; Submit; hold; Quit ]
    check "an unchecked claim is caught" (badTouch > 0)

// ---- broker mailboxes --------------------------------------------------------

let page = 4096L
let codeVa = userWindowBase + 0x10000L
let mailVa = userWindowBase + 0x20000L
let rights = { CanDerive = true; CanSpawn = true; CanHandover = false }
let fixedBroker = { SupvChooseBroker = false }
let code = { UserVa = codeVa; Pages = 1; Kind = CodeRx; InitialBytes = Some [| 0x0Fuy; 0x05uy |] }
let mail = { UserVa = mailVa; Pages = 2; Kind = PrivateRwNx; InitialBytes = None }

let word (broker: UserProc) off =
    let bytes = Array.zeroCreate<byte> 8
    expectOk "read mailbox" (readGuest broker (mailVa + int64 off) bytes 0 8)
    System.BitConverter.ToInt64 (bytes, 0)

/// What the broker's own code does: store the result, then the ticket.
let answer (broker: UserProc) (ticket: int64) (result: int64) =
    let store off (value: int64) =
        expectOk "write mailbox" (writeGuest broker (mailVa + int64 off) (System.BitConverter.GetBytes value) 0 8)
    store supvReplyValueOff result
    store supvReplyTicketOff ticket

let dead stop =
    match stop with
    | Faulted (vector, _, _) -> vector = supervisionFaultVector
    | _ -> false

let testMailbox () =
    let root = createRoot 64 8
    let spawnBroker name =
        let proc = expectOk name (spawn root [| code; mail |] codeVa defaultStackVa)
        proc, expectOk (name + " endpoint") (createSupervisorEndpoint proc mailVa)
    let broker, ep = spawnBroker "broker"
    let _, strangerEp = spawnBroker "stranger"
    expectErr "one endpoint per mailbox" AlreadyExists (createSupervisorEndpoint broker mailVa)
    let mutable native = 0
    let run (sb: UserProc) = resume sb (fun _ _ _ _ _ _ _ -> native <- native + 1; -38L)
    let subjects = expectOk "supervised domain" (deriveSupervised root 16 3 rights ep fixedBroker)
    let subject name = expectOk name (spawn subjects [| code |] codeVa defaultStackVa)
    let first, second = subject "first", subject "second"

    // Delivery: one call at a time, identified by the kernel.
    equal "first stops" Preempted (run first)
    equal "second stops" Preempted (run second)
    check "both pending" (supervisionPending first && supervisionPending second)
    equal "request ticket" 1L (word broker supvRequestTicketOff)
    equal "request subject" first.SupvSubjectId (word broker supvSubjectOff)
    check "subjects are distinct" (first.SupvSubjectId <> second.SupvSubjectId)
    let context = Array.zeroCreate<byte> 4096
    expectOk "read request" (readGuest broker mailVa context 0 4096)
    equal "request context" codeVa (expectOk "decode" (decodeUContext context supvContextOff)).Rip

    // Forgery: a queued call, an unknown ticket and another endpoint.
    answer broker 2L 666L
    equal "undelivered ticket" Preempted (run first)
    equal "rejected" 1L (supervisorRejectedReplies ep)
    expectErr "another endpoint" Denied (replySupervisedCall strangerEp 1L 666L)
    equal "still in flight" (Some 1L) (supervisorInFlightTicket ep)

    answer broker 1L 41L
    equal "first resumes" (SyscallReturn 41L) (run first)
    equal "second delivered" 2L (word broker supvRequestTicketOff)
    answer broker 1L 666L
    equal "a stale reply is ignored" Preempted (run second)
    expectOk "host reply" (replySupervisedCall ep 2L 42L)
    expectErr "single consumption" Denied (replySupervisedCall ep 2L 666L)
    equal "second resumes" (SyscallReturn 42L) (run second)
    equal "mailbox idles" 0L (word broker supvRequestTicketOff)

    // Killing the caller in flight discards its late reply and delivers the next call.
    equal "first stops again" Preempted (run first)
    equal "second queues again" Preempted (run second)
    kill first
    equal "a killed caller stays dead" Killed (run first)
    answer broker 3L 666L
    equal "late reply does not reach the next caller" Preempted (run second)
    equal "next caller delivered" (Some 4L) (supervisorInFlightTicket ep)

    // Revocation while stopped is final, and touches only its own endpoint.
    let strangers = expectOk "other domain" (deriveSupervised root 8 1 rights strangerEp fixedBroker)
    let bystander = expectOk "bystander" (spawn strangers [| code |] codeVa defaultStackVa)
    equal "bystander stops" Preempted (run bystander)
    revokeSupervisorEndpoint ep
    answer broker 4L 666L
    check "revoked caller never resumes" (dead (run second) && dead (run second))
    expectErr "no reply after revocation" Revoked (replySupervisedCall ep 4L 666L)
    expectErr "no new subject" Revoked (spawn subjects [| code |] codeVa defaultStackVa)
    expectErr "no new domain" Revoked (deriveSupervised root 1 1 rights ep fixedBroker)
    expectOk "other endpoint still answers" (replySupervisedCall strangerEp 1L 43L)
    equal "bystander resumes" (SyscallReturn 43L) (run bystander)

    // A broker's death revokes its endpoints; an accepted reply still completes.
    let next = expectOk "replacement endpoint" (createSupervisorEndpoint broker mailVa)
    let domain = expectOk "replacement domain" (deriveSupervised root 8 2 rights next fixedBroker)
    let answered = expectOk "answered" (spawn domain [| code |] codeVa defaultStackVa)
    let waiting = expectOk "waiting" (spawn domain [| code |] codeVa defaultStackVa)
    equal "answered stops" Preempted (run answered)
    equal "waiting stops" Preempted (run waiting)
    expectOk "accepted" (replySupervisedCall next 1L 44L)
    kill broker
    equal "accepted reply completes" (SyscallReturn 44L) (run answered)
    check "then the broker is missed" (dead (run answered) && dead (run waiting))
    equal "native dispatch was never used" 0 native
    revokeDomain root

testDelegationAuthority ()
testTickets ()
testPairReload ()
testWithdrawalWhileStopped ()
testBudgets ()
testOneChildTeardown ()
testAsyncDecisions ()
testBudgetDecisions ()
testBudgetTimeline ()
testWorkerWithdrawal ()
testAsyncWakeups ()
testAsyncLifecycle ()
testApPlacement ()
testApRaces ()
testMailbox ()

printfn "PASS=%d FAIL=%d" passed failed
if failed > 0 then exit 1
