/// One page donated from the client (tag 1) to the console service (tag 2), without copying.
///
/// One IpcScalar holder record and its generation are the only authority: `owner` derives who may see
/// the page from them, and every call decides by `owner`. This module adds the fixed tags, the tickets,
/// the byte length and an EOF flag for a client that exits before publishing. It never sees the page or
/// its address; the trap code maps it according to `owner` before returning to EL0.
///
/// A token is IpcScalar.epIdentity of (generation <<< 16) ||| 3 and a ticket. ArmEndpoint uses indices 0
/// to 2, so the two kinds never match. Generations only increase, so a token never becomes valid again.
///
/// `boot` and `frame` are kernel virtual addresses supplied by the kernel. Other arguments may come from
/// EL0 and are checked at full width, the token first. A failed call changes nothing, except that
/// reporting EOF consumes it. All calls run on the boot CPU at EL1 with DAIF masked, so there are no
/// locks. Freestanding subset: scalars, if and direct calls.
module ArmGrant

open IpcScalar

// Task tags, and the same values as holder serials.
[<Literal>]
let private Client = 1UL
[<Literal>]
let private Service = 2UL
[<Literal>]
let private ClientSerial = 1
[<Literal>]
let private ServiceSerial = 2

/// `owner` while the grant is published but not acquired: neither task has the page.
[<Literal>]
let private Queued = 3UL

// This module's part of the boot page, 0x580 to 0x5ff. Zero before the first `init`.
[<Literal>]
let private Holder = 0x580<bytes>       // 32-byte holder record
[<Literal>]
let private Generation = 0x5A0<bytes>   // with bufFrozenBit once published; survives retirement
[<Literal>]
let private Length = 0x5A4<bytes>
[<Literal>]
let private Eof = 0x5A8<bytes>

[<Literal>]
let private MaxGen = 0x7FFF
[<Literal>]
let private GrantIndex = 3
[<Literal>]
let private MaxLength = 4096UL

// Each generation has three tickets: generation * 3 + role.
[<Literal>]
let private Roles = 3
[<Literal>]
let private PublishRole = 0
[<Literal>]
let private AcceptRole = 1
[<Literal>]
let private ReleaseRole = 2

// Results: negative values in two's complement.
[<Literal>]
let private Ok = 0UL
[<Literal>]
let private Invalid = 0xFFFFFFFFFFFFFFF7UL    // -9
[<Literal>]
let private Again = 0xFFFFFFFFFFFFFFF5UL      // -11
[<Literal>]
let private Busy = 0xFFFFFFFFFFFFFFF0UL       // -16
[<Literal>]
let private BadLength = 0xFFFFFFFFFFFFFFEAUL  // -22
[<Literal>]
let private Ended = 0xFFFFFFFFFFFFFFE0UL      // -32

let private kernelPtr (at: uint64) : KPtr = Addr.kptrOf (int64 at)
let private holderOf (boot: uint64) : KPtr = Addr.kAdd (kernelPtr boot) Holder
let private storedGen (boot: uint64) : int = Addr.kRd32 (kernelPtr boot) Generation
let private ended (boot: uint64) : bool = Addr.kRd32 (kernelPtr boot) Eof <> 0

/// Last generation issued, including after retirement. Publishing freezes the page, not its identity.
let generation (boot: uint64) : uint64 =
    uint64 (storedGen boot &&& ~~~bufFrozenBit)

/// No page reference in flight and no unconsumed client-exit notification.
let private drained (boot: uint64) : bool =
    let holder = holderOf boot
    Addr.kRd32 holder holderHeldOff = 0 && Addr.kRd32 holder holderPendOff = 0 && not (ended boot)

let isRetired (boot: uint64) : bool =
    generation boot <> 0UL && drained boot

/// The current generation's token for a role, whether or not that right is live.
let private tokenOf (boot: uint64) (role: int) : uint64 =
    let gen = int (generation boot)
    uint64 (epIdentity ((gen <<< 16) ||| GrantIndex) (gen * Roles + role))

/// Who has the page: 1 the client, read-write; 2 the service, read-only; 3 nobody, waiting for the
/// service; 0 nobody.
let owner (boot: uint64) : uint64 =
    let holder = holderOf boot
    let stored = storedGen boot
    if (stored &&& bufFrozenBit) = 0 then
        if holderIsHeld holder ClientSerial then Client else 0UL
    elif holderIsPending holder ServiceSerial ClientSerial then Queued
    elif holderIsHeld holder ServiceSerial then Service
    else 0UL

/// Give the client a new writable grant. Returns 1UL, or 0UL if the previous grant or its EOF is still
/// outstanding or generations have run out.
let init (boot: uint64) : uint64 =
    let gen = int (generation boot)
    if gen < 0 || gen >= MaxGen || not (drained boot) then 0UL
    else
        let info = kernelPtr boot
        Addr.kWr32 info Generation (gen + 1)
        Addr.kWr32 info Length 0
        holderSetOne (holderOf boot) ClientSerial bufHeldKey
        1UL

/// The token `tag` can use now: publish for the client; accept, then release, for the service. 0UL if none.
let ticket (boot: uint64) (tag: uint64) : uint64 =
    let current = owner boot
    if tag = Client && current = Client then tokenOf boot PublishRole
    elif tag = Service && current = Service then tokenOf boot ReleaseRole
    elif tag = Service && (current <> 0UL || ended boot) then tokenOf boot AcceptRole
    else 0UL

/// Freeze the page and queue it for the service. 0, -9 for a token that is not the client's live publish
/// right, or -22 for a length outside 1 to 4096. The whole page becomes visible, whatever the length.
let publish (boot: uint64) (tag: uint64) (ticket: uint64) (length: uint64) : uint64 =
    if tag <> Client || ticket <> tokenOf boot PublishRole || owner boot <> Client then Invalid
    elif length = 0UL || length > MaxLength then BadLength
    else
        let holder = holderOf boot
        let frozen = holderSeal holder ClientSerial 1 (storedGen boot) 0
        if frozen = 0 || not (holderMoveOne holder ServiceSerial ClientSerial) then Invalid
        else
            let info = kernelPtr boot
            Addr.kWr32 info Generation frozen
            Addr.kWr32 info Length (int length)
            Ok

/// Take the queued page. On 0 the release token is at frame + 8, the sender's tag at frame + 16 and the
/// length at frame + 24; otherwise the frame is unchanged. -9 for a token that is not the service's accept
/// right, -11 before publication, -16 if already acquired, -32 once if the client exited without publishing.
let acquire (boot: uint64) (tag: uint64) (ticket: uint64) (frame: uint64) : uint64 =
    if tag <> Service || ticket <> tokenOf boot AcceptRole then Invalid
    else
        let current = owner boot
        if current = Client then Again
        elif current = Service then Busy
        elif current = Queued then
            if not (holderMoveOne (holderOf boot) ServiceSerial bufHeldKey) then Invalid
            else
                let target = kernelPtr frame
                Addr.kWr64 target 8<bytes> (int64 (tokenOf boot ReleaseRole))
                Addr.kWr64 target 16<bytes> (int64 Client)
                Addr.kWr64 target 24<bytes> (int64 (Addr.kRd32 (kernelPtr boot) Length))
                Ok
        elif ended boot then
            Addr.kWr32 (kernelPtr boot) Eof 0
            Ended
        else Invalid

/// Give up the acquired page. 0, or -9 for a token that is not the service's live release right.
let release (boot: uint64) (tag: uint64) (ticket: uint64) : uint64 =
    if tag <> Service || ticket <> tokenOf boot ReleaseRole || owner boot <> Service then Invalid
    else
        holderDropOne (holderOf boot)
        Ok

/// End the rights of an exiting task; repeating it is harmless. A published grant outlives the client; an
/// unpublished one becomes EOF. The service's exit retires everything. -9 for a bad tag.
let terminate (boot: uint64) (tag: uint64) : uint64 =
    if tag = Client then
        if owner boot = Client then
            holderDropOne (holderOf boot)
            Addr.kWr32 (kernelPtr boot) Eof 1
        Ok
    elif tag = Service then
        if owner boot <> 0UL then holderDropOne (holderOf boot)
        Addr.kWr32 (kernelPtr boot) Eof 0
        Ok
    else Invalid
