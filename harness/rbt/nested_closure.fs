let main (_: int) =
    // Minimal test: nested closures similar to jfsProc
    let outerFunc (a: int) (b: int) =
        let mutable state1 = 0
        let mutable state2 = 0
    
        let helper1 (x: int) =
            state1 <- x
            state1 + a
    
        let helper2 (x: int) =
            state2 <- helper1 x
            state2 + b
    
        let helper3 () =
            let v = helper2 10
            state1 + state2 + v
    
        helper3 ()
    
    let result = outerFunc 5 3
    if result = 43 then 0 else 1
