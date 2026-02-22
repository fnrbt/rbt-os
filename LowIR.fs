/// Low-level IR for code generation
/// Nested structure with virtual registers, Label/Goto for loops, MultiLabel for join points
module Fsc.LowIR

open Fsc.Types

/// Virtual register
type VReg = int

/// Atom - source operands
type Atom =
    | Lit of LIR.Literal
    | Vreg of VReg

/// Low-level expression (nested, like STG)
type Expr =
    // Bind value
    | LetAtom of VReg * Atom * Expr

    // Primitive operation
    | LetPrim of VReg * Op * Atom list * Expr

    // Calls
    | LetCall of VReg * target:Atom option * funcName:string * typeArgs:Ty list * returnTy:Ty * args:Atom list * Expr
    | LetClosureCall of VReg * closure:Atom * args:Atom list * returnTy:Ty * Expr
    | LetBuiltin of VReg * builtinName:string * args:Atom list * returnTy:Ty * Expr

    // Data
    | LetAlloc of VReg * typeName:string * tag:int * fields:Atom list * Expr
    | LetField of VReg * obj:Atom * idx:int * Expr
    | LetTag of VReg * obj:Atom * Expr
    | LetNewArray of VReg * ty:Ty * elems:Atom list * Expr
    | LetNewObj of VReg * ty:Ty * args:Atom list * Expr
    | LetMakeClosure of VReg * funcName:string * env:Atom list * Expr

    // Control flow
    | Case of Atom * Expr * Expr          // if-then-else
    | Return of Atom

    // Loop label and jump
    | Label of name:string * body:Expr    // Define a loop label
    | Goto of name:string                 // Jump back to loop label

    // Multi-block label (for join points with multiple callers)
    // First block is entry, rest are jump targets
    // VReg list = parameter VRegs to pre-allocate (empty for entry block)
    | MultiLabel of blocks:(string * VReg list * Expr) list

    // Exception handling
    | LetTry of body:Expr * catchVreg:VReg * catchBody:Expr * Expr
    | Throw of Atom

/// Function definition
type FunDef = {
    Name: string
    Params: VReg list
    Body: Expr
}

// ============================================================================
// Pretty printing
// ============================================================================

let prettyAtom = function
    | Lit(LIR.LInt n) -> sprintf "%d" n
    | Lit(LIR.LFloat f) -> sprintf "%f" f
    | Lit(LIR.LBool b) -> if b then "true" else "false"
    | Lit(LIR.LString s) -> sprintf "\"%s\"" s
    | Lit LIR.LUnit -> "()"
    | Lit(LIR.LChar c) -> sprintf "'%c'" c
    | Vreg r -> sprintf "v%d" r

let private ind s =
    s |> String.collect (fun c -> if c = '\n' then "\n  " else string c)

let rec prettyPrint (e: Expr) : string =
    match e with
    | LetAtom(r, a, body) ->
        sprintf "let v%d = %s in\n%s" r (prettyAtom a) (prettyPrint body)

    | LetPrim(r, op, args, body) ->
        sprintf "let v%d = %A(%s) in\n%s" r op
            (args |> List.map prettyAtom |> String.concat ", ")
            (prettyPrint body)

    | LetCall(r, target, funcName, _, _, args, body) ->
        let targetStr = target |> Option.map (fun t -> sprintf "(%s)." (prettyAtom t)) |> Option.defaultValue ""
        sprintf "let v%d = %s%s(%s) in\n%s" r targetStr funcName
            (args |> List.map prettyAtom |> String.concat ", ")
            (prettyPrint body)

    | LetClosureCall(r, closure, args, _, body) ->
        sprintf "let v%d = closurecall(%s)(%s) in\n%s" r (prettyAtom closure)
            (args |> List.map prettyAtom |> String.concat ", ")
            (prettyPrint body)

    | LetBuiltin(r, name, args, _, body) ->
        sprintf "let v%d = @%s(%s) in\n%s" r name
            (args |> List.map prettyAtom |> String.concat ", ")
            (prettyPrint body)

    | LetAlloc(r, typeName, tag, fields, body) ->
        sprintf "let v%d = alloc %s#%d(%s) in\n%s" r typeName tag
            (fields |> List.map prettyAtom |> String.concat ", ")
            (prettyPrint body)

    | LetField(r, obj, idx, body) ->
        sprintf "let v%d = (%s).%d in\n%s" r (prettyAtom obj) idx (prettyPrint body)

    | LetTag(r, obj, body) ->
        sprintf "let v%d = tag(%s) in\n%s" r (prettyAtom obj) (prettyPrint body)

    | LetNewArray(r, _, elems, body) ->
        sprintf "let v%d = [|%s|] in\n%s" r
            (elems |> List.map prettyAtom |> String.concat "; ")
            (prettyPrint body)

    | LetNewObj(r, ty, args, body) ->
        sprintf "let v%d = new %s(%s) in\n%s" r (prettyTy ty)
            (args |> List.map prettyAtom |> String.concat ", ")
            (prettyPrint body)

    | LetMakeClosure(r, funcName, env, body) ->
        sprintf "let v%d = mkclosure %s(%s) in\n%s" r funcName
            (env |> List.map prettyAtom |> String.concat ", ")
            (prettyPrint body)

    | Case(cond, thn, els) ->
        sprintf "if %s then\n  %s\nelse\n  %s" (prettyAtom cond)
            (ind (prettyPrint thn))
            (ind (prettyPrint els))

    | Return a -> sprintf "return %s" (prettyAtom a)

    | Label(name, body) ->
        sprintf "%s:\n%s" name (prettyPrint body)

    | Goto name ->
        sprintf "goto %s" name

    | MultiLabel blocks ->
        let bs = blocks |> List.map (fun (name, parms, body) ->
            let parmsStr = parms |> List.map (sprintf "v%d") |> String.concat ", "
            sprintf "%s(%s):\n  %s" name parmsStr (ind (prettyPrint body)))
        String.concat "\n" bs

    | LetTry(body, catchVreg, catchBody, inExpr) ->
        sprintf "try\n  %s\ncatch v%d ->\n  %s\nin\n%s"
            (ind (prettyPrint body)) catchVreg (ind (prettyPrint catchBody)) (prettyPrint inExpr)

    | Throw a -> sprintf "throw %s" (prettyAtom a)
