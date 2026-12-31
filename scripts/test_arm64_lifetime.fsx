// Authority and request handoff at the virt board boundary. The scheduler and page-table
// tests exercise termination and release; here the inputs are real endpoint and grant pages.
//   dotnet fsi scripts/test_arm64_lifetime.fsx
#load "../tools/hostbuild/layer/HostPrelude.fs" "../os/rc_attrs.fs" "../os/units.fs" "../tools/hostbuild/layer/HostMem.fs" "../tools/hostbuild/layer/VirtualClock.fs" "../tools/hostbuild/layer/HostIrq.fs" "../tools/hostbuild/layer/Raw.fs" "../os/addr.fs"
#load "../os/ipc_scalar.fs" "../os/page_scalar.fs" "../os/arch/arm64/abi.fs" "../os/arch/arm64/platform.fs" "../os/arch/arm64/FdtRanges.fs" "../os/arch/arm64/hal.fs" "../os/arch/arm64/hw.fs" "../os/mem.fs" "../os/arch/arm64/pages.fs" "../os/arch/arm64/user_layout.fs" "../os/arch/arm64/user_image.fs" "../os/arch/arm64/userspace.fs" "../os/arch/arm64/endpoint.fs" "../os/arch/arm64/grant.fs" "../os/arch/arm64/simple_fb.fs" "../os/arch/arm64/apple_soc.fs" "../os/arch/arm64/interrupt.fs" "../os/arch/arm64/virt.fs"

open HostLayer

let mutable checks = 0
let check label expected actual =
    checks <- checks + 1
    if expected <> actual then failwithf "%s: expected %A, got %A" label expected actual

let exercise nonce challenge seed nextChallenge nextSeed =
    HostMem.reset ()
    let boot = uint64 (HostMem.physToKva (HostMem.allocPhys 4096L))
    let endpoint = uint64 (HostMem.allocPhys 4096L)
    let read offset = uint64 (HostMem.read (int64 boot + offset) 8)
    let request () = read 0xB00L, read 0x1B8L, read 0x1B0L, read 0x1C0L
    let reject label candidate input =
        let before = request ()
        check label false (ArmVirt.bindUsers boot candidate input)
        check (label + ": launch record unchanged") before (request ())

    reject "missing input" endpoint 0UL
    reject "unaligned authority" (endpoint + 8UL) nonce
    check "first bind" true (ArmVirt.bindUsers boot endpoint nonce)
    check "first request" (1UL, endpoint, challenge, seed) (request ())
    reject "duplicate bind while init pending" endpoint nonce
    check "open endpoints" 1UL (ArmEndpoint.init endpoint)
    reject "grant generation trails endpoint" endpoint nonce
    check "create page grant" 1UL (ArmGrant.init boot)
    reject "live session" endpoint nonce
    check "service exits" 0UL (ArmEndpoint.terminate endpoint 2UL)
    reject "grant still held" endpoint nonce
    check "publisher exits" 0UL (ArmGrant.terminate boot 1UL)
    reject "pending grant EOF" endpoint nonce
    check "retire EOF" 0UL (ArmGrant.terminate boot 2UL)
    reject "rights retired but pending reap" endpoint nonce

    // The scheduler sees both exit records and the final grant unmapping on the boot root.
    HostMem.write (int64 boot + 0x420L) 8 3L
    HostMem.write (int64 boot + 0x428L) 8 3L
    HostMem.write (int64 boot + 0x698L) 8 1L
    check "scheduler retirement" 1UL (ArmInterrupt.reap boot)

    // An unrelated authority with matching generation counters is not the same instance.
    let other = uint64 (HostMem.allocPhys 4096L)
    check "other endpoint" 1UL (ArmEndpoint.init other)
    check "retire other" 0UL (ArmEndpoint.terminate other 2UL)
    reject "substituted authority" other nonce
    HostMem.write (int64 boot + 0xB38L) 8 1L
    reject "previous memory not yet released" endpoint nonce
    HostMem.write (int64 boot + 0xB38L) 8 0L
    check "restart" true (ArmVirt.bindUsers boot endpoint nonce)
    check "distinct second request" (2UL, endpoint, nextChallenge, nextSeed) (request ())
    reject "restart not yet issued" endpoint nonce

exercise 0x1122334455667788UL 0x55667788UL 0x11223344UL 0xD5667788UL 0x91223344UL
exercise 0x8000000000000000UL 0x80000000UL 0x80000000UL 1UL 0UL
exercise 0x0000000080000000UL 0x80000000UL 0UL 1UL 0x80000000UL
printfn "arm64 lifetime: %d checks passed" checks
