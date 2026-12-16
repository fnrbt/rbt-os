// S1 bring-up on the ported base.fs: UART + console from base.fs, a banner, a few
// formatted values, the log ring, then halt.
[<AutoOpen>]
module S1Main

let main () : int64 =
    uartInit ()
    putS "[S1] rbt kernel up\n"
    putS "[S1] putd "
    putd 42
    putS " "
    putd (-7)
    putS " putx32 "
    putx32 0x1234ABCD
    putS " putx "
    putx 0x0123456789ABCDEFL
    nl ()
    putS "[S1] logRingPos="
    putd logRingPos
    nl ()
    putS "[S1] halt\n"
    cpuCli ()
    while true do cpuHlt ()
    0L
