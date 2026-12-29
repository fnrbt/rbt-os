[<AutoOpen>]
module GtFw
// GuC/HuC images through V's firmware service (fwsvc.fs): ESP:/firmware/<name>,
// replied with a buf this proc owns.  gtFwGet name sizeOut -> buf (0 = none).
let gtFwTimeoutUs = 5000000

let gtFwGet (client: FwClient) (name: string) (sizeOut: int[]) =
    sizeOut.[0] <- 0
    let r = fwLoad client name gtFwTimeoutUs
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
