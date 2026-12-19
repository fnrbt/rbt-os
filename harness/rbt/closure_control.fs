// Large chain sharing three mutable captures. Reads in f8 must observe the
// preceding calls, not the state with which the containing closure was entered.
let bigProc (a: int) (b: int) =
    let mutable s1 = 0
    let mutable s2 = 0
    let mutable s3 = 0
    let f1 (x: int) = s1 <- x; s1 + a
    let f2 (x: int) = s2 <- f1 x; s2 + b
    let f3 (x: int) =
        let value = f2 x
        s3 <- value
        value
    let f4 () = f3 10
    let f5 () = f4 () + f1 5
    let f6 () = f5 () + f2 3
    let f7 () = f6 () + f3 1
    let f8 () =
        let value = f7 ()
        value + s1 + s2 + s3
    let f9 (x: int) =
        s1 <- x
        f8 () + f7 () + f6 ()
    let f10 () = f9 42
    let f11 () = f10 () + f9 7
    let f12 () = f11 () + f10 ()
    let f13 () = f12 () + f11 ()
    let f14 () = f13 () + f12 ()
    let f15 () = f14 () + f13 ()
    let f16 () = f15 () + f14 ()
    let f17 () = f16 () + f15 ()
    let f18 () = f17 () + f16 ()
    let f19 () = f18 () + f17 ()
    let f20 () = f19 () + f18 ()
    f20 ()

// The inner recursive closure captures outer's current arguments and calls it again.
let nested (f: int -> int) (init: int) =
    let rec outer (n: int) (acc: int) =
        if n <= 0 then acc
        else
            let v = f n
            let rec inner (m: int) (acc2: int) =
                if m <= 0 then outer (n - 1) acc2
                else inner (m - 1) (acc2 + v)
            inner 3 acc
    outer 5 init

let manyCaptures (a: int) (b: int) (c: int) (d: int) (e: int) (g: int) (h: int) =
    let rec outer (n: int) (acc: int) =
        if n <= 0 then acc
        else
            let v = a + b + c + d + e + g + h + n
            let rec inner (m: int) (acc2: int) =
                if m <= 0 then outer (n - 1) acc2
                else inner (m - 1) (acc2 + v + a + b + c)
            inner 2 acc
    outer 3 0

// The inner loop must carry its callback and current data through recursive calls.
let dirFold (rd: int -> int) (start: int) (init: int) (f: int -> int -> int) =
    let rec walkClusters (cluster: int) (acc: int) =
        if cluster <= 0 then acc
        else
            let data = rd cluster
            let rec scanEntries (off: int) (acc2: int) =
                if off >= 3 then walkClusters (cluster - 1) acc2
                else scanEntries (off + 1) (f acc2 (data + off))
            scanEntries 0 acc
    walkClusters start init

// The lifted recursive call needs more captures than fit in argument registers.
let wideCaptures (a: int) (b: int) (c: int) (d: int) (e: int) (g: int) (h: int) (i: int) (j: int) (k: int) (f: int -> int -> int) =
    let rec outer (n: int) (acc: int) =
        if n <= 0 then acc
        else
            let v = a + b + c + d + e + g + h + i + j + k + n
            let rec inner (m: int) (acc2: int) =
                if m <= 0 then outer (n - 1) acc2
                else
                    let x = f acc2 (v + a + b + c + d + e + g + h + i + j + k)
                    inner (m - 1) x
            inner 2 acc
    outer 3 0

let main (_: int) =
    let read (x: int) = x * 100
    let add (acc: int) (v: int) = acc + v
    let append (acc: int) (v: int) = acc * 2 + v
    // f9 contributes 59 + 13a + 9b and the outer chain sums 144 such calls.
    let large = if bigProc 5 3 = 21744 && bigProc -2 7 = 13824 then 0 else 1
    let smallRec = if nested (fun (x: int) -> x * 2) 0 = 90 then 0 else 2
    let manyRec = if manyCaptures 1 2 3 4 5 6 7 = 216 then 0 else 4
    let foldRec = if dirFold read 3 0 add = 1809 && dirFold read 2 1 append = 12000 then 0 else 8
    let wideRec = if wideCaptures 1 2 3 4 5 6 7 8 9 10 add = 672 then 0 else 16
    large + smallRec + manyRec + foldRec + wideRec
