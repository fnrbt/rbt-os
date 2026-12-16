[<AutoOpen>]
module GtFw
// GuC/HuC images through V's firmware service (fwsvc.fs): ESP:/firmware/<name>,
// replied with a buf this proc owns.  gtFwGet name sizeOut -> buf (0 = none).
let mutable gtFwReply = 0
let gtFwTimeoutUs = 5000000

let gtFwGet (name: string) (sizeOut: int[]) =
    sizeOut.[0] <- 0
    if gtFwReply = 0 then gtFwReply <- fwClientOpen ()
    let r = fwLoad gtFwReply name gtFwTimeoutUs
    if r > 0 then
        sizeOut.[0] <- bufLen r
        r
    else
        putS "[GT-GUC] firmware "
        putS name
        putS ": fwsvc status "
        putd r
        nl ()
        0
