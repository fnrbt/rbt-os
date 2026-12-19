module NestedModuleState

// These bindings deliberately shadow names in the nested modules.
let mutable x = 100L
let count = 1000

module M =
    let mutable x = 0L
    let f () = x <- 5L; x
    let st = [| 0L; 0L |]
    let bump () = st.[1] <- st.[1] + 1L; st.[1]

    module Inner =
        let mutable count = 0
        let tick () = count <- count + 1; count

let st = [| 40L; 41L; 42L |]
let readTopX () = x

let main (addr: int64) : int =
    ptrWrite64 addr (M.f ())
    ptrWrite64 (addr + 8L) M.x
    M.x <- 9L
    ptrWrite64 (addr + 16L) M.x
    ptrWrite64 (addr + 24L) (M.bump ())
    ptrWrite64 (addr + 32L) (M.bump ())
    ptrWrite64 (addr + 40L) (int64 (M.Inner.tick ()))
    ptrWrite64 (addr + 48L) (int64 (M.Inner.tick ()))
    ptrWrite64 (addr + 56L) (int64 M.Inner.count)
    ptrWrite64 (addr + 64L) x
    ptrWrite64 (addr + 72L) (readTopX ())
    x <- 101L
    ptrWrite64 (addr + 80L) x
    ptrWrite64 (addr + 88L) M.x
    ptrWrite64 (addr + 96L) (M.f ())
    ptrWrite64 (addr + 104L) x
    ptrWrite64 (addr + 112L) (int64 count)
    ptrWrite64 (addr + 120L) (int64 M.Inner.count)
    ptrWrite64 (addr + 128L) st.[2]
    ptrWrite64 (addr + 136L) M.st.[1]
    0
