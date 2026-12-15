[<AutoOpen>]
module WfFwLoad

// ============================================================================
// Firmware blobs from the boot ESP (track WF).  The build fetches the blobs
// from linux-firmware at a pinned commit (scripts/wifi_fw.sh) and puts them,
// decompressed, under \FW\ on the ESP with 8.3 names.  A driver proc calls
// wfFwLoad from its own proc: it opens the ESP partition through the block
// layer (bdev rings to the disk driver proc), walks \FW\NAME and reads the
// file into a buf (out of every GC heap, physically contiguous, refcounted).
// The caller owns the returned handle (bufLen = file size), 0 = not found.
// ============================================================================

let wfFwEspWaitMs = 20000

// Wait for the storage stack to publish an ESP partition; -1 = none
let wfFwFindEsp () =
    let t0 = wfNowMs ()
    let mutable pi = partFind PART_ESP 0
    while pi < 0 && wfNowMs () - t0 < wfFwEspWaitMs do
        delayUs 20000
        pi <- partFind PART_ESP 0
    pi

// name: 11-char 8.3 directory entry name ("IWLSOA89UCO")
let wfFwLoad (name: string) =
    let pi = wfFwFindEsp ()
    if pi < 0 then
        putS "[FW] no ESP partition\n"
        0
    else
        let fc = fcOpen pi
        if fc = 0 then 0
        else
            let v = fatMount pi fc
            if v = 0 then
                putS "[FW] ESP not FAT\n"
                0
            else
                let names = pageAlloc ()
                nameSet names "FW         "
                nameSet (names + 11) name
                let found = fatWalk v fc names 2
                pageFree names
                if found = 0 then
                    putS "[FW] \\FW\\"
                    putS name
                    putS " not found\n"
                    0
                else
                    let clus = fcGet fc FC_FCLUS
                    let size = fcGet fc FC_FSIZE
                    let h = bufAlloc (size + 64)
                    if h <= 0 then 0
                    else
                        let dst = bufAddr h
                        let mutable pos = 0
                        let st = fatReadStream v fc clus size (fun a n ->
                            memCopy (dst + pos) a n
                            pos <- pos + n)
                        if st <> 0 || pos <> size then
                            putS "[FW] read error "
                            putS name
                            nl ()
                            bufRelease h
                            0
                        else
                            bufSetLen h size
                            putS "[FW] loaded \\FW\\"
                            putS name
                            putS " "
                            putd size
                            putS " bytes\n"
                            h
