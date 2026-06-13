/// GC storm: allocate far more than the 4 MB young space as garbage, while
/// holding two live records that must survive collection (and possibly be
/// moved, with their roots fixed up). If the GC works the program finishes
/// and prints "111 444"; if it aborts on heap-full or corrupts roots, it
/// crashes or prints garbage.
[<AutoOpen>]
module ExpGc

type Pair = { x: int; y: int }

let rec putN (n: int) : unit =
    if n >= 10 then putN (n / 10)
    win32Putc (48 + n % 10)

// two live roots, used AFTER the loop so they stay live across every GC safepoint
let a = { x = 111; y = 222 }
let b = { x = 333; y = 444 }

// ~6.4 MB of garbage (400k * 16-byte records) — forces many collections
let mutable i = 0
while i < 400000 do
    let g = { x = i; y = i }
    i <- i + 1

// if a/b survived (moved-and-fixed-up by the collector), this is "111 444"
let _ =
    putN a.x
    win32Putc 32
    putN b.y
    win32Putc 10
