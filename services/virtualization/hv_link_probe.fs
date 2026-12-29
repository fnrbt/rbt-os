module HvLinkProbe

// Native regression for HvLink: real nested tables of both vendors, the
// production adapter on each side of the same frames, and ordinary process
// IPC. No vCPU runs. The layout is spelled out here rather than taken from
// HvLinkAbi, so a change to the shared format has to be made twice.
// Run in a spawned proc: record IPC needs a nonzero spawn serial.

let private aperture = 0xC0000000L
let private aperturePages = 512
let private lanePages = 32          // guest half, then host half
let private halfPages = 16
let private slotCount = 16
let private maxSnapshot = 61440

// Offsets in a half. The controls and all slots share its first page.
let private headOffset = 0<bytes>
let private tailOffset = 64<bytes>
let private closedOffset = 192<bytes>
let private slotsOffset = 256<bytes>
let private slotStride = 80<bytes>
let private windowPage = 1

// Offsets in slot 0. The trailer follows the two words of a `plain` frame.
let private tagAt = slotsOffset
let private lengthAt = slotsOffset + 4<bytes>
let private ticketAt = slotsOffset + 8<bytes>
let private reservedAt = slotsOffset + 12<bytes>
let private laneAt = slotsOffset + 36<bytes>
let private laneTicketAt = slotsOffset + 40<bytes>

let private abi = 0x484C50524F424531L

let private check name ok =
    if not ok then
        putS "[HVLINK] "; putS name; putS " FAIL\n"
    ok

// ---- nested tables ------------------------------------------------------------

let private pageGpa page = aperture + int64 page * 4096L
let private sharedPage root page = hvNptHost root (pageGpa page)

let private entryOf (table: KPtr) (at: int64) level =
    kRd64 table (int ((at >>> (12 + 9 * level)) &&& 511L) * 8<bytes>)

// The raw 4 KiB leaf, 0 if any level is absent, or -1 for a large leaf.
let private leafOf (root: KPtr) (at: int64) : int64 =
    let mutable table = root
    let mutable level = 3
    let mutable result = 0L
    let mutable walking = true
    while walking do
        let entry = entryOf table at level
        if level = 0 || not (hvNptPresent entry) then
            result <- entry
            walking <- false
        elif entry &&& 0x80L <> 0L then
            result <- -1L
            walking <- false
        else
            table <- hvNptAddr entry
            level <- level - 1
    result

let private unmapped root =
    let mutable ok = true
    for page = 0 to aperturePages - 1 do
        if leafOf root (pageGpa page) <> 0L then ok <- false
    ok

// The guest may write its own half only, and may execute nothing.
let private permitted vendor root lanes =
    let mutable ok = true
    for page = 0 to aperturePages - 1 do
        let leaf = leafOf root (pageGpa page)
        let writable = page % lanePages < halfPages
        let valid =
            if page >= lanes * lanePages then leaf = 0L
            elif vendor = HV_VMX then
                // R, W, X in bits 0..2; write-back memory type in bits 3..5.
                leaf &&& 0x3FL = (if writable then 0x33L else 0x31L)
            else
                // P, RW, US in bits 0..2; NX in bit 63.
                leaf < 0L && leaf <> -1L && leaf &&& 7L = (if writable then 7L else 5L)
        if not valid then ok <- false
    ok

// As vmCreate leaves it: PML4[0] is present. The test must release its links.
let private withRoot vendor (test: KPtr -> bool) : bool =
    let root = pageAllocK ()
    if kIsNull root then false
    else
        kZero root pageBytes
        let ok = not (kIsNull (hvNptNext vendor root)) && test root
        hvNptFree root
        ok

let private mapping vendor lanes =
    withRoot vendor (fun root ->
        let budget = HvLink.pages lanes
        let create pages count =
            match HvLink.create vendor root pages count with
            | None -> false
            | Some link ->
                HvLink.release link
                true
        if create (budget - 1) lanes || create budget 0 || create 4096 17 || not (unmapped root) then false
        else
            match HvLink.create vendor root budget lanes with
            | None -> false
            | Some first ->
                let mapped = permitted vendor root lanes
                // The slot is taken; the first link must survive the attempt.
                let refused = not (create budget lanes) && permitted vendor root lanes
                HvLink.release first
                let cleared = unmapped root
                HvLink.release first
                let again = cleared && unmapped root
                // A late second release must not touch a successor.
                let successor =
                    match HvLink.create vendor root budget lanes with
                    | None -> false
                    | Some second ->
                        HvLink.release first
                        let kept = permitted vendor root lanes
                        HvLink.release second
                        kept && unmapped root
                mapped && refused && again && successor)

// One foreign page anywhere in the 2 MiB slot is enough to refuse a link.
let private occupied vendor lanes =
    let page = pageAllocK ()
    if kIsNull page then false
    else
        let ok =
            withRoot vendor (fun root ->
                let at = pageGpa (aperturePages - 1)
                if hvNptMap4K vendor root at (paddrOfKva page) <> 1 then false
                else
                    let leaf = leafOf root at
                    match HvLink.create vendor root (HvLink.pages lanes) lanes with
                    | Some link ->
                        HvLink.release link
                        false
                    | None -> leafOf root at = leaf && leafOf root aperture = 0L)
        pageFreeK page
        ok

// ---- both ends ----------------------------------------------------------------

type private Rig = { Root: KPtr; Host: HvLink.Link; Guest: HvLinkGuest.Link }

// The guest end addresses the frames that its own page tables would give it.
let private withRig vendor lanes (test: Rig -> bool) : bool =
    withRoot vendor (fun root ->
        match HvLink.create vendor root (HvLink.pages lanes) lanes with
        | None -> false
        | Some host ->
            let frames : KPtr[] = Array.zeroCreate (lanes * lanePages)
            let mutable complete = true
            for i = 0 to frames.Length - 1 do
                frames.[i] <- sharedPage root i
                if kIsNull frames.[i] then complete <- false
            let ok =
                if not complete then false
                else
                    let guest = HvLinkGuest.make false frames
                    let passed = test { Root = root; Host = host; Guest = guest }
                    HvLinkGuest.release guest
                    passed
            HvLink.release host
            ok && unmapped root)

let private alive rig =
    let host = HvLink.pump rig.Host
    let guest = HvLinkGuest.pump rig.Guest
    host && guest

// One direction of the bootstrap slot, with its sender's snapshot window. Pump
// runs the receiving end only.
type private Way =
    { Send: Wire.Frame -> bool; Recv: unit -> Wire.Frame option; Pump: unit -> bool; Window: KPtr }

let private toHost rig =
    { Send = (fun frame -> HvLinkGuest.trySend rig.Guest 1 frame)
      Recv = (fun () -> HvLink.tryRecv rig.Host 1)
      Pump = (fun () -> HvLink.pump rig.Host)
      Window = sharedPage rig.Root windowPage }

let private toGuest rig =
    { Send = (fun frame -> HvLink.trySend rig.Host 1 frame)
      Recv = (fun () -> HvLinkGuest.tryRecv rig.Guest 1)
      Pump = (fun () -> HvLinkGuest.pump rig.Guest)
      Window = sharedPage rig.Root (halfPages + windowPage) }

let private plain id value =
    let frame = Wire.create abi id 2
    Wire.put frame 0 value
    Wire.put frame 1 (~~~value)
    frame

let private matches (frame: Wire.Frame) kind id value =
    Wire.kind frame = kind && Wire.abi frame = abi && Wire.id frame = id && Wire.count frame = 2 &&
    Wire.word frame 0 = value && Wire.word frame 1 = ~~~value

let private isPlain (received: Wire.Frame option) id value =
    match received with
    | None -> false
    | Some frame ->
        let ok = matches frame 0 id value
        WireIpc.discard frame
        ok

let private isEmpty (received: Wire.Frame option) =
    match received with
    | None -> true
    | Some frame ->
        WireIpc.discard frame
        false

// A full ring refuses, loses nothing, and accepts again once drained.
let private backpressure way =
    let mutable sent = 0
    while sent < 4 * slotCount && way.Send (plain (sent + 1) (sent * 257)) do
        sent <- sent + 1
    let mutable ok = sent = slotCount
    for i = 0 to sent - 1 do
        if not (isPlain (way.Recv ()) (i + 1) (i * 257)) then ok <- false
    ok && isEmpty (way.Recv ()) && way.Send (plain -99 5) && isPlain (way.Recv ()) -99 5

// ---- snapshots ----------------------------------------------------------------

let private pattern off = off * 0x01000193 + 0x5A17

let private filled bytes =
    let h = bufAllocTry bytes
    if h <> 0 then
        bufSetLen h bytes
        for i = 0 to bytes / 4 - 1 do bufWr32 h (i * 4) (pattern (i * 4))
    h

let private intact h bytes =
    let mutable ok = bufLen h = bytes
    for i = 0 to bytes / 4 - 1 do
        if ok && bufRd32 h (i * 4) <> pattern (i * 4) then ok <- false
    ok

let private sharing id h =
    let frame = plain id h
    Wire.attachBuffer frame (WireIpc.share h)
    frame

let private received way source bytes =
    match way.Recv () with
    | None -> false
    | Some frame ->
        if not (matches frame 1 21 source) then
            WireIpc.discard frame
            false
        else
            let copy = WireIpc.handle (Wire.buffer frame)
            let whole = copy <> source && intact copy bytes
            // The grant is a private copy, not a view of the shared window.
            kWr32 way.Window 0<bytes> 0
            let kept = whole && intact copy bytes
            WireIpc.discard frame
            // The link has a reference too, and drops it on its next pump.
            way.Pump () && kept && bufValid copy = 0

// bytes is a multiple of 4.
let private snapshot way bytes =
    let source = filled bytes
    if source = 0 then false
    else
        let sent = way.Send (sharing 21 source)
        // There is one window, so a second snapshot waits for the first.
        let refused = sent && not (way.Send (sharing 22 source))
        // The source belongs to the sender again as soon as send returns.
        bufWr32 source 0 0
        let taken = refused && received way source bytes
        bufWr32 source 0 (pattern 0)
        let reused = taken && way.Send (sharing 21 source) && received way source bytes
        let ok = reused && bufRefs source = 1
        bufRelease source
        ok

// Take a snapshot and keep the frame's reference; 0 if none was delivered.
let private takeGrant way source bytes =
    match way.Recv () with
    | None -> 0
    | Some frame ->
        let copy = if Wire.kind frame = 1 then WireIpc.handle (Wire.buffer frame) else 0
        if matches frame 1 21 source && copy <> source && intact copy bytes then
            Wire.detach frame |> ignore
            copy
        else
            WireIpc.discard frame
            0

// A lane has one copy. While its receiver keeps the first grant, which it cannot
// freeze out of the link's accounting, the second waits in the ring. After the
// release the next receive delivers it, without a pump in between.
let private retained way bytes =
    let source = filled bytes
    if source = 0 then false
    else
        let first = if way.Send (sharing 21 source) then takeGrant way source bytes else 0
        let frozen = if first <> 0 then bufFreeze first else noFrozenBuf
        // Consuming the first record freed the window, so the second is accepted.
        let queued = first <> 0 && frozen = noFrozenBuf && way.Send (sharing 21 source)
        let blocked () = isEmpty (way.Recv ()) && not (way.Send (sharing 22 source))
        let withheld = queued && blocked () && way.Pump () && blocked () && intact first bytes
        if frozen <> noFrozenBuf then bufFrozenRelease frozen
        elif first <> 0 then bufRelease first
        let second = if withheld then takeGrant way source bytes else 0
        let replaced = second <> 0 && bufValid first = 0
        if second <> 0 then bufRelease second
        let ok = replaced && way.Pump () && bufValid second = 0 && isEmpty (way.Recv ()) && bufRefs source = 1
        bufRelease source
        ok

// Refused before anything is published, so the link stays up.
let private oversized way =
    let source = filled (maxSnapshot + 4)
    if source = 0 then false
    else
        let refused = not (way.Send (sharing 23 source))
        bufRelease source
        refused && isEmpty (way.Recv ())

let private healthy rig =
    let up = toHost rig
    let down = toGuest rig
    check "backpressure" (backpressure up && backpressure down) &&
    check "snapshot" (snapshot up maxSnapshot && snapshot down 12412) &&
    check "snapshot retained" (retained up maxSnapshot && retained down 12412) &&
    check "snapshot limit" (oversized up && oversized down) &&
    check "bootstrap" (alive rig)

// ---- delegated channel --------------------------------------------------------

// Tx and Rx are the client half, which moves. The server half stays here.
type private Pairs =
    { Tx: SendEndpoint; Requests: RecvEndpoint; Replies: SendEndpoint; Rx: RecvEndpoint }

let private openPairs () =
    let struct (_, tx, requests) = endpointCreate 64
    let struct (_, replies, rx) = endpointCreate 64
    { Tx = tx; Requests = requests; Replies = replies; Rx = rx }

let private opened pairs = pairs.Tx <> 0L<sendendpoint> && pairs.Rx <> 0L<recvendpoint>

let private closeHalves tx rx =
    endpointCloseSend tx |> ignore
    endpointCloseRecv rx |> ignore

// Tickets are never reused, so closing a right that has moved on is harmless.
let private closePairs pairs =
    closeHalves pairs.Tx pairs.Requests
    closeHalves pairs.Replies pairs.Rx

let private moving id pairs =
    let frame = plain id id
    Wire.attachChannel frame (WireIpc.pair<unit> pairs.Tx pairs.Rx)
    frame

let private forward tx frame = WireIpc.trySend tx (endpointReceiverForSend tx) frame

// Pump both ends for a bounded number of turns until rx has a record.
let private relayed rig rx : Wire.Frame option =
    let mutable result = None
    let mutable waiting = true
    let mutable turns = 0
    while waiting && turns < 8 do
        turns <- turns + 1
        if not (alive rig) then waiting <- false
        else
            let length = endpointTryRecv rx
            if length <> -1 then
                waiting <- false
                if length > 0 then result <- WireIpc.receive rx length
    result

// Slot 3 is the only guest-published slot of 3 or 4 lanes, and is now used.
let private exhausted rig =
    let spare = openPairs ()
    let refused =
        opened spare && not (HvLinkGuest.trySend rig.Guest 1 (moving 32 spare)) &&
        // A refused pair still belongs to the sender.
        endpointReceiverForSend spare.Tx > 0 && endpointSenderForRecv spare.Rx > 0
    closePairs spare
    refused && alive rig

let private exchange pairs rig =
    if not (HvLinkGuest.trySend rig.Guest 1 (moving 31 pairs)) then false
    else
        match HvLink.tryRecv rig.Host 1 with
        | None -> false
        | Some frame ->
            if not (matches frame 2 31 31) then
                WireIpc.discard frame
                false
            else
                let struct (tx, rx) = WireIpc.endpoints (Wire.channel<unit> frame)
                let ok =
                    tx <> pairs.Tx && rx <> pairs.Rx &&
                    forward tx (plain 41 0x1234567) && isPlain (relayed rig pairs.Requests) 41 0x1234567 &&
                    forward pairs.Replies (plain -41 -7) && isPlain (relayed rig rx) -41 -7 &&
                    exhausted rig
                closeHalves tx rx
                ok

let private delegated vendor lanes =
    let pairs = openPairs ()
    let passed = opened pairs && withRig vendor lanes (exchange pairs)
    // The guest end owned the client half, so its release must have closed it.
    let retired =
        passed && endpointTryRecv pairs.Requests = ENDPOINT_CLOSED && endpointReceiverForSend pairs.Replies = 0
    closePairs pairs
    retired

// ---- release with a grant in use ----------------------------------------------

// The host end is released while a grant it received is still queued to a
// consumer. cleared tells whether the aperture has left the nested tables.
// Both ends are released on return, on every path.
let private outlived rig (cleared: unit -> bool) bytes =
    let source = filled bytes
    let pairs = openPairs ()
    let copy =
        if source <> 0 && opened pairs && HvLinkGuest.trySend rig.Guest 1 (sharing 21 source) then
            takeGrant (toHost rig) source bytes
        else 0
    let queued = copy <> 0 && forward pairs.Tx (sharing 71 copy)
    if copy <> 0 then bufRelease copy
    if source <> 0 then bufRelease source
    let early = HvLink.drained rig.Host || HvLinkGuest.drained rig.Guest
    // The guest end writes its closures to the shared pages, so it goes first.
    HvLinkGuest.release rig.Guest
    HvLink.release rig.Host
    let released = queued && not early && HvLinkGuest.drained rig.Guest && cleared ()
    // The consumer's reference and the link's, however often drained is asked.
    let held () =
        not (HvLink.drained rig.Host) && not (HvLink.drained rig.Host) &&
        bufRefs copy = 2 && intact copy bytes
    let waiting = released && held ()
    let length = if waiting then endpointTryRecv pairs.Requests else 0
    let delivered = if length > 0 then WireIpc.receive pairs.Requests length else None
    let kept =
        match delivered with
        | None -> false
        | Some frame ->
            let whole =
                matches frame 1 71 copy && WireIpc.handle (Wire.buffer frame) = copy && held () &&
                bufFreeze copy = noFrozenBuf
            HvLink.release rig.Host
            let stable = whole && held ()
            WireIpc.discard frame
            // Only the link's own reference is left, for drained to drop.
            stable && bufRefs copy = 1
    // Drops the grant if it was never received.
    closePairs pairs
    let freed = HvLink.drained rig.Host && bufValid copy = 0
    let settled = HvLink.drained rig.Host && HvLink.drained rig.Host
    kept && freed && settled && cleared ()

// ---- hostile guest ------------------------------------------------------------

// A valid record from the production guest, with one shared word replaced
// before the host looks at it. Everything else about the record is good.
type private Defect = { Name: string; Kind: int; At: int<bytes>; Value: int }

let private defect name kind at value = { Name = name; Kind = kind; At = at; Value = value }

let private generation = 1 <<< 16

// Built per call, so no managed global is shared between process heaps.
let private defects () =
    [| defect "head jump" 0 headOffset (slotCount + 1)
       defect "head negative" 0 headOffset -1
       defect "head minimum" 0 headOffset (1 <<< 31)
       defect "tail ahead" 0 tailOffset 1
       defect "tail negative" 0 tailOffset (-1 - slotCount)
       defect "kind unknown" 0 tagAt 3
       defect "kind negative" 0 tagAt -1
       defect "length short" 0 lengthAt 8
       defect "length unaligned" 0 lengthAt 18
       defect "length long" 0 lengthAt 68
       defect "length huge" 0 lengthAt 0x7FFFFFFC
       defect "length negative" 0 lengthAt -4
       defect "plain ticket" 0 ticketAt 1
       defect "plain reserved" 0 reservedAt 1
       defect "snapshot ticket" 1 ticketAt 0
       defect "snapshot empty" 1 reservedAt 0
       defect "snapshot long" 1 reservedAt (maxSnapshot + 1)
       defect "snapshot negative" 1 reservedAt -1
       defect "channel ticket" 2 ticketAt 0
       defect "channel reserved" 2 reservedAt 1
       defect "channel host slot" 2 laneAt (2 ||| generation)
       defect "channel bootstrap" 2 laneAt (1 ||| generation)
       defect "channel slot zero" 2 laneAt generation
       defect "channel slot range" 2 laneAt (5 ||| generation)
       defect "channel old generation" 2 laneAt 3
       defect "channel new generation" 2 laneAt (3 ||| (2 * generation))
       defect "channel ticket copy" 2 laneTicketAt 0 |]

// Publish one valid record. The guest end is not pumped afterwards, so the
// endpoints behind a moved channel can be closed at once.
let private publish rig kind =
    if kind = 0 then HvLinkGuest.trySend rig.Guest 1 (plain 51 51)
    elif kind = 1 then
        let source = filled 100
        if source = 0 then false
        else
            let sent = HvLinkGuest.trySend rig.Guest 1 (sharing 51 source)
            bufRelease source
            sent
    else
        let pairs = openPairs ()
        let sent = opened pairs && HvLinkGuest.trySend rig.Guest 1 (moving 51 pairs)
        closePairs pairs
        sent

// Nothing is delivered, and the bootstrap slot is closed for good.
let private condemned rig =
    isEmpty (HvLink.tryRecv rig.Host 1) && not (HvLink.pump rig.Host) &&
    not (HvLink.trySend rig.Host 1 (plain 52 52)) && isEmpty (HvLink.tryRecv rig.Host 1) &&
    kRd32 (sharedPage rig.Root halfPages) closedOffset <> 0

let private corrupted (d: Defect) rig =
    if not (publish rig d.Kind) then false
    else
        kWr32 (sharedPage rig.Root 0) d.At d.Value
        cpuMfence ()
        condemned rig

let private consumed rig kind =
    if not (publish rig kind) then false
    else
        match HvLink.tryRecv rig.Host 1 with
        | None -> false
        | Some frame ->
            let ok = Wire.kind frame = kind
            WireIpc.discard frame
            ok

// The same record again in the next slot, after the host dropped the first.
// The host pumps in between, so that a snapshot's credit is free again and the
// replay is refused for its ticket, not merely withheld.
let private replayed kind rig =
    if not (consumed rig kind && HvLink.pump rig.Host) then false
    else
        let control = sharedPage rig.Root 0
        kCopy (kAdd control (slotsOffset + slotStride)) (kAdd control slotsOffset) slotStride
        cpuMfence ()
        kWr32 control headOffset 2
        cpuMfence ()
        condemned rig

let private rewound rig =
    if not (consumed rig 0) then false
    else
        kWr32 (sharedPage rig.Root 0) headOffset 0
        cpuMfence ()
        condemned rig

let private hostile vendor lanes =
    let cases = defects ()
    let mutable ok = true
    for i = 0 to cases.Length - 1 do
        let d = cases.[i]
        if not (check d.Name (withRig vendor lanes (corrupted d))) then ok <- false
    let snapshotReplay = check "snapshot replay" (withRig vendor lanes (replayed 1))
    let channelReplay = check "channel replay" (withRig vendor lanes (replayed 2))
    let headRewind = check "head rewind" (withRig vendor lanes rewound)
    ok && snapshotReplay && channelReplay && headRewind

// ---- bulk aperture (opt-in) ---------------------------------------------------

// Eight more 2 MiB slots directly above the link: guest TX, then host TX.
let private bulkFrames = 4096
let private tableCount = 9          // the link's own page table, then the bulk ones
let private bulkHeld = 2            // large snapshots a receiver can hold at once
let private bulkSent = bulkHeld + 2 // then one withheld in the window, and one refused
let private bulkBytes = maxSnapshot + 1236 // one partial page more than a lane window

// Foreign pages directly below and directly above everything the link maps.
let private guardCount = 2
let private guardGpa index = pageGpa (if index = 0 then -1 else tableCount * aperturePages)
let private guardWord index = 0x5AFE6A7D00000001L + int64 index

let private mapGuards root (guards: KPtr[]) =
    let mutable ok = true
    for i = 0 to guardCount - 1 do
        kWr64 guards.[i] 0<bytes> (guardWord i)
        kWr64 guards.[i] 4088<bytes> (guardWord i)
        if hvNptMap4K HV_VMX root (guardGpa i) (paddrOfKva guards.[i]) <> 1 then ok <- false
    ok

let private guarded root (guards: KPtr[]) =
    let mutable ok = true
    for i = 0 to guardCount - 1 do
        if leafOf root (guardGpa i) <> hvNptLeaf4K HV_VMX (paddrOfKva guards.[i]) ||
           kRd64 guards.[i] 0<bytes> <> guardWord i || kRd64 guards.[i] 4088<bytes> <> guardWord i then ok <- false
    ok

// Whether all nine directory entries name a table, or all nine are zero. The
// upper guard shares their page directory, so the directory always exists.
let private tablesAre present root =
    let top = entryOf root aperture 3
    let upper = if hvNptPresent top then entryOf (hvNptAddr top) aperture 2 else 0L
    let mutable ok = hvNptPresent upper
    if ok then
        let directory = hvNptAddr upper
        for i = 0 to tableCount - 1 do
            let entry = entryOf directory (pageGpa (i * aperturePages)) 1
            let valid = if present then hvNptPresent entry && entry &&& 0x80L = 0L else entry = 0L
            if not valid then ok <- false
    ok

// The guest may write the first 8 MiB only, and may execute nothing.
let private bulkPermitted root =
    let mutable ok = true
    for i = 0 to bulkFrames - 1 do
        let access = if i < bulkFrames / 2 then 0x33L else 0x31L
        if leafOf root (pageGpa (aperturePages + i)) &&& 0x3FL <> access then ok <- false
    ok

// Every word differs between snapshots, so a reused window cannot go unnoticed.
let private bulkWord salt off = pattern off ^^^ ((salt + 1) * 0x10001)

let private bulkFilled salt =
    let h = bufAllocTry bulkBytes
    if h <> 0 then
        bufSetLen h bulkBytes
        for i = 0 to bulkBytes / 4 - 1 do bufWr32 h (i * 4) (bulkWord salt (i * 4))
    h

let private bulkIntact h salt =
    let mutable ok = bufLen h = bulkBytes
    for i = 0 to bulkBytes / 4 - 1 do
        if ok && bufRd32 h (i * 4) <> bulkWord salt (i * 4) then ok <- false
    ok

// Pump both ends for a bounded number of turns until step succeeds.
let private soon rig (step: unit -> bool) =
    let mutable reached = false
    let mutable up = true
    let mutable turns = 0
    while up && not reached && turns < 8 do
        turns <- turns + 1
        up <- alive rig
        if up then reached <- step ()
    reached

// Four snapshots one way. Copy-in frees the window, so the third is accepted
// while two grants are held, but it stays there undelivered and holds back the
// fourth. Received grants are kept as real references. seen outlives the link
// for the last check.
let private bulkWay rig way first (seen: int[]) =
    let sources : int[] = Array.zeroCreate bulkSent
    let held : int[] = Array.zeroCreate bulkSent
    let mutable ready = true
    for i = 0 to bulkSent - 1 do
        sources.[i] <- bulkFilled (first + i)
        if sources.[i] = 0 then ready <- false
    let post i = way.Send (sharing (61 + first + i) sources.[i])
    let take i =
        match way.Recv () with
        | None -> false
        | Some frame ->
            if not (matches frame 1 (61 + first + i) sources.[i]) then
                WireIpc.discard frame
                false
            else
                // The frame's reference is ours from here on.
                let grant = WireIpc.handle (Wire.buffer frame)
                Wire.detach frame |> ignore
                held.[i] <- grant
                seen.[first + i] <- grant
                grant <> sources.[i] && bulkIntact grant (first + i)
    let stable i = bulkIntact held.[i] (first + i)
    let drop i =
        if held.[i] <> 0 then
            bufRelease held.[i]
            held.[i] <- 0
    let both = ready && post 0 && take 0 && post 1 && take 1 && stable 0
    let blocked () = isEmpty (way.Recv ()) && not (post 3)
    // Pumping must not deliver the third while both grants are still held.
    let withheld = both && post 2 && blocked () && alive rig && blocked () && stable 0 && stable 1
    if withheld then drop 0
    // The release alone does not free the window; receiving the third does.
    // The third is never sent again.
    let delivered = withheld && alive rig && not (post 3) && soon rig (fun () -> take 2) && stable 1
    let resumed = delivered && soon rig (fun () -> post 3) && isEmpty (way.Recv ()) && stable 1 && stable 2
    if resumed then drop 1
    let finished = resumed && soon rig (fun () -> take 3) && stable 2
    for i = 0 to bulkSent - 1 do drop i
    let mutable settled = finished
    for turn = 1 to 8 do
        if settled then settled <- alive rig
    for i = 0 to bulkSent - 1 do
        if sources.[i] <> 0 then
            if bufRefs sources.[i] <> 1 then settled <- false
            bufRelease sources.[i]
    settled

let private bulkExchange root host lanes seen =
    // Each frame is looked up by its own GPA: neighbours need not be adjacent.
    let frames : KPtr[] = Array.zeroCreate (lanes * lanePages)
    let bulk : KPtr[] = Array.zeroCreate bulkFrames
    let mutable complete = true
    for i = 0 to frames.Length - 1 do
        frames.[i] <- sharedPage root i
        if kIsNull frames.[i] then complete <- false
    for i = 0 to bulkFrames - 1 do
        bulk.[i] <- sharedPage root (aperturePages + i)
        if kIsNull bulk.[i] then complete <- false
    if not (check "bulk frames" complete) then false
    else
        let guest = HvLinkGuest.makeWithBulk false frames bulk
        let rig = { Root = root; Host = host; Guest = guest }
        let ok =
            check "bulk to host" (bulkWay rig (toHost rig) 0 seen) &&
            check "bulk to guest" (bulkWay rig (toGuest rig) bulkSent seen) &&
            check "bulk grant outlives link" (outlived rig (fun () -> tablesAre false root) bulkBytes)
        HvLinkGuest.release guest
        ok

let private bulkRefused root budget lanes =
    match HvLink.createBulk HV_VMX root budget lanes with
    | None -> true
    | Some link ->
        HvLink.release link
        false

let private bulkLinked lanes guards seen root =
    let budget = HvLink.bulkPages lanes
    let refused =
        mapGuards root guards && budget >= HvLink.pages lanes + bulkFrames + tableCount - 1 &&
        bulkRefused root (budget - 1) lanes && tablesAre false root && guarded root guards
    if not (check "bulk budget" refused) then false
    else
        match HvLink.createBulk HV_VMX root budget lanes with
        | None -> check "bulk create" false
        | Some host ->
            let mapped =
                check "bulk mapping"
                    (tablesAre true root && permitted HV_VMX root lanes && bulkPermitted root && guarded root guards)
            let passed = mapped && bulkExchange root host lanes seen
            HvLink.release host
            let cleared = check "bulk teardown" (tablesAre false root && guarded root guards)
            passed && cleared

let private runBulk lanes =
    let guards : KPtr[] = Array.zeroCreate guardCount
    let seen : int[] = Array.zeroCreate (2 * bulkSent)
    let mutable allocated = true
    for i = 0 to guardCount - 1 do
        guards.[i] <- pageAllocK ()
        if kIsNull guards.[i] then allocated <- false
    let passed = allocated && withRoot HV_VMX (bulkLinked lanes guards seen)
    for i = 0 to guardCount - 1 do
        if not (kIsNull guards.[i]) then pageFreeK guards.[i]
    // With both ends released, no delivered grant may have a reference left.
    let mutable retired = true
    for i = 0 to seen.Length - 1 do
        if bufValid seen.[i] <> 0 then retired <- false
    let ok = check "bulk grants" retired && passed
    putS (if ok then "[HVLINK] EPT bulk PASS\n" else "[HVLINK] EPT bulk FAIL\n")
    ok

// ---- entry --------------------------------------------------------------------

let private runVendor name vendor lanes =
    let mapped = check "mapping" (mapping vendor lanes)
    let refused = check "occupied slot" (occupied vendor lanes)
    let exchanged = check "exchange" (withRig vendor lanes healthy)
    let moved = check "delegated channel" (delegated vendor lanes)
    let survived =
        check "grant outlives link"
            (withRig vendor lanes (fun rig -> outlived rig (fun () -> unmapped rig.Root) maxSnapshot))
    let contained = hostile vendor lanes
    let ok = mapped && refused && exchanged && moved && survived && contained
    putS "[HVLINK] "; putS name
    putS (if ok then " PASS\n" else " FAIL\n")
    ok

/// Both table formats are plain memory here, so either runs on any host CPU.
/// Every resource is released on every path. True when all checks passed.
/// The bulk aperture is tested too if opt/rbt-os/env-link-bulk is present.
let run () : bool =
    if not (check "spawned proc" (bufMe () > 0)) then false
    else
        let vmx = runVendor "EPT" HV_VMX 3
        let svm = runVendor "NPT" HV_SVM 4
        let bulk = fwcfgFind "opt/rbt-os/env-link-bulk" = 0 || runBulk 3
        vmx && svm && bulk
