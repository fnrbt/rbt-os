type Event = Always of int | Never | Choose of Event * Event
let rec trySync evt =
    match evt with
    | Always v -> v
    | Never -> -1
    | Choose (a, b) ->
        let r = trySync a
        if r <> -1 then r else trySync b
let main (_: int) =
    let store = Array.create 10 0
    let set i v = store.[i] <- v
    let get i = store.[i]
    let findNonZero () =
        let mutable i = 0
        let mutable found = -1
        while i < 10 && found = -1 do
            if get i <> 0 then found <- i
            i <- i + 1
        found
    set 3 42
    set 7 99
    let before = findNonZero ()
    let event = Choose (Never, Always 77)
    if before = 3 && findNonZero () = 3 && get 3 = 42 && trySync event = 77 && get 7 = 99 then 0 else 1
