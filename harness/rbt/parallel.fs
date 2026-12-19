let main (_: int) =
    // Test for parallel move bug in Goto handler
    // This tests that mutable variables survive while loop back-edges
    // with compound conditions (&&) after function calls
    
    let sideEffect (x: int) = x  // force a function call to trigger register spilling
    
    // Test 1: Simple while with compound condition
    let mutable i1 = 0
    let mutable found1 = -1
    while i1 < 10 && found1 = -1 do
        if sideEffect i1 = 5 then found1 <- i1
        i1 <- i1 + 1
    printfn "T1: found=%d i=%d" found1 i1  // expect: found=5 i=6
    
    // Test 2: Multiple mutable variables
    let mutable a = 0
    let mutable b = 0
    let mutable c = 0
    while a < 20 do
        b <- b + sideEffect a
        c <- c + 1
        a <- a + 1
    printfn "T2: a=%d b=%d c=%d" a b c  // expect: a=20 b=190 c=20
    
    // Test 3: Nested while with mutables
    let mutable total = 0
    let mutable outer = 0
    while outer < 5 do
        let mutable inner = 0
        while inner < 3 do
            total <- total + sideEffect (outer * 3 + inner)
            inner <- inner + 1
        outer <- outer + 1
    printfn "T3: total=%d" total  // expect: 0+1+2 + 3+4+5 + 6+7+8 + 9+10+11 + 12+13+14 = 105
    
    // Test 4: While loop where the found value should update
    let mutable idx = 0
    let mutable result = -1
    while idx < 100 && result = -1 do
        let v = sideEffect idx
        if v = 42 then result <- v * 10
        idx <- idx + 1
    printfn "T4: result=%d idx=%d" result idx  // expect: result=420 idx=43
    if found1 = 5 && i1 = 6 && a = 20 && b = 190 && c = 20 && total = 105 && result = 420 && idx = 43 then 0 else 1
