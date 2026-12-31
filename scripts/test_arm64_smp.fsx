// AArch64 SMP mailboxes (os/arch/arm64/smp.fs) on real QEMU virt device trees.
//   dotnet fsi scripts/test_arm64_smp.fsx 1.dtb 2.dtb 4.dtb
// The trees must have 1, 2 and 4 CPUs, in that order. For each one:
//   qemu-system-aarch64 -M virt,dumpdtb=N.dtb -cpu cortex-a72 -smp N
// Only the F# runs here, one call at a time on simulated memory (HostMem). The
// boot harness covers PSCI, memory ordering and real secondary CPUs.
#load "../tools/hostbuild/layer/HostPrelude.fs" "../os/rc_attrs.fs" "../os/units.fs" "../tools/hostbuild/layer/HostMem.fs" "../tools/hostbuild/layer/VirtualClock.fs" "../tools/hostbuild/layer/HostIrq.fs" "../tools/hostbuild/layer/Raw.fs" "../os/addr.fs" "../os/arch/arm64/platform.fs" "../os/arch/arm64/FdtRanges.fs" "../os/arch/arm64/abi.fs" "../os/arch/arm64/smp.fs"

open System
open System.Buffers.Binary
open System.IO
open HostLayer

let verified, sum, bootMpidr = 0x300UL, 0x308UL, 0x310UL    // info page
let expected, payload, observed, result = 8UL, 16UL, 24UL, 32UL    // slot
let exchanges, checksum, failure = 0x320UL, 0x328UL, 0x330UL    // info page
let request, ack, challenge, response = 40UL, 48UL, 64UL, 80UL    // slot
let slotSize, pageSize = 128UL, 4096UL
let untouched = 0xA5A5A5A5A5A5A5A5UL

let load (at: uint64) = uint64 (HostMem.read (int64 at) 8)
let store (at: uint64) (value: uint64) = HostMem.write (int64 at) 8 (int64 value)
let alloc (bytes: int) = uint64 (HostMem.physToKva (HostMem.allocPhys (int64 bytes)))
/// A page of old data, so fields that prepare fails to set are noticed.
let dirtyPage () =
    let page = alloc (int pageSize)
    for offset in 0UL .. 8UL .. pageSize - 8UL do store (page + offset) untouched
    page
/// Copy only totalsize bytes: QEMU may pad the file.
let loadDtb path =
    let file = File.ReadAllBytes path
    let size = int (BinaryPrimitives.ReadUInt32BigEndian(ReadOnlySpan(file, 4, 4)))
    let dtb = alloc size
    for i in 0 .. size - 1 do HostMem.write (int64 dtb + int64 i) 1 (int64 file.[i])
    dtb

let mutable checks = 0
let failures = ResizeArray<string>()
let check name (want: uint64) (got: uint64) =
    checks <- checks + 1
    if got <> want then failures.Add(sprintf "%s: expected 0x%x, got 0x%x" name want got)

/// 1 + 2 + ... + n for n = 256 + CPUs, worked out by hand.
let triangle cpus = if cpus = 2UL then 33411UL else 33930UL
let jobSum cpus mpidr = triangle cpus + (256UL + cpus) * mpidr

// The exchange words, worked out without 64-bit wrapping and then truncated.
let wrap (n: bigint) = uint64 (n &&& bigint UInt64.MaxValue)
let challengeFor (mpidr: uint64) (round: uint64) = wrap (bigint mpidr * 256I + bigint round)
let responseFor (mpidr: uint64) (round: uint64) =
    wrap ((bigint mpidr * 256I + bigint round) * 4294967297I + bigint mpidr)
/// A word and its complement, as (address, value) writes.
let pair (at: uint64) (value: uint64) = [ at, value; at + 8UL, ~~~value ]
let put writes = for at, value in writes do store at value

/// Make a call that must return `want` and change nothing in the slot or the info page's SMP
/// fields except `writes`.
let calls name info slot want writes call =
    let words = [ for o in verified .. 8UL .. failure -> info + o ] @ [ for o in 0UL .. 8UL .. slotSize - 8UL -> slot + o ]
    let after = [ for at in words -> writes |> List.tryFind (fst >> (=) at) |> Option.map snd |> Option.defaultWith (fun () -> load at) ]
    check name want (call ())
    checks <- checks + 1
    if List.map load words <> after then failures.Add(name + ": wrong memory contents")

/// One exchange. The slot still holds the previous round, so that is the old data here.
let testExchange name info slot mpidr round (count: uint64 ref) (total: uint64 ref) =
    let name = sprintf "%s, MPIDR 0x%x, round %d" name mpidr round
    // Another core, another cluster in Aff3, and the unmasked register value.
    let others = [ mpidr ^^^ 1UL; mpidr ^^^ 0x100000000UL; mpidr ||| 0x80000000UL ]
    let answer step actual round = calls (name + step) info slot 0UL [] (fun () -> ArmSmp.answer slot actual round)
    let accept step round = calls (name + step) info slot 0UL [] (fun () -> ArmSmp.accept info slot round)
    /// Try both halves of `good` over the old pair, then each coherent wrong word.
    let corrupt at old good wrong rejects =
        for torn in [ [ List.head good; List.last old ]; [ List.head old; List.last good ] ] do
            put torn
            rejects ": torn pair"
        for word in wrong do
            put (pair at word)
            rejects ": coherent wrong pair"
        put good
    let current at = [ for at in [ at; at + 8UL ] -> at, load at ]

    let old, good = current (slot + challenge), pair (slot + challenge) (challengeFor mpidr round)
    answer ": old challenge" mpidr round
    calls (name + ": issue") info slot 1UL good (fun () -> ArmSmp.issue slot round)
    let wrong = challengeFor mpidr (round + 1UL) :: [ for other in others -> challengeFor other round ]
    corrupt (slot + challenge) old good wrong (fun step -> answer (step + ", challenge") mpidr round)
    for other in others do
        answer ": wrong CPU" other round
        put (pair (slot + challenge) (challengeFor other round))
        answer ": wrong CPU with its own challenge" other round
        put good
    for wrongRound in [ round - 1UL; round + 1UL ] do answer ": answer, wrong round" mpidr wrongRound

    let old, good = current (slot + response), pair (slot + response) (responseFor mpidr round)
    accept ": old response" round
    calls (name + ": answer") info slot 1UL good (fun () -> ArmSmp.answer slot mpidr round)
    let wrong =
        responseFor mpidr round + 1UL :: responseFor mpidr (round + 1UL) :: [ for other in others -> responseFor other round ]
    corrupt (slot + response) old good wrong (fun step -> accept (step + ", response") round)
    for wrongRound in [ round - 1UL; round + 1UL ] do accept ": accept, wrong round" wrongRound

    count.Value <- count.Value + 1UL
    total.Value <- total.Value + responseFor mpidr round
    calls (name + ": accept") info slot 1UL [ info + exchanges, count.Value; info + checksum, total.Value ]
        (fun () -> ArmSmp.accept info slot round)

/// Rounds outside 1..128 fail even when the mailbox holds matching pairs for them.
let testBadRounds name info slot mpidr =
    for round in [ 0UL; 129UL; 257UL; 0x100000001UL; UInt64.MaxValue ] do
        let rejects step call = calls (sprintf "%s: %s, invalid round 0x%x" name step round) info slot 0UL [] call
        rejects "issue" (fun () -> ArmSmp.issue slot round)
        put (pair (slot + challenge) (challengeFor mpidr round))
        rejects "answer" (fun () -> ArmSmp.answer slot mpidr round)
        put (pair (slot + response) (responseFor mpidr round))
        rejects "accept" (fun () -> ArmSmp.accept info slot round)

let testBoot dtb cpus primary =
    let name = sprintf "%d CPUs, primary %d" cpus primary
    let info, slots = dirtyPage (), dirtyPage ()
    let secondaries = [ 0UL .. cpus - 1UL ] |> List.filter ((<>) primary)
    let jobs = [ for i in 0 .. secondaries.Length - 1 -> slots + uint64 i * slotSize ]

    check (name + ": prepare") cpus (ArmSmp.prepare dtb info slots primary)
    check (name + ": boot MPIDR") primary (load (info + bootMpidr))
    let passed, total = ref 0UL, ref 0UL
    let counters step =
        check (name + step + ", verified count") passed.Value (load (info + verified))
        check (name + step + ", sum") total.Value (load (info + sum))
    counters ": prepare"
    for field in [ exchanges; checksum; failure ] do
        check (sprintf "%s: prepare, info 0x%x" name field) 0UL (load (info + field))
    for slot in jobs do
        check (name + ": prepare, request") 0UL (load (slot + request))
        check (name + ": prepare, ack") 0UL (load (slot + ack))
    checks <- checks + 1
    let assigned = jobs |> List.map (fun slot -> load (slot + expected)) |> List.sort
    if assigned <> secondaries then failures.Add(sprintf "%s: slots assigned to %A" name assigned)
    // With one CPU this covers every slot.
    let firstUnused = uint64 jobs.Length * slotSize
    checks <- checks + 1
    if Seq.exists (fun offset -> load (slots + offset) <> untouched) (seq { firstUnused .. 8UL .. pageSize - 8UL }) then
        failures.Add(name + ": prepare wrote past the last secondary's slot")

    for slot in jobs do
        let mpidr = load (slot + expected)
        let n = 256UL + cpus
        check (name + ": payload") n (load (slot + payload))
        let work actual =
            check (name + ": work") 1UL (ArmSmp.work slot actual)
            check (name + ": work, observed") actual (load (slot + observed))
            check (name + ": work, result") (jobSum cpus actual) (load (slot + result))
        let rejects step =
            check (name + step) 0UL (ArmSmp.verify info slot cpus)
            counters step

        work primary
        rejects ": wrong core with its own correct sum"
        store (slot + result) (jobSum cpus mpidr)
        rejects ": wrong core with the expected sum"

        work mpidr
        store (slot + result) (jobSum cpus mpidr + 1UL)
        rejects ": corrupt result"
        // The result matches the changed payload, so only the payload is wrong.
        store (slot + payload) (n + 1UL)
        store (slot + result) (jobSum cpus mpidr + n + 1UL + mpidr)
        rejects ": changed payload"
        store (slot + payload) n

        work mpidr
        check (name + ": verify") 1UL (ArmSmp.verify info slot cpus)
        passed.Value <- passed.Value + 1UL
        total.Value <- total.Value + jobSum cpus mpidr
        counters ": verify"

    // Every secondary takes part in each round, as at boot.
    let count, responses = ref 0UL, ref 0UL
    for round in 1UL .. 128UL do
        for slot in jobs do testExchange name info slot (load (slot + expected)) round count responses
    for slot in jobs do testBadRounds name info slot (load (slot + expected))
    counters ": exchanges"
    check (name + ": exchange count") (128UL * (cpus - 1UL)) (load (info + exchanges))
    check (name + ": exchange checksum") responses.Value (load (info + checksum))
    check (name + ": exchange failure") 0UL (load (info + failure))

/// The trees only use Aff0, so give a mailbox a target with higher affinity fields by hand.
let testAffinity mpidr =
    let info, slot = dirtyPage (), dirtyPage ()
    store (slot + expected) mpidr
    for field in [ exchanges; checksum ] do store (info + field) 0UL
    let count, responses = ref 0UL, ref 0UL
    for round in 1UL .. 128UL do testExchange "affinity" info slot mpidr round count responses
    testBadRounds "affinity" info slot mpidr

let paths =
    match fsi.CommandLineArgs with
    | [| _; one; two; four |] -> [ one, 1UL; two, 2UL; four, 4UL ]
    | _ -> failwith "usage: dotnet fsi scripts/test_arm64_smp.fsx 1.dtb 2.dtb 4.dtb"

for path, cpus in paths do
    let dtb = loadDtb path
    for primary in 0UL .. cpus - 1UL do testBoot dtb cpus primary
    // 0x100 is CPU 0 of another cluster: the same low affinity byte as a real CPU.
    for missing in [ cpus; 0x100UL ] do
        check (sprintf "%d CPUs, missing primary 0x%x" cpus missing) 0UL
            (ArmSmp.prepare dtb (dirtyPage ()) (dirtyPage ()) missing)

for mpidr in [ 0x100UL; 0x30201UL; 0x100000000UL; 0xFF00FFFFFFUL ] do testAffinity mpidr

if failures.Count > 0 then
    for failure in Seq.truncate 40 failures do eprintfn "FAIL: %s" failure
    eprintfn "%d of %d checks failed" failures.Count checks
    exit 1
printfn "arm64 smp: %d checks passed" checks
