/// Secondary CPU mailboxes for the arm64 boot path. Assembly owns PSCI, the MMU and the
/// release/acquire ordering of each mailbox's sequence words; this file decides who is started,
/// fills in the payloads and checks what came back. Nothing here may use the heap, strings or
/// module state.
module ArmSmp

[<Literal>]
let private DtbLimit = 0x200000UL
[<Literal>]
let private MaxCpus = 8UL

/// Every MPIDR bit outside Aff3 and Aff2..Aff0. ArmPlatform.cpuMpidr's error value has them set.
[<Literal>]
let private MpidrReserved = 0xFFFFFF00FF000000UL
[<Literal>]
let private NoMpidr = 0xFFFFFFFFFFFFFFFFUL

// Info page fields.
[<Literal>]
let private InfoVerified = 0x300UL
[<Literal>]
let private InfoSum = 0x308UL
[<Literal>]
let private InfoPrimary = 0x310UL
[<Literal>]
let private InfoConduit = 0x318UL
/// Exchanges accepted, and the wrapping sum of their response words.
[<Literal>]
let private InfoExchanges = 0x320UL
[<Literal>]
let private InfoChecksum = 0x328UL
/// 0 success, 1 timeout, 2 data, 3 setup. Only cleared here; assembly reports failures.
[<Literal>]
let private InfoFailure = 0x330UL

// Mailbox fields. Offset 0 is TTBR0, which only assembly touches.
[<Literal>]
let private SlotSize = 128UL
[<Literal>]
let private SlotExpected = 8UL
[<Literal>]
let private SlotPayload = 16UL
[<Literal>]
let private SlotActual = 24UL
[<Literal>]
let private SlotResult = 32UL
/// Request sequence, written only by the primary: 1 is work, 2..129 are exchange rounds 1..128.
[<Literal>]
let private SlotRequest = 40UL
/// Acknowledged sequence, written only by the secondary.
[<Literal>]
let private SlotAck = 48UL
// Exchange payloads, each followed by its bitwise complement.
[<Literal>]
let private SlotChallenge = 64UL
[<Literal>]
let private SlotChallengeInv = 72UL
[<Literal>]
let private SlotResponse = 80UL
[<Literal>]
let private SlotResponseInv = 88UL
/// Optional Apple Silicon spin-table `cpu-release-addr` (64-bit physical address).
[<Literal>]
let private SlotReleaseAddr = 96UL

/// The payload is this plus the total CPU count.
[<Literal>]
let private PayloadBase = 256UL
/// Exchange rounds per secondary, numbered from 1.
[<Literal>]
let private MaxRounds = 128UL
[<Literal>]
let private AllOnes = 0xFFFFFFFFFFFFFFFFUL

let private load (addr: uint64) : uint64 =
    uint64 (Addr.kRd64 (Addr.kptrOf (int64 addr)) 0<bytes>)

let private store (addr: uint64) (value: uint64) : unit =
    Addr.kWr64 (Addr.kptrOf (int64 addr)) 0<bytes> (int64 value)

/// One of the first `used` mailboxes already expects `mpidr`.
let private assigned (slots: uint64) (used: uint64) (mpidr: uint64) : bool =
    let mutable i = 0UL
    while i < used && load (slots + i * SlotSize + SlotExpected) <> mpidr do
        i <- i + 1UL
    i < used

let private initSlot (slot: uint64) (mpidr: uint64) (payload: uint64) : unit =
    store (slot + SlotExpected) mpidr
    store (slot + SlotPayload) payload
    store (slot + SlotActual) NoMpidr // 0 would be a valid MPIDR
    store (slot + SlotResult) 0UL
    store (slot + SlotRequest) 0UL
    store (slot + SlotAck) 0UL
    // Neither pair is complementary until it is first written.
    store (slot + SlotChallenge) 0UL
    store (slot + SlotChallengeInv) 0UL
    store (slot + SlotResponse) 0UL
    store (slot + SlotResponseInv) 0UL
    store (slot + SlotReleaseAddr) 0UL

/// Give every CPU but the primary a mailbox, in tree order. True only if all `count` MPIDRs are
/// valid and unique and the primary is one of them.
let private fillSlots (dtb: uint64) (slots: uint64) (primary: uint64) (count: uint64) : bool =
    let mutable index = 0UL
    let mutable used = 0UL
    let mutable primarySeen = false
    let mutable ok = true
    while ok && index < count do
        let mpidr = ArmPlatform.cpuMpidr dtb DtbLimit index
        if (mpidr &&& MpidrReserved) <> 0UL then ok <- false
        elif mpidr = primary then
            ok <- not primarySeen
            primarySeen <- true
        // Without the primary there would be one mailbox too many.
        elif used + 1UL >= count || assigned slots used mpidr then ok <- false
        else
            let slot = slots + used * SlotSize
            initSlot slot mpidr (PayloadBase + count)
            store (slot + SlotReleaseAddr) (ArmFdtRanges.cpuReleaseAddrAt dtb DtbLimit index)
            used <- used + 1UL
        index <- index + 1UL
    ok && primarySeen

/// Validate the CPU inventory and set up the mailboxes and info page. Returns the number of CPUs
/// including the primary, so the first count - 1 mailboxes are in use. On 0UL (failure) the
/// mailboxes may be partly written and no CPU may be started.
[<NoAllocSysV("arm_smp_prepare")>]
let prepare (dtb: uint64) (info: uint64) (slots: uint64) (primary: uint64) : uint64 =
    if info = 0UL || (info &&& 4095UL) <> 0UL then 0UL
    elif slots = 0UL || (slots &&& (SlotSize - 1UL)) <> 0UL then 0UL
    else
        let count = ArmPlatform.cpuCount dtb DtbLimit
        let rawConduit = ArmPlatform.psciMethod dtb DtbLimit
        let conduit =
            if rawConduit = 1UL || rawConduit = 2UL then rawConduit
            elif count > 1UL && ArmFdtRanges.cpuReleaseAddrAt dtb DtbLimit 1UL <> 0UL then 3UL // Apple spin-table
            else rawConduit
        if count = 0UL || count > MaxCpus then 0UL
        // A single CPU has nothing to start, so it needs no PSCI/spin-table.
        elif count > 1UL && conduit <> 1UL && conduit <> 2UL && conduit <> 3UL then 0UL
        elif not (fillSlots dtb slots primary count) then 0UL
        else
            store (info + InfoVerified) 0UL
            store (info + InfoSum) 0UL
            store (info + InfoPrimary) primary
            store (info + InfoConduit) conduit
            store (info + InfoExchanges) 0UL
            store (info + InfoChecksum) 0UL
            store (info + InfoFailure) 0UL
            count

/// Runs on the secondary: sum i + actual for i = 1..n, where n is the payload. 1UL on success; a
/// bad payload leaves the mailbox untouched and returns 0UL.
[<NoAllocSysV("arm_smp_work")>]
let work (slot: uint64) (actual: uint64) : uint64 =
    let n = load (slot + SlotPayload)
    if n < PayloadBase + 2UL || n > PayloadBase + MaxCpus then 0UL
    else
        let mutable sum = 0UL
        let mutable i = 1UL
        while i <= n do
            sum <- sum + i + actual
            i <- i + 1UL
        store (slot + SlotActual) actual
        store (slot + SlotResult) sum
        1UL

/// Runs on the primary once it has acquired the response: check one mailbox against the closed
/// form of the sum. `count` is the total from prepare. Call it once per mailbox; only a 1UL
/// (success) result updates the info page.
[<NoAllocSysV("arm_smp_verify")>]
let verify (info: uint64) (slot: uint64) (count: uint64) : uint64 =
    let expected = load (slot + SlotExpected)
    let n = load (slot + SlotPayload)
    let result = load (slot + SlotResult)
    if count < 2UL || count > MaxCpus || n <> PayloadBase + count then 0UL
    elif load (slot + SlotActual) <> expected || expected = load (info + InfoPrimary) then 0UL
    elif result <> ((n * (n + 1UL)) >>> 1) + n * expected then 0UL
    else
        store (info + InfoVerified) (load (info + InfoVerified) + 1UL)
        store (info + InfoSum) (load (info + InfoSum) + result)
        1UL

/// Runs on the primary before it releases request `round + 1`: write the challenge and its
/// complement. 0UL for a bad round, with nothing written.
[<NoAllocSysV("arm_smp_issue")>]
let issue (slot: uint64) (round: uint64) : uint64 =
    if round = 0UL || round > MaxRounds then 0UL
    else
        let challenge = (load (slot + SlotExpected) <<< 8) + round
        store (slot + SlotChallenge) challenge
        store (slot + SlotChallengeInv) (challenge ^^^ AllOnes)
        1UL

/// Runs on the secondary once it has acquired the request: check that the challenge is the one for
/// this CPU and its own round count, then write the response pair. On 0UL nothing was written.
[<NoAllocSysV("arm_smp_answer")>]
let answer (slot: uint64) (actual: uint64) (round: uint64) : uint64 =
    if round = 0UL || round > MaxRounds then 0UL
    elif load (slot + SlotExpected) <> actual then 0UL
    else
        let challenge = load (slot + SlotChallenge)
        if challenge <> (actual <<< 8) + round then 0UL
        elif load (slot + SlotChallengeInv) <> (challenge ^^^ AllOnes) then 0UL
        else
            let response = (challenge <<< 32) + challenge + actual
            store (slot + SlotResponse) response
            store (slot + SlotResponseInv) (response ^^^ AllOnes)
            1UL

/// Runs on the primary once it has acquired the acknowledgment: check the response against the
/// target and round alone, not the mailbox's challenge. Call it once per exchange; only a 1UL
/// (success) result updates the info page.
[<NoAllocSysV("arm_smp_accept")>]
let accept (info: uint64) (slot: uint64) (round: uint64) : uint64 =
    if round = 0UL || round > MaxRounds then 0UL
    else
        let target = load (slot + SlotExpected)
        let response = load (slot + SlotResponse)
        if response <> (target * 256UL + round) * 0x100000001UL + target then 0UL
        elif load (slot + SlotResponseInv) <> (response ^^^ AllOnes) then 0UL
        else
            store (info + InfoExchanges) (load (info + InfoExchanges) + 1UL)
            store (info + InfoChecksum) (load (info + InfoChecksum) + response)
            1UL
