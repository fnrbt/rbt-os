// Run through test_env_root.sh: these loads resolve in its temporary directory,
// beside the freshly generated Environment module.
#load "Wire.fs"
#load "Environment.protocol.g.fs"
#load "Launch.fs"
#load "GuestInit.fs"

// System stays unopened: System.Environment would compete with the contract.
open System.Buffers.Binary
open System.Collections.Concurrent
open System.Collections.Generic
open System.Threading

let mutable passed = 0
let mutable failed = 0

let check name ok =
    if ok then passed <- passed + 1
    else
        failed <- failed + 1
        eprintfn "FAIL: %s" name

let checkEq name actual expected =
    if actual = expected then passed <- passed + 1
    else
        failed <- failed + 1
        eprintfn "FAIL: %s (expected=%A, actual=%A)" name expected actual

// Later steps need the value, so its absence ends the group.
let need name value =
    match value with
    | Some v ->
        passed <- passed + 1
        v
    | None -> failwithf "%s: expected Some" name

let role id version rights : Environment.Role = { Id = id; Version = version; Rights = rights }
let budget pages threads children : Launch.Budget = { Pages = pages; Threads = threads; Children = children }
let required r : Launch.Need = { Role = r; Optional = false }
let optional r : Launch.Need = { Role = r; Optional = true }

let workRole = role 1 1 1
let schedRole = role 2 1 1
let roleA = role 16 1 1
let roleB = role 17 1 1

// ---- Records as bytes: abi:i64, id:i32, words:i32[], all little endian ----
// An attachment travels beside the bytes and is never one of the words.
type Packet = { Bytes: byte[]; Moved: Wire.Channel<unit> option }

let pack (frame: Wire.Frame) =
    let bytes : byte[] = Array.zeroCreate (12 + 4 * Wire.count frame)
    BinaryPrimitives.WriteInt64LittleEndian(System.Span<byte>(bytes, 0, 8), Wire.abi frame)
    BinaryPrimitives.WriteInt32LittleEndian(System.Span<byte>(bytes, 8, 4), Wire.id frame)
    for i in 0 .. Wire.count frame - 1 do
        BinaryPrimitives.WriteInt32LittleEndian(System.Span<byte>(bytes, 12 + 4 * i, 4), Wire.word frame i)
    let moved =
        match Wire.kind frame with
        | 0 -> None
        | 2 -> Some (Wire.channel<unit> frame)
        | _ -> failwith "Environment records carry only channels"
    Wire.detach frame |> ignore
    { Bytes = bytes; Moved = moved }

let unpack (packet: Packet) =
    let b = packet.Bytes
    if b.Length < 12 || b.Length > 64 || b.Length % 4 <> 0 then None
    else
        let int32At at = BinaryPrimitives.ReadInt32LittleEndian(System.ReadOnlySpan<byte>(b, at, 4))
        let abi = BinaryPrimitives.ReadInt64LittleEndian(System.ReadOnlySpan<byte>(b, 0, 8))
        let words = (b.Length - 12) / 4
        let frame = Wire.create abi (int32At 8) words
        for i in 0 .. words - 1 do Wire.put frame i (int32At (12 + 4 * i))
        packet.Moved |> Option.iter (fun channel -> Wire.attachChannel frame channel)
        Some frame

// Built without the codec or the packer, so it can disagree with either.
let golden (abi: int64) (words: int list) : byte[] =
    let little size (value: int64) = [ for i in 0 .. size - 1 -> byte (value >>> (8 * i)) ]
    little 8 abi @ List.collect (fun (word: int) -> little 4 (int64 word)) words |> Array.ofList

// ---- Provider side: real endpoints that answer Work until withdrawn ----
let mutable nextTicket = 1000L
let freshChannel () : Wire.Channel<unit> =
    nextTicket <- nextTicket + 2L
    Wire.wrapChannel<unit> nextTicket (nextTicket + 1L)

type Service(role: Environment.Role) =
    let channel = freshChannel ()
    let mutable withdrawals = 0
    member _.Role = role
    member _.Channel = channel
    member _.Withdrawals = withdrawals
    member _.Port : Launch.Port =
        { Role = role; Channel = channel; Withdraw = fun () -> withdrawals <- withdrawals + 1 }
    member _.Answer (packet: Packet) =
        if withdrawals > 0 then None
        else
            unpack packet
            |> Option.bind Environment.WorkCodec.tryDecode
            |> Option.bind Launch.work
            |> Option.map (fun reply -> pack (Environment.WorkCodec.encode reply))

let services = List<Service>()
let service role =
    let s = Service role
    services.Add s
    s
let ports (all: Service list) = [| for s in all -> s.Port |]

let call (channel: Wire.Channel<unit>) (message: Environment.Work) =
    services
    |> Seq.tryFind (fun s -> s.Channel = channel)
    |> Option.bind (fun s -> s.Answer (pack (Environment.WorkCodec.encode message)))
    |> Option.bind unpack
    |> Option.bind Environment.WorkCodec.tryDecode

// ---- Consumer side: knows only what arrived as bytes on its connection ----
type Proc() =
    let held = Dictionary<int, Environment.Role * Wire.Channel<unit>>()
    let log = List<Environment.Bootstrap>()
    let mutable sends = 0
    member val RefuseAt = 0 with get, set
    member val Starts = 0 with get, set
    member val Cancelled = false with get, set
    member val Lingers = false with get, set
    member _.Sends = sends
    member _.Log = List.ofSeq log
    member _.Roles = held.Values |> Seq.map fst |> Set.ofSeq
    member _.Channel (r: Environment.Role) =
        match held.TryGetValue r.Id with
        | true, (actual, channel) when actual = r -> Some channel
        | _ -> None
    member p.Ask (r: Environment.Role) (message: Environment.Work) =
        p.Channel r |> Option.bind (fun channel -> call channel message)
    member p.Accept (frame: Wire.Frame) =
        sends <- sends + 1
        if sends = p.RefuseAt then false
        else
            match unpack (pack frame) |> Option.bind Environment.BootstrapCodec.tryDecode with
            | None -> false
            | Some message ->
                log.Add message
                match message with
                | Environment.Grant (r, channel) -> held.[r.Id] <- (r, channel)
                | Environment.Withdraw r -> held.Remove r.Id |> ignore
                | Environment.Ready -> ()
                true
    member p.Instance : Launch.Instance =
        { Cancel = fun () -> p.Cancelled <- true
          Retired = fun () -> p.Cancelled && not p.Lingers }

let boot (image: Proc) root =
    if Launch.bootstrap root image.Accept then Some image.Instance else None

let launcher isolation startWith : Launch.Launcher<Proc> =
    { Isolation = isolation
      Start = fun image root ->
          image.Starts <- image.Starts + 1
          startWith image root }

let program image isolation needs : Launch.Program<Proc> =
    { Image = image; Needs = Array.ofList needs; MinimumIsolation = isolation }

let user = 1
let start image needs root =
    Launch.launch (launcher user boot) (program image user needs) root

// ---- Generated codecs ----
let testCodecs () =
    let workAbi = Environment.WorkCodec.abi
    let bootAbi = Environment.BootstrapCodec.abi
    check "protocols have distinct ABIs" (workAbi <> bootAbi)

    let work =
        [ Environment.Run 41, [1; 41]
          Environment.Done 42, [2; 42]
          Environment.Quiesce, [3]
          Environment.Stopped, [4]
          Environment.Run System.Int32.MinValue, [1; System.Int32.MinValue]
          Environment.Done (-1), [2; -1] ]
    for message, words in work do
        let packet = pack (Environment.WorkCodec.encode message)
        checkEq (sprintf "%A bytes" message) packet.Bytes (golden workAbi words)
        check (sprintf "%A carries no channel" message) packet.Moved.IsNone
        let decoded = unpack { Bytes = golden workAbi words; Moved = None } |> Option.bind Environment.WorkCodec.tryDecode
        checkEq (sprintf "%A from golden bytes" message) decoded (Some message)

    let channel = freshChannel ()
    let r = role 16 2 5
    let bootstrap =
        [ Environment.Grant (r, channel), [1; 16; 2; 5], Some channel
          Environment.Ready, [2], None
          Environment.Withdraw r, [3; 16; 2; 5], None ]
    for message, words, moved in bootstrap do
        let packet = pack (Environment.BootstrapCodec.encode message)
        checkEq (sprintf "%A bytes" message) packet.Bytes (golden bootAbi words)
        checkEq (sprintf "%A attachment" message) packet.Moved moved
        let decoded = unpack { Bytes = golden bootAbi words; Moved = moved } |> Option.bind Environment.BootstrapCodec.tryDecode
        checkEq (sprintf "%A from golden bytes" message) decoded (Some message)

    let frameOf name abi words moved =
        unpack { Bytes = golden abi words; Moved = moved } |> need (name + " frame")
    let badWork name abi words moved =
        check (name + " rejected") (Environment.WorkCodec.tryDecode (frameOf name abi words moved)).IsNone
    badWork "Run without value" workAbi [1] None
    badWork "Run with extra word" workAbi [1; 41; 0] None
    badWork "Run with channel" workAbi [1; 41] (Some channel)
    badWork "Quiesce with word" workAbi [3; 0] None
    badWork "Stopped with channel" workAbi [4] (Some channel)
    for id in [0; 5; -1; System.Int32.MinValue] do
        badWork (sprintf "Work id %d" id) workAbi [id] None
    badWork "Work with stale ABI" (workAbi ^^^ 1L) [1; 41] None
    badWork "Bootstrap record as Work" bootAbi [3] None

    let badBoot name abi words moved =
        check (name + " rejected") (Environment.BootstrapCodec.tryDecode (frameOf name abi words moved)).IsNone
    badBoot "Grant without channel" bootAbi [1; 16; 1; 1] None
    badBoot "Grant without rights" bootAbi [1; 16; 1] (Some channel)
    badBoot "Grant with extra word" bootAbi [1; 16; 1; 1; 0] (Some channel)
    badBoot "Ready with channel" bootAbi [2] (Some channel)
    badBoot "Ready with word" bootAbi [2; 0] None
    badBoot "Withdraw with channel" bootAbi [3; 16; 1; 1] (Some channel)
    badBoot "Withdraw without rights" bootAbi [3; 16; 1] None
    badBoot "Bootstrap id 4" bootAbi [4] None
    badBoot "Bootstrap with stale ABI" (bootAbi ^^^ 1L) [2] None
    badBoot "Work record as Bootstrap" workAbi [2] None

    let shared = Wire.create bootAbi 1 3
    [16; 1; 1] |> List.iteri (fun i word -> Wire.put shared i word)
    Wire.attachBuffer shared (Wire.wrapBuffer 7)
    check "Grant with a buffer rejected" (Environment.BootstrapCodec.tryDecode shared).IsNone

    checkEq "Run 41 is answered" (Launch.work (Environment.Run 41)) (Some (Environment.Done 42))
    checkEq "Quiesce is answered" (Launch.work Environment.Quiesce) (Some Environment.Stopped)
    checkEq "Done is not a request" (Launch.work (Environment.Done 42)) None
    checkEq "Stopped is not a request" (Launch.work Environment.Stopped) None

// ---- Child and grandchild attenuation ----
let testAttenuation () =
    check "negative budget refused" (Launch.root (budget (-1) 0 0) [||]).IsNone
    check "duplicate role refused"
        (Launch.root (budget 1 0 0) (ports [service roleA; service roleA])).IsNone

    let work, a, wide = service workRole, service roleA, service (role 17 1 3)
    let top = Launch.root (budget 100 4 4) (ports [work; a; wide]) |> need "root"
    checkEq "root budget" (Launch.available top) (budget 100 4 4)

    let refused name amount roles =
        let before = Launch.available top
        check (name + " refused") (Launch.derive top amount (Array.ofList roles)).IsNone
        checkEq (name + " costs nothing") (Launch.available top) before
    refused "unknown role" (budget 1 0 0) [role 99 1 1]
    refused "widened rights" (budget 1 0 0) [role 16 1 3]
    refused "relabelled narrower rights" (budget 1 0 0) [roleB]
    refused "other version" (budget 1 0 0) [role 16 2 1]
    refused "repeated role" (budget 1 0 0) [roleA; roleA]
    refused "partly held roles" (budget 1 0 0) [roleA; role 99 1 1]
    refused "excess pages" (budget 101 0 0) [roleA]
    refused "excess threads" (budget 1 5 0) [roleA]
    refused "excess children" (budget 1 0 5) [roleA]
    refused "negative pages" (budget (-1) 0 0) [roleA]
    refused "negative threads" (budget 1 (-1) 0) [roleA]
    refused "negative children" (budget 1 0 (-1)) [roleA]

    // One slot for the child itself and one for its own descendant.
    let child = Launch.derive top (budget 40 2 1) [| workRole; roleA |] |> need "child"
    checkEq "child carved from root" (Launch.available top) (budget 60 2 2)
    refused "role already moved to a sibling" (budget 1 0 0) [workRole]

    let grandchild = Launch.derive child (budget 10 1 0) [| roleA |] |> need "grandchild"
    checkEq "grandchild carved from child" (Launch.available child) (budget 30 1 0)
    checkEq "grandchild already covered at the root" (Launch.available top) (budget 60 2 2)
    check "child slots exhausted" (Launch.derive child (budget 1 0 0) [||]).IsNone
    check "grandchild has no child slots" (Launch.derive grandchild (budget 1 0 0) [||]).IsNone

    // Narrowing is a separate provider endpoint, not an edited label.
    let narrow = service roleB
    check "wide endpoint withdrawn" (Launch.withdraw top wide.Role)
    check "narrow endpoint granted" (Launch.grant top narrow.Port)
    let sibling = Launch.derive top (budget 10 1 0) [| roleB |] |> need "sibling"

    let inner, outer, side = Proc(), Proc(), Proc()
    start inner [required roleA] grandchild |> need "launch grandchild" |> ignore
    start outer [required workRole; optional roleA] child |> need "launch child" |> ignore
    start side [required roleB] sibling |> need "launch sibling" |> ignore
    checkEq "grandchild environment" inner.Roles (Set.ofList [roleA])
    checkEq "child environment" outer.Roles (Set.ofList [workRole])
    checkEq "sibling environment" side.Roles (Set.ofList [roleB])
    checkEq "grandchild has the exact channel" (inner.Channel roleA) (Some a.Channel)
    checkEq "child has the exact channel" (outer.Channel workRole) (Some work.Channel)
    checkEq "sibling has only the narrow channel" (side.Channel roleB) (Some narrow.Channel)
    checkEq "child runs work" (outer.Ask workRole (Environment.Run 41)) (Some (Environment.Done 42))
    checkEq "child quiesces work" (outer.Ask workRole Environment.Quiesce) (Some Environment.Stopped)

    Launch.revoke child
    check "revoked child inactive" (not (Launch.active child))
    check "revocation reaches grandchild" (not (Launch.active grandchild))
    check "both instances cancelled" (outer.Cancelled && inner.Cancelled)
    checkEq "both endpoints withdrawn once" (work.Withdrawals, a.Withdrawals) (1, 1)
    checkEq "stale child channel is dead" (call work.Channel (Environment.Run 41)) None
    check "sibling and root survive" (Launch.active sibling && Launch.active top && not side.Cancelled)
    checkEq "sibling endpoint survives" (side.Ask roleB (Environment.Run 41)) (Some (Environment.Done 42))
    check "retired subtree quiesces" (Launch.quiesce child)
    checkEq "subtree budget returned once" (Launch.available top) (budget 90 3 3)

    Launch.revoke child
    checkEq "revoke is idempotent" (work.Withdrawals, a.Withdrawals) (1, 1)
    checkEq "second revoke refunds nothing" (Launch.available top) (budget 90 3 3)
    check "revoked root cannot derive" (Launch.derive child (budget 0 0 0) [||]).IsNone
    check "revoked root cannot be granted" (not (Launch.grant child (service roleA).Port))
    let late = Proc()
    check "revoked root cannot bootstrap" (not (Launch.bootstrap child late.Accept))
    check "revoked root cannot launch" (start late [] child).IsNone
    checkEq "revoked root never starts or sends" (late.Starts, late.Sends) (0, 0)

// ---- Admission: exact roles and exact isolation ----
let admission name (offered, wanted) needs held admitted =
    let bystander = service (role 30 1 1)
    let given = held |> List.map service
    let parent = Launch.root (budget 20 2 2) (ports (bystander :: given)) |> need (name + " parent")
    let child = Launch.derive parent (budget 5 1 0) (Array.ofList held) |> need (name + " child")
    let image = Proc()
    let result = Launch.launch (launcher offered boot) (program image wanted needs) child
    if admitted then
        check (name + " admitted") result.IsSome
        checkEq (name + " starts once") image.Starts 1
        checkEq (name + " receives exactly its roles") image.Roles (Set.ofList held)
        checkEq (name + " grants all precede Ready")
            (image.Log |> List.tryFindIndex (fun m -> m = Environment.Ready)) (Some held.Length)
        checkEq (name + " bootstrap length") image.Log.Length (held.Length + 1)
    else
        check (name + " refused") result.IsNone
        checkEq (name + " never starts") image.Starts 0
        check (name + " consumes its root") (not (Launch.active child))
        for s in given do
            checkEq (name + " withdraws its endpoint once") s.Withdrawals 1
        check (name + " quiesces") (Launch.quiesce child)
        checkEq (name + " returns its budget") (Launch.available parent) (budget 20 2 2)
    check (name + " leaves its parent alone") (Launch.active parent && bystander.Withdrawals = 0)

let testAdmission () =
    let same = user, user
    admission "no roles" same [] [] true
    admission "required role" same [required roleA] [roleA] true
    admission "optional role present" same [required workRole; optional roleA] [workRole; roleA] true
    admission "optional role absent" same [required workRole; optional roleA] [workRole] true
    admission "missing required role" same [required workRole; required roleA] [workRole] false
    admission "undeclared role" same [required workRole] [workRole; roleA] false
    admission "excess rights" same [required roleA] [role 16 1 3] false
    admission "insufficient rights" same [required (role 16 1 3)] [roleA] false
    admission "wrong version" same [required (role 16 2 1)] [roleA] false
    admission "optional role with excess rights" same [optional roleA] [role 16 1 3] false
    // Tags are open and unordered: a nonnegative tag matches only itself.
    let tags = [0; 1; 2; 7; System.Int32.MaxValue]
    for offered in tags do
        for wanted in tags do
            admission (sprintf "isolation %d for %d" offered wanted)
                (offered, wanted) [required roleA] [roleA] (offered = wanted)
    admission "negative isolation" (-1, -1) [required roleA] [roleA] false

// ---- A failed start returns everything and is not retried ----
let testRollback () =
    let needs = [required workRole; required roleA]
    let failing name refuseAt (startWith: Proc -> Launch.Root -> Launch.Instance option) =
        let work, a = service workRole, service roleA
        let parent = Launch.root (budget 20 2 2) (ports [work; a]) |> need (name + " parent")
        let child = Launch.derive parent (budget 5 1 0) [| workRole; roleA |] |> need (name + " child")
        let image = Proc(RefuseAt = refuseAt)
        let result = Launch.launch (launcher user startWith) (program image user needs) child
        check (name + " fails") result.IsNone
        checkEq (name + " is tried once") image.Starts 1
        check (name + " consumes its root") (not (Launch.active child))
        checkEq (name + " withdraws both endpoints once") (work.Withdrawals, a.Withdrawals) (1, 1)
        for s in [work; a] do
            checkEq (name + " leaves no usable channel") (call s.Channel (Environment.Run 41)) None
        check (name + " quiesces") (Launch.quiesce child)
        checkEq (name + " budget") (Launch.available parent) (budget 20 2 2)
        check (name + " does not hand roles back")
            (Launch.derive parent (budget 1 0 0) [| workRole |]).IsNone
        check (name + " cannot be relaunched") (start image needs child).IsNone
        checkEq (name + " relaunch never starts") image.Starts 1
    for at, what in [1, "first grant"; 2, "second grant"; 3, "Ready"] do
        failing ("refused " + what) at boot
    failing "start without bootstrap" 0 (fun _ _ -> None)
    failing "start failing after bootstrap" 0 (fun image root ->
        boot image root |> ignore
        None)

// Nobody else can reap a parentless root, so its owner polls it.
let testCancelDuringStart () =
    let a = service roleA
    let top = Launch.root (budget 4 1 1) (ports [a]) |> need "cancelled root"
    let image = Proc(Lingers = true)
    let cancelling (image: Proc) root =
        let started = boot image root
        Launch.revoke root
        started
    let result = Launch.launch (launcher user cancelling) (program image user [required roleA]) top
    check "launch cancelled during start fails" result.IsNone
    checkEq "cancelled start ran once" image.Starts 1
    check "late instance is cancelled" image.Cancelled
    checkEq "cancelled start withdraws once" a.Withdrawals 1
    check "revoked root waits for its program" (not (Launch.quiesce top))
    image.Lingers <- false
    check "revoked root retires" (Launch.quiesce top)
    checkEq "retirement withdraws nothing twice" a.Withdrawals 1

// ---- Narrowing: a fresh endpoint that lives no longer than its source ----
let testNarrowing () =
    let wideRole, readRole, writeRole = role 16 1 3, role 16 1 1, role 16 1 2
    let wide = service wideRole
    let top = Launch.root (budget 10 2 6) (ports [wide]) |> need "narrowing root"
    let mints = ref 0
    let narrow scope (source: Launch.Port) wanted (port: Launch.Port option) =
        Launch.derivePort scope (budget 1 0 0) source wanted (fun () ->
            mints.Value <- mints.Value + 1
            port)
    let unminted name scope source wanted =
        let before = mints.Value
        check (name + " refused") (narrow scope source wanted None).IsNone
        checkEq (name + " is never minted") mints.Value before
    for name, wanted in
        [ "equal rights", wideRole
          "widened rights", role 16 1 7
          "disjoint rights", role 16 1 4
          "empty rights", role 16 1 0
          "other role", role 17 1 1
          "other version", role 16 2 1 ] do
        unminted name top wide.Port wanted
    unminted "foreign source channel" top (service wideRole).Port readRole

    check "failed mint refused" (narrow top wide.Port readRole None).IsNone
    let wrong, alias = service writeRole, service readRole
    check "mislabelled mint refused" (narrow top wide.Port readRole (Some wrong.Port)).IsNone
    checkEq "mislabelled mint withdrawn once" wrong.Withdrawals 1
    let aliased : Launch.Port = { alias.Port with Channel = wide.Channel }
    check "relabelled source refused" (narrow top wide.Port readRole (Some aliased)).IsNone
    checkEq "failures leave the source alone" (wide.Withdrawals, alias.Withdrawals) (0, 0)
    checkEq "failures cost nothing" (Launch.available top) (budget 10 2 6)

    let read, write, other = service readRole, service writeRole, service roleB
    let reader = narrow top wide.Port readRole (Some read.Port) |> need "reader"
    let writer = narrow top wide.Port writeRole (Some write.Port) |> need "writer"
    checkEq "narrowed roots are charged" (Launch.available top) (budget 8 2 4)
    let image = Proc()
    start image [required readRole] reader |> need "launch reader" |> ignore
    checkEq "reader has the fresh channel" (image.Channel readRole) (Some read.Channel)
    checkEq "reader works" (image.Ask readRole (Environment.Run 41)) (Some (Environment.Done 42))
    check "unrelated grant" (Launch.grant top other.Port)
    let bystander = Launch.derive top (budget 1 0 0) [| roleB |] |> need "bystander"

    // The dependents must follow the source into the root it moves to.
    let holder = Launch.derive top (budget 2 0 1) [| wideRole |] |> need "source holder"
    unminted "source moved to a sibling" top wide.Port readRole
    start (Proc()) [optional wideRole] holder |> need "launch holder" |> ignore
    unminted "source already sent" holder wide.Port readRole
    check "moved source withdrawn" (Launch.withdraw holder wideRole)
    check "dependents revoked" (not (Launch.active reader) && not (Launch.active writer))
    checkEq "each endpoint withdrawn once" (wide.Withdrawals, read.Withdrawals, write.Withdrawals) (1, 1, 1)
    check "dependent program cancelled" image.Cancelled
    checkEq "narrow channel is dead" (call read.Channel (Environment.Run 41)) None
    check "holder and bystander survive" (Launch.active holder && Launch.active bystander)

    let fresh = service wideRole
    check "replacement source granted" (Launch.grant top fresh.Port)
    unminted "stale source beside its replacement" top wide.Port readRole
    narrow top fresh.Port readRole (Some (service readRole).Port) |> need "replacement narrows" |> ignore

// ---- Page reservations outlive revocation until released ----
let testReservations () =
    let parent = Launch.root (budget 10 1 1) [||] |> need "page parent"
    let child = Launch.derive parent (budget 6 0 0) [||] |> need "page child"
    let pages () = (Launch.available child).Pages
    for count in [-1; 0; 7] do
        check (sprintf "reserving %d pages refused" count) (Launch.reservePages child count).IsNone
    let first = Launch.reservePages child 4 |> need "first reservation"
    let second = Launch.reservePages child 2 |> need "second reservation"
    checkEq "pages exhausted" (pages ()) 0
    check "exhausted reservation refused" (Launch.reservePages child 1).IsNone
    first ()
    first ()
    checkEq "double release refunds once" (pages ()) 4
    let third = Launch.reservePages child 4 |> need "released pages reusable"
    first ()
    checkEq "stale release frees nothing" (pages ()) 0

    Launch.revoke child
    check "revoked root cannot reserve" (Launch.reservePages child 1).IsNone
    checkEq "revocation keeps the parent charged" (Launch.available parent) (budget 4 1 0)
    second ()
    second ()
    checkEq "partial release keeps the whole charge" (Launch.available parent) (budget 4 1 0)
    third ()
    checkEq "last release refunds the parent" (Launch.available parent) (budget 10 1 1)
    third ()
    checkEq "late release changes nothing" (Launch.available parent) (budget 10 1 1)

// ---- Guest side: the real GuestInit, logging what it does with channels ----
type Guest(needs: Launch.Need list, refuse: int) =
    let bound = List<Wire.Channel<unit>>()
    let closed = List<Wire.Channel<unit>>()
    let discarded = List<Wire.Channel<unit>>()
    let binding (wanted: Launch.Need) : GuestInit.Binding =
        let bind channel =
            if wanted.Role.Id = refuse then None
            else
                bound.Add channel
                Some (fun () -> closed.Add channel)
        { Need = wanted; Bind = bind }
    let discard frame =
        if Wire.kind frame = 2 then discarded.Add (Wire.channel<unit> frame)
        Wire.detach frame |> ignore
    let state = GuestInit.create [| for wanted in needs -> binding wanted |] discard |> need "guest state"
    member _.Bound = List.ofSeq bound
    member _.Closed = List.ofSeq closed
    member _.Discarded = List.ofSeq discarded |> List.sort
    member _.Ready = GuestInit.ready state
    member _.Close () = GuestInit.close state
    member _.Accept (frame: Wire.Frame) = GuestInit.accept state frame
    // The transport has moved the attachment, whatever the guest makes of it.
    member g.Send (frame: Wire.Frame) =
        unpack (pack frame) |> Option.iter (fun arrived -> g.Accept arrived |> ignore)
        true

let guestNeeds = [required workRole; optional roleA; optional roleB]
let grantOf r channel = Environment.BootstrapCodec.encode (Environment.Grant (r, channel))
let withdrawOf r = Environment.BootstrapCodec.encode (Environment.Withdraw r)
let readyFrame () = Environment.BootstrapCodec.encode Environment.Ready

let testGuestRejection () =
    let binding : GuestInit.Binding = { Need = required roleA; Bind = fun _ -> None }
    check "duplicate bindings refused" (GuestInit.create [| binding; binding |] ignore).IsNone

    // Every frame but the last is accepted; the last closes the guest.
    let rejects name refuse frames discarded closed =
        let guest = Guest(guestNeeds, refuse)
        let last = List.last frames
        for frame in List.take (List.length frames - 1) frames do
            check (name + " prefix accepted") (guest.Accept frame)
        check (name + " rejected") (not (guest.Accept last))
        checkEq (name + " empties the frame") (Wire.kind last) 0
        check (name + " is not ready") (not guest.Ready)
        guest.Close ()
        checkEq (name + " discards once") guest.Discarded (List.sort discarded)
        checkEq (name + " unbinds once") guest.Closed closed
        let late = freshChannel ()
        check (name + " stays closed") (not (guest.Accept (grantOf roleA late)))
        checkEq (name + " discards a late grant") guest.Discarded (List.sort (late :: discarded))

    let w, a, b = freshChannel (), freshChannel (), freshChannel ()
    let work () = grantOf workRole w
    for name, wrong in
        [ "unknown role", role 99 1 1
          "wrong version", role 16 2 1
          "extra rights", role 16 1 3 ] do
        rejects name 0 [work (); grantOf wrong a] [w; a] []
        rejects (name + " at runtime") 0 [work (); readyFrame (); grantOf wrong a] [a] [w]
    rejects "duplicate role" 0 [work (); grantOf workRole a] [w; a] []
    rejects "replayed grant" 0 [work (); work ()] [w] []
    rejects "aliased channel" 0 [work (); grantOf roleA w] [w] []
    rejects "missing required role" 0 [grantOf roleA a; readyFrame ()] [a] []
    rejects "repeated Ready" 0 [work (); readyFrame (); readyFrame ()] [] [w]
    rejects "required role withdrawn" 0 [work (); readyFrame (); withdrawOf workRole] [] [w]

    let raw abi moved =
        let frame = Wire.create abi 1 3
        [16; 1; 1] |> List.iteri (fun i word -> Wire.put frame i word)
        moved |> Option.iter (fun (channel: Wire.Channel<unit>) -> Wire.attachChannel frame channel)
        frame
    let abi = Environment.BootstrapCodec.abi
    rejects "grant without channel" 0 [work (); raw abi None] [w] []
    rejects "malformed grant" 0 [work (); raw (abi ^^^ 1L) (Some a)] [w; a] []

    // Work is bound and roleB still pending when roleA refuses to bind.
    rejects "failed bind" roleA.Id [work (); grantOf roleA a; grantOf roleB b; readyFrame ()] [a; b] [w]
    rejects "failed runtime bind" roleA.Id [work (); readyFrame (); grantOf roleA a] [a] [w]

let testGuestLaunch () =
    let work, a, fresh = service workRole, service roleA, service roleA
    let top = Launch.root (budget 4 1 1) (ports [work]) |> need "guest root"
    let guest = Guest(guestNeeds, 0)
    let cancelled = ref false
    let instance : Launch.Instance =
        { Cancel = fun () -> cancelled.Value <- true
          Retired = fun () -> cancelled.Value }
    let guestLauncher : Launch.Launcher<Guest> =
        { Isolation = user
          Start = fun image root ->
              if Launch.bootstrap root image.Send && image.Ready then Some instance else None }
    let image : Launch.Program<Guest> =
        { Image = guest; Needs = Array.ofList guestNeeds; MinimumIsolation = user }
    Launch.launch guestLauncher image top |> need "guest launch" |> ignore
    checkEq "guest binds the exact channel" guest.Bound [work.Channel]
    checkEq "bound channel works" (call guest.Bound.Head (Environment.Run 41)) (Some (Environment.Done 42))

    check "optional role added" (Launch.grant top a.Port)
    checkEq "guest binds the addition" guest.Bound [work.Channel; a.Channel]
    check "optional role removed" (Launch.withdraw top roleA)
    checkEq "guest unbinds only the removal" guest.Closed [a.Channel]
    checkEq "removal withdraws the provider once" a.Withdrawals 1
    check "repeated removal refused" (not (Launch.withdraw top roleA))
    check "guest still ready" guest.Ready
    check "optional role added again" (Launch.grant top fresh.Port)
    checkEq "guest binds the replacement" guest.Bound [work.Channel; a.Channel; fresh.Channel]

    Launch.revoke top
    guest.Close ()
    guest.Close ()
    checkEq "close unbinds the rest once, newest first" guest.Closed [a.Channel; fresh.Channel; work.Channel]
    checkEq "bound channels are never discarded" guest.Discarded []
    checkEq "each provider withdrawn once" (work.Withdrawals, a.Withdrawals, fresh.Withdrawals) (1, 1, 1)
    check "guest root retires" (Launch.quiesce top)

// ---- Grants and withdrawals on the established connection ----
let testRuntime () =
    let work = service workRole
    let parent = Launch.root (budget 20 2 2) (ports [work]) |> need "runtime parent"
    let child = Launch.derive parent (budget 5 1 0) [| workRole |] |> need "runtime child"
    let image = Proc()
    start image [required workRole; optional roleA] child |> need "runtime launch" |> ignore
    let initial = [Environment.Grant (workRole, work.Channel); Environment.Ready]
    checkEq "initial conversation" image.Log initial

    let replay = Proc()
    check "bootstrap replay refused" (not (Launch.bootstrap child replay.Accept))
    checkEq "bootstrap replay sends nothing" replay.Sends 0

    let a = service roleA
    check "runtime grant" (Launch.grant child a.Port)
    checkEq "runtime grant is one record" image.Log (initial @ [Environment.Grant (roleA, a.Channel)])
    checkEq "runtime role works" (image.Ask roleA (Environment.Run 41)) (Some (Environment.Done 42))

    let silent name action =
        let before = image.Sends
        check (name + " refused") (not (action ()))
        checkEq (name + " sends nothing") image.Sends before
    silent "replayed grant" (fun () -> Launch.grant child a.Port)
    silent "second endpoint for a held role" (fun () -> Launch.grant child (service roleA).Port)
    silent "runtime widening" (fun () -> Launch.grant child (service (role 16 1 3)).Port)
    silent "undeclared runtime role" (fun () -> Launch.grant child (service roleB).Port)
    silent "withdrawing other rights" (fun () -> Launch.withdraw child (role 16 1 3))
    silent "withdrawing an unheld role" (fun () -> Launch.withdraw child roleB)
    checkEq "refusals keep the original channel" (image.Channel roleA) (Some a.Channel)
    checkEq "refusals keep it working" (image.Ask roleA (Environment.Run 41)) (Some (Environment.Done 42))

    check "runtime withdrawal" (Launch.withdraw child roleA)
    checkEq "withdrawal is announced" (List.last image.Log) (Environment.Withdraw roleA)
    checkEq "withdrawal reaches the provider once" a.Withdrawals 1
    checkEq "retained channel is dead" (call a.Channel (Environment.Run 41)) None
    checkEq "other role is untouched" (image.Ask workRole (Environment.Run 41)) (Some (Environment.Done 42))
    silent "repeated withdrawal" (fun () -> Launch.withdraw child roleA)
    checkEq "repeated withdrawal stays single" a.Withdrawals 1

    let fresh = service roleA
    check "role granted again" (Launch.grant child fresh.Port)
    checkEq "new grant uses the new channel" (image.Channel roleA) (Some fresh.Channel)
    checkEq "new grant works" (image.Ask roleA (Environment.Run 41)) (Some (Environment.Done 42))
    checkEq "Ready is never repeated"
        (image.Log |> List.filter (fun m -> m = Environment.Ready) |> List.length) 1

    check "withdrawn before refused send" (Launch.withdraw child roleA)
    image.RefuseAt <- image.Sends + 1
    check "refused send fails the grant" (not (Launch.grant child (service roleA).Port))
    check "refused send grants nothing" (image.Channel roleA).IsNone

// ---- Scheduling: a worker thread speaking Work, held open until released ----
let limit = System.TimeSpan.FromSeconds 10.0

type Worker() =
    let inbox = new BlockingCollection<Packet>()
    let outbox = new BlockingCollection<Packet>()
    let release = new ManualResetEventSlim(false)
    let run () =
        let mutable serving = true
        while serving do
            let request = inbox.Take() |> unpack |> Option.bind Environment.WorkCodec.tryDecode
            match request |> Option.bind Launch.work with
            | Some reply ->
                outbox.Add(pack (Environment.WorkCodec.encode reply))
                if reply = Environment.Stopped then serving <- false
            | None -> serving <- false
        // Stopped is a promise to finish, not yet retirement.
        release.Wait()
    let thread = Thread(ThreadStart run, IsBackground = true)
    let send message = inbox.Add(pack (Environment.WorkCodec.encode message))
    member val Starts = 0 with get, set
    member w.Start () : Launch.Instance option =
        w.Starts <- w.Starts + 1
        thread.Start()
        Some { Cancel = fun () -> send Environment.Quiesce
               Retired = fun () -> not thread.IsAlive }
    member _.Send (message: Environment.Work) = send message
    member _.Next () =
        let mutable packet = Unchecked.defaultof<Packet>
        if outbox.TryTake(&packet, limit) then
            unpack packet |> Option.bind Environment.WorkCodec.tryDecode
        else None
    member _.Finish () =
        release.Set()
        if not (thread.Join limit) then failwith "worker did not retire"

let testScheduling () =
    // Role 2 is present throughout; these cases are about its budget.
    let parent = Launch.root (budget 10 3 2) (ports [service schedRole]) |> need "schedule parent"
    let child = Launch.derive parent (budget 4 2 0) [| schedRole |] |> need "schedule child"
    let threads root = (Launch.available root).Threads

    check "failed schedule" (Launch.schedule child (fun () -> None)).IsNone
    checkEq "failed schedule costs nothing" (threads child) 2

    let a, b, c = Worker(), Worker(), Worker()
    let runA = Launch.schedule child (fun () -> a.Start ()) |> need "schedule a"
    checkEq "one slot used" (threads child) 1
    Launch.schedule child (fun () -> b.Start ()) |> need "schedule b" |> ignore
    for w in [a; b] do
        w.Send (Environment.Run 41)
        checkEq "worker runs" (w.Next ()) (Some (Environment.Done 42))
    checkEq "slots exhausted" (threads child) 0
    check "exhausted schedule refused" (Launch.schedule child (fun () -> c.Start ())).IsNone
    checkEq "exhausted schedule never starts" c.Starts 0
    checkEq "child use was already carved" (threads parent) 1

    runA.Cancel ()
    checkEq "cancelled worker stops" (a.Next ()) (Some Environment.Stopped)
    check "stopping is not retired" (not (runA.Retired ()))
    check "stopping worker keeps its slot" (Launch.schedule child (fun () -> c.Start ())).IsNone
    a.Finish ()
    check "finished worker is retired" (runA.Retired ())
    Launch.schedule child (fun () -> c.Start ()) |> need "retired slot is renewed" |> ignore
    c.Send (Environment.Run 41)
    checkEq "renewed slot runs" (c.Next ()) (Some (Environment.Done 42))

    check "quiesce waits for work" (not (Launch.quiesce child))
    for w in [b; c] do
        checkEq "quiesce cancels work" (w.Next ()) (Some Environment.Stopped)
    b.Finish ()
    check "quiesce waits for the last worker" (not (Launch.quiesce child))
    c.Finish ()
    check "quiesce completes" (Launch.quiesce child)
    Launch.revoke child
    checkEq "scheduling budget returned" (Launch.available parent) (budget 10 3 2)

    // Revocation is immediate, the refund is not.
    check "second scheduling endpoint" (Launch.grant parent (service schedRole).Port)
    let next = Launch.derive parent (budget 10 3 1) [| schedRole |] |> need "whole budget child"
    checkEq "parent exhausted" (Launch.available parent) (budget 0 0 0)
    let nested = Launch.derive next (budget 4 2 0) [| schedRole |] |> need "nested scheduler"
    checkEq "descendant threads are aggregate" (threads next) 1
    let d = Worker()
    Launch.schedule nested (fun () -> d.Start ()) |> need "schedule nested" |> ignore
    Launch.revoke next
    checkEq "revocation cancels nested work" (d.Next ()) (Some Environment.Stopped)
    check "revoked at once" (not (Launch.active next) && not (Launch.active nested))
    let late = Worker()
    check "revoked root cannot schedule" (Launch.schedule nested (fun () -> late.Start ())).IsNone
    checkEq "revoked schedule never starts" late.Starts 0
    check "revoked work still pending" (not (Launch.quiesce next))
    checkEq "no refund before retirement" (Launch.available parent) (budget 0 0 0)
    check "no reuse before retirement" (Launch.derive parent (budget 1 0 0) [||]).IsNone
    d.Finish ()
    check "revoked work retired" (Launch.quiesce next)
    checkEq "refund after retirement" (Launch.available parent) (budget 10 3 2)
    Launch.derive parent (budget 10 3 1) [||] |> need "whole budget reusable" |> ignore

let testInstanceRetirement () =
    let parent = Launch.root (budget 8 1 1) (ports [service roleA]) |> need "instance parent"
    let child = Launch.derive parent (budget 8 1 0) [| roleA |] |> need "instance child"
    let image = Proc(Lingers = true)
    let instance = start image [required roleA] child |> need "lingering launch"
    check "running instance is not retired" (not (instance.Retired ()))
    Launch.revoke child
    check "revoke cancels the instance" image.Cancelled
    // A root's own program is outside its scoped work, but inside its parent's.
    check "lingering instance is pending" (not (instance.Retired ()) && not (Launch.quiesce parent))
    checkEq "lingering instance keeps its budget" (Launch.available parent) (budget 0 0 0)
    image.Lingers <- false
    check "instance retires" (instance.Retired () && Launch.quiesce parent)
    checkEq "retired instance returns its budget" (Launch.available parent) (budget 8 1 1)

// Each group owns its roots, so one broken group does not hide the others.
let groups =
    [ "codecs", testCodecs
      "attenuation", testAttenuation
      "admission", testAdmission
      "rollback", testRollback
      "cancel during start", testCancelDuringStart
      "narrowing", testNarrowing
      "page reservations", testReservations
      "guest rejection", testGuestRejection
      "guest launch", testGuestLaunch
      "runtime grants", testRuntime
      "scheduling", testScheduling
      "instance retirement", testInstanceRetirement ]

for name, test in groups do
    try test ()
    with ex ->
        failed <- failed + 1
        eprintfn "FAIL: %s stopped: %s" name ex.Message

if failed > 0 then
    eprintfn "environment root: %d failed, %d passed" failed passed
    exit 1
printfn "environment root: %d checks PASS" passed
