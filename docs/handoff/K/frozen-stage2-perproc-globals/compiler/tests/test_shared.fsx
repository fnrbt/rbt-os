// Track K: [<Shared>] module values (scalars only) compile and behave as globals.
[<Shared>]
let mutable sharedCounter = 0
[<Shared>]
let mutable sharedFlag = false
let bump () = sharedCounter <- sharedCounter + 1
bump ()
bump ()
sharedFlag <- true
printfn "shared %d %b" sharedCounter sharedFlag
if sharedCounter = 2 && sharedFlag then 0 else 1
