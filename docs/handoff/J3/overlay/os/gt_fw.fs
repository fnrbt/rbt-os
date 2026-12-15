[<AutoOpen>]
module GtFw
// INTERIM (local testing only, never submitted): firmware images from QEMU
// fw_cfg files opt/fsc/fw/<name>.  The submitted version asks V's fwsvc
// (ESP:/firmware/i915/<name>, a granted buf).
// gtFwGet name sizeOut -> buf handle (0 = not found); sizeOut.[0] = bytes.

let gtFwFind (name: string) (sizeOut: int[]) =
    if fwcfgPresent () = 0 then 0
    else
        fwcfgSel 0x19
        let count = fwcfgBE 4
        let mutable found = 0
        let mutable i = 0
        while i < count && i < 4096 do
            let sz = fwcfgBE 4
            let sel = fwcfgBE 2
            let _ = fwcfgBE 2
            if fwcfgNameIs name = 1 && found = 0 then
                found <- sel
                sizeOut.[0] <- sz
            i <- i + 1
        found

let gtFwRead (sel: int) (dst: int) (bytes: int) =
    fwcfgSel sel
    let mutable i = 0
    while i < bytes do
        ptrWrite8 (dst + i) (fwcfgByte ())
        i <- i + 1

let gtFwGet (name: string) (sizeOut: int[]) =
    sizeOut.[0] <- 0
    let sel = gtFwFind name sizeOut
    if sel = 0 || sizeOut.[0] <= 0 then 0
    else
        let h = bufAlloc sizeOut.[0]
        if h <> 0 then gtFwRead sel (bufAddr h) sizeOut.[0]
        h
