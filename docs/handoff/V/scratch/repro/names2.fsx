let h (a: int) = a * 3
let arrx = [| 5; 6; 7 |]
let f_addr (x: int) =
    let addr = x + 1
    let a = h addr
    let b = arrx.[addr]
    let c = (fun y -> y + addr) 4
    let opc = if h addr = 6 then 2 elif arrx.[addr] = 7 then 1 else 0
    if opc <> 2 || addr <> 2 || a <> 6 || b <> 7 || c <> 6 then printfn "BAD addr opc=%d v=%d a=%d b=%d c=%d" opc addr a b c else printfn "ok addr"
f_addr 1
let f_alloc (x: int) =
    let alloc = x + 1
    let a = h alloc
    let b = arrx.[alloc]
    let c = (fun y -> y + alloc) 4
    let opc = if h alloc = 6 then 2 elif arrx.[alloc] = 7 then 1 else 0
    if opc <> 2 || alloc <> 2 || a <> 6 || b <> 7 || c <> 6 then printfn "BAD alloc opc=%d v=%d a=%d b=%d c=%d" opc alloc a b c else printfn "ok alloc"
f_alloc 1
let f_arr (x: int) =
    let arr = x + 1
    let a = h arr
    let b = arrx.[arr]
    let c = (fun y -> y + arr) 4
    let opc = if h arr = 6 then 2 elif arrx.[arr] = 7 then 1 else 0
    if opc <> 2 || arr <> 2 || a <> 6 || b <> 7 || c <> 6 then printfn "BAD arr opc=%d v=%d a=%d b=%d c=%d" opc arr a b c else printfn "ok arr"
f_arr 1
let f_box (x: int) =
    let box = x + 1
    let a = h box
    let b = arrx.[box]
    let c = (fun y -> y + box) 4
    let opc = if h box = 6 then 2 elif arrx.[box] = 7 then 1 else 0
    if opc <> 2 || box <> 2 || a <> 6 || b <> 7 || c <> 6 then printfn "BAD box opc=%d v=%d a=%d b=%d c=%d" opc box a b c else printfn "ok box"
f_box 1
let f_builtin (x: int) =
    let builtin = x + 1
    let a = h builtin
    let b = arrx.[builtin]
    let c = (fun y -> y + builtin) 4
    let opc = if h builtin = 6 then 2 elif arrx.[builtin] = 7 then 1 else 0
    if opc <> 2 || builtin <> 2 || a <> 6 || b <> 7 || c <> 6 then printfn "BAD builtin opc=%d v=%d a=%d b=%d c=%d" opc builtin a b c else printfn "ok builtin"
f_builtin 1
let f_call (x: int) =
    let call = x + 1
    let a = h call
    let b = arrx.[call]
    let c = (fun y -> y + call) 4
    let opc = if h call = 6 then 2 elif arrx.[call] = 7 then 1 else 0
    if opc <> 2 || call <> 2 || a <> 6 || b <> 7 || c <> 6 then printfn "BAD call opc=%d v=%d a=%d b=%d c=%d" opc call a b c else printfn "ok call"
f_call 1
let f_ccall (x: int) =
    let ccall = x + 1
    let a = h ccall
    let b = arrx.[ccall]
    let c = (fun y -> y + ccall) 4
    let opc = if h ccall = 6 then 2 elif arrx.[ccall] = 7 then 1 else 0
    if opc <> 2 || ccall <> 2 || a <> 6 || b <> 7 || c <> 6 then printfn "BAD ccall opc=%d v=%d a=%d b=%d c=%d" opc ccall a b c else printfn "ok ccall"
f_ccall 1
let f_closure (x: int) =
    let closure = x + 1
    let a = h closure
    let b = arrx.[closure]
    let c = (fun y -> y + closure) 4
    let opc = if h closure = 6 then 2 elif arrx.[closure] = 7 then 1 else 0
    if opc <> 2 || closure <> 2 || a <> 6 || b <> 7 || c <> 6 then printfn "BAD closure opc=%d v=%d a=%d b=%d c=%d" opc closure a b c else printfn "ok closure"
f_closure 1
let f_env (x: int) =
    let env = x + 1
    let a = h env
    let b = arrx.[env]
    let c = (fun y -> y + env) 4
    let opc = if h env = 6 then 2 elif arrx.[env] = 7 then 1 else 0
    if opc <> 2 || env <> 2 || a <> 6 || b <> 7 || c <> 6 then printfn "BAD env opc=%d v=%d a=%d b=%d c=%d" opc env a b c else printfn "ok env"
f_env 1
let f_field (x: int) =
    let field = x + 1
    let a = h field
    let b = arrx.[field]
    let c = (fun y -> y + field) 4
    let opc = if h field = 6 then 2 elif arrx.[field] = 7 then 1 else 0
    if opc <> 2 || field <> 2 || a <> 6 || b <> 7 || c <> 6 then printfn "BAD field opc=%d v=%d a=%d b=%d c=%d" opc field a b c else printfn "ok field"
f_field 1
let f_obj (x: int) =
    let obj = x + 1
    let a = h obj
    let b = arrx.[obj]
    let c = (fun y -> y + obj) 4
    let opc = if h obj = 6 then 2 elif arrx.[obj] = 7 then 1 else 0
    if opc <> 2 || obj <> 2 || a <> 6 || b <> 7 || c <> 6 then printfn "BAD obj opc=%d v=%d a=%d b=%d c=%d" opc obj a b c else printfn "ok obj"
f_obj 1
let f_op (x: int) =
    let op = x + 1
    let a = h op
    let b = arrx.[op]
    let c = (fun y -> y + op) 4
    let opc = if h op = 6 then 2 elif arrx.[op] = 7 then 1 else 0
    if opc <> 2 || op <> 2 || a <> 6 || b <> 7 || c <> 6 then printfn "BAD op opc=%d v=%d a=%d b=%d c=%d" opc op a b c else printfn "ok op"
f_op 1
let f_tag (x: int) =
    let tag = x + 1
    let a = h tag
    let b = arrx.[tag]
    let c = (fun y -> y + tag) 4
    let opc = if h tag = 6 then 2 elif arrx.[tag] = 7 then 1 else 0
    if opc <> 2 || tag <> 2 || a <> 6 || b <> 7 || c <> 6 then printfn "BAD tag opc=%d v=%d a=%d b=%d c=%d" opc tag a b c else printfn "ok tag"
f_tag 1
let f_q (x: int) =
    let q = x + 1
    let a = h q
    let b = arrx.[q]
    let c = (fun y -> y + q) 4
    let opc = if h q = 6 then 2 elif arrx.[q] = 7 then 1 else 0
    if opc <> 2 || q <> 2 || a <> 6 || b <> 7 || c <> 6 then printfn "BAD q opc=%d v=%d a=%d b=%d c=%d" opc q a b c else printfn "ok q"
f_q 1
