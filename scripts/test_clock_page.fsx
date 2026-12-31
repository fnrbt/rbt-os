#load "../os/clock_page.fs"

open ClockPage

let mutable passed = 0
let mutable failed = 0

let check name cond =
    if cond then passed <- passed + 1
    else
        failed <- failed + 1
        printfn "FAIL: %s" name

// 1. Fixed-point mult/shift accuracy across wide TSC frequency range (1 MHz .. 5 GHz)
let freqs = [| 1000000L; 100000000L; 500000000L; 1000000000L; 2400000000L; 3600000000L; 5000000000L |]
for f in freqs do
    let struct (mult, shift) = calcMultShift f
    check (sprintf "mult fits u32 for %d Hz" f) (mult > 0L && mult <= 0xFFFFFFFFL && shift >= 0 && shift <= 32)
    // 1 second elapsed -> expect 1_000_000_000 ns within +/- 2 ns
    let ns1s = scaleTscDeltaNs f mult shift
    check (sprintf "1s accuracy for %d Hz (got %d)" f ns1s) (abs (ns1s - 1000000000L) <= 2L)
    // 100 seconds elapsed -> expect 100_000_000_000 ns within +/- 100 ns (no overflow)
    let ns100s = scaleTscDeltaNs (f * 100L) mult shift
    check (sprintf "100s accuracy for %d Hz (got %d)" f ns100s) (abs (ns100s - 100000000000L) <= 100L)
    // 10 days elapsed at 2.4 GHz (864000s) -> no signed 64-bit overflow!
    if f = 2400000000L then
        let days10 = 864000L
        let ns10d = scaleTscDeltaNs (f * days10) mult shift
        let expected = days10 * 1000000000L
        check (sprintf "10-day scaling no overflow (got %d vs %d)" ns10d expected) (abs (ns10d - expected) <= 1000000L)

// 2. Strict RO+USER+PRESENT+NX PTE enforcement
check "clockRoNxFlags passes strict RO check" (isStrictReadOnlyUserNxPte clockRoNxFlags)
check "clockRoNxOwnedFlags passes strict RO check" (isStrictReadOnlyUserNxPte clockRoNxOwnedFlags)
check "RW PTE rejected" (not (isStrictReadOnlyUserNxPte (clockRoNxFlags ||| 2L)))
check "RX PTE rejected" (not (isStrictReadOnlyUserNxPte 5L))
check "Supervisor RO+NX PTE rejected" (not (isStrictReadOnlyUserNxPte ((1L <<< 63) ||| 1L)))
check "Non-present PTE rejected" (not (isStrictReadOnlyUserNxPte (clockRoNxFlags &&& ~~~1L)))

// 3. Monotonicity & seqlock update / skew clamping
let st = hostCreateClockPage 2400000000L 1000000L 1700000000000000000L
let r0 = hostTryReadMonoNs st.Page 1000000L
check "initial read is 0 ns" (r0 = Some 0L)
let r1 = hostTryReadMonoNs st.Page (1000000L + 2400000L) // +1 ms
check "+1ms read is 1_000_000 ns" (r1 = Some 1000000L)

// Simulate timer IRQ update at +10 ms
hostUpdateClockPage st (1000000L + 24000000L) 1L
let r2 = hostTryReadMonoNs st.Page (1000000L + 24000000L)
check "post-IRQ read is 10_000_000 ns" (r2 = Some 10000000L)
// Negative TSC skew (nowTsc < tscBase) clamps cleanly to mono_ns_base (never regresses!)
let rSkew = hostTryReadMonoNs st.Page (1000000L + 23999000L)
check "negative TSC skew clamps to mono_ns_base" (rSkew = Some 10000000L)
// Regression during kernel update also clamped by st.LastMonoNs
hostUpdateClockPage st (1000000L + 23000000L) 2L
let rClamped = hostTryReadMonoNs st.Page (1000000L + 23000000L)
check "kernel update never regresses mono_ns_base" (rClamped = Some 10000000L)

// 4. Seqlock odd-version detection
st.Page.[offVersion] <- st.Page.[offVersion] ||| 1uy
check "odd seqlock version rejected by reader" (hostTryReadMonoNs st.Page (1000000L + 30000000L) = None)
st.Page.[offVersion] <- st.Page.[offVersion] + 1uy
check "even seqlock version accepted again" (Option.isSome (hostTryReadMonoNs st.Page (1000000L + 30000000L)))

// 5. Per-process status page win32_msg_seq state machine
let status = hostCreateStatusPage 42L
check "initial win32_msg_seq=0 pending=0" (hostReadWin32MsgSeq status = 0 && hostReadWin32Pending status = 0)
let s1 = hostNotifyWin32Msg status
check "after notify seq=1 pending=1" (s1 = 1 && hostReadWin32MsgSeq status = 1 && hostReadWin32Pending status = 1)
hostClearWin32Pending status
check "after clear seq=1 pending=0" (hostReadWin32MsgSeq status = 1 && hostReadWin32Pending status = 0)
let s2 = hostNotifyWin32Msg status
check "second notify seq=2 pending=1" (s2 = 2 && hostReadWin32MsgSeq status = 2 && hostReadWin32Pending status = 1)

printfn "CLOCK_PAGE PASS=%d FAIL=%d" passed failed
if failed > 0 then exit 1
