# Wave set G5h/1216-042304-253140

- status: PENDING (queued); never gated
- submitted: 2026-12-16 04:23:04
- base baseline: afd6c2c29f4474d5
- --after: (none)
- files: 10 changed

## Description

G5h: Mesa/deqp test hooks for the Gen12 3D model (new files only; no model change).
- fakegpu/multi/mesa: renders 17 GL ES scenes with iris on the emulated ADL GPU and with llvmpipe in the guest, compares pixels. glprobe.c also has a 'configs' EGL config dump.
- fakegpu/multi/deqp: runs dEQP-GLES2/GLES3 (VK-GL-CTS opengl-es-cts-3.2.14.1, Mesa CI's pin) the way Mesa's deqp-iris-adl.toml does (256x256 pbuffer, rgba8888d24s8ms0, surfaceless). List names, case globs, CTS mustpass names (gles2-main, gles3-main) and fraction=N[:K] slices; batches with crash/timeout recovery; xfails only for model gaps; qpa=1 brings the full deqp log with images back. libEGL.so/libGLESv2.so are symlinked in the guest: deqp dlopen()s the unversioned name but links libEGL.so.1, so a copy loads two libEGL instances and eglChooseConfig fails. Needs DEQP_DIR (build-deqp.sh, default .cache/deqp).
- fakegpu/harness/linux_verdict_allow_hang_test.sh: in-repo version of G5's linux_verdict --allow-hang regression claim (the landed G5 claim used a scratchpad script).
Claims are cheap and offline: verdict self-test and a syntax check of the hooks.

## Claims (tests)

    bash fakegpu/harness/linux_verdict_allow_hang_test.sh
    gcc -fsyntax-only -Wall -Werror fakegpu/multi/mesa/glprobe.c && bash -n fakegpu/multi/mesa/host.sh && sh -n fakegpu/multi/mesa/guest.sh && bash -n fakegpu/multi/deqp/host.sh && sh -n fakegpu/multi/deqp/guest.sh

## Selftest of this exact set

(no PASS record for this set's edits + claims + --after chain)

## Latest selftest of this track (may be for an earlier version of the set)

(none found)

## Layout

- files/: the set's version of every changed file at its repo-relative path
- changes.diff: the set's diff against its base baseline (apply with patch -p1 or re-submit the files/ dir as an overlay)
