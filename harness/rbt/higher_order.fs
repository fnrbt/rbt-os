let main (_: int) =
    // Test 1: Fibonacci, factorial, and higher-order functions
    let rec fib n =
        if n <= 1 then n
        else fib (n - 1) + fib (n - 2)
    
    let rec factorial n =
        if n <= 1 then 1
        else n * factorial (n - 1)
    
    // Higher-order: apply a function n times
    let rec applyN f n x =
        if n = 0 then x
        else applyN f (n - 1) (f x)
    
    let double x = x * 2
    let inc x = x + 1
    
    printfn "fib(10) = %d" (fib 10)
    printfn "fib(20) = %d" (fib 20)
    printfn "factorial(10) = %d" (factorial 10)
    printfn "applyN double 5 1 = %d" (applyN double 5 1)
    printfn "applyN inc 100 0 = %d" (applyN inc 100 0)
    
    // Compose functions
    let compose f g x = f (g x)
    let quadruple = compose double double
    printfn "quadruple 7 = %d" (quadruple 7)
    
    // Currying
    let add a b = a + b
    let add10 = add 10
    let add20 = add 20
    printfn "add10 5 = %d" (add10 5)
    printfn "add20 5 = %d" (add20 5)
    if fib 10 = 55 && fib 20 = 6765 && factorial 10 = 3628800 && applyN double 5 1 = 32 && applyN inc 100 0 = 100 && quadruple 7 = 28 && add10 5 = 15 && add20 5 = 25 then 0 else 1
