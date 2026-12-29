module NtResources

// ============================================================================
// Optional host services for one launched guest process.
//
// The launcher creates a Grant naming exactly the providers this launch may
// use. It binds once, to one root generation, and is never rebound. There is
// no registry: whoever holds the Grant value is the only route to it.
//
// The pager is single-threaded and serializes every call here. A provider or
// copy callback may still re-enter: a nested dispatch is denied, and a nested
// revoke denies at once but closes only when the outer call unwinds.
// ============================================================================

#if HOST_TEST
// Host pages for NtResourcesTests.fsx. Only kernel primitives are replaced.
module HostPages =
    [<Measure>] type bytes
    [<Measure>] type kva
    type KPtr = int64<kva>

    let kptrNull : KPtr = 0L<kva>
    let pageBytes = 4096<bytes>
    let frames = System.Collections.Generic.Dictionary<int64, byte[]>()
    let mutable nextFrame = 0x100000L
    let mutable allocations = 0
    let mutable allocationsLeft = System.Int32.MaxValue

    // A missing key is an access to a frame that is not live.
    let kRd8 (k: KPtr) (off: int<bytes>) : int =
        let address = int64 k + int64 (int off)
        int frames.[address &&& ~~~4095L].[int (address &&& 4095L)]
    let kWr8 (k: KPtr) (off: int<bytes>) (value: int) : unit =
        let address = int64 k + int64 (int off)
        frames.[address &&& ~~~4095L].[int (address &&& 4095L)] <- byte value
    let kZero (k: KPtr) (n: int<bytes>) : unit =
        for i = 0 to int n - 1 do kWr8 k (i * 1<bytes>) 0

    let umTryNewPage () : KPtr =
        if allocationsLeft <= 0 then kptrNull
        else
            allocationsLeft <- allocationsLeft - 1
            allocations <- allocations + 1
            let page = nextFrame
            // Leave a hole, so running off the end of a page is caught.
            nextFrame <- nextFrame + 8192L
            frames.[page] <- Array.zeroCreate 4096
            page * 1L<kva>
    let pageFreeK (k: KPtr) : unit =
        if not (frames.Remove (int64 k)) then failwith "free of a page that is not live"

open HostPages
#else
open Units
open Addr
open Page
open UmSection
#endif

let servicePad = 1L
let serviceShell = 2L
let servicePrint = 3L
let serviceTrust = 4L
let serviceWeb = 5L

let maxLength = 4096L

// Dispatch results of our own. Any other negative value is the provider's.
let resDenied = -1L             // not bound to this owner, revoked, or not granted
let resProvider = -5L           // the provider claimed more than length bytes
let resNoMemory = -12L
let resFault = -14L             // capture or publish failed
let resInvalid = -22L           // length outside 0..4096

/// Call op page length: the page holds length captured bytes, then zeros, and
/// receives the reply. It is valid only during the call. A nonnegative result
/// is the reply's byte count.
type Provider = { Call: int64 -> KPtr -> int64 -> int64; Close: unit -> unit }

type Providers =
    { Pad: Provider option
      Shell: Provider option
      Print: Provider option
      Trust: Provider option
      Web: Provider option }

type Grant = private {
    Providers: Providers
    mutable Owner: int                   // 0 until bound
    mutable Scratch: KPtr                // allocated by the first permitted call
    mutable Busy: bool
    mutable Revoked: bool
}

let private providerOf (p: Providers) (service: int64) : Provider option =
    if service = servicePad then p.Pad
    elif service = serviceShell then p.Shell
    elif service = servicePrint then p.Print
    elif service = serviceTrust then p.Trust
    elif service = serviceWeb then p.Web
    else None

let private closeProvider (provider: Provider option) =
    match provider with
    | Some p -> p.Close ()
    | None -> ()

// Runs once, for a revoked grant with no call in progress.
let private finish (g: Grant) =
    if g.Scratch <> kptrNull then
        let page = g.Scratch
        g.Scratch <- kptrNull
        kZero page pageBytes
        pageFreeK page
    closeProvider g.Providers.Pad
    closeProvider g.Providers.Shell
    closeProvider g.Providers.Print
    closeProvider g.Providers.Trust
    closeProvider g.Providers.Web

/// The grant takes ownership of every provider: revoke it even if never bound.
let create (providers: Providers) : Grant =
    { Providers = providers; Owner = 0; Scratch = kptrNull; Busy = false; Revoked = false }

/// A new grant that is already revoked and holds nothing. It can never be bound.
let createRevoked () : Grant =
    { Providers = { Pad = None; Shell = None; Print = None; Trust = None; Web = None }
      Owner = 0; Scratch = kptrNull; Busy = false; Revoked = true }

/// Permission for one attempt. Single-threaded, like everything here.
type OneShot = private { mutable Spent: bool }

let oneShot () : OneShot = { Spent = false }

/// True for the first caller only. Claim before running any callback, so that
/// a failed attempt is still spent and a re-entrant one is refused.
let claim (shot: OneShot) : bool =
    if shot.Spent then false
    else
        shot.Spent <- true
        true

/// Runs attempt for the first call only; every other call is None. The claim
/// comes first, so a refused or failed attempt is spent and a re-entrant one is None.
let internal once (attempt: 'A -> 'B option) : 'A -> 'B option =
    let shot = oneShot ()
    fun argument -> if claim shot then attempt argument else None

/// A factory that runs build at most once, even if build fails or re-enters.
/// Every other call returns a revoked, empty grant.
let singleUse (build: (unit -> int64) -> Grant) : (unit -> int64) -> Grant =
    let shot = oneShot ()
    fun foreground -> if claim shot then build foreground else createRevoked ()

/// Bind to a positive root generation. Succeeds at most once per grant.
let bind (grant: Grant) (owner: int) : bool =
    if owner <= 0 || grant.Owner <> 0 || grant.Revoked then false
    else
        grant.Owner <- owner
        true

/// Idempotent. Authority ends before any provider closes.
let revoke (grant: Grant) : unit =
    if not grant.Revoked then
        grant.Revoked <- true
        if not grant.Busy then finish grant

// The caller has set Busy. Length is within one page.
let private exchange (g: Grant) (provider: Provider) op length (capture: KPtr -> bool)
                     (publish: KPtr -> int64 -> bool) : int64 =
    let page = g.Scratch
    if length > 0L && not (capture page) then resFault
    elif g.Revoked then resDenied
    else
        let result = provider.Call op page length
        // Nothing reaches the guest once authority has ended.
        if g.Revoked then resDenied
        elif result > length then resProvider
        elif result > 0L && not (publish page result) then resFault
        else result

/// One guest request. Capture must fill length bytes of the page, and publish
/// copies the given count back. Neither runs for an empty transfer or a denied
/// call. Owner is the pager's own identification of the caller, never a value
/// supplied by the guest.
let dispatch (grant: Grant) (owner: int) (service: int64) (op: int64) (length: int64)
             (capture: KPtr -> bool) (publish: KPtr -> int64 -> bool) : int64 =
    if owner <= 0 || grant.Owner <> owner || grant.Revoked || grant.Busy then resDenied
    else
        match providerOf grant.Providers service with
        | None -> resDenied
        | Some provider ->
            if length < 0L || length > maxLength then resInvalid
            else
                if grant.Scratch = kptrNull then grant.Scratch <- umTryNewPage ()
                if grant.Scratch = kptrNull then resNoMemory
                else
                    grant.Busy <- true
                    let result = exchange grant provider op length capture publish
                    grant.Busy <- false
                    // One service's bytes are never visible to the next.
                    if grant.Revoked then finish grant
                    else kZero grant.Scratch pageBytes
                    result

// ============================================================================
// One launch: the services of one external executable image, for one root.
//
// The launcher seals each Launch to an image unit. The pager's worker holds the
// entries and admits one when that image starts in a root. An entry is spent by
// its first admission, so a replacement root needs a new entry. Token and serial
// are always the pager's own identification of the root, never guest values.
// ============================================================================

// Units of the extended image interval, where external executables are sealed.
let private firstLaunchUnit = 0x1020
let private endLaunchUnit = 0x3fc0
let private maxRootToken = 4095
let private networkDenied = -10013L     // WSAEACCES, as TcpGrant reports it

type Launch<'Net> = private {
    UnitId: int
    CloseNetwork: 'Net -> unit
    mutable Network: 'Net option         // cleared before it is closed
    mutable Factory: ((unit -> int64) -> Grant) option   // cleared before it runs
    mutable Resources: Grant option
    mutable Token: int                   // 0 until claimed, then never changed
    mutable Serial: int64
    mutable Admitted: bool
    mutable InCall: bool                 // the factory or a routed call is running
    mutable Retired: bool
}

/// The launch takes ownership of the network, and of the grant its factory
/// returns: retire it even if it was never admitted.
let launch (unitId: int) (network: 'Net option) (closeNetwork: 'Net -> unit)
           (resources: ((unit -> int64) -> Grant) option) : Launch<'Net> =
    { UnitId = unitId; CloseNetwork = closeNetwork; Network = network; Factory = resources
      Resources = None; Token = 0; Serial = 0L; Admitted = false; InCall = false; Retired = false }

let launchUnit (l: Launch<'Net>) : int = l.UnitId

/// Configured or held, and not retired.
let hasNetwork (l: Launch<'Net>) : bool = not l.Retired && Option.isSome l.Network
let hasResources (l: Launch<'Net>) : bool =
    not l.Retired && (Option.isSome l.Factory || Option.isSome l.Resources)

// For a retired launch with no call in progress. Closes the network once.
let private closeLaunch (l: Launch<'Net>) =
    match l.Network with
    | Some network ->
        l.Network <- None
        l.CloseNetwork network
    | None -> ()

/// Idempotent. Authority ends before anything closes. What a running call uses
/// is closed when that call unwinds.
let retire (l: Launch<'Net>) : unit =
    if not l.Retired then
        l.Retired <- true
        l.Factory <- None
        match l.Resources with
        | Some grant ->
            l.Resources <- None
            revoke grant
        | None -> ()
        if not l.InCall then closeLaunch l

let private endCall (l: Launch<'Net>) =
    l.InCall <- false
    if l.Retired then closeLaunch l

// The one entry sealed to this unit, or -1. Spent entries still count, so a
// second entry for the unit is ambiguous. So is a root any entry already used.
let private findLaunch (entries: Launch<'Net>[]) (unitId: int) (token: int) (serial: int64) : int =
    let mutable found = -1
    let mutable valid = true
    for i = 0 to entries.Length - 1 do
        let entry = entries.[i]
        if entry.Token = token || entry.Serial = serial then valid <- false
        if entry.UnitId = unitId then
            if found >= 0 then valid <- false
            found <- i
    if valid then found else -1

/// Admit the entry for this image to one root, at most once. An entry with no
/// services is admitted too. A refusal before the claim changes nothing. One
/// after it, when the factory's grant is unusable or the launch was retired
/// meanwhile, leaves the entry retired.
let admit (entries: Launch<'Net>[]) (unitId: int) (token: int) (serial: int64)
          (foreground: unit -> int64) : Launch<'Net> option =
    if unitId < firstLaunchUnit || unitId >= endLaunchUnit ||
       token < 1 || token > maxRootToken || serial = 0L then None
    else
        let index = findLaunch entries unitId token serial
        if index < 0 || entries.[index].Token <> 0 || entries.[index].Retired then None
        else
            let l = entries.[index]
            // Claimed before the factory runs, so it cannot be admitted again.
            l.Token <- token
            l.Serial <- serial
            match l.Factory with
            | Some build ->
                l.Factory <- None
                l.InCall <- true
                let grant = build foreground
                if not l.Retired && bind grant token then l.Resources <- Some grant
                else
                    retire l
                    revoke grant
                endCall l
            | None -> ()
            if l.Retired then None
            else
                l.Admitted <- true
                Some l

let private admits (l: Launch<'Net>) (token: int) (serial: int64) : bool =
    l.Admitted && not l.Retired && not l.InCall && l.Token = token && l.Serial = serial

/// Run one network call for the admitted root. The result of a call that retired
/// the launch is dropped, but bytes invoke has already copied are not: invoke
/// must check hasNetwork before it writes to the guest.
let routeNetwork (l: Launch<'Net>) (token: int) (serial: int64) (invoke: 'Net -> int64) : int64 =
    if not (admits l token serial) then networkDenied
    else
        match l.Network with
        | None -> networkDenied
        | Some network ->
            l.InCall <- true
            let result = invoke network
            endCall l
            if l.Retired then networkDenied else result

/// As dispatch, for the admitted root.
let routeResources (l: Launch<'Net>) (token: int) (serial: int64) (service: int64) (op: int64)
                   (length: int64) (capture: KPtr -> bool) (publish: KPtr -> int64 -> bool) : int64 =
    if not (admits l token serial) then resDenied
    else
        match l.Resources with
        | None -> resDenied
        | Some grant ->
            l.InCall <- true
            let result = dispatch grant token service op length capture publish
            endCall l
            if l.Retired then resDenied else result
