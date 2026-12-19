type Shape = Circle of int | Rectangle of int * int | Triangle of int * int * int
type Expr = Num of int | Add of Expr * Expr | Mul of Expr * Expr
let perimeter shape =
    match shape with
    | Circle r -> 6 * r
    | Rectangle (w, h) -> 2 * (w + h)
    | Triangle (a, b, c) -> a + b + c
let describe shape =
    match shape with
    | Circle _ -> "circle"
    | Rectangle _ -> "rectangle"
    | Triangle _ -> "triangle"
let rec eval expr =
    match expr with
    | Num n -> n
    | Add (a, b) -> eval a + eval b
    | Mul (a, b) -> eval a * eval b
let main (_: int) =
    let shapes = [Circle 5; Rectangle (3, 4); Triangle (3, 4, 5); Circle 10; Rectangle (1, 1)]
    let total = List.fold (fun acc s -> acc + perimeter s) 0 shapes
    let e = Mul (Add (Num 2, Num 3), Add (Num 4, Num 1))
    let e2 = Add (Mul (Add (Num 1, Num 2), Add (Num 3, Num 4)), Mul (Add (Num 5, Num 6), Add (Num 7, Num 8)))
    if total = 120 && describe (Circle 5) = "circle" && describe (Rectangle (3, 4)) = "rectangle" && describe (Triangle (3, 4, 5)) = "triangle" && eval e = 25 && eval e2 = 186 then 0 else 1
