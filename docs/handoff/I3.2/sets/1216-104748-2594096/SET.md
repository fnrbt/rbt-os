# Wave set I3.2/1216-104748-2594096

- status: PENDING (queued); last wave result: DEFERRED in wave 1216-111229:stays queued for the next wave: depends on rejected I3, LS, N2, I, RC.22 (unattributable together: claim:N2:3 claim:RB3:0 claim:RB7.6:0 host-paths keep:R2:0 keep:RB7:0)
- submitted: 2026-12-16 10:47:48
- base baseline: 7505832afda3fa82
- --after: RC.22 I3
- files: 1 changed

## Description

I3 follow-up: port os/igc.fs to the int32 address model (RC's os/addr.fs + os/addr_k.fs). REMOVES I3:igc.fs lines rewritten by the port (the igcMask32 mask, the 1 <<< 40 control tag, raw ptrRead/ptrWrite address arithmetic, igcCtlTag comparisons). Register window = MmioBase (mmioRd32/mmioWr32; BAR read as int64). Descriptor rings, slot maps, the IRQ flag page and the ISR stub page = KPtr (pageAllocContiguousK, kRd*/kWr*, typed zeroing instead of memzero). Every address written into a descriptor or ring-base register = DmaAddr (dmaOfKva of the netdev frame), split with int64 masks (igcLo32/igcHi32). MAC, TSC and the stub's patched address bytes = int64. Left as int on purpose: rings, netdev buf handles and the int-typed kernel APIs (ndFrame, idtSetEntry, pageMapIdentity4k), converted at the call. The ISR stub is unchanged (it sets a flag word and wakes the waiter; it calls no F# closure).
BEHAVIOUR CHANGE: control words from the CTL ring were tagged as v ||| (1 <<< 40), which does not fit 32 bits. They are now encoded as -16 - v (control words are small and non-negative; NOT_READY = -1, interrupt flags 1/2, TX buf handles > 2), and the Wrap stays a pure tag. Exercised by the netdev client's stats request (the '[ND<n>:igc] driver rx=...' line only appears when a CTL word was decoded), ping and the TCP bulk transfer.
Verified (shared + N2 set 5 + the LS sync fix + RC's addr files + this): q35 -smp 4 with the TSO/RSS self-test: selftest ok segs=28, ping 4/4, 256 KiB TCP each way sha ok, driver stats lost=0, ND ALL PASS, model lint=0. Claim: os_gate.sh (q35 + pc, -smp 1).
Resubmitted --after RC.22 (int<bytes> offsets): scripts/retype_offsets.py applied; all 14 REVIEW sites keep (E * 1<bytes>) (none of the expressions carried <bytes> already); lint clean. Folded in the former I3.3 follow-up (never submitted): REMOVES I3: the module-level igcRxNextQ int[] (now raw words in the RX slot-map page at +2048 + q*8, RC.md 9.3: no F# heap tables reached from the driver proc) and the igcRssKey array (now 10 literal RSSRK writes); idtSetEntry takes kRaw instead of int on a KPtr; the MSI-X table offset is masked as int64. K's fixed --int32-report (trackK/int32rep-fsc) on igc.fs: 0 certain/likely rows (was 89 before the port). [w: tested with since-landed dep(s) ]

## Claims (tests)

    bash fakenic/multi/nic/os_gate.sh

## Selftest of this exact set

PASS 2026-12-16 10:47:32 in selftest-I3.2-1216-085925 (note: tested with since-landed dep(s) )

## Latest selftest of this track (may be for an earlier version of the set)

(none found)

## Layout

- files/: the set's version of every changed file at its repo-relative path
- changes.diff: the set's diff against its base baseline (apply with patch -p1 or re-submit the files/ dir as an overlay)
