# Wave set JB/1216-060025-2822743

- status: PENDING (queued); never gated
- submitted: 2026-12-16 06:00:25
- base baseline: 634da45f9fe4444f
- --after: L J2 J2b J2c J2d J
- files: 22 changed

## Description

JB = J set B (after L, J2, J2b, J2c, J2d and J-proto): the GPU proc owns the display. The kernel only calls gpuStart; the GPU proc detects, binds (direct calls by gpuBackend; no gpuDo*/gpuBind* closures: gpu_disp.fs), draws the demo + console band and serves clients. New files gpu_disp.fs, gpu_comp.fs (compositor, clients, the console as surface 0 tailing the log ring), gpu_main.fs (gpuMain/gpuStart, demo clients, gpuPanicFlush). J3's gtBoot runs inside the GPU proc after the first present (ISR extras captured once into data, intelIsrCaptureExtra). gpuFenceSignaled = J3's gpuFenceDone. J2's hotplug service is called directly: gpuOutServiceMaybe -> mdHpdService (gpuBackend 2, mdCoreUp). Fix: virtio-gpu TRANSFER_TO_HOST_2D sends the rect's offset (was 0: partial updates showed the top-left pixels). bochs/std VGA keeps the GOP mode. files.txt: gfx.fs moves after tcp.fs, with gpu_disp/gpu_comp/gpu_main. New stock-QEMU gate scripts/test_os_desktop.sh (virtio-gpu + bochs-display, PS/2 typing over QMP, goldens os_desktop_{virtio,bochs}.png) = check_all entry os-virtio-desktop. Tested merged on baseline+L+J2..J2d+J-proto (compositor, desktop, TC1, hotplug claims). Harness stop patterns (detect/modeset/demo now run in the GPU proc AFTER "[fsc] Ready.", so stopping on Ready cut them off): accept_os.sh default DONE_RE = "[GFX] kernel log mirrored" (after frames + brightness demo); accept_modeset.sh default DONE_RE = "[GFX] demo scene presented" (J2's value, agreed; J2e drops it); harness/multi/devices/gpu/host.sh dev_os_done = demo scene presented (was Ready + 2 s). Checked all OS-booting check_all items/claims: os_kvm (Ready+hello only), gt hook (own done), test_compositor (own DONE_RE), storage/sleep unaffected. Local on baseline+L+J2..J2d+J-proto+JB: accept_os default PASS, s-dp1080 + p-tc1 plain PASS, multi --mode os gpu PASS, hp-s/hp-p-tc1/compositor/desktop PASS.
REMOVES J3:gtBoot line in kernel.fs (moved into the GPU proc, agreed with J3).
REMOVES J2:intel_hpd.fs mdBind closure assignments gpuOutModeCountHook/AtHook, gpuDoOutService/Enable/Disable/Retrain, gpuOutQuiesce and 'gpuBindIntel <- fun () -> mdBind ()' (direct calls instead, agreed with J2; the gpu_out.fs decls stay unused until J2 drops them).
REMOVES L:ap.fs panicReport gpuDoFlush call (replaced by gpuPanicFlush ()).
REMOVES base: (= J) kernel.fs boot-time gpuDetectIvshmemFake/gpuDetectFakeDisplay/gpuDetect/drawGpuTestBars/gfxAfterBind and the BGA 640x480 set (J's own; detection + bind now run in the GPU proc, gpu_main.fs gpuDetectAndBind). Resubmit (12-16 06:xx): scripts/test_os_desktop.sh puts the QMP socket at $HOME/.cache/fsc-qmp/<pid>-<dev>.sock when $d/qmp.sock is over 100 bytes (under a gate pin root it exceeded the 107-byte UNIX socket limit and QEMU refused to start); overlay 3-way merged onto the current chain (La).

## Claims (tests)

    bash scripts/test_compositor.sh
    bash scripts/test_os_desktop.sh
    NAME=hp-s EXTRA_MODEL_ARGS="--ext-sink dp:1920x1080" CTL_SCRIPT=fakegpu/harness/reference/j2/hp2.ctl DONE_RE_CTL="plugged: pipe B lit \(#5\)|KERNEL PANIC" TIMEOUT=200 bash fakegpu/harness/accept_modeset.sh
    NAME=hp-p-tc1 EXTRA_MODEL_ARGS="--platform adl-p --ext-sink dp:1920x1080 --ext-port tc1 --tc-mode dp-alt" CTL_SCRIPT=fakegpu/harness/reference/j2/hp-tc.ctl DONE_RE_CTL="retrained \(#3\)|FAILED|KERNEL PANIC" TIMEOUT=200 bash fakegpu/harness/accept_modeset.sh
    NAME=s-dp1080 EXTRA_MODEL_ARGS="--ext-sink dp:1920x1080" bash fakegpu/harness/accept_modeset.sh
    bash fakegpu/harness/accept_os.sh
    bash harness/multi/multi.sh --mode os gpu

## Selftest of this exact set

(no PASS record for this set's edits + claims + --after chain)

## Latest selftest of this track (may be for an earlier version of the set)

(none found)

## Layout

- files/: the set's version of every changed file at its repo-relative path
- changes.diff: the set's diff against its base baseline (apply with patch -p1 or re-submit the files/ dir as an overlay)

NOT CAPTURED (PNG goldens excluded by the wind-down rule; regenerate with UPDATE_GOLDEN=1 and check by eye): fakegpu/harness/reference/os_desktop_bochs.png (18602 bytes); fakegpu/harness/reference/os_desktop_virtio.png (18632 bytes); 
