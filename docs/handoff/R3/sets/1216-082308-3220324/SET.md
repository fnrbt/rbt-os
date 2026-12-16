# Wave set R3/1216-082308-3220324

- status: PENDING (queued); never gated
- submitted: 2026-12-16 08:23:08
- base baseline: f9bdc40ceb21f369
- --after: R2
- files: 18 changed

## Description

R3 (after R2): host-side harness timeouts follow the host load. b run exports B_TIME_SCALE (1-min load / CPUs, 1.0..4.0); new scripts/timescale.sh (ts_scale VAR...) multiplies a harness's TIMEOUT defaults or passed values by it, once across nested harnesses (B_TS_DONE_<VAR>). Applied after the TIMEOUT default in 17 shared harnesses: accept_modeset/accept_os/run_linux_probe/qemu+Vfu smoke/run_r8125/run_uvc/run_iwl/run_igc/run_mt7922/fakehid run_linux/multi.sh (TIMEOUT OS_TIMEOUT GUEST_TIMEOUT)/run_fake_gpu_vfio_user/probe_linux_gpu_vfio_user/run_linux_amdgpu_probe/test_compositor/Native run_linux_probe. Guest-side timeouts untouched. (J2 12-16: accept_modeset 60 s ran out at load 40 with the OS half booted.)

## Claims (tests)

    for f in scripts/timescale.sh fakegpu/harness/accept_modeset.sh harness/multi/multi.sh fakenic/rtl8125/harness/run_r8125.sh; do bash -n $f || exit 1; done; B_TIME_SCALE=2 bash -c "set -u; source scripts/timescale.sh; TIMEOUT=10; ts_scale TIMEOUT; test \$TIMEOUT = 20 && export TIMEOUT && bash -c \"source scripts/timescale.sh; ts_scale TIMEOUT; test \\\$TIMEOUT = 20\""
    bash harness/multi/multi.sh --mode linux gpu nic

## Selftest of this exact set

PASS 2026-12-16 08:22:26 in selftest-R3-1216-073552 (note: tested with since-landed dep(s) R2/1216-060422-3045755)

## Latest selftest of this track (may be for an earlier version of the set)

(none found)

## Layout

- files/: the set's version of every changed file at its repo-relative path
- changes.diff: the set's diff against its base baseline (apply with patch -p1 or re-submit the files/ dir as an overlay)
