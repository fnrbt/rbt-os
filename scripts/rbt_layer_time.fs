module RbtLayerTime

open RbtLayerTest

let check () =
    testInt "I" (if lyrTimeTscPerUs = 0L then 1 else 0)
    timeSetTscPerUs 0L
    testInt "J" (if lyrTimeTscPerUs = 0L then 1 else 0)
    let expected = "\nPANIC [TIME] time read before timeSetTscPerUs\n"
    let mutable pos = 0
    let mutable matches = true
    lyrTimePanicEmit (fun c ->
        if pos >= expected.Length || c <> int expected.[pos] then matches <- false
        pos <- pos + 1)
    testInt "K" (if matches && pos = expected.Length then 1 else 0)
    let never = deadlineNext deadlineNever 100L<us>
    testInt "NEVER" (if deadlineIsNever never && not (deadlinePassed never) &&
                         remainingUs never = 9223372036854775807L<us> then 1 else 0)
    timeSetTscPerUs 1000L
    // Start one cycle before a µs boundary. A one-cycle wait lands exactly
    // on it, while a whole µs must wait until the following boundary.
    let at = (lyrTimeTsc0 + 999L) * 1L<tsc>
    let exact = deadlineAfterTicks at 1
    let fractional = deadlineAfterTicks at 1000
    let longest = deadlineAfterTicks at 2147483647
    testInt "TICKS" (if deadlineOverdueCycles exact at < 0L<tsc> &&
                        deadlineOverdueCycles exact (at + 1L<tsc>) = 0L<tsc> &&
                        deadlineOverdueCycles fractional (at + 1000L<tsc>) < 0L<tsc> &&
                        deadlineOverdueCycles fractional (at + 1001L<tsc>) = 0L<tsc> &&
                        deadlineOverdueCycles longest (at + 2147483646L<tsc>) < 0L<tsc> &&
                        deadlineOverdueCycles longest (at + 2147484646L<tsc>) >= 0L<tsc> then 1 else 0)
    let t0 = nowUs ()
    spinUs 2000L<us>
    let t1 = nowUs ()
    testInt "A" (if t1 - t0 >= 2000L<us> then 1 else 0)
    let d = deadlineInMs 50L<ms>
    let passed = deadlinePassed d
    let remaining = remainingUs d
    testInt "B" (if passed then 1 else 0)
    testInt "C" (if remaining > 40000L<us> && remaining <= 50000L<us> then 1 else 0)
    testInt "D" (if deadlinePassed (deadlineInUs 0L<us>) then 1 else 0)
    testInt "E" (if deadlinePassed deadlineNever then 1 else 0)
    let start = 1000L<us>
    let fixedTick = lyrDeadlineAt start 0L<us>
    testInt "F" (int (lyrDeadlineDelta start (deadlineNext fixedTick 100L<us>)))
    testInt "G" (int (usToMsFloor 12999L<us>))
    testInt "H" (if int64 (cycles ()) > 0L then 1 else 0)
    let lo = int64 (nowUs ()) / 1000L
    let ms = int64 (nowMs ())
    let hi = int64 (nowUs ()) / 1000L
    testInt "NOW_MS" (if lo <= ms && ms <= hi then 1 else 0)

    let edge = 9223372036854775805L<us>
    let first = lyrDeadlineAt edge 0L<us>
    let second = deadlineNext first 4L<us>
    let after = -9223372036854775806L<us>
    testInt "WRAP" (if lyrDeadlineDelta edge second = 4L<us> &&
                        lyrDeadlineDelta after second = -1L<us> then 1 else 0)
    testInt "ORDER" (if deadlineBeforeOrEqual first first &&
                         not (deadlineBeforeOrEqual second first) &&
                         lyrDeadlineDelta edge (deadlineEarliest second first) = 0L<us> &&
                         lyrDeadlineDelta edge (deadlineEarliest never second) = 4L<us> &&
                         lyrDeadlineDelta edge (deadlineEarliest first never) = 0L<us> then 1 else 0)

    let cell = layerScratch 24<bytes>
    let reserved = 9223372036854775807L<us>
    let crossing = deadlineNext first 2L<us>
    let immediate = lyrDeadlineAt reserved 0L<us>
    kWrDeadline cell 8<bytes> crossing
    kWrDeadline cell 16<bytes> never
    let loaded = kRdDeadline cell 8<bytes>
    testInt "STORAGE" (if not (deadlineIsNever loaded) && lyrDeadlineDelta edge loaded = 3L<us> &&
                           deadlineIsNever (kRdDeadline cell 16<bytes>) &&
                           not (deadlineIsNever immediate) &&
                           lyrDeadlineDelta reserved immediate <= 0L<us> then 1 else 0)
    let zero = lyrDeadlineAt (-1L<us>) 1L<us>
    kWrDeadline cell 0<bytes> zero
    let loadedZero = kRdDeadline cell 0<bytes>
    testInt "ZERO" (if not (deadlineIsNever loadedZero) &&
                        lyrDeadlineDelta (-1L<us>) loadedZero = 1L<us> &&
                        lyrDeadlineDelta 0L<us> loadedZero = 0L<us> then 1 else 0)

let main () = runLayerTest check
