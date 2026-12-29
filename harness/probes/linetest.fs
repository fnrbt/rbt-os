[<AutoOpen>]
module LineTest

// ---------------------------------------------------------------------------
// Line-atomic console test (track Z; QEMU: -fw_cfg name=opt/fsc/linetest,
// string=<digit>): spawns 2 x digit procs. Each prints 40 lines built from
// several putS/putd pieces. Between the pieces even procs busy-wait (~2 ms),
// so other CPUs' procs print while a line is half built; odd procs yield_,
// so other procs run on the same CPU mid-line and the proc may resume on
// another CPU. Every line must arrive whole:
//   [LT<id>] n=<n> a=<id> b=<id> c=<id> end
// scripts/test_os_linetest.sh checks that no line holds another's piece.
// ---------------------------------------------------------------------------
let lineTestLines = 40
let lineTestGap1 () = spinUs 2000L<us>

let lineTestGap (id: int) =
    if (id &&& 1) = 1 then yield_ () else lineTestGap1 ()

let lineTestLine (id: int) (n: int) =
    putS "[LT"
    putd id
    putS "] n="
    putd n
    lineTestGap id
    putS " a="
    putd id
    lineTestGap id
    putS " b="
    putd id
    lineTestGap id
    putS " c="
    putd id
    putS " end\n"

let rec lineTestLoop (id: int) (n: int) =
    if n < lineTestLines then
        lineTestLine id n
        yield_ ()
        lineTestLoop id (n + 1)

let lineTestProc (id: int) =
    lineTestLoop id 0
    putS "[LINETEST] proc "
    putd id
    putS " done\n"

let lineTestStart () =
    let key = fwcfgFind "opt/fsc/linetest"
    if key <> 0 then
        fwcfgSel key
        let d = fwcfgByte () - 0x30
        if d > 0 && d <= 9 then
            putS "[LINETEST] procs="
            putd (d * 2)
            putS " lines="
            putd lineTestLines
            nl ()
            let mutable i = 0
            while i < d * 2 do
                let pid = Rt.spawnWith "linetest" (i % smpCpusOnline) (heapSize 1048576L<bytes>) 0L<bytes> i lineTestProc
                if pid = 0<pid> then kernelPanic "linetest spawn failed"
                i <- i + 1
