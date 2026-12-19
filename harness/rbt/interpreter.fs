// Test 6: A small interpreter for a stack-based language
type Instr =
    | Push of int
    | Add
    | Mul
    | Dup
    | Swap
    | Over
    | Nip
let main (_: int) =
    
    let rec exec instrs stack =
        match instrs with
        | [] -> stack
        | instr :: rest ->
            match instr with
            | Push n -> exec rest (n :: stack)
            | Add ->
                match stack with
                | a :: b :: s -> exec rest ((a + b) :: s)
                | _ -> stack
            | Mul ->
                match stack with
                | a :: b :: s -> exec rest ((a * b) :: s)
                | _ -> stack
            | Dup ->
                match stack with
                | a :: s -> exec rest (a :: a :: s)
                | _ -> stack
            | Swap ->
                match stack with
                | a :: b :: s -> exec rest (b :: a :: s)
                | _ -> stack
            | Over ->
                match stack with
                | a :: b :: s -> exec rest (b :: a :: b :: s)
                | _ -> stack
            | Nip ->
                match stack with
                | a :: _ :: s -> exec rest (a :: s)
                | _ -> stack
    
    // Compute (3 + 4) * (5 + 6) = 77
    let prog1 = [Push 3; Push 4; Add; Push 5; Push 6; Add; Mul]
    let result1 = exec prog1 []
    match result1 with
    | r :: _ -> printfn "prog1 = %d" r
    | [] -> printfn "empty stack"
    
    // Compute fibonacci(10) iteratively on the stack
    // Start with [1; 0], then repeatedly: over, add (which gives [fib(n+1); fib(n)])
    let mutable prog2 = [Push 0; Push 1]
    let mutable i = 0
    while i < 10 do
        prog2 <- prog2 @ [Over; Add]
        i <- i + 1
    // Stack should have fib(11) on top, fib(10) below
    let result2 = exec prog2 []
    match result2 with
    | top :: below :: _ -> printfn "fib stack: top=%d below=%d" top below
    | _ -> printfn "unexpected"
    
    // Compute 2^10 = 1024 using dup+mul
    let mutable prog3 = [Push 2]
    let mutable j = 0
    while j < 10 do
        prog3 <- prog3 @ [Dup; Mul]
        j <- j + 1
    let result3 = exec prog3 []
    match result3 with
    | r :: _ -> printfn "2^1024 = %d" r  // will overflow, that's fine
    | [] -> printfn "empty"
    
    // Simple: push 10 numbers and sum them
    let rec buildPush n acc =
        if n = 0 then acc
        else buildPush (n - 1) (Push n :: acc)
    
    let pushAll = buildPush 10 []
    // After pushing 1..10, we need 9 Adds
    let rec repeat n x acc =
        if n = 0 then acc
        else repeat (n - 1) x (x :: acc)
    
    let prog4 = pushAll @ repeat 9 Add []
    let result4 = exec prog4 []
    match result4 with
    | r :: _ -> printfn "sum 1..10 = %d" r
    | [] -> printfn "empty"
    if result1 = [77] && result2 = [1; 0] && result3 = [0] && result4 = [55] then 0 else 1
