let main (_: int) =
    let mutable fails = 0
    let check actual expected = if actual <> expected then fails <- fails + 1
    check (sprintf "a=%d b=%d c=%d" 1 2 3) "a=1 b=2 c=3"
    check (sprintf "a=%d b=%d c=%d d=%d e=%d" 1 2 3 4 5) "a=1 b=2 c=3 d=4 e=5"
    check (sprintf "%s-%d-%s" "x" 42 "y") "x-42-y"
    check (sprintf "%d,%d,%d" 4 5 6) "4,5,6"
    let p2 = sprintf "p2 %d %d"
    check (p2 7 8) "p2 7 8"
    check (sprintf "no args") "no args"
    check (sprintf "pct 100%% %d%%" 5) "pct 100% 5%"
    check (sprintf "%x|%d" 255 9) "ff|9"
    check (sprintf "%d%d%d%d" 1 2 3 4) "1234"
    check (sprintf "lit") "lit"
    fails
