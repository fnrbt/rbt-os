/// Shell requests of one guest process, served by its ShellActivation grants.
///
/// NtResources authenticates the process, serializes calls and passes a private snapshot of the
/// request. Nothing is granted here: trusted code binds each target on the policy, and can revoke
/// it there at any time.
module HomeActivation

#if HOST_TEST
open NtResources.HostPages
#else
open Units
open Addr
open Base
open Proc
#endif

let opOpen = 1L                 // an ASCII target of 1..1024 bytes, without a terminator

let opened = 0L
let denied = -1L                // whatever the reason, so a guest cannot probe for grants

/// The provider for NtResources.Providers.Shell. It owns the policy: Close shuts it for good.
let create (policy: ShellActivation.Provider) : NtResources.Provider =
    // ShellActivation reads a byte[], so one buffer serves every call.
    let mutable request = Array.zeroCreate<byte> ShellActivation.maxTarget
    let call op (page: KPtr) (length: int64) =
        // The buffer is empty once closed, which denies every length.
        if op <> opOpen || length < 1L || length > int64 request.Length then denied
        else
            let size = int length
            let mutable ascii = true
            for i = 0 to size - 1 do
                let b = kRd8 page (i * 1<bytes>)
                if b < 1 || b > 127 then ascii <- false
                request.[i] <- byte b
            if ascii && ShellActivation.activate policy request size then opened else denied
    let close () =
        ShellActivation.shut policy
        request <- Array.zeroCreate<byte> 0
    { Call = call; Close = close }

/// The longest selector that selectNotes accepts: a u16 and an ID of 66 bytes.
let maxSelector = 68

/// Which installed medium, and which executable image in it, may open Notes. The selector is the
/// image's sealed ImageRva >>> 16 as a little-endian u16, then the medium's whole ID, "nt:"
/// included. Returns the medium's index in ids and the image unit. None unless every byte is valid
/// and exactly one ID is equal: nothing is trimmed, folded or guessed.
let selectNotes (selector: byte[]) (ids: string[]) : (struct (int * int)) option =
    let size = selector.Length - 2
    if size < 4 || selector.Length > maxSelector then None
    else
        let imageUnit = int selector.[0] ||| (int selector.[1] <<< 8)
        let mutable valid =
            imageUnit >= 0x1020 && imageUnit <= 0x3fbf
            && selector.[2] = 110uy && selector.[3] = 116uy && selector.[4] = 58uy // nt:
        for i = 2 to selector.Length - 1 do
            if selector.[i] < 33uy || selector.[i] > 126uy then valid <- false
        let mutable found = -1
        for n = 0 to ids.Length - 1 do
            let id = ids.[n]
            let mutable same = id.Length = size
            let mutable i = 0
            while same && i < size do
                same <- int id.[i] = int selector.[i + 2]
                i <- i + 1
            if same then
                if found >= 0 then valid <- false
                found <- n
        if valid && found >= 0 then Some (struct (found, imageUnit)) else None

#if !HOST_TEST
// Literals, because a module-level string lives in a slot, and slots reached only through a
// resource closure passed to a spawned worker are not copied to that worker.
[<Literal>]
let private notesTarget = "rbt-app:notes"
[<Literal>]
let private notesProfile = "pkg-notes"
let private replyMs = 2000L<ms>  // AppManager.activate's own timeout

/// A guest value for the log: -1 unless small, so that no address is ever printed.
let private logSmall (v: int64) = putd (if v >= 0L && v <= 65535L then int v else -1)

/// As create, and also grants rbt-app:notes through a Home client. The grant is None if the client
/// is not available or the target is already bound.
///
/// Takes ownership of the client, which must already be delegated to the process that will run
/// Call and Close: endpoints work only for their holder. Give it a client of its own, minted for
/// pkg-notes alone. Revoking the grant stops activation; Close also closes the client.
///
/// An activation blocks its caller until Home answers, for up to two seconds.
///
/// Logs the binding, the first call and the first activation only, so a guest cannot flood the log.
let createWithNotes (policy: ShellActivation.Provider) (client: AppManager.Client)
    : struct (NtResources.Provider * ShellActivation.Grant option) =
    let mutable live = AppManager.clientAvailable client
    let available = live
    let mutable logCall = true
    let mutable logRun = true
    let retire () =
        if live then
            live <- false
            AppManager.closeClient client
    let run () =
        if not live then false
        else
            let log = logRun
            logRun <- false
            if log then putS "[HOME] Notes activate enter\n"
            // Starts before activate's own deadline, so it has passed whenever that one has.
            let deadline = deadlineInMs replyMs
            let started = AppManager.activate client notesProfile 0
            // Replies carry no request ID. A late one would answer the next request, so a client
            // that timed out is never used again.
            let timedOut = not started && deadlinePassed deadline
            if timedOut then retire ()
            if log then
                putS "[HOME] Notes activate "
                putS (if started then "ok\n" elif timedOut then "timeout\n" else "failed\n")
            started
    let grant =
        if live then ShellActivation.bind policy notesTarget (ShellActivation.LaunchApp run) else None
    if Option.isNone grant then retire ()
    putS "[HOME] Notes shell client="; putd (if available then 1 else 0)
    putS " bound="; putd (if Option.isSome grant then 1 else 0); nl ()
    let provider = create policy
    let call op (page: KPtr) (length: int64) =
        let log = logCall
        logCall <- false
        if log then
            putS "[HOME] Notes shell first call op="; logSmall op
            putS " length="; logSmall length; nl ()
        let result = provider.Call op page length
        if log then
            putS "[HOME] Notes shell first call result="; putd (int result); nl ()
        result
    let close () =
        provider.Close ()
        retire ()
    struct ({ Call = call; Close = close }, grant)
#endif
