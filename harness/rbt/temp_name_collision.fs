// Keep each suspect name in the same body as the branch, direct call,
// array access, closure and aggregates that create compiler temporaries.
let h (x: int) = x + 1

let check_addr (x: int) =
    let addr = x + 1
    let c = if addr = 1 then 2 elif addr = 2 then 1 else 0
    let arr2 = [| addr; h addr |]
    let fn () = addr * 2
    let lst = [addr]
    let t2 = (addr, c)
    c * 1000000 + addr * 1000 + arr2.[1] + fn () + List.head lst + fst t2

let check_aget (x: int) =
    let aget = x + 2
    let c = if aget = 2 then 2 elif aget = 3 then 1 else 0
    let arr2 = [| aget; h aget |]
    let fn () = aget * 2
    let lst = [aget]
    let t2 = (aget, c)
    c * 1000000 + aget * 1000 + arr2.[1] + fn () + List.head lst + fst t2

let check_alloc (x: int) =
    let alloc = x + 3
    let c = if alloc = 3 then 2 elif alloc = 4 then 1 else 0
    let arr2 = [| alloc; h alloc |]
    let fn () = alloc * 2
    let lst = [alloc]
    let t2 = (alloc, c)
    c * 1000000 + alloc * 1000 + arr2.[1] + fn () + List.head lst + fst t2

let check_arr (x: int) =
    let arr = x + 4
    let c = if arr = 4 then 2 elif arr = 5 then 1 else 0
    let arr2 = [| arr; h arr |]
    let fn () = arr * 2
    let lst = [arr]
    let t2 = (arr, c)
    c * 1000000 + arr * 1000 + arr2.[1] + fn () + List.head lst + fst t2

let check_box (x: int) =
    let box = x + 5
    let c = if box = 5 then 2 elif box = 6 then 1 else 0
    let arr2 = [| box; h box |]
    let fn () = box * 2
    let lst = [box]
    let t2 = (box, c)
    c * 1000000 + box * 1000 + arr2.[1] + fn () + List.head lst + fst t2

let check_builtin (x: int) =
    let builtin = x + 6
    let c = if builtin = 6 then 2 elif builtin = 7 then 1 else 0
    let arr2 = [| builtin; h builtin |]
    let fn () = builtin * 2
    let lst = [builtin]
    let t2 = (builtin, c)
    c * 1000000 + builtin * 1000 + arr2.[1] + fn () + List.head lst + fst t2

let check_call (x: int) =
    let call = x + 7
    let c = if call = 7 then 2 elif call = 8 then 1 else 0
    let arr2 = [| call; h call |]
    let fn () = call * 2
    let lst = [call]
    let t2 = (call, c)
    c * 1000000 + call * 1000 + arr2.[1] + fn () + List.head lst + fst t2

let check_ccall (x: int) =
    let ccall = x + 8
    let c = if ccall = 8 then 2 elif ccall = 9 then 1 else 0
    let arr2 = [| ccall; h ccall |]
    let fn () = ccall * 2
    let lst = [ccall]
    let t2 = (ccall, c)
    c * 1000000 + ccall * 1000 + arr2.[1] + fn () + List.head lst + fst t2

let check_closure (x: int) =
    let closure = x + 9
    let c = if closure = 9 then 2 elif closure = 10 then 1 else 0
    let arr2 = [| closure; h closure |]
    let fn () = closure * 2
    let lst = [closure]
    let t2 = (closure, c)
    c * 1000000 + closure * 1000 + arr2.[1] + fn () + List.head lst + fst t2

let check_env (x: int) =
    let env = x + 10
    let c = if env = 10 then 2 elif env = 11 then 1 else 0
    let arr2 = [| env; h env |]
    let fn () = env * 2
    let lst = [env]
    let t2 = (env, c)
    c * 1000000 + env * 1000 + arr2.[1] + fn () + List.head lst + fst t2

let check_field (x: int) =
    let field = x + 11
    let c = if field = 11 then 2 elif field = 12 then 1 else 0
    let arr2 = [| field; h field |]
    let fn () = field * 2
    let lst = [field]
    let t2 = (field, c)
    c * 1000000 + field * 1000 + arr2.[1] + fn () + List.head lst + fst t2

let check_ilfld (x: int) =
    let ilfld = x + 12
    let c = if ilfld = 12 then 2 elif ilfld = 13 then 1 else 0
    let arr2 = [| ilfld; h ilfld |]
    let fn () = ilfld * 2
    let lst = [ilfld]
    let t2 = (ilfld, c)
    c * 1000000 + ilfld * 1000 + arr2.[1] + fn () + List.head lst + fst t2

let check_obj (x: int) =
    let obj = x + 13
    let c = if obj = 13 then 2 elif obj = 14 then 1 else 0
    let arr2 = [| obj; h obj |]
    let fn () = obj * 2
    let lst = [obj]
    let t2 = (obj, c)
    c * 1000000 + obj * 1000 + arr2.[1] + fn () + List.head lst + fst t2

let check_op (x: int) =
    let op = x + 14
    let c = if op = 14 then 2 elif op = 15 then 1 else 0
    let arr2 = [| op; h op |]
    let fn () = op * 2
    let lst = [op]
    let t2 = (op, c)
    c * 1000000 + op * 1000 + arr2.[1] + fn () + List.head lst + fst t2

let check_tag (x: int) =
    let tag = x + 15
    let c = if tag = 15 then 2 elif tag = 16 then 1 else 0
    let arr2 = [| tag; h tag |]
    let fn () = tag * 2
    let lst = [tag]
    let t2 = (tag, c)
    c * 1000000 + tag * 1000 + arr2.[1] + fn () + List.head lst + fst t2

let check_tagtest (x: int) =
    let tagtest = x + 16
    let c = if tagtest = 16 then 2 elif tagtest = 17 then 1 else 0
    let arr2 = [| tagtest; h tagtest |]
    let fn () = tagtest * 2
    let lst = [tagtest]
    let t2 = (tagtest, c)
    c * 1000000 + tagtest * 1000 + arr2.[1] + fn () + List.head lst + fst t2

let check_typetest (x: int) =
    let typetest = x + 17
    let c = if typetest = 17 then 2 elif typetest = 18 then 1 else 0
    let arr2 = [| typetest; h typetest |]
    let fn () = typetest * 2
    let lst = [typetest]
    let t2 = (typetest, c)
    c * 1000000 + typetest * 1000 + arr2.[1] + fn () + List.head lst + fst t2

let check_unbox (x: int) =
    let unbox = x + 18
    let c = if unbox = 18 then 2 elif unbox = 19 then 1 else 0
    let arr2 = [| unbox; h unbox |]
    let fn () = unbox * 2
    let lst = [unbox]
    let t2 = (unbox, c)
    c * 1000000 + unbox * 1000 + arr2.[1] + fn () + List.head lst + fst t2

let check_dup (x: int) =
    let dup = x + 19
    let c = if dup = 19 then 2 elif dup = 20 then 1 else 0
    let arr2 = [| dup; h dup |]
    let fn () = dup * 2
    let lst = [dup]
    let t2 = (dup, c)
    c * 1000000 + dup * 1000 + arr2.[1] + fn () + List.head lst + fst t2

let check_tmp (x: int) =
    let tmp = x + 20
    let c = if tmp = 20 then 2 elif tmp = 21 then 1 else 0
    let arr2 = [| tmp; h tmp |]
    let fn () = tmp * 2
    let lst = [tmp]
    let t2 = (tmp, c)
    c * 1000000 + tmp * 1000 + arr2.[1] + fn () + List.head lst + fst t2

let check_block (x: int) =
    let block = x + 21
    let c = if block = 21 then 2 elif block = 22 then 1 else 0
    let arr2 = [| block; h block |]
    let fn () = block * 2
    let lst = [block]
    let t2 = (block, c)
    c * 1000000 + block * 1000 + arr2.[1] + fn () + List.head lst + fst t2

let check_loop (x: int) =
    let loop = x + 22
    let c = if loop = 22 then 2 elif loop = 23 then 1 else 0
    let arr2 = [| loop; h loop |]
    let fn () = loop * 2
    let lst = [loop]
    let t2 = (loop, c)
    c * 1000000 + loop * 1000 + arr2.[1] + fn () + List.head lst + fst t2

let check_K (x: int) =
    let K = x + 23
    let c = if K = 23 then 2 elif K = 24 then 1 else 0
    let arr2 = [| K; h K |]
    let fn () = K * 2
    let lst = [K]
    let t2 = (K, c)
    c * 1000000 + K * 1000 + arr2.[1] + fn () + List.head lst + fst t2

let check_K_join (x: int) =
    let K_join = x + 24
    let c = if K_join = 24 then 2 elif K_join = 25 then 1 else 0
    let arr2 = [| K_join; h K_join |]
    let fn () = K_join * 2
    let lst = [K_join]
    let t2 = (K_join, c)
    c * 1000000 + K_join * 1000 + arr2.[1] + fn () + List.head lst + fst t2

let check_K_catch (x: int) =
    let K_catch = x + 25
    let c = if K_catch = 25 then 2 elif K_catch = 26 then 1 else 0
    let arr2 = [| K_catch; h K_catch |]
    let fn () = K_catch * 2
    let lst = [K_catch]
    let t2 = (K_catch, c)
    c * 1000000 + K_catch * 1000 + arr2.[1] + fn () + List.head lst + fst t2

let check_try_res (x: int) =
    let try_res = x + 26
    let c = if try_res = 26 then 2 elif try_res = 27 then 1 else 0
    let arr2 = [| try_res; h try_res |]
    let fn () = try_res * 2
    let lst = [try_res]
    let t2 = (try_res, c)
    c * 1000000 + try_res * 1000 + arr2.[1] + fn () + List.head lst + fst t2

let check_lenv (x: int) =
    let lenv = x + 27
    let c = if lenv = 27 then 2 elif lenv = 28 then 1 else 0
    let arr2 = [| lenv; h lenv |]
    let fn () = lenv * 2
    let lst = [lenv]
    let t2 = (lenv, c)
    c * 1000000 + lenv * 1000 + arr2.[1] + fn () + List.head lst + fst t2

let check_cur (x: int) =
    let cur = x + 28
    let c = if cur = 28 then 2 elif cur = 29 then 1 else 0
    let arr2 = [| cur; h cur |]
    let fn () = cur * 2
    let lst = [cur]
    let t2 = (cur, c)
    c * 1000000 + cur * 1000 + arr2.[1] + fn () + List.head lst + fst t2

let check_tco (x: int) =
    let tco = x + 29
    let c = if tco = 29 then 2 elif tco = 30 then 1 else 0
    let arr2 = [| tco; h tco |]
    let fn () = tco * 2
    let lst = [tco]
    let t2 = (tco, c)
    c * 1000000 + tco * 1000 + arr2.[1] + fn () + List.head lst + fst t2

let check_phi (x: int) =
    let phi = x + 30
    let c = if phi = 30 then 2 elif phi = 31 then 1 else 0
    let arr2 = [| phi; h phi |]
    let fn () = phi * 2
    let lst = [phi]
    let t2 = (phi, c)
    c * 1000000 + phi * 1000 + arr2.[1] + fn () + List.head lst + fst t2

let check_res (x: int) =
    let res = x + 31
    let c = if res = 31 then 2 elif res = 32 then 1 else 0
    let arr2 = [| res; h res |]
    let fn () = res * 2
    let lst = [res]
    let t2 = (res, c)
    c * 1000000 + res * 1000 + arr2.[1] + fn () + List.head lst + fst t2

let check_t (x: int) =
    let t = x + 32
    let c = if t = 32 then 2 elif t = 33 then 1 else 0
    let arr2 = [| t; h t |]
    let fn () = t * 2
    let lst = [t]
    let t2 = (t, c)
    c * 1000000 + t * 1000 + arr2.[1] + fn () + List.head lst + fst t2

let main (_: int) =
    if check_addr 1 <> 1002011 then 1
    elif check_aget 1 <> 1003016 then 2
    elif check_alloc 1 <> 1004021 then 3
    elif check_arr 1 <> 1005026 then 4
    elif check_box 1 <> 1006031 then 5
    elif check_builtin 1 <> 1007036 then 6
    elif check_call 1 <> 1008041 then 7
    elif check_ccall 1 <> 1009046 then 8
    elif check_closure 1 <> 1010051 then 9
    elif check_env 1 <> 1011056 then 10
    elif check_field 1 <> 1012061 then 11
    elif check_ilfld 1 <> 1013066 then 12
    elif check_obj 1 <> 1014071 then 13
    elif check_op 1 <> 1015076 then 14
    elif check_tag 1 <> 1016081 then 15
    elif check_tagtest 1 <> 1017086 then 16
    elif check_typetest 1 <> 1018091 then 17
    elif check_unbox 1 <> 1019096 then 18
    elif check_dup 1 <> 1020101 then 19
    elif check_tmp 1 <> 1021106 then 20
    elif check_block 1 <> 1022111 then 21
    elif check_loop 1 <> 1023116 then 22
    elif check_K 1 <> 1024121 then 23
    elif check_K_join 1 <> 1025126 then 24
    elif check_K_catch 1 <> 1026131 then 25
    elif check_try_res 1 <> 1027136 then 26
    elif check_lenv 1 <> 1028141 then 27
    elif check_cur 1 <> 1029146 then 28
    elif check_tco 1 <> 1030151 then 29
    elif check_phi 1 <> 1031156 then 30
    elif check_res 1 <> 1032161 then 31
    elif check_t 1 <> 1033166 then 32
    else 0
