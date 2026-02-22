/// Primitive operation types and shared type representation for the F# compiler IR
module Fsc.Types

/// Width of integer operations
type Width = W8 | W16 | W32 | W64

/// Comparison operations
type CmpOp = Eq | Ne | Lt | Le | Gt | Ge

/// Sized arithmetic/logic/float operations
type Op =
    // Integer (width-explicit)
    | IAdd of Width | ISub of Width | IMul of Width
    | IDiv of Width | IDivU of Width
    | IRem of Width | IRemU of Width
    | IAnd of Width | IOr of Width | IXor of Width
    | IShl of Width | IShr of Width | IShrU of Width
    | ICmp of Width * CmpOp | ICmpU of Width * CmpOp
    | INeg of Width | INot of Width
    // Float (always 64-bit)
    | FAdd | FSub | FMul | FDiv | FRem | FNeg | FCmp of CmpOp

/// Type representation shared across IR levels
type Ty =
    | TInt of Width
    | TFloat
    | TBool
    | TString
    | TUnit
    | TChar
    | TTuple of Ty list
    | TArray of Ty
    | TFun of Ty * Ty
    | TNamed of string
    | TGeneric of string
    | TObject
    | TByRef of Ty
    | TUnknown

let rec prettyTy = function
    | TInt w -> sprintf "i%A" w
    | TFloat -> "f64"
    | TBool -> "bool"
    | TString -> "string"
    | TUnit -> "unit"
    | TChar -> "char"
    | TTuple ts -> sprintf "(%s)" (ts |> List.map prettyTy |> String.concat " * ")
    | TArray t -> sprintf "%s[]" (prettyTy t)
    | TFun(a, r) -> sprintf "%s -> %s" (prettyTy a) (prettyTy r)
    | TNamed n -> n
    | TGeneric n -> sprintf "'%s" n
    | TObject -> "obj"
    | TByRef t -> sprintf "byref<%s>" (prettyTy t)
    | TUnknown -> "?"
