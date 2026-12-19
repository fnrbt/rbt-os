module RbtSmpYieldStress

let private worker (id: int) =
    let mutable last = cycles ()
    for n in 1 .. 200000 do
        yield_ ()
        if n % 10000 = 0 then
            let now = cycles ()
            putS "[YS] p="; putd id
            putS " n="; putd n
            putS " cpu="; putd (getLapicId ())
            putS " tsc/yield="; putdU (int64 (now - last) / 10000L)
            nl ()
            last <- now
    putS "[YS] done\n"

let start () =
    for id in 0 .. 1 do
        let cpu = id % smpCpusOnline
        let pid = spawnWith "yield-stress" cpu (heapSize 0L<bytes>) 0L<bytes> id worker
        if int pid = 0 then kernelPanic "yield stress spawn"
