# Wave set N2/1216-102300-1708653

- status: NOT QUEUED; last wave result: REJECTED in wave 1216-111229:culprit: unattributable together: claim:N2:3 claim:RB3:0 claim:RB7.6:0 host-paths keep:R2:0 keep:RB7:0
- submitted: 2026-12-16 10:23:00
- base baseline: a26be21a6c7911b1
- --after: L
- files: 14 changed

## Description

N2 set 5: one network stack for every NIC. Supersedes set 2: it contains all of set 2 and builds on it.
- os/net.fs, os/udp.fs, os/tcp.fs rewritten, plus os/netsvc.fs (new). netProc is the only stack proc and owns every netdev device. It runs DHCP (or a static 10.0.(100+n).1/24 for vmnet), ARP, ICMP, pings and TCP (16 connections, go-back-N). On link down->up it renews DHCP and keeps the old address until the new one binds. When the NIC gives no RX checksum verdict, the stack checks the checksum in software. Apps talk to it only over rings: netOpen on netAppRing, then a per-session req/resp pair carrying NetMsg structs (open, status, stats, ping, tcp connect/send/data/eof/close/abort, route, arp).
- os/vnet.fs (new): the virtio-net driver proc moved onto netdev. The old virtio-net and netProc blocks are gone from kernel.fs.
- os/netdev.fs: UNREGISTER (msg kind 4, ndCtlUnregAck, ndGone/ndSlotGen/ndLive, slot reuse); ndKindWifi=5; offload API (ndDrvRegisterQ, ndDrvStatsX, ndCapRss, ndCtlFeatures=6, appended register/stats fields). The IP/ARP tables are declared before ndStackOnUnregister.
- SMP fix: every Wrap in netdev, netsvc, rtl8125 and vnet is now pure; it only tags the value with ndTag. The handlers run after sync returns. syncBlock re-runs Wraps while it holds schedLock, so a Wrap that woke a proc (ringTryWriteWake) deadlocked that CPU on schedLock at -smp 4. Found with I.
- os/ndtest.fs is a client of the stack: it adds a netdev unregister/reuse self-test (fw_cfg nd_unreg_test) and reports over a ring.
- fakenic/multi/vnet hook (new; slot 00:06.0). The nic2 and vnet hooks read ND_SMP=N (boot the OS on N CPUs; the later -smp wins) and ND_KVM=1.
Verified (q35): os nic2+vnet and NIC2_FAULT nic2 at -smp 1 and -smp 4; linux vnet; I's igc os_smp at -smp 4, 3/3 PASS (it failed 3/3 before the fix). Earlier: a 30-minute real-time soak and icount soaks PASS.
- Chained --after L. REMOVES L: os/net.fs's virtio-net ISR stub (L's isrEmitWakeStub call). The virtio-net driver moved out of net.fs into os/vnet.fs, and vnet.fs and rtl8125.fs now use L's isrEmitWakeStub for their MSI-X stubs.
- REMOVES base: the old in-kernel virtio-net bring-up in os/kernel.fs (virtioNetFind, virtioNetInit, msixIsrSetup and the netProc spawn), which the vnet driver proc (os/vnet.fs) on netdev replaces, together with the old net.fs globals it used.
- ndtest unregister self-test: after unregistering, the dummy driver waits on a go ring from the client before it registers again. At -smp 4 it used to register again at once and refill the slot before the client checked it was gone. It also no longer waits on its freed tx ring.
- Chained --after L (La: spin-only idle). The -smp 4 claims rely on it.
- ndtest: ntStatus waits for the reply about the nd it asked for, and the unregister test retries its status check. On a slow (loaded, -smp 4) run a 500 ms status call could time out or be answered by a late reply to an earlier request, so the test saw gone=0.
- ndtest unregister test: the dummy driver unregisters only after the client has seen its slot, and re-registers only after the client saw it gone (goRing handshake; it used to unregister after a fixed 1.5 s drain, which a loaded -smp 4 run could miss -> nd=-1).
- rtl8125 lost-interrupt watchdog: a latched IntrStatus cause (link change, error) with no interrupt since the last tick is lost work too. It used to check only RX/TX descriptors, so when the fault test's dropped IMR re-enable hit the link-up interrupt (timing-dependent, seen at -smp 4) the link was never seen.
- NetMsg carries a request id (new field req; netMsgBytes 88): the stack stamps the id of the request it is serving into the replies it builds, and ndtest's status call waits for the reply with its own id. On a slow -smp 4 run, late replies to timed-out status requests used to answer the unregister test's gone check (gone=0).

## Claims (tests)

    harness/multi/multi.sh --mode os --machine q35 nic2 vnet
    env ND_SMP=4 harness/multi/multi.sh --mode os --machine q35 nic2 vnet
    env NIC2_FAULT=1 harness/multi/multi.sh --mode os --machine q35 nic2
    env NIC2_FAULT=1 ND_SMP=4 harness/multi/multi.sh --mode os --machine q35 nic2
    harness/multi/multi.sh --mode linux --machine q35 vnet

## Selftest of this exact set

PASS 2026-12-16 10:22:44 in selftest-N2-1216-084929

## Latest selftest of this track (may be for an earlier version of the set)

(none found)

## Layout

- files/: the set's version of every changed file at its repo-relative path
- changes.diff: the set's diff against its base baseline (apply with patch -p1 or re-submit the files/ dir as an overlay)
