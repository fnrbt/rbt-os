    // virtio-gpu (opt/fsc/hv/gpu = "WxH") plus virtio-input keyboard and
    // tablet: a window in the compositor. Until J's GPU proc takes clients, a
    // stub compositor blits it to GOP. Input: compositor -> gpu backend ->
    // input backends (rings).
    let gw = hvFwcfgNum "opt/fsc/hv/gpu"
    if gw > 0 then
        let gh0 = hvFwcfgNum2 "opt/fsc/hv/gpu"
        let gh = if gh0 > 0 then gh0 else 768
        let kbdEv = ringCreate 256
        let tabEv = ringCreate 256
        let kbdRing = ringCreate HV_RING_CAP
        let kbdUp = ringCreate HV_RING_CAP
        let kbdPid = spawnWith 262144 0 0 (fun () -> hvInputProc kbdRing kbdUp 4 kbdEv)
        vioAdd vm 4 18 11 2 0 kbdRing kbdUp
        ptrWrite64 (vioSlot vm 4 + VIO_KIND) 1
        vmAddUp vm kbdUp
        let tabRing = ringCreate HV_RING_CAP
        let tabUp = ringCreate HV_RING_CAP
        let tabPid = spawnWith 262144 0 0 (fun () -> hvInputProc tabRing tabUp 5 tabEv)
        vioAdd vm 5 18 12 2 0 tabRing tabUp
        ptrWrite64 (vioSlot vm 5 + VIO_KIND) 2
        vmAddUp vm tabUp
        let gpuRing = ringCreate HV_RING_CAP
        let gpuUp = ringCreate HV_RING_CAP
        let conn = ringCreate 16
        vmAddExtra vm kbdEv
        vmAddExtra vm tabEv
        vmAddExtra vm conn
        let stubPid = spawnWith 262144 0 0 (fun () -> hvStubCompProc conn)
        let gpuPid = spawnWith 262144 0 0 (fun () -> hvGpuProc gpuRing gpuUp 3 conn kbdEv tabEv gw gh)
        vioAdd vm 3 16 10 2 0 gpuRing gpuUp
        vmAddUp vm gpuUp
        ptrWrite32 (vioSlot vm 3 + VIO_CFG + 8) 1          // num_scanouts
        putS "[HV] virtio-gpu pid="
        putd gpuPid
        putS " kbd pid="
        putd kbdPid
        putS " tablet pid="
        putd tabPid
        putS " stub compositor pid="
        putd stubPid
        putS " mode "
        putd gw
        putc 120
        putd gh
        nl ()
