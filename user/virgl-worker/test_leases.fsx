// dotnet fsi user/virgl-worker/test_leases.fsx
// Runs the broker's own lease and attachment rules, leases.fs, and the admission rules that
// it shares with the translator, admission.fs. The images, the lane and the ring stay in
// server.fs and are not tested here.
#load "admission.fs"
#load "leases.fs"

open VirglLeases

let ensure label condition = if not condition then failwith label
let same label expected actual = if actual <> expected then failwithf "%s: expected %A, got %A" label expected actual

let unattached = "reply does not match the attached resources"
let stillValid = "worker released a lease that is still valid"

// --- requests -----------------------------------------------------------------

let accepts label l c targets = same label "" (applyChange l c targets)
let faults label reason l c targets = same label reason (applyChange l c targets)

let openContext l context = accepts "open" l (newChange opOpen context 0u 0u) 0UL

let attachment context id generation =
    let c = newChange opAttach context id generation
    c.InWidth <- 640
    c.InHeight <- 480
    c

let attach l context id generation = accepts "attach" l (attachment context id generation) 0UL
let import l context id generation = accepts "import" l (newChange opImport context id generation) 0UL

/// A request whose last frame completed with this lane serial.
let rendered op context id generation serial =
    let c = newChange op context id generation
    c.Completed <- serial
    c

/// Release one lease that the request may end.
let releases label l c id = ensure (label + ": release refused") (releaseLease l c id >= 0)
let refusesRelease label l c id =
    let retiring = c.Retiring
    same (label + ": release") -1 (releaseLease l c id)
    same (label + ": retiring") retiring c.Retiring

/// First PRESENT of the contents, which makes one new image. Returns the settled request.
let presentNew l context id generation serial =
    let c = rendered opPresent context id generation serial
    let slot = addLease l c
    ensure "present: no lease" (slot >= 0)
    let lease = c.Fresh
    same "present: published too early" -1 (findPublished l lease)
    accepts "present" l c 0UL
    same "present: slot" slot (findPresented l c lease)
    ensure "present: size" (hasSize l c 640 480)
    publish l c slot
    same "present: shown" lease c.Shown
    same "present: fresh" 0 c.Fresh
    same "present: published" slot (findPublished l lease)
    c

/// The same, but returns only the lease of the image.
let present l context id generation serial = (presentNew l context id generation serial).Shown

/// A PRESENT that renders nothing and names the lease that is already published.
let presentCached label l context id generation lease =
    let c = newChange opPresent context id generation
    accepts label l c 0UL
    let slot = findPresented l c lease
    same (label + ": slot") (findPublished l lease) slot
    ensure (label + ": not live") (slot >= 0)
    ensure (label + ": size") (hasSize l c 640 480)
    publish l c slot
    same (label + ": shown") 0 c.Shown
    c

/// Contexts 1 and 2 share resource 7, which context 1 has rendered and presented.
let shared () =
    let l = newLedger ()
    openContext l 1u
    openContext l 2u
    attach l 1u 7u 1u
    import l 2u 7u 1u
    let c = rendered opSubmit 1u 0u 0u 11
    accepts "shared: submit" l c (addTarget l c 0UL 7u 1u)
    l, present l 1u 7u 1u 12

// --- attachments --------------------------------------------------------------

let testAttachments () =
    let l = newLedger ()
    openContext l 1u
    openContext l 2u
    faults "attach by a closed context" unattached l (attachment 3u 7u 1u) 0UL
    faults "generation 0" unattached l (attachment 1u 7u 0u) 0UL
    attach l 1u 7u 5u
    faults "attach of an attached resource" unattached l (attachment 2u 7u 6u) 0UL
    faults "same generation" unattached l (attachment 1u 8u 5u) 0UL
    faults "older generation" unattached l (attachment 1u 8u 4u) 0UL
    // A fault does not use up a generation.
    attach l 1u 8u 6u

    faults "import of another generation" unattached l (newChange opImport 2u 7u 6u) 0UL
    faults "import of an unknown resource" unattached l (newChange opImport 2u 9u 5u) 0UL
    faults "import by a closed context" unattached l (newChange opImport 3u 7u 5u) 0UL
    faults "import by the producer" unattached l (newChange opImport 1u 7u 5u) 0UL
    faults "import that rendered" unattached l (rendered opImport 2u 7u 5u 3) 0UL
    let c = newChange opImport 2u 7u 5u
    accepts "import" l c 0UL
    ensure "import: mark" c.Imported
    faults "second import" unattached l (newChange opImport 2u 7u 5u) 0UL
    // An import uses the generation of the ATTACH and leaves the last one alone.
    same "last generation" 6u l.LastGeneration

    // The generation outlives its resource, so a new attachment must be newer.
    accepts "detach 8" l (newChange opDetach 1u 8u 6u) 0UL
    faults "import of a detached resource" unattached l (newChange opImport 2u 8u 6u) 0UL
    faults "reused generation" unattached l (attachment 1u 8u 6u) 0UL
    attach l 1u 8u 7u
    faults "detach of the old generation" unattached l (newChange opDetach 1u 8u 6u) 0UL
    faults "detach by another context" unattached l (newChange opDetach 2u 8u 7u) 0UL

let testEpochs () =
    let l, lease = shared ()
    accepts "close 2" l (newChange opClose 2u 0u 0u) 0UL
    let c = newChange opClose 1u 0u 0u
    releases "last close" l c lease
    accepts "last close" l c 0UL
    same "open contexts" 0 l.OpenContexts
    faults "close of a closed context" unattached l (newChange opClose 1u 0u 0u) 0UL
    // Generations start again with the epoch. Lease numbers never do.
    openContext l 1u
    attach l 1u 7u 1u
    ensure "lease number reused" (present l 1u 7u 1u 20 > lease)

let testBounds () =
    let l = newLedger ()
    for context in 1u .. uint32 maxContexts do openContext l context
    faults "too many contexts" unattached l (newChange opOpen 65u 0u 0u) 0UL
    same "open contexts" maxContexts l.OpenContexts
    for id in 1u .. uint32 maxTracks do attach l 64u id id
    faults "too many resources" unattached l (attachment 64u 65u 65u) 0UL
    // The last bit of both masks.
    let submit = rendered opSubmit 64u 0u 0u 1
    let mutable targets = 0UL
    for id in 1u .. uint32 maxTracks do targets <- addTarget l submit targets id id
    same "all targets" System.UInt64.MaxValue targets
    same "one more target" 0UL (addTarget l submit targets 64u 64u)
    accepts "submit to all" l submit targets
    for id in 1u .. uint32 maxLeases do present l 64u id id 2 |> ignore
    let c = rendered opPresent 64u 1u 1u 3
    same "too many leases" -1 (addLease l c)
    same "no lease made" 0 c.Fresh

    let last = newLedger ()
    openContext last 1u
    attach last 1u 7u 1u
    last.LastLease <- System.Int32.MaxValue
    same "lease numbers used up" -1 (addLease last (rendered opPresent 1u 7u 1u 1))

// --- PRESENT ------------------------------------------------------------------

let testCachedPresent () =
    let l, lease = shared ()
    let own = presentCached "producer" l 1u 7u 1u lease
    same "producer: proof" -1 own.Proof
    let c = presentCached "consumer" l 2u 7u 1u lease
    ensure "consumer: proof" (c.Proof >= 0)
    let t = l.Tracks.[c.Proof]
    same "provenance" (1u, 11, lease) (t.Producer, t.Serial, t.Shows)

    // The lease and its provenance survive the producer, whether it detaches or closes.
    for op, id, generation in [ opDetach, 7u, 1u; opClose, 0u, 0u ] do
        let l, lease = shared ()
        let leave = newChange op 1u id generation
        refusesRelease "surviving peer" l leave lease
        accepts "producer leaves" l leave 0UL
        let c = presentCached "surviving peer" l 2u 7u 1u lease
        let t = l.Tracks.[c.Proof]
        same "surviving provenance" (1u, 11) (t.Producer, t.Serial)
        faults "present by the producer" unattached l (newChange opPresent 1u 7u 1u) 0UL
        same "producer has no lease" -1 (findPresented l (newChange opPresent 1u 7u 1u) lease)

/// Which PRESENT proves a context's own work, and which another's. server.fs prints a local
/// line if the producer is the presenter, and a share line if not.
let testProofs () =
    let l = newLedger ()
    openContext l 1u
    openContext l 2u
    attach l 1u 7u 1u
    let shown = ref 0 // the lease that the next change has to end
    let change label (c: Change) targets =
        if shown.Value <> 0 then releases label l c shown.Value
        accepts label l c targets
    let submit label context serial =
        let c = rendered opSubmit context 0u 0u serial
        change label c (addTarget l c 0UL 7u 1u)
    let show context serial =
        let c = presentNew l context 7u 1u serial
        shown.Value <- c.Shown
        c

    same "empty: proof" -1 (show 1u 10).Proof
    change "write" (rendered opWrite 1u 7u 1u 11) 0UL
    same "own write: proof" -1 (show 1u 12).Proof
    submit "submit without a frame" 1u 0
    same "no serial: proof" -1 (show 1u 13).Proof

    submit "own submit" 1u 14
    let c = show 1u 15
    ensure "own submit: proof" (c.Proof >= 0)
    let t = l.Tracks.[c.Proof]
    same "own provenance" (1u, 14, shown.Value) (t.Producer, t.Serial, t.Shows)
    same "own proof used a share" 0UL t.Proven
    same "repeated: proof" -1 (presentCached "repeated" l 1u 7u 1u shown.Value).Proof

    // A share needs no new image, and its proof does not use up a local one.
    import l 2u 7u 1u
    ensure "share: proof" ((presentCached "share" l 2u 7u 1u shown.Value).Proof >= 0)
    t.Proven <- userBit l 1u ||| userBit l 2u // as server.fs does for each share it logs
    same "share again: proof" -1 (presentCached "share again" l 2u 7u 1u shown.Value).Proof
    submit "next submit" 1u 16
    ensure "next submit: proof" ((show 1u 17).Proof >= 0)

    // The image is the consumer's, so the producer only repeats it.
    submit "submit for the peer" 1u 18
    t.Proven <- 0UL
    ensure "peer's image: proof" ((show 2u 19).Proof >= 0)
    same "producer after its peer: proof" -1 (presentCached "after its peer" l 1u 7u 1u shown.Value).Proof

    // Bytes written over a draw end its proof, and so does the end of the resource.
    change "write over a draw" (rendered opWrite 1u 7u 1u 20) 0UL
    same "write over a draw: proof" -1 (show 1u 21).Proof
    submit "last submit" 1u 22
    accepts "detach 2" l (newChange opDetach 2u 7u 1u) 0UL
    accepts "detach 1" l (newChange opDetach 1u 7u 1u) 0UL
    attach l 1u 7u 2u
    same "same slot" 7u t.Id
    same "new lifetime: proof" -1 (presentNew l 1u 7u 2u 23).Proof

let testWrongPresents () =
    let l, lease = shared ()
    attach l 1u 8u 2u
    let other = present l 1u 8u 2u 13
    let request = newChange opPresent 2u 7u 1u
    same "lease of another resource" -1 (findPresented l request other)
    same "lease 0" -1 (findPresented l request 0)
    same "negative lease" -1 (findPresented l request -1)
    same "unknown lease" -1 (findPresented l request 99)
    ensure "wrong width" (not (hasSize l request 641 480))
    ensure "wrong height" (not (hasSize l request 640 479))
    ensure "swapped size" (not (hasSize l request 480 640))
    same "cached lease after a render" -1 (findPresented l (rendered opPresent 2u 7u 1u 14) lease)
    same "not a PRESENT" -1 (findPresented l (newChange opRead 2u 7u 1u) lease)
    for context, id, generation in [ 2u, 8u, 2u; 2u, 7u, 2u; 3u, 7u, 1u ] do
        let c = newChange opPresent context id generation
        faults "present without the attachment" unattached l c 0UL
        same "lease without the attachment" -1 (findPresented l c lease)
        ensure "size without the attachment" (not (hasSize l c 640 480))

    // A new image cannot replace a lease that is still valid.
    let c = rendered opPresent 2u 7u 1u 15
    ensure "second image" (addLease l c >= 0)
    same "second image: new lease" -1 (findPresented l c c.Fresh)
    same "second image: old lease" -1 (findPresented l c lease)

    // Without a published lease, only the image of this very request will do.
    attach l 1u 9u 3u
    let c = newChange opPresent 1u 9u 3u
    same "no image" -1 (findPresented l c lease)
    same "no image, lease 0" -1 (findPresented l c 0)
    ensure "first image" (addLease l c >= 0)
    same "lease of another image" -1 (findPresented l c lease)
    ensure "one image at a time" (not (acceptsImage c))
    same "one lease at a time" -1 (addLease l c)
    ensure "image of a SUBMIT" (not (acceptsImage (newChange opSubmit 1u 0u 0u)))

let testRollback () =
    // A refused PRESENT gives its image back, and the next one starts afresh.
    let l = newLedger ()
    openContext l 1u
    attach l 1u 7u 1u
    let c = rendered opPresent 1u 7u 1u 5
    let slot = addLease l c
    let lease = c.Fresh
    ensure "image kept by a refusal" (not (untouched c))
    same "rollback" slot (releaseLease l c lease)
    ensure "rolled back" (untouched c)
    refusesRelease "second rollback" l c lease
    same "never published" -1 (findPublished l lease)
    ensure "lease number reused" (present l 1u 7u 1u 6 > lease)

    // A refusal cannot take back the release of a published lease.
    let l, lease = shared ()
    let c = newChange opSubmit 2u 0u 0u
    ensure "nothing released" (untouched c)
    releases "refused submit" l c lease
    ensure "published lease released by a refusal" (not (untouched c))

// --- releases -----------------------------------------------------------------

let testSubmit () =
    let l, lease = shared ()
    attach l 1u 8u 2u
    let c = rendered opSubmit 2u 0u 0u 21
    let targets = addTarget l c 0UL 7u 1u
    ensure "target" (targets <> 0UL)
    same "same target twice" 0UL (addTarget l c targets 7u 1u)
    same "target of another generation" 0UL (addTarget l c targets 7u 2u)
    same "target of another context" 0UL (addTarget l c targets 8u 2u)
    same "unknown target" 0UL (addTarget l c targets 9u 1u)
    same "target of a closed context" 0UL (addTarget l (newChange opSubmit 3u 0u 0u) 0UL 7u 1u)

    refusesRelease "lease 0" l c 0
    refusesRelease "unknown lease" l c 99
    releases "submit" l c lease
    refusesRelease "second release" l c lease
    same "released lease" -1 (findPublished l lease)
    accepts "submit" l c targets
    ensure "submit: settled" (untouched c)
    // The consumer is now the producer, and its new image is another lease.
    let next = present l 1u 7u 1u 22
    ensure "new lease" (next > lease)
    let c = newChange opPresent 1u 7u 1u
    same "stale lease" -1 (findPresented l c lease)
    let c = presentCached "new contents" l 1u 7u 1u next
    same "new provenance" (2u, 21) (l.Tracks.[c.Proof].Producer, l.Tracks.[c.Proof].Serial)

    // The lease of a target must go, and no other lease may.
    let l, _ = shared ()
    let c = newChange opSubmit 1u 0u 0u
    faults "target with a live lease" unattached l c (addTarget l c 0UL 7u 1u)
    let l, lease = shared ()
    let c = newChange opSubmit 1u 0u 0u
    releases "no target" l c lease
    faults "release without a target" stillValid l c 0UL

    // A lease of a resource that this context has not attached is out of reach.
    let l, _ = shared ()
    attach l 1u 8u 2u
    let other = present l 1u 8u 2u 30
    refusesRelease "submit of another context" l (newChange opSubmit 2u 0u 0u) other

let testWrite () =
    let l, lease = shared ()
    attach l 1u 8u 2u
    refusesRelease "write to another resource" l (newChange opWrite 1u 8u 2u) lease
    refusesRelease "write to another generation" l (newChange opWrite 1u 7u 2u) lease
    refusesRelease "write by a closed context" l (newChange opWrite 3u 7u 1u) lease
    for op in [ opAttach; opRead; opPresent; opImport ] do
        refusesRelease "request that changes nothing" l (newChange op 1u 7u 1u) lease
    let c = rendered opWrite 2u 7u 1u 23
    releases "write" l c lease
    accepts "write" l c 0UL
    ensure "write: settled" (untouched c)
    let l, _ = shared ()
    faults "write under a live lease" unattached l (newChange opWrite 2u 7u 1u) 0UL
    faults "write without the attachment" unattached l (newChange opWrite 3u 7u 1u) 0UL

let testLastUser () =
    for op, id, generation in [ opDetach, 7u, 1u; opClose, 0u, 0u ] do
        // Both contexts leave, the producer first. Only the second one ends the lease.
        let l, lease = shared ()
        accepts "producer leaves" l (newChange op 1u id generation) 0UL
        let c = newChange op 2u id generation
        releases "last user" l c lease
        refusesRelease "last user, again" l c lease
        accepts "last user" l c 0UL
        ensure "last user: settled" (untouched c)
        same "lease ended" -1 (findPublished l lease)
        same "present after the end" -1 (findPresented l (newChange opPresent 2u 7u 1u) lease)

        let l, _ = shared ()
        accepts "producer leaves" l (newChange op 1u id generation) 0UL
        faults "last user without a release" unattached l (newChange op 2u id generation) 0UL

    // The end of the lane clears every lease, which does not count as a release.
    let l, lease = shared ()
    accepts "close 1" l (newChange opClose 1u 0u 0u) 0UL
    clearLeases l
    same "cleared" -1 (findPublished l lease)
    let c = newChange opClose 2u 0u 0u
    refusesRelease "release after the lane" l c lease
    faults "lane closed before the release" unattached l c 0UL

    // Every published lease must go, not just one of them.
    let l, lease = shared ()
    attach l 2u 8u 2u
    let other = present l 2u 8u 2u 40
    accepts "close 1" l (newChange opClose 1u 0u 0u) 0UL
    let c = newChange opClose 2u 0u 0u
    releases "first of two" l c lease
    releases "second of two" l c other
    accepts "close with two leases" l c 0UL
    let l, lease = shared ()
    attach l 2u 8u 2u
    present l 2u 8u 2u 40 |> ignore
    accepts "close 1" l (newChange opClose 1u 0u 0u) 0UL
    let c = newChange opClose 2u 0u 0u
    releases "one of two" l c lease
    faults "close with a lease left" unattached l c 0UL

// --- admission ----------------------------------------------------------------
// The expected numbers are the wire's, not the module's names for them.

let testReady () =
    ensure "READY v3" (VirglAdmission.isReady 6u 0u 0u 3u 0)
    // What the translator sends is what the broker accepts.
    ensure "own READY" (VirglAdmission.isReady VirglAdmission.readyTag 0u 0u VirglAdmission.protocolVersion 0)
    for value in [ 0u; 1u; 2u; 4u; 5u; 0x103u; 0x203u; 0x10003u; 0x80000003u; System.UInt32.MaxValue ] do
        ensure (sprintf "READY value %x" value) (not (VirglAdmission.isReady 6u 0u 0u value 0))
    for tag in [ 0u; 1u; 2u; 3u; 4u; 5u; 7u; 0x106u; 0x10006u ] do
        ensure (sprintf "READY tag %x" tag) (not (VirglAdmission.isReady tag 0u 0u 3u 0))
    for word in [ 1u; 3u; 0x10000u; System.UInt32.MaxValue ] do
        ensure (sprintf "READY epoch %x" word) (not (VirglAdmission.isReady 6u word 0u 3u 0))
        ensure (sprintf "READY serial %x" word) (not (VirglAdmission.isReady 6u 0u word 3u 0))
    for size in [ -1; 1; 4; 4096 ] do
        ensure (sprintf "READY size %d" size) (not (VirglAdmission.isReady 6u 0u 0u 3u size))

let testOpen () =
    for profile, value in [ 0, 0x002u; 1, 0x102u; 2, 0x202u; 3, 0x302u ] do
        same "OPEN answer" value (VirglAdmission.openAnswer profile)
        same "OPEN profile" profile (VirglAdmission.openProfile value 0)
        for size in [ -1; 1; 16 ] do
            same "OPEN with a payload" -1 (VirglAdmission.openProfile value size)
        // Any other single bit makes it invalid: another backend, the shader bit or the high word.
        for bit in 0 .. 31 do
            if bit <> 8 && bit <> 9 then
                same (sprintf "OPEN %x, bit %d" value bit) -1 (VirglAdmission.openProfile (value ^^^ (1u <<< bit)) 0)
    // No other backend passes, with or without a profile.
    for backend in 0u .. 255u do
        if backend <> 2u then
            same (sprintf "OPEN backend %d" backend) -1 (VirglAdmission.openProfile backend 0)
            same (sprintf "OPEN backend %d, profile" backend) -1 (VirglAdmission.openProfile (0x300u ||| backend) 0)
    // The broker cannot encode the shader bit, or anything else that no provider vouches for.
    for profile in [ -1; 4; 5; 6; 7; 0x100; 0x1000000; System.Int32.MinValue ] do
        same (sprintf "no provider's profile %d" profile) 0u (VirglAdmission.openAnswer profile)
    same "answer to an invalid profile" -1 (VirglAdmission.openProfile 0u 0)

testReady ()
testOpen ()
testAttachments ()
testEpochs ()
testBounds ()
testCachedPresent ()
testProofs ()
testWrongPresents ()
testRollback ()
testSubmit ()
testWrite ()
testLastUser ()
printfn "virgl admission and leases: ok"
