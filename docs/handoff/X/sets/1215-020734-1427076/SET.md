# Wave set X/1215-020734-1427076

- status: PENDING (queued); never gated
- submitted: 2026-12-15 02:07:34
- base baseline: c8747ce786037d98
- --after: (none)
- files: 20 changed

## Description

X follow-up: Air fixes for X2 + AX211 datapath + real-HW trace kit. Air: EAPOL key frame length (descriptor is 77 B + MIC + 2, was 95: msg4 without key data was 'malformed', frames carried 18 stray bytes); PMKSA cache kept apart from STA entries, open auth accepted on SAE BSSs (hostapd default auth_algs), PMKID checked at assoc (status 53 otherwise); TIM partial virtual bitmap (N1 even, bitmap ctl bit0 at DTIM) + group frames buffered while any STA dozes and sent after the DTIM beacon. AX211 model: secondary RX queues draw free RBDs from the default queue (Linux stocks only q0; RFH_QUEUE_CONFIG enable byte never set by Linux; fr_bd_wid no longer clobbers WIDX); firmware builds CCMP/GCMP header from per-key TX PN seeded by SEC_KEY add.tx_seq (new TX API leaves no IV space); TX checksum offload (TX_CMD v10 offload_assist L3/L4, IPv4/IPv6 TCP/UDP); trace-derived fixes from the real AX200 vfio trace (FH_INT_MASK implemented bits 0x2bffff, MAC_CLOCK_READY 0.6 ms after cold INIT_DONE, MASTER_DISABLED 30 us after STOP_MASTER, timestamped --trace-regs incl. IRQs); ALIVE timing derived (IML 25 ms per driver comment, ALIVE ~45 ms after CPU_INIT_RUN); fakewifi/DERIVED.md (measured/derived/unknown values incl. 22000 reset values). Harness: bulk TCP via a host peer on 10.0.2.2 (wifi_peer.py), snmp dump on failure; --verbose uplink TCP trace. harness/hwtrace/: generic vfio-pci QEMU-trace capture (vfio_trace.sh with IOMMU-group refusal + restore trap, mk_initrd.sh + guest profiles), hwtrace.py HWT1 format (convert-vfio/convert-model/scrub/summary/seq/diff, iwl indirect-window decode), iwlwifi register map, scrubbed AX200 cc-a0-77 reference trace, README (method, safety checklist, results, GPU template), hardware-free selftest. Claims: (a)+(b) as before; hwtrace selftest. Status (not claimed yet): open + WPA2 assoc/DHCP/ping/TCP 4 MB rx + 2 MB tx pass; remaining reclaim-index dmesg errors under bulk TX being fixed. fakewifi/harness/sink.sh is obsolete (unused).

## Claims (tests)

    bash fakewifi/harness/claim_ab.sh
    bash harness/hwtrace/selftest.sh

## Latest selftest of this track (may be for an earlier version of the set)

(none found)

## Layout

- files/: the set's version of every changed file at its repo-relative path
- changes.diff: the set's diff against its base baseline (apply with patch -p1 or re-submit the files/ dir as an overlay)
