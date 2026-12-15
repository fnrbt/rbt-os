let f_addr (x: int) =
    let addr = x + 1
    let opc = if addr = 1 then 2 elif addr = 2 then 1 else 0
    if opc <> 1 || addr <> 2 then printfn "BAD addr opc=%d v=%d" opc addr else printfn "ok addr"
f_addr 1
let f_aget (x: int) =
    let aget = x + 1
    let opc = if aget = 1 then 2 elif aget = 2 then 1 else 0
    if opc <> 1 || aget <> 2 then printfn "BAD aget opc=%d v=%d" opc aget else printfn "ok aget"
f_aget 1
let f_alloc (x: int) =
    let alloc = x + 1
    let opc = if alloc = 1 then 2 elif alloc = 2 then 1 else 0
    if opc <> 1 || alloc <> 2 then printfn "BAD alloc opc=%d v=%d" opc alloc else printfn "ok alloc"
f_alloc 1
let f_arr (x: int) =
    let arr = x + 1
    let opc = if arr = 1 then 2 elif arr = 2 then 1 else 0
    if opc <> 1 || arr <> 2 then printfn "BAD arr opc=%d v=%d" opc arr else printfn "ok arr"
f_arr 1
let f_box (x: int) =
    let box = x + 1
    let opc = if box = 1 then 2 elif box = 2 then 1 else 0
    if opc <> 1 || box <> 2 then printfn "BAD box opc=%d v=%d" opc box else printfn "ok box"
f_box 1
let f_builtin (x: int) =
    let builtin = x + 1
    let opc = if builtin = 1 then 2 elif builtin = 2 then 1 else 0
    if opc <> 1 || builtin <> 2 then printfn "BAD builtin opc=%d v=%d" opc builtin else printfn "ok builtin"
f_builtin 1
let f_call (x: int) =
    let call = x + 1
    let opc = if call = 1 then 2 elif call = 2 then 1 else 0
    if opc <> 1 || call <> 2 then printfn "BAD call opc=%d v=%d" opc call else printfn "ok call"
f_call 1
let f_ccall (x: int) =
    let ccall = x + 1
    let opc = if ccall = 1 then 2 elif ccall = 2 then 1 else 0
    if opc <> 1 || ccall <> 2 then printfn "BAD ccall opc=%d v=%d" opc ccall else printfn "ok ccall"
f_ccall 1
let f_closure (x: int) =
    let closure = x + 1
    let opc = if closure = 1 then 2 elif closure = 2 then 1 else 0
    if opc <> 1 || closure <> 2 then printfn "BAD closure opc=%d v=%d" opc closure else printfn "ok closure"
f_closure 1
let f_env (x: int) =
    let env = x + 1
    let opc = if env = 1 then 2 elif env = 2 then 1 else 0
    if opc <> 1 || env <> 2 then printfn "BAD env opc=%d v=%d" opc env else printfn "ok env"
f_env 1
let f_field (x: int) =
    let field = x + 1
    let opc = if field = 1 then 2 elif field = 2 then 1 else 0
    if opc <> 1 || field <> 2 then printfn "BAD field opc=%d v=%d" opc field else printfn "ok field"
f_field 1
let f_ilfld (x: int) =
    let ilfld = x + 1
    let opc = if ilfld = 1 then 2 elif ilfld = 2 then 1 else 0
    if opc <> 1 || ilfld <> 2 then printfn "BAD ilfld opc=%d v=%d" opc ilfld else printfn "ok ilfld"
f_ilfld 1
let f_obj (x: int) =
    let obj = x + 1
    let opc = if obj = 1 then 2 elif obj = 2 then 1 else 0
    if opc <> 1 || obj <> 2 then printfn "BAD obj opc=%d v=%d" opc obj else printfn "ok obj"
f_obj 1
let f_op (x: int) =
    let op = x + 1
    let opc = if op = 1 then 2 elif op = 2 then 1 else 0
    if opc <> 1 || op <> 2 then printfn "BAD op opc=%d v=%d" opc op else printfn "ok op"
f_op 1
let f_tag (x: int) =
    let tag = x + 1
    let opc = if tag = 1 then 2 elif tag = 2 then 1 else 0
    if opc <> 1 || tag <> 2 then printfn "BAD tag opc=%d v=%d" opc tag else printfn "ok tag"
f_tag 1
let f_tagtest (x: int) =
    let tagtest = x + 1
    let opc = if tagtest = 1 then 2 elif tagtest = 2 then 1 else 0
    if opc <> 1 || tagtest <> 2 then printfn "BAD tagtest opc=%d v=%d" opc tagtest else printfn "ok tagtest"
f_tagtest 1
let f_typetest (x: int) =
    let typetest = x + 1
    let opc = if typetest = 1 then 2 elif typetest = 2 then 1 else 0
    if opc <> 1 || typetest <> 2 then printfn "BAD typetest opc=%d v=%d" opc typetest else printfn "ok typetest"
f_typetest 1
let f_unbox (x: int) =
    let unbox = x + 1
    let opc = if unbox = 1 then 2 elif unbox = 2 then 1 else 0
    if opc <> 1 || unbox <> 2 then printfn "BAD unbox opc=%d v=%d" opc unbox else printfn "ok unbox"
f_unbox 1
let f_dup (x: int) =
    let dup = x + 1
    let opc = if dup = 1 then 2 elif dup = 2 then 1 else 0
    if opc <> 1 || dup <> 2 then printfn "BAD dup opc=%d v=%d" opc dup else printfn "ok dup"
f_dup 1
let f_q (x: int) =
    let q = x + 1
    let opc = if q = 1 then 2 elif q = 2 then 1 else 0
    if opc <> 1 || q <> 2 then printfn "BAD q opc=%d v=%d" opc q else printfn "ok q"
f_q 1
