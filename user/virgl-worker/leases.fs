module VirglLeases

// The broker's record of who may name which resource, and which lease shows its present
// contents. It holds numbers only. server.fs owns the image behind each lease slot, the
// lane and the ring, and it decides when a request has succeeded.
//
// All tables are of fixed size. Except for leases, they change only when a request
// succeeds. A result that reports a fault ends the broker, and the ledger with it.

let maxLeases = 64
let maxContexts = 64 // one bit each in a Track
let maxTracks = 64   // one bit each in the target set of a SUBMIT

// ---- VGW1 operations ---------------------------------------------------------
// The first OPEN starts an epoch and the CLOSE of its last context ends it. Contexts of
// one epoch share its sequence and its render lane, and their names only increase.
// IMPORT binds a resource that another context has attached.

let opOpen = 1u
let opAttach = 2u
let opWrite = 3u
let opSubmit = 4u
let opRead = 5u
let opDetach = 6u
let opClose = 7u
let opPresent = 8u
let opImport = 9u

// ---- state -------------------------------------------------------------------

type Lease =
    { mutable LeaseId: int // 0 = free slot
      mutable Published: bool } // named by a successful PRESENT reply

// Provenance of one attached resource. All contexts share the slot, which outlives its
// producer and ends with the last attachment.
type Track =
    { mutable Id: uint32
      mutable Generation: uint32
      mutable Width: int       // from the ATTACH descriptor
      mutable Height: int
      mutable Users: uint64    // bit i = the context in Contexts.[i]; 0 = free slot
      mutable Proven: uint64   // users whose share has a proof line
      mutable Producer: uint32 // context of the last WRITE or SUBMIT, or 0
      mutable Serial: int      // last render serial of that request, or 0
      mutable Submitted: bool  // that request was a SUBMIT, not a WRITE of client bytes
      mutable Shows: int       // published lease, or 0
      mutable Released: bool } // the worker has released it in this request

type Ledger =
    { Leases: Lease[]
      Tracks: Track[]
      Contexts: uint32[]       // open contexts of this epoch; 0 = free slot
      mutable OpenContexts: int
      mutable LastContext: uint32
      mutable LastGeneration: uint32 // of the last ATTACH in this epoch, or 0
      mutable LastLease: int } // never reset, so a lease number is never reused

// What one request asks for, and what it has done to the ledger so far.
type Change =
    { Op: uint32
      InContext: uint32
      InId: uint32
      InGeneration: uint32
      mutable InWidth: int     // of an ATTACH, or 0
      mutable InHeight: int
      mutable Completed: int   // last render serial that completed for it, or 0
      mutable Fresh: int       // unpublished lease of this PRESENT, or 0
      mutable Retiring: int    // published leases released, but not yet ended by a success
      mutable Shown: int       // lease that this PRESENT published, or 0
      mutable Imported: bool   // an accepted IMPORT
      mutable Proof: int }     // track whose producer and lease are worth a proof line, or -1

let newLedger () : Ledger =
    let leases =
        Array.init maxLeases (fun _ ->
            let lease : Lease = { LeaseId = 0; Published = false }
            lease)
    let tracks =
        Array.init maxTracks (fun _ ->
            let track : Track =
                { Id = 0u; Generation = 0u; Width = 0; Height = 0; Users = 0UL; Proven = 0UL
                  Producer = 0u; Serial = 0; Submitted = false; Shows = 0; Released = false }
            track)
    { Leases = leases; Tracks = tracks; Contexts = Array.zeroCreate<uint32> maxContexts
      OpenContexts = 0; LastContext = 0u; LastGeneration = 0u; LastLease = 0 }

let newChange (op: uint32) (context: uint32) (id: uint32) (generation: uint32) : Change =
    { Op = op; InContext = context; InId = id; InGeneration = generation; InWidth = 0; InHeight = 0
      Completed = 0; Fresh = 0; Retiring = 0; Shown = 0; Imported = false; Proof = -1 }

// ---- lookups -----------------------------------------------------------------

// The slot of an open context, or of a free slot for 0. -1 if there is none.
let findContext (l: Ledger) (name: uint32) : int =
    let mutable slot = 0
    while slot < maxContexts && l.Contexts.[slot] <> name do slot <- slot + 1
    if slot < maxContexts then slot else -1

// The bit of an open context, or 0 if it is not open.
let userBit (l: Ledger) (context: uint32) : uint64 =
    let slot = if context = 0u then -1 else findContext l context
    if slot < 0 then 0UL else 1UL <<< slot

// The slot of a lease, or of a free slot for 0. -1 if there is none.
let private findLease (l: Ledger) (id: int) : int =
    let mutable slot = 0
    while slot < maxLeases && l.Leases.[slot].LeaseId <> id do slot <- slot + 1
    if slot < maxLeases then slot else -1

// The slot of a lease that a successful PRESENT has named, or -1.
let findPublished (l: Ledger) (id: int) : int =
    let slot = if id > 0 then findLease l id else -1
    if slot >= 0 && l.Leases.[slot].Published then slot else -1

// The slot of a resource that this user has attached in exactly this generation, or -1.
let private findHeld (l: Ledger) (user: uint64) (id: uint32) (generation: uint32) : int =
    let mutable slot = 0
    while slot < maxTracks &&
          (l.Tracks.[slot].Id <> id || l.Tracks.[slot].Generation <> generation ||
           (l.Tracks.[slot].Users &&& user) = 0UL) do
        slot <- slot + 1
    if slot < maxTracks then slot else -1

// The track of the resource that a request names, if its context has it attached, or -1.
let private findNamed (l: Ledger) (c: Change) : int =
    findHeld l (userBit l c.InContext) c.InId c.InGeneration

// The slot whose published lease is id > 0, or -1.
let private findShowing (l: Ledger) (id: int) : int =
    let mutable slot = 0
    while slot < maxTracks && l.Tracks.[slot].Shows <> id do slot <- slot + 1
    if slot < maxTracks then slot else -1

// ---- leases ------------------------------------------------------------------

let private clearLease (lease: Lease) : unit =
    lease.LeaseId <- 0
    lease.Published <- false

// End every lease at once. A track that still shows one makes the request fail.
let clearLeases (l: Ledger) : unit =
    for lease in l.Leases do clearLease lease

// Only a PRESENT makes an image, and only one at a time.
let acceptsImage (c: Change) : bool = c.Op = opPresent && c.Fresh = 0

// Give the new image of a PRESENT the next lease. Returns its slot, or -1.
let addLease (l: Ledger) (c: Change) : int =
    let slot = if not (acceptsImage c) || l.LastLease = 2147483647 then -1 else findLease l 0
    if slot >= 0 then
        let id = l.LastLease + 1
        l.LastLease <- id
        l.Leases.[slot].LeaseId <- id
        c.Fresh <- id
    slot

// May this request, if it succeeds, end the lease of the track?
let private mayEnd (l: Ledger) (c: Change) (t: Track) : bool =
    let user = userBit l c.InContext
    let named = t.Id = c.InId && t.Generation = c.InGeneration
    if c.Op = opWrite then named && (t.Users &&& user) <> 0UL
    elif c.Op = opSubmit then (t.Users &&& user) <> 0UL
    elif c.Op = opDetach then named && t.Users = user
    else c.Op = opClose && t.Users = user

// The worker may release the image that this PRESENT has just made, or a published lease
// that this request is about to end. The latter is a promise, which applyChange checks.
// Returns the slot, which is free at once, so a second release finds nothing. -1 if the
// release is not allowed, and then nothing has changed.
let releaseLease (l: Ledger) (c: Change) (id: int) : int =
    let slot = if id > 0 then findLease l id else -1
    let showing = if slot < 0 || c.Fresh = id then -1 else findShowing l id
    if slot < 0 || (c.Fresh <> id && (showing < 0 || not (mayEnd l c l.Tracks.[showing]))) then -1
    else
        clearLease l.Leases.[slot]
        if c.Fresh = id then c.Fresh <- 0
        else
            l.Tracks.[showing].Released <- true
            c.Retiring <- c.Retiring + 1
        slot

// A refusal may neither keep an image nor have released a published one.
let untouched (c: Change) : bool = c.Fresh = 0 && c.Retiring = 0

// ---- resource tracks ---------------------------------------------------------
// A function that returns false has found a fault.

// The contents have changed or gone, so the worker must have released any lease of them.
let private endLease (c: Change) (t: Track) : bool =
    if t.Shows = 0 then true
    elif not t.Released then false
    else
        t.Shows <- 0
        t.Released <- false
        c.Retiring <- c.Retiring - 1
        true

let private openContext (l: Ledger) (c: Change) : bool =
    let slot = findContext l 0u
    if slot < 0 then false
    else
        if l.OpenContexts = 0 then l.LastGeneration <- 0u
        l.Contexts.[slot] <- c.InContext
        l.OpenContexts <- l.OpenContexts + 1
        l.LastContext <- c.InContext
        true

// The first attachment of a resource. Its generation is newer than any other in the epoch.
let private attach (l: Ledger) (c: Change) (user: uint64) : bool =
    let mutable free = -1
    let mutable known = false
    for slot = 0 to maxTracks - 1 do
        let t = l.Tracks.[slot]
        if t.Users = 0UL then (if free < 0 then free <- slot)
        elif t.Id = c.InId then known <- true
    if known || free < 0 || c.InGeneration <= l.LastGeneration then false
    else
        let t = l.Tracks.[free]
        l.LastGeneration <- c.InGeneration
        t.Id <- c.InId
        t.Generation <- c.InGeneration
        t.Width <- c.InWidth
        t.Height <- c.InHeight
        t.Users <- user
        true

// Another context attaches the same resource and generation, which renders nothing.
let private addUser (l: Ledger) (c: Change) (user: uint64) : bool =
    let mutable slot = 0
    while slot < maxTracks &&
          (l.Tracks.[slot].Users = 0UL || l.Tracks.[slot].Id <> c.InId ||
           l.Tracks.[slot].Generation <> c.InGeneration) do
        slot <- slot + 1
    if slot = maxTracks || (l.Tracks.[slot].Users &&& user) <> 0UL || c.Completed <> 0 then false
    else
        l.Tracks.[slot].Users <- l.Tracks.[slot].Users ||| user
        c.Imported <- true
        true

// Drop one attachment that the user has, and the track with the last one.
let private detach (c: Change) (t: Track) (user: uint64) : bool =
    t.Users <- t.Users ^^^ user
    t.Proven <- t.Proven &&& t.Users
    if t.Users <> 0UL then true
    else
        t.Id <- 0u
        t.Generation <- 0u
        t.Producer <- 0u
        t.Serial <- 0
        t.Submitted <- false
        endLease c t

let private detachAll (l: Ledger) (c: Change) (user: uint64) : bool =
    let mutable ok = true
    for t in l.Tracks do
        if ok && (t.Users &&& user) <> 0UL then ok <- detach c t user
    ok

let private produce (c: Change) (t: Track) : bool =
    t.Producer <- c.InContext
    t.Serial <- c.Completed
    t.Submitted <- c.Op = opSubmit
    endLease c t

// Add one target of a SUBMIT reply to a set. Returns the larger set, or 0 if the context
// does not have the resource in this generation, or if the set already contains it.
let addTarget (l: Ledger) (c: Change) (targets: uint64) (id: uint32) (generation: uint32) : uint64 =
    let slot = findHeld l (userBit l c.InContext) id generation
    let target = if slot < 0 then 0UL else 1UL <<< slot
    if target = 0UL || (targets &&& target) <> 0UL then 0UL else targets ||| target

let private produceTargets (l: Ledger) (c: Change) (targets: uint64) : bool =
    let mutable ok = true
    for slot = 0 to maxTracks - 1 do
        if ok && (targets &&& (1UL <<< slot)) <> 0UL then ok <- produce c l.Tracks.[slot]
    ok

// Apply a success. targets is the set of a SUBMIT, or 0. Returns "" or the fault. A
// PRESENT is only checked here: its image has to pass before publish.
let applyChange (l: Ledger) (c: Change) (targets: uint64) : string =
    let user = userBit l c.InContext
    let at = findNamed l c
    let valid =
        if c.Op = opOpen then openContext l c
        elif user = 0UL then false
        elif c.Op = opAttach then attach l c user
        elif c.Op = opImport then addUser l c user
        elif c.Op = opSubmit then produceTargets l c targets
        elif c.Op = opClose then detachAll l c user
        elif at < 0 then false
        elif c.Op = opWrite then produce c l.Tracks.[at]
        elif c.Op = opDetach then detach c l.Tracks.[at] user
        else true
    if not valid then "reply does not match the attached resources"
    elif c.Retiring <> 0 then "worker released a lease that is still valid"
    else
        if c.Op = opClose then
            l.Contexts.[findContext l c.InContext] <- 0u
            l.OpenContexts <- l.OpenContexts - 1
        ""

// ---- PRESENT -----------------------------------------------------------------

// The slot of the lease that a successful PRESENT may name, or -1. A resource without a
// lease must get the one image that this request made. A resource with one keeps it,
// whichever context asks, and nothing may have been rendered.
let findPresented (l: Ledger) (c: Change) (id: int) : int =
    let at = findNamed l c
    if c.Op <> opPresent || at < 0 || id <= 0 then -1
    elif l.Tracks.[at].Shows <> 0 then
        if id = l.Tracks.[at].Shows && c.Fresh = 0 && c.Completed = 0 then findPublished l id else -1
    elif id = c.Fresh then findLease l id
    else -1

// The size of a presented image is always that of the ATTACH.
let hasSize (l: Ledger) (c: Change) (width: int) (height: int) : bool =
    let at = findNamed l c
    at >= 0 && l.Tracks.[at].Width = width && l.Tracks.[at].Height = height

// Commit a PRESENT, whose slot comes from findPresented. It is worth a proof if it shows
// another context's work for the first time to this one, or if it made the image of this
// context's own SUBMIT. The second kind leaves Proven alone.
let publish (l: Ledger) (c: Change) (slot: int) : unit =
    let at = findNamed l c
    let t = l.Tracks.[at]
    if t.Shows = 0 then
        l.Leases.[slot].Published <- true
        t.Shows <- c.Fresh
        c.Shown <- c.Fresh
        c.Fresh <- 0
    let worthy =
        if t.Producer = c.InContext then c.Shown <> 0 && t.Submitted
        else (t.Proven &&& userBit l c.InContext) = 0UL
    if t.Serial <> 0 && worthy then c.Proof <- at
