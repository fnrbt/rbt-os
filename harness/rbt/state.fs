let main (_: int) =
    // Test 4: Closures, mutable state, and iterative algorithms
    // Accumulator factory
    let makeCounter start =
        let mutable count = start
        let inc () =
            count <- count + 1
            count
        let get () = count
        (inc, get)
    
    let (inc1, get1) = makeCounter 0
    let (inc2, get2) = makeCounter 100
    
    let _ = inc1 ()
    let _ = inc1 ()
    let _ = inc1 ()
    let _ = inc2 ()
    
    printfn "counter1 = %d" (get1 ())
    printfn "counter2 = %d" (get2 ())
    
    // Newton's method for integer square root
    let isqrt n =
        if n <= 1 then n
        else
            let mutable x = n / 2
            let mutable prev = 0
            while x <> prev do
                prev <- x
                x <- (x + n / x) / 2
            x
    
    printfn "isqrt(100) = %d" (isqrt 100)
    printfn "isqrt(144) = %d" (isqrt 144)
    printfn "isqrt(10000) = %d" (isqrt 10000)
    printfn "isqrt(2) = %d" (isqrt 2)
    
    // Sieve-like prime check
    let isPrime n =
        if n < 2 then false
        else
            let mutable i = 2
            let mutable result = true
            while i * i <= n do
                if n % i = 0 then result <- false
                i <- i + 1
            result
    
    // Count primes up to 100
    let mutable primeCount = 0
    let mutable k = 2
    while k <= 100 do
        if isPrime k then
            primeCount <- primeCount + 1
        k <- k + 1
    
    printfn "primes up to 100: %d" primeCount
    
    // GCD
    let rec gcd a b =
        if b = 0 then a
        else gcd b (a % b)
    
    printfn "gcd(48, 18) = %d" (gcd 48 18)
    printfn "gcd(100, 75) = %d" (gcd 100 75)
    printfn "gcd(17, 13) = %d" (gcd 17 13)
    if get1 () = 3 && get2 () = 101 && isqrt 100 = 10 && isqrt 144 = 12 && isqrt 10000 = 100 && isqrt 2 = 1 && primeCount = 25 && gcd 48 18 = 6 && gcd 100 75 = 25 && gcd 17 13 = 1 then 0 else 1
