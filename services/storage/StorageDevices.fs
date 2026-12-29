module StorageDevices


let private kindOfBdev (k: int) =
    if k = BDEV_NVME then DiskAdmin.KindNVMe
    elif k = BDEV_AHCI then DiskAdmin.KindAHCI
    elif k = BDEV_USB then DiskAdmin.KindUSB
    elif k = BDEV_VIRTIO then DiskAdmin.KindVirtIO
    elif k = BDEV_SCSI then DiskAdmin.KindSCSI
    elif k = BDEV_SDHCI then DiskAdmin.KindSDHCI
    else DiskAdmin.KindMemory

let private registerDisk reg devIndex protectedDisk =
    let mediaRo = bdevFlags devIndex &&& BDEV_READ_ONLY <> 0
    let writable = not mediaRo && not protectedDisk
    let h = bdevOpenRaw devIndex writable
    if h = 0 then None
    else
        match BlockDevices.openBackend h (hBs h) writable with
        | None -> None
        | Some (backend, close) ->
            let rights = if writable then BlockCap.fullRights else BlockCap.readOnlyRights
            match BlockCap.create backend rights with
            | BlockCap.Err _ ->
                close ()
                None
            | BlockCap.Ok cap ->
                let cleanup () =
                    BlockCap.revoke cap
                    close ()
                match DiskAdmin.addBlockCap reg devIndex (kindOfBdev (bdevKind devIndex)) cap mediaRo protectedDisk with
                | DiskPart.Err _ ->
                    cleanup ()
                    None
                | DiskPart.Ok _ -> Some cleanup

/// Never give a disk editor a writable alias to an active store.
let openDiskAdmin (reserved: int -> bool) =
    let reg = DiskAdmin.createRegistry ()
    let cleanups = ResizeArray<unit -> unit>()
    for dev = 0 to bdevCount - 1 do
        let mutable protectedDisk = partScanDone = 0 || partCount = partMax
        let mutable pi = 0
        while pi < partCount && not protectedDisk do
            if partDev pi = dev then
                protectedDisk <- partKind pi = PART_ROOT_JFS || partKind pi = PART_ESP || reserved pi
            pi <- pi + 1
        match registerDisk reg dev protectedDisk with
        | Some cleanup -> cleanups.Add cleanup
        | None -> ()
    let cleanupAll () =
        for i = 0 to cleanups.Count - 1 do
            cleanups.[i] ()
    reg, cleanupAll
