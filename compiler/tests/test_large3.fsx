// Test 3: Discriminated unions and pattern matching
type Shape =
    | Circle of int
    | Rectangle of int * int
    | Triangle of int * int * int

let perimeter shape =
    match shape with
    | Circle r -> 2 * 3 * r
    | Rectangle (w, h) -> 2 * (w + h)
    | Triangle (a, b, c) -> a + b + c

let describe shape =
    match shape with
    | Circle _ -> "circle"
    | Rectangle _ -> "rectangle"
    | Triangle _ -> "triangle"

let shapes = [Circle 5; Rectangle (3, 4); Triangle (3, 4, 5); Circle 10; Rectangle (1, 1)]

let rec processShapes lst =
    match lst with
    | [] -> ()
    | s :: rest ->
        printfn "%s: perimeter = %d" (describe s) (perimeter s)
        processShapes rest

processShapes shapes

let totalPerimeter = List.fold (fun acc s -> acc + perimeter s) 0 shapes
printfn "total perimeter = %d" totalPerimeter

// Nested pattern matching
type Expr =
    | Num of int
    | Add of Expr * Expr
    | Mul of Expr * Expr

let rec eval expr =
    match expr with
    | Num n -> n
    | Add (a, b) -> eval a + eval b
    | Mul (a, b) -> eval a * eval b

// (2 + 3) * (4 + 1) = 25
let e = Mul (Add (Num 2, Num 3), Add (Num 4, Num 1))
printfn "eval = %d" (eval e)

// Deeper: ((1+2)*(3+4)) + ((5+6)*(7+8)) = 3*7 + 11*15 = 21 + 165 = 186
let e2 = Add (Mul (Add (Num 1, Num 2), Add (Num 3, Num 4)),
              Mul (Add (Num 5, Num 6), Add (Num 7, Num 8)))
printfn "eval2 = %d" (eval e2)
